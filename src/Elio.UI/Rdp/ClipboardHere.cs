using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Elio.Connections;

namespace Elio.UI.Rdp;

/// <summary>The clipboard of this computer, as far as it is shared with a desktop. Anything here can fail while another program has it open.</summary>
internal interface IClipboardHere
{
    /// <summary>How often something was copied here. Null where the system does not say.</summary>
    uint? Copies { get; }

    /// <summary>Whether files can be put on it for other programs. The apps of a phone cannot look into Elio's folders.</summary>
    bool TakesFiles { get; }

    /// <summary>What is on it, with \n between the lines of a text. Neither a text nor files is something else, or nothing.</summary>
    Task<DesktopCopy> ReadAsync();

    Task<bool> IsEmptyAsync();

    Task ClearAsync();

    Task PutAsync(string text);

    Task PutAsync(IReadOnlyList<string> files);
}

/// <summary>The clipboard of the system Elio runs on.</summary>
/// <param name="view">Something in the window it is used from.</param>
internal sealed class ClipboardHere(Visual view) : IClipboardHere
{
    private TopLevel? _window;

    // What is in a tab that is not shown is in no window. The clipboard is the same one from any of them.
    private TopLevel Window => _window = TopLevel.GetTopLevel(view) ?? _window ?? throw new InvalidOperationException("Not in a window yet.");

    private IClipboard Clipboard => Window.Clipboard ?? throw new InvalidOperationException("There is no clipboard here.");

    public uint? Copies => OperatingSystem.IsWindows() ? WorkspaceView.GetClipboardSequenceNumber() : null;

    public bool TakesFiles => !OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS();

    public async Task<DesktopCopy> ReadAsync()
    {
        if ((await Clipboard.TryGetFilesAsync())?.Select(file => file.TryGetLocalPath()).OfType<string>().Select(Path.TrimEndingDirectorySeparator).ToList() is { Count: > 0 } files) return new DesktopCopy(null, files);
        return new DesktopCopy((await Clipboard.TryGetTextAsync())?.Replace("\r\n", "\n"), []);
    }

    public async Task<bool> IsEmptyAsync() => (await Clipboard.GetDataFormatsAsync()).Count == 0;

    public Task ClearAsync() => Clipboard.ClearAsync();

    public Task PutAsync(string text) => Clipboard.SetTextAsync(OperatingSystem.IsWindows() ? text.Replace("\n", "\r\n") : text);

    public async Task PutAsync(IReadOnlyList<string> files)
    {
        IStorageProvider storage = Window.StorageProvider;
        var data = new DataTransfer();
        foreach (string file in files)
        {
            IStorageItem? item = Directory.Exists(file) ? await storage.TryGetFolderFromPathAsync(file) : await storage.TryGetFileFromPathAsync(file);
            if (item is not null) data.Add(DataTransferItem.CreateFile(item));
        }

        if (OperatingSystem.IsLinux())
        {
            var list = new DataTransferItem();
            foreach (string kind in XClipboard.FileManagerKinds) list.Set(DataFormat.CreateBytesPlatformFormat(kind), XClipboard.ListForFileManagers(files));
            data.Add(list);
        }

        await Clipboard.SetDataAsync(data);
    }
}
