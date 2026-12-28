using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>Which tab is in front once the tabs of the last time are back.</summary>
[Collection(WindowCollection.Name)]
public sealed class RestoredTabTests(WindowFixture app)
{
    // Files come back with nothing to connect to, so nothing has to be reached here.
    private static HostEntry Server(string name) => new() { Id = Guid.NewGuid(), Name = name, Address = "server.example.invalid", User = "me" };

    private static TabLayout Tab(Guid host) => new() { Title = host.ToString(), Root = new PaneLayout { HostId = host, Files = true } };

    [Fact]
    public void TheTabInFront_IsKept_AndIsInFrontAgain() => app.Run(window =>
    {
        HostEntry[] servers = [Server("one"), Server("two"), Server("three")];
        WorkspaceView workspace = window.View.Workspace;
        HostEntry? Find(Guid id) => servers.FirstOrDefault(s => s.Id == id);
        var saved = new SessionLayout { Tabs = [.. servers.Select(s => Tab(s.Id))], ActiveTab = 1 };

        workspace.Restore(saved, Find);
        Assert.Equal(3, workspace.Tabs.Count);
        Assert.Same(workspace.Tabs[1], workspace.CurrentTab);

        AppServices.SaveLayout();
        Assert.Equal(1, AppServices.LoadLayout().ActiveTab);
        workspace.Select(workspace.Tabs[0]);
        AppServices.SaveLayout();
        Assert.Equal(0, AppServices.LoadLayout().ActiveTab);
    });

    [Fact]
    public void AServerThatIsGone_DoesNotMoveTheOthersPlaces() => app.Run(window =>
    {
        HostEntry[] servers = [Server("one"), Server("two")];
        WorkspaceView workspace = window.View.Workspace;
        var saved = new SessionLayout { Tabs = [Tab(Guid.NewGuid()), .. servers.Select(s => Tab(s.Id))], ActiveTab = 1 };

        workspace.Restore(saved, id => servers.FirstOrDefault(s => s.Id == id));
        Assert.Equal(2, workspace.Tabs.Count);
        Assert.Same(workspace.Tabs[0], workspace.CurrentTab);
        Assert.Equal("one", workspace.ActiveHost!.Name);
    });
}
