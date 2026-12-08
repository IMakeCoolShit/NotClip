using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace NotClip.Platform;

/// <summary>
/// What Windows knows about games and the app in front, for the ignore list (<see cref="IgnoreList"/>): the games it
/// has recorded (Game Bar's list of games it has seen, launchers included), whether something runs full screen through
/// Direct3D, and which programs are running. Programs are told by name from Windows' own list of processes: never by
/// opening one, since anti-cheat watches who opens its game.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsGameCheck
{
    private const string GAMES_KEY = @"System\GameConfigStore\Children";
    private const string GAME_PATH_VALUE = "MatchedExeFullPath";
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int MAX_PATH_CHARS = 1024;
    private static readonly TimeSpan _gamesLifetime = TimeSpan.FromMinutes(1);
    private const string STORE_APP_FRAME_CLASS = "ApplicationFrameWindow";
    private const int CLASS_NAME_CAPACITY = 64;
    private static readonly TimeSpan _warmUpWait = TimeSpan.FromSeconds(1);
    private static HashSet<string> _games = new(StringComparer.OrdinalIgnoreCase); // Replaced whole, never changed.
    private static long _gamesReadAtTicks;
    private static int _gamesRefreshing;
    private static readonly TimeSpan _processesTrustedFor = TimeSpan.FromSeconds(10);
    private static readonly Lock _processesLock = new();
    private static Dictionary<int, string> _processes = []; // Replaced whole, never changed: safe to read without the lock.
    private static long _processesReadAtTicks;
    private static int _processesRefreshing;

    /// <summary>Something is running full screen through Direct3D (a game, usually).</summary>
    public static bool IsFullScreenDirect3D() => SHQueryUserNotificationState(out var state) == 0 && state == QUNS_RUNNING_D3D_FULL_SCREEN;

    /// <summary>The window in front.</summary>
    public static nint Foreground() => GetForegroundWindow();

    /// <summary>True if Windows has recorded the program at <paramref name="exePath"/> as a game.</summary>
    public static bool IsGame(string exePath) => Games().Contains(exePath);

    /// <summary>
    /// The games Windows has recorded that are still installed. Never waits on the disk: it answers from what was last
    /// read and reads again in the background once that is a minute old (checking a game is still there can hang on a
    /// sleeping or offline drive, and this is asked from keyboard and mouse hooks).
    /// </summary>
    public static IReadOnlySet<string> Games()
    {
        if (IsOlderThan(ref _gamesReadAtTicks, _gamesLifetime))
        {
            RefreshGamesInBackground();
        }

        return Volatile.Read(ref _games);
    }

    /// <summary>Reads the games and processes once before the hooks start, waiting a moment at most.</summary>
    public static void WarmUp()
    {
        if (!Task.Run(() =>
        {
            RefreshGames();
            ReadProcesses(0);
        }).Wait(_warmUpWait))
        {
            Trace.TraceWarning("Reading the installed games is slow; carrying on with what's known so far.");
        }
    }

    /// <summary>
    /// The process a window belongs to (asked of Windows, not of the process), or 0. For a Store app that's the app,
    /// not ApplicationFrameHost, which draws the frame around every Store app's window.
    /// </summary>
    public static int WindowProcessId(nint window)
    {
        if (window == 0 || GetWindowThreadProcessId(window, out var processId) == 0)
        {
            return 0;
        }

        if (!IsClass(window, STORE_APP_FRAME_CLASS))
        {
            return (int)processId;
        }

        var app = 0u;
        EnumChildWindows(window, (child, _) =>
        {
            if (GetWindowThreadProcessId(child, out var childProcess) != 0 && childProcess != processId)
            {
                app = childProcess;
                return false;
            }

            return true;
        }, 0);
        return (int)(app != 0 ? app : processId);
    }

    /// <summary>
    /// A running process's program name without ".exe" ("League of Legends"), from Windows' list of processes; null if
    /// it isn't running. Reads the list again when it doesn't know the process.
    /// </summary>
    public static string? ProcessName(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        // Only a process the last list doesn't have yet (a new one) waits for a fresh read.
        return TryKnownProcessName(processId, out var name) ? name : ReadProcesses(processId).GetValueOrDefault(processId);
    }

    /// <summary>
    /// The name from the last read of the process list only, never reading it (for the keyboard and mouse hooks, which
    /// must answer at once). False for a process that list doesn't have yet; a fresh read is then started.
    /// </summary>
    public static bool TryKnownProcessName(int processId, out string? name)
    {
        // A known process keeps its name (names never change); an old list is read again in the background, since a
        // process id can be reused once its process exits.
        var known = Volatile.Read(ref _processes);
        var found = known.TryGetValue(processId, out name);
        if (!found || IsOlderThan(ref _processesReadAtTicks, _processesTrustedFor))
        {
            RefreshProcessesInBackground(processId);
        }

        return found;
    }

    private static void RefreshGames()
    {
        var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var key = Registry.CurrentUser.OpenSubKey(GAMES_KEY))
        {
            foreach (var name in key?.GetSubKeyNames() ?? [])
            {
                using var game = key!.OpenSubKey(name);
                // Game Bar never forgets a game: only the ones still installed count.
                if (game?.GetValue(GAME_PATH_VALUE) is string path && path.Length > 0 && File.Exists(path))
                {
                    games.Add(path);
                }
            }
        }

        Volatile.Write(ref _games, games);
        Interlocked.Exchange(ref _gamesReadAtTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>Reads Windows' process list, unless a read that already has <paramref name="wanted"/> just finished.</summary>
    private static Dictionary<int, string> ReadProcesses(int wanted)
    {
        lock (_processesLock)
        {
            // Another thread may have read it while this one waited for the lock.
            var known = Volatile.Read(ref _processes);
            if (wanted > 0 && known.ContainsKey(wanted) && !IsOlderThan(ref _processesReadAtTicks, _processesTrustedFor))
            {
                return known;
            }

            // One system query: no process is opened or asked anything.
            var processes = new Dictionary<int, string>();
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    processes[process.Id] = process.ProcessName;
                }
            }

            Volatile.Write(ref _processes, processes);
            Interlocked.Exchange(ref _processesReadAtTicks, DateTime.UtcNow.Ticks);
            return processes;
        }
    }

    private static bool IsOlderThan(ref long readAtTicks, TimeSpan age) =>
        DateTime.UtcNow.Ticks - Interlocked.Read(ref readAtTicks) >= age.Ticks;

    private static void RefreshGamesInBackground()
    {
        if (Interlocked.Exchange(ref _gamesRefreshing, 1) == 0)
        {
            Task.Run(() => RunRefresh(RefreshGames, "games")).ContinueWith(_ => Volatile.Write(ref _gamesRefreshing, 0), TaskScheduler.Default);
        }
    }

    private static void RefreshProcessesInBackground(int wanted)
    {
        if (Interlocked.Exchange(ref _processesRefreshing, 1) == 0)
        {
            Task.Run(() => RunRefresh(() => ReadProcesses(wanted), "processes")).ContinueWith(_ => Volatile.Write(ref _processesRefreshing, 0), TaskScheduler.Default);
        }
    }

    private static void RunRefresh(Action refresh, string what)
    {
        try
        {
            refresh();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Could not read the {what} for the ignore list: {ex.Message}");
        }
    }

    private static bool IsClass(nint window, string className)
    {
        var name = new char[CLASS_NAME_CAPACITY];
        var length = GetClassName(window, name, name.Length);
        return length == className.Length && new string(name, 0, length) == className;
    }

    /// <summary>
    /// The full path of a window's program. This opens the process to ask, so it's only for apps that aren't ignored
    /// (Settings' list of open apps); never for telling whether an app is.
    /// </summary>
    public static string? ExePath(nint window)
    {
        if (window == 0 || GetWindowThreadProcessId(window, out var processId) == 0)
        {
            return null;
        }

        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process == 0)
        {
            return null;
        }

        try
        {
            var path = new StringBuilder(MAX_PATH_CHARS);
            var length = path.Capacity;
            return QueryFullProcessImageName(process, 0, path, ref length) ? path.ToString(0, length) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(nint process, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, [Out] char[] className, int maxCount);
}
