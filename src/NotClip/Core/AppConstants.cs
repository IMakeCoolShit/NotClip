namespace NotClip.Core;

internal static class AppConstants
{
    public const string APP_NAME = "NotClip";

    /// <summary>What NotClip stands for, shown where there's room (window title, tray tooltip).</summary>
    public const string FULL_NAME = "Not another clipboard";
    public const string SINGLE_INSTANCE_MUTEX_NAME = "NotClip.SingleInstance";
    public const string SETTINGS_FILE_NAME = "settings.json";
    public const string LOG_FILE_NAME = "notclip.log";

    /// <summary>The app's name before it became NotClip: its settings folder and log are moved over on first start.</summary>
    public const string LEGACY_APP_NAME = "ClipaRoo";
    public const string LEGACY_LOG_FILE_NAME = "cliparoo.log";
    public const string BOOKMARKS_FILE_NAME = "bookmarks.json";

    /// <summary>Where pictures are saved as files when they are paired with other bookmarks.</summary>
    public const string PAIRED_IMAGES_FOLDER_NAME = "paired-images";
    public const string DEFAULT_BOOKMARK_FOLDER_NAME = "General";
    public const int MAX_BOOKMARK_FOLDERS = 100;
    public const int MAX_FAVORITE_FOLDERS = 10;
    public const int MAX_BOOKMARKS_PER_FOLDER = 1000;
    public const int MAX_FOLDER_NAME_LENGTH = 40;
    public const int MAX_CARD_TITLE_LENGTH = 40;

    /// <summary>How long Ctrl+V must be held before the picker opens (Picker mode).</summary>
    public const int HOLD_THRESHOLD_MS = 350;

    /// <summary>How long Ctrl must be held on its own before copying text from the screen starts.</summary>
    public const int SCREEN_TEXT_HOLD_MS = 500;

    /// <summary>How long to wait for an app to copy text NotClip selected in it (the check on screen-text copies).</summary>
    public const int APP_COPY_TIMEOUT_MS = 1200;

    public const int APP_COPY_POLL_MS = 25;

    /// <summary>How often the clipboard is polled for new copies.</summary>
    public const int CLIPBOARD_POLL_MS = 400;

    /// <summary>Time given to the OS clipboard to settle after NotClip writes to it.</summary>
    public const int CLIPBOARD_SETTLE_MS = 50;

    /// <summary>Time given to the target app to read the clipboard before it can change again.</summary>
    public const int PASTE_SETTLE_MS = 150;

    /// <summary>Time given to the window manager to refocus the target window.</summary>
    public const int FOCUS_SETTLE_MS = 80;

    /// <summary>How often expired clipboard items are removed.</summary>
    public const int RETENTION_CHECK_MS = 1000;

    public const int MAX_HISTORY_ITEMS = 500;

    /// <summary>A single copy bigger than this (all formats, uncompressed) is not kept in history.</summary>
    public const long MAX_SNAPSHOT_BYTES = 128L * 1024 * 1024;

    /// <summary>Most formats kept from one copy (apps sometimes offer dozens of conversions).</summary>
    public const int MAX_FORMATS_PER_SNAPSHOT = 32;

    /// <summary>Compressed memory the whole history may use before the oldest items are dropped.</summary>
    public const long HISTORY_MEMORY_BUDGET_BYTES = 384L * 1024 * 1024;

    /// <summary>Formats smaller than this are stored as-is; compressing them isn't worth it.</summary>
    public const int COMPRESSION_THRESHOLD_BYTES = 4096;

    public const int THUMBNAIL_WIDTH = 160;
    public const int MAX_PICKER_ITEMS = 9;
    public const int PREVIEW_MAX_CHARS = 60;
}
