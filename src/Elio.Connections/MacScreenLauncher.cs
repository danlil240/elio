using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;
using Renci.SshNet;

namespace Elio.Connections;

/// <summary>A running helper and the way to it. Disposing it takes the tunnel down, which ends the helper.</summary>
public sealed class MacScreenLink(Stream stream, string token, IDisposable carrier, string home = "", bool atLoginWindow = false) : IDisposable
{
    public Stream Stream { get; } = stream;
    public string Token { get; } = token;
    public string Home { get; } = home;

    /// <summary>Whether it shows the login window, which goes when somebody logs in.</summary>
    public bool AtLoginWindow { get; } = atLoginWindow;

    public void Dispose()
    {
        Stream.Dispose();
        carrier.Dispose();
    }
}

/// <summary>
/// Puts Elio's screen helper on a Mac over SSH, starts it in the session on the Mac's screen and tunnels to it.
/// The helper listens on the Mac alone and wants a token written into a folder only this account can read.
/// Where nobody is logged in, the one that <see cref="MacLoginWindow"/> set up is asked for instead.
/// </summary>
public static class MacScreenLauncher
{
    private const string Folder = "Library/Application Support/Elio/desktop-host";
    internal const string App = "Elio Desktop Host.app";
    private const string LoginWindow = "elio:login-window", NotSetUp = "elio:not-set-up", SomebodyElse = "elio:somebody-else";

    private static readonly Lazy<byte[]?> Embedded = new(() =>
    {
        using Stream? resource = typeof(MacScreenLauncher).Assembly.GetManifestResourceStream("Elio.MacHost.zip");
        if (resource is null) return null;
        var copy = new MemoryStream();
        resource.CopyTo(copy);
        return copy.ToArray();
    });

    /// <summary>The helper, zipped. Null in a build made without it.</summary>
    public static byte[]? Helper => Embedded.Value;

    public static async Task<MacScreenLink> StartAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, MacScreenWish wish, CancellationToken cancellation)
    {
        byte[] helper = Helper ?? throw new InvalidOperationException(L.T("This build of Elio does not carry the helper for a Mac."));
        string version = Convert.ToHexString(SHA256.HashData(helper))[..16];
        string id = RandomNumberGenerator.GetHexString(12, lowercase: true);
        string token = RandomNumberGenerator.GetHexString(48, lowercase: true);

        SshChain chain = await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
        TcpClient? client = null;
        try
        {
            string found = await RunAsync(chain, $"""
                [ "$(uname -s)" = Darwin ] || exit 3
                D="$HOME/{Folder}"
                mkdir -p "$D/run" "$D/clip" && chmod 700 "$D" "$D/run" "$D/clip" || exit 4
                find "$D/clip" -mindepth 1 -maxdepth 1 -mtime +1 2>/dev/null | while read -r old; do rm -rf "$old"; done
                printf "%s\n" "$HOME"
                [ -d "$D/{App}" ] && cat "$D/version" 2>/dev/null
                exit 0
                """, cancellation).ConfigureAwait(false);
            string[] lines = found.Split('\n', 2);
            (string home, string installed) = (lines[0].Trim(), lines.Length > 1 ? lines[1].Trim() : string.Empty);

            if (installed != version) await UploadAsync(chain, helper, $"{Folder}/helper.zip", cancellation).ConfigureAwait(false);
            await UploadAsync(chain, Encoding.ASCII.GetBytes(token), $"{Folder}/run/{id}.token", cancellation).ConfigureAwait(false);

            string said = await RunAsync(chain, $"""
                D="$HOME/{Folder}"
                cd "$D" || exit 4
                if [ -f helper.zip ]; then
                  rm -rf "{App}" && /usr/bin/ditto -x -k helper.zip . && rm helper.zip && printf %s {version} > version || exit 5
                fi
                R="$D/run/{id}"
                P="$R.port"
                i=0
                until /usr/bin/open -n --stdout "$R.log" --stderr "$R.log" "$D/{App}" --args --token-file "$R.token" --port-file "$P"{Options(wish)} 2> "$R.open"; do
                  W="$(stat -f %Su /dev/console)"
                  if [ "$W" = root ]; then
                    L="{MacLoginWindow.Folder}"
                    if [ "$(cat "$L/format" 2>/dev/null)" != {MacLoginWindow.Format} ] || [ ! -w "$L/in" ]; then
                      echo {NotSetUp}
                      rm -f "$R.token" "$R.open"
                      exit 0
                    fi
                    echo {LoginWindow}
                    P="$L/out/{id}.port"
                    umask 077
                    printf "%s\n%s\n" "$(cat "$R.token")" "{Options(wish)}" > "$L/in/{id}.token"
                    break
                  fi
                  if [ "$W" != "$(id -un)" ]; then
                    echo {SomebodyElse}
                    rm -f "$R.token" "$R.open"
                    exit 0
                  fi
                  # Somebody has just logged in, and the desktop is still on its way.
                  i=$((i+1))
                  if [ $i -ge 15 ]; then
                    cat "$R.open" >&2
                    rm -f "$R.token" "$R.open"
                    exit 6
                  fi
                  sleep 1
                done
                i=0
                while [ ! -s "$P" ] && [ $i -lt 100 ]; do sleep 0.1; i=$((i+1)); done
                if [ -s "$P" ]; then cat "$P"; else cat "$R.log" 2>/dev/null || tail -n 5 "$L/out/log"; fi
                rm -f "$R.port" "$R.log" "$R.token" "$R.open"
                """, cancellation).ConfigureAwait(false);

            if (said.Contains(NotSetUp, StringComparison.Ordinal)) throw new MacLoginWindowException();
            if (said.Contains(SomebodyElse, StringComparison.Ordinal))
                throw new InvalidOperationException(L.T("Another account is logged in on the Mac's screen. Its screen can be opened with the login of that account."));
            bool atLoginWindow = said.Contains(LoginWindow, StringComparison.Ordinal);

            // The port is the last thing said: a device sends what a command warns of along with what it answers.
            if (!int.TryParse(said.Trim().Split('\n')[^1].Trim(), out int port) || port is < 1 or > 65535) throw new InvalidOperationException(NotStarted(said));

            var tunnel = new ForwardedPortLocal("127.0.0.1", "127.0.0.1", (uint)port);
            chain.Last.AddForwardedPort(tunnel);
            tunnel.Start();

            client = new TcpClient { NoDelay = true };
            await client.ConnectAsync("127.0.0.1", (int)tunnel.BoundPort, cancellation).ConfigureAwait(false);
            return new MacScreenLink(client.GetStream(), token, new Carrier(client, chain), home, atLoginWindow);
        }
        catch
        {
            client?.Dispose();
            chain.Dispose();
            throw;
        }
    }

    /// <summary>Puts the helper into the account's own folder on the Mac, from where <see cref="MacLoginWindow"/> takes it. Gives its path in the home folder.</summary>
    internal static async Task<string> SendForLoginWindowAsync(SshChain chain, byte[] helper, CancellationToken cancellation)
    {
        await RunAsync(chain, $"""[ "$(uname -s)" = Darwin ] || exit 3; mkdir -p "$HOME/{Folder}/run" && chmod 700 "$HOME/{Folder}" "$HOME/{Folder}/run" """, cancellation).ConfigureAwait(false);
        string path = $"{Folder}/run/{RandomNumberGenerator.GetHexString(12, lowercase: true)}.zip";
        await UploadAsync(chain, helper, path, cancellation).ConfigureAwait(false);
        return path;
    }

    internal static string Options(MacScreenWish wish) => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{(wish.MaxWidth is { } width ? $" --max-width {width}" : string.Empty)}{(wish.FramesPerSecond is { } frames ? $" --fps {frames}" : string.Empty)}");

    // Written through a command on the same connection: a way there may carry only one, so file
    // transfer, which would take another, is not used.
    private static async Task UploadAsync(SshChain chain, byte[] content, string path, CancellationToken cancellation)
    {
        using SshCommand command = chain.Last.CreateCommand($"/bin/sh -c 'umask 077; cat > \"$HOME/{path}\"'");
        Task running = command.ExecuteAsync(cancellation);
        using (Stream input = command.CreateInputStream())
        {
            await input.WriteAsync(content, cancellation).ConfigureAwait(false);
        }

        await running.ConfigureAwait(false);
        if (command.ExitStatus != 0) throw new InvalidOperationException(NotStarted(command.Error + command.Result));
    }

    // The login shell may be any shell, so the script is handed to sh. It holds no single quotes.
    private static async Task<string> RunAsync(SshChain chain, string script, CancellationToken cancellation)
    {
        using SshCommand command = chain.Last.CreateCommand($"/bin/sh -c '{script.Replace("\r", string.Empty)}'");
        await command.ExecuteAsync(cancellation).ConfigureAwait(false);
        if (command.ExitStatus == 3) throw new InvalidOperationException(L.T("This server is not a Mac."));
        if (command.ExitStatus != 0) throw new InvalidOperationException(NotStarted(command.Error.Length > 0 ? command.Error : command.Result));
        return command.Result;
    }

    private static string NotStarted(string said) =>
        L.T("The helper did not start on the Mac.") + (said.Trim().Length > 0 ? "\n" + said.Trim() : string.Empty);

    private sealed class Carrier(TcpClient client, SshChain chain) : IDisposable
    {
        public void Dispose()
        {
            client.Dispose();
            chain.Dispose();
        }
    }
}
