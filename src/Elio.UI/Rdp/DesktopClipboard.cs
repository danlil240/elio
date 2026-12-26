using Avalonia.Controls;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.UI.Files;

namespace Elio.UI.Rdp;

/// <summary>What Elio can do on the computer whose desktop it shows, beside showing it.</summary>
/// <param name="FindClipboard">Opens the desktop's own clipboard. Null where that is not to be had.</param>
/// <param name="MakeFolder">Makes an empty folder there for files that are pasted, and says where. Null when it cannot.</param>
/// <param name="Connect">Connects for files.</param>
internal sealed record DesktopHost(Func<CancellationToken, Task<XClipboard?>> FindClipboard, Func<CancellationToken, Task<string?>> MakeFolder, Func<CancellationToken, Task<FileConnection>> Connect);

/// <summary>
/// Shares the clipboard with a desktop that comes over VNC. What is copied on either computer can be pasted on the other:
/// text always, and files too where the desktop's own clipboard can be reached, which takes a Linux desktop opened through
/// SSH. VNC itself carries only text, and of that not every letter.
/// </summary>
/// <remarks>
/// Something is only shared while the desktop is what is being worked in. What is copied here for something else stays
/// here. And VNC cannot show who the server is, so one in a tab that nobody looks at has no say in what is on the clipboard
/// here.
/// </remarks>
internal sealed class DesktopClipboard
{
    // All of these are milliseconds. What is copied on the desktop is taken for the user's doing this long after they last
    // worked in it.
    private const long JustNow = 2000;

    // What was copied there comes over VNC as well, a moment later and without the letters VNC does not know.
    private const long SecondTime = 3000;

    // x11vnc loses what it is sent in its first seconds, while it waits for a window manager to appear.
    private const long DeafAtFirst = 10_000;

    // The desktop's own clipboard is out of reach until its user has logged in there. It is looked for again after this,
    // and then each time after twice as long.
    private const long LookAgainAfter = 20_000;
    private const long WaitForLook = 5000;

    // Programs that keep a list of what was copied want everything at once. Files are sent when they are pasted, and
    // nobody pastes this soon with the mouse. With the keys Elio knows that it is a paste.
    private const long TooSoon = 600;

    // Some programs wait no longer than this for what they paste, and it takes them a moment to ask for it.
    private const long GiveUpAfter = 4500, AskWithin = 2000;

    // Nobody copies anything else between two presses of the keys that paste when they follow each other this quickly.
    private const long SameWithin = 500;

    // How long what is typed after the keys that paste waits with them.
    private const int OthersWait = 1500;

    // Most files are there before this, and then there is no note that only flashes up.
    private const int NoteAfter = 400;
    private static readonly TimeSpan NoteFor = TimeSpan.FromSeconds(8), QuestionFor = TimeSpan.FromMinutes(1), ReadyFor = TimeSpan.FromMinutes(10);

    private readonly RdpPane _pane;
    private readonly VncSession _session;
    private readonly DesktopHost? _host;
    private readonly IClipboardHere _here;
    private readonly CancellationTokenSource _over = new();
    private readonly long _began = Now;

    // The desktop's own clipboard, once it is found.
    private XClipboard? _there;
    private bool _looking;
    private long _lookedAt, _lookAgainAfter = LookAgainAfter / 2;

    private bool _working;
    private long _workedAt = long.MinValue / 2;

    // What is on the clipboard here has not been read yet. Windows counts how often it has changed. Elsewhere it is read
    // when the desktop is turned to, since until then something can have been copied in another program, and when
    // something is pasted there.
    private bool _unread = true;
    private uint? _seen;
    private string? _whatWasHere;
    private Task _reading = Task.CompletedTask;

    // The text both computers have, and where it was copied.
    private string? _text;
    private bool _textFromThere;
    private bool _sentAgain;

    // Whether files are on the clipboard here, whether they cannot be pasted there, and those that can be.
    private bool _filesHere, _filesStayHere;
    private Sending? _sending;
    private IReadOnlyList<string> _sent = [];

    // The keys that paste wait for something. Files that were on their way for a while are pasted there before anything
    // that was copied here since then.
    private bool _pasting;
    private long _pressedAt = long.MinValue / 2;
    private bool _promised;
    private long _keepUntil;

    // What was copied there: how often, when something could be read last, and those files that were brought here.
    private int _copiesThere;
    private long _tookAt = long.MinValue / 2;
    private Task _taking = Task.CompletedTask;
    private CancellationTokenSource? _bringing;
    private IReadOnlyList<string> _brought = [];

    private Task _offered = Task.CompletedTask;
    private TransferQueue? _queue;
    private FileConnection? _spare;

    /// <summary>Shares the clipboard for as long as the pane shows this session.</summary>
    /// <param name="host">Null for a server that is reached by VNC alone.</param>
    public DesktopClipboard(RdpPane pane, VncSession session, DesktopHost? host, IClipboardHere here)
    {
        (_pane, _session, _host, _here) = (pane, session, host, here);
        session.ClipboardReceived += () => Dispatcher.UIThread.Post(() => _ = TakeTextAsync());
        session.Pasting = BeforePaste;
        session.PastingSelected = () => _there?.OfferToMiddleButton();
        if (host is not null) _ = LookForClipboardAsync();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            Look();
            if (_over.IsCancellationRequested) timer.Stop();
        };
        timer.Start();
    }

    private static long Now => Environment.TickCount64;

    private bool IsUnread => (_unread || _here.Copies != _seen) && !_promised && Now > _keepUntil && _sending is not { AreComing: true };

    private void End()
    {
        _over.Cancel();
        _there?.Dispose();
        _spare?.Dispose();
        if (_queue is { } queue) _ = queue.DisposeAsync().AsTask();
        _pane.HideNote(this);
    }

    /// <summary>Called several times a second: sees whether the desktop is worked in, and whether something was copied here.</summary>
    internal void Look()
    {
        if (_over.IsCancellationRequested) return;
        if (_pane.Session != _session)
        {
            End();
            return;
        }

        bool before = _working;
        _working = _pane.View.IsFocused && TopLevel.GetTopLevel(_pane.View) is not (null or Window { IsActive: false });
        if (!_working) return;
        _workedAt = Now;
        if (!before && _here.Copies is null) _unread = true;

        if (_host is not null && _there is null && !_looking && Now - _lookedAt > (before ? _lookAgainAfter : LookAgainAfter)) _ = LookForClipboardAsync();
        if (_looking && Now - _lookedAt < WaitForLook) return;
        if (IsUnread) _ = OfferAsync();

        if (!_sentAgain && _there is null && Now - _began > DeafAtFirst)
        {
            _sentAgain = true;
            if (_text is { } text && !_textFromThere) _session.SetClipboard(text);
        }
    }

    private async Task LookForClipboardAsync()
    {
        _looking = true;
        _lookedAt = Now;
        try
        {
            XClipboard? there = await _host!.FindClipboard(_over.Token);
            if (_over.IsCancellationRequested) there?.Dispose();
            if (there is null || _over.IsCancellationRequested) return;

            // What went over VNC meanwhile is offered once more, with every letter.
            (_there, _unread, _whatWasHere) = (there, true, null);
            if (!_textFromThere) _text = null;
            there.Copied += () => Dispatcher.UIThread.Post(() => _taking = TakeAsync(there));
            _ = there.Ended.ContinueWith(_ => Dispatcher.UIThread.Post(() => Lose(there)), TaskScheduler.Default);
        }
        catch (OperationCanceledException)
        {
            // The desktop was closed.
        }
        finally
        {
            _looking = false;
            _lookAgainAfter *= 2;
        }
    }

    // Whoever worked on the desktop has logged out, for one.
    private void Lose(XClipboard there)
    {
        if (_there == there) (_there, _sending, _unread, _whatWasHere) = (null, null, true, null);
    }

    // Only one at a time: whoever comes while it is going on waits for the same.
    private Task OfferAsync() => _reading.IsCompleted ? _reading = ReadAndOfferAsync() : _reading;

    private async Task ReadAndOfferAsync()
    {
        try
        {
            uint? copies = _here.Copies;
            (string? text, IReadOnlyList<string> files) = await _here.ReadAsync();
            string what = files.Count > 0 ? "files\n" + string.Join('\n', files.Select(StateOf)) : TextHere(text);
            bool isNew = copies is not null || what != _whatWasHere;
            (_seen, _unread, _whatWasHere) = (copies, false, what);

            // Elsewhere nothing tells whether the same was copied once more. It is taken for what was here before, since
            // something else can have been copied there meanwhile.
            if (!isNew || _over.IsCancellationRequested) return;
            _filesHere = files.Count > 0;
            if (_filesHere) OfferFiles(files);
            else OfferText(text);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Another program has the clipboard open. It is asked again shortly.
        }
    }

    // A file can have changed since it was copied before.
    private static string StateOf(string path) => $"{path} {(File.Exists(path) ? new FileInfo(path).Length : 0)} {File.GetLastWriteTimeUtc(path).Ticks}";

    private static string TextHere(string? text) => "text\n" + text;

    private void OfferText(string? text)
    {
        (_sending, _filesStayHere) = (null, false);

        // A picture, or nothing at all. What was copied before counts as new when it is copied again.
        if (string.IsNullOrEmpty(text))
        {
            _text = null;
            return;
        }

        if (text == _text && _textFromThere) return;
        (_text, _textFromThere) = (text, false);
        if (_there is { } there) _offered = there.OfferAsync(text);
        else _session.SetClipboard(text);
    }

    private void OfferFiles(IReadOnlyList<string> files)
    {
        // Those that came from the desktop are there already.
        if (files.SequenceEqual(_brought)) return;
        if (_there is null) (_text, _sending, _filesStayHere) = (null, null, true);
        else Offer(new Sending(this, files));
    }

    private void Offer(Sending files)
    {
        if (_there is not { } there) return;
        (_text, _sending, _filesStayHere) = (null, files, false);
        _offered = there.OfferAsync(_ => Dispatcher.UIThread.InvokeAsync(files.WantedAsync));
    }

    // Asked whenever the keys that paste are pressed. They wait when something was copied so shortly before that the
    // desktop has not been told, or when it is files that have to be sent there first.
    private VncPasteKey BeforePaste()
    {
        // The desktop can have been turned to just now.
        if (!_working) Look();
        bool again = Now - _pressedAt < SameWithin;
        _pressedAt = Now;
        if (_promised)
        {
            KeepPromise();
            return VncPasteKey.Goes;
        }

        // What was copied here since the last time is what is meant now.
        if (!again) (_keepUntil, _unread) = (0, _unread || _here.Copies is null);

        // Something that was copied there meanwhile is pasted at once.
        if (_pasting) return _sending is null && !IsUnread ? VncPasteKey.Goes : VncPasteKey.IsDropped;
        if (_filesStayHere && !IsUnread) SayFilesStayHere();
        if (!IsUnread && _sending is not { AreThere: false }) return VncPasteKey.Goes;
        _pasting = true;
        _ = PasteAsync();
        return VncPasteKey.Waits;
    }

    private async Task PasteAsync()
    {
        int presses = _session.Presses;
        (bool Ready, Sending? Files) prepared = default;
        try
        {
            // The key waits only once this has returned.
            await Task.Yield();
            Task<(bool, Sending?)> preparing = PrepareAsync();
            if (await Task.WhenAny(preparing, Task.Delay(OthersWait)) != preparing) _session.LetOthersPass();
            prepared = await preparing;
        }
        catch (OperationCanceledException)
        {
            // The desktop was closed.
        }

        _pasting = false;
        if (prepared.Ready && _session.Presses == presses && _sending == prepared.Files)
        {
            if (_sending is not null) _keepUntil = Now + AskWithin;
            _session.Paste();
            return;
        }

        // Whoever has gone on to something else there does not want them pasted into that.
        _session.LetOthersPass();
        if (prepared is not (true, { } files)) return;
        if (_sending == files) Promise();
        else _pane.ShowNote(this, $"{files.Title}\n{L.T("Something else was copied meanwhile.")}", ReadyFor, L.T("Copy"), () => Offer(files));
    }

    // Brings what is on the clipboard here to the desktop. Not ready is what could not be brought there, or was canceled.
    private async Task<(bool Ready, Sending? Files)> PrepareAsync()
    {
        while (_looking && Now - _lookedAt < WaitForLook) await Task.Delay(50, _over.Token);
        for (int i = 0; IsUnread && i < 10; i++)
        {
            if (i > 0) await Task.Delay(50, _over.Token);
            await OfferAsync();
        }

        if (_filesStayHere) SayFilesStayHere();
        Sending? files = _sending;
        if (files is not null && await files.PathsAsync() is null) return (false, files);
        await _offered;
        return (true, files);
    }

    // Once for each time they are copied: what is pasted can also be something that was copied there.
    private void SayFilesStayHere()
    {
        _filesStayHere = false;
        _pane.ShowNote(this, L.T("VNC itself carries only text. Files can be pasted into a Linux desktop with X11 that is opened through SSH with the login of its user."), NoteFor);
    }

    // Says that the files can be pasted now, and sees to it that they are what is pasted next.
    private void Promise()
    {
        _pane.ShowNote(this, L.T("The files are on the other computer now and can be pasted there."), ReadyFor, onClose: () => _promised = false);
        _promised = true;
    }

    private void KeepPromise()
    {
        _pane.HideNote(this);
        _keepUntil = Now + AskWithin;
    }

    // Files of this computer on their way to a folder on the other one, or there already.
    private sealed class Sending(DesktopClipboard owner, IReadOnlyList<string> files)
    {
        // A folder for pasted files is taken away when it is a day old.
        private const long StaysFor = 12 * 60 * 60 * 1000;

        private readonly long _began = Now;
        private Task<IReadOnlyList<string>?>? _paths;
        private long _cameAt;

        /// <summary>How they are called together, once they are on their way.</summary>
        public string Title { get; set; } = string.Empty;

        public bool AreComing => _paths is { IsCompleted: false };

        public bool AreThere => _paths is { IsCompletedSuccessfully: true, Result: not null } && Now - _cameAt < StaysFor;

        /// <summary>Their paths there, once all of them are. Null when they could not be sent, and then another try is made the next time.</summary>
        public Task<IReadOnlyList<string>?> PathsAsync()
        {
            if (!AreComing && !AreThere) _paths = SendAsync();
            return _paths!;
        }

        private async Task<IReadOnlyList<string>?> SendAsync()
        {
            IReadOnlyList<string>? paths = await owner.SendAsync(files, title => Title = title);
            _cameAt = Now;
            return paths;
        }

        /// <summary>The same for a program there that asks for them by itself, as when they are pasted with the mouse.</summary>
        public async Task<IReadOnlyList<string>?> WantedAsync()
        {
            if (_paths is null && Now - _began < TooSoon) return null;

            // Many a program that is told that there are none asks for them under the next name.
            if (_paths is { IsCompleted: true } && !AreThere && Now - _cameAt < AskWithin) return null;
            if (owner._promised) owner.KeepPromise();
            long asked = Now;
            IReadOnlyList<string>? paths = await PathsAsync();
            if (paths is null || owner._pasting || owner._sending != this) return paths;
            if (Now - asked > GiveUpAfter) owner.Promise();
            else owner._keepUntil = Now + AskWithin;
            return paths;
        }
    }

    private async Task<IReadOnlyList<string>?> SendAsync(IReadOnlyList<string> files, Action<string> isCalled)
    {
        try
        {
            if (await _host!.MakeFolder(_over.Token) is not { } folder) throw new IOException(L.T("No folder for the files could be made on the other computer."));
            TransferJob job = Queue.Upload(files, folder, whenExists: ConflictChoice.Overwrite);
            isCalled(job.Title);
            await FollowAsync(job, L.T("Uploading..."), _over.Token);
            if (job.State == TransferState.Completed) return _sent = [.. job.Destinations.Distinct()];
            if (job.State != TransferState.Canceled) throw new IOException(job.Errors.FirstOrDefault());
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            _pane.ShowNote(this, L.T("Upload failed: {0}", ErrorText.Of(ex)), NoteFor);
        }

        return null;
    }

    private TransferQueue Queue => _queue ??= NewQueue();

    private TransferQueue NewQueue()
    {
        TransferListView.ApplySpeedLimits();
        return new TransferQueue(async cancellation =>
        {
            if (Interlocked.Exchange(ref _spare, null) is not { } spare) return await _host!.Connect(cancellation);
            if (spare.IsConnected) return spare;
            spare.Dispose();
            return await _host!.Connect(cancellation);
        });
    }

    // Shows how far files are on their way, in case it takes longer than a moment.
    private async Task FollowAsync(TransferJob job, string doing, CancellationToken cancellation)
    {
        long began = Now;

        // Where text runs from right to left, the first number would come to stand behind the second.
        string leftToRight = L.RightToLeft ? "\u200E" : string.Empty;
        try
        {
            while (!job.IsFinished)
            {
                await Task.Delay(100, cancellation);
                if (job.IsFinished || Now - began < NoteAfter) continue;
                string how = job.Note ?? (job.TotalFiles == 0 ? job.Title : $"{job.Title}\n{leftToRight}{FileText.Size(job.DoneBytes)} / {FileText.Size(job.TotalBytes)}");
                _pane.ShowNote(this, $"{doing}\n{how}", null, L.T("Cancel"), () => Queue.Cancel(job));
            }
        }
        finally
        {
            Queue.Cancel(job);
            _pane.HideNote(this);
        }
    }

    // A program on the desktop has copied something.
    private async Task TakeAsync(XClipboard there)
    {
        int copy = ++_copiesThere;
        _bringing?.Cancel();
        if (_promised) _pane.HideNote(this);
        (_sending, _filesStayHere) = (null, false);
        try
        {
            DesktopCopy? copied = Now - _workedAt > JustNow ? null : await there.ReadAsync(_over.Token);
            if (copy != _copiesThere) return;
            if (copied is not null) _tookAt = Now;

            // A program that keeps a list of what was copied can also have taken over the very thing that came from here.
            if (copied?.Text is not { } text) _text = null;
            else await PutTextAsync(text.Replace("\r\n", "\n"));
            if (copied is { Files.Count: > 0 } && _here.TakesFiles && !copied.Files.SequenceEqual(_sent)) await BringAsync(copied.Files);
        }
        catch (OperationCanceledException)
        {
            // The desktop was closed.
        }
    }

    // A text came over VNC.
    private async Task TakeTextAsync()
    {
        string? text = _session.TakeClipboard()?.Replace("\r\n", "\n");
        if (string.IsNullOrEmpty(text) || Now - _workedAt > JustNow) return;
        try
        {
            if (_there is { } there)
            {
                // It can be one that was copied, which is here already or on its way. Otherwise it was only selected there,
                // which x11vnc sends too, and then it does not take the place of files.
                await Task.Delay(200, _over.Token);
                await Task.WhenAny(_taking, Task.Delay(1000, _over.Token));
                if (Now - _tookAt < SecondTime || _filesHere) return;
                text = await there.ReadSelectedAsync(_over.Token) ?? text;
            }

            await PutTextAsync(text);
        }
        catch (OperationCanceledException)
        {
            // The desktop was closed.
        }
    }

    private async Task PutTextAsync(string text)
    {
        // Set again, it would lose how it looks: what is copied here from a document is more than its text.
        if (text == _text) return;
        try
        {
            (_text, _textFromThere, _filesHere, _filesStayHere, _whatWasHere) = (text, true, false, false, TextHere(text));
            await _here.PutAsync(text);
            _seen = _here.Copies;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Lost to whoever has the clipboard open; copying again on the desktop sends it again.
        }
    }

    // A file cannot be pasted from another computer, so it is brought here first. What takes longer than a moment is
    // asked about: most of what is copied on a desktop is meant for that desktop.
    private async Task BringAsync(IReadOnlyList<string> files)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_over.Token);
        _bringing = stop;
        try
        {
            // What was on the clipboard before would be pasted otherwise until the files are here.
            bool cleared = await ClearAsync();

            // The queue goes on with the connection these are found over, if it has none of its own any more.
            List<RemoteEntry> entries = await FindAsync(files, stop.Token);
            if (entries.Count == 0) return;

            TransferJob job = Queue.Download(entries, PastedLocally.NewFolder(), whenExists: ConflictChoice.Overwrite);
            bool asked = await AskIfLargeAsync(job, stop.Token);
            await FollowAsync(job, L.T("Downloading..."), stop.Token);
            if (job.State is TransferState.Failed or TransferState.CompletedWithErrors) throw new IOException(job.Errors.FirstOrDefault());
            if (job.State != TransferState.Completed) return;

            // Something else can have been copied here while they were on their way.
            IReadOnlyList<string> brought = [.. job.Destinations.Distinct()];
            if (!cleared || await _here.IsEmptyAsync())
            {
                await PutFilesAsync(brought);
                if (asked) _pane.ShowNote(this, L.T("Now it can be pasted on this computer."), QuestionFor);
            }
            else if (asked)
            {
                _pane.ShowNote(this, $"{job.Title}\n{L.T("Something else was copied meanwhile.")}", ReadyFor, L.T("Copy"), () => _ = PutFilesAsync(brought));
            }
        }
        catch (OperationCanceledException)
        {
            // Something else was copied there, or the desktop was closed.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _pane.ShowNote(this, L.T("Download failed: {0}", ErrorText.Of(ex)), NoteFor);
        }
        finally
        {
            if (_bringing == stop) _bringing = null;
            Interlocked.Exchange(ref _spare, null)?.Dispose();
        }
    }

    // Which of the files are there, and what they are.
    private async Task<List<RemoteEntry>> FindAsync(IReadOnlyList<string> files, CancellationToken cancellation)
    {
        var entries = new List<RemoteEntry>();
        FileConnection server = await _host!.Connect(cancellation);
        Interlocked.Exchange(ref _spare, server)?.Dispose();
        foreach (string[] some in files.Chunk(50))
        {
            (long Size, DateTime Modified, bool IsFolder)?[] found = await Task.WhenAll(some.Select(path => server.StatAsync(path, cancellation)));
            foreach ((string path, (long Size, DateTime Modified, bool IsFolder)? what) in some.Zip(found))
                if (what is (long size, DateTime modified, bool isFolder)) entries.Add(new RemoteEntry(RemotePath.NameOf(path), path, size, modified, isFolder, false, string.Empty));
        }

        return entries;
    }

    private async Task<bool> ClearAsync()
    {
        try
        {
            await _here.ClearAsync();
            (_seen, _filesHere) = (_here.Copies, false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Another program has it open. It is the files that matter.
            return false;
        }
    }

    // True when the user was asked, whatever the answer.
    private async Task<bool> AskIfLargeAsync(TransferJob job, CancellationToken cancellation)
    {
        try
        {
            long began = Now;
            while (!job.IsFinished)
            {
                bool counted = job.State is TransferState.Running;
                if (counted && job.TotalBytes <= WorkspaceView.AskAbove) return false;
                if (counted || Now - began > WaitForLook)
                {
                    string size = counted ? $" ({FileText.Size(job.TotalBytes)})" : string.Empty;
                    Queue.Pause(job);
                    var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pane.ShowNote(this, $"{job.Title}{size}\n{L.T("It has to be downloaded before it can be pasted on this computer.")}", QuestionFor, L.T("Download"), () => answer.TrySetResult(true), () => answer.TrySetResult(false));
                    if (await answer.Task.WaitAsync(cancellation)) Queue.Resume(job);
                    else Queue.Cancel(job);
                    return true;
                }

                await Task.Delay(50, cancellation);
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            Queue.Cancel(job);
            _pane.HideNote(this);
            throw;
        }
    }

    private async Task PutFilesAsync(IReadOnlyList<string> files)
    {
        (_brought, _filesHere, _text) = (files, true, null);
        await _here.PutAsync(files);
        _seen = _here.Copies;
    }
}
