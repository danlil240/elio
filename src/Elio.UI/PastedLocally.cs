using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// What was pasted into a terminal and is not yet a file that a program could open: a picture, or something a phone only
/// lets this app read. It is kept in a folder of Elio's own, and what is a week old goes when the next one comes. The same
/// goes for files that were copied on a desktop and brought here to be pasted, but a day is enough for those: they are
/// large, and whoever pastes them makes a copy.
/// </summary>
internal static class PastedLocally
{
    private static readonly TimeSpan Kept = TimeSpan.FromDays(7), FolderKept = TimeSpan.FromDays(1);
    private static readonly object Naming = new();

    internal static string Folder => Path.Combine(ElioPaths.DataDirectory, "pasted");

    /// <summary>Saves a picture as a PNG.</summary>
    /// <returns>The whole path of the file.</returns>
    public static Task<string> SaveAsync(Bitmap picture)
    {
        string name = $"picture-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.png";

        // A picture of a large screen takes a while to be packed, and the window must not stand still meanwhile.
        return Task.Run(() => Write(name, file =>
        {
            picture.Save(file, PngBitmapEncoderOptions.Default);
            return Task.CompletedTask;
        }));
    }

    /// <summary>Copies something that has no path of its own here.</summary>
    /// <inheritdoc cref="SaveAsync(Bitmap)" path="/returns"/>
    public static async Task<string> SaveAsync(IStorageFile item)
    {
        await using Stream source = await item.OpenReadAsync();
        return await Write(LocalNames.Safe(item.Name), file => source.CopyToAsync(file));
    }

    /// <summary>Makes an empty folder for files that are brought here together.</summary>
    /// <returns>Its whole path.</returns>
    public static string NewFolder()
    {
        lock (Naming)
        {
            PrivateFiles.CreateDirectory(Folder);
            RemoveOld();
            string path = Path.Combine(Folder, Guid.NewGuid().ToString("N"));
            PrivateFiles.CreateDirectory(path);
            return path;
        }
    }

    private static async Task<string> Write(string name, Func<Stream, Task> write)
    {
        string path;
        FileStream file;

        // Two pastes in the same second must not end up in one file.
        lock (Naming)
        {
            PrivateFiles.CreateDirectory(Folder);
            RemoveOld();
            path = PaneZmodemHost.Unused(Path.Combine(Folder, name));
            file = PrivateFiles.Open(path, FileMode.CreateNew);
        }

        try
        {
            await using (file) await write(file);
        }
        catch
        {
            Remove(path);
            throw;
        }

        return path;
    }

    private static void RemoveOld()
    {
        DateTime oldest = DateTime.UtcNow - Kept;
        foreach (FileInfo file in new DirectoryInfo(Folder).EnumerateFiles().Where(f => f.LastWriteTimeUtc < oldest).ToList()) Remove(file.FullName);

        // By when they were made: what is in them keeps the time it had on the other computer.
        foreach (DirectoryInfo folder in new DirectoryInfo(Folder).EnumerateDirectories().Where(f => f.CreationTimeUtc < DateTime.UtcNow - FolderKept).ToList())
        {
            try
            {
                folder.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // One of them is still open somewhere. The rest goes another time.
            }
        }
    }

    /// <summary>Takes a file away again. One that is still open somewhere stays, and goes another time.</summary>
    public static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A program in a terminal may be reading it.
        }
    }
}
