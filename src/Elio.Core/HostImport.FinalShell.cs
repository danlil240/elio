using System.Text.Json;

namespace Elio.Core;

/// <summary>One file of a folder that was picked to import from, with its path inside that folder written with "/".</summary>
public sealed record ImportFile(string Path, byte[] Content);

/// <content>FinalShell's saved connections, one JSON file for each in its conn folder. Its folders become groups here.</content>
public static partial class HostImport
{
    private const string FinalShellConnection = "_connect_config.json";
    private const string FinalShellFolder = "folder.json";

    // Where FinalShell notes what was deleted: beside the conn folder, the files of which stay as they were.
    private const string FinalShellDeletions = "sync/deletions.json";

    // What "conection_type", spelled so in the files, says a connection is.
    private const string FinalShellSsh = "100";
    private const string FinalShellRdp = "101";

    /// <summary>Whether a file of the picked folder is one the import reads.</summary>
    public static bool IsFinalShellFile(string path) =>
        path.EndsWith(FinalShellConnection, StringComparison.OrdinalIgnoreCase)
        || FileNameOf(path).Equals(FinalShellFolder, StringComparison.OrdinalIgnoreCase)
        || IsFinalShellDeletions(path);

    private static bool IsFinalShellDeletions(string path) =>
        path.Equals(FinalShellDeletions, StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/" + FinalShellDeletions, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The SSH and Remote Desktop connections among the files of FinalShell's folder, of its conn folder, or of a
    /// folder it exported to, in groups named after its folders. Passwords and keys are not read.
    /// </summary>
    /// <remarks>
    /// What was deleted is left out. FinalShell 4.6.5 notes that in sync/deletions.json alone, so it is only known
    /// when the folder picked holds that file.
    /// </remarks>
    /// <exception cref="ImportFormatException">None of the files is a connection of FinalShell's.</exception>
    public static HostLibrary FromFinalShell(IReadOnlyList<ImportFile> files)
    {
        // What each folder is called and which one it is in, by its id.
        var named = new Dictionary<string, (string Name, string Parent)>(StringComparer.Ordinal);
        var connections = new List<(string Path, JsonDocument Document)>();
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (ImportFile file in files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsFinalShellFile(file.Path)) continue;

                JsonDocument document;
                try { document = LoadImportedJson(TextOf(file.Content), "FinalShell"); }

                // One damaged file does not keep the other connections from being imported.
                catch (ImportFormatException) { continue; }

                JsonElement root = document.RootElement;
                if (file.Path.EndsWith(FinalShellConnection, StringComparison.OrdinalIgnoreCase))
                {
                    connections.Add((file.Path, document));
                    continue;
                }

                using (document)
                {
                    if (IsFinalShellDeletions(file.Path))
                    {
                        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out JsonElement gone) && gone.ValueKind == JsonValueKind.Object)
                        {
                            foreach (JsonProperty item in gone.EnumerateObject()) deleted.Add(item.Name);
                        }
                    }
                    else if (JsonText(root, "id") is { Length: > 0 } id)
                    {
                        named[id] = (JsonText(root, "name"), JsonText(root, "parent_id"));
                        if (IsDeletedInFinalShell(root)) deleted.Add(id);
                    }
                }
            }

            var library = new HostLibrary();
            var folders = new ImportedFolders(library);
            bool any = false;
            foreach (var (path, document) in connections)
            {
                JsonElement connection = document.RootElement;
                string address = JsonText(connection, "host");
                if (address.Length == 0) continue;
                any = true;
                if (IsDeletedInFinalShell(connection) || deleted.Contains(JsonText(connection, "id")) || IsInDeletedFolder(connection, named, deleted)) continue;

                string type = JsonText(connection, "conection_type");
                if (type.Length > 0 && type is not (FinalShellSsh or FinalShellRdp)) continue;

                string name = JsonText(connection, "name");
                string port = JsonText(connection, "port");
                string user = JsonText(connection, "user_name");
                Guid? group = folders.Place(FinalShellPath(connection, path, named));

                library.Hosts.Add(type == FinalShellRdp
                    ? ImportedDesktop(name, address, PortOr(port, DesktopLogin.UsualPort), user, string.Empty, group)
                    : ImportedSsh(name, address, PortOr(port, ConnectionResolver.DefaultSshPort), user, null, group));
            }

            if (!any) throw NotAListFrom("FinalShell");
            return library;
        }
        finally
        {
            foreach (var (_, document) in connections) document.Dispose();
        }
    }

    private static bool IsDeletedInFinalShell(JsonElement item) => JsonText(item, "delete_time") is not ("" or "0");

    // A folder that is deleted takes what is in it along: only the folder is noted, not each connection.
    private static bool IsInDeletedFolder(JsonElement connection, Dictionary<string, (string Name, string Parent)> named, HashSet<string> deleted)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (string id = JsonText(connection, "parent_id"); seen.Add(id); id = named.TryGetValue(id, out var folder) ? folder.Parent : string.Empty)
        {
            if (deleted.Contains(id)) return true;
        }

        return false;
    }

    // The folders say where a connection is by their ids. An export has no folder.json, so there the names of the
    // directories the files are in say it instead.
    private static IEnumerable<string> FinalShellPath(JsonElement connection, string path, Dictionary<string, (string Name, string Parent)> named)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string id = JsonText(connection, "parent_id");

        // The set stops folders that are inside each other from going round for ever.
        while (named.TryGetValue(id, out var folder) && seen.Add(id))
        {
            names.Insert(0, folder.Name);
            id = folder.Parent;
        }

        if (names.Count > 0 || named.Count > 0) return names;

        string[] parts = path.Split('/');
        return parts[..^1].SkipWhile(part => part.Equals("conn", StringComparison.OrdinalIgnoreCase));
    }

    private static string FileNameOf(string path) => path[(path.LastIndexOf('/') + 1)..];
}
