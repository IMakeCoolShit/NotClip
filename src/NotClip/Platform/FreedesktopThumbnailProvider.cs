using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using NotClip.UI;

namespace NotClip.Platform;

/// <summary>
/// Linux: pictures are decoded directly; videos use the desktop's shared thumbnail cache
/// (~/.cache/thumbnails, filled by Files/Dolphin/etc.) when it has one.
/// </summary>
internal sealed class FreedesktopThumbnailProvider : IThumbnailProvider
{
    private const string CACHE_HOME_VARIABLE = "XDG_CACHE_HOME";
    private const string CACHE_FOLDER = ".cache";
    private const string THUMBNAILS_FOLDER = "thumbnails";
    private const string THUMBNAIL_EXTENSION = ".png";
    private static readonly string[] _sizeFolders = ["x-large", "large", "normal"];
    private const string DATA_HOME_VARIABLE = "XDG_DATA_HOME";
    private const string DATA_DIRS_VARIABLE = "XDG_DATA_DIRS";
    private const string DEFAULT_DATA_DIRS = "/usr/local/share:/usr/share";
    private const string LOCAL_SHARE_FOLDER = ".local/share";
    private const string FLATPAK_EXPORTS = "/var/lib/flatpak/exports/share";
    private const string APPLICATIONS_FOLDER = "applications";
    private const string DESKTOP_EXTENSION = "*.desktop";
    private const string PIXMAPS_FOLDER = "/usr/share/pixmaps";
    private const string NAME_KEY = "Name=";
    private const string EXEC_KEY = "Exec=";
    private const string ICON_KEY = "Icon=";
    private const int MAX_DESKTOP_ENTRIES = 2000;
    private static readonly string[] _iconThemes = ["hicolor", "Adwaita", "breeze"];
    private static readonly string[] _iconSizes = ["256x256", "128x128", "96x96", "64x64", "48x48", "32x32"];

    public Task<Bitmap?> GetThumbnailAsync(string path, int size) => Task.Run(() =>
    {
        try
        {
            if (FileCategories.Classify(path) == FileCategory.Image)
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, size);
            }

            return FromCache(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Trace.TraceWarning($"No thumbnail for '{path}': {ex.Message}");
            return null;
        }
    });

    public Task<Bitmap?> GetAppIconAsync(string exePath, string appName, int size) => Task.Run(() =>
    {
        try
        {
            if (FindIcon(exePath, appName) is not { } icon)
            {
                return null;
            }

            using var stream = File.OpenRead(icon);
            return Bitmap.DecodeToWidth(stream, size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Trace.TraceWarning($"No icon for '{exePath}': {ex.Message}");
            return null;
        }
    });

    public void Dispose()
    {
    }

    /// <summary>
    /// The icon file of a program: from the desktop entry that runs it (or carries its name, as Steam's game entries
    /// do), looked up in the icon themes; PNG only, since SVG can't be decoded here.
    /// </summary>
    private static string? FindIcon(string exePath, string appName)
    {
        var program = Path.GetFileName(exePath.Replace('\\', '/'));
        var dataDirs = DataDirs();
        var iconName = dataDirs
            .Select(dir => Path.Combine(dir, APPLICATIONS_FOLDER))
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, DESKTOP_EXTENSION))
            .Take(MAX_DESKTOP_ENTRIES)
            .Select(file => DesktopIcon(file, program, appName))
            .FirstOrDefault(icon => icon is not null)
            ?? Path.GetFileNameWithoutExtension(program).ToLowerInvariant();

        if (Path.IsPathRooted(iconName))
        {
            return File.Exists(iconName) && iconName.EndsWith(THUMBNAIL_EXTENSION, StringComparison.OrdinalIgnoreCase) ? iconName : null;
        }

        var candidates = dataDirs
            .SelectMany(dir => _iconThemes.SelectMany(theme => _iconSizes.Select(size => Path.Combine(dir, "icons", theme, size, "apps", iconName + THUMBNAIL_EXTENSION))))
            .Append(Path.Combine(PIXMAPS_FOLDER, iconName + THUMBNAIL_EXTENSION));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>The Icon= of a desktop entry if it runs <paramref name="program"/> or is named <paramref name="appName"/>.</summary>
    private static string? DesktopIcon(string file, string program, string appName)
    {
        string? name = null, exec = null, icon = null;
        foreach (var line in File.ReadLines(file))
        {
            if (line.StartsWith('[') && name is not null)
            {
                break; // Only the main [Desktop Entry] group.
            }

            if (line.StartsWith(NAME_KEY, StringComparison.Ordinal))
            {
                name ??= line[NAME_KEY.Length..];
            }
            else if (line.StartsWith(EXEC_KEY, StringComparison.Ordinal))
            {
                exec ??= line[EXEC_KEY.Length..];
            }
            else if (line.StartsWith(ICON_KEY, StringComparison.Ordinal))
            {
                icon ??= line[ICON_KEY.Length..];
            }
        }

        var runsIt = exec is not null && exec.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => string.Equals(Path.GetFileName(part.Trim('"')), program, StringComparison.Ordinal));
        var namedIt = string.Equals(name, appName, StringComparison.OrdinalIgnoreCase);
        return (runsIt || namedIt) && !string.IsNullOrWhiteSpace(icon) ? icon : null;
    }

    /// <summary>Where desktop entries and icons live: the user's own first, then the system's and Flatpak's.</summary>
    private static List<string> DataDirs()
    {
        var home = Environment.GetEnvironmentVariable(DATA_HOME_VARIABLE) is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), LOCAL_SHARE_FOLDER);
        var system = Environment.GetEnvironmentVariable(DATA_DIRS_VARIABLE) is { Length: > 0 } dirs ? dirs : DEFAULT_DATA_DIRS;
        return [home, .. system.Split(':', StringSplitOptions.RemoveEmptyEntries), FLATPAK_EXPORTS];
    }

    private static Bitmap? FromCache(string path)
    {
        var cacheHome = Environment.GetEnvironmentVariable(CACHE_HOME_VARIABLE) is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), CACHE_FOLDER);
        var hash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(new Uri(path).AbsoluteUri)));
        foreach (var folder in _sizeFolders)
        {
            var candidate = Path.Combine(cacheHome, THUMBNAILS_FOLDER, folder, hash + THUMBNAIL_EXTENSION);
            if (File.Exists(candidate))
            {
                return new Bitmap(candidate);
            }
        }

        return null;
    }
}
