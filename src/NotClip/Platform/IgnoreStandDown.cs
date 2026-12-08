using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotClip.Platform;

/// <summary>
/// Keeps a hook thread's low-level input hooks out of the way of ignored apps (<see cref="IgnoreList.MustStandDown"/>):
/// while an ignored app (a game) is in front they're removed altogether, so NotClip sees, delays and sends nothing
/// there; they come back once another app is in front. Checked whenever the app in front changes and every couple of
/// seconds (a game can go full screen without that). Create, use and
/// dispose on the hook thread, whose message loop passes its messages to <see cref="HandleMessage"/>.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class IgnoreStandDown : IDisposable
{
    private const uint WM_TIMER = 0x0113;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WIN_EVENT_OUT_OF_CONTEXT = 0x0000;
    private const uint WIN_EVENT_SKIP_OWN_PROCESS = 0x0002;
    private const uint CHECK_INTERVAL_MS = 2000;
    private const int VK_L_BUTTON = 0x01;
    private const int VK_R_BUTTON = 0x02;
    private const int VK_M_BUTTON = 0x04;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_V = 0x56;
    private const int KEY_DOWN_BIT = 0x8000;
    private static readonly TimeSpan _renewEvery = TimeSpan.FromMinutes(1);
    private static readonly int[] _heldKeys = [VK_L_BUTTON, VK_R_BUTTON, VK_M_BUTTON, VK_SHIFT, VK_CONTROL, VK_MENU, VK_V];

    private readonly Func<bool> _mustStandDown;
    private readonly Func<bool> _install;
    private readonly Action _uninstall;
    private readonly string _name;
    private readonly WinEventProc _foregroundProc;
    private readonly nint _foregroundHook;
    private readonly nuint _timer;
    private bool _installed;
    private bool _removedForIgnored;
    private long _installedAt;

    /// <param name="install">Puts the hooks in; false if that failed.</param>
    /// <param name="uninstall">Takes them out (and forgets any key or button it was tracking).</param>
    /// <param name="name">What the hooks are for, for the log.</param>
    /// <param name="mustStandDown">When to keep out (the ignore list, by default).</param>
    public IgnoreStandDown(Func<bool> install, Action uninstall, string name, Func<bool>? mustStandDown = null)
    {
        _mustStandDown = mustStandDown ?? IgnoreList.MustStandDown;
        _install = install;
        _uninstall = uninstall;
        _name = name;
        _foregroundProc = (_, _, _, _, _, _, _) => Update();
        _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _foregroundProc, 0, 0, WIN_EVENT_OUT_OF_CONTEXT | WIN_EVENT_SKIP_OWN_PROCESS);
        _timer = SetTimer(0, 0, CHECK_INTERVAL_MS, 0);
        Update();
    }

    private delegate void WinEventProc(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time);

    /// <summary>Handles this class's own timer message; true if it was one.</summary>
    public bool HandleMessage(uint message, nint timerId)
    {
        if (message != WM_TIMER || (nuint)timerId != _timer)
        {
            return false;
        }

        Update();
        return true;
    }

    public void Dispose()
    {
        if (_foregroundHook != 0)
        {
            UnhookWinEvent(_foregroundHook);
        }

        if (_timer != 0)
        {
            KillTimer(0, _timer);
        }

        if (_installed)
        {
            _uninstall();
            _installed = false;
        }
    }

    /// <summary>Puts the hooks in or takes them out for what's in front now.</summary>
    internal void Update()
    {
        try
        {
            var ignored = _mustStandDown();
            if (ignored && !_removedForIgnored)
            {
                if (_installed)
                {
                    _uninstall();
                    _installed = false;
                }

                Trace.TraceInformation($"{_name}: paused for an ignored app (no input hooks).");
            }
            else if (!ignored && !_installed)
            {
                _installed = _install();
                _installedAt = Environment.TickCount64;
                if (_installed && _removedForIgnored)
                {
                    Trace.TraceInformation($"{_name}: back on.");
                }
            }
            else if (!ignored && Environment.TickCount64 - _installedAt >= (long)_renewEvery.TotalMilliseconds && NothingHeld())
            {
                // Windows takes a low-level hook out without a word if it's ever too slow to answer (a stalled PC, a
                // debugger): put them in afresh now and then, while no key or button is down, so that never lasts.
                _uninstall();
                _installed = _install();
                _installedAt = Environment.TickCount64;
            }

            _removedForIgnored = ignored;
        }
        catch (Exception ex)
        {
            // An exception escaping a hook or timer callback on this thread would end its message loop.
            Trace.TraceError($"{_name}: checking the ignore list failed: {ex}");
        }
    }

    private static bool NothingHeld() => _heldKeys.All(key => (GetAsyncKeyState(key) & KEY_DOWN_BIT) == 0);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventProc callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hook);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hWnd, nuint nIdEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(nint hWnd, nuint uIdEvent);
}
