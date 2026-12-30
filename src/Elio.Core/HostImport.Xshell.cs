using System.IO.Compression;
using System.Text;

namespace Elio.Core;

/// <content>Xshell's sessions, one .xsh file for each, from its Sessions folder or from the .xts file it exports them to. Its folders become groups here.</content>
public static partial class HostImport
{
    private const string XshellSession = ".xsh";

    // What an export may hold. It is a list of small files, so anything near these was made to be a nuisance.
    private const int MaxXtsEntries = 20_000;
    private const int MaxXtsBytes = 32 * 1024 * 1024;

    /// <summary>Whether a file of the picked folder is one the import reads.</summary>
    public static bool IsXshellFile(string path) => path.EndsWith(XshellSession, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The SSH, SFTP and Telnet sessions among Xshell's session files, in groups named after its folders. Sessions of
    /// other kinds are left out. Passwords are not read, and a key is only a name in Xshell's own store, so none comes along.
    /// </summary>
    /// <remarks>NetSarang does not document these files. The names read here are the ones that sample files and other programs' importers agree on.</remarks>
    /// <exception cref="ImportFormatException">None of the files is a session of Xshell's.</exception>
    public static HostLibrary FromXshell(IReadOnlyList<ImportFile> files)
    {
        var library = new HostLibrary();
        var folders = new ImportedFolders(library);
        bool any = false;

        foreach (ImportFile file in files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsXshellFile(file.Path)) continue;

            Dictionary<(string Section, string Key), string> values = ReadXshellValues(TextOf(file.Content));
            string protocol = values.GetValueOrDefault(("CONNECTION", "PROTOCOL"), string.Empty).ToUpperInvariant();
            if (protocol.Length == 0) continue;
            any = true;

            string address = values.GetValueOrDefault(("CONNECTION", "HOST"), string.Empty);
            if (address.Length == 0 || protocol is not ("SSH" or "SFTP" or "TELNET")) continue;

            // The folder someone picked may be the one above the sessions, and an export begins that way too.
            string[] path = file.Path.Split('/').SkipWhile(part => part.Equals("Xshell", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (path.Length > 1 && path[0].Equals("Sessions", StringComparison.OrdinalIgnoreCase)) path = path[1..];

            string name = path[^1][..^XshellSession.Length];
            string port = values.GetValueOrDefault(("CONNECTION", "PORT"), string.Empty);
            Guid? group = folders.Place(path[..^1]);

            library.Hosts.Add(protocol == "TELNET"
                ? ImportedTelnet(name, address, PortOr(port, UsualTelnetPort), group)
                : ImportedSsh(name, address, PortOr(port, ConnectionResolver.DefaultSshPort),
                    values.GetValueOrDefault(("CONNECTION:AUTHENTICATION", "USERNAME"), string.Empty), null, group));
        }

        if (!any) throw NotAListFrom("Xshell");
        return library;
    }

    private static Dictionary<(string Section, string Key), string> ReadXshellValues(string text)
    {
        var values = new Dictionary<(string, string), string>();
        string section = string.Empty;
        foreach (string raw in WithoutEncodingMark(text).Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToUpperInvariant();
            }
            else if (line.IndexOf('=') is > 0 and var equals)
            {
                values[(section, line[..equals].Trim().ToUpperInvariant())] = line[(equals + 1)..].Trim();
            }
        }

        return values;
    }

    /// <summary>The sessions in a .xts file, which is a zip of session files.</summary>
    /// <exception cref="ImportFormatException">The file is no zip, holds too much, or holds no session.</exception>
    public static HostLibrary FromXshellExport(byte[] export)
    {
        var files = new List<ImportFile>();
        try
        {
            // Names that do not say they are UTF-8 are in the code page of the Windows the file was written on.
            Encoding? own = CodePagesEncodingProvider.Instance.GetEncoding(0);
            using var zip = new ZipArchive(new MemoryStream(export), ZipArchiveMode.Read, leaveOpen: false, own);
            if (zip.Entries.Count > MaxXtsEntries) throw NotAListFrom("Xshell");

            byte[] block = new byte[81920];
            int total = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                string path = entry.FullName.Replace('\\', '/').Trim('/');
                if (!IsXshellFile(path)) continue;

                // What a zip says about a file's size is not taken on trust, so it is counted as it is read.
                using Stream stream = entry.Open();
                using var content = new MemoryStream();
                int read;
                while ((read = stream.Read(block)) > 0)
                {
                    if ((total += read) > MaxXtsBytes) throw NotAListFrom("Xshell");
                    content.Write(block, 0, read);
                }

                files.Add(new ImportFile(path, content.ToArray()));
            }
        }
        catch (InvalidDataException)
        {
            throw NotAListFrom("Xshell");
        }

        return FromXshell(files);
    }
}
