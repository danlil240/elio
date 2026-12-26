using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>What the mouse does to the tabs in the strip.</summary>
/// <remarks>
/// The tabs are opened as a saved workspace opens them. Nobody has given a password for their servers, so each waits
/// for a click and none connects.
/// </remarks>
[Collection(WindowCollection.Name)]
public sealed class TabStripTests(WindowFixture app)
{
    private static List<WorkspaceTab> Open(WindowDriver window, params TabLayout[] tabs)
    {
        List<HostEntry> servers = tabs.Select(tab => new HostEntry { Name = tab.Title!, Kind = HostKind.Ssh, Address = "tab-strip-test.invalid", User = "nobody" }).ToList();
        for (int i = 0; i < tabs.Length; i++) tabs[i].Root = new PaneLayout { HostId = servers[i].Id };

        Assert.Equal(tabs.Length, window.View.Workspace.OpenTabs(tabs, id => servers.Find(server => server.Id == id)));
        window.Settle();
        return [.. window.View.Workspace.Tabs];
    }

    // The strip is drawn again whenever a tab changes, so what shows a tab is looked up each time.
    private static Control Header(WindowDriver window, WorkspaceTab tab)
    {
        TabStripPanel strip = Assert.Single(window.View.Workspace.GetVisualDescendants().OfType<TabStripPanel>());
        return strip.Children[window.View.Workspace.Tabs.ToList().IndexOf(tab)];
    }

    private static Point Middle(WindowDriver window, Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window.Window)!.Value;

    [Fact]
    public void TheMiddleButton_ClosesTheTabUnderThePointer() => app.Run(window =>
    {
        WorkspaceView workspace = window.View.Workspace;
        List<WorkspaceTab> tabs = Open(window, new TabLayout { Title = "one" }, new TabLayout { Title = "two" }, new TabLayout { Title = "three" });
        Assert.Same(tabs[2], workspace.CurrentTab);

        // A tab behind goes, and the one in front stays there.
        window.Click(Header(window, tabs[0]), MouseButton.Middle);
        window.Settle();
        Assert.Equal([tabs[1], tabs[2]], workspace.Tabs);
        Assert.Same(tabs[2], workspace.CurrentTab);

        // So does the one in front, and the next one takes its place.
        window.Click(Header(window, tabs[2]), MouseButton.Middle);
        window.Settle();
        Assert.Equal([tabs[1]], workspace.Tabs);
        Assert.Same(tabs[1], workspace.CurrentTab);
    });

    [Fact]
    public void TheMiddleButton_LeavesAPinnedTab() => app.Run(window =>
    {
        List<WorkspaceTab> tabs = Open(window, new TabLayout { Title = "pinned", Pinned = true }, new TabLayout { Title = "other" });

        window.Click(Header(window, tabs[0]), MouseButton.Middle);
        window.Settle();
        Assert.Equal(tabs, window.View.Workspace.Tabs);
    });

    [Fact]
    public void TheMiddleButton_LetGoOfOutsideTheTab_ClosesNothing() => app.Run(window =>
    {
        List<WorkspaceTab> tabs = Open(window, new TabLayout { Title = "one" }, new TabLayout { Title = "two" });
        Point pressed = Middle(window, Header(window, tabs[0]));
        Point released = Middle(window, Header(window, tabs[1]));

        window.Window.MouseMove(pressed);
        window.Window.MouseDown(pressed, MouseButton.Middle);
        window.Window.MouseMove(released);
        window.Window.MouseUp(released, MouseButton.Middle);
        window.Settle();
        Assert.Equal(tabs, window.View.Workspace.Tabs);
    });
}
