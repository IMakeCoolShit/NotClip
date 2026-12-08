using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;

namespace NotClip.Platform;

/// <summary>Reads the X11 root window (every monitor) as 32-bit BGRA.</summary>
[SupportedOSPlatform("linux")]
internal sealed class X11ScreenCapture : IScreenCapture
{
    private const string LIB_X11 = "libX11.so.6";
    private const int Z_PIXMAP = 2;
    private const ulong ALL_PLANES = ulong.MaxValue;
    private const int SUPPORTED_BITS_PER_PIXEL = 32;
    private const int BYTES_PER_PIXEL = 4;

    // XImage field offsets on 64-bit Linux (Xlib.h).
    private const int DATA_OFFSET = 16;
    private const int BYTES_PER_LINE_OFFSET = 44;
    private const int BITS_PER_PIXEL_OFFSET = 48;
    private const int DESTROY_IMAGE_OFFSET = 96;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DestroyImage(nint image);

    public ScreenImage? Capture()
    {
        var display = XOpenDisplay(0);
        if (display == 0)
        {
            Trace.TraceWarning("Screen capture: could not open the X display.");
            return null;
        }

        try
        {
            var root = XDefaultRootWindow(display);
            if (XGetWindowAttributes(display, root, out var attributes) == 0)
            {
                return null;
            }

            var image = XGetImage(display, root, 0, 0, (uint)attributes.Width, (uint)attributes.Height, ALL_PLANES, Z_PIXMAP);
            if (image == 0)
            {
                return null;
            }

            try
            {
                if (Marshal.ReadInt32(image, BITS_PER_PIXEL_OFFSET) != SUPPORTED_BITS_PER_PIXEL)
                {
                    Trace.TraceWarning("Screen capture: only 24/32-bit X displays are supported.");
                    return null;
                }

                var sourceStride = Marshal.ReadInt32(image, BYTES_PER_LINE_OFFSET);
                var data = Marshal.ReadIntPtr(image, DATA_OFFSET);
                var stride = attributes.Width * BYTES_PER_PIXEL;
                var pixels = new byte[stride * attributes.Height];
                for (var row = 0; row < attributes.Height; row++)
                {
                    Marshal.Copy(data + (row * sourceStride), pixels, row * stride, stride);
                }

                return new ScreenImage(pixels, stride, new PixelRect(0, 0, attributes.Width, attributes.Height));
            }
            finally
            {
                // XDestroyImage is a macro over the image's own destroy function.
                Marshal.GetDelegateForFunctionPointer<DestroyImage>(Marshal.ReadIntPtr(image, DESTROY_IMAGE_OFFSET))(image);
            }
        }
        finally
        {
            _ = XCloseDisplay(display);
        }
    }

    [DllImport(LIB_X11)]
    private static extern nint XOpenDisplay(nint name);

    [DllImport(LIB_X11)]
    private static extern int XCloseDisplay(nint display);

    [DllImport(LIB_X11)]
    private static extern nint XDefaultRootWindow(nint display);

    [DllImport(LIB_X11)]
    private static extern int XGetWindowAttributes(nint display, nint window, out XWindowAttributes attributes);

    [DllImport(LIB_X11)]
    private static extern nint XGetImage(nint display, nint drawable, int x, int y, uint width, uint height, ulong planeMask, int format);

    // Only the leading fields are read; the rest pads the struct to its real size.
    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowAttributes
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int BorderWidth;
        public int Depth;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] Rest;
    }
}
