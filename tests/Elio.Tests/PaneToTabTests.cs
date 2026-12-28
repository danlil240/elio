using Avalonia.Controls;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>A pane that leaves its split for a tab of its own, with what runs in it.</summary>
[Collection(WindowCollection.Name)]
public sealed class PaneToTabTests(WindowFixture app)
{
    private static TerminalPane Open(WindowDriver window, GreetingServer server)
    {
        WorkspaceView workspace = window.View.Workspace;
        int before = workspace.LiveConnections;
        _ = workspace.OpenAsync(server.Entry);
        window.Until(() => workspace.LiveConnections == before + 1 && server.Connections == 1, "the connection");
        return (TerminalPane)workspace.Tabs[^1].AllPanes.Single();
    }

    [EngineFact]
    public void ItsConnectionGoesOn_AndTheOtherPaneHasTheTabToItself() => app.Run(window =>
    {
        using GreetingServer left = new(), middle = new(), right = new();
        WorkspaceView workspace = window.View.Workspace;
        TerminalPane first = Open(window, left), second = Open(window, middle), third = Open(window, right);
        workspace.MergeTabs(second.Tab, first.Tab, Avalonia.Layout.Orientation.Horizontal);
        workspace.MergeTabs(third.Tab, first.Tab, Avalonia.Layout.Orientation.Vertical);
        WorkspaceTab together = Assert.Single(workspace.Tabs);
        var session = second.View.Session;
        Assert.NotNull(session);

        workspace.MoveToNewTab(second);
        window.Settle();
        Assert.Equal([together, second.Tab], workspace.Tabs);
        Assert.Same(second.Tab, workspace.CurrentTab);
        Assert.Null(second.Parent);
        Assert.Equal([second], second.Tab.AllPanes);
        Assert.Equal([first, third], together.AllPanes);
        Assert.Same(session, second.View.Session);
        Assert.Equal(3, workspace.LiveConnections);
        Assert.True(second.View.IsEffectivelyVisible);

        // The two that stayed are drawn next to each other, and then the last one alone.
        workspace.Select(together);
        window.Settle();
        Assert.True(first.View.IsEffectivelyVisible && third.View.IsEffectivelyVisible);
        workspace.MoveToNewTab(first);
        workspace.Select(together);
        window.Settle();
        Assert.Equal([together, first.Tab, second.Tab], workspace.Tabs);
        Assert.Same(third, together.Active);
        Assert.Same(third, together.Root);
        Assert.True(third.View.IsEffectivelyVisible);
        Assert.True(third.View.Bounds.Width > workspace.Bounds.Width / 2);
        Assert.Equal(3, workspace.LiveConnections);

        // It can go back into a split, and one that is alone stays where it is.
        workspace.MoveToNewTab(third);
        Assert.Equal(3, workspace.Tabs.Count);
        workspace.MergeTabs(third.Tab, second.Tab, Avalonia.Layout.Orientation.Horizontal);
        Assert.Equal(2, workspace.Tabs.Count);
    });

    [EngineFact]
    public void OneThatFillsItsTab_LeavesIt_AndTheOthersAreShownAgain() => app.Run(window =>
    {
        using GreetingServer left = new(), right = new();
        WorkspaceView workspace = window.View.Workspace;
        TerminalPane first = Open(window, left), second = Open(window, right);
        workspace.MergeTabs(second.Tab, first.Tab, Avalonia.Layout.Orientation.Horizontal);
        WorkspaceTab together = workspace.Tabs[0];
        together.Pinned = true;
        together.Active = second;
        workspace.ToggleZoom();
        Assert.Same(second, together.Zoomed);

        window.Run(L.T("Move pane to new tab"));
        window.Settle();
        Assert.Null(together.Zoomed);
        Assert.Equal([together, second.Tab], workspace.Tabs);
        Assert.False(second.Tab.Pinned);
        workspace.Select(together);
        window.Settle();
        Assert.True(first.View.IsEffectivelyVisible);
    });
}
