using System.Buffers.Binary;
using System.Text;

namespace Elio.Tests;

/// <summary>What a program has on a clipboard of X11, under the names of the forms it can be had in.</summary>
/// <param name="PieceLength">Hands it over in pieces of so many bytes. 0 hands over all of it at once.</param>
internal sealed record XCopy(IReadOnlyDictionary<string, byte[]> Forms, int PieceLength = 0)
{
    public static XCopy Of(params (string Form, string Content)[] forms) => new(forms.ToDictionary(f => f.Form, f => Encoding.UTF8.GetBytes(f.Content)));

    /// <summary>Says nothing when it is asked for it, as a program that hangs.</summary>
    public bool IsSilent { get; init; }
}

/// <summary>
/// As much of an X server as a clipboard takes, with programs on it that copy and paste. It is as strict as X.Org's: a
/// request that is not put together as it should be is answered with an error, and named in <see cref="Complaints"/>.
/// </summary>
internal sealed class XStandIn : IDisposable
{
    private const uint Root = 0x1D5, AtomType = 4, FirstResource = 0x0420_0000, Copying = 0x0600_0001, Pasting = 0x0600_0002;
    private const byte BigRequests = 133, Fixes = 138, FixesEvent = 87, Randr = 140, Xwayland = 150;

    private readonly Stream _stream;
    private readonly byte[]? _cookie;
    private readonly Lock _gate = new();
    private readonly List<string> _atoms = [];
    private readonly Dictionary<(uint Window, uint Property), (uint Type, byte Format, byte[] Data)> _properties = [];
    private readonly Dictionary<uint, uint> _owners = [];
    private readonly Dictionary<uint, XCopy> _copies = [];
    private readonly HashSet<uint> _told = [];
    private readonly Queue<(uint Property, byte[] Piece)> _pieces = new();
    private readonly List<string> _complaints = [];
    private TaskCompletionSource<uint>? _answered;
    private uint _elio, _time = 1000;
    private ushort _count;
    private bool _longer;

    /// <param name="cookie">What programs have to show to be let in. Null lets all of them in.</param>
    public XStandIn(byte[]? cookie = null)
    {
        // The names every server has from the start, as far as they matter here.
        for (int i = 0; i <= 68; i++) _atoms.Add(i switch { 1 => "PRIMARY", 2 => "SECONDARY", 4 => "ATOM", 6 => "CARDINAL", 19 => "INTEGER", 31 => "STRING", _ => "#" + i });
        _cookie = cookie;
        (Client, _stream) = DuplexPipe.Create();
        Serving = Task.Run(Serve);
    }

    /// <summary>The end that Elio has.</summary>
    public Stream Client { get; }

    /// <summary>Done when the server has gone, or the other side has.</summary>
    public Task Serving { get; }

    /// <summary>The most a request can have, in words of four bytes.</summary>
    public ushort LongestRequest { get; init; } = ushort.MaxValue;

    public bool TakesLongerOnes { get; init; } = true;

    public bool SaysWhatIsCopied { get; init; } = true;

    /// <summary>Takes its time before it gets to a request to be told what is copied, as a computer with much to do does.</summary>
    public bool IsSlowToListen { get; init; }

    /// <summary>It is an Xwayland that says so.</summary>
    public bool IsXwayland { get; init; }

    /// <summary>What its screen is called.</summary>
    public string? Screen { get; init; }

    public (ushort Width, ushort Height) Size { get; set; } = (1024, 700);

    public (short X, short Y) Pointer { get; set; } = (500, 300);

    public IReadOnlyList<string> Complaints
    {
        get { lock (_gate) return [.. _complaints]; }
    }

    /// <summary>Whether Elio has this selection.</summary>
    public bool IsElios(string selection = "CLIPBOARD")
    {
        lock (_gate) return _elio != 0 && _owners.GetValueOrDefault(AtomOf(selection)) == _elio;
    }

    /// <summary>A program copies something, or selects it.</summary>
    public void Copy(XCopy what, string selection = "CLIPBOARD")
    {
        lock (_gate)
        {
            uint atom = AtomOf(selection);
            _copies[atom] = what;
            Own(atom, Copying);
        }
    }

    /// <summary>The program that had copied something ends, and with it what it had copied.</summary>
    public void Forget(string selection = "CLIPBOARD")
    {
        lock (_gate)
        {
            _copies.Remove(AtomOf(selection));
            Own(AtomOf(selection), 0);
        }
    }

    /// <summary>A program asks Elio for what it has copied. Null when it is told that there is nothing.</summary>
    /// <param name="into">The property to put it into. Null names none, as very old programs do.</param>
    public async Task<(string Type, byte Format, byte[] Data)?> PasteAsync(string form, string selection = "CLIPBOARD", string? into = "PASTED")
    {
        var answered = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            Assert.True(IsElios(selection), $"Elio does not have {selection}.");
            _answered = answered;
            Tell(30, 0, _time, _elio, Pasting, AtomOf(selection), AtomOf(form), into is null ? 0 : AtomOf(into));
        }

        uint property = await answered.Task.WaitAsync(Fuzz.Patience);
        if (property == 0) return null;
        lock (_gate)
        {
            Assert.Equal(AtomOf(into ?? form), property);
            Assert.True(_properties.Remove((Pasting, property), out var given), "It is said to be there, and it is not.");
            return (_atoms[(int)given.Type], given.Format, given.Data);
        }
    }

    public async Task<string?> PasteTextAsync(string form = "UTF8_STRING", string selection = "CLIPBOARD") =>
        await PasteAsync(form, selection) is { } pasted ? Encoding.UTF8.GetString(pasted.Data) : null;

    /// <summary>The forms in which Elio says that it has something.</summary>
    public async Task<string[]> FormsAsync(string selection = "CLIPBOARD")
    {
        (string type, byte format, byte[] data) = await PasteAsync("TARGETS", selection) ?? throw new InvalidOperationException("Elio says nothing of what it has.");
        Assert.Equal(("ATOM", (byte)32), (type, format));
        lock (_gate) return [.. Enumerable.Range(0, data.Length / 4).Select(i => _atoms[(int)Word(data, i * 4)])];
    }

    public void Dispose()
    {
        _stream.Dispose();
        Client.Dispose();
    }

    private uint AtomOf(string name)
    {
        int at = _atoms.IndexOf(name);
        if (at < 0)
        {
            at = _atoms.Count;
            _atoms.Add(name);
        }

        return (uint)at;
    }

    private void Own(uint selection, uint window)
    {
        uint before = _owners.GetValueOrDefault(selection);
        _owners[selection] = window;
        _time++;
        if (before == _elio && _elio != 0 && window != _elio) Tell(29, 0, _time, before, selection);
        if (_told.Contains(selection)) Tell(FixesEvent, 0, _elio, window, selection, _time, _time);
    }

    // An event, whose number is that of the last request the server has got to.
    private void Tell(byte kind, byte detail, params uint[] fields)
    {
        var message = new byte[32];
        (message[0], message[1]) = (kind, detail);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), _count);
        for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4 + i * 4), fields[i]);
        Say(message);
    }

    // An answer, with what does not fit into its first 32 bytes behind them.
    private void Answer(byte detail, byte[] fields, byte[]? more = null)
    {
        var message = new byte[32 + Padded(more?.Length ?? 0)];
        (message[0], message[1]) = (1, detail);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), _count);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), (uint)(message.Length - 32) / 4);
        fields.CopyTo(message, 8);
        more?.CopyTo(message, 32);
        Say(message);
    }

    private void Refuse(byte why, byte request, string complaint)
    {
        _complaints.Add(complaint);
        var message = new byte[32];
        (message[1], message[10]) = (why, request);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), _count);
        Say(message);
    }

    private void Say(byte[] message)
    {
        try
        {
            _stream.Write(message, 0, message.Length);
            _stream.Flush();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Elio has gone.
        }
    }

    private void Serve()
    {
        try
        {
            if (!Greet()) return;
            while (true)
            {
                byte[] head = Read(4);
                long words = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(2));
                int before = 1;
                if (words == 0 && _longer) (words, before) = (Word(Read(4), 0), 2);
                if (words < before)
                {
                    lock (_gate) _complaints.Add("A request without a length.");
                    return;
                }

                byte[] rest = Read((int)(words - before) * 4);
                if (IsSlowToListen && head[0] == Fixes && head[1] == 2) Thread.Sleep(50);
                lock (_gate)
                {
                    _count++;
                    if (before == 1 && words > LongestRequest) Refuse(16, head[0], "A request that is too long.");
                    else Do(head[0], head[1], rest);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Elio has gone.
        }
    }

    private bool Greet()
    {
        byte[] head = Read(12);
        Assert.Equal((byte)'l', head[0]);
        Assert.Equal(11, BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(2)));
        int name = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(6)), data = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(8));
        string method = Encoding.ASCII.GetString(Read(Padded(name)), 0, name);
        byte[] shown = Read(Padded(data))[..data];
        if (_cookie is not null && (method != "MIT-MAGIC-COOKIE-1" || !shown.SequenceEqual(_cookie)))
        {
            byte[] reason = Encoding.ASCII.GetBytes("Authorization required");
            var no = new byte[8 + Padded(reason.Length)];
            (no[1], no[2], no[6]) = ((byte)reason.Length, 11, (byte)(Padded(reason.Length) / 4));
            reason.CopyTo(no, 8);
            Say(no);
            _stream.Dispose();
            return false;
        }

        // The maker's name, one kind of pictures, and one screen.
        byte[] vendor = Encoding.ASCII.GetBytes("Stand-in");
        var rest = new byte[32 + vendor.Length + 8 + 40];
        BinaryPrimitives.WriteUInt32LittleEndian(rest.AsSpan(4), FirstResource);
        BinaryPrimitives.WriteUInt32LittleEndian(rest.AsSpan(8), 0x1FFFFF);
        BinaryPrimitives.WriteUInt16LittleEndian(rest.AsSpan(16), (ushort)vendor.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(rest.AsSpan(18), LongestRequest);
        (rest[20], rest[21]) = (1, 1);
        vendor.CopyTo(rest, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(rest.AsSpan(32 + vendor.Length + 8), Root);
        var yes = new byte[8];
        (yes[0], yes[2]) = (1, 11);
        BinaryPrimitives.WriteUInt16LittleEndian(yes.AsSpan(6), (ushort)(rest.Length / 4));
        Say([.. yes, .. rest]);
        return true;
    }

    private void Do(byte request, byte detail, byte[] body)
    {
        bool Has(int length)
        {
            if (body.Length == length) return true;
            Refuse(16, request, $"Request {request} with {body.Length} bytes instead of {length}.");
            return false;
        }

        uint At(int at) => Word(body, at);
        switch (request)
        {
            // A window that is never drawn has no depth and no border, and takes no values but a few.
            case 1 when Has(28 + 4):
                if (At(4) != Root || detail != 0 || Word16(body, 16) != 0 || Word16(body, 18) != 2 || At(24) != 1 << 11) Refuse(8, request, "A window that does not match.");
                else if ((At(0) & ~0x1FFFFFu) != FirstResource) Refuse(14, request, "A window with somebody else's number.");
                else _elio = At(0);
                break;

            case 14 when Has(4):
                Answer(24, [.. Bytes(Root), .. Bytes(0), .. Halves(Size.Width, Size.Height)]);
                break;

            case 16 when Has(4 + Padded(Word16(body, 0))):
                Answer(0, Bytes(AtomOf(Encoding.ASCII.GetString(body, 4, Word16(body, 0)))));
                break;

            case 18 when Has(20 + Padded((int)At(16) * body[12] / 8)):
                Put(At(0), At(4), At(8), body[12], body.AsSpan(20, (int)At(16) * body[12] / 8).ToArray());
                break;

            case 20 when Has(20):
                Get(detail != 0, At(0), At(4), At(8), At(12), At(16));
                break;

            case 22 when Has(12):
                if (At(0) != _elio) Refuse(3, request, "A selection for another window.");
                else Own(At(4), At(0));
                break;

            case 23 when Has(4):
                Answer(0, Bytes(_owners.GetValueOrDefault(At(0))));
                break;

            case 24 when Has(20):
                HandOver(requestor: At(0), selection: At(4), form: At(8), into: At(12));
                break;

            case 25 when Has(8 + 32):
                if (At(0) != Pasting || body[8] != 31) Refuse(3, request, "An event for nobody.");
                else _answered?.TrySetResult(Word(body, 8 + 20));
                break;

            case 38 when Has(4):
                Answer(1, [.. Bytes(Root), .. Bytes(0), .. Halves((ushort)Pointer.X, (ushort)Pointer.Y, (ushort)Pointer.X, (ushort)Pointer.Y)]);
                break;

            case 98 when Has(4 + Padded(Word16(body, 0))):
                (byte number, byte first) = Encoding.ASCII.GetString(body, 4, Word16(body, 0)) switch
                {
                    "BIG-REQUESTS" when TakesLongerOnes => (BigRequests, (byte)0),
                    "XFIXES" when SaysWhatIsCopied => (Fixes, FixesEvent),
                    "RANDR" when Screen is not null => (Randr, (byte)89),
                    "XWAYLAND" when IsXwayland => (Xwayland, (byte)0),
                    _ => default,
                };
                Answer(0, [(byte)(number == 0 ? 0 : 1), number, first, 0]);
                break;

            case BigRequests when Has(0):
                _longer = true;
                Answer(0, Bytes(4_194_303));
                break;

            case Fixes when detail == 0 && Has(8):
                Answer(0, [.. Bytes(5), .. Bytes(0)]);
                break;

            case Fixes when detail == 2 && Has(12):
                if (At(0) != _elio || At(8) != 1) Refuse(3, request, "Another window, or other news.");
                else _told.Add(At(4));
                break;

            // One screen on the first of two outlets.
            case Randr when detail == 25 && Has(4):
                Answer(0, [.. Bytes(1), .. Bytes(77), .. Halves(1, 2, 0, 0)], [.. Bytes(0x3F), .. Bytes(0x41), .. Bytes(0x42)]);
                break;

            case Randr when detail == 9 && Has(8):
                if (At(0) != 0x41 || At(4) != 77) Refuse(8, request, "An outlet that is not there.");
                else Answer(0, [.. Bytes(1), .. new byte[14], .. Halves(1, 2, 1)], [.. Halves(1, (ushort)Screen!.Length), .. new byte[4 * 4], .. Encoding.ASCII.GetBytes(Screen)]);
                break;

            default:
                if (!_complaints.Any(c => c.StartsWith("Request " + request, StringComparison.Ordinal))) Refuse(1, request, $"Request {request}.{detail} is not known.");
                break;
        }
    }

    private void Put(uint window, uint property, uint type, byte format, byte[] data)
    {
        _properties[(window, property)] = (type, format, data);
        if (window == _elio) Tell(28, 0, window, property, ++_time, 0);
    }

    // With the length in words. What is longer than was asked for stays there, even if it was to be taken away.
    private void Get(bool takeAway, uint window, uint property, uint type, uint from, uint length)
    {
        if (window != _elio || type != 0 || from != 0)
        {
            Refuse(3, 20, "A property that is not Elio's.");
            return;
        }

        if (!_properties.TryGetValue((window, property), out var there))
        {
            Answer(0, new byte[12]);
            return;
        }

        int given = (int)Math.Min(there.Data.Length, length * 4L);
        Answer(there.Format, [.. Bytes(there.Type), .. Bytes((uint)(there.Data.Length - given)), .. Bytes((uint)(given / (there.Format / 8)))], there.Data[..given]);
        if (!takeAway || given < there.Data.Length) return;
        _properties.Remove((window, property));
        Tell(28, 0, window, property, ++_time, 1);

        // Whoever hands something over in pieces puts the next one there now.
        if (_pieces.TryPeek(out var next) && next.Property == property)
        {
            _pieces.Dequeue();
            Put(window, property, AtomOf("UTF8_STRING"), 8, next.Piece);
        }
    }

    // What X.Org leaves to the program that has the selection, a stand-in for one does here.
    private void HandOver(uint requestor, uint selection, uint form, uint into)
    {
        uint owner = _owners.GetValueOrDefault(selection);
        XCopy? copy = owner == Copying ? _copies[selection] : null;
        if (copy is { IsSilent: true }) return;
        byte[]? data = null;
        if (copy is not null && form == AtomOf("TARGETS"))
        {
            Put(requestor, into, AtomType, 32, [.. copy.Forms.Keys.Append("TARGETS").SelectMany(name => Bytes(AtomOf(name)))]);
        }
        else if (copy is not null && copy.Forms.TryGetValue(_atoms[(int)form], out data))
        {
            if (copy.PieceLength == 0)
            {
                Put(requestor, into, form, 8, data);
            }
            else
            {
                foreach (byte[] piece in data.Chunk(copy.PieceLength).Append([])) _pieces.Enqueue((into, piece));
                Put(requestor, into, AtomOf("INCR"), 32, Bytes((uint)data.Length));
            }
        }
        else
        {
            into = 0;
        }

        Tell(31, 0, _time, requestor, selection, form, into);
    }

    private byte[] Read(int count)
    {
        var bytes = new byte[count];
        _stream.ReadExactly(bytes);
        return bytes;
    }

    private static int Padded(int length) => (length + 3) & ~3;

    private static uint Word(byte[] from, int at) => BinaryPrimitives.ReadUInt32LittleEndian(from.AsSpan(at));

    private static ushort Word16(byte[] from, int at) => BinaryPrimitives.ReadUInt16LittleEndian(from.AsSpan(at));

    private static byte[] Bytes(uint value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)];

    private static byte[] Halves(params ushort[] values) => [.. values.SelectMany(value => (byte[])[(byte)value, (byte)(value >> 8)])];
}
