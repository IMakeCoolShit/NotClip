using System.Collections.Concurrent;
using System.Diagnostics;
using NotClip.Core;

namespace NotClip.Platform;

/// <summary>An app on the ignore list, as Settings shows it.</summary>
/// <param name="ExePath">The program.</param>
/// <param name="IsGame">Windows counts it as a game (so it's on the list without being added).</param>
/// <param name="Ignored">NotClip leaves it alone; false for a game taken off the list.</param>
internal sealed record IgnoredApp(string ExePath, bool IsGame, bool Ignored);

/// <summary>
/// Apps NotClip leaves completely alone. While one is in front, or anything runs full screen through Direct3D, NotClip's
/// keyboard and mouse hooks are out altogether (hold-Ctrl copying, the Ctrl+V picker): see <see cref="MustStandDown"/>.
/// Alt-tabbed to another app, NotClip works as usual there, still without touching the ignored one. It never pastes into an app on the list,
/// never asks one about its text, never reads what one put on the clipboard, and never opens one: apps are told apart by
/// their program's name from the system's list of processes, which asks the app nothing. Games are on the list by
/// themselves (on Windows what it counts as one and is installed; on Linux what Steam started), since anti-cheat could
/// take NotClip for cheating software; apps can be added, and anything taken off, games included. On Linux the X11
/// thread reports the app in front (<see cref="ReportFront"/>).
/// </summary>
internal static class IgnoreList
{
    private static readonly (string Marker, string Store)[] _stores =
    [
        ("/steamapps/", "Steam"),
        ("/Epic Games/", "Epic Games"),
        ("/Riot Games/", "Riot Games"),
        ("/Battle.net/", "Battle.net"),
        ("/EA Games/", "EA app"),
        ("/Ubisoft Game Launcher/", "Ubisoft Connect"),
        ("/GOG Galaxy/", "GOG"),
        ("/WindowsApps/", "Microsoft Store"),
    ];

    private static volatile HashSet<string> _added = new(StringComparer.OrdinalIgnoreCase);
    private static volatile HashSet<string> _allowed = new(StringComparer.OrdinalIgnoreCase);
    private static volatile FrontApp? _front;
    private static volatile bool _frontFullScreen;
    private static int _version;
    private const int MAX_RECENT_FRONT = 30;
    private const string DELETED_SUFFIX = " (deleted)"; // /proc/<pid>/exe of a program replaced while it runs.
    private static readonly Lock _recentLock = new();
    private static readonly List<string> _recentFront = [];

    private static readonly ConcurrentDictionary<int, string> _linuxGames = new();
    private static readonly Lock _namesLock = new();
    private static Names _names = new(-1, null, []);

    private sealed record FrontApp(string ExePath, bool IsGame);

    /// <summary>The programs on the list by name (without ".exe").</summary>
    private sealed record Names(int Version, object? Games, HashSet<string> Ignored);

    /// <summary>Takes the apps added and the games taken off from the settings (again after every change).</summary>
    public static void Configure(AppSettings settings)
    {
        _added = new HashSet<string>(settings.IgnoredApps, StringComparer.OrdinalIgnoreCase);
        _allowed = new HashSet<string>(settings.AllowedGames, StringComparer.OrdinalIgnoreCase);
        Interlocked.Increment(ref _version);
    }

    /// <summary>Goes up with every change to the list, so a check made before it is made again.</summary>
    public static int Version => Volatile.Read(ref _version);

    /// <summary>
    /// Whether NotClip leaves a program alone: one added is; one taken off isn't, game or not; otherwise a game is.
    /// </summary>
    public static bool IsIgnored(string exePath, bool isGame) =>
        !_allowed.Contains(exePath) && (_added.Contains(exePath) || isGame);

    /// <summary>
    /// <see cref="IsIgnored"/> for a running app, matched by program name too (as on Windows): on Linux the same
    /// program turns up under another path (an AppImage's mount, a Snap's new revision, " (deleted)" after an upgrade).
    /// </summary>
    public static bool IsIgnoredApp(string exePath, bool isGame) =>
        IsIgnored(exePath, isGame) || (!_allowed.Contains(exePath) && CurrentNames().Ignored.Contains(ProgramName(TrimDeleted(exePath))));

    private static string TrimDeleted(string exePath) =>
        exePath.EndsWith(DELETED_SUFFIX, StringComparison.Ordinal) ? exePath[..^DELETED_SUFFIX.Length] : exePath;

    /// <summary>
    /// True while NotClip must keep out entirely: an app on the list (a game) is in front, or something runs full screen
    /// through Direct3D. Alt-tabbed away from it, NotClip works again in the app in front.
    /// </summary>
    public static bool MustStandDown()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsGameCheck.IsFullScreenDirect3D()
                    || IsIgnoredProcess(WindowsGameCheck.WindowProcessId(WindowsGameCheck.Foreground()));
            }

            // Any app full screen counts too (as a Direct3D one does on Windows): games outside Steam aren't recognised
            // otherwise, and keeping out of a full-screen video costs nothing.
            return _frontFullScreen || (_front is { } front && IsIgnoredApp(front.ExePath, front.IsGame));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Checking the ignore list failed: {ex.Message}");
            return true; // Can't tell: keep out rather than risk it.
        }
    }

    /// <summary>
    /// True if a process is on the list, told by its program's name from the system's process list: the process
    /// itself is never opened or asked.
    /// </summary>
    public static bool IsIgnoredProcess(int processId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return _linuxGames.TryGetValue(processId, out var game) && IsIgnoredApp(game, isGame: true);
        }

        return WindowsGameCheck.ProcessName(processId) is { } name && CurrentNames().Ignored.Contains(name);
    }

    /// <summary>
    /// <see cref="IsIgnoredWindow"/> for the keyboard and mouse hooks, which must answer at once: it never reads the
    /// process list, and a program that list doesn't know yet counts as ignored (NotClip keeps out until it's sure).
    /// </summary>
    public static bool IsIgnoredWindowNow(nint window)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var processId = WindowsGameCheck.WindowProcessId(window);
            if (processId == 0)
            {
                return false; // No window there (the desktop, or it just closed): nothing to keep out of.
            }

            return !WindowsGameCheck.TryKnownProcessName(processId, out var name) || (name is not null && CurrentNames().Ignored.Contains(name));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Checking the ignore list failed: {ex.Message}");
            return true; // Can't tell: keep out rather than risk it.
        }
    }

    /// <summary>The names of the programs on the list, worked out again when it or the games Windows knows change.</summary>
    private static Names CurrentNames()
    {
        var games = OperatingSystem.IsWindows() ? WindowsGameCheck.Games() : null;
        lock (_namesLock)
        {
            if (_names.Version == Version && ReferenceEquals(_names.Games, games))
            {
                return _names;
            }

            _names = new Names(
                Version,
                games,
                Entries().Where(app => app.Ignored).Select(app => ProgramName(app.ExePath)).ToHashSet(StringComparer.OrdinalIgnoreCase));
            return _names;
        }
    }

    /// <summary>A program's name as the process list gives it: the file name without ".exe".</summary>
    private static string ProgramName(string exePath) => Path.GetFileNameWithoutExtension(exePath.Replace('\\', '/').Split('/')[^1]);

    /// <summary>Linux: whether the window in front fills the screen (_NET_WM_STATE_FULLSCREEN), as the X11 thread sees it.</summary>
    public static void ReportFrontFullScreen(bool fullScreen) => _frontFullScreen = fullScreen;

    /// <summary>Linux: the app now in front (null if it can't be told), as the X11 thread sees it.</summary>
    public static void ReportFront(int processId, string? exePath, bool isGame)
    {
        _front = exePath is null ? null : new FrontApp(exePath, isGame);
        if (exePath is not null && isGame)
        {
            foreach (var gone in _linuxGames.Keys.Where(id => !Directory.Exists($"/proc/{id}")).ToList())
            {
                _linuxGames.TryRemove(gone, out _); // Exited: its process id may be another program's next.
            }

            _linuxGames[processId] = exePath;
        }

        if (exePath is null)
        {
            return;
        }

        lock (_recentLock)
        {
            _recentFront.Remove(exePath);
            _recentFront.Insert(0, exePath);
            if (_recentFront.Count > MAX_RECENT_FRONT)
            {
                _recentFront.RemoveAt(_recentFront.Count - 1);
            }
        }
    }

    /// <summary>
    /// Apps that could be added, not on the list yet: on Windows those with a window open, on Linux those in front lately.
    /// </summary>
    public static IReadOnlyList<string> AddableApps()
    {
        var listed = Entries().Where(app => app.Ignored).Select(app => app.ExePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = Environment.ProcessPath;
        IEnumerable<string> candidates;
        if (OperatingSystem.IsWindows())
        {
            // Finding a program's full path means opening its process: never done for one on the list, or any game.
            var names = CurrentNames();
            var games = WindowsGameCheck.Games().Select(ProgramName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var paths = new List<string>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        if (!names.Ignored.Contains(process.ProcessName) && !games.Contains(process.ProcessName)
                            && process.MainWindowHandle != 0 && WindowsGameCheck.ExePath(process.MainWindowHandle) is { } path)
                        {
                            paths.Add(path);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Exited while listing.
                    }
                }
            }

            candidates = paths;
        }
        else
        {
            lock (_recentLock)
            {
                candidates = [.. _recentFront];
            }
        }

        return candidates.Where(path => !listed.Contains(path) && !string.Equals(path, own, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True if the window belongs to an app to be left alone (told without asking the app anything).</summary>
    public static bool IsIgnoredWindow(nint window)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return IsIgnoredProcess(WindowsGameCheck.WindowProcessId(window));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Checking the ignore list failed: {ex.Message}");
            return true; // Can't tell: keep out (don't open, read or paste into it) rather than risk it.
        }
    }

    /// <summary>
    /// A program's name for people: a Steam game's folder ("Battlefield 6", not "bf6"), else what the program says it
    /// is (Windows), else its file name.
    /// </summary>
    public static string AppName(string exePath)
    {
        if (SteamFolder(exePath) is { } game)
        {
            return game;
        }

        if (OperatingSystem.IsWindows() && File.Exists(exePath))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                foreach (var name in new[] { info.FileDescription, info.ProductName })
                {
                    var trimmed = name?.Trim() ?? string.Empty;
                    if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        trimmed = trimmed[..^4]; // Some programs describe themselves by file name ("Notepad.exe").
                    }

                    if (trimmed.Length > 1)
                    {
                        return trimmed;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Trace.TraceWarning($"No version info for '{exePath}': {ex.Message}");
            }
        }

        return Path.GetFileNameWithoutExtension(exePath.Replace('\\', '/').Split('/')[^1]);
    }

    /// <summary>Where a program comes from, briefly: its store or launcher if it's a known one, else its folder.</summary>
    public static string AppSource(string exePath)
    {
        var path = exePath.Replace('\\', '/');
        foreach (var (marker, store) in _stores)
        {
            if (path.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return store;
            }
        }

        var slash = path.LastIndexOf('/');
        return slash > 0 ? exePath[..slash] : exePath;
    }

    private static string? SteamFolder(string exePath)
    {
        const string library = "/steamapps/common/";
        var path = exePath.Replace('\\', '/');
        var start = path.IndexOf(library, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        var rest = path[(start + library.Length)..];
        var end = rest.IndexOf('/');
        return end > 0 ? rest[..end] : null;
    }

    /// <summary>Every app on the list, games taken off included (so they can go back on), by name.</summary>
    public static IReadOnlyList<IgnoredApp> Entries()
    {
        var games = OperatingSystem.IsWindows() ? WindowsGameCheck.Games()
            : OperatingSystem.IsLinux() ? LinuxGameCheck.Games()
            : new HashSet<string>();
        return games.Concat(_added).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new IgnoredApp(path, games.Contains(path), IsIgnored(path, games.Contains(path))))
            .OrderBy(app => Path.GetFileNameWithoutExtension(app.ExePath), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
