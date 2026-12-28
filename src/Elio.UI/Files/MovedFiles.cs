using Elio.Connections;
using Elio.Core;

namespace Elio.UI.Files;

/// <summary>
/// The second half of moving files to the other side: once they were copied, the originals go. They go only if every one of
/// them arrived and is still as it was then, and if the copies are not the originals themselves by another way.
/// </summary>
internal static class MovedFiles
{
    /// <summary>Removes the originals of a job that has copied them.</summary>
    /// <param name="rows">What was to be moved.</param>
    /// <param name="from">Where it is.</param>
    /// <param name="to">Where the job has put it.</param>
    /// <returns>Null, or why nothing was removed.</returns>
    public static async Task<string?> RemoveOriginalsAsync(TransferJob job, IReadOnlyList<FileRow> rows, IFileSource from, IFileSource to, CancellationToken cancellation)
    {
        // Listed anew, one below another goes with that one.
        var tops = new List<FileRow>();
        foreach (FileRow row in rows)
        {
            if (rows.Any(other => other.IsDirectory && other.Path != row.Path && IsBelow(from, row.Path, other.Path))) continue;
            if (from.Parent(row.Path) is not string folder || await FindAsync(from, folder, row.Name, cancellation) is not FileRow now) return Changed;
            tops.Add(now);
        }

        var copied = job.Copied.ToHashSet();
        foreach (FileRow row in tops)
        {
            if (!await IsAllThereAsync(row, copied, from, cancellation)) return Changed;
        }

        // The other side can be the same files, as with a shared folder or a server reached in two ways. Then the copies go away
        // with the originals. So those get another name first, and it is seen whether the copies are still there.
        var aside = new List<(FileRow Row, string Name)>();
        bool apart;
        try
        {
            foreach (FileRow row in tops)
            {
                string name = $".elio-moved-{Guid.NewGuid().ToString("N")[..12]}";
                await from.RenameAsync(row, name, cancellation);
                aside.Add((row, name));
            }

            apart = await AreThereAsync(job, to, cancellation);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await PutBackAsync(aside, from);
            throw;
        }

        if (!apart)
        {
            await PutBackAsync(aside, from);
            return L.T("Both sides show the same files, so nothing was deleted.");
        }

        try
        {
            foreach ((FileRow row, string name) in aside)
            {
                if (await FindAsync(from, from.Parent(row.Path)!, name, cancellation) is FileRow now) await from.DeleteAsync(now, cancellation);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // What could not be deleted is still the user's, and has to be found under its own name.
            await PutBackAsync(aside, from);
            throw;
        }

        return null;
    }

    private static string Changed => L.T("Not everything arrived as it is here now, so nothing was deleted.");

    private static bool IsBelow(IFileSource source, string path, string folder)
    {
        for (string? up = source.Parent(path); up is { Length: > 0 }; up = source.Parent(up))
        {
            if (up == folder) return true;
        }

        return false;
    }

    private static async Task<FileRow?> FindAsync(IFileSource source, string folder, string name, CancellationToken cancellation) =>
        (await source.ListAsync(folder, cancellation)).Find(r => r.Name == name);

    // Whether each file in it is one that was copied, and has not changed since. What was skipped, a link that was not followed
    // and a file that came later are not.
    private static async Task<bool> IsAllThereAsync(FileRow row, HashSet<(string, long, DateTime)> copied, IFileSource source, CancellationToken cancellation)
    {
        if (!row.IsDirectory) return copied.Contains((row.Path, row.Size, row.ModifiedUtc));
        if (row.IsLink) return false;

        List<FileRow> inside = await source.ListAsync(row.Path, cancellation);
        if (source.NoteOn(row.Path) is not null) return false;

        foreach (FileRow child in inside)
        {
            if (!await IsAllThereAsync(child, copied, source, cancellation)) return false;
        }

        return true;
    }

    private static async Task<bool> AreThereAsync(TransferJob job, IFileSource to, CancellationToken cancellation)
    {
        HashSet<string> paths = (await to.ListAsync(job.Target, cancellation)).Select(r => r.Path).ToHashSet();
        if (job.Destinations.Any(path => !paths.Contains(path))) return false;

        // Only a file that was there before can be the original.
        foreach (string path in job.Replaced)
        {
            if (await to.StatAsync(path, cancellation) is null) return false;
        }

        return true;
    }

    private static async Task PutBackAsync(List<(FileRow Row, string Name)> aside, IFileSource from)
    {
        foreach ((FileRow row, string name) in aside)
        {
            if (await FindAsync(from, from.Parent(row.Path)!, name, CancellationToken.None) is FileRow now) await from.RenameAsync(now, row.Name, CancellationToken.None);
        }
    }
}
