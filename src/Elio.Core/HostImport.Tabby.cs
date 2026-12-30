namespace Elio.Core;

/// <content>Tabby's profiles, from its config.yaml. Its groups become groups here, and what a profile takes from its group or from the defaults is filled in.</content>
public static partial class HostImport
{
    // Tabby leaves out what is as it comes, and this is the user an SSH profile comes with.
    private const string TabbyUsualUser = "root";

    private const string TabbyKeyFile = "file://";

    private static Dictionary<string, object?> TabbyMap(object? value) => value as Dictionary<string, object?> ?? [];

    private static List<object?> TabbyList(object? value) => value as List<object?> ?? [];

    private static object? Of(this Dictionary<string, object?> map, params string[] path)
    {
        object? value = map;
        foreach (string name in path) value = TabbyMap(value).GetValueOrDefault(name);
        return value;
    }

    private static string TabbyText(Dictionary<string, object?> map, string name) => (map.Of(name) as string)?.Trim() ?? string.Empty;

    /// <summary>
    /// The SSH and Telnet profiles of Tabby's config.yaml, in groups named as there, each with the jump hosts it goes
    /// through. Local shells and serial lines are left out. Passwords are not read.
    /// </summary>
    /// <exception cref="ImportFormatException">The text is no settings file of Tabby's, or one that was encrypted as a whole.</exception>
    public static HostLibrary FromTabby(string yaml)
    {
        Dictionary<string, object?> config = TabbyMap(new YamlDocumentReader(yaml).Read());

        // With this on, the profiles are inside one run of encrypted text.
        if (TabbyText(config, "encrypted").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            throw new ImportFormatException(0, L.T("This file is encrypted as a whole, so the servers in it cannot be read. In Tabby, turn off encrypting the settings file, and then import it again."));
        }

        if (config.Of("profiles") is not List<object?> profiles) throw NotAListFrom("Tabby");

        var groups = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var group in TabbyList(config.Of("groups")).Select(TabbyMap))
        {
            if (TabbyText(group, "id") is { Length: > 0 } id) groups.TryAdd(id, group);
        }

        IEnumerable<string> Path(string id)
        {
            // Older versions wrote the group's name where newer ones write its id.
            if (!groups.ContainsKey(id)) return [id];

            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (groups.TryGetValue(id, out var group) && seen.Add(id))
            {
                names.Insert(0, TabbyText(group, "name"));
                id = TabbyText(group, "parentGroupId");
            }

            return names;
        }

        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        var byId = new Dictionary<string, HostEntry>(StringComparer.Ordinal);
        var jumps = new List<(HostEntry Host, string Jump)>();

        foreach (var profile in profiles.Select(TabbyMap))
        {
            string type = TabbyText(profile, "type");
            if (type is not ("ssh" or "telnet")) continue;

            // What the profile sets goes over what its group sets, and that over the defaults for its type.
            string groupId = TabbyText(profile, "group");
            var options = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (object? layer in new[]
            {
                config.Of("profileDefaults", type, "options"),
                groups.GetValueOrDefault(groupId)?.Of("defaults", type, "options"),
                profile.Of("options"),
            })
            {
                foreach (var (option, value) in TabbyMap(layer)) options[option] = value;
            }

            string address = TabbyText(options, "host");
            if (address.Length == 0) continue;

            string name = TabbyText(profile, "name");
            string port = TabbyText(options, "port");
            Guid? group = folders.Place(groupId.Length > 0 ? Path(groupId) : []);

            HostEntry host;
            if (type == "telnet")
            {
                host = ImportedTelnet(name, address, PortOr(port, UsualTelnetPort), group);
            }
            else
            {
                string user = TabbyText(options, "user");

                // A user that starts with "$" is read from the environment where Tabby runs.
                if (user.StartsWith('$')) user = Environment.GetEnvironmentVariable(user[1..]) ?? string.Empty;
                else if (user.Length == 0) user = TabbyUsualUser;

                host = ImportedSsh(name, address, PortOr(port, ConnectionResolver.DefaultSshPort), user, TabbyKey(options, address, user), group);
                if (TabbyText(options, "jumpHost") is { Length: > 0 } jump)
                {
                    jumps.Add((host, jump));
                }
            }

            if (TabbyText(profile, "id") is { Length: > 0 } profileId) byId.TryAdd(profileId, host);
            library.Hosts.Add(host);
        }

        // Only the one right before a server is named: Elio goes on to that one's own jump host by itself, and
        // naming the whole way here would pass through it twice.
        foreach (var (host, jump) in jumps)
        {
            if (byId.TryGetValue(jump, out HostEntry? hop) && hop.Kind == HostKind.Ssh && hop != host) host.JumpHosts.Add(hop.Id);
        }

        return library;
    }

    // The first key that is a file. One kept in Tabby's vault is a secret, and is not read.
    private static string? TabbyKey(Dictionary<string, object?> options, string address, string user)
    {
        foreach (string key in TabbyList(options.Of("privateKeys")).OfType<string>())
        {
            if (key.StartsWith("vault:", StringComparison.OrdinalIgnoreCase)) continue;

            string path = key.StartsWith(TabbyKeyFile, StringComparison.OrdinalIgnoreCase) ? key[TabbyKeyFile.Length..] : key;
            path = path.Replace("%h", address, StringComparison.Ordinal).Replace("%r", user, StringComparison.Ordinal);
            if (ImportedKeyPath(path) is { } file) return file;
        }

        return null;
    }
}
