using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>Which desktops with X11 a computer has, what lets a program in there, and which of them is the one that is shown.</summary>
public sealed class XDisplaysTests
{
    private static byte[] Field(string text) => Field(Encoding.UTF8.GetBytes(text));

    private static byte[] Field(byte[] value) => [(byte)(value.Length >> 8), (byte)value.Length, .. value];

    private static byte[] Cookie(byte value) => [.. Enumerable.Repeat(value, 16)];

    // A record of an authority file, as xauth writes it.
    private static byte[] Entry(string host, string display, byte cookie, string method = "MIT-MAGIC-COOKIE-1") =>
        [1, 0, .. Field(host), .. Field(display), .. Field(method), .. Field(Cookie(cookie))];

    private static string Dump(byte[] file) => string.Concat(file.Chunk(16).Select(line => " " + string.Join(' ', line.Select(b => b.ToString("x2"))) + "\n"));

    [Fact]
    public void WhatTheComputerSaysIsRead()
    {
        byte[] first = Entry("pc", "0", 1), second = [.. Entry("pc", "10", 2), .. Entry("other", "0", 3)];

        // The server may greet whoever comes, and a folder can hold sockets with names of any kind.
        XDisplays.Found found = XDisplays.Read($"Welcome!\nhost pc\ndisplay 0\ndisplay 10\ndisplay x\ndisplay -1\ncookies\n{Dump(first)}cookies\ncookies\n{Dump(second)}");

        Assert.Equal("pc", found.Host);
        Assert.Equal([0, 10], found.Displays);
        Assert.Equal([first, [], second], found.Cookies);

        found = XDisplays.Read("sh: not found\r\n");
        Assert.Equal((string.Empty, 0, 0), (found.Host, found.Displays.Count, found.Cookies.Count));
    }

    [Fact]
    public void TheCookiesOfThisVeryComputerComeFirst()
    {
        byte[] home = [.. Entry("other", "0", 1), .. Entry("pc", "1", 2), .. Entry("pc", "0", 3), .. Entry("pc", "0", 9, "XDM-AUTHORIZATION-1")];

        // GNOME's login screen leaves the number out, which stands for any.
        byte[] login = [.. Entry("pc", "", 4), .. Entry("pc", "0", 3)];
        var found = new XDisplays.Found("pc", [0, 1], [home, login, [1, 0, 0]]);

        Assert.Equal([Cookie(3), Cookie(4), Cookie(1)], XDisplays.CookiesFor(found, 0));
        Assert.Equal([Cookie(2), Cookie(4)], XDisplays.CookiesFor(found, 1));
        Assert.Equal([Cookie(4)], XDisplays.CookiesFor(found, 7));

        // One that ends in the middle gives what is whole in it.
        for (int length = 0; length < home.Length; length++) Assert.InRange(X11Display.Cookies(home.AsSpan(0, length), 0).Count, 0, 2);
        Assert.Equal(Cookie(1), X11Display.FindCookie(home, 0));
        Assert.Null(X11Display.FindCookie(home, 7));
    }

    // Two desktops of a computer can have the same size.
    [Fact]
    public async Task TheDesktopThatIsShownIsKnownByItsPointer()
    {
        using var shown = new XStandIn();
        using var other = new XStandIn();
        CancellationToken patience = new CancellationTokenSource(Fuzz.Patience).Token;
        using XClipboard its = await XClipboard.OpenAsync(shown.Client, null, patience), another = await XClipboard.OpenAsync(other.Client, null, patience);
        (int X, int Y) put = (0, 0);
        var desktop = new ShownDesktop(() => (1024, 700), () => put, (x, y) =>
        {
            put = (x, y);
            shown.Pointer = ((short)x, (short)y);
        });

        foreach ((short X, short Y) at in ((short, short)[])[(500, 300), (0, 0), (1023, 699)])
        {
            shown.Pointer = at;
            Assert.True(await XDisplays.FollowsAsync(its, desktop, patience));
            Assert.Equal(at, shown.Pointer);
        }

        Assert.False(await XDisplays.FollowsAsync(another, desktop, patience));
        Assert.Equal((500, 300), other.Pointer);

        // Somebody moves it all the time.
        bool moves = true;
        var busy = new ShownDesktop(() => (1024, 700), () => put, (_, _) => { });
        Task moving = Task.Run(async () =>
        {
            for (int i = 0; Volatile.Read(ref moves); i++)
            {
                desktop.Point(100 + i % 50, 200);
                await Task.Delay(150);
            }
        });
        Assert.True(await XDisplays.FollowsAsync(its, busy, patience));
        moves = false;
        await moving;

        // A desktop that is gone is not the one.
        shown.Dispose();
        await its.Ended.WaitAsync(patience);
        Assert.False(await XDisplays.FollowsAsync(its, desktop, patience));
    }
}
