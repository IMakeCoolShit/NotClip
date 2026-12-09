using Avalonia;

namespace NotClip.Platform;

/// <summary>A point on the desktop, in physical pixels.</summary>
internal sealed class ScreenPointEventArgs(PixelPoint point, bool appSelected = false) : EventArgs
{
    public PixelPoint Point { get; } = point;

    /// <summary>On release: the drag went to the app, which selected the text itself.</summary>
    public bool AppSelected { get; } = appSelected;
}

/// <summary>
/// The "hold Ctrl" gesture for copying text from the screen: Ctrl held on its own starts it, then the left mouse button
/// is NotClip's (the app underneath doesn't get the click) until it is let go. Events arrive on a background thread.
/// </summary>
internal interface IScreenTextTrigger : IDisposable
{
    public bool IsSupported { get; }

    /// <summary>Ctrl has been held on its own long enough: the gesture is on, at the pointer.</summary>
    public event EventHandler<ScreenPointEventArgs>? Activated;

    /// <summary>Ctrl was let go (or Esc, another key or the right button cancelled). A drag in progress still ends with <see cref="Released"/>.</summary>
    public event EventHandler? Deactivated;

    public event EventHandler<ScreenPointEventArgs>? Pressed;

    /// <summary>The pointer moved with the button down (only between <see cref="Pressed"/> and <see cref="Released"/>).</summary>
    public event EventHandler<ScreenPointEventArgs>? Moved;

    /// <summary>The pointer moved while the gesture is on and no button is down, so what's under it can be checked again.</summary>
    public event EventHandler<ScreenPointEventArgs>? Hovered;

    public event EventHandler<ScreenPointEventArgs>? Released;

    /// <summary>
    /// A drag goes to the app (without Ctrl), which selects the text itself the usual way; a click stays NotClip's. On
    /// when the gesture starts unless NotClip selects left to right itself, and kept up to date while it's on.
    /// </summary>
    public bool LetAppSelect { get; set; }

    public void Start();
}

/// <summary>What's under the pointer when the gesture starts.</summary>
/// <param name="TextShared">The app there shares its text, so NotClip can read it.</param>
/// <param name="AppSelects">A drag there goes to the app, which selects the text itself.</param>
internal sealed record ScreenTextPlace(bool TextShared, bool AppSelects);

/// <summary>Text picked off the screen, with where it sits (physical pixels) for highlighting.</summary>
internal sealed record ScreenTextSelection(string Text, IReadOnlyList<PixelRect> Boxes);

/// <summary>Reads real text (never pixels) from the app under a point, through the OS accessibility interface.</summary>
internal interface IScreenTextReader : IDisposable
{
    /// <summary>
    /// Reads the text on screen around a point ahead of time (the gesture just started there): whether the app shares
    /// its text, and whether a drag there is the app's to select (NotClip isn't set to select left to right itself, or
    /// the app shares no text to select).
    /// </summary>
    public Task<ScreenTextPlace> PrepareAsync(PixelPoint point);

    /// <summary>
    /// What the app itself has selected at <paramref name="point"/>, line by line as it's drawn on screen; null if the
    /// app doesn't share its text. Its own copy (<see cref="CopyInAppAsync"/>) then copies that selection.
    /// </summary>
    public Task<ScreenTextSelection?> AppSelectionAsync(PixelPoint point);

    /// <summary>Starts at a point; false if there's no readable text there.</summary>
    public Task<bool> BeginAsync(PixelPoint start);

    /// <summary>
    /// Everything between the start point and <paramref name="end"/> as it looks on screen, read left to right: on one
    /// line, the characters between the two points; across lines, from the start to the line's end, whole lines, then
    /// up to the end point. Returned in reading order.
    /// </summary>
    public Task<ScreenTextSelection?> SelectAsync(PixelPoint end);

    /// <summary>The whole line at the start point.</summary>
    public Task<ScreenTextSelection?> LineAsync();

    /// <summary>
    /// Selects the text last returned in the app itself and has the app copy it (Ctrl+C), so its own copy can be checked
    /// against NotClip's; where the app selected the text itself, only copies it. False if that can't be done (the app
    /// isn't the one in front, or can't select text).
    /// </summary>
    public Task<bool> CopyInAppAsync();

    /// <summary>
    /// Takes away the selection <see cref="CopyInAppAsync"/> made in the app once its copy is done: it was only there for
    /// the copy, and it can cover more on screen than was dragged over (the app selects in its own order).
    /// </summary>
    public Task ClearAppSelectionAsync();
}

/// <summary>
/// Picks the screen-text pieces for the current OS: UI Automation on Windows; AT-SPI on an X11 desktop on Linux (a
/// Wayland session's XWayland included; native Wayland apps can't be watched or read from outside).
/// </summary>
internal static class ScreenTextServices
{
    private const string DISPLAY_VARIABLE = "DISPLAY";

    public static (IScreenTextTrigger Trigger, IScreenTextReader Reader)? Create(Func<bool> isEnabled, Func<bool> leftToRight)
    {
        if (OperatingSystem.IsWindows())
        {
            return (new WindowsScreenTextTrigger(isEnabled, leftToRight), new WindowsScreenTextReader(leftToRight));
        }

        if (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DISPLAY_VARIABLE)))
        {
            return (new X11ScreenTextTrigger(isEnabled), new AtspiScreenTextReader());
        }

        return null;
    }
}
