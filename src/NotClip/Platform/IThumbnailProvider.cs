using Avalonia.Media.Imaging;

namespace NotClip.Platform;

/// <summary>Thumbnails for picture and video files, the way the OS file manager shows them.</summary>
internal interface IThumbnailProvider : IDisposable
{
    /// <summary>A thumbnail about <paramref name="size"/> pixels across, or null when there is none.</summary>
    public Task<Bitmap?> GetThumbnailAsync(string path, int size);

    /// <summary>
    /// A program's icon about <paramref name="size"/> pixels across, as the desktop shows it, or null when there is none.
    /// <paramref name="appName"/> helps find it where the icon isn't in the program itself (Linux desktop entries).
    /// </summary>
    public Task<Bitmap?> GetAppIconAsync(string exePath, string appName, int size);
}

internal static class ThumbnailProviders
{
    public static IThumbnailProvider Create() =>
        OperatingSystem.IsWindows() ? new WindowsThumbnailProvider() : new FreedesktopThumbnailProvider();
}
