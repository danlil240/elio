using System.Text.Json;
using System.Text.RegularExpressions;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// Elio reaches the servers its user named, and the releases of this fork for its updates, and nobody else. A merge from
/// upstream that brings another address back stops here.
/// </summary>
public sealed partial class NoOutsideServersTests
{
    // Who the code may name: the providers the user imports servers from, which are asked only when an import is run.
    private static readonly string[] Allowed =
    [
        "api.tailscale.com",
    ];

    // Where updates come from, down to the repository: any other one on the same hosts is somebody else's.
    private static readonly string[] Updates =
    [
        "https://api.github.com/repos/danlil240/elio/releases/",
        "https://github.com/danlil240/elio/releases/",
    ];

    // Pages that open in the user's browser when they ask how to install an AI tool. Elio itself asks them for nothing.
    private static readonly string[] Pages =
    [
        "https://code.claude.com/docs/en/setup\"",
        "https://developers.openai.com/codex/cli\"",
        "https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli\"",
    ];

    // The name of a kind of document, which looks like an address. It is written into a file for macOS, and nobody asks there.
    private static readonly string[] Names =
    [
        "http://www.apple.com/DTDs/PropertyList-1.0.dtd\"",
    ];

    [Fact]
    public void WithNothingNamed_ThereIsNoServerForSyncSharingOrAiTools()
    {
        AppSettings settings = AppServices.Settings;
        Assert.Null(settings.SyncServer);
        Assert.Null(settings.ShareServer);

        Assert.Null(SyncCoordinator.DefaultServer);
        Assert.Null(AppServices.Sync.RelayServer);
        Assert.False(AppServices.Sync.IsOn);
        Assert.Null(McpRelayHost.DefaultServer);
        Assert.Null(McpRelayHost.ServerFor(null));
        Assert.Null(McpRelayHost.ServerFor(" "));
        Assert.Null(McpRelayHost.Address(null, create: false));
    }

    [Fact]
    public void AServerTheUserNamed_IsTheOneThatIsUsed()
    {
        AppSettings settings = AppServices.Settings;
        try
        {
            settings.SyncServer = "https://sync.example.com/";
            Assert.Equal(new Uri("https://sync.example.com/"), AppServices.Sync.RelayServer);
            Assert.Equal(new Uri("https://sync.example.com/"), McpRelayHost.ServerFor(null));

            settings.ShareServer = "https://share.example.com/";
            Assert.Equal(new Uri("https://share.example.com/"), AppServices.Sync.RelayServer);
        }
        finally
        {
            settings.SyncServer = null;
            settings.ShareServer = null;
        }
    }

    // Elio 0.4.0 wrote these. Its files have to open here, or whoever changes over loses their settings and servers.
    [Fact]
    public void FilesOfTheOriginalElio_StillOpen()
    {
        AppSettings? settings = JsonSerializer.Deserialize("""
            {
              "Theme": "Nord",
              "LocaltonetAccount": "someone@example.com",
              "LocaltonetAccounts": [ { "Id": "", "Email": "someone@example.com" } ],
              "CheckForUpdates": true,
              "LastUpdateCheck": "2026-12-25T09:08:00+00:00",
              "UpdateNoticeVersion": "0.4.1",
              "EditorCommand": "code"
            }
            """, CoreJsonContext.Default.AppSettings);
        Assert.Equal("Nord", settings?.Theme);
        Assert.Equal("code", settings?.EditorCommand);

        HostEntry? host = JsonSerializer.Deserialize("""
            { "Name": "web", "Address": "web.example.com", "Localtonet": false, "LocaltonetAccountId": null, "Username": "deploy" }
            """, CoreJsonContext.Default.HostEntry);
        Assert.Equal("web.example.com", host?.Address);
    }

    [Fact]
    public void TheCode_NamesNoOutsideServerOfItsOwn()
    {
        string root = LanguageCheck.RepositoryRoot();
        var found = new List<string>();
        foreach (string file in LanguageCheck.CodeFiles(root))
        {
            string code = File.ReadAllText(file);
            foreach (Match match in Address().Matches(code))
            {
                if (Updates.Concat(Pages).Concat(Names).Any(update => string.CompareOrdinal(code, match.Index, update, 0, update.Length) == 0)) continue;

                string host = match.Groups["host"].Value.ToLowerInvariant();
                bool example = host.Split('.') is [.., "example", "com" or "net" or "org"];
                if (!example && host != "127.0.0.1" && !Allowed.Contains(host)) found.Add($"{Path.GetRelativePath(root, file)}: {host}");
            }
        }

        Assert.Empty(found);
    }

    // An address with a dot in its host. One put together from pieces, such as https://{ApiHost}/, is not read as one.
    [GeneratedRegex(@"\b(?:https?|wss?)://(?<host>[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+)", RegexOptions.IgnoreCase)]
    private static partial Regex Address();
}
