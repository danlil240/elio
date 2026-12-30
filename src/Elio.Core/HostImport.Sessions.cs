using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Tomlyn;
using Tomlyn.Serialization;

namespace Elio.Core;

public enum SessionFormat { MyXterm, MobaXterm, Putty }

public sealed record SessionExport(byte[] Data, int Count);

public static partial class HostImport
{
    // Match endpoints before the user accepts, without mutating either library.
    public static List<(HostEntry Host, string? Existing)> PreviewSessions(HostLibrary library, HostLibrary incoming)
    {
        var names = new Dictionary<(HostKind, string, int, string), string>();
        foreach (HostEntry host in library.Hosts)
        {
            var resolved = ConnectionResolver.Resolve(host, library);
            names.TryAdd((host.Kind, host.Address, resolved.Port, resolved.User), host.Name);
        }

        var rows = new List<(HostEntry, string?)>();
        foreach (HostEntry host in incoming.Hosts)
        {
            var key = (host.Kind, host.Address, host.Port, host.User);
            rows.Add((host, names.GetValueOrDefault(key)));
            names.TryAdd(key, host.Name);
        }
        return rows;
    }

    /// <summary>
    /// What of a preview is to be added: the servers that are not here yet. One that is here already comes along as
    /// well where a new one jumps through it, under its name here, so that merging takes it for the same server and
    /// the new one goes on jumping through it.
    /// </summary>
    public static List<HostEntry> NewSessions(IReadOnlyList<(HostEntry Host, string? Existing)> rows)
    {
        var jumped = rows.Where(row => row.Existing is null).SelectMany(row => row.Host.JumpHosts).ToHashSet();
        var sessions = new List<HostEntry>();
        foreach (var (host, existing) in rows)
        {
            if (existing is not null && !jumped.Contains(host.Id)) continue;

            host.Name = existing ?? host.Name;
            sessions.Add(host);
        }

        return sessions;
    }

    // Only these fields cross the boundary. Never serialize a HostEntry or an identity.
    private sealed record Session(string Name, string Host, int Port, string User, string[] Folder);

    public static SessionExport ExportSessions(HostLibrary library, SessionFormat format)
    {
        var groups = library.Groups.ToDictionary(g => g.Id);
        var sessions = new List<Session>();
        foreach (HostEntry host in library.Hosts)
        {
            if (host.Kind != HostKind.Ssh) continue;
            var resolved = ConnectionResolver.Resolve(host, library);
            if (resolved.Port is < 1 or > 65535 || resolved.Proxy != null || resolved.JumpHosts.Count != 0 || !Usable(host.Address, resolved.User)) continue;
            var path = new Stack<string>();
            Guid? id = host.GroupId;
            while (id is Guid key && groups.TryGetValue(key, out var group) && path.Count < MaxFolderDepth)
            {
                path.Push(group.Name);
                id = group.ParentId;
            }
            sessions.Add(new(string.IsNullOrWhiteSpace(host.Name) ? host.Address : host.Name, host.Address,
                resolved.Port, resolved.User, path.ToArray()));
        }
        return format switch
        {
            SessionFormat.MyXterm => WriteMyXterm(sessions),
            SessionFormat.MobaXterm => WriteMoba(sessions),
            SessionFormat.Putty => WritePutty(sessions),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    private static bool Usable(string host, string user) =>
        host.Length > 0 && !host.StartsWith('-') && !host.Contains('@') && !host.Any(char.IsWhiteSpace)
        && !host.Any(char.IsControl) && !user.Any(char.IsControl) && !user.StartsWith('-');

    private static string UniqueName(HashSet<string> names, string name)
    {
        if (names.Add(name)) return name;
        for (int i = 2; ; i++)
        {
            string candidate = $"{name} ({i})";
            if (names.Add(candidate)) return candidate;
        }
    }

    public static HostLibrary FromMyXterm(string text)
    {
        MyXtermFile? file;
        try { file = TomlSerializer.Deserialize(WithoutEncodingMark(text), SessionContext.Default.MyXtermFile); }
        catch (TomlException) { throw NotAListFrom("MyXterm"); }
        if (file?.Session is null) throw NotAListFrom("MyXterm");
        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        foreach (var entry in file.Session)
        {
            if (entry.Kind != "ssh" || !string.IsNullOrEmpty(entry.Jump) || entry.Ssh?.Proxy != null || entry.Ssh?.ProxyCommand is { Length: > 0 }
                || entry.Port is < 1 or > 65535 || !Usable(entry.Host, entry.User)) continue;
            library.Hosts.Add(ImportedSsh(entry.Name, entry.Host, entry.Port ?? 22, entry.User, null, folders.Place(entry.Folder)));
        }
        return library;
    }

    private static SessionExport WriteMyXterm(List<Session> sessions)
    {
        var file = new MyXtermFile
        {
            Session = sessions.Select(s => new MyXtermEntry
            {
                Id = Guid.NewGuid().ToString("N"), Name = s.Name, Host = s.Host, Folder = s.Folder, Port = s.Port, User = s.User
            }).ToArray()
        };
        return new(Encoding.UTF8.GetBytes(TomlSerializer.Serialize(file, SessionContext.Default.MyXtermFile)), sessions.Count);
    }

    private static SessionExport WriteMoba(List<Session> sessions)
    {
        static string Escape(string value)
        {
            foreach (var (written, meant) in MobaXtermEscapes) value = value.Replace(meant, written, StringComparison.Ordinal);
            return value;
        }

        var text = new StringBuilder("[Bookmarks]\r\nSubRep=\r\nImgNum=42\r\n");
        int index = 0, count = 0;
        foreach (var folder in sessions.Where(s => !s.Name.Any(char.IsControl) && !s.Name.Contains('=')
                     && s.Folder.All(f => !f.Any(char.IsControl) && !f.Contains('\\'))
                     && !MobaXtermEscapes.Any(e => s.Host.Contains(e.Written) || s.User.Contains(e.Written)))
                 .GroupBy(s => string.Join('\\', s.Folder)).OrderBy(g => g.Key.Length))
        {
            if (folder.Key.Length > 0) text.Append($"[Bookmarks_{++index}]\r\nSubRep={Escape(folder.Key)}\r\nImgNum=42\r\n");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SubRep", "ImgNum" };
            foreach (var s in folder)
            {
                string name = UniqueName(names, Escape(s.Name.Trim()));
                text.Append($"{name}= #109#0%{Escape(s.Host)}%{s.Port}%{Escape(s.User)}")
                    .Append("%%-1%-1%%%%%0%0%0%%%-1%0%0%0%%1080%%0%0%1%%0%%%%0%-1%-1%0")
                    .Append("#MobaFont%10%0%0%-1%15%236,236,236%30,30,30%180,180,192%0%-1%0%%xterm%-1%0%_Std_Colors_0_%80%24%0%1%-1%<none>%%0%0%-1%-1#0# #-1\r\n");
                count++;
            }
        }
        return new(Encoding.UTF8.GetBytes(text.ToString()), count);
    }

    private const string PuttyPrefix = @"[HKEY_CURRENT_USER\Software\SimonTatham\PuTTY\Sessions\";

    private static SessionExport WritePutty(List<Session> sessions)
    {
        static string Quote(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var text = new StringBuilder("Windows Registry Editor Version 5.00\r\n");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Default Settings" };
        foreach (var s in sessions)
        {
            string name = UniqueName(names, string.Concat(s.Name.Where(c => !char.IsControl(c))));
            string key = Uri.EscapeDataString(name);
            if (key.StartsWith('.')) key = "%2E" + key[1..];
            text.Append($"\r\n{PuttyPrefix}{key}]\r\n\"Protocol\"=\"ssh\"\r\n")
                .Append($"\"HostName\"=\"{Quote(s.Host)}\"\r\n\"UserName\"=\"{Quote(s.User)}\"\r\n")
                .Append($"\"PortNumber\"=dword:{s.Port:x8}\r\n");
        }
        return new(Encoding.Unicode.GetBytes("\uFEFF" + text), sessions.Count);
    }

    // Read only direct session keys. Never execute a registry file or import its commands.
    public static HostLibrary FromPuttyFile(string text)
    {
        var library = new HostLibrary();
        string? name = null;
        bool found = false;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Finish()
        {
            string host = values.GetValueOrDefault("HostName", ""), user = values.GetValueOrDefault("UserName", "");
            if (name == null || !Usable(host, user) || values.GetValueOrDefault("Protocol") != "ssh"
                || values.GetValueOrDefault("ProxyMethod", "00000000") != "00000000") return;
            if (!int.TryParse(values.GetValueOrDefault("PortNumber", "16"), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535) return;
            library.Hosts.Add(ImportedSsh(name, host, port, user, null, null));
        }

        foreach (string raw in WithoutEncodingMark(text).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('['))
            {
                Finish();
                values.Clear();
                name = null;
                if (!line.StartsWith(PuttyPrefix, StringComparison.OrdinalIgnoreCase) || !line.EndsWith(']')) continue;
                string key = line[PuttyPrefix.Length..^1];
                if (key.Length == 0 || key.Contains('\\')) continue;
                found = true;
                name = Uri.UnescapeDataString(key);
            }
            else if (name != null && line.StartsWith('"') && line.IndexOf("\"=", StringComparison.Ordinal) is > 1 and var end)
            {
                string value = line[(end + 2)..];
                if (value.StartsWith("dword:", StringComparison.OrdinalIgnoreCase)) values[line[1..end]] = value[6..];
                else if (value.Length >= 2 && value.StartsWith('"') && value.EndsWith('"'))
                    values[line[1..end]] = value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
            }
        }
        Finish();
        if (!found) throw NotAListFrom("PuTTY");
        return library;
    }
}

internal sealed class MyXtermFile
{
    public int Version { get; set; } = 1;
    public MyXtermEntry[]? Session { get; set; }
}

internal sealed class MyXtermEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public string User { get; set; } = "";
    public int? Port { get; set; }
    public string[] Folder { get; set; } = [];
    public string Kind { get; set; } = "ssh";
    public string? Jump { get; set; }
    public MyXtermOptions? Ssh { get; set; }
}

internal sealed class MyXtermOptions
{
    public string[]? ProxyCommand { get; set; }
    public MyXtermProxy? Proxy { get; set; }
}

internal sealed class MyXtermProxy { }

[TomlSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[TomlSerializable(typeof(MyXtermFile))]
internal partial class SessionContext : TomlSerializerContext { }
