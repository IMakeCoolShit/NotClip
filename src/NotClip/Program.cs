using System.Diagnostics;
using Avalonia;
using NotClip.Core;
using NotClip.Platform;

namespace NotClip;

internal static class Program
{
    private const long MAX_LOG_BYTES = 5 * 1024 * 1024;
    private const string OLD_LOG_SUFFIX = ".old";
    private const string LOCK_FILE_NAME = "notclip.lock";

    [STAThread]
    public static int Main(string[] args)
    {
        Mutex? singleInstance;
        var isFirstInstance = true;
        try
        {
            singleInstance = new Mutex(initiallyOwned: true, AppConstants.SINGLE_INSTANCE_MUTEX_NAME, out isFirstInstance);
        }
        catch (UnauthorizedAccessException)
        {
            ShowRequest.Send();
            return 0; // NotClip is already running as administrator: this one isn't allowed to open its lock, so it's a second copy.
        }
        catch (IOException ex) when (!OperatingSystem.IsWindows())
        {
            // .NET keeps named mutexes under $XDG_RUNTIME_DIR, which can name a folder that isn't there (su, sudo, some
            // containers): never fail to start over it. The per-user lock file below still keeps NotClip to one copy.
            Console.Error.WriteLine($"NotClip: no session lock ({ex.Message}); using the per-user lock only.");
            singleInstance = null;
        }

        using var instanceLock = singleInstance;
        if (!isFirstInstance)
        {
            ShowRequest.Send();
            return 0;
        }

        // On Linux a named mutex only holds within one session (autostart and a terminal can each get one): a lock on
        // a file in the user's runtime folder holds for the whole user.
        using var userLock = OperatingSystem.IsWindows() ? null : TryLockForUser();
        if (!OperatingSystem.IsWindows() && userLock is null)
        {
            ShowRequest.Send();
            return 0;
        }

        AppSettings.MoveLegacySettings();
        ConfigureLogging();
        X11AtomSetup.CreateToolkitAtoms();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>The per-user lock file, held open for as long as NotClip runs; null if another NotClip holds it.</summary>
    private static FileStream? TryLockForUser()
    {
        var folder = ShowRequest.Folder;
        try
        {
            Directory.CreateDirectory(folder);
            return new FileStream(Path.Combine(folder, LOCK_FILE_NAME), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null; // Held: NotClip is already running for this user.
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"NotClip: can't make sure only one copy runs: {ex.Message}");
            return new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
    }

    // Also used by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void ConfigureLogging()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.SettingsDirectory);
            var log = Path.Combine(AppSettings.SettingsDirectory, AppConstants.LOG_FILE_NAME);

            // Started afresh once it's big, keeping the previous one: a tray app runs for months.
            if (File.Exists(log) && new FileInfo(log).Length > MAX_LOG_BYTES)
            {
                File.Move(log, log + OLD_LOG_SUFFIX, overwrite: true);
            }

            Trace.Listeners.Add(new TextWriterTraceListener(new StreamWriter(PrivateFile.Append(log))));
            Trace.AutoFlush = true;

            // A crash still ends the app, but leaves its cause in NotClip's own log rather than only in Windows' event log.
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Trace.TraceError($"Crashed: {e.ExceptionObject}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"NotClip: file logging disabled: {ex.Message}");
        }
    }
}
