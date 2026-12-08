namespace NotClip.Core;

/// <summary>Builds clipboard snapshots in the current platform's own formats.</summary>
internal interface ISnapshotFactory
{
    /// <summary>A plain-text snapshot, e.g. for an edited note.</summary>
    public Task<ClipboardSnapshot?> CreateTextSnapshotAsync(string text);

    /// <summary>A "copied files" snapshot: pasting it into a folder or app pastes all the files at once.</summary>
    public Task<ClipboardSnapshot?> CreateFilesSnapshotAsync(IReadOnlyList<string> paths);

    /// <summary>The image in a snapshot as file bytes plus an extension (e.g. "png"), or null if it holds no image.</summary>
    public (byte[] Data, string Extension)? ExportImage(ClipboardSnapshot snapshot);
}
