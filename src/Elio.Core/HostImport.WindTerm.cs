using System.Text.Json;

namespace Elio.Core;

/// <content>WindTerm's saved sessions, from the user.sessions file of its profile. Its groups become groups here.</content>
public static partial class HostImport
{
    // A group inside another is written as "outer>inner".
    private const char WindTermGroupSeparator = '>';

    /// <summary>
    /// The SSH and Telnet sessions of a WindTerm user.sessions file, in groups named as there, each with the jump
    /// servers it goes through. Shells, serial lines and the rest are left out. What the file keeps for logging in by
    /// itself is encrypted and is not read.
    /// </summary>
    /// <remarks>WindTerm does not document this file. The names read here are those that WindTerm 2.7.0 writes.</remarks>
    /// <exception cref="ImportFormatException">The text is not a JSON list with a session in it.</exception>
    public static HostLibrary FromWindTerm(string json)
    {
        using JsonDocument document = LoadImportedJson(json, "WindTerm");
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw NotAListFrom("WindTerm");

        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        var sessions = new Dictionary<string, HostEntry>(StringComparer.Ordinal);
        var jumping = new List<(HostEntry Host, List<string> Ids)>();
        bool any = false;

        foreach (JsonElement session in document.RootElement.EnumerateArray())
        {
            string protocol = JsonText(session, "session.protocol");
            if (protocol.Length == 0) continue;
            any = true;

            bool ssh = protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase);
            if (!ssh && !protocol.Equals("Telnet", StringComparison.OrdinalIgnoreCase)) continue;

            // The user stands in front of the address, and a user name may itself hold an "@".
            string address = JsonText(session, "session.target"), user = string.Empty;
            if (address.LastIndexOf('@') is >= 0 and var at) (user, address) = (address[..at], address[(at + 1)..]);
            if (address.Length == 0) continue;

            string name = JsonText(session, "session.label");
            string port = JsonText(session, "session.port");
            Guid? group = folders.Place(JsonText(session, "session.group").Split(WindTermGroupSeparator));

            HostEntry host = ssh
                ? ImportedSsh(name, address, PortOr(port, ConnectionResolver.DefaultSshPort), user, WindTermKey(session), group)
                : ImportedTelnet(name, address, PortOr(port, UsualTelnetPort), group);
            if (JsonText(session, "session.uuid") is { Length: > 0 } uuid) sessions.TryAdd(uuid, host);
            if (ssh && WindTermJumps(session) is { Count: > 0 } ids) jumping.Add((host, ids));
            library.Hosts.Add(host);
        }

        if (!any) throw NotAListFrom("WindTerm");
        AddWindTermJumps(sessions, jumping);
        return library;
    }

    // Each jump server is written as the session's id and, behind a comma, what it was called.
    private static List<string> WindTermJumps(JsonElement session)
    {
        var ids = new List<string>();
        if (!JsonText(session, "session.proxy").Equals("JumpServers", StringComparison.OrdinalIgnoreCase)) return ids;

        for (int i = 1; i <= MaxFolderDepth; i++)
        {
            string id = JsonText(session, "session.proxyJumpServer" + i).Split(',')[0];
            if (id.Length > 0) ids.Add(id);
        }

        return ids;
    }

    // Elio goes on to a jump host's own jump hosts by itself, so those are not named again in front of it.
    private static void AddWindTermJumps(Dictionary<string, HostEntry> sessions, List<(HostEntry Host, List<string> Ids)> jumping)
    {
        var routes = jumping.ToDictionary(
            jump => jump.Host,
            jump => jump.Ids.Select(id => sessions.GetValueOrDefault(id)).OfType<HostEntry>().Where(hop => hop.Kind == HostKind.Ssh && hop != jump.Host).ToList());

        foreach (var (host, way) in routes)
        {
            for (int end = way.Count; end > 0; end--)
            {
                HostEntry hop = way[end - 1];
                host.JumpHosts.Insert(0, hop.Id);
                if (routes.TryGetValue(hop, out List<HostEntry>? own) && own.Count < end && own.SequenceEqual(way.Skip(end - 1 - own.Count).Take(own.Count)))
                    end -= own.Count;
            }
        }
    }

    private static string? WindTermKey(JsonElement session)
    {
        // There is a path for each system beside the plain one. Another system's path leads nowhere here.
        string system = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        string path = JsonText(session, "ssh.identityFilePath." + system) is { Length: > 0 } own ? own : JsonText(session, "ssh.identityFilePath");
        return ImportedKeyPath(path, "$(HomeDir)", "${HomeDir}");
    }
}
