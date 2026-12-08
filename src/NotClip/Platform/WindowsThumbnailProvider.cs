using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace NotClip.Platform;

/// <summary>
/// Explorer's own thumbnails (IShellItemImageFactory), so pictures and videos look exactly like in File Explorer.
/// Shell thumbnail handlers want an STA thread, so requests run one at a time on a dedicated one.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsThumbnailProvider : IThumbnailProvider
{
    private const int BIGGER_SIZE_OK = 0x1;
    private const int THUMBNAIL_ONLY = 0x8;
    private const int ICON_ONLY = 0x4;
    private const int BYTES_PER_PIXEL = 4;
    private const int BITMAP_INFO_HEADER_SIZE = 40;
    private const int DIB_RGB_COLORS = 0;
    private const double STANDARD_DPI = 96;
    private static readonly Guid _imageFactoryId = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    private readonly BlockingCollection<Action> _work = [];
    private readonly Thread _thread;

    public WindowsThumbnailProvider()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "NotClip thumbnails" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        public int GetImage(NativeSize size, int flags, out nint bitmap);
    }

    public Task<Bitmap?> GetThumbnailAsync(string path, int size) => Queue(path, size, THUMBNAIL_ONLY);

    public Task<Bitmap?> GetAppIconAsync(string exePath, string appName, int size) =>
        File.Exists(exePath) ? Queue(exePath, size, ICON_ONLY) : Task.FromResult<Bitmap?>(null);

    private Task<Bitmap?> Queue(string path, int size, int kind)
    {
        var result = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Job()
        {
            try
            {
                result.SetResult(Extract(path, size, kind));
            }
            catch (Exception ex)
            {
                // Anything escaping here would end the worker thread and take the app down with it: a file without a
                // thumbnail is never worth that.
                Trace.TraceWarning($"No thumbnail for '{path}': {ex.Message}");
                result.TrySetResult(null);
            }
        }

        try
        {
            if (!_work.TryAdd(Job))
            {
                result.SetResult(null);
            }
        }
        catch (InvalidOperationException)
        {
            result.SetResult(null); // Disposed (adding completed) while this was being queued.
        }

        return result.Task;
    }

    public void Dispose() => _work.CompleteAdding();

    private static Bitmap? Extract(string path, int size, int kind)
    {
        var id = _imageFactoryId;
        SHCreateItemFromParsingName(Path.GetFullPath(path), 0, ref id, out var factory); // The shell rejects '/' separators.
        try
        {
            if (factory.GetImage(new NativeSize(size, size), BIGGER_SIZE_OK | kind, out var hbitmap) != 0 || hbitmap == 0)
            {
                return null; // Not a picture or video (or no thumbnail handler): the card shows a file tile instead.
            }

            try
            {
                return ToBitmap(hbitmap);
            }
            finally
            {
                DeleteObject(hbitmap);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>Copies an HBITMAP's pixels (as top-down 32-bit BGRA) into an Avalonia bitmap.</summary>
    private static Bitmap? ToBitmap(nint hbitmap)
    {
        if (GetObject(hbitmap, Marshal.SizeOf<NativeBitmap>(), out var info) == 0 || info.Width <= 0 || info.Height <= 0)
        {
            return null;
        }

        var stride = info.Width * BYTES_PER_PIXEL;
        var pixels = new byte[stride * info.Height];
        var header = new BitmapInfoHeader
        {
            Size = BITMAP_INFO_HEADER_SIZE,
            Width = info.Width,
            Height = -info.Height, // Negative = top-down rows.
            Planes = 1,
            BitCount = 32,
        };

        var dc = CreateCompatibleDC(0);
        try
        {
            if (GetDIBits(dc, hbitmap, 0, (uint)info.Height, pixels, ref header, DIB_RGB_COLORS) == 0)
            {
                return null;
            }
        }
        finally
        {
            DeleteDC(dc);
        }

        // Thumbnails without an alpha channel come back fully transparent: make them opaque.
        var hasAlpha = false;
        for (var i = 3; i < pixels.Length && !hasAlpha; i += BYTES_PER_PIXEL)
        {
            hasAlpha = pixels[i] != 0;
        }

        if (!hasAlpha)
        {
            for (var i = 3; i < pixels.Length; i += BYTES_PER_PIXEL)
            {
                pixels[i] = byte.MaxValue;
            }
        }

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(
                PixelFormat.Bgra8888,
                AlphaFormat.Premul,
                handle.AddrOfPinnedObject(),
                new PixelSize(info.Width, info.Height),
                new Vector(STANDARD_DPI, STANDARD_DPI),
                stride);
        }
        finally
        {
            handle.Free();
        }
    }

    private void Run()
    {
        foreach (var job in _work.GetConsumingEnumerable())
        {
            job();
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path,
        nint bindContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(nint handle, int size, out NativeBitmap bitmap);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfoHeader info, uint usage);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeSize(int Width, int Height);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }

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
