using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;

namespace NotClip.Platform;

/// <summary>A Linux process's program, and whether it's a game.</summary>
internal sealed record LinuxApp(string ExePath, bool IsGame);

/// <summary>
/// What Linux tells about a program, for the ignore list (<see cref="IgnoreList"/>): which program a process runs (a
/// Windows game under Wine or Proton by its .exe, not the shared Wine loader) and whether it's a game, meaning Steam
/// started it (Steam marks its games' processes) or it lives in a Steam library. Games seen are remembered for the
/// session, so Settings can list them.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxGameCheck
{
    private const string STEAM_LIBRARY_PART = "/steamapps/common/";
    private const string WINDOWS_EXE_EXTENSION = ".exe";
    private const string NO_STEAM_GAME = "0";
    private static readonly string[] _steamGameVariables = ["SteamGameId=", "SteamAppId="];
    private static readonly Lock _seenLock = new();
    private static readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<int, LinuxApp?> _described = new();
    private const int MAX_DESCRIBED = 512;

    /// <summary>
    /// What process <paramref name="processId"/> runs and whether it's a game, read once per process (its files under
    /// /proc are read a single time, never again while it runs); null if it can't be told.
    /// </summary>
    public static LinuxApp? Describe(int processId)
    {
        if (_described.TryGetValue(processId, out var known))
        {
            return known;
        }

        if (_described.Count > MAX_DESCRIBED)
        {
            _described.Clear(); // Processes come and go: start over rather than keep the dead ones.
        }

        var app = ExePath(processId) is { } exePath ? new LinuxApp(exePath, IsGame(processId, exePath)) : null;
        _described[processId] = app;
        return app;
    }

    /// <summary>The games seen running this session.</summary>
    public static IReadOnlySet<string> Games()
    {
        lock (_seenLock)
        {
            return new HashSet<string>(_seen, StringComparer.Ordinal);
        }
    }

    /// <summary>The program process <paramref name="processId"/> runs, or null if it can't be told.</summary>
    public static string? ExePath(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        var windowsExe = Arguments(processId).FirstOrDefault(argument => argument.EndsWith(WINDOWS_EXE_EXTENSION, StringComparison.OrdinalIgnoreCase));
        if (windowsExe is not null)
        {
            return windowsExe;
        }

        try
        {
            return new FileInfo($"/proc/{processId}/exe").ResolveLinkTarget(false)?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>True if process <paramref name="processId"/>, running <paramref name="exePath"/>, is a game.</summary>
    public static bool IsGame(int processId, string exePath)
    {
        var game = exePath.Replace('\\', '/').Contains(STEAM_LIBRARY_PART, StringComparison.OrdinalIgnoreCase)
            || Environment(processId).Any(variable => _steamGameVariables.Any(name =>
                variable.StartsWith(name, StringComparison.Ordinal) && variable.Length > name.Length && variable[name.Length..] != NO_STEAM_GAME));
        if (game)
        {
            lock (_seenLock)
            {
                _seen.Add(exePath);
            }
        }

        return game;
    }

    private static string[] Arguments(int processId) => ReadNullSeparated($"/proc/{processId}/cmdline");

    private static string[] Environment(int processId) => ReadNullSeparated($"/proc/{processId}/environ");

    private static string[] ReadNullSeparated(string path)
    {
        try
        {
            return Encoding.UTF8.GetString(File.ReadAllBytes(path)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return []; // Gone, or another user's process: nothing to tell.
        }
    }
}
