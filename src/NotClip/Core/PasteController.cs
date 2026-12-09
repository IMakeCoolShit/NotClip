using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using NotClip.Platform;
using NotClip.UI;

namespace NotClip.Core;

/// <summary>Decides what Ctrl+V pastes in each <see cref="ClipboardMode"/>. UI thread only.</summary>
internal sealed class PasteController : IDisposable
{
    private readonly IPasteInterceptor _interceptor;
    private readonly ClipboardHistory _history;
    private readonly ClipboardWatcher _watcher;
    private readonly IClipboardBackend _clipboard;
    private readonly AppSettings _settings;
    private readonly BookmarkStore _bookmarks;
    private readonly DispatcherTimer _holdTimer;
    private readonly DispatcherTimer _retentionTimer;
    private readonly SemaphoreSlim _pasteGate = new(1, 1);
    private PasteKeyEventArgs? _activePress;
    private PickerWindow? _picker;
    private PasteKeyEventArgs? _pickerPress;
    private readonly ThumbnailCache _thumbnails = new(ThumbnailProviders.Create());
    private MainWindow? _shell;
    private nint _drawerTarget;

    public PasteController(IPasteInterceptor interceptor, ClipboardHistory history, ClipboardWatcher watcher, IClipboardBackend clipboard, AppSettings settings, BookmarkStore bookmarks)
    {
        _bookmarks = bookmarks;
        _interceptor = interceptor;
        _history = history;
        _watcher = watcher;
        _clipboard = clipboard;
        _settings = settings;
        _holdTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(AppConstants.HOLD_THRESHOLD_MS), DispatcherPriority.Input, OnHoldElapsed);
        _retentionTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(AppConstants.RETENTION_CHECK_MS), DispatcherPriority.Background, OnRetentionTickAsync);

        if (!_interceptor.IsSupported)
        {
            _settings.Mode = ClipboardMode.Normal;
            _settings.PickerEnabled = false;
        }

        _interceptor.PastePressed += OnPastePressed;
        _interceptor.PasteReleased += OnPasteReleased;
        _watcher.Captured += OnCaptured;
    }

    public event EventHandler? SettingsChanged;

    public ClipboardMode Mode => _settings.Mode;

    public ClipboardRetention Retention => _settings.Retention;

    public bool PickerEnabled => _settings.PickerEnabled;

    public DockPosition Dock => _settings.Dock;

    private bool NeedsIntercept => Mode == ClipboardMode.Queue || PickerEnabled;

    public bool CanIntercept => _interceptor.IsSupported;

    /// <summary>Picture and video thumbnails for bookmark cards, shared so reopening is instant.</summary>
    public ThumbnailCache Thumbnails => _thumbnails;

    /// <summary>Builds clipboard snapshots (pairing files, editing notes) for the bookmarks page.</summary>
    public ISnapshotFactory Snapshots => _clipboard;

    /// <summary>NotClip's window, whose Bookmarks page the picker hands over to and pastes can land in.</summary>
    public void AttachShell(MainWindow shell) => _shell = shell;

    public void Start()
    {
        _interceptor.Start();
        _interceptor.InterceptEnabled = NeedsIntercept;
        _watcher.Start();
        _retentionTimer.Start();
    }

    public void SetRetention(ClipboardRetention retention)
    {
        if (retention == _settings.Retention)
        {
            return;
        }

        _settings.Retention = retention;
        _settings.Save();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        _ = ExpireAsync();
    }

    public void SetMode(ClipboardMode mode)
    {
        if (mode == _settings.Mode || (mode != ClipboardMode.Normal && !_interceptor.IsSupported))
        {
            return;
        }

        _holdTimer.Stop();
        ClosePicker();
        if (mode != ClipboardMode.Queue)
        {
            _history.ClearQueue();
        }

        _settings.Mode = mode;
        _settings.Save();
        _interceptor.InterceptEnabled = NeedsIntercept;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetDock(DockPosition dock)
    {
        if (dock == _settings.Dock)
        {
            return;
        }

        _settings.Dock = dock;
        _settings.Save();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPickerEnabled(bool enabled)
    {
        if (enabled == _settings.PickerEnabled || (enabled && !_interceptor.IsSupported))
        {
            return;
        }

        _holdTimer.Stop();
        ClosePicker();
        _settings.PickerEnabled = enabled;
        _settings.Save();
        _interceptor.InterceptEnabled = NeedsIntercept;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Puts a history item or bookmark back on the clipboard (and at the top of history).</summary>
    public async Task CopyToClipboardAsync(ClipboardSnapshot snapshot)
    {
        await _pasteGate.WaitAsync();
        try
        {
            await WriteClipboardAsync(snapshot);
            _history.Record(snapshot, enqueue: false);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Copy to clipboard failed: {ex}");
        }
        finally
        {
            _pasteGate.Release();
        }
    }

    public void RemoveFromHistory(string signature) => _history.Remove(signature);

    public void Dispose()
    {
        _interceptor.PastePressed -= OnPastePressed;
        _interceptor.PasteReleased -= OnPasteReleased;
        _watcher.Captured -= OnCaptured;
        _holdTimer.Stop();
        _retentionTimer.Stop();
        ClosePicker();
        _thumbnails.Dispose();
    }

    private void OnCaptured(object? sender, ClipboardCapturedEventArgs e)
    {
        var enqueue = Mode == ClipboardMode.Queue && !e.IsInitial;
        // Never while NotClip keeps out (a game running, an ignored app in front): it doesn't change what was copied.
        if (!e.IsInitial && !IgnoreList.MustStandDown() && e.Snapshot.Kind is ClipboardContentKind.Text or ClipboardContentKind.RichText
            && e.Snapshot.Text is { } text && RtlText.FixCopied(text) is { } repaired)
        {
            _ = ReplaceWithRepairedTextAsync(e.Snapshot, repaired, enqueue);
            return;
        }

        _history.Record(e.Snapshot, enqueue);
    }

    /// <summary>Puts the repaired text on the clipboard in place of a backwards copy, and keeps that in history.</summary>
    private async Task ReplaceWithRepairedTextAsync(ClipboardSnapshot copied, string repaired, bool enqueue)
    {
        var kept = copied;
        await _pasteGate.WaitAsync();
        try
        {
            // Only while the copy is still what's on the clipboard: a newer copy must not be overwritten.
            if (_watcher.Current?.Signature == copied.Signature
                && await _clipboard.CreateTextSnapshotAsync(repaired) is { } snapshot
                && _watcher.Current?.Signature == copied.Signature)
            {
                await WriteClipboardAsync(snapshot);
                kept = snapshot;
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Putting repaired right-to-left text on the clipboard failed: {ex.Message}");
        }
        finally
        {
            _pasteGate.Release();
        }

        _history.Record(kept, enqueue);
    }

    /// <summary>
    /// Copies text read off the screen, checked against the app's own copy: <paramref name="copyInApp"/> has the app copy
    /// the same text, which is read and compared (<see cref="ScreenTextCheck.Choose"/>) without entering history. Text
    /// NotClip read itself goes on the clipboard at once; the check runs after it, puts back what it chose (the app's
    /// copy lands on the clipboard too), then <paramref name="afterCheck"/> runs. Returns what was copied first, or null
    /// if the clipboard couldn't be written.
    /// </summary>
    public async Task<string?> CopyScreenTextAsync(string ours, Func<Task<bool>> copyInApp, Func<Task>? afterCheck = null)
    {
        await _pasteGate.WaitAsync();
        _watcher.BeginOwnWrite(); // The app's copy is only a check: it mustn't be recorded as a copy of its own.
        var handedOver = false;
        try
        {
            if (ours.Trim().Length == 0)
            {
                // Nothing read by NotClip (the app selected the text itself): its copy is all there is, so it's waited for.
                var chosen = Finish(ScreenTextCheck.Choose(ours, (await ReadAppCopyAsync(copyInApp))?.Text));
                if (chosen.Length == 0 || await _clipboard.CreateTextSnapshotAsync(chosen) is not { } only)
                {
                    return null;
                }

                await WriteClipboardAsync(only);
                _history.Record(only, enqueue: false);
                return chosen;
            }

            var quick = Finish(ScreenTextCheck.Choose(ours, null));
            if (await _clipboard.CreateTextSnapshotAsync(quick) is not { } first)
            {
                return null;
            }

            await WriteClipboardAsync(first);
            handedOver = true;
            _ = CheckAgainstAppAsync(ours, quick, first, copyInApp, afterCheck);
            return quick;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Copying screen text failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (!handedOver)
            {
                _watcher.EndOwnWrite();
                _pasteGate.Release();
                if (afterCheck is not null)
                {
                    await afterCheck();
                }
            }
        }
    }

    /// <summary>Plain text has no direction of its own: right-to-left lines are marked to paste as they were on screen.</summary>
    private static string Finish(string text) => RtlText.HasRtl(text) ? RtlText.KeepDirection(text) : text;

    /// <summary>The app's copy of what was just copied, compared with NotClip's; the clipboard then holds the one chosen.</summary>
    private async Task CheckAgainstAppAsync(string ours, string quick, ClipboardSnapshot first, Func<Task<bool>> copyInApp, Func<Task>? afterCheck)
    {
        var kept = first;
        try
        {
            if (await ReadAppCopyAsync(copyInApp, quick) is { } app)
            {
                // The app's copy replaced NotClip's on the clipboard: what's chosen goes back.
                var chosen = Finish(ScreenTextCheck.Choose(ours, app.Text));
                if (chosen != quick && await _clipboard.CreateTextSnapshotAsync(chosen) is { } better)
                {
                    kept = better;
                }

                await WriteClipboardAsync(kept);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Checking screen text against the app's copy failed: {ex.Message}");
        }
        finally
        {
            _watcher.EndOwnWrite();
            _pasteGate.Release();
        }

        _history.Record(kept, enqueue: false);
        if (afterCheck is not null)
        {
            try
            {
                await afterCheck();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Tidying up after the app's copy failed: {ex.Message}");
            }
        }
    }

    /// <summary>What the app put on the clipboard when asked to copy, or null if it didn't within a moment.</summary>
    /// <remarks>
    /// <paramref name="ownText"/>: what NotClip itself just put on the clipboard. Its write can show as a change only
    /// after the app was asked to copy; taken for the app's copy, the check ended early and the app's copy, landing
    /// later, was left on the clipboard. So that text is passed over and the app's is waited for.
    /// </remarks>
    private async Task<ClipboardSnapshot?> ReadAppCopyAsync(Func<Task<bool>> copyInApp, string? ownText = null)
    {
        try
        {
            var before = _clipboard.ChangeCount;
            if (before is null || !await copyInApp())
            {
                return null;
            }

            for (var waited = 0; waited < AppConstants.APP_COPY_TIMEOUT_MS; waited += AppConstants.APP_COPY_POLL_MS)
            {
                if (_clipboard.ChangeCount is { } now && now != before)
                {
                    await Task.Delay(AppConstants.CLIPBOARD_SETTLE_MS);
                    var copy = await _clipboard.CaptureAsync();
                    if (ownText is null || copy?.Text != ownText)
                    {
                        return copy;
                    }

                    before = now; // NotClip's own write, seen late: the app's copy is still to come.
                }

                await Task.Delay(AppConstants.APP_COPY_POLL_MS);
            }

            return null;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"The app's own copy couldn't be read: {ex.Message}");
            return null;
        }
    }

    /// <summary>The text on the clipboard now (read afresh), or null if it holds none.</summary>
    public async Task<string?> ReadClipboardTextAsync()
    {
        await _watcher.PollNowAsync();
        return _watcher.Current?.Text;
    }

    /// <summary>Puts text on the clipboard (and at the top of history) as NotClip's own write; false if that failed.</summary>
    public async Task<bool> CopyTextAsync(string text)
    {
        if (await _clipboard.CreateTextSnapshotAsync(text) is not { } snapshot)
        {
            return false;
        }

        await CopyToClipboardAsync(snapshot);
        return _watcher.Current?.Signature == snapshot.Signature;
    }

    // Interceptor events arrive on a background thread.
    private void OnPastePressed(object? sender, PasteKeyEventArgs e) => Dispatcher.UIThread.Post(() => HandlePressed(e));

    private void OnPasteReleased(object? sender, EventArgs e) => Dispatcher.UIThread.Post(HandleReleased);

    private void HandlePressed(PasteKeyEventArgs press)
    {
        if (_picker is { } open && open.TryGetPlatformHandle()?.Handle == press.TargetWindow && _pickerPress is { } original)
        {
            press = original; // Ctrl+V inside the picker: paste where the picker was opened, not into the closing picker.
        }

        ClosePicker(); // A new Ctrl+V always dismisses a picker that never got focus.
        if (!IsDrawer(press.TargetWindow))
        {
            _drawerTarget = press.TargetWindow; // Cards clicked in the open drawer paste where you last pasted.
        }

        _activePress = press;
        if (PickerEnabled)
        {
            _holdTimer.Stop();
            _holdTimer.Start();
        }
    }

    // Pastes are sent on release so the physical V key is up when the replayed Ctrl+V goes out.
    private void HandleReleased()
    {
        var press = _activePress;
        _activePress = null;
        if (press is null)
        {
            return;
        }

        if (PickerEnabled)
        {
            if (!_holdTimer.IsEnabled)
            {
                return; // Held long enough: the picker is open and handles the paste.
            }

            _holdTimer.Stop();
        }

        // A plain press, or a quick tap with the picker on: do what the paste mode says.
        if (Mode == ClipboardMode.Queue)
        {
            _ = PasteFromQueueAsync(press.TargetWindow);
        }
        else
        {
            _ = PasteAsync(null, press.TargetWindow);
        }
    }

    private async void OnRetentionTickAsync(object? sender, EventArgs e) => await ExpireAsync();

    /// <summary>Drops items older than the retention period, and clears the clipboard if it still holds one.</summary>
    private async Task ExpireAsync()
    {
        if (Retention.ToTimeSpan() is not { } keepFor)
        {
            return;
        }

        var expired = _history.RemoveExpired(DateTimeOffset.UtcNow - keepFor);
        if (_watcher.Current is not { } current || !expired.Contains(current.Signature))
        {
            return;
        }

        // Wait for any paste in flight so the clipboard isn't cleared under it.
        await _pasteGate.WaitAsync();
        try
        {
            // The clipboard may have changed while waiting (a paste wrote it, or a copy the last poll hasn't seen yet):
            // only clear it if it still holds an expired item.
            await _watcher.PollNowAsync();
            if (_watcher.Current is { } stillCurrent && expired.Contains(stillCurrent.Signature))
            {
                await ClearClipboardAsync();
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Could not clear expired clipboard item: {ex.Message}");
        }
        finally
        {
            _pasteGate.Release();
        }
    }

    private void OnHoldElapsed(object? sender, EventArgs e)
    {
        _holdTimer.Stop();
        if (_activePress is { } press && PickerEnabled)
        {
            ShowPicker(press);
        }
    }

    private void ShowPicker(PasteKeyEventArgs press)
    {
        ClosePicker();
        var shell = IsDrawer(press.TargetWindow) ? _shell : null;

        var items = _history.Entries.Take(AppConstants.MAX_PICKER_ITEMS).ToList();
        var bookmarkCount = _bookmarks.Folders.Sum(folder => folder.Items.Count);
        var picker = new PickerWindow(items, bookmarkCount, press.Anchor);
        picker.ItemChosen += (_, snapshot) =>
        {
            ClosePicker();
            _ = PasteAsync(snapshot, press.TargetWindow);
        };
        picker.BookmarksRequested += (_, _) =>
        {
            // Hand off smoothly: the picker glides towards the drawer's edge while the drawer slides in.
            _picker = null;
            picker.FlyOutTowards(DrawerSide);
            ShowDrawer(press);
        };
        picker.Closed += (_, _) =>
        {
            if (ReferenceEquals(_picker, picker))
            {
                _picker = null;
            }

            if (shell is { IsShowingBookmarks: true })
            {
                ShowFocused(shell); // Picking for the bookmarks page: hand focus back to it.
            }
        };

        _picker = picker;
        _pickerPress = press;
        ShowFocused(picker);
    }

    /// <summary>Hands over from the picker: NotClip's window opens on its Bookmarks page; cards paste where you were.</summary>
    private void ShowDrawer(PasteKeyEventArgs press)
    {
        if (!IsDrawer(press.TargetWindow))
        {
            _drawerTarget = press.TargetWindow;
        }

        ShowBookmarksPage();
    }

    /// <summary>Opens the Bookmarks page from NotClip itself (switch or tray): picking a card pastes into the app you were last in.</summary>
    public void OpenBookmarks()
    {
        _drawerTarget = 0;
        ShowBookmarksPage();
    }

    /// <summary>
    /// Pastes a picked bookmark where you last pasted (page opened with Ctrl+V), otherwise into the app you were last
    /// in; copies it only when there's no such app.
    /// </summary>
    public async Task<BookmarkUse> ChooseBookmarkAsync(ClipboardSnapshot snapshot)
    {
        var target = _drawerTarget != 0 ? _drawerTarget : _interceptor.LastAppWindow;
        if (target == 0)
        {
            await CopyToClipboardAsync(snapshot);
            return BookmarkUse.Copied;
        }

        return await PasteAsync(snapshot, target) ? BookmarkUse.Pasted : BookmarkUse.Failed;
    }

    private void ShowBookmarksPage()
    {
        if (_shell is not { } shell)
        {
            return;
        }

        shell.ShowBookmarks();
        ShowFocused(shell);
    }

    /// <summary>The picker glides towards NotClip's docked side as the window takes over.</summary>
    private DockPosition DrawerSide => Dock;

    /// <summary>The paste target is NotClip's window showing its Bookmarks page.</summary>
    private bool IsDrawer(nint window) =>
        window != 0 && _shell is { IsShowingBookmarks: true } shell && shell.TryGetPlatformHandle()?.Handle == window;

    private void ShowFocused(Window window)
    {
        window.Show();
        if (window.TryGetPlatformHandle()?.Handle is { } handle)
        {
            _interceptor.ForceForeground(handle);
        }

        window.Activate();
    }

    private void ClosePicker()
    {
        var picker = _picker;
        _picker = null;
        picker?.Close();
    }

    private async Task PasteFromQueueAsync(nint targetWindow)
    {
        try
        {
            // Catch a copy made within the last poll interval so the order stays right.
            await _watcher.PollNowAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Immediate clipboard poll failed: {ex.Message}");
        }

        // Dequeued before the paste so a second quick Ctrl+V takes the item after it, not the same one again.
        var next = _history.DequeueNext();
        var removals = _history.RemovalGeneration;

        // Empty queue: behave like a normal paste rather than eating the keystroke.
        var pasted = await PasteAsync(next?.Snapshot, targetWindow, clearAfter: next is not null && _history.QueueCount == 0);
        // Not pasted (window couldn't be focused, clipboard busy): it's still next. Unless the queue was turned off
        // meanwhile, or the item was deleted from history: then it stays gone.
        if (!pasted && next is not null && Mode == ClipboardMode.Queue && _history.RemovalGeneration == removals)
        {
            _history.RequeueFront(next);
        }
    }

    /// <summary>
    /// Optionally puts <paramref name="snapshot"/> on the clipboard, then pastes into the target window. False if the
    /// paste couldn't be sent.
    /// </summary>
    private async Task<bool> PasteAsync(ClipboardSnapshot? snapshot, nint targetWindow, bool clearAfter = false)
    {
        await _pasteGate.WaitAsync();
        var sent = false;
        try
        {
            if (IsDrawer(targetWindow) && _shell?.ActiveBookmarks is { IsTypingText: false } drawer)
            {
                // Pasting "into" the bookmarks drawer saves the item into its front folder.
                snapshot ??= await _clipboard.CaptureAsync();
                if (snapshot is not null)
                {
                    await drawer.AddToFrontFolderAsync(snapshot);
                }

                sent = true;
                if (clearAfter)
                {
                    await ClearClipboardAsync();
                }

                return true;
            }

            if (snapshot is not null)
            {
                await WriteClipboardAsync(snapshot);
                await Task.Delay(AppConstants.CLIPBOARD_SETTLE_MS);
            }

            if (!await _interceptor.SendPasteAsync(targetWindow))
            {
                Trace.TraceWarning("Paste skipped: the target window could not be focused.");
                return false;
            }

            sent = true; // From here on the item has been pasted: a failure below must not make it count as unused.

            // Let the target app read the clipboard before a queued paste can replace it.
            await Task.Delay(AppConstants.PASTE_SETTLE_MS);

            if (clearAfter && snapshot is not null)
            {
                // The last queued item has been used, so it leaves the clipboard too: unless something new was copied
                // in the meantime, which must not be wiped.
                await _watcher.PollNowAsync();
                if (_watcher.Current?.Signature == snapshot.Signature)
                {
                    await ClearClipboardAsync();
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceError(sent ? $"Clearing the clipboard after a paste failed: {ex.Message}" : $"Paste failed: {ex}");
            return sent;
        }
        finally
        {
            _pasteGate.Release();
        }
    }

    // Callers hold _pasteGate.
    private async Task WriteClipboardAsync(ClipboardSnapshot snapshot)
    {
        var previous = _watcher.Current;
        _watcher.NoteOwnWrite(snapshot);
        _watcher.BeginOwnWrite();
        try
        {
            await _clipboard.RestoreAsync(snapshot);
        }
        catch
        {
            // The clipboard still holds what it held: don't let the watcher believe otherwise (the retention timer
            // would later clear the user's own content thinking it was this item).
            _watcher.NoteWriteFailed(previous);
            throw;
        }
        finally
        {
            _watcher.EndOwnWrite();
        }

        _watcher.NoteOwnWrite(snapshot);
    }

    private async Task ClearClipboardAsync()
    {
        var previous = _watcher.Current;
        _watcher.NoteOwnWrite(null);
        _watcher.BeginOwnWrite();
        try
        {
            await _clipboard.ClearAsync();
        }
        catch
        {
            _watcher.NoteWriteFailed(previous);
            throw;
        }
        finally
        {
            _watcher.EndOwnWrite();
        }

        _watcher.NoteOwnWrite(null);
    }
}

/// <summary>What happened to a bookmark picked on the Bookmarks page.</summary>
internal enum BookmarkUse
{
    Copied,
    Pasted,
    Failed,
}
