using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using NotClip.Core;

namespace NotClip.Platform;

/// <summary>
/// Watches for Ctrl held on its own (low-level keyboard and mouse hooks on their own thread). Pressing any other key,
/// clicking or scrolling while Ctrl is down means it's a shortcut, not the gesture, so Ctrl+click, Ctrl+drag and
/// Ctrl+scroll keep working.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsScreenTextTrigger(Func<bool> isEnabled, Func<bool> leftToRight) : IScreenTextTrigger
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEY_DOWN = 0x0100;
    private const int WM_SYS_KEY_DOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_TIMER = 0x0113;
    private const int WM_MOUSE_MOVE = 0x0200;
    private const int WM_L_BUTTON_DOWN = 0x0201;
    private const int WM_L_BUTTON_UP = 0x0202;
    private const int WM_R_BUTTON_DOWN = 0x0204;
    private const int WM_R_BUTTON_UP = 0x0205;
    private const int WM_M_BUTTON_DOWN = 0x0207;
    private const int WM_MOUSE_WHEEL = 0x020A;
    private const int WM_X_BUTTON_DOWN = 0x020B;
    private const int WM_MOUSE_H_WHEEL = 0x020E;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint VK_CONTROL = 0x11;
    private const uint VK_L_CONTROL = 0xA2;
    private const uint VK_R_CONTROL = 0xA3;
    private const uint VK_ESCAPE = 0x1B;
    private const int VK_L_BUTTON = 0x01;
    private const int VK_R_BUTTON = 0x02;
    private const int VK_M_BUTTON = 0x04;
    private const int KEY_PRESSED_BIT = 0x8000;
    private const int THREAD_JOIN_TIMEOUT_MS = 2000;
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEY_EVENT_F_KEY_UP = 0x0002;
    private const uint MOUSE_EVENT_F_MOVE = 0x0001;
    private const uint MOUSE_EVENT_F_LEFT_DOWN = 0x0002;
    private const uint MOUSE_EVENT_F_VIRTUAL_DESK = 0x4000;
    private const uint MOUSE_EVENT_F_ABSOLUTE = 0x8000;
    private const int SM_X_VIRTUAL_SCREEN = 76;
    private const int SM_Y_VIRTUAL_SCREEN = 77;
    private const int SM_CX_VIRTUAL_SCREEN = 78;
    private const int SM_CY_VIRTUAL_SCREEN = 79;
    private const int ABSOLUTE_SPAN = 65535;
    private const int DRAG_THRESHOLD_PX = 4;

    private readonly Func<bool> _isEnabled = isEnabled;
    private readonly Func<bool> _leftToRight = leftToRight;
    private readonly ManualResetEventSlim _hookReady = new();
    private HookProc? _keyboardProc;
    private HookProc? _mouseProc;
    private Thread? _hookThread;
    private uint _hookThreadId;

    // Only touched on the hook thread.
    private bool _ctrlDown;
    private bool _otherInput;
    private int _swallowedAtCtrlDown;
    private bool _active;
    private bool _dragging;
    private bool _swallowRightUp;
    private bool _appDrag;
    private nint _keyboardHook;
    private nint _mouseHook;
    private PixelPoint _pressedAt;
    private nuint _timer;
    private volatile bool _letAppSelect;

    // Hook thread only: decided once at the press, so the UI thread can't change it mid-drag.
    private bool _pressToApp;

    private delegate nint HookProc(int nCode, nint wParam, nint lParam);

    public event EventHandler<ScreenPointEventArgs>? Activated;

    public event EventHandler? Deactivated;

    public event EventHandler<ScreenPointEventArgs>? Pressed;

    public event EventHandler<ScreenPointEventArgs>? Moved;

    public event EventHandler<ScreenPointEventArgs>? Hovered;

    public event EventHandler<ScreenPointEventArgs>? Released;

    public bool IsSupported => true;

    public bool LetAppSelect
    {
        get => _letAppSelect;
        set => _letAppSelect = value;
    }

    public void Start()
    {
        if (_hookThread is not null)
        {
            return;
        }

        // Kept in fields so the delegates are not collected while the hooks are installed.
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;
        _hookThread = new Thread(RunHookThread) { IsBackground = true, Name = "NotClip.ScreenTextHook" };
        _hookThread.Start();
        _hookReady.Wait();
    }

    public void Dispose()
    {
        if (_hookThread is null)
        {
            return;
        }

        PostThreadMessage(_hookThreadId, WM_QUIT, 0, 0);
        if (_hookThread.Join(THREAD_JOIN_TIMEOUT_MS))
        {
            _hookReady.Dispose();
        }

        _hookThread = null;
    }

    private void RunHookThread()
    {
        _hookThreadId = GetCurrentThreadId();

        // The hooks are only in while no ignored app (a game) is in front: there NotClip doesn't see the keyboard or mouse.
        var games = new IgnoreStandDown(InstallHooks, RemoveHooks, "Hold-Ctrl screen text");
        _hookReady.Set();
        try
        {
            // Low-level hooks are called through this thread's message loop, which also gets the hold timer.
            while (GetMessage(out var msg, 0, 0, 0) > 0)
            {
                if (games.HandleMessage(msg.Message, msg.WParam))
                {
                    continue;
                }

                if (msg.Message == WM_TIMER && _timer != 0 && msg.WParam == (nint)_timer)
                {
                    OnHoldElapsed();
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            games.Dispose();
        }
    }

    private bool InstallHooks()
    {
        var module = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc!, module, 0);
        _mouseHook = _keyboardHook == 0 ? 0 : SetWindowsHookEx(WH_MOUSE_LL, _mouseProc!, module, 0);
        if (_mouseHook != 0)
        {
            return true;
        }

        Trace.TraceError($"Hold-Ctrl screen text: installing the hooks failed (error {Marshal.GetLastWin32Error()}).");
        RemoveHooks();
        return false;
    }

    /// <summary>Takes the hooks out and forgets the gesture in progress (keys and buttons are no longer seen).</summary>
    private void RemoveHooks()
    {
        StopTimer();
        if (_mouseHook != 0)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }

        if (_keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }

        _ctrlDown = _otherInput = _dragging = _appDrag = _swallowRightUp = false;
        Deactivate();
    }

    private nint KeyboardCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                if (!((data.Flags & LLKHF_INJECTED) != 0 && OwnInput.IsOwn(data.DwExtraInfo)) && OnKey(data.VkCode, wParam is WM_KEY_DOWN or WM_SYS_KEY_DOWN))
                {
                    return 1;
                }
            }
            catch (Exception ex)
            {
                // An exception escaping a low-level hook callback would kill the hook.
                Trace.TraceError($"Hold-Ctrl keyboard hook failed: {ex}");
            }
        }

        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    /// <summary>Returns true to swallow the key.</summary>
    private bool OnKey(uint key, bool isDown)
    {
        EndIfShortcutTaken();
        if (key is VK_CONTROL or VK_L_CONTROL or VK_R_CONTROL)
        {
            if (isDown)
            {
                if (!_ctrlDown)
                {
                    _ctrlDown = true;
                    _otherInput = false;
                    _swallowedAtCtrlDown = SwallowedKeys.Count;
                    StartTimer();
                }
                else if (_appDrag)
                {
                    // Ctrl repeats while held: the app selecting must keep seeing it up, or it selects another way.
                    return true;
                }
            }
            else
            {
                _ctrlDown = false;
                StopTimer();
                Deactivate();
            }

            return false;
        }

        if (!isDown)
        {
            return false;
        }

        // Ctrl+something: a shortcut, not the gesture.
        _otherInput = true;
        StopTimer();
        var wasActive = _active;
        Deactivate();
        return wasActive && key == VK_ESCAPE;
    }

    private nint MouseCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                if (!((data.Flags & LLMHF_INJECTED) != 0 && OwnInput.IsOwn(data.DwExtraInfo)) && OnMouse((int)wParam, new PixelPoint(data.Point.X, data.Point.Y)))
                {
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Hold-Ctrl mouse hook failed: {ex}");
            }
        }

        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    /// <summary>Returns true to swallow the mouse event (the app underneath must not get NotClip's clicks).</summary>
    private bool OnMouse(int message, PixelPoint point)
    {
        EndIfShortcutTaken();
        switch (message)
        {
            case WM_MOUSE_MOVE when _dragging && _appDrag:
                return false;

            case WM_MOUSE_MOVE when _dragging && _pressToApp:
                if (Math.Abs(point.X - _pressedAt.X) < DRAG_THRESHOLD_PX && Math.Abs(point.Y - _pressedAt.Y) < DRAG_THRESHOLD_PX)
                {
                    return false;
                }

                // A drag: the app gets it as a plain one (Ctrl let go first), from where the button went down, and
                // selects the text itself. A click without a drag never reaches the app (it could follow a link).
                _appDrag = true;
                DragInApp(_pressedAt, point);
                return true;

            case WM_MOUSE_MOVE:
                if (_dragging)
                {
                    Raise(() => Moved?.Invoke(this, new ScreenPointEventArgs(point)));
                }
                else if (_active)
                {
                    Raise(() => Hovered?.Invoke(this, new ScreenPointEventArgs(point)));
                }

                return false;

            case WM_L_BUTTON_DOWN when _active && !IsKeyDown((int)VK_CONTROL):
                // Ctrl was let go without this hook hearing it (a UAC prompt, Win+L): the gesture is over, and this
                // is an ordinary click the app must get.
                _ctrlDown = false;
                StopTimer();
                Deactivate();
                return false;

            case WM_L_BUTTON_DOWN when _active:
                _dragging = true;
                _appDrag = false;
                _pressedAt = point;

                // A drag is never passed on to an ignored app; checked at every press, whatever the UI thread last set.
                _pressToApp = _letAppSelect && !IgnoreList.IsIgnoredWindowNow(WindowFromPoint(new NativePoint { X = point.X, Y = point.Y }));
                if (!_pressToApp)
                {
                    _letAppSelect = false;
                }

                Raise(() => Pressed?.Invoke(this, new ScreenPointEventArgs(point)));
                return true;

            case WM_L_BUTTON_UP when _dragging:
                _dragging = false;
                var appSelected = _appDrag;
                _appDrag = false;
                Raise(() => Released?.Invoke(this, new ScreenPointEventArgs(point, appSelected)));
                return !appSelected;

            case WM_R_BUTTON_DOWN when _active:
                _swallowRightUp = true;
                Deactivate();
                return true;

            case WM_R_BUTTON_UP when _swallowRightUp:
                _swallowRightUp = false;
                return true;

            case WM_L_BUTTON_DOWN or WM_R_BUTTON_DOWN or WM_M_BUTTON_DOWN or WM_X_BUTTON_DOWN or WM_MOUSE_WHEEL or WM_MOUSE_H_WHEEL when _ctrlDown:
                // Ctrl+click, Ctrl+scroll: a shortcut, not the gesture.
                _otherInput = true;
                StopTimer();
                return false;

            default:
                return false;
        }
    }

    private static bool IsOwnWindow(nint window) => window != 0 && WindowsGameCheck.WindowProcessId(window) == Environment.ProcessId;

    private void OnHoldElapsed()
    {
        StopTimer();
        // A Ctrl+V NotClip took over is a shortcut too, though this hook never saw the V; and NotClip's own windows (the
        // paste picker) keep their keys, Esc included.
        if (SwallowedKeys.Count != _swallowedAtCtrlDown || IsOwnWindow(WindowsGameCheck.Foreground()))
        {
            return;
        }

        if (!_ctrlDown || _otherInput || _active || _dragging || IsKeyDown(VK_L_BUTTON) || IsKeyDown(VK_R_BUTTON) || IsKeyDown(VK_M_BUTTON) || !_isEnabled()
            || IgnoreList.MustStandDown())
        {
            return; // Never while a game runs or an ignored app is in front (anti-cheat could take NotClip for a cheat).
        }

        _active = true;
        Trace.TraceInformation($"{DateTime.Now:HH:mm:ss.fff} Hold-Ctrl: on.");
        _letAppSelect = !_leftToRight();
        var point = GetCursorPos(out var cursor) ? new PixelPoint(cursor.X, cursor.Y) : default;
        Raise(() => Activated?.Invoke(this, new ScreenPointEventArgs(point)));
    }

    /// <summary>
    /// A Ctrl+V NotClip's paste hook swallowed after the gesture began (it can be installed ahead of this one): that's
    /// a shortcut, so the gesture ends, or it would keep the paste picker's Esc and clicks.
    /// </summary>
    private void EndIfShortcutTaken()
    {
        if (_ctrlDown && SwallowedKeys.Count != _swallowedAtCtrlDown)
        {
            _otherInput = true;
            StopTimer();
            Deactivate();
        }
    }

    private void Deactivate()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        Raise(() => Deactivated?.Invoke(this, EventArgs.Empty));
    }

    private void StartTimer()
    {
        StopTimer();
        _timer = SetTimer(0, 0, AppConstants.SCREEN_TEXT_HOLD_MS, 0);
    }

    private void StopTimer()
    {
        if (_timer != 0)
        {
            KillTimer(0, _timer);
            _timer = 0;
        }
    }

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

    /// <summary>Sends the app Ctrl let go, the left button pressed at <paramref name="from"/>, then a move to <paramref name="to"/>.</summary>
    private static void DragInApp(PixelPoint from, PixelPoint to)
    {
        Input[] inputs =
        [
            new() { Type = INPUT_KEYBOARD, Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = (ushort)VK_CONTROL, Flags = KEY_EVENT_F_KEY_UP, ExtraInfo = OwnInput.MARKER } } },
            MouseAt(from, MOUSE_EVENT_F_MOVE),
            MouseAt(from, MOUSE_EVENT_F_LEFT_DOWN),
            MouseAt(to, MOUSE_EVENT_F_MOVE),
        ];
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
        {
            Trace.TraceWarning($"Hold-Ctrl: passing the press to the app failed (error {Marshal.GetLastWin32Error()}).");
        }
    }

    /// <summary>A mouse event at a point on the desktop (absolute input counts the whole desktop as 0 to 65535).</summary>
    private static Input MouseAt(PixelPoint point, uint flags)
    {
        var left = GetSystemMetrics(SM_X_VIRTUAL_SCREEN);
        var top = GetSystemMetrics(SM_Y_VIRTUAL_SCREEN);
        var width = Math.Max(2, GetSystemMetrics(SM_CX_VIRTUAL_SCREEN));
        var height = Math.Max(2, GetSystemMetrics(SM_CY_VIRTUAL_SCREEN));
        var mouse = new MouseInput
        {
            Dx = (int)Math.Round((point.X - left) * (double)ABSOLUTE_SPAN / (width - 1)),
            Dy = (int)Math.Round((point.Y - top) * (double)ABSOLUTE_SPAN / (height - 1)),
            Flags = flags | MOUSE_EVENT_F_MOVE | MOUSE_EVENT_F_ABSOLUTE | MOUSE_EVENT_F_VIRTUAL_DESK,
            ExtraInfo = OwnInput.MARKER,
        };
        return new Input { Type = INPUT_MOUSE, Union = new InputUnion { Mouse = mouse } };
    }

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & KEY_PRESSED_BIT) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public NativePoint Point;
        public uint Private;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref NativeMessage lpMsg);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref NativeMessage lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hWnd, nuint nIdEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(nint hWnd, nuint uIdEvent);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);
}
