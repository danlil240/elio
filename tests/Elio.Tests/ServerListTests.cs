using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>The list of servers beside the terminals, hidden and brought back.</summary>
[Collection(WindowCollection.Name)]
public sealed class ServerListTests(WindowFixture app)
{
    private static Rect Place(WindowDriver window, Control control) => new(control.TranslatePoint(default, window.Window)!.Value, control.Bounds.Size);

    private static void PressTheShortcut(WindowDriver window)
    {
        if (OperatingSystem.IsMacOS()) window.Press(PhysicalKey.S, RawInputModifiers.Control | RawInputModifiers.Meta);
        else window.Press(PhysicalKey.J, RawInputModifiers.Control | RawInputModifiers.Shift);
        window.Settle();
    }

    [Fact]
    public void TheList_IsHiddenToGiveTheTerminalsItsRoom_AndBroughtBack() => app.Run(window =>
    {
        HostListView list = window.View.HostList;
        WorkspaceView workspace = window.View.Workspace;
        string hint = L.T("Double-click a server on the left to connect.");
        Rect beside = Place(window, workspace);

        void IsShown(bool shown)
        {
            window.Settle();
            Assert.Equal(shown, list.IsVisible);
            Assert.Equal(shown, !workspace.ServersHidden);
            Assert.Equal(shown ? beside : new Rect(window.Window.ClientSize), Place(window, workspace));
            Assert.Equal(shown ? 0 : 1, window.All<Button>("show-servers").Count);

            // It speaks of the list, so it is only there with it.
            Assert.Equal(shown, WindowDriver.Texts(workspace).Contains(hint));
        }

        IsShown(true);
        window.Click(window.Find<Button>("hide-servers"));
        IsShown(false);
        window.Click(window.Find<Button>("show-servers"));
        IsShown(true);

        PressTheShortcut(window);
        IsShown(false);
        PressTheShortcut(window);
        IsShown(true);

        window.Run(L.T("Server list on / off"));
        IsShown(false);
    });

    [EngineFact]
    public void WhoeverTypedIntoTheList_TypesIntoTheTerminalOnceItIsHidden() => app.Run(window =>
    {
        using var server = new GreetingServer();
        _ = window.View.Workspace.OpenAsync(server.Entry);
        window.Until(() => window.View.Workspace.LiveConnections == 1, "the connection");
        var pane = (TerminalPane)Assert.Single(Assert.Single(window.View.Workspace.Tabs).AllPanes);

        TextBox search = window.View.HostList.GetVisualDescendants().OfType<TextBox>().First();
        window.Click(search);
        Assert.True(search.IsFocused);
        PressTheShortcut(window);
        Assert.True(pane.View.IsFocused);

        // And goes on typing there when it comes back.
        PressTheShortcut(window);
        Assert.True(window.View.HostList.IsVisible);
        Assert.True(pane.View.IsFocused);
    });

    [Theory]
    [InlineData(1200, null, 250)]
    [InlineData(1200, 320d, 320)]
    [InlineData(1200, 20d, 180)]
    [InlineData(1200, 5000d, 600)]
    [InlineData(700, 500d, 350)]
    [InlineData(200, 500d, 180)]
    [InlineData(double.PositiveInfinity, 400d, 400)]
    public void ItsWidth_LeavesRoomForTheTerminals(double room, double? wanted, double expected) => Assert.Equal(expected, HostListView.WidthIn(room, wanted));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ItsEdge_CanBeDragged_AndADoubleClickPutsItBack(bool fromTheRight) => app.Run(window =>
    {
        try
        {
            if (fromTheRight) window.View.FlowDirection = Avalonia.Media.FlowDirection.RightToLeft;
            window.Settle();
            HostListView list = window.View.HostList;
            double before = list.Bounds.Width;
            Border handle = window.Find<Border>("servers-width");
            Point at = handle.TranslatePoint(new Point(3, 200), window.Window)!.Value;
            Point to = at + new Vector(fromTheRight ? -60 : 60, 0);

            window.Window.MouseMove(at);
            window.Window.MouseDown(at, MouseButton.Left);
            window.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.Window.MouseUp(to, MouseButton.Left);
            window.Settle();

            Assert.Equal(before + 60, list.Bounds.Width, 4d);
            double? saved = WindowDriver.Saved<AppSettings>("SettingsStore").ServerListWidth;
            Assert.Equal(Math.Round(list.Width), saved);
            Assert.Equal(list.Width, window.OpenAnother().View.HostList.Width);

            Point edge = handle.TranslatePoint(new Point(3, 200), window.Window)!.Value;
            for (int click = 0; click < 2; click++)
            {
                window.Window.MouseDown(edge, MouseButton.Left);
                window.Window.MouseUp(edge, MouseButton.Left);
            }

            window.Settle();
            Assert.Equal(before, list.Bounds.Width);
            Assert.Null(WindowDriver.Saved<AppSettings>("SettingsStore").ServerListWidth);
        }
        finally
        {
            AppServices.Settings.ServerListWidth = null;
            AppServices.SaveSettings();
        }
    });

    /// <summary>What the next start will find.</summary>
    private static bool SavedAsHidden()
    {
        AppServices.SaveLayout();
        return WindowDriver.Saved<SessionLayout>("LayoutStore").ServersHidden;
    }

    [Fact]
    public void WhereItIsHidden_ItIsSoInANewWindow_AndAtTheNextStart() => app.Run(first =>
    {
        Assert.False(SavedAsHidden());
        first.View.ShowServers(false);
        first.Settle();
        Assert.True(SavedAsHidden());

        // A window that is opened from this one shows what this one shows. The one worked in last is the one that counts.
        WindowDriver second = first.OpenAnother();
        Assert.False(second.View.HostList.IsVisible);
        second.View.ShowServers(true);
        Assert.False(SavedAsHidden());
        first.Window.Activate();
        first.Settle();
        Assert.True(SavedAsHidden());

        // Closed, the last of them leaves behind what it was like.
        Assert.True(second.CloseFromOutside());
        Assert.True(first.CloseFromOutside());
        Assert.True(WindowDriver.Saved<SessionLayout>("LayoutStore").ServersHidden);
    });
}
