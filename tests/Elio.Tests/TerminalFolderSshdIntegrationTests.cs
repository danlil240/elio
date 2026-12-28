using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elio.Connections;
using static Elio.Tests.ShellSshdIntegrationTests;

namespace Elio.Tests;

/// <summary>Which folder a terminal is in, asked of a real server beside its shell. Opt-in like <see cref="SshdIntegrationTests"/>.</summary>
public sealed class TerminalFolderSshdIntegrationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshdTarget Target => SshdTarget.FromEnvironment()!;

    private static Task<SshTransport> TerminalAsync(bool share = false) =>
        SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, (_, _) => true, null, new SshShellOptions(ShareConnection: share), CancellationToken.None).WaitAsync(Patience);

    private static Task<string?> FolderAsync(SshTransport terminal, string? known = null) =>
        terminal.Files.FolderOfTerminalAsync(known, CancellationToken.None).WaitAsync(Patience);

    // Types a line and waits until the shell has got to the end of it.
    private static async Task DoAsync(SshTransport terminal, string line)
    {
        await terminal.WriteAsync(Encoding.UTF8.GetBytes(line + "; echo do''ne\r"), CancellationToken.None);
        await UntilHeardAsync(terminal, "done");
    }

    private static async Task UntilHeardAsync(SshTransport terminal, string wanted)
    {
        var heard = new StringBuilder();
        byte[] buffer = new byte[4096];
        while (!heard.ToString().Contains(wanted, StringComparison.Ordinal))
        {
            int count = await terminal.ReadAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Patience);
            Assert.True(count > 0, "The shell ended: " + heard);
            heard.Append(Encoding.UTF8.GetString(buffer, 0, count));
        }
    }

    private static async Task InOwnFolderAsync(Func<string, Task> test)
    {
        string folder = (await OutsideAsync("readlink -f \"$(mktemp -d)\"")).TrimEnd('\n');
        try
        {
            await test(folder);
        }
        finally
        {
            await OutsideAsync($"rm -rf -- '{folder}'");
        }
    }

    [SshdFact]
    public Task AShell_IsWhereItWent() => InOwnFolderAsync(async folder =>
    {
        await using SshTransport terminal = await TerminalAsync();
        await DoAsync(terminal, "true");
        Assert.Equal((await OutsideAsync("cd; pwd -P")).TrimEnd('\n'), await FolderAsync(terminal));

        string odd = folder + "/it's (a) \"folder\" é %41 ";
        await DoAsync(terminal, $"mkdir {PosixQuote.Single(odd)}; ln -s {PosixQuote.Single(odd)} {folder}/link; cd {folder}/link");
        Assert.Equal(odd, await FolderAsync(terminal));

        // Known by another name, it is still where it was thought to be.
        Assert.Equal(folder + "/link", await FolderAsync(terminal, folder + "/link"));
        Assert.Equal(odd, await FolderAsync(terminal, folder));
        Assert.Equal(odd, await FolderAsync(terminal, folder + "/no such folder"));

        await DoAsync(terminal, "cd /");
        Assert.Equal("/", await FolderAsync(terminal, folder));

        // One that has been removed is nowhere to go to.
        await DoAsync(terminal, $"mkdir {folder}/gone; cd {folder}/gone; rmdir {folder}/gone");
        Assert.Null(await FolderAsync(terminal, folder));
    });

    [SshdFact]
    public Task AProgramInFront_IsWhatCounts() => InOwnFolderAsync(async folder =>
    {
        await using SshTransport terminal = await TerminalAsync();
        await DoAsync(terminal, $"mkdir {folder}/a {folder}/b; cd {folder}/a");

        // A shell started from the first one goes its own way, and when it ends the first one is where it was. A line typed
        // before the first one has let go of the terminal would never end for the second, so that one says when it is there.
        await terminal.WriteAsync("sh -c 'echo re\"\"ady; exec sh'\r"u8.ToArray(), CancellationToken.None);
        await UntilHeardAsync(terminal, "ready");
        await DoAsync(terminal, $"cd {folder}/b");
        Assert.Equal(folder + "/b", await FolderAsync(terminal, folder + "/a"));
        await terminal.WriteAsync("exit\r"u8.ToArray(), CancellationToken.None);
        await DoAsync(terminal, "true");
        Assert.Equal(folder + "/a", await FolderAsync(terminal, folder + "/b"));

        await terminal.WriteAsync(Encoding.UTF8.GetBytes($"sh -c 'cd {folder}/b && echo re\"\"ady && sleep 100'\r"), CancellationToken.None);
        await UntilHeardAsync(terminal, "ready");
        Assert.Equal(folder + "/b", await FolderAsync(terminal, folder + "/a"));
    });

    [SshdFact]
    public Task OnlyAShellThatWaitsForCommands_IsToldFromOtherPrograms() => InOwnFolderAsync(async folder =>
    {
        await OutsideAsync($"echo 'echo ready; read x' > {folder}/script");
        await using SshTransport terminal = await TerminalAsync();
        async Task<bool> ShellAsync() => await terminal.Files.DoesShellWaitAsync(CancellationToken.None).WaitAsync(Patience) ?? throw new InvalidOperationException("The server cannot tell.");
        await DoAsync(terminal, "true");
        Assert.True(await ShellAsync());

        // A program, a script, and a command given to a shell. What is typed would go to each of them.
        foreach (string program in new[] { "cat", $"bash {folder}/script", "bash -c 'echo rea\"\"dy; read x; true'" })
        {
            await terminal.WriteAsync(Encoding.UTF8.GetBytes((program == "cat" ? "echo rea\"\"dy; cat" : program) + "\r"), CancellationToken.None);
            await UntilHeardAsync(terminal, "ready");
            for (int i = 0; i < 20 && await ShellAsync(); i++) await Task.Delay(50);
            Assert.False(await ShellAsync(), program);
            await terminal.WriteAsync("\u0003"u8.ToArray(), CancellationToken.None);

            // What is typed before the program is gone goes with it.
            for (int i = 0; i < 100 && !await ShellAsync(); i++) await Task.Delay(50);
            Assert.True(await ShellAsync(), "after " + program);
        }

        // Another shell in place of the first, which may take what is typed too early with it.
        await terminal.WriteAsync("echo rea\"\"dy; exec bash -i\r"u8.ToArray(), CancellationToken.None);
        await UntilHeardAsync(terminal, "ready");
        await Task.Delay(500);
        await DoAsync(terminal, "true");
        for (int i = 0; i < 100 && !await ShellAsync(); i++) await Task.Delay(50);
        Assert.True(await ShellAsync(), "another shell");
    });

    /// <summary>
    /// A shell is in front during its whole login, and what is typed then goes to whatever that turns into. Its profile runs
    /// a program, then one that sets the terminal the way a shell does at its prompt, and then it asks something, as some do.
    /// </summary>
    [SshdTheory]
    [InlineData("bash -i", ".bashrc", "read x; read -n 1 x")]
    [InlineData("zsh -i", ".zshrc", "read x; read -k 1 x")]
    [InlineData("fish -i", ".config/fish/config.fish", "")]
    [InlineData("ash -i", ".profile", "read x")]
    [InlineData("dash -i", ".profile", "read x")]
    [InlineData("mksh -i", ".profile", "read x")]
    [InlineData("ksh93 -i", ".profile", "read x; set -o emacs && read x")]
    public Task AShellThatIsBusyWithItsProfile_DoesNotWaitForCommands(string shell, string profile, string questions) => InOwnFolderAsync(async folder =>
    {
        // Not every server these run against has them all.
        string program = shell[..shell.IndexOf(' ')];
        if ((await OutsideAsync($"command -v {program} || true")).Length == 0) return;

        await using SshTransport terminal = await TerminalAsync();
        Task<bool?> WaitsAsync() => terminal.Files.DoesShellWaitAsync(CancellationToken.None).WaitAsync(Patience);
        Task TypeAsync(string text) => terminal.WriteAsync(Encoding.UTF8.GetBytes(text), CancellationToken.None).AsTask();

        // Each step says that it has begun, and ends once it is told to: the programs through a pipe, the questions with a key.
        string[] steps = [$"cat {folder}/pipe", $"stty raw -echo; cat {folder}/pipe; stty sane", .. questions.Split("; ", StringSplitOptions.RemoveEmptyEntries)];
        string lines = string.Join('\n', steps.Select((step, i) => $"echo st''ep-{i}\n{step}"));
        await OutsideAsync($"mkdir -p {folder}/.config/fish; mkfifo {folder}/pipe; cat > {folder}/{profile} <<'EOF'\n{lines}\nEOF");
        await DoAsync(terminal, "true");
        await TypeAsync($"exec env HOME={folder} ENV={folder}/.profile {shell}\r");

        // fish asks the terminal what it is, and waits for the answer before it shows its prompt.
        var heard = new StringBuilder();
        Task listening = ListenAsync();
        for (int i = 0; i < steps.Length; i++)
        {
            await UntilSaidAsync("step-" + i);
            await Task.Delay(200);
            Assert.False(await WaitsAsync(), steps[i]);
            if (steps[i].Contains("cat", StringComparison.Ordinal)) await OutsideAsync($"echo > {folder}/pipe");
            else await TypeAsync(" \r");
        }

        await UntilWaitsAsync();
        // Some of them sleep themselves, without another program in front.
        await TypeAsync("echo re\"\"ady; sleep 100\r");
        await UntilSaidAsync("ready");
        Assert.False(await WaitsAsync(), "a command");
        await TypeAsync("\u0003");
        await UntilWaitsAsync();

        string Heard()
        {
            lock (heard) return heard.ToString();
        }

        async Task ListenAsync()
        {
            byte[] buffer = new byte[4096];
            int answered = 0;
            while (await terminal.ReadAsync(buffer, CancellationToken.None) is > 0 and int count)
            {
                lock (heard) heard.Append(Encoding.UTF8.GetString(buffer, 0, count));
                for (int asked = Regex.Count(Heard(), @"\u001b\[0?c"); answered < asked; answered++) await TypeAsync("\u001b[?62;22c");
            }
        }

        async Task UntilSaidAsync(string wanted)
        {
            for (int i = 0; i < 400 && !Heard().Contains(wanted, StringComparison.Ordinal); i++) await Task.Delay(50);
            Assert.True(Heard().Contains(wanted, StringComparison.Ordinal), $"Waited in vain for {wanted}, heard: {Heard()} {listening.Exception}");
        }

        async Task UntilWaitsAsync()
        {
            // Once is enough: a shell may draw its prompt anew right after, and is busy with that for a moment.
            for (int i = 0; i < 100; i++)
            {
                if (await WaitsAsync() == true) return;
                await Task.Delay(50);
            }

            string state = await OutsideAsync($"for p in $(pgrep {program}); do cat /proc/$p/stat; tr '\\0' ' ' < /proc/$p/cmdline; stty -a < /proc/$p/fd/0; done 2>&1; true");
            Assert.Fail($"No prompt, heard: {JsonSerializer.Serialize(Heard())}\n{state}");
        }
    });

    [SshdFact]
    public Task InsideTmux_TheShellThatIsShownCounts() => InOwnFolderAsync(async folder =>
    {
        // Not every server these run against has it.
        if ((await OutsideAsync("command -v tmux || true")).Length == 0) return;

        string session = "elio-test-" + Guid.NewGuid().ToString("N")[..8];
        await using SshTransport terminal = await TerminalAsync();
        await DoAsync(terminal, $"mkdir {folder}/a \"{folder}/b é\"");
        await terminal.WriteAsync(Encoding.UTF8.GetBytes($"tmux new -s {session} -c {folder}/a\r"), CancellationToken.None);
        try
        {
            await UntilHeardAsync(terminal, "[" + session[..4]);
            Assert.Equal(folder + "/a", await FolderAsync(terminal));

            // Another window of it, in another folder, and then the first one again.
            await OutsideAsync($"tmux new-window -t {session} -c \"{folder}/b é\"");
            Assert.Equal(folder + "/b é", await FolderAsync(terminal, folder + "/a"));
            await OutsideAsync($"tmux last-window -t {session}");
            Assert.Equal(folder + "/a", await FolderAsync(terminal, folder + "/b é"));
        }
        finally
        {
            await OutsideAsync($"tmux kill-session -t {session}");
        }
    });

    [SshdFact]
    public async Task TwoTerminalsOnOneConnection_AreNotTakenForEachOther()
    {
        await using SshTransport first = await TerminalAsync(share: true);
        await DoAsync(first, "cd /tmp");
        Assert.Equal("/tmp", await FolderAsync(first));

        await using (SshTransport second = await TerminalAsync(share: true))
        {
            await DoAsync(second, "cd /");
            Assert.Null(await FolderAsync(first));
            Assert.Null(await FolderAsync(second));
        }
    }
}
