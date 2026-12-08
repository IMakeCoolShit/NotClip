using System.Diagnostics;
using System.Text.Json;

namespace NotClip.Core;

internal sealed class AppSettings
{
    private static readonly JsonSerializerOptions _serializerOptions = new() { WriteIndented = true };

    // Picker used to be a third mode; settings saved by v1.1 or earlier may still say so.
    private const int LEGACY_PICKER_MODE_VALUE = 2;
    private const string TEMP_SUFFIX = ".tmp";
    private const string UNREAD_SUFFIX = ".unread";

    /// <summary>The file exists but couldn't be read, and no copy of it could be kept: don't save over it.</summary>
    private bool _saveBlocked;

    public ClipboardMode Mode { get; set; } = ClipboardMode.Normal;

    public ClipboardRetention Retention { get; set; } = ClipboardRetention.UntilExit;

    /// <summary>When on, holding Ctrl+V opens the picker; a quick tap still follows <see cref="Mode"/>.</summary>
    public bool PickerEnabled { get; set; }

    public DockPosition Dock { get; set; } = DockPosition.Center;

    /// <summary>Tools → Color picker: recently picked colours as #RRGGBB, newest first.</summary>
    public List<string> RecentColors { get; set; } = [];

    /// <summary>
    /// Settings → Select Arabic left to right, for copying text from the screen (hold Ctrl): NotClip highlights a drag
    /// left to right itself, Arabic included, where the app shares its text. Off, the app selects the way it normally
    /// does and NotClip puts its copy right. Copying from the screen and fixing copied Arabic are always on.
    /// </summary>
    public bool ScreenTextLeftToRight { get; set; } = true;

    /// <summary>Settings → Ignore list: programs (full paths) added by hand, left alone like games.</summary>
    public List<string> IgnoredApps { get; set; } = [];

    /// <summary>Settings → Ignore list: apps switched off there (games, or apps added), which NotClip works in after all.</summary>
    public List<string> AllowedGames { get; set; } = [];

    /// <summary>
    /// %APPDATA% on Windows, $XDG_CONFIG_HOME or ~/.config on Linux. Not verified: on Linux an unverified lookup of a
    /// folder that doesn't exist yet (a new account) gives "", which would put NotClip's files wherever it was started.
    /// </summary>
    private static string ConfigRoot => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);

    public static string SettingsDirectory =>
        Path.Combine(ConfigRoot, AppConstants.APP_NAME);

    /// <summary>Where pictures paired from two image bookmarks are kept.</summary>
    public static string PairedImagesDirectory => Path.Combine(SettingsDirectory, AppConstants.PAIRED_IMAGES_FOLDER_NAME);

    /// <summary>Where ClipaRoo kept them: bookmarks made then still point there.</summary>
    public static string LegacyPairedImagesDirectory => Path.Combine(LegacySettingsDirectory, AppConstants.PAIRED_IMAGES_FOLDER_NAME);

    private static string LegacySettingsDirectory =>
        Path.Combine(ConfigRoot, AppConstants.LEGACY_APP_NAME);

    /// <summary>
    /// The app used to be called ClipaRoo: moves its settings folder (settings, bookmarks, paired pictures) to the
    /// NotClip one so nothing is lost. Runs before logging starts, so problems go to stderr.
    /// </summary>
    /// <remarks>
    /// When the folder can't be moved in one go (ClipaRoo is still running and holds its log open), or a NotClip folder
    /// already exists, whatever NotClip is still missing is copied across instead, and that is retried on every start
    /// until it succeeds. The ClipaRoo folder is left alone in that case.
    /// </remarks>
    public static void MoveLegacySettings()
    {
        if (!Directory.Exists(LegacySettingsDirectory))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(SettingsDirectory))
            {
                Directory.Move(LegacySettingsDirectory, SettingsDirectory);
                var legacyLog = Path.Combine(SettingsDirectory, AppConstants.LEGACY_LOG_FILE_NAME);
                var log = Path.Combine(SettingsDirectory, AppConstants.LOG_FILE_NAME);
                if (File.Exists(legacyLog) && !File.Exists(log))
                {
                    File.Move(legacyLog, log);
                }

                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{AppConstants.APP_NAME}: could not move the old {AppConstants.LEGACY_APP_NAME} settings, copying them instead: {ex.Message}");
        }

        CopyMissingLegacyFiles();
    }

    /// <summary>Copies the old settings and bookmarks (with their paired pictures) into the NotClip folder where it has none.</summary>
    private static void CopyMissingLegacyFiles()
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            CopyIfMissing(AppConstants.SETTINGS_FILE_NAME);
            CopyIfMissing(AppConstants.BOOKMARKS_FILE_NAME);

            // On every start, whatever happened to the bookmarks file: a picture that failed to copy once still comes.
            if (Directory.Exists(LegacyPairedImagesDirectory))
            {
                Directory.CreateDirectory(PairedImagesDirectory);
                foreach (var file in Directory.EnumerateFiles(LegacyPairedImagesDirectory))
                {
                    var target = Path.Combine(PairedImagesDirectory, Path.GetFileName(file));
                    if (!File.Exists(target))
                    {
                        File.Copy(file, target);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{AppConstants.APP_NAME}: could not copy the old {AppConstants.LEGACY_APP_NAME} settings: {ex.Message}");
        }
    }

    private static bool CopyIfMissing(string fileName)
    {
        var source = Path.Combine(LegacySettingsDirectory, fileName);
        var target = Path.Combine(SettingsDirectory, fileName);
        if (!File.Exists(source) || File.Exists(target))
        {
            return false;
        }

        File.Copy(source, target);
        return true;
    }

    private static string SettingsPath => Path.Combine(SettingsDirectory, AppConstants.SETTINGS_FILE_NAME);

    public static AppSettings Load()
    {
        try
        {
            string json;
            try
            {
                json = File.ReadAllText(SettingsPath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new AppSettings(); // First run. A locked or offline file is not "no settings": see below.
            }

            var settings = JsonSerializer.Deserialize<AppSettings>(json, _serializerOptions);
            if (settings is null)
            {
                return new AppSettings();
            }

            // A hand-edited or damaged file can hold nulls where the app expects lists.
            settings.RecentColors = settings.RecentColors?.Where(color => !string.IsNullOrWhiteSpace(color)).ToList() ?? [];
            settings.IgnoredApps = settings.IgnoredApps?.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            settings.AllowedGames = settings.AllowedGames?.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

            if (!Enum.IsDefined(settings.Retention))
            {
                settings.Retention = ClipboardRetention.UntilExit;
            }

            if (!Enum.IsDefined(settings.Dock))
            {
                settings.Dock = DockPosition.Center;
            }

            if ((int)settings.Mode == LEGACY_PICKER_MODE_VALUE)
            {
                settings.Mode = ClipboardMode.Normal;
                settings.PickerEnabled = true;
            }
            else if (!Enum.IsDefined(settings.Mode))
            {
                settings.Mode = ClipboardMode.Normal;
            }

            return settings;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Defaults for now, but keep the file: the first save would otherwise replace the ignore list, colours and
            // everything else with them. With no copy kept, nothing is saved over it this session.
            Trace.TraceWarning($"Could not load settings, using defaults: {ex.Message}");
            return new AppSettings { _saveBlocked = !TryKeepUnreadFile() };
        }
    }

    private static bool TryKeepUnreadFile()
    {
        try
        {
            File.Copy(SettingsPath, $"{SettingsPath}{UNREAD_SUFFIX}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}", overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError($"Could not keep a copy of the unreadable settings file: {ex.Message}");
            return false;
        }
    }

    public void Save()
    {
        if (_saveBlocked)
        {
            Trace.TraceWarning("Not saving settings: the file could not be read at startup and no copy of it could be kept.");
            return;
        }

        try
        {
            // Written beside it, then swapped in: a crash or power cut mid-save can't leave an empty settings file.
            Directory.CreateDirectory(SettingsDirectory);
            var temp = SettingsPath + TEMP_SUFFIX;
            using (var stream = PrivateFile.Create(temp))
            {
                JsonSerializer.Serialize(stream, this, _serializerOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, SettingsPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Could not save settings: {ex.Message}");
        }
    }
}
