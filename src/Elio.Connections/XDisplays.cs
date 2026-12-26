using System.Globalization;
using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>A desktop that is shown, as far as it takes to tell it from the others on its computer.</summary>
/// <param name="Size">How large it is now.</param>
/// <param name="Pointer">Where its pointer was last put.</param>
/// <param name="Point">Puts its pointer somewhere, soon.</param>
public sealed record ShownDesktop(Func<(int Width, int Height)> Size, Func<(int X, int Y)> Pointer, Action<int, int> Point);

/// <summary>
/// The desktops with X11 on a computer reached over SSH, as far as the user who is logged in there may use them. What a
/// VNC server on a Linux computer shows is one of them.
/// </summary>
internal static class XDisplays
{
    // Each X server listens on a socket with the number of its display in the name.
    private const string Socket = "/tmp/.X11-unix/X";

    // A home folder that many computers share has cookies for the displays of all of them.
    private const int MostDisplays = 8, MostCookies = 5;

    // Names the computer and its X servers, and shows the files with the cookies this user's programs get in with. Every
    // login manager keeps that file somewhere else, so where it is is taken from the programs that already run. XQuartz on
    // a Mac follows the Mac's own pointer, but has another clipboard. It holds no single quote, so it can be wrapped in
    // them for any login shell.
    private const string Look =
        "[ \"$(uname)\" = Darwin ] && exit; echo \"host $(uname -n)\"; " +
        "for s in /tmp/.X11-unix/X*; do [ -S \"$s\" ] && echo \"display ${s##*/X}\"; done; " +
        "{ echo \"$HOME/.Xauthority\"; for e in /proc/[0-9]*/environ; do [ -O \"$e\" ] && cat \"$e\"; done | tr \"\\000\" \"\\n\" | sed -n \"s/^XAUTHORITY=//p\"; } 2>/dev/null | sort -u | " +
        "while IFS= read -r f; do [ -f \"$f\" ] && [ -r \"$f\" ] && echo cookies && od -An -v -tx1 \"$f\"; done";

    /// <summary>What the computer said to that.</summary>
    /// <param name="Host">The computer's own name.</param>
    /// <param name="Displays">The numbers of the displays.</param>
    /// <param name="Cookies">The files with the cookies, as they are.</param>
    internal sealed record Found(string Host, IReadOnlyList<int> Displays, IReadOnlyList<byte[]> Cookies);

    /// <summary>Opens the clipboard of the desktop that a VNC server shows.</summary>
    /// <param name="port">Where the VNC server listens. By custom that is 5900 and the number of the display.</param>
    /// <returns>Null when there is no such display, or this user may not use it.</returns>
    public static async Task<XClipboard?> OpenClipboardAsync(SshClient server, int port, ShownDesktop shown, CancellationToken cancellation)
    {
        Found found = await FindAsync(server, cancellation).ConfigureAwait(false);
        foreach (int display in found.Displays.OrderBy(number => number != port - DesktopLogin.UsualVncPort).ThenBy(number => number).Take(MostDisplays))
        {
            // Without a cookie an X server lets in those it was told to, which can be all programs of this user.
            foreach (byte[]? cookie in CookiesFor(found, display).Take(MostCookies).Append(null))
            {
                Stream socket;
                try
                {
                    socket = await Task.Run(() => server.OpenLocalSocket(Socket + display.ToString(CultureInfo.InvariantCulture)), cancellation).ConfigureAwait(false);
                }
                catch (SshException) when (server.IsConnected)
                {
                    // Nothing listens there any more, or this server opens no sockets for anyone.
                    break;
                }

                XClipboard clipboard;
                try
                {
                    clipboard = await XClipboard.OpenAsync(socket, cookie, cancellation).ConfigureAwait(false);
                }
                catch (IOException) when (server.IsConnected)
                {
                    continue;
                }

                try
                {
                    if (await IsAsLargeAsync(clipboard, shown, cancellation).ConfigureAwait(false)
                        && await FollowsAsync(clipboard, shown, cancellation).ConfigureAwait(false)) return clipboard;
                }
                catch (OperationCanceledException)
                {
                    clipboard.Dispose();
                    throw;
                }

                clipboard.Dispose();
                break;
            }
        }

        return null;
    }

    internal static async Task<Found> FindAsync(SshClient server, CancellationToken cancellation)
    {
        using SshCommand command = server.CreateCommand("sh -c '" + Look + "'");
        await command.ExecuteAsync(cancellation).ConfigureAwait(false);
        return Read(command.Result);
    }

    // A desktop can be given another size just when it was opened, and is told so on both ways at its own time.
    private static async Task<bool> IsAsLargeAsync(XClipboard clipboard, ShownDesktop shown, CancellationToken cancellation)
    {
        for (int i = 0; i < 6; i++)
        {
            if (await clipboard.ScreenSizeAsync().ConfigureAwait(false) == shown.Size()) return true;
            await Task.Delay(300, cancellation).ConfigureAwait(false);
        }

        return false;
    }

    // Several desktops of a computer can have the same size. The pointer is moved by a pixel on the one that is shown, and
    // only there the display's own pointer moves along.
    internal static async Task<bool> FollowsAsync(XClipboard clipboard, ShownDesktop shown, CancellationToken cancellation)
    {
        if (await clipboard.PointerAsync().ConfigureAwait(false) is not (int x, int y)) return false;
        int beside = x == 0 ? 1 : x - 1;
        if (shown.Pointer() == (beside, y)) beside = x + 1;
        shown.Point(beside, y);
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(100, cancellation).ConfigureAwait(false);

            // Whoever uses the mouse meanwhile moves it on.
            if (await clipboard.PointerAsync().ConfigureAwait(false) is not { } now || now == (x, y) || now != shown.Pointer()) continue;
            if (now == (beside, y)) shown.Point(x, y);
            return true;
        }

        return false;
    }

    /// <summary>The cookies for a display, those that name this very computer first.</summary>
    internal static IEnumerable<byte[]> CookiesFor(Found found, int display) =>
        found.Cookies
            .SelectMany(file => X11Display.Cookies(file, display))
            .OrderBy(cookie => cookie.Host != found.Host)
            .Select(cookie => cookie.Value)
            .DistinctBy(Convert.ToHexString);

    internal static Found Read(string output)
    {
        string host = string.Empty;
        var displays = new List<int>();
        var files = new List<List<byte>>();
        foreach (string line in output.Split('\n').Select(line => line.Trim()))
        {
            if (line.StartsWith("host ", StringComparison.Ordinal))
            {
                host = line[5..];
            }
            else if (line.StartsWith("display ", StringComparison.Ordinal))
            {
                if (int.TryParse(line.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int number)) displays.Add(number);
            }
            else if (line == "cookies")
            {
                files.Add([]);
            }
            else if (files.Count > 0)
            {
                foreach (string pair in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (byte.TryParse(pair, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte value)) files[^1].Add(value);
            }
        }

        return new Found(host, displays, [.. files.Select(file => file.ToArray())]);
    }
}
