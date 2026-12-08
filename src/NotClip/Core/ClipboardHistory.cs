namespace NotClip.Core;

/// <summary>A captured copy and when it was copied.</summary>
internal sealed record HistoryEntry(ClipboardSnapshot Snapshot, DateTimeOffset CopiedAt)
{
    /// <summary>When it was copied by a clock that can't be set back (milliseconds since the system started).</summary>
    public long CopiedTick { get; } = Environment.TickCount64;

    public string Signature => Snapshot.Signature;

    /// <summary>
    /// Older than <paramref name="cutoff"/> by the wall clock or by the steady one, whichever says older: setting the
    /// clock back must not keep a copy past its time, and time asleep (which the steady clock skips on Linux) counts.
    /// </summary>
    public bool IsOlderThan(DateTimeOffset cutoff, DateTimeOffset now, long nowTick) =>
        CopiedAt < cutoff || TimeSpan.FromMilliseconds(nowTick - CopiedTick) > now - cutoff;
}

/// <summary>
/// In-memory clipboard history and paste queue. Never persisted to disk because it can hold passwords.
/// All members must be used from the UI thread.
/// </summary>
internal sealed class ClipboardHistory
{
    private const int PREVIEW_SOURCE_LIMIT = 4096;

    private readonly List<HistoryEntry> _recent = [];
    private readonly Queue<HistoryEntry> _queue = new();

    public event EventHandler? Changed;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<HistoryEntry> Entries => _recent;

    /// <summary>Queued signatures, next one first.</summary>
    public IReadOnlyList<string> QueuedSignatures => _queue.Select(entry => entry.Signature).ToList();

    public int QueueCount => _queue.Count;

    /// <summary>Goes up whenever the user removes or clears items (not when old ones are trimmed for space).</summary>
    public int RemovalGeneration { get; private set; }

    public HistoryEntry? PeekQueue() => _queue.Count > 0 ? _queue.Peek() : null;

    public HistoryEntry? Find(string signature) => _recent.FirstOrDefault(entry => entry.Signature == signature);

    public void Record(ClipboardSnapshot snapshot, bool enqueue)
    {
        var entry = new HistoryEntry(snapshot, DateTimeOffset.UtcNow);
        _recent.RemoveAll(existing => existing.Signature == snapshot.Signature);
        _recent.Insert(0, entry);
        TrimToLimits();

        // The queue holds its own references, so items trimmed from history stay alive while queued: give it the
        // same memory budget, or a queue of big images could grow without bound.
        if (enqueue && _queue.Count < AppConstants.MAX_HISTORY_ITEMS
            && _queue.Sum(queued => queued.Snapshot.StoredBytes) + snapshot.StoredBytes <= AppConstants.HISTORY_MEMORY_BUDGET_BYTES)
        {
            _queue.Enqueue(entry);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public HistoryEntry? DequeueNext()
    {
        if (!_queue.TryDequeue(out var entry))
        {
            return null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    /// <summary>Puts an item back at the front of the queue (its paste failed, so it's still next).</summary>
    public void RequeueFront(HistoryEntry entry)
    {
        var rest = _queue.ToList();
        _queue.Clear();
        _queue.Enqueue(entry);
        rest.ForEach(_queue.Enqueue);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(string signature)
    {
        RemovalGeneration++;
        var removed = _recent.RemoveAll(entry => entry.Signature == signature) > 0;
        removed |= FilterQueue(entry => entry.Signature != signature);
        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Removes items copied before <paramref name="cutoff"/> and returns the signatures now gone entirely. Content
    /// copied again since (a newer entry of it is still kept) isn't reported, so it isn't wiped off the clipboard early.
    /// </summary>
    public IReadOnlySet<string> RemoveExpired(DateTimeOffset cutoff)
    {
        var now = DateTimeOffset.UtcNow;
        var nowTick = Environment.TickCount64;
        bool Old(HistoryEntry entry) => entry.IsOlderThan(cutoff, now, nowTick);
        var expired = _recent.Where(Old).Select(entry => entry.Signature)
            .Concat(_queue.Where(Old).Select(entry => entry.Signature))
            .ToHashSet();
        _recent.RemoveAll(Old);
        FilterQueue(entry => !Old(entry));

        if (expired.Count > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        expired.RemoveWhere(signature => _recent.Any(entry => entry.Signature == signature) || _queue.Any(entry => entry.Signature == signature));
        return expired;
    }

    public void ClearQueue()
    {
        RemovalGeneration++;
        _queue.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ClearAll()
    {
        RemovalGeneration++;
        _recent.Clear();
        _queue.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static string Preview(string text)
    {
        // Only the start can show: don't rewrite a 30-million-character log to cut 60 characters from it.
        var head = TextCut.Head(text, PREVIEW_SOURCE_LIMIT);
        var singleLine = head.TrimStart().ReplaceLineEndings(" ↵ ").Replace('\t', ' ').Trim();
        return singleLine.Length <= AppConstants.PREVIEW_MAX_CHARS
            ? singleLine
            : TextCut.Head(singleLine, AppConstants.PREVIEW_MAX_CHARS) + "…";
    }

    private bool FilterQueue(Func<HistoryEntry, bool> keep)
    {
        var kept = _queue.Where(keep).ToList();
        if (kept.Count == _queue.Count)
        {
            return false;
        }

        _queue.Clear();
        kept.ForEach(_queue.Enqueue);
        return true;
    }

    /// <summary>Drops the oldest items past the item count or memory budget (big images add up fast).</summary>
    private void TrimToLimits()
    {
        if (_recent.Count > AppConstants.MAX_HISTORY_ITEMS)
        {
            _recent.RemoveRange(AppConstants.MAX_HISTORY_ITEMS, _recent.Count - AppConstants.MAX_HISTORY_ITEMS);
        }

        var total = _recent.Sum(entry => entry.Snapshot.StoredBytes);
        while (total > AppConstants.HISTORY_MEMORY_BUDGET_BYTES && _recent.Count > 1)
        {
            total -= _recent[^1].Snapshot.StoredBytes;
            _recent.RemoveAt(_recent.Count - 1);
        }
    }
}
