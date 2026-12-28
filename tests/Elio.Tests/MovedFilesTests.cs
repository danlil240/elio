using Avalonia.Controls;
using Avalonia.Input;
using Elio.Connections;
using Elio.Core;
using Elio.UI;
using Elio.UI.Files;

namespace Elio.Tests;

/// <summary>Moving files to the other side: when the originals go, and above all when they stay.</summary>
[Collection(WindowCollection.Name)]
public sealed class MovedFilesTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-move-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static async Task<FileConnection> Login(FtpServer server, CancellationToken cancellation) => await FtpConnection.ConnectAsync(server.Target, cancellation);

    private static async Task<FileRow[]> RowsAsync(IFileSource source, string folder, params string[] names) =>
        [.. (await source.ListAsync(folder, CancellationToken.None)).Where(r => names.Contains(r.Name))];

    private static async Task DoneAsync(TransferJob job)
    {
        for (long end = Environment.TickCount64 + 20_000; !job.IsFinished && Environment.TickCount64 < end;) await Task.Delay(20);
        Assert.True(job.IsFinished);
    }

    private string Write(string name, string text)
    {
        string path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // What is in the folder here, moved to /in on a server, with something done between the copy and the end.
    private async Task<string?> MoveUpAsync(FtpServer server, string[] names, ConflictChoice? whenExists = null, Action? between = null)
    {
        var here = new LocalFileSource();
        using FileConnection browser = await Login(server, CancellationToken.None);
        var there = new RemoteFileSource(_ => Task.FromResult(browser));
        await using var queue = new TransferQueue(c => Login(server, c));
        FileRow[] rows = await RowsAsync(here, _folder, names);
        TransferJob job = queue.Upload([.. rows.Select(r => r.Path)], "/in", whenExists: whenExists, toMove: true);
        await DoneAsync(job);
        Assert.Equal(TransferState.Completed, job.State);
        between?.Invoke();
        return await MovedFiles.RemoveOriginalsAsync(job, rows, here, there, CancellationToken.None);
    }

    [Fact]
    public async Task OnceEverythingArrived_TheOriginalsGo()
    {
        Write("a.txt", "a");
        Write("site/index.html", "page");
        Write("site/img/logo.txt", "logo");
        Write("stays.txt", "stays");
        Directory.CreateDirectory(Path.Combine(_folder, "site", "empty"));
        using var server = new FtpServer();
        server.Put("/in/other.txt", "other");

        Assert.Null(await MoveUpAsync(server, ["a.txt", "site"]));
        Assert.Equal(["stays.txt"], Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName));
        Assert.Equal(["a.txt", "other.txt", "site"], server.Names("/in"));
        Assert.Equal(("a", "page", "logo"), (server.TextOf("/in/a.txt"), server.TextOf("/in/site/index.html"), server.TextOf("/in/site/img/logo.txt")));
        Assert.Equal(["empty", "img", "index.html"], server.Names("/in/site"));
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("changed")]
    [InlineData("new")]
    public async Task IfNotAllOfItArrived_EverythingStays(string what)
    {
        string page = Write("site/index.html", "page");
        Write("a.txt", "a");
        using var server = new FtpServer();
        server.Put("/in/other.txt", "other");
        if (what == "skipped") server.Put("/in/site/index.html", "an older page");

        string? why = await MoveUpAsync(server, ["a.txt", "site"], ConflictChoice.Skip, () =>
        {
            if (what == "changed") File.WriteAllText(page, "page, and more");
            if (what == "new") Write("site/late.txt", "late");
        });
        Assert.Equal(L.T("Not everything arrived as it is here now, so nothing was deleted."), why);
        Assert.Equal(["a.txt", "site"], Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(page));
    }

    [Fact]
    public async Task AFileThatIsReplaced_IsMovedToo()
    {
        Write("a.txt", "new");
        using var server = new FtpServer();
        server.Put("/in/a.txt", "old");
        Assert.Null(await MoveUpAsync(server, ["a.txt"], ConflictChoice.Overwrite));
        Assert.Equal("new", server.TextOf("/in/a.txt"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    // Two entries for one server, both showing the same folder: what is copied is the original.
    [Fact]
    public async Task TheSameFilesOnBothSides_AreNotDeleted()
    {
        using var server = new FtpServer();
        server.Put("/in/a.txt", "a");
        server.Put("/in/site/index.html", "page");
        server.Put("/in/site/empty/x", "x");
        using FileConnection browser = await Login(server, CancellationToken.None);
        var side = new RemoteFileSource(_ => Task.FromResult(browser));
        await using var queue = new TransferQueue(c => Login(server, c), c => Login(server, c));
        FileRow[] rows = await RowsAsync(side, "/in", "a.txt", "site");
        TransferJob job = queue.Copy([.. rows.Select(r => r.Remote!)], "/in", whenExists: ConflictChoice.Overwrite, toMove: true);
        await DoneAsync(job);

        string? why = await MovedFiles.RemoveOriginalsAsync(job, rows, side, side, CancellationToken.None);
        Assert.Equal(L.T("Both sides show the same files, so nothing was deleted."), why);
        Assert.Equal(["a.txt", "site"], server.Names("/in"));
        Assert.Equal(("a", "page", "x"), (server.TextOf("/in/a.txt"), server.TextOf("/in/site/index.html"), server.TextOf("/in/site/empty/x")));
    }

    [Fact]
    public async Task WhatCannotBeDeleted_KeepsItsName()
    {
        using var server = new FtpServer { Deletes = false };
        server.Put("/out/a.txt", "a");
        using FileConnection browser = await Login(server, CancellationToken.None);
        var there = new RemoteFileSource(_ => Task.FromResult(browser));
        await using var queue = new TransferQueue(c => Login(server, c));
        FileRow[] rows = await RowsAsync(there, "/out", "a.txt");
        TransferJob job = queue.Download([.. rows.Select(r => r.Remote!)], _folder, toMove: true);
        await DoneAsync(job);

        await Assert.ThrowsAnyAsync<Exception>(() => MovedFiles.RemoveOriginalsAsync(job, rows, there, new LocalFileSource(), CancellationToken.None));
        Assert.Equal(["a.txt"], server.Names("/out"));
        Assert.Equal("a", File.ReadAllText(Path.Combine(_folder, "a.txt")));
    }

    [Fact]
    public void F6_MovesOnceEnterAgrees() => app.Run(window =>
    {
        Write("a.txt", "a");
        using var server = new FtpServer();
        server.Put("/in/b.txt", "b");
        var view = new FilesView(c => Login(server, c), window.Dialogs);
        var frame = new Border { Child = view, Background = ElioColors.Chrome };
        var root = (Panel)window.Dialogs.Parent!;
        root.Children.Insert(root.Children.IndexOf(window.Dialogs), frame);
        try
        {
            Task listed = Task.WhenAll(view.Local.NavigateAsync(_folder), view.Remote.NavigateAsync("/in"));
            window.Until(() => listed.IsCompleted && view.Local.Rows.Count == 1 && view.Remote.Rows.Count == 1, "the files");
            view.Local.SelectNames(["a.txt"]);
            window.Settle();
            view.Local.FocusContents();
            window.Settle();

            window.Press(PhysicalKey.F6);
            window.Settle();
            window.Press(PhysicalKey.Escape);
            window.Settle();
            Assert.Empty(view.Queue.Jobs);

            window.Press(PhysicalKey.F6);
            window.Settle();
            window.Press(PhysicalKey.Enter);
            window.Until(() => view.Local.Rows.Count == 0 && view.Remote.Rows.Count == 2, "the move");
            Assert.False(File.Exists(Path.Combine(_folder, "a.txt")));

            // And back.
            view.Remote.SelectNames(["b.txt"]);
            window.Settle();
            view.Remote.FocusContents();
            window.Settle();
            window.Press(PhysicalKey.F6);
            window.Settle();
            window.Press(PhysicalKey.Enter);
            window.Until(() => view.Local.Rows.Count == 1 && view.Remote.Rows.Count == 1, "the move back");
            Assert.Equal("b", File.ReadAllText(Path.Combine(_folder, "b.txt")));
            Assert.Equal(["a.txt"], server.Names("/in"));
        }
        finally
        {
            root.Children.Remove(frame);
            Task ended = view.CloseAsync();
            window.Until(() => ended.IsCompleted, "the pane to end");
        }
    });
}
