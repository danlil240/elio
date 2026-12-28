using Avalonia;
using Avalonia.Headless;
using Elio.Connections;
using Elio.UI;
using Elio.UI.Files;

namespace Elio.Tests;

/// <summary>Files dragged from a server's list, and which pane then brings them.</summary>
/// <remarks>No server is reached here: a download that was put in a queue waits for a connection that never comes.</remarks>
[Collection(WindowCollection.Name)]
public sealed class FilesViewDropTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-drop-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static FileServer Server(string name) => new(name, async cancellation =>
    {
        await Task.Delay(Timeout.Infinite, cancellation);
        throw new OperationCanceledException(cancellation);
    });

    private static FileRow OnServer(string path)
    {
        var entry = new RemoteEntry(Path.GetFileName(path), path, 7, DateTime.UtcNow, false, false, "rw-r--r--");
        return new FileRow(entry.Name, path, entry.Size, entry.ModifiedUtc, false, false, entry.Permissions, entry);
    }

    // The first pane works on one server and the second on another, side by side. Each has files of the same names.
    private void WithTwoPanes(FileServer? other, Action<WindowDriver, FilesView, FilesView> test) => app.Run(window =>
    {
        var first = new FilesView(Server("first"), other, window.Dialogs);
        var second = new FilesView(Server("second"), null, window.Dialogs);
        try
        {
            Task listed = second.Local.NavigateAsync(_folder);
            window.Until(() => listed.IsCompleted, "the folder of this computer to be listed");
            Assert.Equal(_folder, second.Local.CurrentPath);
            test(window, first, second);
        }
        finally
        {
            Task ended = Task.WhenAll(first.CloseAsync(), second.CloseAsync());
            window.Until(() => ended.IsCompleted, "both panes to end");
        }
    });

    [Fact]
    public void AServersFilesDroppedInAnotherPane_ComeFromTheServerTheyWereDraggedFrom() => WithTwoPanes(null, (_, first, second) =>
    {
        second.Local.Take([OnServer("/etc/hosts")], first.Remote);

        TransferJob job = Assert.Single(first.Queue.Jobs);
        Assert.Equal((TransferKind.Download, _folder, TransferServer.First), (job.Kind, job.Target, job.TargetServer));
        Assert.Empty(second.Queue.Jobs);
    });

    [Fact]
    public void FromAPaneOfTwoServers_TheyComeFromTheSideTheyWereOn() => WithTwoPanes(Server("other"), (_, first, second) =>
    {
        second.Local.Take([OnServer("/etc/hosts")], first.Local);

        TransferJob job = Assert.Single(first.Queue.Jobs);
        Assert.Equal((TransferKind.Download, _folder, TransferServer.Second), (job.Kind, job.Target, job.TargetServer));
        Assert.Empty(second.Queue.Jobs);
    });

    [Fact]
    public void WithinOnePane_ItsOwnTransfersBringThem() => WithTwoPanes(null, (_, first, second) =>
    {
        second.Local.Take([OnServer("/etc/hosts")], second.Remote);

        Assert.Equal(TransferKind.Download, Assert.Single(second.Queue.Jobs).Kind);
        Assert.Empty(first.Queue.Jobs);
    });

    [Fact]
    public void WhatASearchInsideFilesFoundOnAServer_IsNotDragged_SinceItsPathWouldBeLookedForOnThisComputer() => WithTwoPanes(Server("other"), (_, first, second) =>
    {
        // All that is known of such a file is where it is.
        static FileRow Found(string path) => new(Path.GetFileName(path), path, 0, DateTime.MinValue, false, false, string.Empty, null, Snippet: "127.0.0.1 localhost", Line: 1);

        FileRow file = OnServer("/etc/hosts"), found = Found("/etc/hosts"), here = Found(Path.Combine(_folder, "hosts"));
        foreach (FilePanel server in new[] { first.Local, first.Remote, second.Remote })
        {
            Assert.Empty(server.DraggedBy(found));
            Assert.Equal([file], server.DraggedBy(file));
        }

        Assert.Equal([here], second.Local.DraggedBy(here));
    });

    [Fact]
    public void DroppedOnAFolder_TheyGoIntoThatOne() => WithTwoPanes(Server("other"), (_, first, second) =>
    {
        string into = Path.Combine(_folder, "in");
        second.Local.Take([OnServer("/etc/hosts")], second.Remote, into);
        Assert.Equal((TransferKind.Download, into), (second.Queue.Jobs[0].Kind, second.Queue.Jobs[0].Target));

        // From another pane, and between the two servers of one.
        second.Local.Take([OnServer("/etc/hosts")], first.Remote, into);
        first.Local.Take([OnServer("/etc/hosts")], first.Remote, "/srv/in");
        Assert.Equal([(TransferKind.Download, into), (TransferKind.Copy, "/srv/in")], first.Queue.Jobs.Select(j => (j.Kind, j.Target)));

        // From this computer to the server.
        second.Remote.Take([new FileRow("a.txt", Path.Combine(_folder, "a.txt"), 1, DateTime.UtcNow, false, false, string.Empty, null)], second.Local, "/srv/in");
        Assert.Equal((TransferKind.Upload, "/srv/in"), (second.Queue.Jobs[1].Kind, second.Queue.Jobs[1].Target));
    });

    [Fact]
    public void DroppedOnAFolderOfTheirOwnList_TheyAreMovedIntoIt()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "in", "deep"));
        Directory.CreateDirectory(Path.Combine(_folder, "along"));
        foreach (string name in new[] { "a.txt", "b.txt", "taken.txt", Path.Combine("in", "taken.txt"), Path.Combine("along", "c.txt") }) File.WriteAllText(Path.Combine(_folder, name), name);

        WithTwoPanes(null, (window, _, view) =>
        {
            FilePanel panel = view.Local;
            window.Until(() => panel.Rows.Count == 5, "the files");
            FileRow Row(string name) => panel.Rows.Single(r => r.Name == name);
            FileRow into = Row("in"), a = Row("a.txt"), b = Row("b.txt"), along = Row("along"), taken = Row("taken.txt");

            // Only a folder takes something, and neither itself nor a folder it is in.
            Assert.True(panel.CanMoveInto(into, [a, b, along]));
            Assert.False(panel.CanMoveInto(b, [a]));
            Assert.False(panel.CanMoveInto(null, [a]));
            Assert.False(panel.CanMoveInto(into, [a, into]));
            Assert.False(panel.CanMoveInto(new FileRow("deep", Path.Combine(into.Path, "deep"), 0, DateTime.UtcNow, true, false, string.Empty, null), [into]));

            Task moved = panel.MoveIntoAsync(into, [a, b, along]);
            window.Until(() => moved.IsCompleted, "the files to be moved");
            Assert.Equal(["in", "taken.txt"], panel.Rows.Select(r => r.Name).Order());
            Assert.Equal(["a.txt", "along", "b.txt", "deep", "taken.txt"], Directory.EnumerateFileSystemEntries(into.Path).Select(Path.GetFileName).Order());
            Assert.Equal("a.txt", File.ReadAllText(Path.Combine(into.Path, "a.txt")));
            Assert.True(File.Exists(Path.Combine(into.Path, "along", "c.txt")));
            Assert.Contains(into.Path, panel.StatusText);

            // One of that name is there already, and stays as it is.
            Task refused = panel.MoveIntoAsync(into, [taken]);
            window.Until(() => refused.IsCompleted, "the refusal");
            Assert.Contains("taken.txt", panel.StatusText);
            Assert.Equal("taken.txt", File.ReadAllText(taken.Path));
            Assert.Equal(Path.Combine("in", "taken.txt"), File.ReadAllText(Path.Combine(into.Path, "taken.txt")));
        });
    }

    [Fact]
    public void WhereNamesDifferByCaseOnly_TheyAreTwoFoldersOnAServer() => WithTwoPanes(null, (_, first, _) =>
    {
        FileRow Folder(string path) => new(path[1..], path, 0, DateTime.UtcNow, true, false, string.Empty, null);
        Assert.True(first.Remote.CanMoveInto(Folder("/logs"), [Folder("/Logs")]));
        Assert.True(first.Remote.CanMoveInto(Folder("/logs-old"), [Folder("/logs")]));
        Assert.False(first.Remote.CanMoveInto(Folder("/logs/old"), [Folder("/logs")]));
    });

    // The pointer over the row of a folder, as the system tells it during a drag.
    [Fact]
    public void OverAFolder_ItsRowIsMarked_AndTheDropGoesThere()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "in"));
        File.WriteAllText(Path.Combine(_folder, "a.txt"), "a");
        app.Run(window =>
        {
            var view = new FilesView(Server("one"), null, window.Dialogs);
            var other = new Avalonia.Controls.Window { Width = 1000, Height = 700, Content = view };
            other.Show();
            try
            {
                Task listed = view.Local.NavigateAsync(_folder);
                window.Until(() => listed.IsCompleted && view.Local.Rows.Count == 2, "the files");
                window.Settle();
                Avalonia.Controls.Grid row = window.Tagged<Avalonia.Controls.Grid>("file-row", view.Local).Single(g => ((FileRow)g.DataContext!).Name == "in");
                Avalonia.Point at = row.TranslatePoint(new Avalonia.Point(20, 5), other)!.Value;
                var data = new Avalonia.Input.DataTransfer();
                data.Add(Avalonia.Input.DataTransferItem.Create(FilePanel.RowsFormat, [OnServer("/etc/hosts")]));

                void Say(Avalonia.Input.Raw.RawDragEventType what, Avalonia.Point where) => other.DragDrop(where, what, data, Avalonia.Input.DragDropEffects.Copy);
                Say(Avalonia.Input.Raw.RawDragEventType.DragEnter, at);
                Say(Avalonia.Input.Raw.RawDragEventType.DragOver, at);
                Assert.Same(ElioColors.Selection, row.Background);
                Say(Avalonia.Input.Raw.RawDragEventType.Drop, at);
                Assert.NotSame(ElioColors.Selection, row.Background);
                Assert.Equal(Path.Combine(_folder, "in"), Assert.Single(view.Queue.Jobs).Target);
            }
            finally
            {
                other.Close();
                Task ended = view.CloseAsync();
                window.Until(() => ended.IsCompleted, "the pane to end");
            }
        });
    }
}
