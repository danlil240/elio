using System.Globalization;
using System.Xml.Linq;

namespace Elio.Core;

/// <content>SecureCRT's sessions, from its Sessions folder, one .ini file for each, or from the XML its settings are exported to. Its folders become groups here.</content>
public static partial class HostImport
{
    // What the name of a firewall begins with when it is another session to jump through.
    private const string SecureCrtJump = "Session:";

    /// <summary>A saved session: where it is among the folders, its name last, and its settings with every number written in tens.</summary>
    private sealed record SecureCrtSession(string[] Path, Dictionary<string, string> Values);

    /// <summary>Whether a file of the picked folder is one the import reads.</summary>
    public static bool IsSecureCrtFile(string path) => path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The SSH, Telnet and Remote Desktop sessions among SecureCRT's session files, in groups named after its folders,
    /// each with the sessions it jumps through. Passwords are not read.
    /// </summary>
    /// <remarks>VanDyke does not document these files. The names read here are the ones that its own scripts, sample files and other programs' importers agree on.</remarks>
    /// <exception cref="ImportFormatException">None of the files is a session of SecureCRT's.</exception>
    public static HostLibrary FromSecureCrt(IReadOnlyList<ImportFile> files)
    {
        var sessions = new List<SecureCrtSession>();
        foreach (ImportFile file in files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsSecureCrtFile(file.Path)) continue;

            // The folder someone picked may be the one above the sessions.
            string[] path = file.Path.Split('/');
            int root = Array.FindIndex(path, part => part.Equals("Sessions", StringComparison.OrdinalIgnoreCase));
            path = path[(root + 1)..];
            if (path.Length == 0) continue;

            path[^1] = path[^1][..^4];
            sessions.Add(new SecureCrtSession(path, ReadSecureCrtValues(TextOf(file.Content))));
        }

        return SecureCrtLibrary(sessions);
    }

    /// <summary>The same sessions from the XML that SecureCRT exports its settings to. Keys an export carries along are not read.</summary>
    /// <exception cref="ImportFormatException">The text is not XML, or holds no session.</exception>
    public static HostLibrary FromSecureCrtXml(string xml)
    {
        XElement root = LoadImportedXml(xml, "SecureCRT");
        XElement? top = root.Elements().FirstOrDefault(key => key.Name.LocalName == "key" && (string?)key.Attribute("name") == "Sessions");
        if (root.Name.LocalName != "VanDyke" || top is null) throw NotAListFrom("SecureCRT");

        var sessions = new List<SecureCrtSession>();
        ReadSecureCrtKeys(top, [], sessions);
        return SecureCrtLibrary(sessions);
    }

    // This calls itself for each folder inside a folder. LoadImportedXml has already turned away anything nested deep enough for that to matter.
    private static void ReadSecureCrtKeys(XElement folder, string[] path, List<SecureCrtSession> sessions)
    {
        foreach (XElement key in folder.Elements().Where(element => element.Name.LocalName == "key"))
        {
            string name = (string?)key.Attribute("name") ?? string.Empty;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement value in key.Elements().Where(element => element.Name.LocalName is "string" or "dword"))
            {
                if ((string?)value.Attribute("name") is { } named) values[named] = value.Value.Trim();
            }

            // A folder holds further keys, and a session holds its settings.
            if (values.ContainsKey("Protocol Name") || values.ContainsKey("Hostname")) sessions.Add(new SecureCrtSession([.. path, name], values));
            else ReadSecureCrtKeys(key, [.. path, name], sessions);
        }
    }

    // A line is a kind, a name in quotes and a value: S:"Hostname"=10.0.0.5 is text, D:"[SSH2] Port"=00000016 a number in sixteens.
    private static Dictionary<string, string> ReadSecureCrtValues(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in WithoutEncodingMark(text).Split('\n'))
        {
            // Lines of a longer value begin with a space, and none of those values is wanted.
            if (raw.Length < 4 || raw[0] is not ('S' or 'D') || raw[1] != ':' || raw[2] != '"') continue;

            int end = raw.IndexOf("\"=", 3, StringComparison.Ordinal);
            if (end < 0) continue;

            string value = raw[(end + 2)..].Trim();
            if (raw[0] == 'D') value = uint.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint number) ? number.ToString(CultureInfo.InvariantCulture) : string.Empty;
            values[raw[3..end]] = value;
        }

        return values;
    }

    private static HostLibrary SecureCrtLibrary(List<SecureCrtSession> sessions)
    {
        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        var byPath = new Dictionary<string, HostEntry>(StringComparer.OrdinalIgnoreCase);
        var jumps = new List<(HostEntry Host, string Jump)>();
        bool any = false;

        foreach (var (path, values) in sessions)
        {
            string Value(string name) => values.GetValueOrDefault(name, string.Empty);

            // What a folder or a new session starts out with is kept like a session, and is none.
            if (path[^1].Equals("__FolderData__", StringComparison.OrdinalIgnoreCase)) continue;
            if (path.Length == 1 && (path[0].Equals("Default", StringComparison.OrdinalIgnoreCase) || path[0].StartsWith("Default_", StringComparison.OrdinalIgnoreCase))) continue;

            string protocol = Value("Protocol Name").ToUpperInvariant();
            if (protocol.Length == 0) continue;
            any = true;

            string address = Value("Hostname");
            if (address.Length == 0) continue;

            string name = path[^1];
            Guid? Group() => folders.Place(path[..^1]);
            HostEntry host;
            switch (protocol)
            {
                // A session may still hold a port from another protocol it once had, so each is asked for by its own name.
                case "SSH2" or "SSH1":
                    host = ImportedSsh(name, address, PortOr(Value(protocol == "SSH2" ? "[SSH2] Port" : "[SSH1] Port"), ConnectionResolver.DefaultSshPort),
                        Value("Username"), SecureCrtKey(Value("Identity Filename V2") is { Length: > 0 } newer ? newer : Value("Identity Filename")), Group());
                    break;

                case "TELNET":
                    host = ImportedTelnet(name, address, PortOr(Value("Port") is { Length: > 0 } port ? port : Value("[Telnet] Port"), UsualTelnetPort), Group());
                    break;

                case "RDP":
                    host = ImportedDesktop(name, address, PortOr(Value("[RDP] Port"), DesktopLogin.UsualPort), Value("Username"), string.Empty, Group());
                    break;

                default:
                    continue;
            }

            library.Hosts.Add(host);
            byPath[string.Join('/', path)] = host;

            string firewall = Value("Firewall Name");
            if (host.Kind == HostKind.Ssh && firewall.StartsWith(SecureCrtJump, StringComparison.OrdinalIgnoreCase))
            {
                string jump = firewall[SecureCrtJump.Length..].Replace('\\', '/').Trim('/');
                jumps.Add((host, jump));
            }
        }

        // Only the session right before a server is named: Elio goes on to that one's own jump host by itself, and
        // naming the whole way here would pass through it twice.
        foreach (var (host, jump) in jumps)
        {
            if (byPath.TryGetValue(jump, out HostEntry? hop) && hop.Kind == HostKind.Ssh && hop != host) host.JumpHosts.Add(hop.Id);
        }

        if (!any) throw NotAListFrom("SecureCRT");
        return library;
    }

    private static string? SecureCrtKey(string written)
    {
        // What follows "::" says which kind of key it is. A certificate kept by Windows is no file at all.
        if (written.Contains("capi::", StringComparison.OrdinalIgnoreCase)) return null;
        if (written.IndexOf("::", StringComparison.Ordinal) is >= 0 and var kind) written = written[..kind];
        if (written.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)) written = written[..^4];

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string config = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VanDyke", "Config")
            : OperatingSystem.IsMacOS()
                ? Path.Combine(home, "Library", "Application Support", "VanDyke", "SecureCRT", "Config")
                : Path.Combine(home, ".vandyke", "SecureCRT", "Config");
        written = written
            .Replace("${VDS_CONFIG_PATH}", config, StringComparison.OrdinalIgnoreCase)
            .Replace("${VDS_SSH_DATA_PATH}", Path.Combine(home, ".ssh"), StringComparison.OrdinalIgnoreCase);

        return ImportedKeyPath(written.Trim());
    }
}
