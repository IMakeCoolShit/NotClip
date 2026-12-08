using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;

namespace NotClip.Platform;

/// <summary>Copies the whole virtual desktop (all monitors) with GDI. Windows that opt out of capture stay hidden.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsScreenCapture : IScreenCapture
{
    private const int SM_X_VIRTUAL_SCREEN = 76;
    private const int SM_Y_VIRTUAL_SCREEN = 77;
    private const int SM_CX_VIRTUAL_SCREEN = 78;
    private const int SM_CY_VIRTUAL_SCREEN = 79;
    private const uint SRC_COPY = 0x00CC0020;
    private const uint CAPTURE_BLT = 0x40000000; // Include layered windows.
    private const int BYTES_PER_PIXEL = 4;
    private const int BITMAP_INFO_HEADER_SIZE = 40;
    private const uint DIB_RGB_COLORS = 0;

    public ScreenImage? Capture()
    {
        var bounds = new PixelRect(
            GetSystemMetrics(SM_X_VIRTUAL_SCREEN),
            GetSystemMetrics(SM_Y_VIRTUAL_SCREEN),
            GetSystemMetrics(SM_CX_VIRTUAL_SCREEN),
            GetSystemMetrics(SM_CY_VIRTUAL_SCREEN));
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return null;
        }

        var screenDc = GetDC(0);
        var memoryDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, bounds.Width, bounds.Height);
        var previous = SelectObject(memoryDc, bitmap);
        try
        {
            if (!BitBlt(memoryDc, 0, 0, bounds.Width, bounds.Height, screenDc, bounds.X, bounds.Y, SRC_COPY | CAPTURE_BLT))
            {
                Trace.TraceWarning($"Screen capture failed (error {Marshal.GetLastWin32Error()}).");
                return null;
            }

            SelectObject(memoryDc, previous); // GetDIBits wants the bitmap deselected.
            var stride = bounds.Width * BYTES_PER_PIXEL;
            var pixels = new byte[stride * bounds.Height];
            var header = new BitmapInfoHeader
            {
                Size = BITMAP_INFO_HEADER_SIZE,
                Width = bounds.Width,
                Height = -bounds.Height, // Negative = top-down rows.
                Planes = 1,
                BitCount = 32,
            };

            return GetDIBits(memoryDc, bitmap, 0, (uint)bounds.Height, pixels, ref header, DIB_RGB_COLORS) == 0
                ? null
                : new ScreenImage(pixels, stride, bounds);
        }
        finally
        {
            SelectObject(memoryDc, previous);
            DeleteDC(memoryDc);
            DeleteObject(bitmap);
            _ = ReleaseDC(0, screenDc);
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint gdiObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfoHeader info, uint usage);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint gdiObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }
}
