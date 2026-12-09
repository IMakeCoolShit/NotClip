using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;

namespace NotClip.Platform;

/// <summary>
/// Which app's window is where on an X11 desktop, told by the window's _NET_WM_PID: the app itself is never asked.
/// Every call takes a display opened by the caller and used on one thread at a time.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class X11Windows
{
    private const string LIB_X11 = "libX11.so.6";
    private const string LIB_XEXT = "libXext.so.6";
    private const int SHAPE_BOUNDING = 0;
    private const int SHAPE_INPUT = 2;
    private const int SHAPE_SET = 0;
    private const int UNSORTED = 0;
    private const string NET_WM_PID_ATOM = "_NET_WM_PID";
    private const string NET_ACTIVE_WINDOW_ATOM = "_NET_ACTIVE_WINDOW";
    private const nint XA_CARDINAL = 6;
    private const nint XA_WINDOW = 33;
    private const int SUCCESS = 0;
    private const int IS_VIEWABLE = 2;
    private const int MAX_CLIENT_DEPTH = 4;
    private const int WINDOW_ATTRIBUTES_SIZE = 256;

    // XWindowAttributes on 64-bit Linux (Xlib.h).
    private const int ATTRIBUTES_X_OFFSET = 0;
    private const int ATTRIBUTES_Y_OFFSET = 4;
    private const int ATTRIBUTES_WIDTH_OFFSET = 8;
    private const int ATTRIBUTES_HEIGHT_OFFSET = 12;
    private const int ATTRIBUTES_MAP_STATE_OFFSET = 92;

    /// <summary>
    /// The process whose window is drawn at a point on the desktop (the topmost one there that isn't NotClip's own, so
    /// its highlight over the text never hides the app), or 0 if none says.
    /// </summary>
    public static int ProcessAt(nint display, PixelPoint point)
    {
        var root = XDefaultRootWindow(display);
        if (XQueryTree(display, root, out _, out _, out var children, out var count) == 0 || children == 0)
        {
            return 0;
        }

        try
        {
            var attributes = Marshal.AllocHGlobal(WINDOW_ATTRIBUTES_SIZE);
            try
            {
                // Children come bottom to top: the topmost window at the point is the last that holds it.
                for (var i = (int)count - 1; i >= 0; i--)
                {
                    var window = Marshal.ReadIntPtr(children, i * IntPtr.Size);
                    if (XGetWindowAttributes(display, window, attributes) == 0
                        || Marshal.ReadInt32(attributes, ATTRIBUTES_MAP_STATE_OFFSET) != IS_VIEWABLE)
                    {
                        continue;
                    }

                    var x = Marshal.ReadInt32(attributes, ATTRIBUTES_X_OFFSET);
                    var y = Marshal.ReadInt32(attributes, ATTRIBUTES_Y_OFFSET);
                    var width = Marshal.ReadInt32(attributes, ATTRIBUTES_WIDTH_OFFSET);
                    var height = Marshal.ReadInt32(attributes, ATTRIBUTES_HEIGHT_OFFSET);
                    if (point.X < x || point.Y < y || point.X >= x + width || point.Y >= y + height)
                    {
                        continue;
                    }

                    var processId = ClientProcess(display, window, 0);
                    if (processId != Environment.ProcessId)
                    {
                        return processId;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(attributes);
            }
        }
        finally
        {
            _ = XFree(children);
        }

        return 0;
    }

    /// <summary>The process whose window is in front (_NET_ACTIVE_WINDOW), or 0.</summary>
    public static int ActiveProcess(nint display)
    {
        var root = XDefaultRootWindow(display);
        var active = ReadLong(display, root, XInternAtom(display, NET_ACTIVE_WINDOW_ATOM, false), XA_WINDOW);
        return active is { } window && window != 0 ? WindowProcess(display, window) : 0;
    }

    /// <summary>
    /// True if NotClip must leave the process alone (an app on the ignore list, a game): told from /proc, never by asking it.
    /// </summary>
    public static bool IsIgnoredProcess(int processId)
    {
        try
        {
            return LinuxGameCheck.Describe(processId) is { } app && IgnoreList.IsIgnoredApp(app.ExePath, app.IsGame);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Checking the ignore list failed: {ex.Message}");
            return true; // Can't tell: keep out rather than risk it.
        }
    }

    /// <summary>Clicks on the window go to whatever is under it: its input area is made empty (the X Shape extension).</summary>
    public static void MakeClickThrough(nint window)
    {
        try
        {
            var display = XOpenDisplay(0);
            if (display == 0)
            {
                return;
            }

            try
            {
                XShapeCombineRectangles(display, window, SHAPE_INPUT, 0, 0, [], 0, SHAPE_SET, UNSORTED);
                _ = XFlush(display);
            }
            finally
            {
                _ = XCloseDisplay(display);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.TraceWarning($"{LIB_XEXT} is missing: NotClip's highlight takes clicks while it fades. Install libxext6 (or libXext) to fix that.");
        }
    }

    /// <summary>
    /// Cuts a window to some rectangles (in the window, physical pixels): only they are drawn. Null draws it all again.
    /// </summary>
    public static void CutTo(nint window, IReadOnlyList<PixelRect>? rectangles)
    {
        try
        {
            var display = XOpenDisplay(0);
            if (display == 0)
            {
                return;
            }

            try
            {
                if (rectangles is null)
                {
                    XShapeCombineMask(display, window, SHAPE_BOUNDING, 0, 0, 0, SHAPE_SET);
                }
                else
                {
                    var packed = new short[rectangles.Count * 4];
                    for (var i = 0; i < rectangles.Count; i++)
                    {
                        var rectangle = rectangles[i];
                        packed[i * 4] = (short)Math.Clamp(rectangle.X, short.MinValue, short.MaxValue);
                        packed[(i * 4) + 1] = (short)Math.Clamp(rectangle.Y, short.MinValue, short.MaxValue);
                        packed[(i * 4) + 2] = (short)Math.Clamp(rectangle.Width, 0, ushort.MaxValue);
                        packed[(i * 4) + 3] = (short)Math.Clamp(rectangle.Height, 0, ushort.MaxValue);
                    }

                    XShapeCombineRectangles(display, window, SHAPE_BOUNDING, 0, 0, packed, rectangles.Count, SHAPE_SET, UNSORTED);
                }

                _ = XFlush(display);
            }
            finally
            {
                _ = XCloseDisplay(display);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.TraceWarning($"{LIB_XEXT} is missing: without a compositor NotClip's highlight darkens the screen. Install libxext6 (or libXext) to fix that.");
        }
    }

    /// <summary>The PID on a window or, for a window manager's frame, on the app's window inside it.</summary>
    private static int ClientProcess(nint display, nint window, int depth)
    {
        var own = WindowProcess(display, window);
        if (own != 0 || depth >= MAX_CLIENT_DEPTH)
        {
            return own;
        }

        if (XQueryTree(display, window, out _, out _, out var children, out var count) == 0 || children == 0)
        {
            return 0;
        }

        try
        {
            for (var i = (int)count - 1; i >= 0; i--)
            {
                var found = ClientProcess(display, Marshal.ReadIntPtr(children, i * IntPtr.Size), depth + 1);
                if (found != 0)
                {
                    return found;
                }
            }
        }
        finally
        {
            _ = XFree(children);
        }

        return 0;
    }

    private static int WindowProcess(nint display, nint window) =>
        ReadLong(display, window, XInternAtom(display, NET_WM_PID_ATOM, false), XA_CARDINAL) is { } pid ? (int)pid : 0;

    private static nint? ReadLong(nint display, nint window, nint property, nint type)
    {
        if (XGetWindowProperty(display, window, property, 0, 1, false, type, out _, out _, out var items, out _, out var data) != SUCCESS || data == 0)
        {
            return null;
        }

        try
        {
            return items > 0 ? Marshal.ReadIntPtr(data) : null;
        }
        finally
        {
            _ = XFree(data);
        }
    }

    [DllImport(LIB_X11)]
    private static extern nint XOpenDisplay(nint displayName);

    [DllImport(LIB_X11)]
    private static extern int XCloseDisplay(nint display);

    [DllImport(LIB_X11)]
    private static extern int XFlush(nint display);

    [DllImport(LIB_XEXT)]
    private static extern void XShapeCombineRectangles(nint display, nint window, int destKind, int xOffset, int yOffset, short[] rectangles, int count, int operation, int ordering);

    [DllImport(LIB_XEXT)]
    private static extern void XShapeCombineMask(nint display, nint window, int destKind, int xOffset, int yOffset, nint pixmap, int operation);

    [DllImport(LIB_X11)]
    private static extern nint XDefaultRootWindow(nint display);

    [DllImport(LIB_X11)]
    private static extern int XQueryTree(nint display, nint window, out nint root, out nint parent, out nint children, out uint count);

    [DllImport(LIB_X11)]
    private static extern int XGetWindowAttributes(nint display, nint window, nint attributes);

    [DllImport(LIB_X11)]
    private static extern nint XInternAtom(nint display, string atomName, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [DllImport(LIB_X11)]
    private static extern int XGetWindowProperty(nint display, nint window, nint property, nint longOffset, nint longLength, [MarshalAs(UnmanagedType.Bool)] bool delete, nint reqType, out nint actualType, out int actualFormat, out nint itemCount, out nint bytesAfter, out nint prop);

    [DllImport(LIB_X11)]
    private static extern int XFree(nint data);
}
