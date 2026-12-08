using NotClip.Core;

namespace NotClip.Platform;

/// <summary>Reads and writes the whole clipboard (every format, not just text). UI thread only.</summary>
internal interface IClipboardBackend : ISnapshotFactory, IDisposable
{
    /// <summary>Changes whenever the clipboard changes; null when the platform can't tell us (callers then compare content).</summary>
    public long? ChangeCount { get; }

    /// <summary>How long after NotClip writes the clipboard its own change notification may still arrive.</summary>
    public TimeSpan OwnWriteEchoWindow { get; }

    /// <summary>Captures everything on the clipboard; null if it is empty or too large to keep. Throws if the clipboard is busy.</summary>
    public Task<ClipboardSnapshot?> CaptureAsync();

    public Task RestoreAsync(ClipboardSnapshot snapshot);


    public Task ClearAsync();
}
