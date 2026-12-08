using System.Diagnostics;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace NotClip.Platform;

/// <summary>Picks the key interceptor and clipboard backend for the current OS.</summary>
internal static class PlatformServices
{
    private const string DISPLAY_VARIABLE = "DISPLAY";

    /// <param name="storage">Turns paths back into files when a file list is put on the clipboard (Linux).</param>
    public static (IPasteInterceptor Interceptor, IClipboardBackend Clipboard) Create(IClipboard avaloniaClipboard, IStorageProvider storage)
    {
        if (OperatingSystem.IsWindows())
        {
            return (new WindowsPasteInterceptor(), new WindowsClipboardBackend());
        }

        if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DISPLAY_VARIABLE)))
        {
            return CreateX11(avaloniaClipboard, storage);
        }

        Trace.TraceWarning("Global Ctrl+V interception is not available on this platform; only Normal mode will work.");
        return (new NullPasteInterceptor(), new AvaloniaClipboardBackend(avaloniaClipboard, storage, () => null));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static (IPasteInterceptor Interceptor, IClipboardBackend Clipboard) CreateX11(IClipboard avaloniaClipboard, IStorageProvider storage)
    {
        var x11 = new X11PasteInterceptor();
        return (x11, new AvaloniaClipboardBackend(avaloniaClipboard, storage, () => x11.ClipboardChangeCount, () => x11.ClipboardOwnerIgnored));
    }
}
