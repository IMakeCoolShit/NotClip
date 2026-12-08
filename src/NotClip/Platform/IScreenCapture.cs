using System.Diagnostics;
using Avalonia;
using Avalonia.Media;

namespace NotClip.Platform;

/// <summary>
/// A snapshot of every monitor at once, as 32-bit BGRA pixels.
/// <see cref="Bounds"/> is in desktop pixels, so <c>Bounds.X/Y</c> can be negative with monitors left of/above the primary.
/// </summary>
internal sealed record ScreenImage(byte[] Pixels, int Stride, PixelRect Bounds)
{
    private const int BYTES_PER_PIXEL = 4;

    /// <summary>The colour at a desktop pixel, or null outside the capture.</summary>
    public Color? ColorAt(PixelPoint desktopPoint)
    {
        var x = desktopPoint.X - Bounds.X;
        var y = desktopPoint.Y - Bounds.Y;
        if (x < 0 || y < 0 || x >= Bounds.Width || y >= Bounds.Height)
        {
            return null;
        }

        var i = (y * Stride) + (x * BYTES_PER_PIXEL);
        return Color.FromRgb(Pixels[i + 2], Pixels[i + 1], Pixels[i]);
    }
}

/// <summary>Grabs what's on screen, for the colour picker.</summary>
internal interface IScreenCapture
{
    /// <summary>Null when the screen can't be read (e.g. a Wayland session).</summary>
    public ScreenImage? Capture();
}

internal static class ScreenCaptures
{
    private const string DISPLAY_VARIABLE = "DISPLAY";
    private const string SESSION_TYPE_VARIABLE = "XDG_SESSION_TYPE";
    private const string WAYLAND_SESSION_TYPE = "wayland";

    /// <summary>Why the screen can't be read here, or null when it can.</summary>
    public static string? UnavailableReason { get; private set; }

    public static IScreenCapture Create()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsScreenCapture();
        }

        if (OperatingSystem.IsLinux()
            && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DISPLAY_VARIABLE))
            && !string.Equals(Environment.GetEnvironmentVariable(SESSION_TYPE_VARIABLE), WAYLAND_SESSION_TYPE, StringComparison.OrdinalIgnoreCase))
        {
            return CreateX11();
        }

        UnavailableReason = "Reading the screen needs Windows or an X11 session (Wayland blocks it).";
        Trace.TraceWarning(UnavailableReason);
        return new NullScreenCapture();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static IScreenCapture CreateX11() => new X11ScreenCapture();

    private sealed class NullScreenCapture : IScreenCapture
    {
        public ScreenImage? Capture() => null;
    }
}
