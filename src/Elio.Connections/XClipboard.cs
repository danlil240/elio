using System.Buffers.Binary;
using System.Text;

namespace Elio.Connections;

/// <summary>What was copied on a computer: a text, or files by their full paths there.</summary>
public sealed record DesktopCopy(string? Text, IReadOnlyList<string> Files);

/// <summary>
/// The clipboard of a desktop with X11, used the way the programs on it do that among themselves. X11 keeps nothing of what
/// is copied: a program says that it has something, and hands it over each time another one wants to paste it.
/// </summary>
/// <remarks>
/// VNC has a clipboard of its own, but only for text, and x11vnc makes little of it: it drops what comes in the first
/// seconds of a connection, passes the letters on in an encoding that not every program expects, and answers in a way that
/// leaves Paste gray in the menus of GTK programs. None of that matters here.
/// </remarks>
public sealed class XClipboard : IDisposable
{
    /// <summary>The most that is taken from a program there, in bytes.</summary>
    internal const int Largest = VncLimits.LargestClipboard;

    // Atoms every X server has from the start.
    private const uint AtomType = 4, IntegerType = 19, StringType = 31, Primary = 1;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly XConnection _connection;
    private readonly Dictionary<string, uint> _atoms;
    private readonly byte _ownerChanged;
    private readonly CancellationTokenSource _closing = new();

    // One conversation with a program there at a time.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly SemaphoreSlim _piece = new(0);
    private TaskCompletionSource<uint>? _converted;

    private readonly Lock _gate = new();
    private Offered? _offered;
    private ushort _taken;
    private uint _since;

    // The text the middle button would paste, and the one it does paste since that was last taken over.
    private Offered? _forMiddleButton, _onMiddleButton;

    private XClipboard(XConnection connection, Dictionary<string, uint> atoms, byte ownerChanged)
    {
        _connection = connection;
        _atoms = atoms;
        _ownerChanged = ownerChanged;
        connection.Happened += OnHappened;
    }

    /// <summary>Raised off the UI thread when a program there has copied something. <see cref="ReadAsync"/> says what.</summary>
    public event Action? Copied;

    /// <summary>Done when the desktop is gone, or the way to it.</summary>
    public Task Ended => _connection.Ended;

    /// <param name="display">Leads to the X server's socket. It is this clipboard's from here on, also when this fails.</param>
    /// <param name="cookie">What the server lets programs in with, or null for one that lets this user in without.</param>
    /// <exception cref="IOException">There is no clipboard to be had there, or it is not that of a whole desktop.</exception>
    public static async Task<XClipboard> OpenAsync(Stream display, byte[]? cookie, CancellationToken cancellation)
    {
        XConnection connection = await XConnection.OpenAsync(display, cookie, cancellation).ConfigureAwait(false);
        try
        {
            if (await connection.IsForWaylandAsync().ConfigureAwait(false)) throw new IOException("The desktop is one with Wayland.");
            string[] names = ["CLIPBOARD", "TARGETS", "TIMESTAMP", "INCR", "ELIO_CLIPBOARD", "UTF8_STRING", "TEXT", PlainUtf8, Plain, GnomeFiles, MateFiles, FileList];
            uint[] numbers = await Task.WhenAll(names.Select(connection.AtomAsync)).ConfigureAwait(false);
            Dictionary<string, uint> atoms = names.Zip(numbers).ToDictionary(pair => pair.First, pair => pair.Second);

            // The server only says who has the clipboard to those that ask to be told.
            const byte AskVersion = 0, Tell = 2;
            const uint NewOwner = 1;
            if (atoms.ContainsValue(0)
                || await connection.FindExtensionAsync("XFIXES").ConfigureAwait(false) is not (byte fixes, byte events)
                || await connection.AskAsync(new XRequest(fixes, AskVersion).Word(5).Word(0)).ConfigureAwait(false) is null)
            {
                throw new IOException("The X server does not say what is copied.");
            }

            foreach (uint selection in (uint[])[atoms["CLIPBOARD"], Primary]) connection.Send(new XRequest(fixes, Tell).Word(connection.Window).Word(selection).Word(NewOwner));

            // Those two are not answered. Once something asked after them is, the server has got to them, and nothing that
            // is copied from here on is missed.
            await connection.OwnsAsync(atoms["CLIPBOARD"]).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return new XClipboard(connection, atoms, events);
        }
        catch (Exception ex)
        {
            connection.Dispose();
            if (ex is IOException or OperationCanceledException) throw;
            throw new IOException(ex.Message, ex);
        }
    }

    // The names under which programs offer a text and files to each other. The first two of files are those of the file
    // managers of GNOME, Cinnamon and Xfce, and of MATE; they say as well whether the files are to be copied or moved.
    private const string PlainUtf8 = "text/plain;charset=utf-8", Plain = "text/plain",
        GnomeFiles = "x-special/gnome-copied-files", MateFiles = "x-special/mate-copied-files", FileList = "text/uri-list";

    // In the order in which they are asked for: the one that says the most first.
    private static readonly string[] FileKinds = [GnomeFiles, MateFiles, FileList], TextKinds = ["UTF8_STRING", PlainUtf8, "STRING"];

    /// <summary>The names under which file managers on Linux take copied files. Some of them take no other form.</summary>
    public static IReadOnlyList<string> FileManagerKinds { get; } = [GnomeFiles, MateFiles];

    /// <summary>What goes by these names, for files that are to be copied.</summary>
    public static byte[] ListForFileManagers(IEnumerable<string> paths) => Encoding.UTF8.GetBytes("copy\n" + string.Join('\n', paths.Select(AddressOf)));

    /// <summary>How large the desktop is.</summary>
    public Task<(int Width, int Height)> ScreenSizeAsync() => _connection.SizeAsync();

    /// <summary>Where the pointer is on it. Null when the desktop is gone.</summary>
    public Task<(int X, int Y)?> PointerAsync() => _connection.PointerAsync();

    /// <summary>Offers a text to the programs there, until one of them copies something. True once they can paste it.</summary>
    public Task<bool> OfferAsync(string text) => text.Length is > 0 and <= Largest ? TakeAsync(new Offered(text, null)) : Task.FromResult(false);

    /// <summary>Offers files to the programs there, until one of them copies something. True once they can paste them.</summary>
    /// <param name="fetch">
    /// Asked off the UI thread whenever a program there wants the files, for their full paths on that computer. They have
    /// to be there by the time it answers. Null means that there are none, and the program is told so.
    /// </param>
    public Task<bool> OfferAsync(Func<CancellationToken, Task<IReadOnlyList<string>?>> fetch) => TakeAsync(new Offered(null, fetch));

    private Task<bool> TakeAsync(Offered offered)
    {
        lock (_gate)
        {
            _offered = offered;
            _forMiddleButton = offered.Text is null ? null : offered;
            _taken = _connection.Own(_atoms["CLIPBOARD"]);
        }

        return _connection.OwnsAsync(_atoms["CLIPBOARD"]);
    }

    /// <summary>
    /// Has the middle button of the mouse paste the text that is offered, unless something was selected there since. This
    /// is for when it is about to be pressed and no sooner, because many programs drop their selection once it is no longer
    /// what that button pastes. Somebody who means to replace what is selected would then add to it instead.
    /// </summary>
    public void OfferToMiddleButton()
    {
        lock (_gate)
        {
            if (_forMiddleButton is null) return;
            (_onMiddleButton, _forMiddleButton) = (_forMiddleButton, null);
            _connection.Own(Primary);
        }
    }

    /// <summary>What a program there has copied. Null when it is nothing that can be pasted here, or from here in the first place.</summary>
    public async Task<DesktopCopy?> ReadAsync(CancellationToken cancellation)
    {
        lock (_gate)
        {
            if (_offered is not null) return null;
        }

        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            uint selection = _atoms["CLIPBOARD"];
            HashSet<uint> targets = await TargetsAsync(selection, cancellation).ConfigureAwait(false);
            foreach (string kind in FileKinds)
            {
                if (!targets.Contains(_atoms[kind])) continue;
                if (await ConvertAsync(selection, kind, cancellation).ConfigureAwait(false) is { } list && PathsIn(Encoding.UTF8.GetString(list)) is { Count: > 0 } files) return new DesktopCopy(null, files);
            }

            if (await TextAsync(selection, targets, cancellation).ConfigureAwait(false) is not { } text) return null;

            // For some years GNOME's file manager wrote the list into a text.
            return text.StartsWith("x-special/nautilus-clipboard\n", StringComparison.Ordinal) && PathsIn(text) is { Count: > 0 } named ? new DesktopCopy(null, named) : new DesktopCopy(text, []);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>The text that is selected there, which the middle button of the mouse pastes without its being copied. Null when there is none.</summary>
    public async Task<string?> ReadSelectedAsync(CancellationToken cancellation)
    {
        await _turn.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await TextAsync(Primary, await TargetsAsync(Primary, cancellation).ConfigureAwait(false), cancellation).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }

    // The forms in which a program hands over what it has.
    private async Task<HashSet<uint>> TargetsAsync(uint selection, CancellationToken cancellation)
    {
        var targets = new HashSet<uint>();
        if (await ConvertAsync(selection, "TARGETS", cancellation).ConfigureAwait(false) is not { } answer) return targets;
        for (int at = 0; at + 4 <= answer.Length; at += 4) targets.Add(XConnection.Word32(answer, at));
        return targets;
    }

    private async Task<string?> TextAsync(uint selection, HashSet<uint> targets, CancellationToken cancellation)
    {
        if (TextKinds.FirstOrDefault(kind => targets.Contains(kind == "STRING" ? StringType : _atoms[kind])) is not { } kind) return null;
        if (await ConvertAsync(selection, kind, cancellation).ConfigureAwait(false) is not { Length: > 0 } text) return null;
        return (kind == "STRING" ? Encoding.Latin1 : Encoding.UTF8).GetString(text).TrimEnd('\0');
    }

    // Has the program that copied something hand it over in one form. What is long comes in pieces: each is put into the
    // property once the one before was taken out, and an empty one ends it.
    private async Task<byte[]?> ConvertAsync(uint selection, string kind, CancellationToken cancellation)
    {
        uint place = _atoms["ELIO_CLIPBOARD"];
        while (_piece.Wait(0))
        {
        }

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closing.Token);
        patience.CancelAfter(Patience);
        var converted = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _converted, converted);
        try
        {
            _connection.Convert(selection, kind == "STRING" ? StringType : _atoms[kind], place);
            if (await converted.Task.WaitAsync(patience.Token).ConfigureAwait(false) != place
                || await _connection.TakeAsync(place, Largest).ConfigureAwait(false) is not { } first) return null;
            if (first.Type != _atoms["INCR"]) return first.Data;

            using var whole = new MemoryStream();
            while (true)
            {
                await _piece.WaitAsync(patience.Token).ConfigureAwait(false);
                if (await _connection.TakeAsync(place, Largest).ConfigureAwait(false) is not { } piece) return null;

                // Word of what was put there before comes after it was taken.
                if (piece.Type == 0) continue;
                if (piece.Data.Length == 0) return whole.ToArray();
                whole.Write(piece.Data);
                if (whole.Length > Largest) return null;
                patience.CancelAfter(Patience);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    private void OnHappened(byte[] what)
    {
        uint At(int at) => XConnection.Word32(what, at);
        byte kind = (byte)(what[0] & 0x7F);
        switch (kind)
        {
            case XConnection.SelectionWanted:
                _ = AnswerAsync(time: At(4), window: At(12), selection: At(16), target: At(20), property: At(24));
                break;

            case XConnection.SelectionConverted:
                Volatile.Read(ref _converted)?.TrySetResult(At(20));
                break;

            case XConnection.PropertyChanged when At(8) == _atoms["ELIO_CLIPBOARD"] && what[16] == 0:
                _piece.Release();
                break;

            case var _ when kind == _ownerChanged:
                uint owner = At(8), selection = At(12);
                lock (_gate)
                {
                    if (owner == _connection.Window && selection != Primary) _since = At(20);

                    // What happened before the server heard that Elio takes the clipboard over is past.
                    if (owner == 0 || owner == _connection.Window || (_offered is not null && (short)(XConnection.Word16(what, 2) - _taken) < 0)) return;
                    if (selection == Primary) _forMiddleButton = null;
                    else _offered = null;
                }

                if (selection != Primary) Copied?.Invoke();
                break;
        }
    }

    // Another program wants what Elio offers, or to know in which forms it can have it.
    private async Task AnswerAsync(uint time, uint window, uint selection, uint target, uint property)
    {
        // Very old programs name no property and mean this one.
        if (property == 0) property = target;

        bool given = false;
        try
        {
            given = await GiveAsync(window, selection, target, property).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // It is told that there is nothing. Pasting again asks again.
        }

        var answer = new byte[32];
        answer[0] = XConnection.SelectionConverted;
        uint[] fields = [time, window, selection, target, given ? property : 0];
        for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(answer.AsSpan(4 + i * 4), fields[i]);
        _connection.SendTo(window, answer);
    }

    private async Task<bool> GiveAsync(uint window, uint selection, uint target, uint property)
    {
        Offered? offered;
        uint since;
        lock (_gate) (offered, since) = (selection == Primary ? _onMiddleButton : _offered, _since);
        if (offered is null) return false;

        bool Give(uint type, ReadOnlySpan<byte> data)
        {
            if (data.Length > _connection.LongestProperty) return false;
            _connection.Put(window, property, type, 8, data);
            return true;
        }

        bool GiveNumbers(uint type, params ReadOnlySpan<uint> numbers)
        {
            var data = new byte[numbers.Length * 4];
            for (int i = 0; i < numbers.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), numbers[i]);
            _connection.Put(window, property, type, 32, data);
            return true;
        }

        uint targets = _atoms["TARGETS"], timestamp = _atoms["TIMESTAMP"];
        if (target == timestamp) return GiveNumbers(IntegerType, since);
        if (offered.Text is { } text)
        {
            uint utf8 = _atoms["UTF8_STRING"];
            if (target == targets) return GiveNumbers(AtomType, targets, timestamp, utf8, _atoms[PlainUtf8], _atoms[Plain], StringType, _atoms["TEXT"]);
            if (target == utf8 || target == _atoms["TEXT"]) return Give(utf8, Encoding.UTF8.GetBytes(text));
            if (target == _atoms[PlainUtf8] || target == _atoms[Plain]) return Give(target, Encoding.UTF8.GetBytes(text));

            // x11vnc asks for the text once a second to pass it on to its viewers, and by this it is known. Elio has it.
            return target == StringType && property != StringType && Give(StringType, Encoding.Latin1.GetBytes(text));
        }

        if (target == targets) return GiveNumbers(AtomType, targets, timestamp, _atoms[GnomeFiles], _atoms[MateFiles], _atoms[FileList]);
        if (target != _atoms[GnomeFiles] && target != _atoms[MateFiles] && target != _atoms[FileList]) return false;
        if (await offered.Fetch!(_closing.Token).ConfigureAwait(false) is not { Count: > 0 } paths) return false;

        return Give(target, target == _atoms[FileList] ? Encoding.UTF8.GetBytes(string.Concat(paths.Select(path => AddressOf(path) + "\r\n"))) : ListForFileManagers(paths));
    }

    internal static string AddressOf(string path) => "file://" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>The files in a list of addresses. What is not a file of that computer, such as a web page, is left out.</summary>
    internal static List<string> PathsIn(string list)
    {
        var paths = new List<string>();
        foreach (string line in list.Split('\n'))
        {
            // The first line can say what to do with the files, and one that starts with # is a remark. Between the
            // slashes there can be the name of the computer.
            string address = line.Trim('\r', '\0', ' ');
            if (!address.StartsWith("file:/", StringComparison.Ordinal)) continue;
            string rest = address["file:".Length..];
            int start = rest.StartsWith("//", StringComparison.Ordinal) ? rest.IndexOf('/', 2) : 0;
            if (start < 0) continue;
            string path = Uri.UnescapeDataString(rest[start..]).TrimEnd('/');
            if (path.Length > 0 && !path.Contains('\0')) paths.Add(path);
        }

        return paths;
    }

    public void Dispose()
    {
        _closing.Cancel();
        _connection.Dispose();
    }

    /// <summary>What Elio has put on the clipboard there: a text, or a way to files.</summary>
    private sealed record Offered(string? Text, Func<CancellationToken, Task<IReadOnlyList<string>?>>? Fetch);
}
