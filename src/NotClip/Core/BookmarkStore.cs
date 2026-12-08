using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;

namespace NotClip.Core;

/// <summary>Something the user deliberately saved into a bookmark folder. <paramref name="Title"/> is the name the user gave its card (null = by content type).</summary>
internal sealed record Bookmark(Guid Id, ClipboardSnapshot Snapshot, DateTimeOffset AddedAt, string? Title = null);

/// <summary>A named collection of bookmarks, e.g. "Regex" or "Map links".</summary>
internal sealed class BookmarkFolder(Guid id, string name)
{
    public Guid Id { get; } = id;

    public string Name { get; set; } = name;

    public BookmarkFolderKind Kind { get; set; }

    /// <summary>A favorite: always shown at the top of the Bookmarks page, in its colour, instead of on the carousel.</summary>
    public bool IsFavorite { get; set; }

    public List<Bookmark> Items { get; } = [];
}

/// <summary>
/// Bookmark folders, saved to disk (unlike history) because the user chose to keep them.
/// Mutate from the UI thread only; saving happens in the background.
/// </summary>
internal sealed class BookmarkStore
{
    private const int FILE_FORMAT_VERSION = 1;
    private const string TEMP_SUFFIX = ".tmp";
    private const string CORRUPT_SUFFIX = ".corrupt";
    private const string UNREAD_SUFFIX = ".unread";
    private const int READ_ATTEMPTS = 3;
    private const int READ_RETRY_DELAY_MS = 200;
    private const int SHUTDOWN_SAVE_TIMEOUT_MS = 3000;

    private static readonly JsonSerializerOptions _serializerOptions = new() { WriteIndented = false };

    private readonly List<BookmarkFolder> _folders = [];
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>
    /// Set when the file exists but could not be read and no copy of it could be kept: saving would replace the user's
    /// real bookmarks with the empty store, so nothing is written this session.
    /// </summary>
    private bool _saveBlocked;

    /// <summary>Numbers every change; a save records the number it wrote up to. Unsaved = committed past saved.</summary>
    private long _commitSeq;
    private long _savedSeq;

    private bool HasUnsavedChanges => Interlocked.Read(ref _commitSeq) > Interlocked.Read(ref _savedSeq);

    private BookmarkStore()
    {
    }

    public event EventHandler? Changed;

    public IReadOnlyList<BookmarkFolder> Folders => _folders;

    public int TotalCount => _folders.Sum(folder => folder.Items.Count);

    private static string FilePath => Path.Combine(AppSettings.SettingsDirectory, AppConstants.BOOKMARKS_FILE_NAME);

    /// <summary>Reads bookmarks at startup (synchronously: the file is small and the app needs it before showing).</summary>
    public static BookmarkStore Load()
    {
        var store = new BookmarkStore();
        try
        {
            var (folders, skipped) = ReadFile();
            store._folders.AddRange(folders);
            if (skipped > 0)
            {
                // Some cards couldn't be read: keep the file as it was before a save drops them for good.
                Trace.TraceError($"Skipped {skipped} unreadable bookmark(s); keeping a copy of the file.");
                store._saveBlocked = !TryPreserveFile(CORRUPT_SUFFIX);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is there but locked or unreadable (antivirus, sync client, permissions). Keep a copy before the
            // first save replaces it with an empty store; if even that fails, don't save at all this session.
            Trace.TraceError($"Could not read bookmarks: {ex.Message}");
            store._saveBlocked = !TryPreserveFile(UNREAD_SUFFIX);
        }
        catch (Exception ex)
        {
            // Anything else (a malformed file, a value the app never writes): never crash at every start over it. Keep
            // a copy and start fresh; if no copy can be kept, don't save over the file this session.
            Trace.TraceError($"Bookmarks file is unreadable; keeping a copy and starting fresh: {ex}");
            store._folders.Clear();
            store._saveBlocked = !TryPreserveFile(CORRUPT_SUFFIX);
        }

        if (store._folders.Count == 0)
        {
            store._folders.Add(new BookmarkFolder(Guid.NewGuid(), AppConstants.DEFAULT_BOOKMARK_FOLDER_NAME));
        }

        return store;
    }

    public BookmarkFolder? Find(Guid folderId) => _folders.FirstOrDefault(folder => folder.Id == folderId);

    /// <summary>Names of the folders that already hold this content.</summary>
    public IReadOnlyList<string> FoldersContaining(string signature) =>
        _folders.Where(folder => folder.Items.Any(item => item.Snapshot.Signature == signature)).Select(folder => folder.Name).ToList();

    /// <summary>Creates a folder (or returns the existing one with that name); null if the name is empty or the limit is reached.</summary>
    public BookmarkFolder? CreateFolder(string name)
    {
        var cleaned = CleanName(name);
        if (cleaned is null)
        {
            return null;
        }

        if (_folders.FirstOrDefault(folder => string.Equals(folder.Name, cleaned, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            return existing;
        }

        if (_folders.Count >= AppConstants.MAX_BOOKMARK_FOLDERS)
        {
            return null;
        }

        var created = new BookmarkFolder(Guid.NewGuid(), cleaned);
        _folders.Add(created);
        Commit();
        return created;
    }

    public void RenameFolder(Guid folderId, string name)
    {
        if (Find(folderId) is { } folder && CleanName(name) is { } cleaned && cleaned != folder.Name)
        {
            folder.Name = cleaned;
            Commit();
        }
    }

    public void SetFolderKind(Guid folderId, BookmarkFolderKind kind)
    {
        if (Find(folderId) is { } folder && folder.Kind != kind)
        {
            folder.Kind = kind;
            Commit();
        }
    }

    /// <summary>
    /// Makes a folder a favorite or not; false if it's one too many (<see cref="AppConstants.MAX_FAVORITE_FOLDERS"/>).
    /// </summary>
    public bool SetFavorite(Guid folderId, bool favorite)
    {
        if (Find(folderId) is not { } folder)
        {
            return false;
        }

        if (folder.IsFavorite == favorite)
        {
            return true;
        }

        if (favorite && _folders.Count(other => other.IsFavorite) >= AppConstants.MAX_FAVORITE_FOLDERS)
        {
            return false;
        }

        folder.IsFavorite = favorite;
        Commit();
        return true;
    }

    public void DeleteFolder(Guid folderId)
    {
        if (_folders.RemoveAll(folder => folder.Id == folderId) > 0)
        {
            Commit();
        }
    }

    /// <summary>Saves a copy of <paramref name="snapshot"/> at the top of the folder (moving it there if already saved).</summary>
    public bool Add(Guid folderId, ClipboardSnapshot snapshot, string? title = null)
    {
        if (Find(folderId) is not { } folder)
        {
            return false;
        }

        // Saving it again only moves it to the top: the name the user gave its card stays.
        title ??= folder.Items.Find(item => item.Snapshot.Signature == snapshot.Signature)?.Title;
        folder.Items.RemoveAll(item => item.Snapshot.Signature == snapshot.Signature);
        if (folder.Items.Count >= AppConstants.MAX_BOOKMARKS_PER_FOLDER)
        {
            return false;
        }

        folder.Items.Insert(0, new Bookmark(Guid.NewGuid(), snapshot, DateTimeOffset.UtcNow, title));
        Commit();
        return true;
    }

    /// <summary>Saves several items at the top of the folder, keeping their order. Returns how many were added.</summary>
    public int AddMany(Guid folderId, IReadOnlyList<ClipboardSnapshot> snapshots)
    {
        if (Find(folderId) is not { } folder)
        {
            return 0;
        }

        var added = 0;
        foreach (var snapshot in snapshots.DistinctBy(snapshot => snapshot.Signature)) // A repeat would remove one just added.
        {
            var title = folder.Items.Find(item => item.Snapshot.Signature == snapshot.Signature)?.Title;
            folder.Items.RemoveAll(item => item.Snapshot.Signature == snapshot.Signature);
            if (folder.Items.Count >= AppConstants.MAX_BOOKMARKS_PER_FOLDER)
            {
                break;
            }

            folder.Items.Insert(added++, new Bookmark(Guid.NewGuid(), snapshot, DateTimeOffset.UtcNow, title));
        }

        if (added > 0)
        {
            Commit();
        }

        return added;
    }

    /// <summary>
    /// Pairs bookmarks into one: <paramref name="combined"/> takes the place of the first item, the others are removed.
    /// </summary>
    public void Pair(IReadOnlyList<(Guid FolderId, Guid BookmarkId)> items, ClipboardSnapshot combined)
    {
        if (items.Count == 0 || Find(items[0].FolderId) is not { } target)
        {
            return;
        }

        var first = target.Items.Find(item => item.Id == items[0].BookmarkId);
        var removed = items.Select(item => item.BookmarkId).ToHashSet();

        // Where the first item lands once the others are gone: count only the survivors above it.
        var index = first is null ? 0 : target.Items.TakeWhile(item => item != first).Count(item => !removed.Contains(item.Id));
        foreach (var (folderId, bookmarkId) in items)
        {
            Find(folderId)?.Items.RemoveAll(item => item.Id == bookmarkId);
        }

        target.Items.Insert(Math.Clamp(index, 0, target.Items.Count), new Bookmark(Guid.NewGuid(), combined, DateTimeOffset.UtcNow));
        Commit();
    }

    /// <summary>Splits a paired bookmark back into separate ones, in the same place.</summary>
    /// Refused (false) when the parts wouldn't fit in the folder.
    public bool Split(Guid folderId, Guid bookmarkId, IReadOnlyList<ClipboardSnapshot> parts)
    {
        var folder = Find(folderId);
        var index = folder?.Items.FindIndex(item => item.Id == bookmarkId) ?? -1;
        if (folder is null || index < 0 || folder.Items.Count - 1 + parts.Count > AppConstants.MAX_BOOKMARKS_PER_FOLDER)
        {
            return false;
        }

        var addedAt = folder.Items[index].AddedAt;
        folder.Items.RemoveAt(index);
        folder.Items.InsertRange(index, parts.Select(part => new Bookmark(Guid.NewGuid(), part, addedAt)));
        Commit();
        return true;
    }

    /// <summary>
    /// Points bookmarks of pictures paired under ClipaRoo at their copies in NotClip's folder (the folder was moved or
    /// copied when the app was renamed, but the bookmarks still named the old place). The file list is rebuilt whole by
    /// <paramref name="rebuild"/>, since the paths are also inside the stored clipboard formats.
    /// </summary>
    public async Task RelinkMovedPairedImagesAsync(Func<IReadOnlyList<string>, Task<ClipboardSnapshot?>> rebuild)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var legacy = AppSettings.LegacyPairedImagesDirectory + Path.DirectorySeparatorChar;
        string Relinked(string path) => path.StartsWith(legacy, comparison) && !File.Exists(path)
            && Path.Combine(AppSettings.PairedImagesDirectory, path[legacy.Length..]) is var moved && File.Exists(moved)
            ? moved
            : path;

        foreach (var folder in _folders)
        {
            foreach (var bookmark in folder.Items.ToList())
            {
                var files = bookmark.Snapshot.Files;
                var relinked = files.Select(Relinked).ToList();
                if (files.Count == 0 || relinked.SequenceEqual(files) || await rebuild(relinked) is not { } snapshot)
                {
                    continue;
                }

                Replace(folder.Id, bookmark.Id, snapshot);
                Trace.TraceInformation("Relinked a paired picture bookmark to NotClip's folder.");
            }
        }
    }

    /// <summary>Swaps a bookmark's content (an edited note), keeping its place, id and date.</summary>
    public void Replace(Guid folderId, Guid bookmarkId, ClipboardSnapshot snapshot)
    {
        if (Find(folderId) is not { } folder)
        {
            return;
        }

        var index = folder.Items.FindIndex(item => item.Id == bookmarkId);
        if (index >= 0)
        {
            folder.Items[index] = folder.Items[index] with { Snapshot = snapshot };
            Commit();
        }
    }

    /// <summary>Names a bookmark's card; an empty name goes back to the content type ("Text", "Time zone"…).</summary>
    public void RenameBookmark(Guid folderId, Guid bookmarkId, string title)
    {
        if (Find(folderId) is not { } folder)
        {
            return;
        }

        var index = folder.Items.FindIndex(item => item.Id == bookmarkId);
        var trimmed = title.Trim();
        var cleaned = trimmed.Length == 0 ? null : TextCut.Head(trimmed, AppConstants.MAX_CARD_TITLE_LENGTH);
        if (index >= 0 && folder.Items[index].Title != cleaned)
        {
            folder.Items[index] = folder.Items[index] with { Title = cleaned };
            Commit();
        }
    }

    public void Remove(Guid folderId, Guid bookmarkId)
    {
        if (Find(folderId) is { } folder && folder.Items.RemoveAll(item => item.Id == bookmarkId) > 0)
        {
            Commit();
        }
    }

    private static string? CleanName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return TextCut.Head(trimmed, AppConstants.MAX_FOLDER_NAME_LENGTH);
    }

    /// <summary>Records that changes up to <paramref name="seq"/> are on disk (saves can finish out of order).</summary>
    private void MarkSaved(long seq)
    {
        var saved = Interlocked.Read(ref _savedSeq);
        while (seq > saved)
        {
            var seen = Interlocked.CompareExchange(ref _savedSeq, seq, saved);
            if (seen == saved)
            {
                return;
            }

            saved = seen;
        }
    }

    private List<(Guid Id, string Name, BookmarkFolderKind Kind, bool IsFavorite, List<Bookmark> Items)> CopyFolders() =>
        _folders.Select(folder => (folder.Id, folder.Name, folder.Kind, folder.IsFavorite, Items: folder.Items.ToList())).ToList();

    private void Commit()
    {
        Interlocked.Increment(ref _commitSeq);
        Changed?.Invoke(this, EventArgs.Empty);
        _ = SaveAsync();
    }

    /// <summary>Waits (briefly) for a save in progress to finish, so a change made just before quitting isn't lost.</summary>
    public void WaitForPendingSave()
    {
        if (!HasUnsavedChanges)
        {
            return;
        }

        if (!_saveGate.Wait(SHUTDOWN_SAVE_TIMEOUT_MS))
        {
            Trace.TraceWarning("Bookmarks were still saving at exit; the last change may not be saved.");
            return;
        }

        try
        {
            // Saves queued behind the gate won't get to run once the app exits: write the latest state now.
            if (!_saveBlocked && HasUnsavedChanges)
            {
                var seq = Interlocked.Read(ref _commitSeq);
                WriteFile(CopyFolders());
                MarkSaved(seq);
            }
        }
        catch (Exception ex)
        {
            // Quitting must not crash over a save that can't be written: log it, the file on disk stays as it was.
            Trace.TraceError($"Could not save bookmarks at exit: {ex}");
            TryDeleteTemp();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private async Task SaveAsync()
    {
        if (_saveBlocked)
        {
            Trace.TraceWarning("Not saving bookmarks: the file could not be read at startup and no copy of it could be kept.");
            return;
        }

        // Copy the folder structure now (on the UI thread); snapshots are immutable, so the background write is safe.
        var copy = CopyFolders();
        var seq = Interlocked.Read(ref _commitSeq); // This save covers every change up to here.

        // Not resumed on the UI thread: at exit the UI thread blocks in WaitForPendingSave until this releases the gate.
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // A newer state is already on disk (the exit save went first): writing this older copy would undo it.
            if (Interlocked.Read(ref _savedSeq) >= seq)
            {
                return;
            }

            // A later change queued its own save behind this one: let that one write, so a burst of edits is one write.
            if (Interlocked.Read(ref _commitSeq) > seq)
            {
                return;
            }

            await Task.Run(() => WriteFile(copy)).ConfigureAwait(false);
            MarkSaved(seq);
        }
        catch (Exception ex)
        {
            // Fire-and-forget: nothing else would see this. The next change tries again with the whole store.
            Trace.TraceError($"Could not save bookmarks: {ex}");
            TryDeleteTemp();
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static void WriteFile(List<(Guid Id, string Name, BookmarkFolderKind Kind, bool IsFavorite, List<Bookmark> Items)> folders)
    {
        var file = new BookmarkFileDto
        {
            Version = FILE_FORMAT_VERSION,
            Folders = folders.Select(folder => new FolderDto
            {
                Id = folder.Id,
                Name = folder.Name,
                Kind = folder.Kind,
                Favorite = folder.IsFavorite,
                Items = folder.Items.Select(ToDto).ToList(),
            }).ToList(),
        };

        Directory.CreateDirectory(AppSettings.SettingsDirectory);
        var temp = FilePath + TEMP_SUFFIX;
        using (var stream = PrivateFile.Create(temp))
        {
            JsonSerializer.Serialize(stream, file, _serializerOptions);
            stream.Flush(flushToDisk: true); // On disk before the swap, so a power cut can't leave an empty file behind.
        }

        File.Move(temp, FilePath, overwrite: true); // Atomic replace: a crash mid-save can't corrupt the file.
    }

    /// <summary>The folders in the file, and how many cards in it couldn't be read (those are left out, not fatal).</summary>
    private static (List<BookmarkFolder> Folders, int Skipped) ReadFile()
    {
        FileStream stream;
        try
        {
            stream = OpenWithRetry(FilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ([], 0); // First run. Any other failure (locked, offline share) is not "no bookmarks".
        }

        BookmarkFileDto? file;
        using (stream)
        {
            file = JsonSerializer.Deserialize<BookmarkFileDto>(stream, _serializerOptions);
        }

        var folders = new List<BookmarkFolder>();
        var skipped = 0;
        if (file?.Version > FILE_FORMAT_VERSION)
        {
            // Written by a newer NotClip: what this one doesn't understand would be lost on save, so keep a copy.
            Trace.TraceWarning($"Bookmarks file is format {file.Version}, newer than {FILE_FORMAT_VERSION}.");
            skipped++;
        }

        foreach (var folderDto in file?.Folders ?? [])
        {
            if (folderDto is null)
            {
                skipped++;
                continue;
            }

            var name = string.IsNullOrWhiteSpace(folderDto.Name) ? AppConstants.DEFAULT_BOOKMARK_FOLDER_NAME : folderDto.Name;
            var folder = new BookmarkFolder(folderDto.Id, name) { Kind = Enum.IsDefined(folderDto.Kind) ? folderDto.Kind : BookmarkFolderKind.General, IsFavorite = folderDto.Favorite };
            skipped += Math.Max(0, (folderDto.Items?.Count ?? 0) - AppConstants.MAX_BOOKMARKS_PER_FOLDER); // Over the limit: kept in the copy.
            foreach (var item in (folderDto.Items ?? []).Take(AppConstants.MAX_BOOKMARKS_PER_FOLDER))
            {
                if (item?.Snapshot is null || TryFromDto(item.Snapshot) is not { } snapshot)
                {
                    skipped++;
                    continue;
                }

                folder.Items.Add(new Bookmark(item.Id, snapshot, item.AddedAt, item.Title));
            }

            folders.Add(folder);
        }

        return (folders.Take(AppConstants.MAX_BOOKMARK_FOLDERS).ToList(), skipped);
    }

    private static void TryDeleteTemp()
    {
        try
        {
            File.Delete(FilePath + TEMP_SUFFIX);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Could not remove the unfinished bookmarks file: {ex.Message}");
        }
    }

    /// <summary>Opens the file, retrying briefly: antivirus and sync clients hold files for a moment after they change.</summary>
    private static FileStream OpenWithRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.OpenRead(path);
            }
            catch (IOException) when (attempt < READ_ATTEMPTS)
            {
                Thread.Sleep(READ_RETRY_DELAY_MS);
            }
        }
    }

    /// <summary>Keeps a copy of the bookmarks file beside it; false if no copy could be made.</summary>
    private static bool TryPreserveFile(string suffix)
    {
        try
        {
            File.Copy(FilePath, $"{FilePath}{suffix}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}", overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError($"Could not keep a copy of the unreadable bookmarks file: {ex.Message}");
            return false;
        }
    }

    private static BookmarkDto ToDto(Bookmark bookmark)
    {
        var snapshot = bookmark.Snapshot;
        string? thumbnail = null;
        if (snapshot.Thumbnail is { } bitmap)
        {
            using var png = new MemoryStream();
            bitmap.Save(png);
            thumbnail = Convert.ToBase64String(png.ToArray());
        }

        return new BookmarkDto
        {
            Id = bookmark.Id,
            AddedAt = bookmark.AddedAt,
            Title = bookmark.Title,
            Snapshot = new SnapshotDto
            {
                Kind = snapshot.Kind,
                Text = snapshot.Text,
                Files = snapshot.Files.ToList(),
                ImageWidth = snapshot.ImageSize?.Width,
                ImageHeight = snapshot.ImageSize?.Height,
                Signature = snapshot.Signature,
                ThumbnailPng = thumbnail,
                Formats = snapshot.Formats.Select(format => new FormatDto
                {
                    NativeId = format.NativeId,
                    Name = format.Name,
                    Length = format.Length,
                    Compressed = format.IsCompressed,
                    Data = Convert.ToBase64String(format.StoredData),
                }).ToList(),
            },
        };
    }

    /// <summary>One card back from the file; null if its content can't be read. A bad thumbnail only loses the thumbnail.</summary>
    private static ClipboardSnapshot? TryFromDto(SnapshotDto dto)
    {
        List<ClipboardFormatData> formats;
        try
        {
            formats = (dto.Formats ?? [])
                .Where(format => format is not null)
                .Select(format => new ClipboardFormatData(format.NativeId, format.Name ?? string.Empty, format.Length, format.Compressed, Convert.FromBase64String(format.Data ?? string.Empty)))
                .ToList();
        }
        catch (FormatException ex)
        {
            Trace.TraceWarning($"Skipping a bookmark whose content is damaged: {ex.Message}");
            return null;
        }

        Bitmap? thumbnail = null;
        if (dto.ThumbnailPng is { } png)
        {
            try
            {
                using var stream = new MemoryStream(Convert.FromBase64String(png));
                thumbnail = new Bitmap(stream);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
            {
                Trace.TraceWarning($"A bookmark's thumbnail is damaged; showing it without one: {ex.Message}");
            }
        }

        PixelSize? imageSize = dto.ImageWidth is { } width && dto.ImageHeight is { } height ? new PixelSize(width, height) : null;
        return ClipboardSnapshot.FromStored(formats, dto.Kind, dto.Text, dto.Files ?? [], imageSize, thumbnail, dto.Signature ?? string.Empty);
    }

    private sealed class BookmarkFileDto
    {
        public int Version { get; set; }

        public List<FolderDto> Folders { get; set; } = [];
    }

    private sealed class FolderDto
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        /// <summary>Missing in files from before folder types: those folders are General.</summary>
        public BookmarkFolderKind Kind { get; set; }

        /// <summary>Missing in files from before favorites: those folders aren't favorites.</summary>
        public bool Favorite { get; set; }

        public List<BookmarkDto> Items { get; set; } = [];
    }

    private sealed class BookmarkDto
    {
        public Guid Id { get; set; }

        public DateTimeOffset AddedAt { get; set; }

        /// <summary>Missing in files from before cards could be renamed.</summary>
        public string? Title { get; set; }

        public SnapshotDto Snapshot { get; set; } = new();
    }

    private sealed class SnapshotDto
    {
        public ClipboardContentKind Kind { get; set; }

        public string? Text { get; set; }

        public List<string> Files { get; set; } = [];

        public int? ImageWidth { get; set; }

        public int? ImageHeight { get; set; }

        public string Signature { get; set; } = string.Empty;

        public string? ThumbnailPng { get; set; }

        public List<FormatDto> Formats { get; set; } = [];
    }

    private sealed class FormatDto
    {
        public uint NativeId { get; set; }

        public string Name { get; set; } = string.Empty;

        public int Length { get; set; }

        public bool Compressed { get; set; }

        public string Data { get; set; } = string.Empty;
    }
}
