using System.Text.Json;

namespace Elio.Core;

/// <content>Electerm's bookmarks, from the JSON file it exports them or all of its data to. Its groups become groups here.</content>
public static partial class HostImport
{
    // The group Electerm puts a bookmark into when none is chosen. Here such a server is simply in no group.
    private const string ElectermDefaultGroup = "default";

    /// <summary>
    /// The SSH, Telnet, Remote Desktop, VNC and FTP bookmarks of an Electerm export, in groups named as there, each
    /// with the jump hosts it goes through. Local shells, serial lines and web pages are left out. The file holds
    /// passwords and keys as they are, and none of them is read.
    /// </summary>
    /// <exception cref="ImportFormatException">The text is not JSON with a list of bookmarks in it.</exception>
    public static HostLibrary FromElecterm(string json)
    {
        using JsonDocument document = LoadImportedJson(json, "Electerm");
        JsonElement root = document.RootElement;
        JsonElement bookmarks = root.ValueKind == JsonValueKind.Array ? root : JsonList(root, "bookmarks");
        if (bookmarks.ValueKind != JsonValueKind.Array) throw NotAListFrom("Electerm");

        // A group lists what is in it, so who is in which is turned round here.
        var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var parentOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var groupOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonElement group in JsonItems(root, "bookmarkGroups"))
        {
            if (JsonText(group, "id") is not { Length: > 0 } id) continue;

            groupNames.TryAdd(id, JsonText(group, "title"));
            foreach (JsonElement child in JsonItems(group, "bookmarkGroupIds")) if (child.ValueKind == JsonValueKind.String) parentOf.TryAdd(child.GetString()!, id);
            foreach (JsonElement child in JsonItems(group, "bookmarkIds")) if (child.ValueKind == JsonValueKind.String) groupOf.TryAdd(child.GetString()!, id);
        }

        IEnumerable<string> Path(string bookmark)
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? id = groupOf.GetValueOrDefault(bookmark);
            while (id is not null && groupNames.TryGetValue(id, out string? name) && seen.Add(id))
            {
                if (id != ElectermDefaultGroup) names.Insert(0, name);
                id = parentOf.GetValueOrDefault(id);
            }

            return names;
        }

        // The users of the profiles a bookmark can borrow its login from. Only the file of all data has them.
        var profileUsers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonElement profile in JsonItems(root, "profiles"))
        {
            if (JsonText(profile, "id") is { Length: > 0 } id) profileUsers.TryAdd(id, JsonText(profile, "username"));
        }

        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        var routes = new List<(HostEntry Host, List<ElectermHop> Way)>();
        bool any = false;

        foreach (JsonElement bookmark in bookmarks.EnumerateArray())
        {
            // A bookmark without a type is an SSH one, as older versions wrote them.
            string type = JsonText(bookmark, "type") is { Length: > 0 } written ? written.ToLowerInvariant() : "ssh";
            string address = JsonText(bookmark, "host");
            if (address.Length == 0) continue;
            any = true;

            string name = JsonText(bookmark, "title");
            string port = JsonText(bookmark, "port");
            string user = JsonText(bookmark, "username");
            Guid? Group() => folders.Place(Path(JsonText(bookmark, "id")));

            switch (type)
            {
                case "ssh":
                    if (user.Length == 0) user = profileUsers.GetValueOrDefault(JsonText(bookmark, "profile"), string.Empty);
                    HostEntry host = ImportedSsh(name, address, PortOr(port, ConnectionResolver.DefaultSshPort), user, ImportedKeyPath(JsonText(bookmark, "privateKeyPath")), Group());
                    routes.Add((host, ElectermWay(bookmark)));
                    library.Hosts.Add(host);
                    break;

                case "telnet":
                    library.Hosts.Add(ImportedTelnet(name, address, PortOr(port, UsualTelnetPort), Group()));
                    break;

                case "rdp":
                    library.Hosts.Add(ImportedDesktop(name, address, PortOr(port, DesktopLogin.UsualPort), user, JsonText(bookmark, "domain"), Group()));
                    break;

                case "vnc":
                    library.Hosts.Add(ImportedVnc(name, address, PortOr(port, DesktopLogin.UsualVncPort), Group()));
                    break;

                // Electerm calls the user of an FTP bookmark by another name than the others'.
                case "ftp":
                    FtpEncryption encryption = bookmark.TryGetProperty("secure", out JsonElement secure) && secure.ValueKind == JsonValueKind.True
                        ? FtpEncryption.Required
                        : FtpEncryption.WhenOffered;
                    library.Hosts.Add(ImportedFtp(name, address, port, JsonText(bookmark, "user"), encryption, JsonText(bookmark, "startDirectory"), null, Group()));
                    break;
            }
        }

        if (!any) throw NotAListFrom("Electerm");
        AddElectermHops(library, routes);
        return library;
    }

    private sealed record ElectermHop(string Address, int Port, string User, string? KeyPath);

    // The hops are written out inside the bookmark, the first to be connected first.
    private static List<ElectermHop> ElectermWay(JsonElement bookmark)
    {
        var way = new List<ElectermHop>();
        if (bookmark.TryGetProperty("hasHopping", out JsonElement has) && has.ValueKind == JsonValueKind.False) return way;

        foreach (JsonElement written in JsonItems(bookmark, "connectionHoppings").Take(MaxFolderDepth))
        {
            string address = JsonText(written, "host"), user = JsonText(written, "username");
            if (address.Length == 0) continue;

            way.Add(new ElectermHop(address, PortOr(JsonText(written, "port"), ConnectionResolver.DefaultSshPort),
                user.Length == 0 ? Environment.UserName : user, ImportedKeyPath(JsonText(written, "privateKeyPath"))));
        }

        return way;
    }

    // A hop that is a bookmark of its own is jumped through as that one, where the way to it is the same: Elio goes
    // through that server's jump hosts by itself, so they are not named again. Any other hop becomes a server of its
    // own, and bookmarks that hop through the same one share it.
    private static void AddElectermHops(HostLibrary library, List<(HostEntry Host, List<ElectermHop> Way)> routes)
    {
        var bookmarks = new Dictionary<(string, int, string), (HostEntry Host, List<ElectermHop> Way)>();
        foreach (var route in routes) bookmarks.TryAdd((route.Host.Address, route.Host.Port, route.Host.User), route);

        var others = new Dictionary<(string, int, string), HostEntry>();
        foreach (var (host, way) in routes)
        {
            for (int end = way.Count; end > 0;)
            {
                ElectermHop last = way[end - 1];
                var spot = (last.Address, last.Port, last.User);
                if (bookmarks.TryGetValue(spot, out var known) && known.Host != host && known.Way.Count < end
                    && (last.KeyPath is null || last.KeyPath == known.Host.KeyPath)
                    && known.Way.SequenceEqual(way.Skip(end - 1 - known.Way.Count).Take(known.Way.Count)))
                {
                    host.JumpHosts.Insert(0, known.Host.Id);
                    end -= known.Way.Count + 1;
                    continue;
                }

                if (!others.TryGetValue(spot, out HostEntry? hop))
                {
                    string name = last.Port == ConnectionResolver.DefaultSshPort ? $"{last.User}@{last.Address}" : $"{last.User}@{last.Address}:{last.Port}";
                    others[spot] = hop = ImportedSsh(name, last.Address, last.Port, last.User, last.KeyPath, null);
                    library.Hosts.Add(hop);
                }

                host.JumpHosts.Insert(0, hop.Id);
                end--;
            }
        }
    }
}
