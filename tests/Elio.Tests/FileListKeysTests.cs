using Avalonia.Controls;
using Avalonia.Input;
using Elio.Connections;
using Elio.UI;
using Elio.UI.Files;

namespace Elio.Tests;

/// <summary>What the function keys do in a list of files.</summary>
[Collection(WindowCollection.Name)]
public sealed class FileListKeysTests(WindowFixture app) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-keys-").FullName;

    public void Dispose()
    {
        AppServices.Settings.CopyFilesWithF5 = false;
        Directory.Delete(_folder, recursive: true);
    }

    // A panel of this computer's files in the window, with the keyboard on the file chosen.
    private void WithFile(Action<WindowDriver, FilePanel> test) => app.Run(window =>
    {
        File.WriteAllText(Path.Combine(_folder, "a.txt"), "a");
        var panel = new FilePanel(new LocalFileSource(), window.Dialogs);
        var frame = new Border { Child = panel, Background = ElioColors.Chrome };
        var root = (Panel)window.Dialogs.Parent!;
        root.Children.Insert(root.Children.IndexOf(window.Dialogs), frame);
        try
        {
            Task listed = panel.NavigateAsync(_folder);
            window.Until(() => listed.IsCompleted && panel.Rows.Count == 1, "the file");
            panel.SelectNames(["a.txt"]);
            window.Settle();
            panel.FocusContents();
            window.Settle();
            test(window, panel);
        }
        finally
        {
            root.Children.Remove(frame);
        }
    });

    [Theory]
    [InlineData(PhysicalKey.Delete)]
    [InlineData(PhysicalKey.F8)]
    public void DeleteAndF8_Ask_AndEnterAgrees(PhysicalKey key) => WithFile((window, panel) =>
    {
        window.Press(key);
        window.Settle();
        Assert.True(File.Exists(Path.Combine(_folder, "a.txt")));

        window.Press(PhysicalKey.Enter);
        window.Until(() => panel.Rows.Count == 0, "the file to go");
        Assert.False(File.Exists(Path.Combine(_folder, "a.txt")));
    });

    [Fact]
    public void Escape_KeepsTheFile() => WithFile((window, panel) =>
    {
        window.Press(PhysicalKey.F8);
        window.Settle();
        window.Press(PhysicalKey.Escape);
        window.Settle();
        Assert.True(File.Exists(Path.Combine(_folder, "a.txt")));
        Assert.Single(panel.Rows);
    });

    [Fact]
    public void F5_Refreshes_UnlessItIsToCopy_AndTheOtherKeyAlwaysDoes() => WithFile((window, panel) =>
    {
        var sent = new List<string>();
        var shown = new List<string>();
        panel.TransferRequested += rows => sent.AddRange(rows.Select(r => r.Name));
        panel.PreviewRequested += row => shown.Add(row.Name);

        File.WriteAllText(Path.Combine(_folder, "b.txt"), "b");
        window.Press(PhysicalKey.F5);
        window.Until(() => panel.Rows.Count == 2, "the list again");
        Assert.Empty(sent);

        AppServices.Settings.CopyFilesWithF5 = true;
        File.WriteAllText(Path.Combine(_folder, "c.txt"), "c");
        window.Press(PhysicalKey.F5);
        window.Settle();
        Assert.Equal(["a.txt"], sent);
        Assert.Equal(2, panel.Rows.Count);

        window.Press(PhysicalKey.R, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        window.Until(() => panel.Rows.Count == 3, "the list again");

        window.Press(PhysicalKey.F3);
        window.Settle();
        Assert.Equal(["a.txt"], shown);
        Assert.Single(sent);
    });
}
