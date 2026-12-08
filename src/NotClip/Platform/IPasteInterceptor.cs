using Avalonia;

namespace NotClip.Platform;

internal sealed class PasteKeyEventArgs(nint targetWindow, PixelPoint anchor) : EventArgs
{
    /// <summary>Native handle of the window that had focus when Ctrl+V was pressed.</summary>
    public nint TargetWindow { get; } = targetWindow;

    /// <summary>Screen position (physical pixels) of the caret if known, otherwise the mouse pointer.</summary>
    public PixelPoint Anchor { get; } = anchor;
}

/// <summary>
/// Globally intercepts Ctrl+V (without Shift/Alt/Win) so NotClip can decide what gets pasted.
/// Events are raised on a background thread; handlers must marshal to the UI thread.
/// </summary>
internal interface IPasteInterceptor : IDisposable
{
    public event EventHandler<PasteKeyEventArgs>? PastePressed;

    /// <summary>Raised when the V key of an intercepted Ctrl+V is released.</summary>
    public event EventHandler? PasteReleased;

    public bool IsSupported { get; }

    /// <summary>When false, Ctrl+V passes straight through to the focused app (OS default behaviour).</summary>
    public bool InterceptEnabled { get; set; }

    public void Start();

    /// <summary>
    /// Refocuses <paramref name="targetWindow"/> and sends it a Ctrl+V that bypasses interception.
    /// Returns false (and sends nothing) if the target could not be focused, so text never lands in the wrong app.
    /// </summary>
    public Task<bool> SendPasteAsync(nint targetWindow);

    /// <summary>
    /// The last window of another app that had focus (never NotClip's own, the desktop or the taskbar), or 0 if
    /// there's none yet. Clicking a bookmark pastes there when the page wasn't opened with Ctrl+V.
    /// </summary>
    public nint LastAppWindow { get; }

    /// <summary>Brings one of NotClip's own windows to the foreground despite focus-stealing rules.</summary>
    public void ForceForeground(nint windowHandle);
}
