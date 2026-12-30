using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Elio.Core;

namespace Elio.UI;

/// <content>
/// Bringing servers in from elsewhere: other tools' files, and the accounts of cloud providers. Whatever the
/// source, what it yields goes through the same merge, so importing twice adds nothing twice.
/// </content>
public partial class MainView
{
    // Names of products, the same in every language. They are what someone types into the palette to find the import.
    private const string ImportSources = "OpenSSH · PuTTY · WinSCP · FileZilla · mRemoteNG · MobaXterm · MyXterm · Xshell · SecureCRT · WindTerm · FinalShell · Electerm · Tabby · RDP · Ansible · CSV · DigitalOcean · AWS · Azure · Google Cloud · Hetzner · Linode · Vultr · Tailscale · Proxmox";

    // Where the vault keeps cloud credentials, for those who asked it to. They are this device's own and never synced.
    private const string DigitalOceanVaultName = "import.digitalocean";
    private const string AwsVaultName = "import.aws";
    private const string HetznerVaultName = "import.hetzner";
    private const string LinodeVaultName = "import.linode";
    private const string VultrVaultName = "import.vultr";
    private const string TailscaleVaultName = "import.tailscale";

    // An inventory or a table of servers is a few kilobytes. Something far larger was picked by mistake.
    private const long LargestImportFile = 8 * 1024 * 1024;

    /// <summary>Asks where the servers are to come from, and imports from there.</summary>
    public async Task ShowImportAsync()
    {
        var items = new List<PaletteItem>
        {
            new(L.T("Import OpenSSH config"), "~/.ssh/config", () => ShowImportResult(L.T("OpenSSH import"), HostList.ImportSshConfig)),
        };
        if (OperatingSystem.IsWindows())
        {
            items.Add(new(L.T("Import PuTTY sessions"), null, () => _ = PreviewPuttyAsync()));
            items.Add(new(L.T("Import sites from WinSCP"), null, () => ShowImportResult(L.T("WinSCP import"), HostList.ImportWinScp)));
        }

        items.Add(new(L.T("Import PuTTY sessions"), ".reg", () => _ = ImportTextFileAsync(L.T("PuTTY import"), (text, _) => HostImport.FromPuttyFile(text), preview: true)));
        items.Add(new(L.T("Import sessions from MyXterm"), "sessions.toml", () => _ = ImportTextFileAsync(L.T("Import sessions from MyXterm"), (text, _) => HostImport.FromMyXterm(text), preview: true)));
        items.Add(new(L.T("Import sites from a WinSCP file"), "WinSCP.ini", () => _ = ImportTextFileAsync(L.T("Import sites from a WinSCP file"), (text, _) => HostImport.FromWinScpIni(text))));
        items.Add(new(L.T("Import sites from FileZilla"), "sitemanager.xml", () => _ = ImportTextFileAsync(L.T("Import sites from FileZilla"), (text, _) => HostImport.FromFileZilla(text))));
        items.Add(new(L.T("Import connections from mRemoteNG"), "confCons.xml", () => _ = ImportTextFileAsync(L.T("Import connections from mRemoteNG"), (text, _) => HostImport.FromMRemoteNg(text))));
        items.Add(new(L.T("Import sessions from MobaXterm"), "MobaXterm.ini · .mxtsessions", () => _ = ImportTextFileAsync(L.T("Import sessions from MobaXterm"), (text, _) => HostImport.FromMobaXterm(text), preview: true)));
        items.Add(new(L.T("Import sessions from Xshell"), ".xts", () => _ = ImportExportFileAsync(L.T("Import sessions from Xshell"), HostImport.FromXshellExport)));
        items.Add(new(L.T("Import sessions from a folder of Xshell"), L.T("Choose the {0} folder", "Sessions"), () => _ = ImportFolderAsync(L.T("Import sessions from a folder of Xshell"), HostImport.IsXshellFile, HostImport.FromXshell)));
        items.Add(new(L.T("Import sessions from SecureCRT"), ".xml", () => _ = ImportTextFileAsync(L.T("Import sessions from SecureCRT"), (text, _) => HostImport.FromSecureCrtXml(text), preview: true)));
        items.Add(new(L.T("Import sessions from a folder of SecureCRT"), L.T("Choose the {0} folder", "Sessions"), () => _ = ImportFolderAsync(L.T("Import sessions from a folder of SecureCRT"), HostImport.IsSecureCrtFile, HostImport.FromSecureCrt)));
        items.Add(new(L.T("Import sessions from WindTerm"),"user.sessions", () => _ = ImportTextFileAsync(L.T("Import sessions from WindTerm"), (text, _) => HostImport.FromWindTerm(text), preview: true)));
        items.Add(new(L.T("Import connections from FinalShell"), L.T("Choose the {0} folder", "finalshell"), () => _ = ImportFolderAsync(L.T("Import connections from FinalShell"), HostImport.IsFinalShellFile, HostImport.FromFinalShell)));
        items.Add(new(L.T("Import bookmarks from Electerm"), "bookmarks.json", () => _ = ImportTextFileAsync(L.T("Import bookmarks from Electerm"), (text, _) => HostImport.FromElecterm(text), preview: true)));
        items.Add(new(L.T("Import profiles from Tabby"), "config.yaml", () => _ = ImportTextFileAsync(L.T("Import profiles from Tabby"), (text, _) => HostImport.FromTabby(text), preview: true)));
        items.Add(new(L.T("Import Remote Desktop files"), ".rdp", ()=> _ = ImportTextFileAsync(L.T("Import Remote Desktop files"), HostImport.FromRdpFile, many: true)));
        items.Add(new(L.T("Import an Ansible inventory"), "INI · YAML", () => _ = ImportTextFileAsync(L.T("Import an Ansible inventory"), HostImport.FromAnsibleInventory)));
        items.Add(new(L.T("Import a CSV or TSV file"), L.T("Columns: name, host, port, user, group, tags"), () => _ = ImportTextFileAsync(L.T("Import a CSV or TSV file"), (text, _) => HostImport.FromCsv(text))));
        items.Add(new(L.T("Import droplets from DigitalOcean"), L.T("With an API token"), () => _ = ImportFromDigitalOceanAsync()));
        items.Add(new(L.T("Import instances from AWS EC2"), L.T("With an access key"), () => _ = ImportFromAwsAsync()));
        if (CanRunCloudTools)
        {
            items.Add(new(L.T("Import virtual machines from Azure"), L.T("With the Azure CLI you are signed in to (az)"), () => _ = ImportFromAzureAsync()));
            items.Add(new(L.T("Import instances from Google Cloud"), L.T("With the gcloud CLI you are signed in to"), () => _ = ImportFromGoogleCloudAsync()));
        }
        items.Add(new(L.T("Import servers from Hetzner Cloud"), L.T("With an API token"), () => _ = ImportFromHetznerAsync()));
        items.Add(new(L.T("Import instances from Linode"), L.T("With an API token"), () => _ = ImportFromLinodeAsync()));
        items.Add(new(L.T("Import instances from Vultr"), L.T("With an API key"), () => _ = ImportFromVultrAsync()));
        items.Add(new(L.T("Import devices from Tailscale"), L.T("With an API access token"), () => _ = ImportFromTailscaleAsync()));
        items.Add(new(L.T("Import virtual machines and containers from Proxmox VE"), L.T("With an API token"), () => _ = ImportFromProxmoxAsync()));
        items.Add(new(L.T("Import servers from a file"), "Elio", () => _ = ImportServersAsync()));

        if (await Dialogs.ChooseAsync(items, L.T("Where to import servers from"), all: true) is PaletteItem chosen) chosen.Run();
    }

    private async Task PreviewPuttyAsync()
    {
        string title = L.T("PuTTY import");
        try
        {
            var library = new HostLibrary { Hosts = HostImport.FromPutty() };
            if (await ConfirmSessionsAsync(title, library))
                await Dialogs.ShowMessageAsync(title, L.T("{0} new servers added.", HostList.Merge(library.Hosts)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
        }
    }

    private async Task<bool> ConfirmSessionsAsync(string title, HostLibrary library)
    {
        if (library.Hosts.Count == 0)
        {
            await Dialogs.ShowMessageAsync(title, L.T("No compatible sessions found."));
            return false;
        }
        var rows = HostImport.PreviewSessions(AppServices.Library, library);
        if (!await Dialogs.PreviewSessionsAsync(title, rows)) return false;
        library.Hosts = HostImport.NewSessions(rows);
        return library.Hosts.Count > 0;
    }

    /// <summary>Asks for a file, reads servers out of its text, and adds the ones that are not here yet.</summary>
    /// <param name="read">Turns the file's text into servers and groups. It is given the file's name as well.</param>
    /// <param name="many">Whether several files may be picked at once, for a kind of file that holds one server each.</param>
    private async Task ImportTextFileAsync(string title, Func<string, string, HostLibrary> read, bool many = false, bool preview = false)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage) return;

        // No filter by type: an inventory is as often called "hosts" as anything with an extension.
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = many });
        if (files.Count == 0) return;

        HostLibrary? all = null;
        var refused = new List<string>();
        string? failure = null;
        foreach (IStorageFile file in files)
        {
            try
            {
                HostLibrary found = read(HostImport.TextOf(await ReadImportFileAsync(file)), file.Name);

                // Any of these files may have been written by someone else.
                LibraryFile.LeaveOutKeysElsewhere(found);
                if (all is null)
                {
                    all = found;
                }
                else
                {
                    // The kinds of file that are picked several at a time hold servers and their groups, and nothing else.
                    all.Hosts.AddRange(found.Hosts);
                    all.Groups.AddRange(found.Groups);
                }
            }
            catch (Exception ex) when (ex is ImportFormatException or IOException or UnauthorizedAccessException)
            {
                // A file that is not understood adds nothing at all, and the message says which line stopped it.
                failure = ErrorText.Of(ex);
                refused.Add(file.Name);
            }
        }

        if (preview && all is not null && !await ConfirmSessionsAsync(title, all)) return;

        // One file that was refused is explained. Among several, the ones that were read are what matters, and the rest are named.
        string note = files.Count == 1 && failure is not null ? failure : L.T("{0} new servers added.", all is null ? 0 : HostList.Merge(all));
        if (files.Count > 1 && refused.Count > 0) note += " " + L.T("Not read: {0}.", string.Join(", ", refused));

        await Dialogs.ShowMessageAsync(title, note);
    }

    // A folder of sessions holds one small file for each. Far more than this was picked by mistake, such as a whole drive.
    private const int MostImportFiles = 20_000;
    private const int MostFolderEntries = 200_000;

    /// <summary>Asks for a folder, reads servers out of the files in it and below it, and adds the ones that are not here yet.</summary>
    /// <param name="wanted">Whether a file, by its path inside the folder, is one the import reads. No other is opened.</param>
    private async Task ImportFolderAsync(string title, Func<string, bool> wanted, Func<IReadOnlyList<ImportFile>, HostLibrary> read)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage) return;

        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        if (folders.Count == 0) return;

        await ImportFoundAsync(title, async () => read(await ReadImportFolderAsync(folders[0], wanted)));
    }

    /// <summary>Asks for a file that is not text, reads servers out of it, and adds the ones that are not here yet.</summary>
    private async Task ImportExportFileAsync(string title, Func<byte[], HostLibrary> read)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage) return;

        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title });
        if (files.Count > 0) await ImportFoundAsync(title, async () => read(await ReadImportFileAsync(files[0])));
    }

    // Shows what was found and adds what is accepted, or says why nothing could be read.
    private async Task ImportFoundAsync(string title, Func<Task<HostLibrary>> find)
    {
        HostLibrary found;
        try
        {
            found = await find();

            // Whatever was read may have been written by someone else.
            LibraryFile.LeaveOutKeysElsewhere(found);
        }
        catch (Exception ex) when (ex is ImportFormatException or IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
            return;
        }

        if (await ConfirmSessionsAsync(title, found))
            await Dialogs.ShowMessageAsync(title, L.T("{0} new servers added.", HostList.Merge(found)));
    }

    private static async Task<List<ImportFile>> ReadImportFolderAsync(IStorageFolder root, Func<string, bool> wanted)
    {
        var files = new List<ImportFile>();
        var folders = new Queue<(IStorageFolder Folder, string Path)>([(root, string.Empty)]);
        long size = 0;
        int entries = 0;
        while (folders.TryDequeue(out var next))
        {
            await foreach (IStorageItem item in next.Folder.GetItemsAsync())
            {
                if (++entries > MostFolderEntries) throw new IOException(L.T("That folder holds too much to be a list of servers."));

                string path = next.Path + item.Name;
                if (item is IStorageFolder folder)
                {
                    folders.Enqueue((folder, path + "/"));
                }
                else if (item is IStorageFile file && wanted(path))
                {
                    byte[] content = await ReadImportFileAsync(file);
                    size += content.Length;
                    if (size > LargestImportFile || files.Count >= MostImportFiles) throw new IOException(L.T("That folder holds too much to be a list of servers."));
                    files.Add(new ImportFile(path, content));
                }
            }
        }

        return files;
    }

    /// <summary>What a picked file holds, as long as it is no larger than a list of servers can be.</summary>
    /// <exception cref="IOException">The file is larger than that, or could not be read.</exception>
    private static async Task<byte[]> ReadImportFileAsync(IStorageFile file)
    {
        await using Stream stream = await file.OpenReadAsync();
        if (stream.CanSeek && stream.Length > LargestImportFile) throw new IOException(L.T("That file is too large to be a list of servers."));

        // Not every place a file is picked from says how long it is, so the limit is kept while reading as well.
        using var bytes = new MemoryStream();
        byte[] block = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(block)) > 0)
        {
            bytes.Write(block, 0, read);
            if (bytes.Length > LargestImportFile) throw new IOException(L.T("That file is too large to be a list of servers."));
        }

        return bytes.ToArray();
    }

    private Task ImportFromDigitalOceanAsync() =>
        ImportWithTokenAsync(DigitalOceanImport.GroupName, DigitalOceanVaultName, TokenNote(DigitalOceanImport.GroupName), L.T("API token"), null, DigitalOceanImport.ListAsync);

    private Task ImportFromHetznerAsync() =>
        ImportWithTokenAsync(HetznerImport.GroupName, HetznerVaultName, TokenNote(HetznerImport.GroupName), L.T("API token"), null, HetznerImport.ListAsync);

    private Task ImportFromLinodeAsync() =>
        ImportWithTokenAsync(LinodeImport.GroupName, LinodeVaultName, TokenNote(LinodeImport.GroupName), L.T("API token"), null, LinodeImport.ListAsync);

    // Vultr calls its token an API key.
    private Task ImportFromVultrAsync() =>
        ImportWithTokenAsync(VultrImport.GroupName, VultrVaultName, TokenNote(VultrImport.GroupName), L.T("API key"), null, VultrImport.ListAsync);

    private Task ImportFromTailscaleAsync() =>
        ImportWithTokenAsync(TailscaleImport.GroupName, TailscaleVaultName, TokenNote(TailscaleImport.GroupName), L.T("API access token"), "tskey-api-…", TailscaleImport.ListAsync);

    private static string TokenNote(string provider) =>
        L.T("An API token that may read is enough. It is sent to {0} and nowhere else, and is only kept if you tick the box.", provider);

    /// <summary>Asks for the one secret a provider lists its servers with, and imports what it lists.</summary>
    /// <param name="list">The provider's ListAsync. It is given the secret, no handler (that is for tests), and a way to stop.</param>
    private async Task ImportWithTokenAsync(string title, string vaultName, string note, string label, string? placeholder, Func<string, HttpMessageHandler?, CancellationToken, Task<HostLibrary>> list)
    {
        Vault vault = AppServices.Vault;
        string? saved = vault.IsAvailable ? vault.GetLocal(vaultName) : null;

        CredentialAnswer? answer = await Dialogs.AskCredentialsAsync(
            title,
            note,
            [new CredentialField(label, Secret: true, saved, Placeholder: placeholder)],
            vault.IsAvailable,
            remembered: saved is not null);
        if (answer is null) return;

        string token = answer.Values[0];
        await RunCloudImportAsync(title, vaultName, answer.Remember ? token : null, saved, cancellation => list(token, null, cancellation));
    }

    private async Task ImportFromAwsAsync()
    {
        const string Title = "AWS EC2";
        Vault vault = AppServices.Vault;
        string? saved = vault.IsAvailable ? vault.GetLocal(AwsVaultName) : null;

        // Kept as one secret of four lines: key id, secret key, session token, region.
        string[] known = (saved ?? string.Empty).Split('\n');
        string? Known(int index) => index < known.Length && known[index].Length > 0 ? known[index] : null;

        CredentialAnswer? answer = await Dialogs.AskCredentialsAsync(
            Title,
            L.T("A key that may only read EC2 is enough. The secret key signs the requests on this device and is never sent. Nothing is kept unless you tick the box."),
            [
                new CredentialField(L.T("Access key ID"), Secret: false, Known(0)),
                new CredentialField(L.T("Secret access key"), Secret: true, Known(1)),
                new CredentialField(L.T("Session token (only for temporary credentials)"), Secret: true, Known(2), Optional: true),
                new CredentialField(L.T("Region"), Secret: false, Known(3), Placeholder: "eu-west-1"),
            ],
            vault.IsAvailable,
            remembered: saved is not null);
        if (answer is null) return;

        var credentials = new AwsCredentials(answer.Values[0], answer.Values[1], answer.Values[2].Length > 0 ? answer.Values[2] : null);
        string region = answer.Values[3];
        await RunCloudImportAsync(Title, AwsVaultName, answer.Remember ? string.Join('\n', answer.Values) : null, saved, cancellation => AwsEc2Import.ListAsync(credentials, region, null, cancellation));
    }

    /// <summary>Asks a provider for its servers while a dialog waits, adds the new ones, and says how many there were.</summary>
    /// <param name="remember">What to keep in the vault once the provider has accepted it, or null to keep nothing.</param>
    /// <param name="saved">What the vault holds now.</param>
    private async Task RunCloudImportAsync(string title, string vaultName, string? remember, string? saved, Func<CancellationToken, Task<HostLibrary>> list)
    {
        // Unticking the box is how saved credentials are forgotten, whether or not the import then works.
        if (remember is null && saved is not null) AppServices.Vault.SetLocal(vaultName, null);

        HostLibrary? found = null;
        try
        {
            if (!await Dialogs.WaitAsync(title, L.T("Asking {0} for its servers…", title), null, null, async cancellation => found = await list(cancellation))) return;
        }
        catch (CloudImportException ex)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
            return;
        }

        if (found is null) return;

        // Kept only now that they have worked: credentials with a typing mistake in them are not worth remembering.
        if (remember is not null && remember != saved) AppServices.Vault.SetLocal(vaultName, remember);

        // An account with nothing in it must not leave an empty group behind.
        string note = found.Hosts.Count == 0 ? L.T("{0} has no servers to import.", title) : L.T("{0} new servers added.", HostList.Merge(found));
        await Dialogs.ShowMessageAsync(title, note);
    }
}

public sealed partial class DialogHost
{
    internal Task<bool> PreviewSessionsAsync(string title, IReadOnlyList<(HostEntry Host, string? Existing)> rows) => Enqueue(false, result =>
    {
        var accept = MakeButton(L.T("Import"), primary: true);
        var cancel = MakeButton(L.T("Cancel"), primary: false);
        accept.Click += (_, _) => result.TrySetResult(true);
        cancel.Click += (_, _) => result.TrySetResult(false);
        accept.IsEnabled = rows.Any(r => r.Existing is null);
        var list = new ListBox
        {
            MaxHeight = 280,
            ItemsSource = rows.Select(row =>
            {
                HostEntry h = row.Host;
                string status = row.Existing is null ? L.T("New") : L.T("Skip (already saved as {0})", row.Existing);
                return $"{status}  ·  {h.Name}  ·  {h.Kind}  ·  {(h.User.Length > 0 ? h.User + "@" : "")}{h.Address}:{h.Port}";
            }).ToList()
        };
        return Frame(title, new StackPanel
        {
            Spacing = 8, Children = { Paragraph(L.T("Found {0} sessions. Existing servers and unsupported settings will be skipped. Check login and routing settings before connecting.", rows.Count)), list }
        }, cancel, accept);
    });
}
