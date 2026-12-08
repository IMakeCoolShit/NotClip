namespace NotClip.Core;

/// <summary>What a bookmark folder is for; the user can switch it from the folder's right-click menu.</summary>
internal enum BookmarkFolderKind
{
    /// <summary>Anything: text, links, pictures, files.</summary>
    General = 0,

    /// <summary>Colours: shown as swatches, filled with the eyedropper or by pasting colour codes.</summary>
    ColorPalette = 1,

    /// <summary>Time zones: each shows the time there now (or at a time you set), and pastes it as text.</summary>
    TimeZones = 2,
}

internal static class BookmarkFolderKindExtensions
{
    public static string ToLabel(this BookmarkFolderKind kind) => kind switch
    {
        BookmarkFolderKind.ColorPalette => "Colour palette",
        BookmarkFolderKind.TimeZones => "Time zones",
        _ => "General",
    };
}
