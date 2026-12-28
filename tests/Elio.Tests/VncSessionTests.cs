using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>A desktop over VNC, against a stand-in for the server: what is shown, what is sent, and how it ends.</summary>
public sealed class VncSessionTests
{
    private const int NewSize = -223, PointerShape = -239, KeysByPlace = -258, NewScreens = -308;

    private const string Red = "FF0000FF", Green = "00FF00FF", Black = "000000FF";

    // Runs a session against a script. The script starts where the server knows what the viewer wants, with its first
    // request for a picture still to be answered.
    private static async Task RunAsync(Func<VncStandIn.Visitor, VncSession, Task> script, Func<VncTarget, VncTarget>? with = null, int width = 40, int height = 30, string name = "desk", Action<VncSession>? before = null)
    {
        using var server = new VncStandIn();
        var opened = new TaskCompletionSource<VncSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task serving = server.ServeAsync(async visitor =>
        {
            await visitor.WelcomeAsync(width, height, name);
            VncSession session = await opened.Task;
            await visitor.NextAsync(3);
            await script(visitor, session);
        });

        VncTarget target = server.Target with { AllowUnprotected = true };
        VncSession session = await VncConnector.ConnectAsync(with is null ? target : with(target), VncStandIn.Patience);
        try
        {
            before?.Invoke(session);
            session.Start();
            opened.SetResult(session);
            await serving;
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static Rfb Whole(int width, int height, string colour) =>
        new Rfb().Update(1).Rect(0, 0, width, height, VncDecoder.Raw).Raw([.. Enumerable.Repeat(Convert.FromHexString(colour), width * height).SelectMany(pixel => pixel)]);

    private sealed record Frame(byte[] Pixels, int Width, int Height, RdpRect Changed)
    {
        public string At(int x, int y) => Convert.ToHexString(Pixels, (y * Width + x) * 4, 4);
    }

    // Waits for the next picture and takes it as the view would.
    private static async Task<Frame> TakeAsync(VncSession session)
    {
        Frame? taken = null;
        long until = Environment.TickCount64 + (long)Fuzz.Patience.TotalMilliseconds;
        while (taken is null)
        {
            Assert.InRange(Environment.TickCount64, 0, until);
            session.ReadFrame((pixels, width, height, changed) => taken = new Frame(pixels.ToArray(), width, height, changed));
            if (taken is null) await Task.Delay(5);
        }

        return taken;
    }

    private static async Task<Exception?> EndAsync(VncSession session)
    {
        try
        {
            await session.Completion.WaitAsync(Fuzz.Patience);
            return null;
        }
        catch (Exception ex) when (ex is not TimeoutException || session.Completion.IsFaulted)
        {
            return ex;
        }
    }

    [Fact]
    public async Task TheViewerSaysWhatItWantsAndShowsWhatComes()
    {
        using var server = new VncStandIn();
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task serving = server.ServeAsync(async visitor =>
        {
            await visitor.WelcomeAsync(40, 30);

            // Four bytes a pixel whose first three are red, green and blue.
            Assert.Equal([0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 0, 8, 16, 0, 0, 0], await visitor.NextAsync());

            byte[] encodings = await visitor.NextAsync();
            Assert.Equal(2, encodings[0]);
            int[] asked = [.. Enumerable.Range(0, (encodings.Length - 4) / 4).Select(i => BinaryPrimitives.ReadInt32BigEndian(encodings.AsSpan(4 + i * 4)))];
            Assert.Equal([1, 16, 5, 2, 0, NewSize, NewScreens, PointerShape, KeysByPlace], asked);

            // All of it first, and from then on only what changes.
            Assert.Equal([3, 0, 0, 0, 0, 0, 0, 40, 0, 30], await visitor.NextAsync());
            await visitor.SendAsync(Whole(40, 30, Red));
            Assert.Equal([3, 1, 0, 0, 0, 0, 0, 40, 0, 30], await visitor.NextAsync());
            await taken.Task;
            await visitor.SendAsync(new Rfb().Update(2).Rect(3, 4, 2, 1, VncDecoder.Raw).Pixels(2, 0, 255, 0).Rect(10, 8, 1, 1, VncDecoder.Raw).Pixels(1, 0, 255, 0));
            Assert.Equal(3, (await visitor.NextAsync())[0]);
        });

        await using VncSession session = await VncConnector.ConnectAsync(server.Target with { AllowUnprotected = true }, VncStandIn.Patience);
        int news = 0;
        session.FrameChanged += () => Interlocked.Increment(ref news);
        session.Start();
        session.Start();

        Frame first = await TakeAsync(session);
        Assert.Equal((40, 30, new RdpRect(0, 0, 40, 30)), (first.Width, first.Height, first.Changed));
        Assert.Equal(Red, first.At(39, 29));
        taken.SetResult();

        Frame second = await TakeAsync(session);
        Assert.Equal(new RdpRect(3, 4, 8, 5), second.Changed);
        Assert.Equal((Green, Green, Red), (second.At(4, 4), second.At(10, 8), second.At(9, 8)));
        await serving;
        Assert.InRange(news, 1, 2);
        Assert.Null(await EndAsync(session));
    }

    [Fact]
    public Task AViewThatFallsBehindIsNotSentMore() => RunAsync(async (visitor, session) =>
    {
        // The next one is asked for while the view still takes the first, and after that no more until it has.
        await visitor.SendAsync(Whole(40, 30, Red));
        await visitor.NextAsync(3);
        await visitor.SendAsync(Whole(40, 30, Green));
        Task<byte[]> next = visitor.NextAsync(3);
        await Task.Delay(200);
        Assert.False(next.IsCompleted);

        Assert.Equal(Green, (await TakeAsync(session)).At(0, 0));
        Assert.Equal(1, (await next)[1]);
    });

    [Fact]
    public Task AnUpdateWithoutAPictureShowsNone() => RunAsync(async (visitor, session) =>
    {
        // What a server says first about its screens and keys is no reason to show a black desktop.
        await visitor.SendAsync(new Rfb().Update(2).Rect(0, 0, 50, 30, NewScreens).U8(1, 0, 0, 0).U32(7).U16(0, 0, 50, 30).U32(3).Rect(0, 0, 0, 0, KeysByPlace));
        Assert.Equal([3, 0, 0, 0, 0, 0, 0, 50, 0, 30], await visitor.NextAsync(3));
        bool shown = false;
        session.ReadFrame((_, _, _, _) => shown = true);
        Assert.False(shown);

        await visitor.SendAsync(new Rfb().Update(1).Rect(1, 1, 1, 1, VncDecoder.Raw).Pixels(1, 255, 0, 0));
        Frame frame = await TakeAsync(session);
        Assert.Equal((50, 30, new RdpRect(0, 0, 50, 30)), (frame.Width, frame.Height, frame.Changed));
        Assert.Equal((Red, Black), (frame.At(1, 1), frame.At(2, 2)));
    });

    [Fact]
    public Task TheScreenMayChangeItsSizeInTheMiddleOfAnUpdate() => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(Whole(40, 30, Red));
        await visitor.NextAsync(3);
        await visitor.SendAsync(new Rfb().Update(3)
            .Rect(0, 0, 40, 30, VncDecoder.Raw).Pixels(40 * 30, 0, 255, 0)
            .Rect(0, 0, 20, 60, NewSize)
            .Rect(19, 59, 1, 1, VncDecoder.Raw).Pixels(1, 255, 0, 0));

        // The first picture was not taken, and what was new of it lies partly outside of the new one.
        await Task.Delay(100);
        Frame frame = await TakeAsync(session);
        while (frame.Width == 40) frame = await TakeAsync(session);
        Assert.Equal((20, 60, new RdpRect(0, 0, 20, 60)), (frame.Width, frame.Height, frame.Changed));
        Assert.Equal((Green, Black, Red), (frame.At(19, 29), frame.At(0, 30), frame.At(19, 59)));

        // All of the new one is asked for.
        Assert.Equal([3, 0, 0, 0, 0, 0, 0, 20, 0, 60], await visitor.NextAsync(3));
    });

    [Fact]
    public Task ARectangleIsHeldAgainstTheSizeTheScreenHasByThen() => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(new Rfb().Update(2).Rect(0, 0, 20, 20, NewSize).Rect(0, 0, 40, 30, VncDecoder.Raw).Pixels(40 * 30, 0, 255, 0));
        Assert.IsType<VncException>(await EndAsync(session));
    });

    [Theory]
    [InlineData(20000, 100)]
    [InlineData(65535, 65535)]
    public Task AScreenCannotGrowWithoutABound(int width, int height) => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, width, height, NewSize));
        Assert.Contains(width.ToString(System.Globalization.CultureInfo.CurrentCulture), Assert.IsType<VncException>(await EndAsync(session)).Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task AScreenCannotChangeItsSizeOverAndOver() => RunAsync(async (visitor, session) =>
    {
        // Two new pictures are made for every 24 bytes of this. It ends by how many there were, so small ones do: over large
        // ones a busy Mac took longer than anything here waits.
        var update = new Rfb().Update(65535);
        for (int i = 0; i < 100; i++) update.Rect(0, 0, 400 + i % 2, 400, NewSize);
        await visitor.SendAsync(update);
        Assert.IsType<VncException>(await EndAsync(session));
    });

    [Fact]
    public Task AnotherSizeIsAskedForOnceTheServerSaysItCan() => RunAsync(async (visitor, session) =>
    {
        session.Resize(801, 600);
        await visitor.SendAsync(Whole(40, 30, Red));
        Assert.Equal(3, (await visitor.NextAsync())[0]);

        // Now it says so, and what was wanted before is asked for: one screen, by the number and the flags it has.
        await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, 40, 30, NewScreens).U8(2, 0, 0, 0).U32(7).U16(0, 0, 40, 30).U32(3).Raw(new byte[16]));
        Assert.Equal(new Rfb().U8(251, 0).U16(800, 600).U8(1, 0).U32(7).U16(0, 0, 800, 600).U32(3).Bytes, await visitor.NextAsync(251));

        // It refuses and keeps its own. The size that comes with that is the one it was asked for.
        await visitor.SendAsync(new Rfb().Update(1).Rect(1, 1, 800, 600, NewScreens).U8(1, 0, 0, 0).U32(7).U16(0, 0, 40, 30).U32(3));
        await visitor.SendAsync(Whole(40, 30, Green));
        Frame frame = await TakeAsync(session);
        while (frame.At(0, 0) != Green) frame = await TakeAsync(session);
        Assert.Equal((40, 30), (frame.Width, frame.Height));

        // Asked for again, it agrees.
        session.Resize(400, 300);
        await visitor.NextAsync(251);
        await visitor.SendAsync(new Rfb().Update(2).Rect(1, 0, 400, 300, NewScreens).U8(1, 0, 0, 0).U32(7).U16(0, 0, 400, 300).U32(3).Rect(399, 299, 1, 1, VncDecoder.Raw).Pixels(1, 255, 0, 0));
        frame = await TakeAsync(session);
        Assert.Equal((400, 300), (frame.Width, frame.Height));
        Assert.Equal(Red, frame.At(399, 299));

        // The size it has is nothing to ask for.
        session.Resize(400, 300);
        session.Key(0x1E, pressed: true);
        byte[] next = await visitor.NextAsync();
        while (next[0] == 3) next = await visitor.NextAsync();
        Assert.Equal(4, next[0]);
    });

    [Fact]
    public Task ThePointerGoesOutAsOneMessageForWhereItIsAndWhatIsPressed() => RunAsync(async (visitor, session) =>
    {
        session.MouseMove(5, 6);
        Assert.Equal([5, 0, 0, 5, 0, 6], await visitor.NextAsync(5));

        // The same place is no news, and the side buttons have no number in VNC.
        session.MouseMove(5, 6);
        session.MouseButton(RdpPointerButton.X1, pressed: true);
        session.MouseButton(RdpPointerButton.Left, pressed: true);
        Assert.Equal([5, 1, 0, 5, 0, 6], await visitor.NextAsync(5));
        session.MouseMove(-50, 5000);
        Assert.Equal([5, 1, 0, 0, 0, 29], await visitor.NextAsync(5));
        session.MouseButton(RdpPointerButton.Right, pressed: true);
        Assert.Equal([5, 5, 0, 0, 0, 29], await visitor.NextAsync(5));
        session.MouseButton(RdpPointerButton.Middle, pressed: true);
        Assert.Equal(7, (await visitor.NextAsync(5))[1]);
        session.MouseButton(RdpPointerButton.Left, pressed: false);
        Assert.Equal(6, (await visitor.NextAsync(5))[1]);
        session.ReleaseAll();
        Assert.Equal(0, (await visitor.NextAsync(5))[1]);

        // A notch of the wheel is a button pressed and let go of. Less than one waits for the rest.
        session.Wheel(vertical: true, 60);
        session.Wheel(vertical: true, 60);
        Assert.Equal((8, 0), ((await visitor.NextAsync(5))[1], (await visitor.NextAsync(5))[1]));
        session.Wheel(vertical: true, -240);
        foreach (int buttons in new[] { 16, 0, 16, 0 }) Assert.Equal(buttons, (await visitor.NextAsync(5))[1]);
        session.Wheel(vertical: false, 120);
        Assert.Equal((64, 0), ((await visitor.NextAsync(5))[1], (await visitor.NextAsync(5))[1]));
        session.Wheel(vertical: false, -120);
        Assert.Equal((32, 0), ((await visitor.NextAsync(5))[1], (await visitor.NextAsync(5))[1]));
    });

    [Fact]
    public Task KeysGoOutByWhatTheyType() => RunAsync(async (visitor, session) =>
    {
        // Even to a server that would take them by their place: it would read the place by a keyboard of its own.
        await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, 0, 0, KeysByPlace));
        await visitor.NextAsync(3);

        IRdpSession keyboard = session;
        keyboard.Key(0x1E, "ğ", pressed: true);
        Assert.Equal([4, 1, 0, 0, 1, 0, 1, 0x1F], await visitor.NextAsync(4));
        keyboard.Key(0x1E, null, pressed: false);
        Assert.Equal([4, 0, 0, 0, 1, 0, 1, 0x1F], await visitor.NextAsync(4));

        // An accent that types nothing yet is not sent, nor is letting go of it.
        keyboard.Key(0x29, string.Empty, pressed: true);
        keyboard.Key(0x29, pressed: false);
        keyboard.Key(0x1D, pressed: true);
        Assert.Equal([4, 1, 0, 0, 0, 0, 0xFF, 0xE3], await visitor.NextAsync(4));
        keyboard.ReleaseAll();
        Assert.Equal([4, 0, 0, 0, 0, 0, 0xFF, 0xE3], await visitor.NextAsync(4));

        keyboard.Text("é\n\u0001€");
        foreach (uint keysym in new uint[] { 0xE9, 0xFF0D, 0x010020AC })
        {
            Assert.Equal(new Rfb().U8(4, 1, 0, 0).U32(keysym).Bytes, await visitor.NextAsync(4));
            Assert.Equal(new Rfb().U8(4, 0, 0, 0).U32(keysym).Bytes, await visitor.NextAsync(4));
        }
    });

    private const int Control = 0x1D, Shift = 0x2A, V = 0x2F, B = 0x30, Insert = 0xE052;

    // The next keys and clicks that go out: +76 for a V that is pressed, @1 for the left button.
    private static async Task<string> InputAsync(VncStandIn.Visitor visitor, int count)
    {
        var input = new List<string>();
        while (input.Count < count)
        {
            byte[] message = await visitor.NextAsync();
            if (message[0] == 4) input.Add((message[1] == 0 ? "-" : "+") + BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(4)).ToString("X"));
            if (message[0] == 5) input.Add("@" + message[1]);
        }

        return string.Join(' ', input);
    }

    private static void Tap(VncSession session, int key, string? symbol = null)
    {
        session.Key(key, symbol, pressed: true);
        session.Key(key, symbol, pressed: false);
    }

    [Fact]
    public Task AKeyThatPastesWaitsForWhatItPastes_AndWhatIsTypedAfterItWaitsToo() => RunAsync(async (visitor, session) =>
    {
        int asked = 0;
        session.Pasting = () =>
        {
            asked++;
            return VncPasteKey.Waits;
        };

        session.Key(Control, pressed: true);
        Tap(session, V, "v");
        session.Key(Control, pressed: false);
        Tap(session, B, "b");
        session.MouseButton(RdpPointerButton.Left, pressed: true);
        session.MouseButton(RdpPointerButton.Left, pressed: false);
        session.Wheel(vertical: true, 120);
        session.Text("c");
        Assert.Equal((1, 0), (asked, session.Presses));
        session.Paste();
        Assert.Equal("+FFE3 +76 -76 -FFE3 +62 -62 @1 @0 @8 @0 +63 -63", await InputAsync(visitor, 12));
        Assert.Equal(2, session.Presses);

        // Once is enough.
        session.Paste();
        Tap(session, B, "b");
        Assert.Equal("+62 -62", await InputAsync(visitor, 2));
    });

    [Fact]
    public Task WhatIsTypedAfterAKeyThatPastesCanGoAheadOfIt() => RunAsync(async (visitor, session) =>
    {
        session.Pasting = () => VncPasteKey.Waits;
        session.Key(Control, pressed: true);
        session.Key(Shift, pressed: true);
        Tap(session, V, "V");
        session.Key(Shift, pressed: false);
        session.Key(Control, pressed: false);
        session.LetOthersPass();
        Assert.Equal("+FFE3 +FFE1 -FFE1 -FFE3", await InputAsync(visitor, 4));
        Tap(session, B, "b");
        Assert.Equal("+62 -62", await InputAsync(visitor, 2));

        // The keys it was pressed with are pressed again for it, and only those that are not held any more.
        session.Key(Shift, pressed: true);
        session.Paste();
        Assert.Equal("+FFE1 +FFE3 +56 -56 -FFE3", await InputAsync(visitor, 5));
        session.Key(Shift, pressed: false);
        Assert.Equal("-FFE1", await InputAsync(visitor, 1));

        // One that waits for something that never comes holds nothing up.
        session.Key(Control, pressed: true);
        Tap(session, V, "v");
        session.ReleaseAll();
        session.LetOthersPass();
        Tap(session, B, "b");
        Assert.Equal("+FFE3 -FFE3 +62 -62", await InputAsync(visitor, 4));
    });

    [Fact]
    public Task AKeyThatPastesGoesOutLikeAnyOther_OrNotAtAll() => RunAsync(async (visitor, session) =>
    {
        VncPasteKey what = VncPasteKey.Goes;
        session.Pasting = () => what;
        session.Key(Control, pressed: true);
        Tap(session, V, "v");
        what = VncPasteKey.IsDropped;
        Tap(session, V, "v");
        Tap(session, B, "b");
        session.Key(Control, pressed: false);
        Assert.Equal("+FFE3 +76 -76 +62 -62 -FFE3", await InputAsync(visitor, 6));
        Assert.Equal(2, session.Presses);
    });

    [Fact]
    public Task WhatPastesTheSelectionIsSaidBeforeItIsPressed() => RunAsync(async (visitor, session) =>
    {
        // Counted in keys and clicks that have gone out by then.
        int said = 0;
        session.PastingSelected = () => said++;
        session.MouseButton(RdpPointerButton.Left, pressed: true);
        session.MouseButton(RdpPointerButton.Left, pressed: false);
        session.Key(Control, pressed: true);
        Tap(session, V, "v");
        session.Key(Control, pressed: false);
        Assert.Equal(0, said);

        session.MouseButton(RdpPointerButton.Middle, pressed: true);
        session.MouseButton(RdpPointerButton.Middle, pressed: false);
        Assert.Equal(1, said);
        session.Key(Shift, pressed: true);
        Tap(session, Insert);
        Assert.Equal(2, said);
        session.Pasting = () => VncPasteKey.Waits;
        Tap(session, Insert);
        Assert.Equal(2, said);
        session.Paste();
        Assert.Equal(3, said);
        await InputAsync(visitor, 2 + 4 + 2 + 1 + 4);
    });

    [Fact]
    public Task TheConsoleOfAVirtualMachineGetsKeysByTheirPlace() => RunAsync(async (visitor, session) =>
    {
        // Until it has said that it takes them, it gets them as any server does.
        session.Key(0xE048, null, pressed: true);
        Assert.Equal([4, 1, 0, 0, 0, 0, 0xFF, 0x52], await visitor.NextAsync(4));
        session.Key(0xE048, pressed: false);

        await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, 0, 0, KeysByPlace));
        await visitor.NextAsync(3);
        session.Key(0x1E, "q", pressed: true);
        Assert.Equal([255, 0, 0, 1, 0, 0, 0, (byte)'q', 0, 0, 0, 0x1E], await visitor.NextAsync(255));
        session.Key(0x1E, pressed: false);
        Assert.Equal([255, 0, 0, 0, 0, 0, 0, (byte)'q', 0, 0, 0, 0x1E], await visitor.NextAsync(255));

        // The accent too, which the machine then puts together itself.
        session.Key(0xE038, null, pressed: true);
        session.Key(0x29, string.Empty, pressed: true);
        Assert.Equal(0xB8, (await visitor.NextAsync(255))[11]);
        Assert.Equal([255, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0x29], await visitor.NextAsync(255));
    }, name: "QEMU (test)");

    [Fact]
    public Task TheClipboardIsSharedOnlyWhereThatIsWanted() => RunAsync(async (visitor, session) =>
    {
        session.SetClipboard("mine");
        await visitor.SendAsync(new Rfb().U8(3, 0, 0, 0).Text("theirs"));
        await visitor.SendAsync(Whole(40, 30, Red));
        await TakeAsync(session);
        Assert.Null(session.TakeClipboard());
        session.Key(0x1E, pressed: true);
        byte[] next = await visitor.NextAsync();
        while (next[0] == 3) next = await visitor.NextAsync();
        Assert.Equal(4, next[0]);
    });

    [Fact]
    public async Task TheClipboardGoesBothWaysWithinItsLimits()
    {
        int copied = 0;
        await RunAsync(async (visitor, session) =>
        {
            session.SetClipboard("für 5€");
            Assert.Equal(new Rfb().U8(6, 0, 0, 0).U32(6).U8('f', 0xFC, 'r', ' ', '5', '?').Bytes, await visitor.NextAsync(6));

            // More than anyone pastes is left where it is.
            session.SetClipboard(new string('x', VncLimits.LargestClipboard + 1));
            session.SetClipboard(string.Empty);

            await visitor.SendAsync(new Rfb().U8(3, 0, 0, 0).U32(4).U8(0xE4, 'h', '\n', '!'));
            await visitor.SendAsync(Whole(40, 30, Red));
            await TakeAsync(session);
            Assert.Equal("äh\n!", session.TakeClipboard());
            Assert.Null(session.TakeClipboard());

            // From a server that sends UTF-8 where Latin-1 belongs, as x11vnc does.
            await visitor.SendAsync(new Rfb().U8(3, 0, 0, 0).Text("ğ für 5€"));
            await visitor.SendAsync(Whole(40, 30, Green));
            await TakeAsync(session);
            Assert.Equal("ğ für 5€", session.TakeClipboard());

            // One word of it is enough until the text is taken, and the last one counts. One too large is read past.
            for (int i = 0; i < 1000; i++) await visitor.SendAsync(new Rfb().U8(3, 0, 0, 0).Text("copy " + i));
            await visitor.SendAsync(new Rfb().U8(3, 0, 0, 0).U32(VncLimits.LargestClipboard + 1).Raw(new byte[VncLimits.LargestClipboard + 1]));
            await visitor.SendAsync(new Rfb().U8(2).U8(1, 0).U16(0, 2).Raw(new byte[12]));
            await visitor.SendAsync(Whole(40, 30, Green));
            await TakeAsync(session);
            Assert.Equal("copy 999", session.TakeClipboard());
            Assert.Equal(3, copied);

            // A length no one copied.
            await visitor.SendAsync(new Rfb().U8(3, 0, 0, 0).U32(uint.MaxValue));
            Assert.IsType<VncException>(await EndAsync(session));
        }, target => target with { Clipboard = true }, before: session => session.ClipboardReceived += () => Interlocked.Increment(ref copied));
    }

    private const uint AllAbilities = VncClipboard.Abilities | VncClipboard.Text | VncClipboard.Request | VncClipboard.Peek | VncClipboard.Notify | VncClipboard.Provide;

    private static Rfb Newer(uint flags, params byte[] rest) => new Rfb().U8(3, 0, 0, 0).U32(-(4 + rest.Length)).U32(flags).Raw(rest);

    // A text as a server packs it. The length in it can be made to lie.
    private static byte[] Packed(byte[] text, long? length = null)
    {
        using var packed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) zlib.Write([.. new Rfb().U32(length ?? text.Length).Bytes, .. text]);
        return packed.ToArray();
    }

    private static uint FlagsOf(byte[] message) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(8));

    [Fact]
    public Task AServerThatKnowsTheNewerClipboardGetsTheTextWhenItIsPasted() => RunAsync(async (visitor, session) =>
    {
        // Offered before the server has said what it can do.
        session.SetClipboard("ğü二");
        Assert.Equal(new Rfb().U8(6, 0, 0, 0).U32(3).U8('g', 0xFC, '?').Bytes, await visitor.NextAsync(6));

        await visitor.SendAsync(Newer(AllAbilities, 0, 0, 0, 0));
        byte[] own = await visitor.NextAsync(6);
        Assert.Equal(AllAbilities, FlagsOf(own));
        Assert.Equal(new Rfb().U32(VncLimits.LargestClipboard).Bytes, own[12..]);

        // Said again now that it can be had whole, and sent only when asked for.
        byte[] announced = new Rfb().U8(6, 0, 0, 0).U32(-4).U32(VncClipboard.Notify | VncClipboard.Text).Bytes;
        Assert.Equal(announced, await visitor.NextAsync(6));
        session.SetClipboard("Größe: 5 €\nдва 二 🙂");
        Assert.Equal(announced, await visitor.NextAsync(6));
        await visitor.SendAsync(Newer(VncClipboard.Peek));
        Assert.Equal(announced, await visitor.NextAsync(6));

        await visitor.SendAsync(Newer(VncClipboard.Request | VncClipboard.Text));
        byte[] provided = await visitor.NextAsync(6);
        Assert.Equal(VncClipboard.Provide | VncClipboard.Text, FlagsOf(provided));

        // Flushed and not finished, which LibVNCServer would close the connection for.
        Assert.Equal([0, 0, 0xFF, 0xFF], provided[^4..]);
        using var text = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(provided[12..]), System.IO.Compression.CompressionMode.Decompress)) zlib.CopyTo(text);
        byte[] expected = System.Text.Encoding.UTF8.GetBytes("Größe: 5 €\r\nдва 二 🙂\0");
        Assert.Equal(new Rfb().U32(expected.Length).Raw(expected).Bytes, text.ToArray());

        // The other way round.
        await visitor.SendAsync(Newer(VncClipboard.Notify | VncClipboard.Text));
        Assert.Equal(VncClipboard.Request | VncClipboard.Text, FlagsOf(await visitor.NextAsync(6)));
        await visitor.SendAsync(Newer(VncClipboard.Provide | VncClipboard.Text, Packed("от сервера\r\n二\0"u8.ToArray())));
        await visitor.SendAsync(Whole(40, 30, Red));
        await TakeAsync(session);
        Assert.Equal("от сервера\r\n二", session.TakeClipboard());
    }, target => target with { Clipboard = true });

    [Fact]
    public Task WhatIsNoTextInTheNewerClipboardIsReadPast() => RunAsync(async (visitor, session) =>
    {
        Rfb[] nonsense =
        [
            // Pictures and files, on their own and beside a length for each.
            Newer(VncClipboard.Notify | 8), Newer(VncClipboard.Provide | 8, new byte[100]), Newer(VncClipboard.Abilities | 0xFFFE, new byte[60]), Newer(VncClipboard.Abilities | 1),

            // Asked for what was never offered, and about nothing.
            Newer(VncClipboard.Request | VncClipboard.Text), Newer(0), Newer(VncClipboard.Text, new byte[9]),

            // Broken, cut short, longer than it says or than anyone copies, and far more than it looks.
            Newer(VncClipboard.Provide | VncClipboard.Text, new byte[50]),
            Newer(VncClipboard.Provide | VncClipboard.Text),
            Newer(VncClipboard.Provide | VncClipboard.Text, Packed("abc"u8.ToArray(), length: 4000)),
            Newer(VncClipboard.Provide | VncClipboard.Text, Packed("abc"u8.ToArray(), length: uint.MaxValue)),
            Newer(VncClipboard.Provide | VncClipboard.Text, Packed("abc"u8.ToArray(), length: 0)),
            Newer(VncClipboard.Provide | VncClipboard.Text, Packed(new byte[VncLimits.LargestClipboard * 8])),
            Newer(VncClipboard.Provide | VncClipboard.Text, new byte[VncLimits.LargestClipboard + 1]),
        ];
        foreach (Rfb message in nonsense) await visitor.SendAsync(message);
        await visitor.SendAsync(Whole(40, 30, Green));
        await TakeAsync(session);
        Assert.Null(session.TakeClipboard());

        // One it can read is taken after all of that.
        await visitor.SendAsync(Newer(VncClipboard.Provide | VncClipboard.Text, Packed("abc"u8.ToArray())));
        await visitor.SendAsync(Whole(40, 30, Red));
        await TakeAsync(session);
        Assert.Equal("abc", session.TakeClipboard());

        // A length below that of its own head ends the session, as any message does whose end is not known.
        await visitor.SendAsync(new Rfb().U8(3, 0, 0, 0).U32(-3));
        Assert.IsType<VncException>(await EndAsync(session));
    }, target => target with { Clipboard = true });

    [Fact]
    public Task AServerThatTakesNoNoticeOfACopiedTextIsSentItInTheOldWay() => RunAsync(async (visitor, session) =>
    {
        // What x11vnc says of itself.
        await visitor.SendAsync(Newer(AllAbilities & ~VncClipboard.Notify, 0, 0x10, 0, 0));
        Assert.Equal(AllAbilities, FlagsOf(await visitor.NextAsync(6)));
        session.SetClipboard("ğü");
        Assert.Equal(new Rfb().U8(6, 0, 0, 0).U32(2).U8('g', 0xFC).Bytes, await visitor.NextAsync(6));
    }, target => target with { Clipboard = true });

    [Fact]
    public async Task PointersArriveWithThePictureAndDoNotPileUp()
    {
        var shapes = new List<(RdpCursorKind Kind, int Width)>();
        await RunAsync(async (visitor, session) =>
        {
            var update = new Rfb().Update(501);
            for (int i = 1; i <= 500; i++) update.Rect(0, 0, 1 + i % 8, 1, PointerShape).Pixels(1 + i % 8, 1, 2, 3).U8(255);
            await visitor.SendAsync(update.Rect(0, 0, 1, 1, VncDecoder.Raw).Pixels(1, 255, 0, 0));
            await TakeAsync(session);
            Assert.Equal([(RdpCursorKind.Custom, 5)], shapes);

            // One that comes alone is said to be there as well.
            await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, 0, 0, PointerShape));
            for (int i = 0; i < 1000 && shapes.Count == 1; i++)
            {
                session.ReadFrame((_, _, _, _) => { });
                await Task.Delay(5);
            }

            Assert.Equal((RdpCursorKind.Hidden, 0), shapes[1]);
        }, before: session => session.CursorChanged += (kind, picture) => shapes.Add((kind, picture?.Width ?? 0)));
    }

    [Fact]
    public Task AServerThatClosesEndsTheSessionInOrder() => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(Whole(40, 30, Red));
        await TakeAsync(session);
        visitor.Dispose();
        Assert.Null(await EndAsync(session));

        // Whatever is still pressed then goes nowhere.
        session.Key(0x1E, pressed: true);
        session.Resize(800, 600);
        session.ReadFrame((_, _, _, _) => { });
    });

    [Fact]
    public Task AServerThatClosesInTheMiddleIsALostConnection() => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(Whole(40, 30, Red));
        await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, 40, 30, VncDecoder.Raw).Pixels(5, 1, 1, 1));
        visitor.Stream.Socket.Shutdown(SocketShutdown.Send);
        Assert.IsType<VncException>(await EndAsync(session));
    });

    [Fact]
    public Task AServerThatClosesBeforeAnythingWasSeenIsToo() => RunAsync(async (visitor, session) =>
    {
        visitor.Stream.Socket.Shutdown(SocketShutdown.Send);
        Assert.IsType<VncException>(await EndAsync(session));
    });

    [Fact]
    public Task AMessageThatDoesNotExistEndsTheSession() => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(new Rfb().U8(77));
        Assert.IsType<VncException>(await EndAsync(session));

        // Its connection as well, which is not kept open for a server that no one listens to.
        while (true)
        {
            try
            {
                if (await visitor.Stream.ReadAsync(new byte[256], VncStandIn.Patience) == 0) break;
            }
            catch (IOException)
            {
                break;
            }
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AServerThatStopsInTheMiddleIsNotWaitedForForever(bool afterAPicture) => RunAsync(async (visitor, session) =>
    {
        if (afterAPicture)
        {
            // Silence between two updates is fine, for as long as nothing changes.
            await visitor.SendAsync(Whole(40, 30, Red));
            await TakeAsync(session);
            await Task.Delay(700);
            Assert.False(session.Completion.IsCompleted);
            await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, 40, 30, VncDecoder.Raw).Pixels(5, 1, 1, 1));
        }

        Assert.IsType<TimeoutException>(await EndAsync(session));
    }, target => target with { Stall = TimeSpan.FromMilliseconds(300) });

    // Far more than waits anywhere on the way from one end to the other, so that most of it is still here for as long as
    // the server does not read.
    private static readonly string LongText = string.Concat(Enumerable.Range(0, 200_000).Select(i => $"{i} \u00fc\U0001F642\n"));

    // The keys that a text presses and lets go of, as they reach the server.
    private static byte[] Typed(string text)
    {
        using var keys = new MemoryStream();
        foreach (System.Text.Rune rune in text.EnumerateRunes())
        {
            byte[] keysym = new Rfb().U32(VncKeys.Keysym(rune)).Bytes;
            keys.Write([4, 1, 0, 0, .. keysym, 4, 0, 0, 0, .. keysym]);
        }

        return keys.ToArray();
    }

    [Fact]
    public Task ALongTextArrivesWholeAndInOrder_AndWhatIsDoneAfterItComesAfterIt() => RunAsync(async (visitor, session) =>
    {
        string text = LongText[..400_000];
        session.Text("first");
        session.Text(text);
        session.Key(0x1C, pressed: true);
        session.Key(0x1C, pressed: false);

        byte[] expected = Typed("first" + text + "\n");
        Assert.True((await visitor.ReadAsync(expected.Length)).AsSpan().SequenceEqual(expected));
    });

    [Fact]
    public async Task PicturesAreAskedForWhileALongTextIsBeingTyped()
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await RunAsync(async (visitor, session) =>
        {
            session.Text(LongText);
            await visitor.NextAsync(4);
            await visitor.SendAsync(Whole(40, 30, Red));

            // By now the next one has been asked for. Were it to wait for its turn, all of the text would come first.
            await shown.Task.WaitAsync(Fuzz.Patience);
            long keys = 0;
            while ((await visitor.NextAsync())[0] == 4) keys++;
            Assert.InRange(keys, 0, LongText.Length);
        }, before: session => session.FrameChanged += () => shown.TrySetResult());
    }

    [Fact]
    public Task ClosingInTheMiddleOfALongTextEndsTheSessionInOrder() => RunAsync(async (visitor, session) =>
    {
        session.Text(LongText);
        await visitor.NextAsync(4);
        await session.DisposeAsync().AsTask().WaitAsync(Fuzz.Patience);
        Assert.Null(await EndAsync(session));
    });

    [Fact]
    public Task AServerThatStopsReadingInTheMiddleOfALongTextEndsTheSession() => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(Whole(40, 30, Red));
        await TakeAsync(session);
        session.Text(LongText);
        await visitor.NextAsync(4);
        Assert.IsType<TimeoutException>(await EndAsync(session));
    }, target => target with { Stall = TimeSpan.FromSeconds(3) });

    // A connection that is closed on this side. Some systems tell whoever still reads from it that it is closed, and others
    // that the server has sent everything, which is what a session ends with in order.
    private sealed class EndsWithTheConnection(byte[] sent, System.Runtime.InteropServices.SafeHandle connection) : MemoryStream(sent)
    {
        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);
            while (read == 0 && !connection.IsClosed) Thread.Sleep(5);
            return read;
        }
    }

    [Fact]
    public async Task AServerThatStopsReadingIsSaidToHaveStopped_HoweverTheConnectionIsSeenToEnd()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint, VncStandIn.Patience);
        using TcpClient silent = await listener.AcceptTcpClientAsync(VncStandIn.Patience);
        var reader = new VncReader(new EndsWithTheConnection(Whole(40, 30, Red).Bytes, client.Client.SafeHandle));
        await using var session = new VncSession(new VncTarget("127.0.0.1", 0) { Stall = TimeSpan.FromMilliseconds(300) }, client, reader, 40, 30, "desk");

        session.Start();
        await TakeAsync(session);
        session.Text(LongText);

        Assert.IsType<TimeoutException>(await EndAsync(session));
    }

    [Fact]
    public Task AServerThatKeepsAskingAndNeverReadsEndsTheSessionInsteadOfFillingTheMemory() => RunAsync(async (visitor, session) =>
    {
        // Each of these is answered. It is the number of answers that ends this, long before the time would.
        byte[] questions = [.. Enumerable.Repeat(Newer(VncClipboard.Peek).Bytes, 5000).SelectMany(question => question)];
        try
        {
            while (!session.Completion.IsCompleted) await visitor.Stream.WriteAsync(questions, VncStandIn.Patience);
        }
        catch (IOException)
        {
            // Left in the middle of a question.
        }

        Assert.IsType<TimeoutException>(await EndAsync(session));
    }, target => target with { Clipboard = true, Stall = TimeSpan.FromMinutes(5) });

    [Fact]
    public Task ClosingEndsTheSessionInOrderWhateverTheServerIsDoing() => RunAsync(async (visitor, session) =>
    {
        await visitor.SendAsync(new Rfb().Update(1).Rect(0, 0, 40, 30, VncDecoder.Raw).Pixels(5, 1, 1, 1));
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.Null(await EndAsync(session));
    });

    [Fact]
    public async Task WhateverAServerSendsTheSessionEndsWithIt()
    {
        var random = new Random(20263);
        using var zlib = new ZrleStream();
        byte[] valid = new Rfb()
            .Update(4)
            .Rect(0, 0, 40, 30, NewScreens).U8(1, 0, 0, 0).U32(7).U16(0, 0, 40, 30).U32(3)
            .Rect(0, 0, 40, 30, VncDecoder.Zrle).Raw(zlib.Block([1, 200, 0, 0]))
            .Rect(1, 1, 3, 2, PointerShape).Pixels(6, 1, 2, 3).U8(0xFF, 0xFF)
            .Rect(2, 2, 10, 10, VncDecoder.Hextile).U8(2 | 4 | 8).Pixels(1, 255, 0, 0).Pixels(1, 0, 255, 0).U8(1).U8(0x12, 0x31)
            .U8(3, 0, 0, 0).Text("copied")
            .U8(2)
            .Update(2).Rect(0, 0, 30, 40, NewSize).Rect(0, 0, 5, 5, VncDecoder.CopyRect).U16(6, 6).Bytes;

        for (int i = 0; i < 400; i++)
        {
            byte[] sent = i == 0 ? valid : Fuzz.Mutate(random, valid);
            Exception? end = null;
            await RunAsync(async (visitor, session) =>
            {
                await visitor.Stream.WriteAsync(sent, VncStandIn.Patience);
                visitor.Stream.Socket.Shutdown(SocketShutdown.Send);
                end = await EndAsync(session);
                session.ReadFrame((pixels, width, height, changed) =>
                {
                    Assert.Equal(width * height * 4, pixels.Length);
                    Assert.True(changed.X >= 0 && changed.Y >= 0 && changed.X + changed.Width <= width && changed.Y + changed.Height <= height);
                });
            }, target => target with { Clipboard = true });
            Assert.True(end is null or IOException, end?.ToString());
            if (i == 0) Assert.Null(end);
        }
    }

    [Fact]
    public void ASessionThatKnowsKeysByTheirPlaceHearsNothingNew()
    {
        // What Remote Desktop and the screen of a Mac get, which have no use for what a key types.
        var session = new ByPlace();
        ((IRdpSession)session).Key(0x1E, "ä", pressed: true);
        ((IRdpSession)session).Key(0x1E, null, pressed: false);
        Assert.Equal([(0x1E, true), (0x1E, false)], session.Heard);
    }

    private sealed class ByPlace : IRdpSession
    {
        public List<(int, bool)> Heard { get; } = [];

        public event Action? FrameChanged { add { } remove { } }

        public event Action<RdpCursorKind, RdpCursor?>? CursorChanged { add { } remove { } }

        public Task Completion => Task.CompletedTask;

        public void Start()
        {
        }

        public void ReadFrame(RdpFrameReader reader)
        {
        }

        public void MouseMove(int x, int y)
        {
        }

        public void MouseButton(RdpPointerButton button, bool pressed)
        {
        }

        public void Wheel(bool vertical, int units)
        {
        }

        public void Key(int scancode, bool pressed) => Heard.Add((scancode, pressed));

        public void Text(string text)
        {
        }

        public void ReleaseAll()
        {
        }

        public void Resize(int width, int height, int scale = 100)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
