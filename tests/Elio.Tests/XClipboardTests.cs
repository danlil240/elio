using System.Net;
using System.Net.Sockets;
using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>The clipboard of a desktop with X11, against a stand-in for its server with programs that copy and paste.</summary>
public sealed class XClipboardTests
{
    private const string Letters = "Straße ğüşıöç € 你好 🙂\n\tzwei";

    private static CancellationToken Patience => new CancellationTokenSource(Fuzz.Patience).Token;

    // Runs a test against a server that has to have understood all that was asked of it.
    private static async Task RunAsync(Func<XStandIn, XClipboard, Task> test, XStandIn? server = null)
    {
        using XStandIn desktop = server ?? new XStandIn();
        using (XClipboard clipboard = await XClipboard.OpenAsync(desktop.Client, null, Patience)) await test(desktop, clipboard);
        Assert.Empty(desktop.Complaints);
    }

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        long limit = Environment.TickCount64 + (long)Fuzz.Patience.TotalMilliseconds;
        while (!done())
        {
            Assert.True(Environment.TickCount64 < limit, $"Waited in vain for {what}.");
            await Task.Delay(5);
        }
    }

    private static Task<IReadOnlyList<string>?> At(params string[] paths) => Task.FromResult<IReadOnlyList<string>?>(paths);

    [Fact]
    public async Task TheServerLetsInWhoeverHasItsCookie()
    {
        byte[] cookie = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
        using (var desktop = new XStandIn(cookie))
        {
            IOException refused = await Assert.ThrowsAsync<IOException>(() => XClipboard.OpenAsync(desktop.Client, null, Patience));
            Assert.Contains("Authorization required", refused.Message);
        }

        using (var desktop = new XStandIn(cookie)) await Assert.ThrowsAsync<IOException>(() => XClipboard.OpenAsync(desktop.Client, new byte[16], Patience));
        using (var desktop = new XStandIn(cookie))
        using (XClipboard clipboard = await XClipboard.OpenAsync(desktop.Client, cookie, Patience))
        {
            Assert.Equal((1024, 700), await clipboard.ScreenSizeAsync());
            Assert.Equal((500, 300), await clipboard.PointerAsync());
            Assert.Empty(desktop.Complaints);
        }
    }

    [Fact]
    public async Task WhatIsNoXServerIsNotTakenForOne()
    {
        (Stream here, Stream there) = DuplexPipe.Create();
        there.Write("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray());
        there.Dispose();
        await Assert.ThrowsAsync<IOException>(() => XClipboard.OpenAsync(here, null, Patience));

        // One that says nothing at all is waited for only as long as the caller wants to.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var silent = new TcpClient();
        await silent.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var soon = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => XClipboard.OpenAsync(silent.GetStream(), null, soon.Token).WaitAsync(Fuzz.Patience));
    }

    [Fact]
    public Task ATextCanBePastedInEveryFormProgramsAskFor() => RunAsync(async (desktop, clipboard) =>
    {
        Assert.True(await clipboard.OfferAsync(Letters));

        Assert.Equal(["TARGETS", "TIMESTAMP", "UTF8_STRING", "text/plain;charset=utf-8", "text/plain", "STRING", "TEXT"], await desktop.FormsAsync());
        foreach (string form in (string[])["UTF8_STRING", "text/plain;charset=utf-8", "text/plain", "TEXT"]) Assert.Equal(Letters, await desktop.PasteTextAsync(form));
        (string type, byte format, byte[] data) = (await desktop.PasteAsync("STRING"))!.Value;
        Assert.Equal(("STRING", (byte)8, "Straße güsiöç ? ?? ??\n\tzwei"), (type, format, Encoding.Latin1.GetString(data)));
        (type, format, _) = (await desktop.PasteAsync("TIMESTAMP"))!.Value;
        Assert.Equal(("INTEGER", (byte)32), (type, format));

        // What it is not, and what a program that names no place for it gets.
        Assert.Null(await desktop.PasteAsync("image/png"));
        Assert.Null(await desktop.PasteAsync("text/uri-list"));
        Assert.Equal(Letters, Encoding.UTF8.GetString((await desktop.PasteAsync("UTF8_STRING", into: null))!.Value.Data));

        // The next one takes its place.
        Assert.True(await clipboard.OfferAsync("another"));
        Assert.Equal("another", await desktop.PasteTextAsync());
        Assert.False(await clipboard.OfferAsync(string.Empty));
        Assert.False(await clipboard.OfferAsync(new string('x', XClipboard.Largest + 1)));
        Assert.Equal("another", await desktop.PasteTextAsync());
    });

    // It asks once a second, to pass on to its viewers what is copied there, and Elio would get its own text back.
    [Fact]
    public Task X11vncIsNotToldWhatComesFromHere() => RunAsync(async (desktop, clipboard) =>
    {
        await clipboard.OfferAsync("from here");
        Assert.Null(await desktop.PasteAsync("STRING", into: "STRING"));
        Assert.NotNull(await desktop.PasteAsync("STRING"));
    });

    [Fact]
    public async Task ALongTextTakesAServerThatTakesLongRequests()
    {
        string text = string.Concat(Enumerable.Range(0, 60_000).Select(i => $"{i} ğ\n"));
        await RunAsync(async (desktop, clipboard) =>
        {
            await clipboard.OfferAsync(text);
            Assert.Equal(text, await desktop.PasteTextAsync());
        });
        await RunAsync(async (desktop, clipboard) =>
        {
            await clipboard.OfferAsync(text);
            Assert.Null(await desktop.PasteTextAsync());
            await clipboard.OfferAsync(text[..100_000]);
            Assert.Equal(text[..100_000], await desktop.PasteTextAsync());
        }, new XStandIn { TakesLongerOnes = false });
    }

    [Fact]
    public Task FilesAreFetchedEachTimeTheyArePastedAndNotBefore() => RunAsync(async (desktop, clipboard) =>
    {
        int fetched = 0;
        Task<IReadOnlyList<string>?> answer = At("/var/tmp/x/Übersicht 100% #1.txt", "/var/tmp/x/a b");
        Assert.True(await clipboard.OfferAsync(_ =>
        {
            Interlocked.Increment(ref fetched);
            return answer;
        }));

        // To look which forms there are, as for a menu, is not to paste.
        Assert.Equal(["TARGETS", "TIMESTAMP", "x-special/gnome-copied-files", "x-special/mate-copied-files", "text/uri-list"], await desktop.FormsAsync());
        Assert.NotNull(await desktop.PasteAsync("TIMESTAMP"));
        Assert.Null(await desktop.PasteTextAsync());
        Assert.Equal(0, fetched);

        const string First = "file:///var/tmp/x/%C3%9Cbersicht%20100%25%20%231.txt", Second = "file:///var/tmp/x/a%20b";
        Assert.Equal($"copy\n{First}\n{Second}", await desktop.PasteTextAsync("x-special/gnome-copied-files"));
        Assert.Equal($"copy\n{First}\n{Second}", await desktop.PasteTextAsync("x-special/mate-copied-files"));
        Assert.Equal($"{First}\r\n{Second}\r\n", await desktop.PasteTextAsync("text/uri-list"));
        Assert.Equal(3, fetched);

        // Those that could not be sent are not there, and that is said. The next try asks again.
        answer = Task.FromResult<IReadOnlyList<string>?>(null);
        Assert.Null(await desktop.PasteAsync("text/uri-list"));
        answer = At();
        Assert.Null(await desktop.PasteAsync("text/uri-list"));
        answer = Task.FromException<IReadOnlyList<string>?>(new IOException("broken"));
        Assert.Null(await desktop.PasteAsync("text/uri-list"));
        answer = At("/a");
        Assert.Equal("file:///a\r\n", await desktop.PasteTextAsync("text/uri-list"));
    });

    [Fact]
    public Task WhatIsCopiedRightAfterItWasOpenedIsNotMissed() => RunAsync(async (desktop, clipboard) =>
    {
        int copied = 0;
        clipboard.Copied += () => Interlocked.Increment(ref copied);
        desktop.Copy(XCopy.Of(("UTF8_STRING", "at once")));
        await UntilAsync(() => Volatile.Read(ref copied) == 1, "word that something was copied");
        Assert.Equal("at once", (await clipboard.ReadAsync(Patience))?.Text);
    }, new XStandIn { Busy = TimeSpan.FromMilliseconds(100) });

    [Fact]
    public Task WhatProgramsCopyIsRead() => RunAsync(async (desktop, clipboard) =>
    {
        int copied = 0;
        clipboard.Copied += () => Interlocked.Increment(ref copied);
        async Task<DesktopCopy?> CopyAsync(XCopy what)
        {
            int before = Volatile.Read(ref copied);
            desktop.Copy(what);
            await UntilAsync(() => Volatile.Read(ref copied) == before + 1, "word that something was copied");
            return await clipboard.ReadAsync(Patience);
        }

        async Task IsTextAsync(string expected, XCopy what)
        {
            DesktopCopy? read = await CopyAsync(what);
            Assert.Equal((expected, 0), (read?.Text, read?.Files.Count));
        }

        async Task AreFilesAsync(string[] expected, XCopy what)
        {
            DesktopCopy? read = await CopyAsync(what);
            Assert.Null(read?.Text);
            Assert.Equal(expected, read?.Files);
        }

        await IsTextAsync(Letters, XCopy.Of(("STRING", "wrong"), ("UTF8_STRING", Letters), ("text/html", "<b>")));
        await IsTextAsync("ğ", XCopy.Of(("text/plain;charset=utf-8", "ğ\0")));
        await IsTextAsync("für", new XCopy(new Dictionary<string, byte[]> { ["STRING"] = Encoding.Latin1.GetBytes("für") }));

        // Copied or cut, by file managers of all kinds. They offer the names as a text too.
        await AreFilesAsync(["/home/a/ü 1.txt", "/home/a/dir"], XCopy.Of(("UTF8_STRING", "/home/a"), ("text/uri-list", "file:///wrong"), ("x-special/gnome-copied-files", "copy\nfile:///home/a/%C3%BC%201.txt\nfile:///home/a/dir/")));
        await AreFilesAsync(["/m"], XCopy.Of(("x-special/mate-copied-files", "cut\nfile:///m\0")));
        await AreFilesAsync(["/k 1", "/k2"], XCopy.Of(("text/plain", "/k"), ("text/uri-list", "# from here\r\nfile://pc/k%201\r\nfile:/k2\r\nhttps://localtonet.com/a\r\n")));
        await AreFilesAsync(["/old"], XCopy.Of(("UTF8_STRING", "x-special/nautilus-clipboard\ncopy\nfile:///old\n")));

        // A link is a list of addresses too, and here it is the text that counts.
        await IsTextAsync("https://localtonet.com/", XCopy.Of(("text/uri-list", "https://localtonet.com/"), ("UTF8_STRING", "https://localtonet.com/")));

        Assert.Null(await CopyAsync(XCopy.Of(("image/png", "picture"))));
        Assert.Null(await CopyAsync(XCopy.Of(("UTF8_STRING", string.Empty))));
        Assert.Null(await CopyAsync(XCopy.Of()));

        // What comes from here is not read back, and nobody is told of it. Nor is it a copy when a program ends.
        int before = copied;
        await clipboard.OfferAsync("mine");
        Assert.Null(await clipboard.ReadAsync(Patience));
        desktop.Forget();
        Assert.Equal((1024, 700), await clipboard.ScreenSizeAsync());
        Assert.Equal(before, copied);
    });

    [Fact]
    public Task WhatIsLongComesInPieces() => RunAsync(async (desktop, clipboard) =>
    {
        string text = string.Concat(Enumerable.Range(0, 50_000).Select(i => $"{i} ğ\n"));
        desktop.Copy(XCopy.Of(("UTF8_STRING", text)) with { PieceLength = 65_521 });
        Assert.Equal(text, (await clipboard.ReadAsync(Patience))?.Text);

        // Nothing of it is left for the next one.
        desktop.Copy(XCopy.Of(("UTF8_STRING", "short")) with { PieceLength = 2 });
        Assert.Equal("short", (await clipboard.ReadAsync(Patience))?.Text);
        desktop.Copy(XCopy.Of(("UTF8_STRING", "whole")));
        Assert.Equal("whole", (await clipboard.ReadAsync(Patience))?.Text);

        // More than is ever taken, at once and in pieces.
        foreach (int piece in (int[])[0, 1 << 20])
        {
            desktop.Copy(XCopy.Of(("UTF8_STRING", new string('x', XClipboard.Largest + 1))) with { PieceLength = piece });
            Assert.Null(await clipboard.ReadAsync(Patience));
        }
    });

    [Fact]
    public Task AProgramThatDoesNotAnswerIsNotWaitedForWithoutEnd() => RunAsync(async (desktop, clipboard) =>
    {
        desktop.Copy(XCopy.Of(("UTF8_STRING", "never")) with { IsSilent = true });
        using (var soon = new CancellationTokenSource(100)) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => clipboard.ReadAsync(soon.Token));

        // The others can still be asked.
        desktop.Copy(XCopy.Of(("UTF8_STRING", "next")));
        Assert.Equal("next", (await clipboard.ReadAsync(Patience))?.Text);
    });

    [Fact]
    public Task WhoeverCopiesLastHasTheClipboard() => RunAsync(async (desktop, clipboard) =>
    {
        int copied = 0;
        clipboard.Copied += () => Interlocked.Increment(ref copied);
        for (int i = 1; i <= 50; i++)
        {
            // It can be copied there while Elio takes the clipboard over, before the server has heard of that.
            Task<bool> offering = clipboard.OfferAsync("here " + i);
            if (i % 2 == 0) desktop.Copy(XCopy.Of(("UTF8_STRING", "there " + i)));
            await offering;
            if (desktop.IsElios())
            {
                Assert.Null(await clipboard.ReadAsync(Patience));
                Assert.Equal("here " + i, await desktop.PasteTextAsync());
                desktop.Copy(XCopy.Of(("UTF8_STRING", "there " + i)));
            }

            await UntilAsync(() => clipboard.ReadAsync(Patience).Result?.Text == "there " + i, "what was copied last");
        }

        Assert.InRange(copied, 50, 100);
    });

    // Many programs drop their selection when something else is what the middle button pastes. Then pasting would no
    // longer replace what is selected.
    [Fact]
    public Task TheMiddleButtonIsTakenOnlyWhenItIsAboutToBePressed() => RunAsync(async (desktop, clipboard) =>
    {
        clipboard.OfferToMiddleButton();
        await clipboard.OfferAsync("first");
        desktop.Copy(XCopy.Of(("UTF8_STRING", "selected")), "PRIMARY");
        await clipboard.OfferAsync("second");
        Assert.False(desktop.IsElios("PRIMARY"));
        Assert.Equal("selected", await clipboard.ReadSelectedAsync(Patience));

        clipboard.OfferToMiddleButton();
        await clipboard.ScreenSizeAsync();
        Assert.Equal("second", await desktop.PasteTextAsync(selection: "PRIMARY"));

        // It pastes what it did before until it is pressed again.
        await clipboard.OfferAsync("third");
        Assert.Equal("second", await desktop.PasteTextAsync(selection: "PRIMARY"));

        // What is selected there after that is what it pastes.
        desktop.Copy(XCopy.Of(("UTF8_STRING", "selected again")), "PRIMARY");
        await clipboard.ScreenSizeAsync();
        clipboard.OfferToMiddleButton();
        await clipboard.ScreenSizeAsync();
        Assert.False(desktop.IsElios("PRIMARY"));
        Assert.Equal("third", await desktop.PasteTextAsync());

        // Files are not pasted by it.
        await clipboard.OfferAsync("fourth");
        await clipboard.OfferAsync(_ => At("/a"));
        clipboard.OfferToMiddleButton();
        await clipboard.ScreenSizeAsync();
        Assert.False(desktop.IsElios("PRIMARY"));
    });

    // Its X server has a clipboard of its own, which the programs of the desktop do not look at.
    [Fact]
    public async Task ADesktopWithWaylandIsNoneOfThese()
    {
        foreach (XStandIn wayland in (XStandIn[])[new() { IsXwayland = true }, new() { Screen = "XWAYLAND0" }])
            using (wayland) await Assert.ThrowsAsync<IOException>(() => XClipboard.OpenAsync(wayland.Client, null, Patience));
        using (var mute = new XStandIn { SaysWhatIsCopied = false }) await Assert.ThrowsAsync<IOException>(() => XClipboard.OpenAsync(mute.Client, null, Patience));
        await RunAsync(async (desktop, clipboard) => Assert.True(await clipboard.OfferAsync("text")), new XStandIn { Screen = "HDMI-1" });
    }

    [Fact]
    public async Task ItEndsWithTheDesktop()
    {
        using var desktop = new XStandIn();
        using XClipboard clipboard = await XClipboard.OpenAsync(desktop.Client, null, Patience);
        desktop.Copy(XCopy.Of(("UTF8_STRING", "never")) with { IsSilent = true });
        Assert.False(clipboard.Ended.IsCompleted);
        desktop.Dispose();

        await clipboard.Ended.WaitAsync(Fuzz.Patience);
        Assert.False(await clipboard.OfferAsync("text"));
        Assert.Null(await clipboard.PointerAsync());
        Assert.Equal((0, 0), await clipboard.ScreenSizeAsync());
        clipboard.OfferToMiddleButton();
    }

    // Reading has a thread of its own, and an exception that nobody takes there ends the whole program.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhateverGoesWrongOnTheWayThere_EndsTheClipboardAndNothingElse(bool reading)
    {
        using var desktop = new XStandIn();
        var way = new FaultyWay(desktop.Client);
        using XClipboard clipboard = await XClipboard.OpenAsync(way, null, Patience);
        if (reading) way.FailsToRead = true;
        else way.FailsToWrite = true;

        Assert.Null(await clipboard.PointerAsync().WaitAsync(Fuzz.Patience));
        await clipboard.Ended.WaitAsync(Fuzz.Patience);
        Assert.False(await clipboard.OfferAsync("text"));
    }

    [Theory]
    [InlineData("/a/b.txt", "file:///a/b.txt")]
    [InlineData("/a b/100% #1?.txt", "file:///a%20b/100%25%20%231%3F.txt")]
    [InlineData("/ğ/二/🙂", "file:///%C4%9F/%E4%BA%8C/%F0%9F%99%82")]
    [InlineData("/a'\"&=+", "file:///a%27%22%26%3D%2B")]
    public void AFileHasAnAddressAndIsFoundByIt(string path, string address)
    {
        Assert.Equal(address, XClipboard.AddressOf(path));
        Assert.Equal([path], XClipboard.PathsIn(address));
    }

    [Theory]
    [InlineData("")]
    [InlineData("copy")]
    [InlineData("file://")]
    [InlineData("file:///")]
    [InlineData("file://computer")]
    [InlineData("file:relative")]
    [InlineData("file:///a%00b")]
    [InlineData("#file:///a")]
    [InlineData("sftp://computer/a")]
    public void WhatIsNoFileOfTheDesktopIsLeftOut(string list) => Assert.Empty(XClipboard.PathsIn(list));

    /// <summary>A way to a server that ends with an exception no connection is known for, and cannot be closed cleanly either.</summary>
    private sealed class FaultyWay(Stream inner) : Stream
    {
        public volatile bool FailsToRead, FailsToWrite;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            return FailsToRead ? throw new ArgumentOutOfRangeException(nameof(count)) : read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailsToWrite) throw new ArgumentOutOfRangeException(nameof(count));
            inner.Write(buffer, offset, count);
        }

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!disposing) return;
            inner.Dispose();
            if (FailsToRead || FailsToWrite) throw new ArgumentOutOfRangeException(nameof(disposing));
        }
    }
}
