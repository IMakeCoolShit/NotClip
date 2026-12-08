using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using NotClip.Platform;

namespace NotClip.UI;

internal enum FileCategory
{
    Other,
    Folder,
    Image,
    Video,
    Audio,
    Archive,
    Document,
    Spreadsheet,
    Presentation,
    Code,
}

/// <summary>Sorts files into kinds by extension, for icons and badge colours.</summary>
internal static class FileCategories
{
    private static readonly Dictionary<string, FileCategory> _byExtension = Build(
        (FileCategory.Image, ["png", "jpg", "jpeg", "gif", "bmp", "webp", "tif", "tiff", "heic", "heif", "ico", "avif"]),
        (FileCategory.Video, ["mp4", "mov", "mkv", "webm", "avi", "wmv", "m4v", "flv", "mpg", "mpeg", "3gp"]),
        (FileCategory.Audio, ["mp3", "wav", "flac", "m4a", "ogg", "aac", "wma", "opus"]),
        (FileCategory.Archive, ["zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso"]),
        (FileCategory.Document, ["pdf", "doc", "docx", "txt", "md", "rtf", "odt", "epub"]),
        (FileCategory.Spreadsheet, ["xls", "xlsx", "csv", "ods", "tsv"]),
        (FileCategory.Presentation, ["ppt", "pptx", "odp", "key"]),
        (FileCategory.Code, ["cs", "js", "ts", "tsx", "jsx", "py", "json", "xml", "html", "css", "java", "go", "rs", "cpp", "c", "h", "sh", "ps1", "sql", "yaml", "yml", "axaml", "xaml"]));

    private static readonly Dictionary<FileCategory, IBrush> _badges = new()
    {
        [FileCategory.Other] = Brush.Parse("#64748B"),
        [FileCategory.Folder] = Brush.Parse("#F59E0B"),
        [FileCategory.Image] = Brush.Parse("#10B981"),
        [FileCategory.Video] = Brush.Parse("#EF4444"),
        [FileCategory.Audio] = Brush.Parse("#EC4899"),
        [FileCategory.Archive] = Brush.Parse("#B45309"),
        [FileCategory.Document] = Brush.Parse("#3B82F6"),
        [FileCategory.Spreadsheet] = Brush.Parse("#16A34A"),
        [FileCategory.Presentation] = Brush.Parse("#F97316"),
        [FileCategory.Code] = Brush.Parse("#8B5CF6"),
    };

    /// <summary>
    /// A file on a network share or mapped network drive: checking it can block for the network timeout (a disconnected
    /// share), so cards don't touch it on the UI thread.
    /// </summary>
    public static bool IsRemote(string path)
    {
        // \\?\C:\… and \\.\C:\… are long-path forms of local drives; \\?\UNC\… is a share.
        if (path.Length > 6 && (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)))
        {
            path = path[4..].StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..] : path[4..];
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return LinuxMounts.IsNetwork(path);
        }

        try
        {
            return Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static FileCategory Classify(string path)
    {
        if (!IsRemote(path) && Directory.Exists(path))
        {
            return FileCategory.Folder;
        }

        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return _byExtension.GetValueOrDefault(extension, FileCategory.Other);
    }

    public static IBrush BadgeBrush(FileCategory category) => _badges[category];

    /// <summary>Pictures and videos have real thumbnails; everything else gets a file tile.</summary>
    public static bool HasVisualPreview(FileCategory category) => category is FileCategory.Image or FileCategory.Video;

    private static Dictionary<string, FileCategory> Build(params (FileCategory Category, string[] Extensions)[] groups) =>
        groups.SelectMany(group => group.Extensions.Select(extension => (extension, group.Category)))
            .ToDictionary(pair => pair.extension, pair => pair.Category);
}

/// <summary>One file on a bookmark card: a thumbnail for pictures/videos, otherwise an icon tile.</summary>
internal sealed class FilePreviewView : INotifyPropertyChanged
{
    private const int MAX_BADGE_CHARS = 4;

    public FilePreviewView(string path)
    {
        FilePath = path;
        Name = Path.GetFileName(path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : path;
        Category = FileCategories.Classify(path);
        var extension = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        BadgeText = Category == FileCategory.Folder ? string.Empty
            : extension.Length == 0 ? "FILE"
            : extension.Length > MAX_BADGE_CHARS ? extension[..MAX_BADGE_CHARS] : extension;
        var remote = FileCategories.IsRemote(path);
        Exists = Category == FileCategory.Folder || remote || File.Exists(path); // Network files are assumed there.
        Bytes = Exists && !remote && Category != FileCategory.Folder ? SafeLength(path) : 0;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string FilePath { get; }

    public string Name { get; }

    public FileCategory Category { get; }

    public string BadgeText { get; }

    public IBrush BadgeBrush => FileCategories.BadgeBrush(Category);

    public bool Exists { get; }

    public long Bytes { get; }

    public bool IsFolder => Category == FileCategory.Folder;

    public bool IsDocument => !IsFolder;

    public bool WantsThumbnail => Exists && FileCategories.HasVisualPreview(Category);

    public Bitmap? Thumbnail
    {
        get;
        set
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasThumbnail)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowTile)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowPlay)));
        }
    }

    public bool HasThumbnail => Thumbnail is not null;

    public bool ShowTile => Thumbnail is null;

    public bool ShowPlay => Category == FileCategory.Video && Thumbnail is not null;

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}

/// <summary>Keeps recent thumbnails so reopening the drawer is instant. Keyed by path and last-write time.</summary>
internal sealed class ThumbnailCache(IThumbnailProvider provider) : IDisposable
{
    private const int MAX_ENTRIES = 200;
    private const int THUMBNAIL_SIZE = 320;

    private readonly Dictionary<string, Task<Bitmap?>> _entries = [];
    private readonly Queue<string> _order = new();

    public Task<Bitmap?> GetAsync(string path)
    {
        if (FileCategories.IsRemote(path))
        {
            return Task.FromResult<Bitmap?>(null); // Reading a thumbnail off a share can hang; they get a file tile.
        }

        var key = $"{path}|{SafeWriteTime(path):O}";
        if (_entries.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var load = provider.GetThumbnailAsync(path, THUMBNAIL_SIZE);
        _entries[key] = load;
        _order.Enqueue(key);
        while (_order.Count > MAX_ENTRIES)
        {
            _entries.Remove(_order.Dequeue());
        }

        return load;
    }

    /// <summary>A program's icon (see <see cref="IThumbnailProvider.GetAppIconAsync"/>), kept like thumbnails are.</summary>
    public Task<Bitmap?> GetAppIconAsync(string exePath, string appName, int size)
    {
        var key = $"icon|{size}|{exePath}";
        if (_entries.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var load = provider.GetAppIconAsync(exePath, appName, size);
        _entries[key] = load;
        _order.Enqueue(key);
        while (_order.Count > MAX_ENTRIES)
        {
            _entries.Remove(_order.Dequeue());
        }

        return load;
    }

    public void Dispose() => provider.Dispose();

    private static DateTime SafeWriteTime(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }
}
