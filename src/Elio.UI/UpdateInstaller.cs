using System.Diagnostics;
using System.Security.Cryptography;
using Elio.Core;

namespace Elio.UI;

/// <summary>Why an update was not installed. The message is in the user's language and is shown as it is.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What was got from a newer release and checked, and waits to be put in place.</summary>
/// <param name="Version">The version of the release.</param>
/// <param name="Path">The new program, ready to be moved in, or for a Mac and a phone the release's file as it is.</param>
/// <param name="Sha256">The SHA-256 of that file as it was when it was checked.</param>
public sealed record ReadyUpdate(Version Version, string Path, string Sha256);

/// <summary>
/// Gets a newer release and replaces the program with it. Nothing is installed that the release workflow did not sign:
/// the manifest of the release is checked against the keys built into the program, the file against the manifest, and
/// only then is anything put in place.
/// </summary>
/// <remarks>
/// The program is replaced when Elio closes and not while it runs. A program that is one file reads parts of itself out
/// of that file as it first needs them, and would find the new version's there.
/// </remarks>
public static class UpdateInstaller
{
    private const string DownloadFolder = "https://github.com/danlil240/elio/releases/download/";
    private const string ManifestName = "update.json";
    private const string WaitArgument = "--wait-for-exit=";
    private const int LargestSignature = 128;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(5);

    /// <summary>The keys a manifest's signature is checked against. Replaced in tests.</summary>
    public static IReadOnlyList<byte[]> Keys { get; set; } = UpdateSignature.TrustedKeys;

    /// <summary>
    /// Writes what is at an address into a stream, and stops with an exception if it is longer than the limit.
    /// Replaced in tests.
    /// </summary>
    public static Func<Uri, Stream, long, IProgress<long>?, CancellationToken, Task> Download { get; set; } = DownloadFromGitHubAsync;

    /// <summary>The program that is running: where a new one goes. Replaced in tests.</summary>
    public static string? ProgramPath { get; set; } = Environment.ProcessPath;

    /// <summary>What has been got and waits for Elio to close. Null while there is nothing.</summary>
    public static ReadyUpdate? Ready { get; private set; }

    /// <summary>Whether Elio is to be started again once it has closed.</summary>
    public static bool RestartOnExit { get; set; }

    // One download at a time: the one in the background and the one behind the button write to the same place.
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    // The download that runs, or the last one that did, and what stops it.
    private static CancellationTokenSource? _stop;
    private static Task? _getting;

    /// <summary>
    /// Whether this copy can update itself: there is a release file for this system, a key to check it against, and a
    /// program that is the single file Elio is published as, in a folder it may write to. A copy installed by a
    /// package manager, a build run from the source and a copy on a read-only disk are left to their own way of updating.
    /// </summary>
    public static bool CanInstall() => CanInstall(UpdateTarget.Current, ProgramPath, Keys.Count > 0, typeof(UpdateInstaller).Assembly.Location.Length == 0);

    internal static bool CanInstall(UpdateTarget? target, string? program, bool hasKey, bool singleFile)
    {
        if (target is null || !hasKey) return false;

        // The system replaces a package, so all it takes is a way to hand it one.
        if (target.Archive == UpdateArchive.Package) return AppServices.InstallPackage is not null;
        if (program is null || !singleFile || AppServices.MobileLayout) return false;

        // The package manager owns what it put under /usr, and a program there is replaced by installing a newer package.
        if (target.Archive == UpdateArchive.TarGz && program.StartsWith("/usr/", StringComparison.Ordinal)) return false;

        // winget and Scoop keep a record of what they installed, and replacing the file under them leaves it wrong.
        if (target.Archive == UpdateArchive.Zip && IsWindowsPackageManagerPath(program)) return false;

        string? folder = target.Archive == UpdateArchive.MacApp ? BundleParent(program) : Path.GetDirectoryName(program);
        return folder is not null && UpdateFiles.CanWriteTo(folder);
    }

    /// <summary>Whether a program lives where winget (portable packages) or Scoop put what they install.</summary>
    internal static bool IsWindowsPackageManagerPath(string program)
    {
        string path = program.Replace('/', '\\');
        return path.Contains(@"\Microsoft\WinGet\Packages\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\scoop\apps\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether this release has been got already and only waits to be put in place.</summary>
    public static bool IsReady(ReleaseInfo release) =>
        Ready is { } ready && UpdateCheck.TryParseVersion(release.Version, out Version? version) && ready.Version == version;

    /// <summary>
    /// Downloads the release and checks it. It is put in place when Elio closes (<see cref="FinishOnExit"/>), or on a
    /// phone when it is handed to the system (<see cref="HandToSystemAsync"/>). Does nothing if it is here already.
    /// </summary>
    /// <param name="release">The release the check found.</param>
    /// <param name="progress">Told how much of the file is here, from 0 to 1.</param>
    /// <exception cref="UpdateException">Nothing was got, and the message says why.</exception>
    public static async Task GetAsync(ReleaseInfo release, IProgress<double>? progress, CancellationToken cancellation)
    {
        UpdateTarget target = UpdateTarget.Current ?? throw new UpdateException(L.T("Elio cannot update itself on this system."));
        await OneAtATime.WaitAsync(cancellation);
        try
        {
            if (IsReady(release)) return;

            // Unpacking and hashing take a moment, which the windows must not stand still for. What was got is noted there
            // and not here, since nothing comes back to a window's thread once Elio is closing.
            var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            _stop = stop;
            _getting = Task.Run(async () => { Ready = await GetAsync(release, UpdateCheck.Running ?? new Version(0, 0), target, ProgramPath, progress, stop.Token); }, stop.Token);
            await _getting;
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    internal static async Task<ReadyUpdate> GetAsync(ReleaseInfo release, Version running, UpdateTarget target, string? program, IProgress<double>? progress, CancellationToken cancellation)
    {
        if (release.Tag is not { } tag || (program is null && target.Archive != UpdateArchive.Package)) throw new UpdateException(L.T("Elio cannot update itself on this system."));

        // What a release says about itself, and who says it. Nothing below is believed before this passes.
        byte[] manifestBytes = await FetchSmallAsync(new Uri($"{DownloadFolder}{tag}/{ManifestName}"), UpdateManifest.LargestManifest, cancellation);
        byte[] signature = await FetchSmallAsync(new Uri($"{DownloadFolder}{tag}/{ManifestName}.sig"), LargestSignature, cancellation);
        if (!UpdateSignature.Verify(manifestBytes, signature, Keys))
            throw new UpdateException(L.T("The update is not signed by Elio's release key, so it was not installed."));
        if (!UpdateManifest.TryParse(manifestBytes, out UpdateManifest? manifest))
            throw new UpdateException(L.T("The update's description is not valid."));

        // The signature belongs to one release. An older release's manifest, which is signed too, must not pass for this one.
        if (!UpdateCheck.TryParseVersion(release.Version, out Version? announced) || manifest.Version != announced || !UpdateCheck.IsNewer(manifest.Version.ToString(), running))
            throw new UpdateException(L.T("The update is not newer than this version."));
        if (!manifest.Files.TryGetValue(target.AssetName, out UpdateFile? file))
            throw new UpdateException(L.T("This release has no build for this system."));

        string work = MakeDownloadFolder(target, program);
        try
        {
            string archive = Path.Combine(work, target.AssetName);
            await DownloadAndCheckAsync(new Uri($"{DownloadFolder}{tag}/{target.AssetName}"), archive, file, progress, cancellation);
            string ready = Prepare(target, archive, program);
            return new ReadyUpdate(manifest.Version, ready, HashOf(ready));
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Beside the program, where the next start finds what is left if Elio is killed in the middle. A phone's app has a
    // folder for such files that nobody else can see, and the next download clears it.
    private static string MakeDownloadFolder(UpdateTarget target, string? program)
    {
        string beside = target.Archive == UpdateArchive.Package ? Path.Combine(Path.GetTempPath(), "elio-update") : BundleOf(program!) ?? program!;
        string folder = beside + UpdateFiles.DownloadSuffix;
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            return Directory.CreateDirectory(folder).FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException(L.T("The update could not be downloaded."), ex);
        }
    }

    private static async Task<byte[]> FetchSmallAsync(Uri address, long limit, CancellationToken cancellation)
    {
        try
        {
            using var stream = new MemoryStream();
            await Download(address, stream, limit, null, cancellation);
            return stream.ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
        {
            throw new UpdateException(L.T("The update could not be downloaded."), ex);
        }
    }

    private static async Task DownloadAndCheckAsync(Uri address, string path, UpdateFile expected, IProgress<double>? progress, CancellationToken cancellation)
    {
        try
        {
            var counted = progress is null ? null : new Counter(bytes => progress.Report(Math.Min(1.0, (double)bytes / expected.Size)));
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await Download(address, file, expected.Size, counted, cancellation);
            }

            // The file is read again from the disk, so that what is checked is what is installed.
            await using var written = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (written.Length != expected.Size) throw new UpdateException(L.T("The download is not the size the release says, so it was not installed."));

            string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(written, cancellation));
            if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(hash), System.Text.Encoding.ASCII.GetBytes(expected.Sha256)))
                throw new UpdateException(L.T("The download is damaged, so it was not installed."));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
        {
            throw new UpdateException(L.T("The update could not be downloaded."), ex);
        }
    }

    // Gets what was downloaded to where it waits: a program beside the one it will replace, so that moving it in is a
    // rename, and anything else as the file it came in.
    private static string Prepare(UpdateTarget target, string archive, string? program)
    {
        try
        {
            if (target.Archive is UpdateArchive.Zip or UpdateArchive.TarGz) return Unpack(target, archive, program!);

            string waiting = Path.Combine(Path.GetTempPath(), "elio-ready-" + target.AssetName);
            File.Move(archive, waiting, overwrite: true);
            return waiting;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new UpdateException(L.T("The new version could not be put in place: {0}", ErrorText.Of(ex)), ex);
        }
    }

    private static string Unpack(UpdateTarget target, string archive, string program)
    {
        string fresh = program + UpdateFiles.NewSuffix;
        if (File.Exists(fresh)) File.Delete(fresh);
        try
        {
            bool found = target.Archive == UpdateArchive.TarGz
                ? UpdateFiles.ExtractFromTarGz(archive, target.ProgramName, fresh)
                : UpdateFiles.ExtractFromZip(archive, target.ProgramName, fresh);
            if (!found) throw new InvalidDataException(L.T("The release's file does not hold the program."));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fresh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            return fresh;
        }
        catch
        {
            if (File.Exists(fresh)) File.Delete(fresh);
            throw;
        }
    }

    private static string HashOf(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    // It may have waited for days, so it is looked at again before it is used.
    private static bool IsAsItWas(ReadyUpdate ready) => File.Exists(ready.Path) && HashOf(ready.Path) == ready.Sha256;

    /// <summary>Puts what was got where the program is. Only for a program that is about to end.</summary>
    /// <exception cref="UpdateException">The old program is still in place, and the message says why.</exception>
    internal static void Place(UpdateTarget target, ReadyUpdate ready, string program)
    {
        try
        {
            if (!IsAsItWas(ready)) throw new UpdateException(L.T("The download is damaged, so it was not installed."));
            if (target.Archive == UpdateArchive.MacApp) PlaceMacApp(ready.Path, program);
            else UpdateFiles.Swap(program, ready.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new UpdateException(L.T("The new version could not be put in place: {0}", ErrorText.Of(ex)), ex);
        }
    }

    /// <summary>
    /// The last thing Elio does on a computer: puts an update that waits in place, and starts Elio again if that was asked
    /// for. If the update cannot be put in place the old program stays, and it is got anew at a later check.
    /// </summary>
    public static void FinishOnExit()
    {
        StopDownload();
        try
        {
            if (Ready is { } ready && ProgramPath is { } program && UpdateTarget.Current is { Archive: not UpdateArchive.Package } target) Place(target, ready, program);
        }
        catch (UpdateException)
        {
            // There is no window left to say it in.
        }

        if (RestartOnExit) Relaunch();
    }

    // Ends a download that still runs, and waits until it has cleared away what it had. One that is past downloading is
    // let finish, and is then put in place like any other.
    private static void StopDownload()
    {
        _stop?.Cancel();
        try
        {
            _getting?.Wait(StopLimit);
        }
        catch (AggregateException)
        {
            // It was stopped, or had failed before.
        }
    }

    /// <summary>Hands the package that was got to the system, which asks the user about it. Gives what went wrong, or null.</summary>
    public static async Task<string?> HandToSystemAsync()
    {
        if (Ready is not { } ready || AppServices.InstallPackage is not { } install) return L.T("Elio cannot update itself on this system.");
        if (await Task.Run(() => IsAsItWas(ready))) return await install(ready.Path);

        // The system may clear away what an app keeps in its cache. The button gets it again.
        Ready = null;
        return L.T("The download is damaged, so it was not installed.");
    }

    // The application bundle, which holds the program three folders down: Elio.app/Contents/MacOS/elio.
    private static void PlaceMacApp(string archive, string program)
    {
        string bundle = BundleOf(program) ?? throw new InvalidDataException(L.T("Elio is not running from an application bundle."));
        string parent = Path.GetDirectoryName(bundle)!;

        // Unpacked beside the old one, on the same disk, so that moving it in is a rename.
        string staging = Path.Combine(parent, ".elio-update-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        try
        {
            // ditto keeps what a plain unzip loses: the permissions, the links and the signature's attributes.
            using Process? unpack = Process.Start(new ProcessStartInfo("/usr/bin/ditto") { ArgumentList = { "-x", "-k", archive, staging }, UseShellExecute = false });
            if (unpack is null) throw new IOException(L.T("The release's file could not be unpacked."));
            unpack.WaitForExit();
            if (unpack.ExitCode != 0) throw new IOException(L.T("The release's file could not be unpacked."));

            string? fresh = Directory.EnumerateDirectories(staging, "*.app").FirstOrDefault();
            if (fresh is null || !File.Exists(Path.Combine(fresh, "Contents", "MacOS", Path.GetFileName(program))))
                throw new InvalidDataException(L.T("The release's file does not hold the program."));

            UpdateFiles.SwapDirectory(bundle, fresh);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Reports on the thread that downloads; the caller's own progress decides where to show it.
    private sealed class Counter(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private static string? BundleOf(string program)
    {
        string? bundle = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(program)));
        return bundle is not null && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? bundle : null;
    }

    private static string? BundleParent(string program) => BundleOf(program) is { } bundle ? Path.GetDirectoryName(bundle) : null;

    /// <summary>
    /// Starts the program that was put in place. It waits until this copy has gone before it does anything, so that it
    /// does not mistake the copy that is closing for one it should hand its launch to. The caller closes Elio next.
    /// </summary>
    /// <returns>False if it could not be started.</returns>
    public static bool Relaunch() => Relaunch(UpdateTarget.Current, ProgramPath);

    internal static bool Relaunch(UpdateTarget? target, string? program)
    {
        if (target is null || program is null) return false;

        try
        {
            string wait = WaitArgument + Environment.ProcessId;
            ProcessStartInfo start;
            if (target.Archive == UpdateArchive.MacApp)
            {
                if (BundleOf(program) is not { } bundle) return false;
                start = new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-n", "-a", bundle, "--args", wait } };
            }
            else
            {
                start = new ProcessStartInfo(program) { ArgumentList = { wait }, WorkingDirectory = Path.GetDirectoryName(program)! };
            }

            start.UseShellExecute = false;
            using Process? started = Process.Start(start);
            return started is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Called first thing when Elio starts. A copy started by an update waits here for the one that started it to
    /// finish closing. Does nothing for an ordinary start.
    /// </summary>
    public static void WaitForPrevious(string[] arguments)
    {
        string? wait = arguments.FirstOrDefault(argument => argument.StartsWith(WaitArgument, StringComparison.Ordinal));
        if (wait is null || !int.TryParse(wait[WaitArgument.Length..], out int id) || id == Environment.ProcessId) return;

        try
        {
            using Process previous = Process.GetProcessById(id);
            previous.WaitForExit(WaitLimit);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It has gone already.
        }
    }

    /// <summary>
    /// Deletes what an update left behind. Only for the one copy that runs: beside a program that is running may be the
    /// update it is going to install.
    /// </summary>
    public static void RemoveLeftovers()
    {
        // Only a program that is a single file of its own: from a build run out of the source, "dotnet" would be the one to clean up beside.
        if (ProgramPath is { } program && typeof(UpdateInstaller).Assembly.Location.Length == 0) UpdateFiles.RemoveLeftovers(BundleOf(program) ?? program);
    }

    private static async Task DownloadFromGitHubAsync(Uri address, Stream destination, long limit, IProgress<long>? progress, CancellationToken cancellation)
    {
        // Only GitHub's own release files are fetched, over https, whatever an earlier answer said.
        if (address.Scheme != Uri.UriSchemeHttps || !string.Equals(address.IdnHost, "github.com", StringComparison.OrdinalIgnoreCase)
            || !address.AbsoluteUri.StartsWith(DownloadFolder, StringComparison.Ordinal))
            throw new InvalidOperationException("Not a release file.");

        using var client = new HttpClient { Timeout = DownloadLimit };
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.TryAddWithoutValidation("User-Agent", "Elio");

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long announced && announced > limit) throw new IOException(L.T("The file is larger than it should be."));

        await using Stream body = await response.Content.ReadAsStreamAsync(cancellation);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, cancellation)) > 0)
        {
            total += read;
            if (total > limit) throw new IOException(L.T("The file is larger than it should be."));
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellation);
            progress?.Report(total);
        }
    }
}
