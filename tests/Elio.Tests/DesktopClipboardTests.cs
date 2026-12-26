using System.Buffers.Binary;
using System.Text;
using Avalonia.Controls;
using Elio.Connections;
using Elio.Core;
using Elio.UI;
using Elio.UI.Rdp;

namespace Elio.Tests;

/// <summary>
/// What is copied on this computer and pasted on a desktop that comes over VNC, and the other way round. There are
/// stand-ins for all that it takes: the VNC server, the desktop's own clipboard with the programs that use it, the files of
/// that computer, and the clipboard here.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class DesktopClipboardTests(WindowFixture app) : IDisposable
{
    private const string FilesStay = "VNC itself carries only text. Files can be pasted into a Linux desktop with X11 that is opened through SSH with the login of its user.";
    private const string AreThere = "The files are on the other computer now and can be pasted there.", Meanwhile = "Something else was copied meanwhile.";

    private readonly string _folder = Directory.CreateTempSubdirectory("elio-copied-").FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
        if (Directory.Exists(PastedLocally.Folder)) Directory.Delete(PastedLocally.Folder, recursive: true);
    }

    /// <summary>The clipboard of this computer. Windows counts how often it changes, and other systems do not.</summary>
    private sealed class Here(bool counts) : IClipboardHere
    {
        private uint _copies = 1;

        public DesktopCopy What { get; private set; } = new(null, []);

        /// <summary>Another program has it open.</summary>
        public bool IsBusy { get; set; }

        public bool TakesFiles { get; set; } = true;

        public uint? Copies => counts ? _copies : null;

        public void Copy(string? text, params string[] files) => (What, _copies) = (new DesktopCopy(text, files), _copies + 1);

        public Task<DesktopCopy> ReadAsync() => DoAsync(() => What);

        public Task<bool> IsEmptyAsync() => DoAsync(() => What is { Text: null, Files.Count: 0 });

        public Task ClearAsync() => PutAsync((string?)null);

        public Task PutAsync(string? text) => DoAsync(() =>
        {
            Copy(text);
            return true;
        });

        public Task PutAsync(IReadOnlyList<string> files) => DoAsync(() =>
        {
            Copy(null, [.. files]);
            return true;
        });

        private Task<T> DoAsync<T>(Func<T> what) => IsBusy ? Task.FromException<T>(new InvalidOperationException("Somebody else has the clipboard open.")) : Task.FromResult(what());
    }

    /// <summary>A desktop in a pane, and the computer it is on.</summary>
    private sealed class Desk : IDisposable
    {
        private readonly WindowDriver _window;
        private readonly VncStandIn _vnc = new();
        private readonly Lock _gate = new();
        private readonly List<string> _pasted = [], _overVnc = [];
        private readonly StringBuilder _typed = new();
        private readonly Window _around;
        private readonly TextBox _beside = new();
        private readonly VncSession _session;
        private readonly DesktopClipboard _clipboard;

        /// <param name="beside">Whether it is reached through SSH, which leads to its clipboard and its files too.</param>
        /// <param name="before">Holds up what the computer is told about its files.</param>
        public Desk(WindowDriver window, bool counts, bool beside, Func<string, Task>? before)
        {
            _window = window;
            Clipboard = new Here(counts);
            Files = new FtpServer { Before = before };
            _ = _vnc.ServeAsync(ServeAsync).ContinueWith(ended => ended.Exception, TaskScheduler.Default);
            Task<VncSession> connecting = VncConnector.ConnectAsync(_vnc.Target with { AllowUnprotected = true, Clipboard = true }, VncStandIn.Patience);
            window.Until(() => connecting.IsCompleted, "the desktop");
            Pane = new RdpPane(new HostEntry { Name = "desktop" }) { Vnc = true, Session = _session = connecting.Result };
            Pane.View.Attach(_session);
            _around = new Window { Content = new DockPanel { Children = { _beside, Pane.Frame } }, Width = 700, Height = 500 };
            DockPanel.SetDock(_beside, Dock.Top);
            _around.Show(window.Window);
            _clipboard = new DesktopClipboard(Pane, _session, beside ? new DesktopHost(FindAsync, MakeFolderAsync, async cancellation => await FtpConnection.ConnectAsync(Files.Target, cancellation)) : null, Clipboard);
            _session.Start();

            // From here on what is copied on either side is noticed on the other.
            Clipboard.Copy("begin");
            TurnTo();
            Until(() => beside ? X.IsElios() : OverVnc.Length == 1, "the desktop to be told what is copied here");
        }

        public RdpPane Pane { get; }

        public Here Clipboard { get; }

        /// <summary>The desktop's own clipboard.</summary>
        public XStandIn X { get; } = new();

        public FtpServer Files { get; }

        public int FoldersMade { get; private set; }

        public bool CanMakeFolders { get; set; } = true;

        /// <summary>What was pasted there with Ctrl+V, each as the program there got it.</summary>
        public string[] Pasted
        {
            get { lock (_gate) return [.. _pasted]; }
        }

        /// <summary>The texts that went the way of VNC.</summary>
        public string[] OverVnc
        {
            get { lock (_gate) return [.. _overVnc]; }
        }

        public string Typed
        {
            get { lock (_gate) return _typed.ToString(); }
        }

        private Task<XClipboard?> FindAsync(CancellationToken cancellation) => XClipboard.OpenAsync(X.Client, null, cancellation)!;

        private Task<string?> MakeFolderAsync(CancellationToken cancellation)
        {
            if (!CanMakeFolders) return Task.FromResult<string?>(null);
            string folder = "/paste-" + ++FoldersMade;
            Files.Put(folder, new FtpNode { IsDirectory = true, Mode = 0b111_000_000 });
            return Task.FromResult<string?>(folder);
        }

        // Shows an empty desktop, on which a program pastes when Ctrl+V reaches it.
        private async Task ServeAsync(VncStandIn.Visitor visitor)
        {
            await visitor.WelcomeAsync(400, 300);
            bool control = false;
            while (true)
            {
                byte[] message = await visitor.NextAsync();
                if (message[0] == 6)
                    lock (_gate) _overVnc.Add(Encoding.Latin1.GetString(message.AsSpan(8)));
                if (message[0] != 4) continue;
                uint key = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(4));
                bool pressed = message[1] != 0;
                if (key == 0xFFE3) control = pressed;
                if (!pressed || key >= 0xFF00) continue;
                string? what = control && key == 'v' ? await AsProgramsDoAsync() : null;
                lock (_gate)
                {
                    if (what is null) _typed.Append((char)key);
                    else _pasted.Add(what);
                }
            }
        }

        private async Task<string> AsProgramsDoAsync()
        {
            if (!X.IsElios()) return "its own";
            string form = (await X.FormsAsync()).Contains("UTF8_STRING") ? "UTF8_STRING" : "text/uri-list";
            return await X.PasteTextAsync(form) ?? "nothing";
        }

        public void Until(Func<bool> done, string what)
        {
            long limit = Environment.TickCount64 + 15_000;
            while (true)
            {
                _window.Settle();
                _clipboard.Look();
                if (done()) return;
                Assert.True(Environment.TickCount64 < limit, $"Waited in vain for {what}. The note says {Pane.NoteMessage ?? "nothing"}, pasted was {string.Join(" | ", Pasted)}, and here is {Clipboard.What.Text ?? string.Join(" | ", Clipboard.What.Files)}.");
                Thread.Sleep(5);
            }
        }

        /// <summary>Lets some time pass, for what is not to happen in it.</summary>
        public void Wait(int milliseconds)
        {
            long until = Environment.TickCount64 + milliseconds;
            Until(() => Environment.TickCount64 >= until, "time to pass");
        }

        public void PressPaste()
        {
            _session.Key(0x1D, null, pressed: true);
            Tap(0x2F, "v");
            _session.Key(0x1D, null, pressed: false);
        }

        public void Tap(int key, string symbol)
        {
            _session.Key(key, symbol, pressed: true);
            _session.Key(key, symbol, pressed: false);
        }

        public void PressMiddleButton()
        {
            _session.MouseButton(RdpPointerButton.Middle, pressed: true);
            _session.MouseButton(RdpPointerButton.Middle, pressed: false);
        }

        /// <summary>Presses Ctrl+V and says what the program there got.</summary>
        public string Paste()
        {
            // Without word of a copy the clipboard is read again after a moment.
            if (Clipboard.Copies is null) Wait(600);
            int before = Pasted.Length;
            PressPaste();
            Until(() => Pasted.Length > before, "something to be pasted there");
            Assert.Equal(before + 1, Pasted.Length);
            return Pasted[^1];
        }

        public void TurnTo()
        {
            _around.Activate();
            Pane.View.Focus();
            _window.Settle();
            Assert.True(Pane.View.IsFocused && _around.IsActive);
            _clipboard.Look();
        }

        public void TurnAway()
        {
            _beside.Focus();
            _window.Settle();
            _clipboard.Look();
        }

        public void UntilNote(Func<string, bool> says) => Until(() => Pane.NoteMessage is { } note && says(note), "a note");

        public void PressNote(string tag)
        {
            _window.Settle();
            _window.Click(_window.Find<Button>(tag, Pane.Frame));
        }

        public void End()
        {
            Task ending = Pane.EndSessionAsync();
            Until(() => ending.IsCompleted, "the desktop to end");
        }

        public void Dispose()
        {
            End();
            _around.Close();
            _vnc.Dispose();
            X.Dispose();
            Files.Dispose();
            Assert.Empty(X.Complaints);
        }
    }

    private void Run(Action<Desk> test, bool counts = true, bool beside = true, Func<string, Task>? before = null) => app.Run(window =>
    {
        using var desk = new Desk(window, counts, beside, before);
        test(desk);
    });

    private string Make(string path, string content)
    {
        string full = Path.Combine([_folder, .. path.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    // Holds up uploads and downloads until it is opened.
    private sealed class Gate(params string[] commands)
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Before(string line) => commands.Any(command => line.StartsWith(command, StringComparison.Ordinal)) ? _open.Task : Task.CompletedTask;

        public void Open() => _open.TrySetResult();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATextIsPastedOnTheOtherComputer_WithEveryLetter(bool counts) => Run(desk =>
    {
        desk.Clipboard.Copy("Straße ğüş €\n二 🙂");
        Assert.Equal("Straße ğüş €\n二 🙂", desk.Paste());

        // Copied so shortly before that nobody has looked yet.
        for (int i = 0; i < 5; i++)
        {
            desk.Clipboard.Copy("quick " + i);
            Assert.Equal("quick " + i, desk.Paste());
        }

        desk.X.Copy(XCopy.Of(("UTF8_STRING", "from there: ğ\n€")));
        desk.Until(() => desk.Clipboard.What.Text == "from there: ğ\n€", "the text to be here");

        // It is the desktop's own that is pasted there, also after a look at something else.
        Assert.Equal("its own", desk.Paste());
        desk.TurnAway();
        desk.TurnTo();
        Assert.Equal("its own", desk.Paste());

        desk.Clipboard.Copy("from here again");
        Assert.Equal("from here again", desk.Paste());
        Assert.Equal(string.Empty, desk.Typed);
        Assert.Empty(desk.OverVnc);
    }, counts);

    [Fact]
    public void WhatIsCopiedForSomethingElse_StaysWhereItIs() => Run(desk =>
    {
        desk.TurnAway();
        desk.Clipboard.Copy("a secret for somebody else");
        desk.Wait(2300);
        Assert.Equal("begin", Pasted(desk));
        desk.X.Copy(XCopy.Of(("UTF8_STRING", "nobody works there")));
        desk.Wait(300);
        Assert.Equal("a secret for somebody else", desk.Clipboard.What.Text);

        static string? Pasted(Desk desk)
        {
            Task<string?> pasting = desk.X.PasteTextAsync();
            desk.Until(() => pasting.IsCompleted, "what the desktop has");
            return pasting.Result;
        }
    });

    // What was copied last is what is pasted, and only Windows says when that was.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APictureCopiedThere_StaysWhatIsPastedThere(bool counts) => Run(desk =>
    {
        desk.Clipboard.Copy("a text");
        Assert.Equal("a text", desk.Paste());
        desk.X.Copy(XCopy.Of(("image/png", "picture")));
        desk.Wait(300);
        desk.TurnAway();
        desk.TurnTo();
        Assert.Equal("its own", desk.Paste());
        Assert.Equal("a text", desk.Clipboard.What.Text);

        desk.Clipboard.Copy(counts ? "a text" : "another");
        Assert.Equal(counts ? "a text" : "another", desk.Paste());
    }, counts);

    [Fact]
    public void TheMiddleButtonPastesTheText_AndTakesNothingBefore() => Run(desk =>
    {
        desk.Clipboard.Copy("a text");
        Assert.Equal("a text", desk.Paste());
        Assert.False(desk.X.IsElios("PRIMARY"));
        desk.PressMiddleButton();
        desk.Until(() => desk.X.IsElios("PRIMARY"), "the middle button to paste the text");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FilesArePastedThere_OnceTheyAreThere(bool counts) => Run(desk =>
    {
        string file = Make("a ü.txt", "first"), folder = Path.GetDirectoryName(Make("project/deep/b.txt", "second"))!;
        desk.Clipboard.Copy(null, file, Path.GetDirectoryName(folder)!);

        Assert.Equal("file:///paste-1/a%20%C3%BC.txt\r\nfile:///paste-1/project\r\n", desk.Paste());
        Assert.Equal(("first", "second"), (desk.Files.TextOf("/paste-1/a ü.txt"), desk.Files.TextOf("/paste-1/project/deep/b.txt")));

        // Pasted again they are there already, whatever was looked at meanwhile.
        desk.TurnAway();
        desk.TurnTo();
        Assert.StartsWith("file:///paste-1/", desk.Paste());

        // Copied again they can be others by now.
        File.WriteAllText(file, "changed since");
        desk.Clipboard.Copy(null, file);
        desk.Wait(600);
        Assert.Equal("file:///paste-2/a%20%C3%BC.txt\r\n", desk.Paste());
        Assert.Equal("changed since", desk.Files.TextOf("/paste-2/a ü.txt"));
        Assert.Equal(2, desk.FoldersMade);
        Assert.Null(desk.Pane.NoteMessage);
    }, counts);

    // The program there takes a moment to ask for what it pastes, and what is copied here in that moment is not it.
    [Fact]
    public void WhatIsCopiedRightAfterAPaste_IsWhatIsPastedNext() => Run(desk =>
    {
        desk.Clipboard.Copy(null, Make("a.txt", "first"));
        Assert.Equal("file:///paste-1/a.txt\r\n", desk.Paste());
        desk.Clipboard.Copy(null, Make("b.txt", "second"));
        desk.Wait(600);
        Task<string?> late = desk.X.PasteTextAsync("text/uri-list");
        desk.Until(() => late.IsCompleted, "what the slow program gets");
        Assert.Equal("file:///paste-1/a.txt\r\n", late.Result);

        Assert.Equal("file:///paste-2/b.txt\r\n", desk.Paste());
        desk.Clipboard.Copy("a text");
        desk.Wait(600);
        Assert.Equal("a text", desk.Paste());
    });

    // Whoever pastes with the mouse is only known by the program there asking for the files.
    [Fact]
    public void AProgramThereCanAskForFilesByItself() => Run(desk =>
    {
        desk.Clipboard.Copy(null, Make("a.txt", "first"));
        string? Ask()
        {
            Task<string?> asking = desk.X.PasteTextAsync("x-special/gnome-copied-files");
            desk.Until(() => asking.IsCompleted, "an answer to the program there");
            return asking.Result;
        }

        // One that keeps a list of all that is copied asks at once, and would have every file sent there.
        desk.Until(() => desk.X.PasteTextAsync().IsCompleted || desk.X.IsElios(), "the files to be offered");
        desk.Wait(100);
        Assert.Null(Ask());
        Assert.Equal(0, desk.FoldersMade);

        desk.Wait(700);
        Assert.Equal("copy\nfile:///paste-1/a.txt", Ask());
        Assert.Equal("copy\nfile:///paste-1/a.txt", Ask());
        Assert.Equal((1, "first"), (desk.FoldersMade, desk.Files.TextOf("/paste-1/a.txt")));
    });

    [Fact]
    public void FilesThatTakeAWhile_AreNotPastedIntoSomethingElse()
    {
        var gate = new Gate("STOR");
        Run(desk =>
        {
            desk.Clipboard.Copy(null, Make("a.txt", "first"));
            desk.PressPaste();
            desk.Tap(0x30, "b");
            desk.UntilNote(note => note.StartsWith("Uploading...\na.txt", StringComparison.Ordinal));
            Assert.Equal(string.Empty, desk.Typed);

            // Pressed again and again, it is still one paste.
            desk.PressPaste();
            desk.Until(() => desk.Typed == "b", "what is typed to go on without the files");
            gate.Open();
            desk.UntilNote(note => note == AreThere);
            Assert.Empty(desk.Pasted);

            // They are what is pasted next, even if something else was copied here meanwhile. After that it is that.
            desk.Clipboard.Copy("copied later");
            desk.Wait(300);
            Assert.Equal("file:///paste-1/a.txt\r\n", desk.Paste());
            Assert.Null(desk.Pane.NoteMessage);
            desk.Wait(600);
            Assert.Equal("copied later", desk.Paste());
        }, before: gate.Before);
        Run(desk => { });
    }

    [Fact]
    public void FilesThatTakeAWhile_ArePastedByThemselves_ForWhoeverWaits()
    {
        var gate = new Gate("STOR");
        Run(desk =>
        {
            desk.Clipboard.Copy(null, Make("a.txt", "first"));
            desk.PressPaste();
            desk.UntilNote(note => note.StartsWith("Uploading...", StringComparison.Ordinal));
            desk.Wait(1600);
            gate.Open();
            desk.Until(() => desk.Pasted.Length == 1, "the files to be pasted");
            Assert.Equal(("file:///paste-1/a.txt\r\n", null), (desk.Pasted[0], desk.Pane.NoteMessage));
        }, before: gate.Before);
    }

    [Fact]
    public void AnUploadCanBeCanceled_AndTriedAgain()
    {
        var gate = new Gate("STOR");
        Run(desk =>
        {
            desk.Clipboard.Copy(null, Make("a.txt", "first"));
            desk.PressPaste();
            desk.Tap(0x30, "b");
            desk.UntilNote(note => note.StartsWith("Uploading...", StringComparison.Ordinal));
            desk.PressNote("note-action");
            desk.Until(() => desk.Typed == "b", "what was typed after the files");
            gate.Open();
            desk.Wait(300);
            Assert.Empty(desk.Pasted);
            Assert.Null(desk.Pane.NoteMessage);

            Assert.Equal("file:///paste-2/a.txt\r\n", desk.Paste());
        }, before: gate.Before);
    }

    // A program that keeps a list of what was copied asks for it under one name after the other. So does another Elio
    // that shows the same desktop.
    [Fact]
    public void ACanceledUpload_IsNotBegunAgainForAProgramThatAsksOn()
    {
        var gate = new Gate("STOR");
        Run(desk =>
        {
            desk.Clipboard.Copy(null, Make("a.txt", "first"));
            desk.PressPaste();
            desk.UntilNote(note => note.StartsWith("Uploading...", StringComparison.Ordinal));
            Task<string?> asked = desk.X.PasteTextAsync("x-special/gnome-copied-files");
            desk.Wait(200);
            Assert.False(asked.IsCompleted);

            desk.PressNote("note-action");
            desk.Until(() => asked.IsCompleted, "the program to be told that there are none");
            Assert.Null(asked.Result);
            Task<string?> askedOn = desk.X.PasteTextAsync("text/uri-list");
            desk.Until(() => askedOn.IsCompleted, "the program to be told so once more");
            Assert.Null(askedOn.Result);
            Assert.Equal(1, desk.FoldersMade);

            // With the keys it is the user who tries again.
            gate.Open();
            Assert.Equal("file:///paste-2/a.txt\r\n", desk.Paste());
        }, before: gate.Before);
    }

    [Fact]
    public void SomethingCopiedThereMeanwhile_IsWhatIsPasted()
    {
        var gate = new Gate("STOR");
        Run(desk =>
        {
            desk.Clipboard.Copy(null, Make("a.txt", "first"));
            desk.PressPaste();
            desk.UntilNote(note => note.StartsWith("Uploading...", StringComparison.Ordinal));
            desk.X.Copy(XCopy.Of(("UTF8_STRING", "copied there")));
            desk.Until(() => desk.Clipboard.What.Text == "copied there", "the text to be here");
            gate.Open();
            desk.UntilNote(note => note == "a.txt\n" + Meanwhile);
            Assert.Empty(desk.Pasted);
            Assert.Equal("its own", desk.Paste());

            // The files can be had back.
            desk.PressNote("note-action");
            desk.Until(() => desk.X.IsElios(), "the files to be offered again");
            Assert.Equal("file:///paste-1/a.txt\r\n", desk.Paste());
        }, before: gate.Before);
    }

    [Fact]
    public void WhereNoFolderCanBeMade_ThatIsSaid() => Run(desk =>
    {
        desk.CanMakeFolders = false;
        desk.Clipboard.Copy(null, Make("a.txt", "first"));
        desk.PressPaste();
        desk.Tap(0x30, "b");
        desk.UntilNote(note => note == "Upload failed: No folder for the files could be made on the other computer.");
        desk.Until(() => desk.Typed == "b", "what was typed after the files");
        Assert.Empty(desk.Pasted);

        desk.CanMakeFolders = true;
        Assert.Equal("file:///paste-1/a.txt\r\n", desk.Paste());
    });

    [Fact]
    public void FilesCopiedThere_AreBroughtHere() => Run(desk =>
    {
        desk.Files.Put("/home/bob/a ü.txt", "first");
        desk.Files.Put("/home/bob/project/deep/b.txt", "second");
        desk.X.Copy(XCopy.Of(("x-special/gnome-copied-files", "copy\nfile:///home/bob/a%20%C3%BC.txt\nfile:///home/bob/gone.txt\nfile:///home/bob/project")));
        desk.Until(() => desk.Clipboard.What.Files.Count > 0, "the files to be here");

        string[] files = [.. desk.Clipboard.What.Files];
        Assert.Equal(["a ü.txt", "project"], files.Select(Path.GetFileName));
        Assert.Equal(("first", "second"), (File.ReadAllText(files[0]), File.ReadAllText(Path.Combine(files[1], "deep", "b.txt"))));
        Assert.All(files, file => Assert.Equal(PastedLocally.Folder, Path.GetDirectoryName(Path.GetDirectoryName(file))));

        // They are not sent back to be pasted there.
        desk.TurnAway();
        desk.TurnTo();
        Assert.Equal("its own", desk.Paste());
        Assert.Equal(0, desk.FoldersMade);
        Assert.Null(desk.Pane.NoteMessage);
    });

    [Fact]
    public void FilesCopiedThere_StayThere_WhereNothingHereCouldPasteThem() => Run(desk =>
    {
        desk.Clipboard.TakesFiles = false;
        desk.Files.Put("/home/bob/a.txt", "first");
        desk.X.Copy(XCopy.Of(("text/uri-list", "file:///home/bob/a.txt\r\n")));
        desk.Until(() => !desk.X.IsElios(), "the files to be copied there");
        desk.Wait(500);
        Assert.Equal(("begin", 0), (desk.Clipboard.What.Text, desk.Files.LoginCount));
        Assert.Equal("its own", desk.Paste());
        desk.X.Copy(XCopy.Of(("UTF8_STRING", "a text")));
        desk.Until(() => desk.Clipboard.What.Text == "a text", "the text to be here");
    });

    private const string HasToBeDownloaded = "It has to be downloaded before it can be pasted on this computer.";

    private static void CopyLargeFile(Desk desk)
    {
        desk.Files.Put("/home/bob/large.bin", new FtpNode { Content = new byte[21 << 20] });
        desk.X.Copy(XCopy.Of(("text/uri-list", "file:///home/bob/large.bin\r\n")));
        desk.UntilNote(note => note.StartsWith("large.bin (", StringComparison.Ordinal) && note.EndsWith(HasToBeDownloaded, StringComparison.Ordinal));
        Assert.True(desk.Clipboard.IsEmptyAsync().Result);
    }

    [Fact]
    public void LargeFilesAreBroughtHere_ForWhoeverWantsThem() => Run(desk =>
    {
        // Most of what is copied on a desktop is meant for that desktop.
        CopyLargeFile(desk);
        desk.PressNote("note-close");
        desk.Wait(500);
        Assert.True(desk.Clipboard.IsEmptyAsync().Result);
        Assert.Null(desk.Pane.NoteMessage);

        CopyLargeFile(desk);
        desk.PressNote("note-action");
        desk.Until(() => desk.Clipboard.What.Files.Count == 1, "the file to be here");
        Assert.Equal(21 << 20, new FileInfo(desk.Clipboard.What.Files[0]).Length);
        desk.UntilNote(note => note == "Now it can be pasted on this computer.");

        // The question goes when something else is copied there.
        CopyLargeFile(desk);
        desk.X.Copy(XCopy.Of(("UTF8_STRING", "a text")));
        desk.Until(() => desk.Clipboard.What.Text == "a text" && desk.Pane.NoteMessage is null, "the text to be here instead");

        // What is here before anyone could answer is not asked about, however large it is.
    }, before: line => line.StartsWith("RETR", StringComparison.Ordinal) ? Task.Delay(300) : Task.CompletedTask);

    [Fact]
    public void SomethingCopiedHereMeanwhile_IsNotReplaced()
    {
        var gate = new Gate("RETR");
        Run(desk =>
        {
            CopyLargeFile(desk);
            desk.PressNote("note-action");
            desk.UntilNote(note => note.StartsWith("Downloading...\nlarge.bin", StringComparison.Ordinal));
            desk.Clipboard.Copy("copied here");
            gate.Open();
            desk.UntilNote(note => note == "large.bin\n" + Meanwhile);
            Assert.Equal("copied here", desk.Clipboard.What.Text);
            Assert.Equal("copied here", desk.Paste());

            desk.PressNote("note-action");
            desk.Until(() => desk.Clipboard.What.Files.Count == 1, "the file to be here");
        }, before: gate.Before);
    }

    [Fact]
    public void WhereAnotherProgramHasTheClipboardOpen_ItIsTriedAgain() => Run(desk =>
    {
        desk.Clipboard.Copy("a text");
        desk.Clipboard.IsBusy = true;
        desk.Wait(100);
        desk.Clipboard.IsBusy = false;
        Assert.Equal("a text", desk.Paste());
    });

    // A server that is reached without SSH, or a desktop with Wayland, has only VNC's own clipboard.
    [Fact]
    public void OverVncAlone_TextIsShared_AndFilesAreSaidNotToBe() => Run(desk =>
    {
        desk.Clipboard.Copy("für 5€");
        desk.PressPaste();
        desk.Until(() => desk.Pasted.Length == 1, "the key to go out");
        Assert.Equal(["begin", "für 5?"], desk.OverVnc);

        desk.Clipboard.Copy(null, Make("a.txt", "first"));
        desk.PressPaste();
        desk.UntilNote(note => note == FilesStay);
        desk.Until(() => desk.Pasted.Length == 2, "the key to go out");

        // Said once for each time they are copied.
        desk.PressNote("note-close");
        desk.PressPaste();
        desk.Until(() => desk.Pasted.Length == 3, "the key to go out");
        Assert.Null(desk.Pane.NoteMessage);
        Assert.Equal(2, desk.OverVnc.Length);
    }, beside: false);

    // Whoever worked on the desktop has logged out there, and its login screen is shown now.
    [Fact]
    public void WhenTheDesktopsOwnClipboardIsGone_VncsIsUsed() => Run(desk =>
    {
        desk.Clipboard.Copy("a text");
        Assert.Equal("a text", desk.Paste());
        desk.X.Dispose();
        desk.Until(() => desk.OverVnc.SequenceEqual(["a text"]), "the text to go over VNC");
        desk.Clipboard.Copy(null, Make("a.txt", "first"));
        desk.PressPaste();
        desk.UntilNote(note => note == FilesStay);
    });

    [Fact]
    public void ADesktopThatIsClosed_TakesItsTransfersWithIt()
    {
        var gate = new Gate("STOR");
        Run(desk =>
        {
            desk.Clipboard.Copy(null, Make("a.txt", "first"));
            desk.PressPaste();
            desk.UntilNote(note => note.StartsWith("Uploading...", StringComparison.Ordinal));
            desk.End();
            gate.Open();
            desk.Until(() => desk.Files.LoginCount == 0, "the connections for files to be closed");
            Assert.Null(desk.Pane.NoteMessage);
            Assert.False(desk.X.Serving.IsFaulted);
        }, before: gate.Before);
    }
}
