using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using NotClip.Core;

namespace NotClip.Platform;

/// <summary>
/// X11 implementation: a passive key grab on Ctrl+V swallows the key, and XTest replays it.
/// All Xlib calls on <see cref="_display"/> happen on the dedicated X thread.
/// Works on X11 sessions and for XWayland apps; native Wayland apps cannot be intercepted.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class X11PasteInterceptor : IPasteInterceptor
{
    private const string LIB_X11 = "libX11.so.6";
    private const string LIB_XTST = "libXtst.so.6";
    private static readonly Lazy<bool> _hasXTest = new(() =>
    {
        if (NativeLibrary.TryLoad(LIB_XTST, out var library))
        {
            NativeLibrary.Free(library);
            return true;
        }

        Trace.TraceWarning($"{LIB_XTST} is missing: NotClip can't send pastes, so Queue mode and the Ctrl+V picker are off. Install libxtst6 (or libXtst) to use them.");
        return false;
    });
    private const string LIB_XFIXES = "libXfixes.so.3";
    private const string LIB_XRES = "libXRes.so.1";
    private const uint XRES_CLIENT_ID_PID_MASK = 2;
    private const int XRES_PID_MAJOR = 1;
    private const int XRES_PID_MINOR = 2;
    private static readonly Lazy<bool> _hasXRes = new(() =>
    {
        if (NativeLibrary.TryLoad(LIB_XRES, out var library))
        {
            NativeLibrary.Free(library);
            return true;
        }

        Trace.TraceWarning($"{LIB_XRES} is missing: apps in a sandbox (Flatpak) are told apart by the PID they report. Install libxres1 (or libXres) to fix that.");
        return false;
    });
    private bool? _serverHasXRes;
    private const string CLIPBOARD_ATOM = "CLIPBOARD";
    private const int X_FIXES_SELECTION_NOTIFY = 0;
    private const nint X_FIXES_SET_SELECTION_OWNER_NOTIFY_MASK = 1;
    private const int KEY_PRESS = 2;
    private const int KEY_RELEASE = 3;
    private const int CLIENT_MESSAGE = 33;
    private const int SUCCESS = 0;
    private const byte BAD_ACCESS = 10;
    private const int X_ERROR_CODE_OFFSET = 32; // XErrorEvent: type, display, resourceid, serial, then error_code (64-bit).
    private const int GRAB_MODE_ASYNC = 1;
    private const int GRAB_MODE_SYNC = 0;
    private const int ASYNC_KEYBOARD = 3;
    private const int REPLAY_KEYBOARD = 2;
    private const nint XA_ATOM = 4;
    private const string NET_WM_STATE_ATOM = "_NET_WM_STATE";
    private const int MAX_WM_STATES = 16;
    private const int MAPPING_NOTIFY = 34;
    private const nint NO_SYMBOL = 0;
    private const int X_FIXES_OWNER_OFFSET = 48; // XFixesSelectionNotifyEvent.owner on 64-bit.
    private const string NET_WM_STATE_FULLSCREEN_ATOM = "_NET_WM_STATE_FULLSCREEN";
    private const int REVERT_TO_PARENT = 2;
    private const int CURRENT_TIME = 0;
    private const int FORMAT_LONG = 32;
    private const int SOURCE_PAGER = 2;
    private const uint CONTROL_MASK = 1 << 2;
    private const uint LOCK_MASK = 1 << 1;
    private const uint NUM_LOCK_MASK = 1 << 4;
    private const nint SUBSTRUCTURE_NOTIFY_MASK = 1 << 19;
    private const nint SUBSTRUCTURE_REDIRECT_MASK = 1 << 20;
    private const nint XA_WINDOW = 33;
    private const nint XK_V = 0x76;
    private const nint XK_CONTROL_L = 0xffe3;
    private const string NET_ACTIVE_WINDOW_ATOM = "_NET_ACTIVE_WINDOW";
    private const string NET_WM_PID_ATOM = "_NET_WM_PID";
    private const nint XA_CARDINAL = 6;
    private const int FOCUS_POLL_MS = 200;
    private const int STAND_DOWN_CHECK_MS = 2000;
    private const int X_EVENT_BUFFER_SIZE = 256;
    private const int KEY_EVENT_KEYCODE_OFFSET = 84;
    private const int KEY_EVENT_TIME_OFFSET = 56;
    private const int CLIENT_MESSAGE_TIMESTAMP_OFFSET = 64; // data.l[1]: when the user asked for the window.
    private const int CLIENT_MESSAGE_WINDOW_OFFSET = 32;
    private const int CLIENT_MESSAGE_TYPE_OFFSET = 40;
    private const int CLIENT_MESSAGE_FORMAT_OFFSET = 48;
    private const int CLIENT_MESSAGE_DATA_OFFSET = 56;
    private const int SEND_EVENT_OFFSET = 16;
    private const int DISPLAY_OFFSET = 24;
    private const int IDLE_POLL_MS = 8;
    private const nint POINTER_ROOT = 1;
    private const int THREAD_JOIN_TIMEOUT_MS = 2000;

    // Grab Ctrl+V with every combination of CapsLock / NumLock so lock keys don't defeat the grab.
    private static readonly uint[] _lockVariants = [0, LOCK_MASK, NUM_LOCK_MASK, LOCK_MASK | NUM_LOCK_MASK];

    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly ManualResetEventSlim _ready = new();
    private Thread? _thread;
    private volatile bool _stopping;
    private volatile bool _interceptEnabled;

    /// <summary>The X thread has ended (no display, or it failed): nothing queued for it will ever run.</summary>
    private volatile bool _dead;

    /// <summary>Pastes waiting on the X thread, so they can be answered "not pasted" if it dies first.</summary>
    private readonly ConcurrentDictionary<TaskCompletionSource<bool>, byte> _pendingPastes = new();

    // X-thread state.
    private nint _display;
    private nint _root;
    private nint _activeWindowAtom;
    private nint _lastPressTime; // X server time of the latest Ctrl+V: lets the window manager tell a real request from focus stealing.
    private nint _wmPidAtom;
    private nint _wmStateAtom;
    private nint _fullScreenAtom;
    private nint _lastSeenActive;
    private int _lastSeenListVersion = -1;
    private long _nextFocusPoll;
    private nint _lastAppWindow;
    private byte _vKeycode;
    private byte _previousVKeycode;
    private byte _vHeldKeycode;
    private byte[] _grabbedKeycodes = [];
    private byte _ctrlKeycode;
    private bool _grabbed;
    private static nint _checkedDisplay;
    private static bool _accessDenied;
    private static nint _previousErrorHandler;
    private static readonly XErrorHandler _grabErrorHandler = OnGrabError;
    private bool _standingDown;
    private long _nextStandDownCheck;
    private bool _vHeld;
    private int _xfixesEventBase = -1;
    private long _clipboardChanges;
    private volatile bool _clipboardOwnerIgnored;
    private volatile bool _clipboardEventsAvailable;

    public event EventHandler<PasteKeyEventArgs>? PastePressed;

    public nint LastAppWindow => Volatile.Read(ref _lastAppWindow);

    public event EventHandler? PasteReleased;

    /// <summary>Needs libXtst to send the paste (not every distribution installs it): without it, Ctrl+V is left alone.</summary>
    public bool IsSupported => _hasXTest.Value && !_dead;

    /// <summary>Counts CLIPBOARD owner changes (XFixes); null if XFixes is unavailable.</summary>
    public long? ClipboardChangeCount => _clipboardEventsAvailable && !_dead ? Interlocked.Read(ref _clipboardChanges) : null;

    /// <summary>
    /// The clipboard was last filled by an ignored app (a password manager on the list, a game), even one not in front:
    /// it's never read, since reading asks that app for the data.
    /// </summary>
    public bool ClipboardOwnerIgnored => _clipboardOwnerIgnored;

    public bool InterceptEnabled
    {
        get => _interceptEnabled;
        set
        {
            _interceptEnabled = value;
            _commands.Enqueue(() => SetGrab(value));
        }
    }

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "NotClip.X11" };
        _thread.Start();
        _ready.Wait();
    }

    public Task<bool> SendPasteAsync(nint targetWindow)
    {
        if (_dead)
        {
            return Task.FromResult(false);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPastes.TryAdd(completion, 0);
        _commands.Enqueue(() =>
        {
            try
            {
                completion.TrySetResult(ReplayPaste(targetWindow));
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                _pendingPastes.TryRemove(completion, out _);
            }
        });

        // The thread may have died between the check above and the enqueue.
        if (_dead)
        {
            FailPendingPastes();
        }

        return completion.Task;
    }

    public void ForceForeground(nint windowHandle) =>
        _commands.Enqueue(() =>
        {
            // Pager-sourced activation is honoured by focus-stealing prevention, unlike Avalonia's own request.
            ActivateWindow(windowHandle);
            _ = XSync(_display, false);
        });

    public void Dispose()
    {
        if (_thread is null)
        {
            return;
        }

        _stopping = true;
        _thread.Join(THREAD_JOIN_TIMEOUT_MS);
        _thread = null; // _ready isn't disposed: a thread that outlived the join still sets it on its way out.
    }

    private void Run()
    {
        _display = XOpenDisplay(0);
        if (_display == 0)
        {
            Trace.TraceError("XOpenDisplay failed; Ctrl+V interception is unavailable.");
            MarkDead();
            _ready.Set();
            return;
        }

        var eventBuffer = Marshal.AllocHGlobal(X_EVENT_BUFFER_SIZE);
        try
        {
            _root = XDefaultRootWindow(_display);
            _vKeycode = XKeysymToKeycode(_display, XK_V);
            _ctrlKeycode = XKeysymToKeycode(_display, XK_CONTROL_L);
            _activeWindowAtom = XInternAtom(_display, NET_ACTIVE_WINDOW_ATOM, false);
            _wmPidAtom = XInternAtom(_display, NET_WM_PID_ATOM, false);
            _wmStateAtom = XInternAtom(_display, NET_WM_STATE_ATOM, false);
            _fullScreenAtom = XInternAtom(_display, NET_WM_STATE_FULLSCREEN_ATOM, false);
            if (!XkbSetDetectableAutoRepeat(_display, true, out _))
            {
                Trace.TraceWarning("Detectable auto-repeat unsupported; holding Ctrl+V may be misread.");
            }

            WatchClipboardOwner();

            _ready.Set();
            while (!_stopping)
            {
                // While a grabbed Ctrl+V is held the keyboard is actively grabbed by us, so a replay
                // now would come straight back to us: wait for the release first.
                while (!_vHeld && _commands.TryDequeue(out var command))
                {
                    RunCommand(command);
                }

                while (XPending(_display) > 0)
                {
                    _ = XNextEvent(_display, eventBuffer);
                    HandleEvent(eventBuffer);
                }

                TrackActiveWindow();

                Thread.Sleep(IDLE_POLL_MS);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"X11 interceptor thread failed: {ex}");
        }
        finally
        {
            if (_grabbed)
            {
                SetGrab(false);
            }

            _ = XCloseDisplay(_display);
            _display = 0;
            Marshal.FreeHGlobal(eventBuffer);
            MarkDead();
            _ready.Set();
        }
    }

    /// <summary>
    /// The X thread is gone: queued commands will never run, so a paste waiting on one would hang the paste gate for
    /// good. Answer them all "not pasted", and stop reporting a clipboard change count that can no longer move.
    /// </summary>
    private void MarkDead()
    {
        _dead = true;
        while (_commands.TryDequeue(out _))
        {
        }

        FailPendingPastes();
    }

    private void FailPendingPastes()
    {
        foreach (var completion in _pendingPastes.Keys)
        {
            completion.TrySetResult(false);
            _pendingPastes.TryRemove(completion, out _);
        }
    }

    /// <summary>Asks XFixes to tell us whenever the CLIPBOARD selection changes owner (i.e. something was copied).</summary>
    private void WatchClipboardOwner()
    {
        try
        {
            if (XFixesQueryExtension(_display, out var eventBase, out _))
            {
                _xfixesEventBase = eventBase;
                XFixesSelectSelectionInput(_display, _root, XInternAtom(_display, CLIPBOARD_ATOM, false), X_FIXES_SET_SELECTION_OWNER_NOTIFY_MASK);
                _clipboardEventsAvailable = true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.TraceWarning($"XFixes unavailable, falling back to clipboard polling: {ex.Message}");
        }
    }

    private static void RunCommand(Action command)
    {
        try
        {
            command();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"X11 command failed: {ex}");
        }
    }

    private void HandleEvent(nint xEvent)
    {
        var type = Marshal.ReadInt32(xEvent);
        if (type == MAPPING_NOTIFY)
        {
            // The keyboard layout changed (Dvorak, another language): V may be another key now. Grab that one instead,
            // if NotClip wants it, not if it had it: a layout with no V had nothing to grab, and switching back from it
            // must bring Ctrl+V back.
            SetGrab(false);
            ApplyKeyboardMapping(xEvent);
            SetGrab(_interceptEnabled);
            return;
        }

        if (_xfixesEventBase >= 0 && type == _xfixesEventBase + X_FIXES_SELECTION_NOTIFY)
        {
            var owner = Marshal.ReadIntPtr(xEvent, X_FIXES_OWNER_OFFSET);
            _clipboardOwnerIgnored = owner != 0 && IsIgnoredOwner(owner);
            Interlocked.Increment(ref _clipboardChanges);
            return;
        }

        if (type == KEY_PRESS && Marshal.ReadInt32(xEvent, KEY_EVENT_KEYCODE_OFFSET) != _vKeycode)
        {
            // A press caught by a grab of the key V was a moment ago (the layout switches under XWayland whenever NotClip
            // pastes, from the keyboard's to the paste device's and back). The grab froze the keyboard: hand the key to
            // the app as it was, or it stays frozen.
            _ = XAllowEvents(_display, REPLAY_KEYBOARD, CURRENT_TIME);
            _ = XFlush(_display);
            return;
        }

        if (type == KEY_RELEASE)
        {
            // Matched to the key that was pressed: the layout may have moved V since.
            if (_vHeld && Marshal.ReadInt32(xEvent, KEY_EVENT_KEYCODE_OFFSET) == _vHeldKeycode)
            {
                _vHeld = false;
                Raise(() => PasteReleased?.Invoke(this, EventArgs.Empty));
            }

            return;
        }

        if (type != KEY_PRESS)
        {
            return;
        }

        _lastPressTime = Marshal.ReadIntPtr(xEvent, KEY_EVENT_TIME_OFFSET);

        // The grab froze the keyboard at this press: decide whose it is, then always let it go again. In an ignored app
        // (one that came to the front a moment ago, before the grab was dropped) the real keystroke goes on to it:
        // nothing is swallowed, and nothing synthetic is sent into it.
        var toApp = false;
        try
        {
            if (!_vHeld)
            {
                toApp = IsOffLimitsNow(GetActiveWindow());
            }
        }
        finally
        {
            _ = XAllowEvents(_display, toApp ? REPLAY_KEYBOARD : ASYNC_KEYBOARD, CURRENT_TIME);
            _ = XFlush(_display);
        }

        if (toApp || _vHeld)
        {
            return; // Left to the app, or auto-repeat.
        }

        _vHeld = true;
        _vHeldKeycode = _vKeycode;
        var args = new PasteKeyEventArgs(GetActiveWindow(), QueryPointer(out _));
        Raise(() => PastePressed?.Invoke(this, args));
    }

    private static void Raise(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Paste key handler failed: {ex}");
        }
    }

    private void SetGrab(bool grab)
    {
        grab &= !_standingDown && _vKeycode != 0; // Never while an ignored app is in front; never every Ctrl+key (no V).
        if (grab == _grabbed)
        {
            return;
        }

        // Another app holding Ctrl+V makes the grab fail with BadAccess, reported only to the error handler: listen for it
        // on this connection while grabbing, so a failure is said instead of Ctrl+V silently doing nothing new.
        if (grab)
        {
            _checkedDisplay = _display;
            _accessDenied = false;
            _previousErrorHandler = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(_grabErrorHandler));
        }

        try
        {
            var keycodes = grab
                ? (_previousVKeycode != 0 && _previousVKeycode != _vKeycode ? [_vKeycode, _previousVKeycode] : [_vKeycode])
                : _grabbedKeycodes;
            foreach (var keycode in keycodes)
            {
                foreach (var lockVariant in _lockVariants)
                {
                    if (grab)
                    {
                        // Keyboard frozen at each press until HandleEvent decides: ours, or replayed to the app as the real key.
                        _ = XGrabKey(_display, keycode, CONTROL_MASK | lockVariant, _root, false, GRAB_MODE_ASYNC, GRAB_MODE_SYNC);
                    }
                    else
                    {
                        _ = XUngrabKey(_display, keycode, CONTROL_MASK | lockVariant, _root);
                    }
                }
            }

            _grabbedKeycodes = grab ? keycodes : [];
            _ = XSync(_display, false);
        }
        finally
        {
            if (grab)
            {
                _ = XSetErrorHandler(_previousErrorHandler);
                _checkedDisplay = 0;
            }
        }

        _grabbed = grab;
        if (grab && _accessDenied)
        {
            Trace.TraceWarning("Another app already uses Ctrl+V as a shortcut (it holds the key), so NotClip's Queue mode and picker may not see it. Free Ctrl+V in that app's settings.");
        }
    }

    /// <summary>Notes BadAccess on NotClip's own connection; anything else goes on to the handler that was there before.</summary>
    private static int OnGrabError(nint display, nint error)
    {
        if (display == _checkedDisplay && Marshal.ReadByte(error, X_ERROR_CODE_OFFSET) == BAD_ACCESS)
        {
            _accessDenied = true;
            return 0;
        }

        return _previousErrorHandler != 0 ? Marshal.GetDelegateForFunctionPointer<XErrorHandler>(_previousErrorHandler)(display, error) : 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XErrorHandler(nint display, nint error);

    [DllImport(LIB_X11)]
    private static extern nint XSetErrorHandler(nint handler);

    /// <summary>
    /// Takes in a new layout: where V and Ctrl are now. The key V was on stays grabbed too: under XWayland the layout
    /// flips between the keyboard's and the paste device's whenever NotClip pastes, and the press that flips it back
    /// arrives before the grab could move. A press there that isn't V any more is handed straight on to the app.
    /// </summary>
    private void ApplyKeyboardMapping(nint mappingEvent)
    {
        _ = XRefreshKeyboardMapping(mappingEvent);
        var vKeycode = XKeysymToKeycode(_display, XK_V);
        if (vKeycode != _vKeycode && _vKeycode != 0)
        {
            _previousVKeycode = _vKeycode;
        }

        _vKeycode = vKeycode;
        _ctrlKeycode = XKeysymToKeycode(_display, XK_CONTROL_L);
    }

    /// <summary>
    /// Under XWayland the paste device has a layout of its own (plain US), which takes over at its first key: send it
    /// a key that does nothing first and take in its layout, so Ctrl+V goes out as the keys that are Ctrl and V there.
    /// Nothing changes where both layouts are the same (an X server, or a US layout).
    /// </summary>
    private void SwitchToPasteDeviceLayout()
    {
        if (UnusedKeycode() is not { } unused)
        {
            return;
        }

        _ = XTestFakeKeyEvent(_display, unused, true, 0);
        _ = XTestFakeKeyEvent(_display, unused, false, 0);
        _ = XSync(_display, false);

        var mapping = Marshal.AllocHGlobal(X_EVENT_BUFFER_SIZE);
        try
        {
            while (XCheckTypedEvent(_display, MAPPING_NOTIFY, mapping))
            {
                ApplyKeyboardMapping(mapping);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(mapping);
        }
    }

    /// <summary>The highest keycode with no symbol on it in the current layout (pressing it does nothing), if any.</summary>
    private byte? UnusedKeycode()
    {
        _ = XDisplayKeycodes(_display, out var min, out var max);
        for (var keycode = max; keycode >= min; keycode--)
        {
            if (XkbKeycodeToKeysym(_display, (byte)keycode, 0, 0) == NO_SYMBOL)
            {
                return (byte)keycode;
            }
        }

        return null;
    }

    private bool ReplayPaste(nint targetWindow)
    {
        // Never into an ignored app: one may have been added to the list, or come to the front, since the target was
        // picked. Not even activated.
        if (IsOffLimitsNow(targetWindow) || IsOffLimitsNow(GetActiveWindow()))
        {
            Trace.TraceInformation("Paste skipped: an ignored app is the target or in front.");
            return false;
        }

        if (targetWindow != 0 && GetActiveWindow() != targetWindow)
        {
            ActivateWindow(targetWindow);
            _ = XSync(_display, false);
            Thread.Sleep(AppConstants.FOCUS_SETTLE_MS);
            if (_activeWindowAtom != 0 && GetActiveWindow() != targetWindow)
            {
                return false;
            }
        }

        var regrab = _grabbed;
        if (regrab)
        {
            SetGrab(false);
        }

        try
        {
            SwitchToPasteDeviceLayout();
            QueryPointer(out var modifierMask);
            var ctrlHeld = (modifierMask & CONTROL_MASK) != 0;
            if (!ctrlHeld)
            {
                _ = XTestFakeKeyEvent(_display, _ctrlKeycode, true, 0);
            }

            _ = XTestFakeKeyEvent(_display, _vKeycode, true, 0);
            _ = XTestFakeKeyEvent(_display, _vKeycode, false, 0);
            if (!ctrlHeld)
            {
                _ = XTestFakeKeyEvent(_display, _ctrlKeycode, false, 0);
            }

            _ = XSync(_display, false);
            return true;
        }
        finally
        {
            if (regrab && _interceptEnabled)
            {
                SetGrab(true);
            }
        }
    }

    /// <summary>Remembers the last focused window of another app, so bookmarks know where you were typing.</summary>
    private void TrackActiveWindow()
    {
        var now = Environment.TickCount64;
        if (now < _nextFocusPoll)
        {
            return;
        }

        _nextFocusPoll = now + FOCUS_POLL_MS;
        var active = GetActiveWindow();
        var listVersion = IgnoreList.Version;
        var changed = active != _lastSeenActive || listVersion != _lastSeenListVersion;
        if (!changed && now < _nextStandDownCheck)
        {
            return;
        }

        // Also every couple of seconds with nothing changed: a game that was in front may have exited.
        _nextStandDownCheck = now + STAND_DOWN_CHECK_MS;
        if (changed)
        {
            _lastSeenActive = active;
            _lastSeenListVersion = listVersion;
            var processId = active != 0 && active != _root ? WindowProcessId(active) : 0;
            var app = processId > 0 && processId != Environment.ProcessId ? LinuxGameCheck.Describe(processId) : null;
            IgnoreList.ReportFront(processId, app?.ExePath, app?.IsGame == true);
            var ignored = app is not null && IgnoreList.IsIgnoredApp(app.ExePath, app.IsGame);
            if (active != 0 && active != _root && processId != Environment.ProcessId && !ignored)
            {
                Volatile.Write(ref _lastAppWindow, active);
            }
        }

        IgnoreList.ReportFrontFullScreen(active != 0 && active != _root && IsFullScreen(active));
        var standDown = IgnoreList.MustStandDown();
        if (standDown != _standingDown)
        {
            _standingDown = standDown;
            SetGrab(_interceptEnabled);
            Trace.TraceInformation(standDown ? "Paste picker: paused for an ignored app." : "Paste picker: back on.");
        }
    }

    /// <summary>
    /// Checked now, not from the last poll: the window is an ignored app's, or full screen, or NotClip is standing down
    /// for what's in front.
    /// </summary>
    private bool IsOffLimitsNow(nint window)
    {
        _nextFocusPoll = 0;
        _nextStandDownCheck = 0;
        TrackActiveWindow();
        if (_standingDown)
        {
            return true;
        }

        if (window == 0 || window == _root)
        {
            return false;
        }

        var processId = WindowProcessId(window);
        return IsFullScreen(window)
            || (processId > 0 && processId != Environment.ProcessId && LinuxGameCheck.Describe(processId) is { } app && IgnoreList.IsIgnoredApp(app.ExePath, app.IsGame));
    }

    /// <summary>The app behind the clipboard's owner window is on the ignore list (when the window says which app it is).</summary>
    private bool IsIgnoredOwner(nint owner)
    {
        try
        {
            var processId = WindowProcessId(owner);
            return processId > 0 && processId != Environment.ProcessId
                && LinuxGameCheck.Describe(processId) is { } app && IgnoreList.IsIgnoredApp(app.ExePath, app.IsGame);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Could not tell who owns the clipboard: {ex.Message}");
            return false;
        }
    }

    /// <summary>The window fills the screen (_NET_WM_STATE_FULLSCREEN).</summary>
    private bool IsFullScreen(nint window)
    {
        if (_wmStateAtom == 0 || _fullScreenAtom == 0
            || XGetWindowProperty(_display, window, _wmStateAtom, 0, MAX_WM_STATES, false, XA_ATOM,
                out _, out var format, out var itemCount, out _, out var property) != SUCCESS
            || property == 0)
        {
            return false;
        }

        try
        {
            for (var i = 0; format == FORMAT_LONG && i < (int)itemCount; i++)
            {
                if (Marshal.ReadIntPtr(property, i * IntPtr.Size) == _fullScreenAtom)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            _ = XFree(property);
        }
    }

    /// <summary>
    /// The process behind a window: the X server's own record of its client (XRes) when it has one, since a sandboxed
    /// app (Flatpak) puts its sandbox PID in _NET_WM_PID, which means nothing here; else _NET_WM_PID; else 0.
    /// </summary>
    private int WindowProcessId(nint window) => ServerProcessId(window) is > 0 and var pid ? pid : ReportedProcessId(window);

    private int ServerProcessId(nint window)
    {
        if (!_hasXRes.Value || _serverHasXRes == false)
        {
            return 0;
        }

        // Client ids (the PID query) came with XRes 1.2: an older server would answer it with an error.
        _serverHasXRes ??= XResQueryExtension(_display, out _, out _)
            && XResQueryVersion(_display, out var major, out var minor) != 0
            && (major > XRES_PID_MAJOR || (major == XRES_PID_MAJOR && minor >= XRES_PID_MINOR));
        if (_serverHasXRes != true)
        {
            return 0;
        }

        var spec = new XResClientIdSpec { Client = window, Mask = XRES_CLIENT_ID_PID_MASK };
        if (XResQueryClientIds(_display, 1, ref spec, out var count, out var values) != SUCCESS || values == 0)
        {
            return 0;
        }

        try
        {
            var size = Marshal.SizeOf<XResClientIdValue>();
            for (var i = 0; i < count; i++)
            {
                var value = values + (i * size);
                if (Marshal.PtrToStructure<XResClientIdValue>(value).Spec.Mask == XRES_CLIENT_ID_PID_MASK && XResGetClientPid(value) is > 0 and var pid)
                {
                    return pid;
                }
            }

            return 0;
        }
        finally
        {
            XResClientIdsDestroy(count, values);
        }
    }

    /// <summary>The PID the window gives itself (_NET_WM_PID), or 0 when it doesn't say.</summary>
    private int ReportedProcessId(nint window)
    {
        if (_wmPidAtom == 0
            || XGetWindowProperty(_display, window, _wmPidAtom, 0, 1, false, XA_CARDINAL,
                out _, out var format, out var itemCount, out _, out var property) != SUCCESS
            || property == 0)
        {
            return 0;
        }

        try
        {
            return format == FORMAT_LONG && itemCount > 0 ? Marshal.ReadInt32(property) : 0;
        }
        finally
        {
            _ = XFree(property);
        }
    }

    private nint GetActiveWindow()
    {
        if (_activeWindowAtom != 0
            && XGetWindowProperty(_display, _root, _activeWindowAtom, 0, 1, false, XA_WINDOW,
                out _, out var format, out var itemCount, out _, out var property) == SUCCESS
            && property != 0)
        {
            try
            {
                if (format == FORMAT_LONG && itemCount > 0)
                {
                    var window = Marshal.ReadIntPtr(property);
                    if (window != 0)
                    {
                        return window;
                    }
                }
            }
            finally
            {
                _ = XFree(property);
            }
        }

        _ = XGetInputFocus(_display, out var focus, out _);
        return focus > POINTER_ROOT ? focus : 0; // None / PointerRoot are not real windows.
    }

    private void ActivateWindow(nint window)
    {
        if (_activeWindowAtom == 0)
        {
            _ = XSetInputFocus(_display, window, REVERT_TO_PARENT, CURRENT_TIME);
            return;
        }

        var message = Marshal.AllocHGlobal(X_EVENT_BUFFER_SIZE);
        try
        {
            for (var offset = 0; offset < X_EVENT_BUFFER_SIZE; offset += sizeof(long))
            {
                Marshal.WriteInt64(message, offset, 0);
            }

            Marshal.WriteInt32(message, 0, CLIENT_MESSAGE);
            Marshal.WriteInt32(message, SEND_EVENT_OFFSET, 1);
            Marshal.WriteIntPtr(message, DISPLAY_OFFSET, _display);
            Marshal.WriteIntPtr(message, CLIENT_MESSAGE_WINDOW_OFFSET, window);
            Marshal.WriteIntPtr(message, CLIENT_MESSAGE_TYPE_OFFSET, _activeWindowAtom);
            Marshal.WriteInt32(message, CLIENT_MESSAGE_FORMAT_OFFSET, FORMAT_LONG);
            Marshal.WriteIntPtr(message, CLIENT_MESSAGE_DATA_OFFSET, SOURCE_PAGER);
            Marshal.WriteIntPtr(message, CLIENT_MESSAGE_TIMESTAMP_OFFSET, _lastPressTime);
            _ = XSendEvent(_display, _root, false, SUBSTRUCTURE_REDIRECT_MASK | SUBSTRUCTURE_NOTIFY_MASK, message);
        }
        finally
        {
            Marshal.FreeHGlobal(message);
        }
    }

    private PixelPoint QueryPointer(out uint modifierMask)
    {
        return XQueryPointer(_display, _root, out _, out _, out var rootX, out var rootY, out _, out _, out modifierMask)
            ? new PixelPoint(rootX, rootY)
            : default;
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
    private static extern nint XInternAtom(nint display, string atomName, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [DllImport(LIB_X11)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool XkbSetDetectableAutoRepeat(nint display, [MarshalAs(UnmanagedType.Bool)] bool detectable, [MarshalAs(UnmanagedType.Bool)] out bool supported);

    [DllImport(LIB_X11)]
    private static extern int XGrabKey(nint display, int keycode, uint modifiers, nint grabWindow, [MarshalAs(UnmanagedType.Bool)] bool ownerEvents, int pointerMode, int keyboardMode);

    [DllImport(LIB_X11)]
    private static extern int XUngrabKey(nint display, int keycode, uint modifiers, nint grabWindow);

    [DllImport(LIB_X11)]
    private static extern int XPending(nint display);

    [DllImport(LIB_X11)]
    private static extern int XNextEvent(nint display, nint eventReturn);

    [DllImport(LIB_X11)]
    private static extern int XSync(nint display, [MarshalAs(UnmanagedType.Bool)] bool discard);

    [DllImport(LIB_X11)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool XQueryPointer(nint display, nint window, out nint rootReturn, out nint childReturn, out int rootX, out int rootY, out int winX, out int winY, out uint mask);

    [DllImport(LIB_X11)]
    private static extern int XGetWindowProperty(nint display, nint window, nint property, nint longOffset, nint longLength, [MarshalAs(UnmanagedType.Bool)] bool delete, nint reqType, out nint actualType, out int actualFormat, out nint itemCount, out nint bytesAfter, out nint prop);

    [DllImport(LIB_X11)]
    private static extern int XFree(nint data);

    [DllImport(LIB_X11)]
    private static extern int XAllowEvents(nint display, int eventMode, nint time);

    [DllImport(LIB_X11)]
    private static extern int XFlush(nint display);

    [DllImport(LIB_X11)]
    private static extern int XRefreshKeyboardMapping(nint mappingEvent);

    [DllImport(LIB_X11)]
    private static extern int XGetInputFocus(nint display, out nint focus, out int revertTo);

    [DllImport(LIB_X11)]
    private static extern int XSetInputFocus(nint display, nint focus, int revertTo, nint time);

    [DllImport(LIB_X11)]
    private static extern int XSendEvent(nint display, nint window, [MarshalAs(UnmanagedType.Bool)] bool propagate, nint eventMask, nint eventSend);

    [DllImport(LIB_X11)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool XCheckTypedEvent(nint display, int eventType, nint eventReturn);

    [DllImport(LIB_X11)]
    private static extern int XDisplayKeycodes(nint display, out int minKeycodes, out int maxKeycodes);

    [DllImport(LIB_X11)]
    private static extern nint XkbKeycodeToKeysym(nint display, byte keycode, int group, int level);

    [DllImport(LIB_XRES)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool XResQueryExtension(nint display, out int eventBase, out int errorBase);

    [DllImport(LIB_XRES)]
    private static extern int XResQueryVersion(nint display, out int major, out int minor);

    [DllImport(LIB_XRES)]
    private static extern int XResQueryClientIds(nint display, nint numSpecs, ref XResClientIdSpec clientSpecs, out nint numIds, out nint clientIds);

    [DllImport(LIB_XRES)]
    private static extern int XResGetClientPid(nint value);

    [DllImport(LIB_XRES)]
    private static extern void XResClientIdsDestroy(nint numIds, nint clientIds);

    [StructLayout(LayoutKind.Sequential)]
    private struct XResClientIdSpec
    {
        public nint Client;
        public uint Mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XResClientIdValue
    {
        public XResClientIdSpec Spec;
        public nint Length;
        public nint Value;
    }

    [DllImport(LIB_XFIXES)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool XFixesQueryExtension(nint display, out int eventBase, out int errorBase);

    [DllImport(LIB_XFIXES)]
    private static extern void XFixesSelectSelectionInput(nint display, nint window, nint selection, nint eventMask);

    [DllImport(LIB_XTST)]
    private static extern int XTestFakeKeyEvent(nint display, uint keycode, [MarshalAs(UnmanagedType.Bool)] bool isPress, nint delay);
}
