using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;

namespace NotClip.Platform;

[SupportedOSPlatform("windows")]
internal sealed class WindowsPasteInterceptor : IPasteInterceptor
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEY_DOWN = 0x0100;
    private const int WM_SYS_KEY_DOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEY_EVENT_F_KEY_UP = 0x0002;
    private const ushort VK_V = 0x56;
    private const ushort VK_CONTROL = 0x11;
    private const int VK_SHIFT = 0x10;
    private const int VK_MENU = 0x12;
    private const int VK_L_WIN = 0x5B;
    private const int VK_R_WIN = 0x5C;
    private const int KEY_PRESSED_BIT = 0x8000;
    private const int THREAD_JOIN_TIMEOUT_MS = 2000;
    private const uint MAP_VK_TO_VSC = 0;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TOKEN_ELEVATION_CLASS = 20;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WIN_EVENT_OUT_OF_CONTEXT = 0x0000;
    private const uint WIN_EVENT_SKIP_OWN_PROCESS = 0x0002;
    private const int CLASS_NAME_CAPACITY = 64;

    // Shell surfaces that take focus when you click them (taskbar, tray, desktop, Start, task switcher): never paste targets.
    private static readonly HashSet<string> _shellWindowClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
        "Progman", "WorkerW", "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "ForegroundStaging",
    };
    private static readonly bool _isSelfElevated = IsProcessElevated(Environment.ProcessId);

    private readonly HookProc _hookProc;
    private readonly WinEventProc _foregroundProc;
    private nint _lastAppWindow;
    private readonly ManualResetEventSlim _hookReady = new();
    private Thread? _hookThread;
    private uint _hookThreadId;
    private volatile bool _interceptEnabled;

    // Only touched on the hook thread.
    private bool _vHeld;
    private nint _keyboardHook;

    public WindowsPasteInterceptor()
    {
        // Kept in a field so the delegate is not collected while the hook is installed.
        _hookProc = HookCallback;
        _foregroundProc = OnForegroundChanged;
    }

    private delegate nint HookProc(int nCode, nint wParam, nint lParam);

    private delegate void WinEventProc(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time);

    public nint LastAppWindow => Volatile.Read(ref _lastAppWindow);

    public event EventHandler<PasteKeyEventArgs>? PastePressed;

    public event EventHandler? PasteReleased;

    public bool IsSupported => true;

    public bool InterceptEnabled
    {
        get => _interceptEnabled;
        set => _interceptEnabled = value;
    }

    public void Start()
    {
        if (_hookThread is not null)
        {
            return;
        }

        _hookThread = new Thread(RunHookThread) { IsBackground = true, Name = "NotClip.KeyboardHook" };
        _hookThread.Start();
        _hookReady.Wait();
    }

    public async Task<bool> SendPasteAsync(nint targetWindow)
    {
        // Never into an ignored app: one may have been added to the list, or come to the front, since the target was
        // picked. Not even focused (that would pull a game out of full screen).
        if (IsOffLimits(targetWindow) || IsOffLimits(GetForegroundWindow()))
        {
            Trace.TraceInformation("Paste skipped: an ignored app is the target or in front.");
            return false;
        }

        if (targetWindow != 0 && GetForegroundWindow() != targetWindow)
        {
            ForceForeground(targetWindow);
            await Task.Delay(Core.AppConstants.FOCUS_SETTLE_MS);
            if (GetForegroundWindow() != targetWindow || IsOffLimits(targetWindow))
            {
                return false;
            }
        }

        var ctrlHeld = IsKeyDown(VK_CONTROL);
        var inputs = new List<Input>(4);
        if (!ctrlHeld)
        {
            inputs.Add(KeyInput(VK_CONTROL, keyUp: false));
        }

        inputs.Add(KeyInput(VK_V, keyUp: false));
        inputs.Add(KeyInput(VK_V, keyUp: true));
        if (!ctrlHeld)
        {
            inputs.Add(KeyInput(VK_CONTROL, keyUp: true));
        }

        var sent = SendInput((uint)inputs.Count, [.. inputs], Marshal.SizeOf<Input>());
        if (sent != inputs.Count)
        {
            Trace.TraceWarning($"SendInput sent {sent}/{inputs.Count} events (error {Marshal.GetLastWin32Error()}).");
            return false; // Nothing (or not all of it) reached the app: a queued item mustn't count as used.
        }

        return true;
    }

    private static bool IsOffLimits(nint window) => window != 0 && IgnoreList.IsIgnoredWindow(window);

    public void ForceForeground(nint windowHandle)
    {
        var foreground = GetForegroundWindow();
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != currentThread
            && AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            BringWindowToTop(windowHandle);
            SetForegroundWindow(windowHandle);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }

    public void Dispose()
    {
        if (_hookThread is null)
        {
            return;
        }

        PostThreadMessage(_hookThreadId, WM_QUIT, 0, 0);
        _hookThread.Join(THREAD_JOIN_TIMEOUT_MS);
        _hookThread = null;
        _hookReady.Dispose();
    }

    private void RunHookThread()
    {
        _hookThreadId = GetCurrentThreadId();

        // The hook is only in while no ignored app (a game) is in front: there NotClip doesn't see the keyboard at all.
        var games = new IgnoreStandDown(InstallHook, RemoveHook, "Paste picker");
        _hookReady.Set();

        // Track focus changes in other apps (ours are skipped), so bookmarks know where you were typing.
        var foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _foregroundProc, 0, 0, WIN_EVENT_OUT_OF_CONTEXT | WIN_EVENT_SKIP_OWN_PROCESS);
        if (foregroundHook == 0)
        {
            Trace.TraceWarning("Could not watch focus changes; bookmarks opened from NotClip will copy instead of paste.");
        }

        RememberAppWindow(GetForegroundWindow());
        try
        {
            // Low-level hooks are called through this thread's message loop.
            while (GetMessage(out var msg, 0, 0, 0) > 0)
            {
                if (games.HandleMessage(msg.Message, msg.WParam))
                {
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (foregroundHook != 0)
            {
                UnhookWinEvent(foregroundHook);
            }

            games.Dispose();
        }
    }

    private bool InstallHook()
    {
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(null), 0);
        if (_keyboardHook == 0)
        {
            Trace.TraceError($"SetWindowsHookEx failed (error {Marshal.GetLastWin32Error()}).");
            return false;
        }

        return true;
    }

    /// <summary>Takes the hook out, letting go of a Ctrl+V it was holding.</summary>
    private void RemoveHook()
    {
        if (_keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }

        if (_vHeld)
        {
            _vHeld = false;
            RaiseSafely(() => PasteReleased?.Invoke(this, EventArgs.Empty));
        }
    }

    private void OnForegroundChanged(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time)
    {
        try
        {
            RememberAppWindow(window);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Focus tracking failed: {ex.Message}");
        }
    }

    private void RememberAppWindow(nint window)
    {
        if (window == 0 || IsShellWindow(window))
        {
            return;
        }

        _ = GetWindowThreadProcessId(window, out var processId);
        // The ignore list first: telling whether a window is an admin one opens its process, never done to an ignored app.
        if (processId == 0 || processId == (uint)Environment.ProcessId || IgnoreList.IsIgnoredWindow(window)
            || (!_isSelfElevated && IsWindowElevated(window)))
        {
            return; // Ours, gone, an ignored app (never pasted into), or an admin window Windows won't let us paste into.
        }

        Volatile.Write(ref _lastAppWindow, window);
    }

    private static bool IsShellWindow(nint window)
    {
        var name = new char[CLASS_NAME_CAPACITY];
        var length = GetClassName(window, name, name.Length);
        return length > 0 && _shellWindowClasses.Contains(new string(name, 0, length));
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            if (data.VkCode == VK_V && (data.Flags & LLKHF_INJECTED) == 0 && HandleVKey(wParam))
            {
                SwallowedKeys.Add();
                return 1; // Swallow: NotClip decides what gets pasted.
            }
        }

        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    private bool HandleVKey(nint message)
    {
        var isDown = message == WM_KEY_DOWN || message == WM_SYS_KEY_DOWN;
        if (!isDown)
        {
            if (!_vHeld)
            {
                return false;
            }

            _vHeld = false;
            RaiseSafely(() => PasteReleased?.Invoke(this, EventArgs.Empty));
            return true;
        }

        if (_vHeld)
        {
            if (IsKeyDown(VK_CONTROL))
            {
                return true; // Auto-repeat of a press we already own.
            }

            // The key-up was lost (secure desktop, hook timeout): recover instead of eating plain "v".
            _vHeld = false;
            RaiseSafely(() => PasteReleased?.Invoke(this, EventArgs.Empty));
        }

        if (!_interceptEnabled || !IsCtrlOnlyChord())
        {
            return false;
        }

        var target = GetForegroundWindow();

        // Windows blocks SendInput into higher-integrity (admin) windows, so leave their Ctrl+V alone. An ignored app's
        // is left alone before that's asked (which opens its process).
        if (IgnoreList.IsIgnoredWindowNow(target) || (!_isSelfElevated && IsWindowElevated(target)))
        {
            return false;
        }

        _vHeld = true;
        var args = new PasteKeyEventArgs(target, GetAnchor(target));
        RaiseSafely(() => PastePressed?.Invoke(this, args));
        return true;
    }

    private static void RaiseSafely(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception ex)
        {
            // An exception escaping a low-level hook callback would kill the hook.
            Trace.TraceError($"Paste key handler failed: {ex}");
        }
    }

    private static bool IsCtrlOnlyChord() =>
        IsKeyDown(VK_CONTROL) && !IsKeyDown(VK_SHIFT) && !IsKeyDown(VK_MENU) && !IsKeyDown(VK_L_WIN) && !IsKeyDown(VK_R_WIN);

    private static bool IsWindowElevated(nint window)
    {
        _ = GetWindowThreadProcessId(window, out var processId);
        return processId != 0 && IsProcessElevated((int)processId);
    }

    private static bool IsProcessElevated(int processId)
    {
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
        if (process == 0)
        {
            return true; // Can't even query it: treat as elevated.
        }

        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out var token))
            {
                return true;
            }

            try
            {
                return !GetTokenInformation(token, TOKEN_ELEVATION_CLASS, out var elevated, sizeof(int), out _) || elevated != 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static bool IsKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & KEY_PRESSED_BIT) != 0;

    private static PixelPoint GetAnchor(nint target)
    {
        var threadId = GetWindowThreadProcessId(target, out _);
        var info = new GuiThreadInfo { CbSize = Marshal.SizeOf<GuiThreadInfo>() };
        if (threadId != 0 && GetGUIThreadInfo(threadId, ref info) && info.HwndCaret != 0)
        {
            // The caret rectangle is in the target window's own (possibly scaled) units. Convert it the way that window
            // sees things, then to real pixels: otherwise the picker lands far from the caret in older apps at 150%.
            var caret = new NativePoint { X = info.RcCaret.Left, Y = info.RcCaret.Top };
            var previous = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(info.HwndCaret));
            var converted = ClientToScreen(info.HwndCaret, ref caret);
            if (previous != 0)
            {
                _ = SetThreadDpiAwarenessContext(previous);
            }

            if (converted)
            {
                _ = LogicalToPhysicalPointForPerMonitorDPI(info.HwndCaret, ref caret);
                return new PixelPoint(caret.X, caret.Y);
            }
        }

        return GetCursorPos(out var cursor) ? new PixelPoint(cursor.X, cursor.Y) : default;
    }

    private static Input KeyInput(ushort virtualKey, bool keyUp) => new()
    {
        Type = INPUT_KEYBOARD,
        Union = new InputUnion
        {
            Keyboard = new KeybdInput
            {
                WVk = virtualKey,
                WScan = (ushort)MapVirtualKey(virtualKey, MAP_VK_TO_VSC), // Remote desktops/VMs read scan codes.
                DwFlags = keyUp ? KEY_EVENT_F_KEY_UP : 0,
                DwExtraInfo = OwnInput.MARKER,
            },
        },
    };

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
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int CbSize;
        public int Flags;
        public nint HwndActive;
        public nint HwndFocus;
        public nint HwndCapture;
        public nint HwndMenuOwner;
        public nint HwndMoveSize;
        public nint HwndCaret;
        public NativeRect RcCaret;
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
        public KeybdInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public nint DwExtraInfo;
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
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventProc callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hook);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, [Out] char[] className, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo pgui);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern nint GetWindowDpiAwarenessContext(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogicalToPhysicalPointForPerMonitorDPI(nint hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);
}
