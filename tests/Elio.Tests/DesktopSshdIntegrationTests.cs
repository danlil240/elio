using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Elio.Connections;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Tests;

/// <summary>
/// What a desktop that is opened through SSH takes from its computer besides the picture, on a real server. An agent for
/// SSH keys stands in for the X server: it listens on a socket as well, and is on every computer with OpenSSH. Opt-in like
/// <see cref="SshdIntegrationTests"/>.
/// </summary>
public sealed class DesktopSshdIntegrationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshdTarget Target => SshdTarget.FromEnvironment()!;

    private static async Task<SshClient> ConnectAsync()
    {
        var server = new SshClient(Target.Host, Target.Port, Target.User, Target.Password);
        await server.ConnectAsync(CancellationToken.None).WaitAsync(Patience);
        return server;
    }

    // Starts an agent that listens there, and takes it away again.
    private static async Task WithAgentAsync(string socket, Func<Task> test)
    {
        string started = await ShellSshdIntegrationTests.OutsideAsync($"ssh-agent -a {socket}");
        Match agent = Regex.Match(started, "SSH_AGENT_PID=([0-9]+)");
        Assert.True(agent.Success, started);
        try
        {
            await test();
        }
        finally
        {
            await ShellSshdIntegrationTests.OutsideAsync($"kill {agent.Groups[1].Value}; rm -f {socket}");
        }
    }

    [SshdFact]
    public async Task ASocketOnTheServer_IsSpokenTo()
    {
        string socket = "/tmp/elio-socket-" + Guid.NewGuid().ToString("N");
        using SshClient server = await ConnectAsync();
        await WithAgentAsync(socket, async () =>
        {
            for (int i = 0; i < 3; i++)
            {
                // Which keys it has, and that it has none.
                await using Stream agent = await Task.Run(() => server.OpenLocalSocket(socket)).WaitAsync(Patience);
                await agent.WriteAsync(new byte[] { 0, 0, 0, 1, 11 }).AsTask().WaitAsync(Patience);
                byte[] answer = new byte[9];
                await agent.ReadExactlyAsync(answer).AsTask().WaitAsync(Patience);
                Assert.Equal([0, 0, 0, 5, 12, 0, 0, 0, 0], answer);

                // It hangs up on whoever sends it nonsense.
                await agent.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0 }).AsTask().WaitAsync(Patience);
                Assert.Equal(0, await agent.ReadAsync(answer).AsTask().WaitAsync(Patience));
            }
        });

        // Where nobody listens the server says so, and the connection goes on.
        await Assert.ThrowsAsync<SshException>(() => Task.Run(() => server.OpenLocalSocket(socket)).WaitAsync(Patience));
        using SshCommand command = server.CreateCommand("echo still here");
        await command.ExecuteAsync(CancellationToken.None).WaitAsync(Patience);
        Assert.Equal("still here", command.Result.Trim());
    }

    [SshdFact]
    public async Task TheDisplaysOfTheServer_AreFoundWithWhatLetsAProgramIn()
    {
        // The cookies are in a file that only programs that already run there know of.
        const int Display = 4711;
        string cookies = "/tmp/elio cookies " + Guid.NewGuid().ToString("N");
        using SshClient server = await ConnectAsync();
        string sleeps = await ShellSshdIntegrationTests.OutsideAsync(
            $"mkdir -p /tmp/.X11-unix; rm -f /tmp/.X11-unix/X{Display}; printf '\\001\\000\\000\\002pc\\000\\0044711\\000\\022MIT-MAGIC-COOKIE-1\\000\\020abcdefghijklmnop' > '{cookies}'; XAUTHORITY='{cookies}' nohup sleep 60 > /dev/null 2>&1 & echo $!");
        try
        {
            Assert.DoesNotContain(Display, (await XDisplays.FindAsync(server, CancellationToken.None).WaitAsync(Patience)).Displays);
            await WithAgentAsync($"/tmp/.X11-unix/X{Display.ToString(CultureInfo.InvariantCulture)}", async () =>
            {
                XDisplays.Found found = await XDisplays.FindAsync(server, CancellationToken.None).WaitAsync(Patience);
                Assert.Contains(Display, found.Displays);
                Assert.Equal((await ShellSshdIntegrationTests.OutsideAsync("uname -n")).Trim(), found.Host);
                Assert.Contains("abcdefghijklmnop", XDisplays.CookiesFor(found, Display).Select(Encoding.ASCII.GetString));

                // What listens there is no X server, and is not taken for one.
                using SshTunnel tunnel = await SshTunnel.OpenAsync([Target.Endpoint()], (_, _) => true, 5900 + Display, CancellationToken.None).WaitAsync(Patience);
                var nowhere = new ShownDesktop(() => (1, 1), () => (0, 0), (_, _) => { });
                Assert.Null(await tunnel.OpenClipboardAsync(nowhere, CancellationToken.None).WaitAsync(Patience));
            });
        }
        finally
        {
            await ShellSshdIntegrationTests.OutsideAsync($"kill {sleeps.Trim()}; rm -f '{cookies}'");
        }
    }

    [SshdFact]
    public async Task FilesThatArePastedThere_GetAFolderForTheUserAlone()
    {
        using SshTunnel tunnel = await SshTunnel.OpenAsync([Target.Endpoint()], (_, _) => true, 5900, CancellationToken.None).WaitAsync(Patience);
        var folders = new List<string>();
        try
        {
            for (int i = 0; i < 2; i++) folders.Add(Assert.IsType<string>(await tunnel.MakePasteFolderAsync(CancellationToken.None).WaitAsync(Patience)));
            Assert.NotEqual(folders[0], folders[1]);
            Assert.Equal("drwx------ drwx------ 0", await SayAsync($"echo $(ls -ld {folders[0]} {folders[1]} | cut -c1-10) $(ls -A {folders[0]} | wc -l)"));

            // The one of an earlier day goes, with what is in it.
            await SayAsync($"mkdir {folders[0]}/deep && echo text > {folders[0]}/deep/file && touch -t 202001010000 {folders[0]}");
            folders.Add(Assert.IsType<string>(await tunnel.MakePasteFolderAsync(CancellationToken.None).WaitAsync(Patience)));
            Assert.Equal("gone there there", await SayAsync($"for f in {string.Join(' ', folders)}; do [ -d $f ] && echo there || echo gone; done | xargs"));
        }
        finally
        {
            await SayAsync("rm -rf " + string.Join(' ', folders));
        }
    }

    [SshdTheory]
    [InlineData("/var/tmp")]
    [InlineData("$HOME/.cache")]
    [InlineData("$HOME")]
    public async Task PastedFilesOfEarlierDays_AreTakenAwayWhereverTheyAre(string place)
    {
        // One of an earlier day, one of today, and one that has only a similar name.
        string old = $"{place}/elio-paste-{Guid.NewGuid().ToString("N")[..8]}";
        string today = $"{place}/elio-paste-{Guid.NewGuid().ToString("N")[..8]}";
        string all = $"\"{old}\" \"{today}\" \"{old}-mine\"";
        using SshTunnel tunnel = await SshTunnel.OpenAsync([Target.Endpoint()], (_, _) => true, 5900, CancellationToken.None).WaitAsync(Patience);
        string? made = null;
        try
        {
            await SayAsync($"mkdir -p \"{old}/deep\" {all} && echo text > \"{old}/deep/file\" && touch -t 202001010000 \"{old}\" \"{old}-mine\"");
            made = await tunnel.MakePasteFolderAsync(CancellationToken.None).WaitAsync(Patience);
            Assert.NotNull(made);
            Assert.Equal("gone there there", await SayAsync($"for f in {all}; do [ -d \"$f\" ] && echo there || echo gone; done | xargs"));
        }
        finally
        {
            await SayAsync($"rm -rf {all} {made}");
        }
    }

    private static async Task<string> SayAsync(string command) => (await ShellSshdIntegrationTests.OutsideAsync(command)).Trim();
}
