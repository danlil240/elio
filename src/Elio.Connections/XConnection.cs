using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;

namespace Elio.Connections;

/// <summary>
/// A connection to an X server, as much of one as its clipboard takes. Elio speaks the protocol of X11 itself here, so
/// nothing has to be installed on the computer the server runs on.
/// </summary>
internal sealed class XConnection : IDisposable
{
    public const byte PropertyChanged = 28, SelectionLost = 29, SelectionWanted = 30, SelectionConverted = 31;

    private const byte MakeWindow = 1, GetGeometry = 14, InternAtom = 16, ChangeProperty = 18, GetProperty = 20, SetSelectionOwner = 22, GetSelectionOwner = 23,
        ConvertSelection = 24, SendEvent = 25, QueryPointer = 38, QueryExtension = 98;

    // An answer is a few words, or a property no longer than was asked for. A server that announces more is not one.
    private const uint LongestAnswer = 8 << 20;
    private const int EventLength = 32;

    private readonly Stream _stream;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

    // Requests are counted on both sides, and an answer names the request it is for by that number.
    private readonly Lock _gate = new();
    private readonly Queue<(ushort Number, TaskCompletionSource<byte[]?> Answer)> _asked = new();
    private ushort _sent;
    private bool _closed;

    // In words of four bytes. The first is what every server takes, the second what it takes with a longer length.
    private uint _longest;
    private bool _longer;

    private XConnection(Stream stream) => _stream = stream;

    /// <summary>Raised on the thread that reads, with the 32 bytes of the event.</summary>
    public event Action<byte[]>? Happened;

    /// <summary>Done when the connection is over, whoever ended it.</summary>
    public Task Ended => _ended.Task;

    /// <summary>The window that covers the whole screen.</summary>
    public uint Root { get; private set; }

    /// <summary>A window of Elio's own that is never shown. Whoever has a clipboard, or asks for it, does so with a window.</summary>
    public uint Window { get; private set; }

    /// <summary>The most bytes a property can be given in one request.</summary>
    public int LongestProperty => (int)Math.Min(int.MaxValue / 2, (_longest - 8) * 4L);

    /// <param name="stream">Leads to the server. It is this connection's from here on, also when this fails.</param>
    /// <param name="cookie">What the server lets programs in with, or null for one that lets this user in without.</param>
    /// <exception cref="IOException">It is no X server, or it lets nobody in like this.</exception>
    public static async Task<XConnection> OpenAsync(Stream stream, byte[]? cookie, CancellationToken cancellation)
    {
        var connection = new XConnection(stream);
        try
        {
            // Waiting for a channel cannot be cancelled, but closing it ends the wait.
            using CancellationTokenRegistration givenUp = cancellation.Register(connection.Dispose);
            await Task.Run(() => connection.Greet(cookie), CancellationToken.None).ConfigureAwait(false);
            new Thread(connection.Read) { IsBackground = true, Name = "X11 clipboard" }.Start();
            _ = Task.Run(connection.WriteAsync, CancellationToken.None);
            await connection.ReachFurtherAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return connection;
        }
        catch (Exception ex)
        {
            connection.Dispose();
            cancellation.ThrowIfCancellationRequested();
            if (ex is IOException) throw;
            throw new IOException(ex.Message, ex);
        }
    }

    // Little-endian, as is said in the first byte.
    private void Greet(byte[]? cookie)
    {
        byte[] name = cookie is null ? [] : Encoding.ASCII.GetBytes(X11Relay.CookieMethod);
        byte[] data = cookie ?? [];
        var opening = new byte[12 + Padded(name.Length) + Padded(data.Length)];
        opening[0] = (byte)'l';
        BinaryPrimitives.WriteUInt16LittleEndian(opening.AsSpan(2), 11);
        BinaryPrimitives.WriteUInt16LittleEndian(opening.AsSpan(6), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(opening.AsSpan(8), (ushort)data.Length);
        name.CopyTo(opening, 12);
        data.CopyTo(opening, 12 + Padded(name.Length));
        _stream.Write(opening, 0, opening.Length);
        _stream.Flush();

        var head = new byte[8];
        if (!AgentRelay.ReadFully(_stream, head)) throw new IOException("The X server closed the connection.");
        var rest = new byte[Word16(head, 6) * 4];
        if (!AgentRelay.ReadFully(_stream, rest)) throw new IOException("The X server closed the connection.");
        if (head[0] != 1) throw new IOException("The X server refused: " + Encoding.Latin1.GetString(rest, 0, Math.Min(head[1], rest.Length)).Trim());

        // The maker's name and the kinds of pictures come before the first screen.
        int screen = rest.Length < 32 ? int.MaxValue : 32 + Padded(Word16(rest, 16)) + rest[21] * 8;
        if (screen > rest.Length - 40 || rest[20] == 0) throw new IOException("The X server has no screen.");
        Window = Word32(rest, 4);
        _longest = Word16(rest, 18);
        Root = Word32(rest, screen);
    }

    private async Task ReachFurtherAsync()
    {
        if (await FindExtensionAsync("BIG-REQUESTS").ConfigureAwait(false) is (byte big, _)
            && await AskAsync(new XRequest(big)).ConfigureAwait(false) is { } longest)
        {
            _longest = Math.Max(_longest, Word32(longest, 8));
            _longer = true;
        }

        // Not drawn on and never shown. All that is wanted of it is word of what changes in its properties.
        const ushort InputOnly = 2;
        const uint Events = 1 << 11, PropertyChanges = 1 << 22;
        Send(new XRequest(MakeWindow).Word(Window).Word(Root).Half(0).Half(0).Half(1).Half(1).Half(0).Half(InputOnly).Word(0).Word(Events).Word(PropertyChanges));
    }

    /// <summary>The number of an extension's requests and of the first of its events, or null for one the server does not have.</summary>
    public async Task<(byte Requests, byte Events)?> FindExtensionAsync(string name)
    {
        byte[] letters = Encoding.ASCII.GetBytes(name);
        byte[]? answer = await AskAsync(new XRequest(QueryExtension).Half((ushort)letters.Length).Half(0).Bytes(letters)).ConfigureAwait(false);
        return answer is not null && answer[8] != 0 ? (answer[9], answer[10]) : null;
    }

    /// <summary>
    /// Whether it is Xwayland, which runs on a Wayland desktop for programs that cannot do without an X server. Its
    /// clipboard is that of those programs, and other ones only see it while one of those is in front, if at all.
    /// </summary>
    public async Task<bool> IsForWaylandAsync()
    {
        if (await FindExtensionAsync("XWAYLAND").ConfigureAwait(false) is not null) return true;

        // Before its version 23.1 it can be told by the names of its screens.
        const byte GetOutput = 9, GetScreens = 25;
        if (await FindExtensionAsync("RANDR").ConfigureAwait(false) is not (byte randr, _)
            || await AskAsync(new XRequest(randr, GetScreens).Word(Root)).ConfigureAwait(false) is not { } screens
            || Word16(screens, 18) == 0) return false;
        uint first = Word32(screens, EventLength + Word16(screens, 16) * 4);
        if (await AskAsync(new XRequest(randr, GetOutput).Word(first).Word(Word32(screens, 12))).ConfigureAwait(false) is not { } output) return false;
        int name = 36 + (Word16(output, 26) + Word16(output, 28) + Word16(output, 32)) * 4;
        return Encoding.ASCII.GetString(output, name, Math.Min(Word16(output, 34), output.Length - name)).StartsWith("XWAYLAND", StringComparison.Ordinal);
    }

    /// <summary>The number under which the server keeps a name. It gives one to a name it has not heard before.</summary>
    public async Task<uint> AtomAsync(string name)
    {
        byte[] letters = Encoding.ASCII.GetBytes(name);
        byte[]? answer = await AskAsync(new XRequest(InternAtom).Half((ushort)letters.Length).Half(0).Bytes(letters)).ConfigureAwait(false);
        return answer is null ? 0 : Word32(answer, 8);
    }

    /// <summary>The size of the screen, or nothing by nothing when the server does not say.</summary>
    public async Task<(int Width, int Height)> SizeAsync() =>
        await AskAsync(new XRequest(GetGeometry).Word(Root)).ConfigureAwait(false) is { } answer ? (Word16(answer, 16), Word16(answer, 18)) : default;

    /// <summary>Where the pointer is.</summary>
    public async Task<(int X, int Y)?> PointerAsync() =>
        await AskAsync(new XRequest(QueryPointer).Word(Root)).ConfigureAwait(false) is { } answer ? ((short)Word16(answer, 16), (short)Word16(answer, 18)) : null;

    /// <summary>Takes a clipboard over. Returns the number of the request, to tell what happened before it from what came after.</summary>
    public ushort Own(uint selection) => Send(new XRequest(SetSelectionOwner).Word(Window).Word(selection).Word(0));

    /// <summary>Whether a clipboard is this connection's, once the server has done all that was asked of it before.</summary>
    public async Task<bool> OwnsAsync(uint selection) =>
        await AskAsync(new XRequest(GetSelectionOwner).Word(selection)).ConfigureAwait(false) is { } answer && Word32(answer, 8) == Window;

    /// <summary>Asks whoever has a clipboard to put what is on it into a property of this connection's window.</summary>
    public void Convert(uint selection, uint target, uint property) =>
        Send(new XRequest(ConvertSelection).Word(Window).Word(selection).Word(target).Word(property).Word(0));

    public void Put(uint window, uint property, uint type, byte format, ReadOnlySpan<byte> data) =>
        Send(new XRequest(ChangeProperty).Word(window).Word(property).Word(type).Word(format).Word((uint)(data.Length / (format / 8))).Bytes(data));

    /// <summary>Takes what is in a property of this connection's window, which is gone from there then.</summary>
    /// <param name="most">In bytes. A property with more in it is left there and answered with null.</param>
    public async Task<(uint Type, byte Format, byte[] Data)?> TakeAsync(uint property, int most)
    {
        byte[]? answer = await AskAsync(new XRequest(GetProperty, detail: 1).Word(Window).Word(property).Word(0).Word(0).Word((uint)(most + 3) / 4)).ConfigureAwait(false);
        if (answer is null || Word32(answer, 12) > 0) return null;
        long length = Word32(answer, 16) * (long)(answer[1] / 8);
        return length <= answer.Length - EventLength ? (Word32(answer, 8), answer[1], answer.AsSpan(EventLength, (int)length).ToArray()) : null;
    }

    public void SendTo(uint window, ReadOnlySpan<byte> what) => Send(new XRequest(SendEvent).Word(window).Word(0).Bytes(what));

    public ushort Send(XRequest request) => Send(request, null);

    /// <summary>Sends a request that is answered. Null when the server answers that it cannot be done, or is gone.</summary>
    public Task<byte[]?> AskAsync(XRequest request)
    {
        var answer = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Send(request, answer);
        return answer.Task;
    }

    private ushort Send(XRequest request, TaskCompletionSource<byte[]?>? answer)
    {
        byte[] bytes = request.Finish(_longer);
        lock (_gate)
        {
            if (_closed || bytes.Length / 4 > _longest)
            {
                answer?.TrySetResult(null);
                return _sent;
            }

            _sent++;
            if (answer is not null) _asked.Enqueue((_sent, answer));
            _outgoing.Writer.TryWrite(bytes);
            return _sent;
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (byte[] request in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                _stream.Write(request, 0, request.Length);
                _stream.Flush();
            }
        }
        catch (Exception)
        {
            // Nothing more can be asked of the server, whatever the reason. Whoever waits for an answer is told so.
            Dispose();
        }
    }

    private void Read()
    {
        try
        {
            while (true)
            {
                var message = new byte[EventLength];
                if (!AgentRelay.ReadFully(_stream, message)) break;

                // The top bit says that another program sent it and not the server.
                const byte Error = 0, Answer = 1, LongEvent = 35;
                int kind = message[0] & 0x7F;
                if (kind is Answer or LongEvent && Word32(message, 4) is var more and > 0)
                {
                    if (more > LongestAnswer / 4) break;
                    Array.Resize(ref message, EventLength + (int)more * 4);
                    if (!AgentRelay.ReadFully(_stream, message.AsSpan(EventLength))) break;
                }

                if (kind is Error or Answer) Settle(Word16(message, 2), kind == Answer ? message : null);
                else if (kind != LongEvent) Happened?.Invoke(message);
            }
        }
        catch (Exception)
        {
            // Every end comes through here, one that nobody thought of included: what is not taken on this thread would end
            // Elio and not only the connection.
        }
        finally
        {
            Dispose();
        }
    }

    // An error is also what becomes of a request that is not answered otherwise, such as one about a window that is gone.
    private void Settle(ushort number, byte[]? message)
    {
        TaskCompletionSource<byte[]?>? answer = null;
        lock (_gate)
        {
            if (_asked.TryPeek(out var first) && first.Number == number) answer = _asked.Dequeue().Answer;
        }

        answer?.TrySetResult(message);
    }

    public void Dispose()
    {
        (ushort, TaskCompletionSource<byte[]?> Answer)[] left;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            left = [.. _asked];
            _asked.Clear();
        }

        _outgoing.Writer.TryComplete();
        try
        {
            _stream.Dispose();
        }
        catch (Exception)
        {
            // Gone already, or going. Whoever waits for an answer is to hear of it all the same.
        }

        foreach ((_, TaskCompletionSource<byte[]?> answer) in left) answer.TrySetResult(null);
        _ended.TrySetResult();
    }

    public static ushort Word16(ReadOnlySpan<byte> from, int at) => BinaryPrimitives.ReadUInt16LittleEndian(from[at..]);

    public static uint Word32(ReadOnlySpan<byte> from, int at) => BinaryPrimitives.ReadUInt32LittleEndian(from[at..]);

    internal static int Padded(int length) => (length + 3) & ~3;
}


/// <summary>A request to an X server, put together field by field.</summary>
internal sealed class XRequest
{
    private readonly ArrayBufferWriter<byte> _bytes = new(32);

    public XRequest(byte kind, byte detail = 0) => _bytes.Write<byte>([kind, detail, 0, 0]);

    public XRequest Half(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(_bytes.GetSpan(2), value);
        _bytes.Advance(2);
        return this;
    }

    public XRequest Word(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_bytes.GetSpan(4), value);
        _bytes.Advance(4);
        return this;
    }

    public XRequest Bytes(ReadOnlySpan<byte> value)
    {
        _bytes.Write(value);
        _bytes.Write<byte>(stackalloc byte[XConnection.Padded(value.Length) - value.Length]);
        return this;
    }

    /// <summary>The bytes to send. Where the length does not fit into its place, a longer one follows, for a server that takes that.</summary>
    public byte[] Finish(bool longer)
    {
        int words = _bytes.WrittenCount / 4;
        if (words <= ushort.MaxValue || !longer)
        {
            byte[] bytes = _bytes.WrittenSpan.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)Math.Min(words, ushort.MaxValue));
            return bytes;
        }

        var large = new byte[_bytes.WrittenCount + 4];
        _bytes.WrittenSpan[..4].CopyTo(large);
        BinaryPrimitives.WriteUInt32LittleEndian(large.AsSpan(4), (uint)words + 1);
        _bytes.WrittenSpan[4..].CopyTo(large.AsSpan(8));
        return large;
    }
}
