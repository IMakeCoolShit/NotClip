using System.Diagnostics;

namespace NotClip.Core;

/// <summary>
/// Starting NotClip while it already runs brings the running copy's window up: the new copy touches a file the running
/// one watches. Without it a hidden window could only come back from the tray, and some Linux desktops have none.
/// </summary>
internal static class ShowRequest
{
    private const string RUNTIME_DIR_VARIABLE = "XDG_RUNTIME_DIR";
    private const string FILE_NAME = "notclip.show";

    /// <summary>Where the per-user lock and the show request live: the runtime folder on Linux, else the settings folder.</summary>
    public static string Folder =>
        !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(RUNTIME_DIR_VARIABLE) is { Length: > 0 } runtime
            && Directory.Exists(runtime) // It can name a folder that's gone (su, sudo): only the system may make it.
            ? runtime
            : AppSettings.SettingsDirectory;

    /// <summary>Asks the running copy to show itself.</summary>
    public static void Send()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            using var stream = PrivateFile.Create(Path.Combine(Folder, FILE_NAME));
            stream.Write(BitConverter.GetBytes(DateTime.UtcNow.Ticks)); // A change the watcher sees every time.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{AppConstants.APP_NAME} is already running, but could not be asked to show itself: {ex.Message}");
        }
    }

    /// <summary>Calls <paramref name="show"/> (on a background thread) whenever another copy asks. Dispose to stop.</summary>
    public static IDisposable? Watch(Action show)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var watcher = new FileSystemWatcher(Folder, FILE_NAME) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            watcher.Created += (_, _) => show();
            watcher.Changed += (_, _) => show();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            Trace.TraceWarning($"Not watching for another copy asking to show the window: {ex.Message}");
            return null;
        }
    }
}
