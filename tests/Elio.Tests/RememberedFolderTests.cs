using System.Text;
using Elio.Core;
using Elio.Terminal;
using Elio.UI;
using Elio.UI.Files;
using Elio.UI.Terminal;
using static Elio.Tests.SshdInWindow;

namespace Elio.Tests;

/// <summary>Terminals and lists of files on a server that come back in the folder they were in.</summary>
[Collection(WindowCollection.Name)]
public sealed class RememberedFolderTests(WindowFixture app)
{
    // No password is known for it, so what is brought back waits for a click and nothing has to be reached here.
    private static HostEntry Server(string? script = null) => new() { Id = Guid.NewGuid(), Name = "one", Address = "server.example.invalid", User = "me", LoginScript = script };

    private static PaneLayout Saved(WorkspaceView workspace) => workspace.ExportTabs().Last().Root;

    private static TerminalPane Restored(WindowDriver window, HostEntry server, string folder)
    {
        WorkspaceView workspace = window.View.Workspace;
        workspace.Restore(new SessionLayout { Tabs = [new TabLayout { Root = new PaneLayout { HostId = server.Id, Directory = folder } }] }, id => id == server.Id ? server : null);
        return (TerminalPane)workspace.Tabs[^1].AllPanes.Single();
    }

    // As if the pane had been connected: a session the test plays the server of, which says that the shell is in its home.
    private static void Connected(WindowDriver window, TerminalPane pane, Action<TerminalSession, ScriptedTransport> whilePending, Action<ScriptedTransport> after, Func<bool?>? waits = null)
    {
        var transport = new ScriptedTransport();
        var session = new TerminalSession(transport, 80, 24);
        long before = 0; // when Enter was last pressed before the way back
        var folder = new TerminalFolder((_, _) => Task.FromResult<string?>(session.EnteredAt == before ? "/home/me" : "/srv/it's here"), () => session.EnteredAt, doesShellWait: _ =>
        {
            before = session.EnteredAt;
            return Task.FromResult(waits is null ? true : waits());
        });
        pane.Folder = folder;
        session.Start();
        try
        {
            Task back = WorkspaceView.GoBackAsync(pane, session);
            window.Settle();
            whilePending(session, transport);
            folder.Printed();
            window.Until(() => back.IsCompleted, "the way back");
            after(transport);
        }
        finally
        {
            Task ended = session.DisposeAsync().AsTask();
            window.Until(() => ended.IsCompleted, "the end of the session");
        }
    }

    private static string Heard(WindowDriver window, ScriptedTransport transport)
    {
        for (int i = 0; i < 5; i++)
        {
            window.Settle();
            Thread.Sleep(20);
        }

        return Encoding.UTF8.GetString(transport.HeardSoFar());
    }

    [EngineFact]
    public void AShellIsTakenBackToItsFolder_OnceItsPromptIsThere() => app.Run(window =>
    {
        TerminalPane pane = Restored(window, Server(), "/srv/it's here");
        Assert.Equal("/srv/it's here", Saved(window.View.Workspace).Directory);

        Connected(window, pane, (_, transport) => Assert.Empty(Heard(window, transport)), transport =>
        {
            Assert.Equal(" cd '/srv/it'\\''s here'\r", Heard(window, transport));
            Assert.Null(pane.StartDirectory);
            Assert.Equal("/srv/it's here", pane.Folder!.Path);
            Assert.Equal("/srv/it's here", Saved(window.View.Workspace).Directory);
        });
    });

    [EngineFact]
    public void WhoBeganToType_IsNotInterrupted() => app.Run(window =>
    {
        TerminalPane pane = Restored(window, Server(), "/srv");
        Connected(window, pane, (session, _) => session.SendText("ls"), transport => Assert.Equal("ls", Heard(window, transport)));
        Assert.Null(pane.StartDirectory);
    });

    [EngineTheory]
    [InlineData("/home/me")] // it is there already
    [InlineData("/C:/Users/%me%")] // cmd would put something else in its place
    [InlineData("/srv\nreboot")]
    [InlineData("srv")]
    public void NothingIsTyped_WhereItIsNotNeededOrCouldGoWrong(string folder) => app.Run(window =>
    {
        TerminalPane pane = Restored(window, Server(), folder);
        Connected(window, pane, (_, _) => { }, transport => Assert.Empty(Heard(window, transport)));
    });

    // What a server says to the question whether a shell waits, and whether something is typed then. Null is one that cannot tell.
    [EngineTheory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, null, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, null, false)]
    public void OnlyAShellThatWaitsIsTakenBack(bool script, bool? waits, bool typed) => app.Run(window =>
    {
        // Only where nothing is to be typed does this run out. Elsewhere a busy computer may need more than a second.
        TimeSpan patience = WorkspaceView.LoginPatience;
        if (!typed) WorkspaceView.LoginPatience = TimeSpan.FromSeconds(1);
        TerminalPane pane = Restored(window, Server(script ? "cd /tmp" : null), "/srv/it's here");
        string first = script ? "cd /tmp\r" : string.Empty;
        try
        {
            Connected(window, pane, (session, _) =>
            {
                if (script) session.SendAfterLogin(first);
            }, transport => Assert.Equal(typed ? first + " cd '/srv/it'\\''s here'\r" : first, Heard(window, transport)), () => waits);
        }
        finally
        {
            WorkspaceView.LoginPatience = patience;
        }
    });

    [EngineFact]
    public void ALoginThatTakesLong_IsWaitedFor() => app.Run(window =>
    {
        TerminalPane pane = Restored(window, Server(), "/srv/it's here");
        int asked = 0;
        Connected(window, pane, (_, _) => { }, transport =>
        {
            Assert.Equal(" cd '/srv/it'\\''s here'\r", Heard(window, transport));
            Assert.Equal(4, asked);
        }, () => ++asked == 4);
    });

    // Some servers are busy for a while before the first thing they print. The time a login may take runs from there.
    [EngineFact]
    public void AServerThatIsSilentForLong_IsWaitedFor() => app.Run(window =>
    {
        TimeSpan patience = WorkspaceView.LoginPatience;
        WorkspaceView.LoginPatience = TimeSpan.FromSeconds(0.6);
        TerminalPane pane = Restored(window, Server(), "/srv/it's here");
        try
        {
            Connected(window, pane, (_, _) =>
            {
                for (long end = Environment.TickCount64 + 900; Environment.TickCount64 < end; Thread.Sleep(10)) window.Settle();

                // Had it run from the start, it would be over by now. What is left takes a busy computer longer than that.
                WorkspaceView.LoginPatience = patience;
            }, transport => Assert.Equal(" cd '/srv/it'\\''s here'\r", Heard(window, transport)));
        }
        finally
        {
            WorkspaceView.LoginPatience = patience;
        }
    });

    // A server that does not get to answer is no better than one that says no. It is not one that cannot tell.
    // A quick server has said all it has to say before anybody had the time to listen.
    [EngineFact]
    public void APromptThatIsThereAtOnce_IsNotMissed() => app.Run(window =>
    {
        var transport = new ScriptedTransport();
        transport.Say("me@one:~$ ");
        var view = new TerminalView();
        int printed = 0;
        view.SessionStarted += session => session.Printed += () => Interlocked.Increment(ref printed);
        ClearScreenWindowTests.WithTerminal(window, transport, view, (_, _) => window.Until(() => Volatile.Read(ref printed) > 0, "the prompt"));
    });

    [EngineTheory]
    [InlineData(null)]
    [InlineData(true)]
    public void AnAnswerThatComesTooLate_DoesNotCount(bool? waits) => app.Run(window =>
    {
        TimeSpan patience = WorkspaceView.LoginPatience;
        WorkspaceView.LoginPatience = TimeSpan.FromSeconds(0.6);
        TerminalPane pane = Restored(window, Server(), "/srv/it's here");
        try
        {
            Connected(window, pane, (_, _) => { }, transport => Assert.Equal(string.Empty, Heard(window, transport)), () =>
            {
                Thread.Sleep(700);
                return waits;
            });
        }
        finally
        {
            WorkspaceView.LoginPatience = patience;
        }
    });

    // Between two lines of a login script the shell is at its prompt, and prints it. The next line may start anything.
    [EngineFact]
    public void AShellThatHasJustPrintedSomething_IsAskedAboutAgain() => app.Run(window =>
    {
        TerminalPane pane = Restored(window, Server("sleep 1\ntmux"), "/srv/it's here");
        int asked = 0;
        Connected(window, pane, (_, _) => { }, transport =>
        {
            Assert.Equal(" cd '/srv/it'\\''s here'\r", Heard(window, transport));
            Assert.Equal(2, asked);
        }, () =>
        {
            if (++asked == 1) pane.Folder!.Printed();
            return true;
        });
    });

    [Theory]
    [InlineData("/srv/my shop", "cd '/srv/my shop'")]
    [InlineData("/C:/Users/me/my shop", "cd \"C:\\Users\\me\\my shop\"")]
    [InlineData("/C:/", "cd C:/")]
    [InlineData("/C:", "cd C:/")]
    [InlineData("/c/Users", "cd /c/Users")]
    [InlineData("/C:/a$(b)", null)]
    [InlineData("/C:/a`b", null)]
    [InlineData("/C:/a\u201Db", null)]
    [InlineData("C:/Users", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TheCommand_SuitsTheShellsThereAre(string? path, string? command) => Assert.Equal(command, WorkspaceView.CommandFor(path));

    [Fact]
    public void ListsOfFiles_BeginWhereTheyWere_AlsoWhenTheyWereNotConnectedMeanwhile() => app.Run(window =>
    {
        HostEntry one = Server(), two = Server();
        WorkspaceView workspace = window.View.Workspace;
        HostEntry? Find(Guid id) => id == one.Id ? one : id == two.Id ? two : null;
        var saved = new PaneLayout { HostId = one.Id, Files = true, OtherHostId = two.Id, Directory = "/srv", OtherDirectory = "/var/log" };
        workspace.Restore(new SessionLayout { Tabs = [new TabLayout { Root = saved }] }, Find);

        FilesView view = ((FilesPane)workspace.Tabs[0].AllPanes.Single()).View;
        Assert.Equal(("/srv", "/var/log"), (view.Remote.FirstFolder, view.Local.FirstFolder));
        PaneLayout again = Saved(workspace);
        Assert.Equal((one.Id, two.Id, true, "/srv", "/var/log"), (again.HostId, again.OtherHostId, again.Files, again.Directory, again.OtherDirectory));

        // Of two servers one is gone: the other's folder goes with it.
        workspace.Restore(new SessionLayout { Tabs = [new TabLayout { Root = saved }] }, id => id == two.Id ? two : null);
        Assert.Equal("/var/log", ((FilesPane)workspace.Tabs[1].AllPanes.Single()).View.Remote.FirstFolder);
    });

    // What a server runs in place of a shell, what is typed after the login, and whether that ends in a shell. A program
    // it ends in instead writes down what it is given.
    [SshdTheory]
    [InlineData("bash", null, true)]
    [InlineData("sh -c 'sleep 1; exec cat > heard'", null, false)]
    [InlineData(null, "echo one\nsleep 1\necho two", true)]
    [InlineData(null, "sleep 1\ncat > heard", false)]
    [InlineData(null, "echo one\nsleep 1\nexec cat > heard", false)]
    public void OnAServer_NothingIsTypedIntoWhatALoginStarts(string? command, string? script, bool shell) => app.Run(window =>
    {
        string folder = Outside("readlink -f \"$(mktemp -d)\""), heard = folder + "/heard";
        TimeSpan patience = WorkspaceView.LoginPatience;
        WorkspaceView.LoginPatience = TimeSpan.FromSeconds(4);
        try
        {
            Open(window, first =>
            {
                WorkspaceView workspace = window.View.Workspace;
                Finish(window, workspace.CloseActivePaneAsync(), "the tab to close");
                Outside($"rm -f '{heard}'");
                workspace.Restore(new SessionLayout { Tabs = [new TabLayout { Root = new PaneLayout { HostId = first.Host.Id, Directory = folder } }] }, _ => first.Host);
                var pane = (TerminalPane)workspace.Tabs.Single().AllPanes.Single();
                window.Until(() => pane.View.Session is not null && pane.StartDirectory is null, "the login");
                if (shell)
                {
                    window.Until(() => Screen(pane).Contains($" cd {folder}", StringComparison.Ordinal), "the way back");
                    Do(window, pane, "echo in:$PWD:");
                    Assert.Contains($"in:{folder}:", Screen(pane));
                }
                else
                {
                    // It may get the answer of the terminal to a shell that was still asking it something.
                    Assert.DoesNotContain("cd", Outside($"cat '{heard}'"));
                    Assert.DoesNotContain("cd " + folder, Screen(pane));
                }
            }, server => (server.RemoteCommand, server.LoginScript) = (command?.Replace("heard", heard, StringComparison.Ordinal), script?.Replace("heard", heard, StringComparison.Ordinal)));
        }
        finally
        {
            WorkspaceView.LoginPatience = patience;
            Outside($"rm -rf '{folder}'");
        }

        string Outside(string line)
        {
            Task<string> said = ShellSshdIntegrationTests.OutsideAsync(line);
            Finish(window, said, line);
            return said.Result.Trim();
        }
    });

    [SshdFact]
    public void OnAServer_ATabThatIsReopened_AndOneThatIsSaved_AreInTheFolderAgain() => app.Run(window =>
    {
        Task<string> made = ShellSshdIntegrationTests.OutsideAsync("d=$(readlink -f \"$(mktemp -d)\"); mkdir \"$d/b c\"; printf %s \"$d\"");
        Finish(window, made, "a folder");
        string folder = made.Result + "/b c";
        try
        {
            Open(window, first =>
            {
                WorkspaceView workspace = window.View.Workspace;
                Do(window, first, $"cd '{folder}'");
                Assert.NotEqual(folder, first.Folder!.Path);
                Finish(window, workspace.CloseActivePaneAsync(), "the tab to close");
                Assert.Empty(workspace.Tabs);

                workspace.ReopenClosedTab();
                var pane = (TerminalPane)workspace.Tabs.Single().AllPanes.Single();
                window.Until(() => pane.Folder?.Path == folder, "the way back");
                Assert.Contains($" cd '{folder}'", Screen(pane));
                Do(window, pane, "echo in:$PWD:");
                Assert.Contains($"in:{folder}:", Screen(pane));

                // So is the list of its files, in a tab of its own.
                Task<FilesPane?> files = workspace.OpenFilesAsync(first.Host);
                Finish(window, files, "the files");
                window.Until(() => files.Result!.View.Remote.CurrentPath.Length > 0, "the list of files");
                Finish(window, files.Result!.View.Remote.NavigateAsync(folder), "the folder");
                Finish(window, workspace.CloseActivePaneAsync(), "the files to close");
                workspace.ReopenClosedTab();
                FilePanel panel = ((FilesPane)workspace.Tabs[^1].AllPanes.Single()).View.Remote;
                window.Until(() => panel.CurrentPath == folder, "the files where they were");
                Finish(window, workspace.CloseActivePaneAsync(), "the files to close again");

                // What is saved when the window closes is where it is then, not where it was asked about last.
                Do(window, pane, "cd ..");
                bool restores = AppServices.Settings.RestoreSessions;
                AppServices.Settings.RestoreSessions = true;
                try
                {
                    window.Until(() => workspace.FoldersToAsk, "something to ask");
                    Finish(window, workspace.AskForLastFoldersAsync(), "the last question");
                    Assert.Equal(made.Result, Saved(workspace).Directory);
                    Assert.False(workspace.FoldersToAsk);
                }
                finally
                {
                    AppServices.Settings.RestoreSessions = restores;
                }
            });
        }
        finally
        {
            Finish(window, ShellSshdIntegrationTests.OutsideAsync($"rm -rf -- '{made.Result}'"), "the end of the folder");
        }
    });
}
