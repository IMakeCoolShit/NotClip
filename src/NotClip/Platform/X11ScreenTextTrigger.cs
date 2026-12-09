using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using NotClip.Core;

namespace NotClip.Platform;

/// <summary>
/// Watches for Ctrl held on its own on an X11 desktop (XWayland apps included). The keyboard is looked at, never
/// grabbed, so every shortcut keeps working: another key, a click or a button down while Ctrl is held means it's a
/// shortcut, not the gesture. Once the gesture is on, the pointer is grabbed so the app underneath doesn't get
/// NotClip's clicks, and let go as soon as it's over. All Xlib calls on <see cref="_display"/> happen on one thread.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class X11ScreenTextTrigger(Func<bool> isEnabled) : IScreenTextTrigger
{
    private const string LIB_X11 = "libX11.so.6";
    private const nint XK_CONTROL_L = 0xffe3;
    private const nint XK_CONTROL_R = 0xffe4;
    private const int KEYMAP_BYTES = 32;
    private const int X_EVENT_BUFFER_SIZE = 192;
    private const int BUTTON_PRESS = 4;
    private const int BUTTON_RELEASE = 5;
    private const int MOTION_NOTIFY = 6;
    private const uint BUTTON_PRESS_MASK = 1 << 2;
    private const uint BUTTON_RELEASE_MASK = 1 << 3;
    private const uint POINTER_MOTION_MASK = 1 << 6;
    private const uint ANY_BUTTON_MASK = (1 << 8) | (1 << 9) | (1 << 10);
    private const int GRAB_MODE_ASYNC = 1;
    private const int GRAB_SUCCESS = 0;
    private const nint CURRENT_TIME = 0;
    private const uint LEFT_BUTTON = 1;
    private const uint RIGHT_BUTTON = 3;
    private const int THREAD_JOIN_TIMEOUT_MS = 2000;

    /// <summary>How often the keys are looked at: often enough to see a key pressed with Ctrl, however briefly.</summary>
    private const int POLL_MS = 8;

    // XButtonEvent and XMotionEvent on 64-bit Linux (Xlib.h).
    private const int EVENT_X_ROOT_OFFSET = 72;
    private const int EVENT_Y_ROOT_OFFSET = 76;
    private const int EVENT_BUTTON_OFFSET = 84;

    private readonly Func<bool> _isEnabled = isEnabled;
    private readonly ManualResetEventSlim _ready = new();
    private Thread? _thread;
    private volatile bool _stopping;

    // X-thread state.
    private nint _display;
    private nint _root;
    private byte[] _ctrlKeycodes = [];
    private bool _ctrlDown;
    private bool _otherInput;
    private long _ctrlDownAt;
    private int _swallowedAtCtrlDown;
    private bool _active;
    private bool _dragging;
    private bool _grabbed;

    public event EventHandler<ScreenPointEventArgs>? Activated;

    public event EventHandler? Deactivated;

    public event EventHandler<ScreenPointEventArgs>? Pressed;

    public event EventHandler<ScreenPointEventArgs>? Moved;

    public event EventHandler<ScreenPointEventArgs>? Hovered;

    public event EventHandler<ScreenPointEventArgs>? Released;

    public bool IsSupported => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));

    /// <summary>On X11 NotClip always selects: a drag is never handed to the app.</summary>
    public bool LetAppSelect { get; set; }

    public void Start()
    {
        if (_thread is not null || !IsSupported)
        {
            return;
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "NotClip.ScreenTextX11" };
        _thread.Start();
        _ready.Wait();
    }

    public void Dispose()
    {
        if (_thread is null)
        {
            return;
        }

        _stopping = true;
        if (_thread.Join(THREAD_JOIN_TIMEOUT_MS))
        {
            _ready.Dispose();
        }

        _thread = null;
    }

    private void Run()
    {
        try
        {
            _display = XOpenDisplay(0);
            if (_display == 0)
            {
                Trace.TraceWarning("Hold-Ctrl screen text: could not open the X display.");
                return;
            }

            _root = XDefaultRootWindow(_display);
            _ctrlKeycodes = [.. new[] { XKeysymToKeycode(_display, XK_CONTROL_L), XKeysymToKeycode(_display, XK_CONTROL_R) }.Where(code => code != 0)];
            _ready.Set();
            Loop();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Hold-Ctrl screen text stopped: {ex}");
        }
        finally
        {
            _ready.Set();
            if (_display != 0)
            {
                Ungrab();
                _ = XCloseDisplay(_display);
                _display = 0;
            }
        }
    }

    private void Loop()
    {
        var keys = new byte[KEYMAP_BYTES];
        var xEvent = Marshal.AllocHGlobal(X_EVENT_BUFFER_SIZE);
        try
        {
            while (!_stopping)
            {
                while (XPending(_display) > 0)
                {
                    _ = XNextEvent(_display, xEvent);
                    OnPointerEvent(xEvent);
                }

                _ = XQueryKeymap(_display, keys);
                XQueryPointer(_display, _root, out _, out _, out var x, out var y, out _, out _, out var mask);
                OnKeys(keys, (mask & ANY_BUTTON_MASK) != 0, new PixelPoint(x, y));
                Thread.Sleep(POLL_MS);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(xEvent);
        }
    }

    private void OnKeys(byte[] keys, bool buttonDown, PixelPoint pointer)
    {
        EndIfShortcutTaken();
        var ctrl = _ctrlKeycodes.Any(code => IsDown(keys, code));
        var other = false;
        for (var code = 0; code < KEYMAP_BYTES * 8 && !other; code++)
        {
            other = IsDown(keys, code) && !_ctrlKeycodes.Contains((byte)code);
        }

        if (!ctrl)
        {
            if (_ctrlDown)
            {
                _ctrlDown = false;
                Deactivate();
            }

            return;
        }

        if (!_ctrlDown)
        {
            _ctrlDown = true;
            _otherInput = other || buttonDown;
            _ctrlDownAt = Environment.TickCount64;
            _swallowedAtCtrlDown = SwallowedKeys.Count;
            return;
        }

        if (other)
        {
            // Ctrl+something (Esc included): a shortcut, not the gesture.
            _otherInput = true;
            Deactivate();
            return;
        }

        if (buttonDown && !_active)
        {
            _otherInput = true; // Ctrl+click: a shortcut.
            return;
        }

        if (!_active && !_otherInput && Environment.TickCount64 - _ctrlDownAt >= AppConstants.SCREEN_TEXT_HOLD_MS)
        {
            _otherInput = true; // Once per hold, whether it turns on or not.
            TryActivate(pointer);
        }
    }

    private void TryActivate(PixelPoint pointer)
    {
        // NotClip's own windows (the paste picker) keep their keys and clicks; never while a game runs or an ignored app
        // is in front (anti-cheat could take NotClip for a cheat).
        if (SwallowedKeys.Count != _swallowedAtCtrlDown || !_isEnabled() || IgnoreList.MustStandDown()
            || X11Windows.ActiveProcess(_display) == Environment.ProcessId)
        {
            return;
        }

        // The app underneath must not get NotClip's clicks: the pointer is NotClip's while the gesture is on. Something
        // else holding it (an open menu) means it can't be.
        var mask = BUTTON_PRESS_MASK | BUTTON_RELEASE_MASK | POINTER_MOTION_MASK;
        if (XGrabPointer(_display, _root, false, mask, GRAB_MODE_ASYNC, GRAB_MODE_ASYNC, 0, 0, CURRENT_TIME) != GRAB_SUCCESS)
        {
            Trace.TraceInformation("Hold-Ctrl: the pointer is held by another app, so the gesture stays off.");
            return;
        }

        _ = XFlush(_display);
        _grabbed = true;
        _active = true;
        Trace.TraceInformation($"{DateTime.Now:HH:mm:ss.fff} Hold-Ctrl: on.");
        Raise(() => Activated?.Invoke(this, new ScreenPointEventArgs(pointer)));
    }

    private void OnPointerEvent(nint xEvent)
    {
        var type = Marshal.ReadInt32(xEvent);
        if (type is not (BUTTON_PRESS or BUTTON_RELEASE or MOTION_NOTIFY))
        {
            return;
        }

        var point = new PixelPoint(Marshal.ReadInt32(xEvent, EVENT_X_ROOT_OFFSET), Marshal.ReadInt32(xEvent, EVENT_Y_ROOT_OFFSET));
        var button = (uint)Marshal.ReadInt32(xEvent, EVENT_BUTTON_OFFSET);
        switch (type)
        {
            case MOTION_NOTIFY when _dragging:
                Raise(() => Moved?.Invoke(this, new ScreenPointEventArgs(point)));
                break;

            case MOTION_NOTIFY when _active:
                Raise(() => Hovered?.Invoke(this, new ScreenPointEventArgs(point)));
                break;

            case BUTTON_PRESS when button == LEFT_BUTTON && _active && !_dragging:
                _dragging = true;
                Raise(() => Pressed?.Invoke(this, new ScreenPointEventArgs(point)));
                break;

            case BUTTON_RELEASE when button == LEFT_BUTTON && _dragging:
                _dragging = false;
                Raise(() => Released?.Invoke(this, new ScreenPointEventArgs(point)));
                if (!_active)
                {
                    Ungrab();
                }

                break;

            case BUTTON_PRESS when button == RIGHT_BUTTON && _active:
                Deactivate();
                break;
        }
    }

    /// <summary>A Ctrl+V NotClip took over is a shortcut too: the gesture ends, or it would keep the paste picker's clicks.</summary>
    private void EndIfShortcutTaken()
    {
        if (_ctrlDown && SwallowedKeys.Count != _swallowedAtCtrlDown)
        {
            _otherInput = true;
            Deactivate();
        }
    }

    /// <summary>The gesture is over; a drag in progress keeps the pointer until its button is let go.</summary>
    private void Deactivate()
    {
        if (!_dragging)
        {
            Ungrab();
        }

        if (!_active)
        {
            return;
        }

        _active = false;
        Raise(() => Deactivated?.Invoke(this, EventArgs.Empty));
    }

    private void Ungrab()
    {
        if (!_grabbed)
        {
            return;
        }

        _grabbed = false;
        _ = XUngrabPointer(_display, CURRENT_TIME);
        _ = XFlush(_display);
    }

    private static bool IsDown(byte[] keys, int keycode) => (keys[keycode / 8] & (1 << (keycode % 8))) != 0;

    private static void Raise(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Hold-Ctrl handler failed: {ex}");
        }
    }

    [DllImport(LIB_X11)]
    private static extern nint XOpenDisplay(nint displayName);

    [DllImport(LIB_X11)]
    private static extern int XCloseDisplay(nint display);

    [DllImport(LIB_X11)]
    private static extern nint XDefaultRootWindow(nint display);

    [DllImport(LIB_X11)]
    private static extern byte XKeysymToKeycode(nint display, nint keysym);

    [DllImport(LIB_X11)]
    private static extern int XQueryKeymap(nint display, [Out] byte[] keys);

    [DllImport(LIB_X11)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool XQueryPointer(nint display, nint window, out nint rootReturn, out nint childReturn, out int rootX, out int rootY, out int winX, out int winY, out uint mask);

    [DllImport(LIB_X11)]
    private static extern int XGrabPointer(nint display, nint grabWindow, [MarshalAs(UnmanagedType.Bool)] bool ownerEvents, uint eventMask, int pointerMode, int keyboardMode, nint confineTo, nint cursor, nint time);

    [DllImport(LIB_X11)]
    private static extern int XUngrabPointer(nint display, nint time);

    [DllImport(LIB_X11)]
    private static extern int XPending(nint display);

    [DllImport(LIB_X11)]
    private static extern int XNextEvent(nint display, nint eventReturn);

    [DllImport(LIB_X11)]
    private static extern int XFlush(nint display);
}
