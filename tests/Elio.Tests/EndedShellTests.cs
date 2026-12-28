using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>What becomes of a terminal whose shell or connection has ended.</summary>
[Collection(WindowCollection.Name)]
public sealed class EndedShellTests(WindowFixture app)
{
    private static TerminalPane Open(WindowDriver window, GreetingServer server)
    {
        WorkspaceView workspace = window.View.Workspace;
        int before = workspace.LiveConnections;
        _ = workspace.OpenAsync(server.Entry);
        window.Until(() => workspace.LiveConnections == before + 1 && server.Connections == 1, "the connection");
        return (TerminalPane)workspace.Tabs[^1].AllPanes.Single();
    }

    // As if it had been open for a while: one that ends as soon as it begins stays, whatever the setting.
    private static void LongAgo(TerminalPane pane) => pane.StartedAt = Environment.TickCount64 - 60_000;

    private static void WithTheSetting(Action test)
    {
        AppServices.Settings.CloseWhenShellEnds = true;
        try
        {
            test();
        }
        finally
        {
            AppServices.Settings.CloseWhenShellEnds = false;
        }
    }

    [EngineFact]
    public void ItStays_AndEnterOpensItAgain() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Open(window, server);
        LongAgo(pane);
        pane.View.Focus();

        server.End();
        window.Until(() => pane.StatusMessage == L.T("Connection closed."), "the end to be shown");
        window.Settle();
        Assert.Single(window.View.Workspace.Tabs);

        window.Press(PhysicalKey.Enter);
        window.Until(() => server.Connections == 1 && window.View.Workspace.LiveConnections == 1, "the new connection");
        Assert.True(pane.View.IsFocused);
    });

    [EngineFact]
    public void OneThatIsNotTypedInto_DoesNotTakeTheKeyboard() => app.Run(window =>
    {
        using var server = new GreetingServer();
        TerminalPane pane = Open(window, server);
        TextBox search = window.View.HostList.GetVisualDescendants().OfType<TextBox>().First();
        window.Click(search);

        server.End();
        window.Until(() => pane.StatusMessage == L.T("Connection closed."), "the end to be shown");
        window.Settle();
        Assert.True(search.IsFocused);
    });

    [EngineFact]
    public void WithTheSetting_ItsTabGoes() => app.Run(window => WithTheSetting(() =>
    {
        using var server = new GreetingServer();
        WorkspaceView workspace = window.View.Workspace;
        LongAgo(Open(window, server));

        server.End();
        window.Until(() => workspace.Tabs.Count == 0, "the tab to go");
    }));

    [EngineFact]
    public void WithTheSetting_ABrokenConnectionStays_AndOneThatEndedAtOnceToo() => app.Run(window => WithTheSetting(() =>
    {
        using var broken = new GreetingServer();
        TerminalPane first = Open(window, broken);
        LongAgo(first);
        broken.Break();
        window.Until(() => first.StatusMessage == L.T("Connection closed."), "the break to be shown");

        using var brief = new GreetingServer();
        TerminalPane second = Open(window, brief);
        second.StartedAt = Environment.TickCount64;
        brief.End();
        window.Until(() => second.StatusMessage == L.T("Connection closed."), "the end to be shown");

        window.Settle();
        Assert.Equal(2, window.View.Workspace.Tabs.Count);
    }));
}
