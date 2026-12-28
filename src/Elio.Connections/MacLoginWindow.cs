using System.Text;
using Elio.Core;
using Renci.SshNet;

namespace Elio.Connections;

/// <summary>Nobody is logged in on the Mac's screen, and the helper has not been set up for its login window.</summary>
public sealed class MacLoginWindowException() : InvalidOperationException(
    L.T("Nobody is logged in on the Mac's screen. Elio can show the login window too, once its helper is set up for it on the Mac. This is done once and needs the password of an administrator of the Mac."));

/// <summary>
/// The Mac's login window. A program of an account's own cannot show it: macOS runs only what is in
/// /Library/LaunchAgents there, as root. So a copy of the helper that belongs to root is put on the Mac, once, with sudo.
/// It runs only while somebody is connected: macOS starts it when a token is put into a folder administrators can write to.
/// </summary>
public static class MacLoginWindow
{
    internal const string Folder = "/Library/Application Support/Elio/login-window";
    internal const string Agent = "/Library/LaunchAgents/sh.elio.login-window.plist";

    /// <summary>Raised when what is set up on a Mac no longer fits what Elio asks of it. A newer helper alone does not.</summary>
    internal const string Format = "1";

    private const string Started = "elio:started", Done = "elio:done";

    /// <summary>
    /// Sets the helper up. Throws a <see cref="ShellFilesException"/> when sudo wants a password or did not take the one given,
    /// which is sent once, to sudo's input alone.
    /// </summary>
    public static async Task InstallAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, string? password, CancellationToken cancellation)
    {
        if (password is not null && password.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0) throw ShellConnection.SudoFailure("Sorry, try again", 1, passwordSent: true, "root");
        byte[] helper = MacScreenLauncher.Helper ?? throw new InvalidOperationException(L.T("This build of Elio does not carry the helper for a Mac."));

        using SshChain chain = await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
        string zip = await MacScreenLauncher.SendForLoginWindowAsync(chain, helper, cancellation).ConfigureAwait(false);

        using SshCommand command = chain.Last.CreateCommand(CommandLine(zip, Script(helper), withPassword: password is not null));
        Task running = command.ExecuteAsync(cancellation);
        using (Stream input = command.CreateInputStream())
        {
            if (password is not null) await input.WriteAsync(Encoding.UTF8.GetBytes(password + "\n"), cancellation).ConfigureAwait(false);
        }

        await running.ConfigureAwait(false);
        if (command.Result.Contains(Done, StringComparison.Ordinal)) return;
        if (!command.Result.Contains(Started, StringComparison.Ordinal)) throw ShellConnection.SudoFailure(command.Error, command.ExitStatus, password is not null, "root");
        throw new InvalidOperationException(L.T("The helper could not be set up on the Mac.") + (command.Error.Trim().Length > 0 ? "\n" + command.Error.Trim() : string.Empty));
    }

    // The script goes along as an argument, not as a file: a file of the account's could be changed before root reads it.
    internal static string CommandLine(string zip, string script, bool withPassword) =>
        $"""
        /bin/sh -c 'Z="$HOME/{zip}"; LC_ALL=C sudo {(withPassword ? "-S -p \"\"" : "-n")} /bin/sh -c "$(echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(script))} | /usr/bin/base64 -D)" elio "$Z"; E=$?; rm -f "$Z"; exit $E'
        """;

    /// <summary>What root runs. It takes the helper only if it is the one this Elio carries, byte for byte.</summary>
    internal static string Script(byte[] helper) =>
        $$"""
        echo {{Started}}
        set -eu
        umask 022
        PATH=/usr/bin:/bin:/usr/sbin:/sbin
        B="{{Folder}}"
        A="{{Agent}}"
        T=$(mktemp -d /private/var/root/elio.XXXXXX)
        trap 'rm -rf "$T"' EXIT
        cat "$1" > "$T/helper.zip"
        [ "$(shasum -a 256 < "$T/helper.zip" | cut -c1-64)" = {{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(helper))}} ] || { echo "The helper did not arrive whole." >&2; exit 1; }
        ditto -x -k "$T/helper.zip" "$T/new"
        chown -R root:wheel "$T/new"
        chmod -R go-w "$T/new"

        launchctl bootout loginwindow/sh.elio.login-window 2> /dev/null || true
        rm -f "$A"
        rm -rf "$B"
        mkdir -p "$B/out"
        ditto "$T/new/{{MacScreenLauncher.App}}" "$B/{{MacScreenLauncher.App}}"
        mkdir "$B/in"
        chown root:admin "$B/in"
        chmod 1730 "$B/in"
        cat > "$T/agent" <<PLIST
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>sh.elio.login-window</string>
          <key>LimitLoadToSessionType</key><array><string>LoginWindow</string></array>
          <key>ProcessType</key><string>Interactive</string>
          <key>ThrottleInterval</key><integer>1</integer>
          <key>ProgramArguments</key>
          <array>
            <string>$B/{{MacScreenLauncher.App}}/Contents/MacOS/elio-desktop-host</string>
            <string>--login-window</string><string>$B</string>
          </array>
          <key>QueueDirectories</key><array><string>$B/in</string></array>
          <key>StandardOutPath</key><string>$B/out/log</string>
          <key>StandardErrorPath</key><string>$B/out/log</string>
        </dict>
        </plist>
        PLIST
        install -o root -g wheel -m 644 "$T/agent" "$A"
        # macOS starts what is there when the login window next comes up. If it is up now, this is told to it.
        if [ "$(stat -f %Su /dev/console)" = root ]; then
          N=0
          until launchctl bootstrap loginwindow "$A" 2> "$T/said"; do
            N=$((N+1))
            [ $N -lt 10 ] || { cat "$T/said" >&2; exit 1; }
            sleep 0.5
          done
        fi
        echo {{Format}} > "$B/format"
        echo {{Done}}
        """.Replace("\r", string.Empty);
}
