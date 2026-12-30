using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>What is in the window when Elio starts: the tabs from last time, what it was started to open, or else a local shell.</summary>
[Collection(WindowCollection.Name)]
public sealed class StartTests(WindowFixture app)
{
    // Runs a test with this as the shell that opens. No shell is started: there is no such program.
    private void With(Action<WindowDriver, HostEntry> test) => app.Run(window =>
    {
        var shell = new HostEntry { Name = "start " + Guid.NewGuid().ToString("N")[..8], Kind = HostKind.Local, Address = "elio-no-such-program", OnlyInMenu = true };
        AppServices.Library.Hosts.Add(shell);
        AppServices.Settings.DefaultShell = shell.Id;
        try
        {
            // Nothing is open, so this leaves no tabs for the next start.
            AppServices.SaveLayout();
            test(window, shell);
        }
        finally
        {
            foreach (MainWindow open in OpenViews.Windows) open.CloseWithoutAsking();
            window.Settle();
            AppServices.Library.Hosts.Remove(shell);
            AppServices.Settings.DefaultShell = null;
            AppServices.SaveLibrary();
            AppServices.SaveSettings();
        }
    });

    // As the app does it: what is to be opened is asked for before the window is on show.
    private static MainWindow Start(WindowDriver window, LaunchRequest? request = null)
    {
        var next = new MainWindow();
        if (request is not null) next.View.HandleLaunch(request);
        Task start = next.View.StartAsync();
        next.Show();
        window.Until(() => start.IsCompleted, "the start");
        window.Settle();
        Assert.True(start.IsCompletedSuccessfully);
        return next;
    }

    private static HostEntry OnlyHost(MainWindow window) => Assert.Single(Assert.Single(window.View.Workspace.Tabs).AllPanes).Host;

    [Fact]
    public void WithNothingToBringBack_ALocalShellOpens_AndHasTheKeyboard() => With((window, shell) =>
    {
        MainWindow next = Start(window);

        Assert.Same(shell, OnlyHost(next));
        Assert.True(next.View.Workspace.IsKeyboardFocusWithin);
    });

    [Fact]
    public void WithTabsToBringBack_NoOtherShellOpens() => With((window, _) =>
    {
        var last = new HostEntry { Name = "last time", Kind = HostKind.Local, Address = "elio-no-such-program", OnlyInMenu = true };
        AppServices.Library.Hosts.Add(last);
        try
        {
            Task opening = window.View.Workspace.OpenAsync(last);
            window.Until(() => opening.IsCompleted, "the tab of last time");
            AppServices.SaveLayout();

            Assert.Same(last, OnlyHost(Start(window)));
        }
        finally
        {
            AppServices.Library.Hosts.Remove(last);
        }
    });

    [Fact]
    public void StartedToOpenSomething_ElioOpensOnlyThat() => With((window, _) =>
    {
        var asked = new HostEntry { Name = "asked for " + Guid.NewGuid().ToString("N")[..8], Kind = HostKind.Local, Address = "elio-no-such-program" };
        AppServices.Library.Hosts.Add(asked);
        AppServices.SaveLibrary();
        try
        {
            Assert.Same(asked, OnlyHost(Start(window, new LaunchRequest(LaunchKind.Connect, Name: asked.Name))));
        }
        finally
        {
            AppServices.Library.Hosts.Remove(asked);
        }
    });

    [Fact]
    public void ANewWindow_OpensWithALocalShell() => With((window, shell) =>
    {
        window.Run(L.T("New window"));
        window.Settle();

        Assert.Equal(2, OpenViews.Windows.Count);
        Assert.Same(shell, OnlyHost(OpenViews.Windows[^1]));
        Assert.Empty(window.View.Workspace.Tabs);
    });
}
