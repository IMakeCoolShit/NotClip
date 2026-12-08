using System.Diagnostics;
using Avalonia.Threading;
using NotClip.Platform;

namespace NotClip.Core;

internal sealed class ClipboardCapturedEventArgs(ClipboardSnapshot snapshot, bool isInitial) : EventArgs
{
    public ClipboardSnapshot Snapshot { get; } = snapshot;

    /// <summary>True for whatever was already on the clipboard when NotClip started.</summary>
    public bool IsInitial { get; } = isInitial;
}

/// <summary>Watches the OS clipboard and reports each new copy, whatever its format. UI thread only.</summary>
internal sealed class ClipboardWatcher(IClipboardBackend backend) : IDisposable
{
    private readonly IClipboardBackend _backend = backend;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(AppConstants.CLIPBOARD_POLL_MS) };
    private long? _lastChangeCount;
    private DateTimeOffset _ignoreChangesUntil;
    private int _ownWritesInProgress;
    private bool _verifyAfterFailedWrite;
    private int _version;
    private Task _poll = Task.CompletedTask;
    private bool _primed;
    private string? _lastFailure;
    private int _emptyReadsOfChange;
    private const int MAX_EMPTY_READS_OF_A_CHANGE = 5; // About 2 s at the poll interval.

    public event EventHandler<ClipboardCapturedEventArgs>? Captured;

    /// <summary>What NotClip believes is on the clipboard now (last seen or last written); null if empty.</summary>
    public ClipboardSnapshot? Current { get; private set; }

    public void Start()
    {
        _timer.Tick -= OnTickAsync;
        _timer.Tick += OnTickAsync;
        _timer.Start();
    }

    /// <summary>Call before and after NotClip writes the clipboard so its own write isn't seen as a new copy.</summary>
    public void NoteOwnWrite(ClipboardSnapshot? written)
    {
        Current = written;
        _version++;
        _lastChangeCount = _backend.ChangeCount ?? _lastChangeCount;
        _ignoreChangesUntil = DateTimeOffset.UtcNow + _backend.OwnWriteEchoWindow;
    }

    /// <summary>NotClip's write didn't happen: the clipboard still holds <paramref name="previous"/>, so read it afresh.</summary>
    public void NoteWriteFailed(ClipboardSnapshot? previous)
    {
        Current = previous;
        _version++;
        _lastChangeCount = null;
        _ignoreChangesUntil = default;
        _verifyAfterFailedWrite = true; // The next read is a check, not a copy: the same content isn't recorded again.
    }

    /// <summary>
    /// NotClip is writing the clipboard: polls skip until it's done, since a read in the middle can return the old
    /// owner's content, which would then be taken for a new copy.
    /// </summary>
    public void BeginOwnWrite() => _ownWritesInProgress++;

    public void EndOwnWrite() => _ownWritesInProgress = Math.Max(0, _ownWritesInProgress - 1);

    /// <summary>Reads the clipboard now so a copy made just before a paste is not missed.</summary>
    public async Task PollNowAsync()
    {
        // A poll already in flight may have read the clipboard before the latest copy: wait for it, then look again.
        await PollAsync();
        await PollAsync();
    }

    public void Dispose() => _timer.Stop();

    private async void OnTickAsync(object? sender, EventArgs e) => await PollAsync();

    /// <summary>Starts a poll, or returns the one in flight (it finishes before the next can start).</summary>
    private Task PollAsync()
    {
        if (!_poll.IsCompleted)
        {
            return _poll;
        }

        _poll = PollOnceAsync();
        return _poll;
    }

    private async Task PollOnceAsync()
    {
        if (_ownWritesInProgress > 0)
        {
            return;
        }

        var changeCount = _backend.ChangeCount;
        if (_primed && changeCount is not null && changeCount == _lastChangeCount)
        {
            return; // Nothing changed: no need to read the clipboard.
        }

        try
        {
            var versionAtStart = _version;
            var snapshot = await _backend.CaptureAsync();

            // A NotClip write happened while we were reading: this result may be stale.
            if (versionAtStart != _version || _ownWritesInProgress > 0)
            {
                return;
            }

            // A new copy that reads as nothing: the app that copied may not answer yet (it's busy, or only just started
            // serving its copy). Read it again on the next polls rather than mark the change seen and lose the copy.
            if (snapshot is null && _primed && changeCount is not null && changeCount != _lastChangeCount
                && ++_emptyReadsOfChange < MAX_EMPTY_READS_OF_A_CHANGE)
            {
                return;
            }

            _emptyReadsOfChange = 0;
            var verifying = _verifyAfterFailedWrite;
            _verifyAfterFailedWrite = false;

            _lastChangeCount = changeCount;

            // Without change counts, or right after our own write (whose change can be reported late), only content
            // tells a new copy apart: the same content is our own write, anything else is a real copy, taken now.
            var inEchoWindow = DateTimeOffset.UtcNow < _ignoreChangesUntil;
            if ((changeCount is null || inEchoWindow || verifying) && _primed && snapshot?.Signature == Current?.Signature)
            {
                return;
            }

            _lastFailure = null;
            Current = snapshot;
            var isInitial = !_primed;
            _primed = true;
            if (snapshot is not null)
            {
                Captured?.Invoke(this, new ClipboardCapturedEventArgs(snapshot, isInitial));
            }
        }
        catch (Exception ex)
        {
            // Another process can hold the clipboard open; the change count is unchanged, so the next tick retries.
            // Logged once per kind of failure, not every poll while it lasts.
            if (ex.Message != _lastFailure)
            {
                _lastFailure = ex.Message;
                Trace.TraceWarning($"Clipboard read failed: {ex.Message}");
            }
        }
    }
}
