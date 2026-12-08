using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace NotClip.UI;

/// <summary>
/// Makes a window see-through: acrylic/blur where the OS supports it, plain transparency otherwise,
/// with a tint whose strength adapts so text stays readable.
/// </summary>
internal static class GlassEffect
{
    private const byte BLURRED_TINT_ALPHA = 0xD4;     // ~83%: dark even over bright pages, still shows what's behind.
    private const byte UNBLURRED_TINT_ALPHA = 0xEB;   // ~92%: no blur behind us, so tint harder.
    private const byte OPAQUE_TINT_ALPHA = 0xFF;
    private const double FRAMELESS_CORNER_RADIUS = 16;
    private static readonly Color _tintColor = Color.FromRgb(0x08, 0x09, 0x0E);

    public static void Apply(Window window, Border tint)
    {
        window.Background = Brushes.Transparent;
        window.TransparencyLevelHint =
        [
            WindowTransparencyLevel.AcrylicBlur,
            WindowTransparencyLevel.Blur,
            WindowTransparencyLevel.Transparent,
        ];

        if (OperatingSystem.IsWindows())
        {
            // Keeps Windows 11's rounded corners and shadow while we draw our own title bar.
            window.ExtendClientAreaToDecorationsHint = true;
            window.ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome;
            window.ExtendClientAreaTitleBarHeightHint = -1;
        }
        else
        {
            window.SystemDecorations = SystemDecorations.None;
        }

        UpdateTint(window, tint);
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == TopLevel.ActualTransparencyLevelProperty)
            {
                UpdateTint(window, tint);
            }
        };
    }

    /// <summary>Lets the user drag the window by <paramref name="handle"/> while <paramref name="canDrag"/> allows it.</summary>
    public static void MakeDraggable(Window window, Control handle, Func<bool> canDrag) =>
        handle.PointerPressed += (_, e) =>
        {
            if (canDrag() && e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
            {
                window.BeginMoveDrag(e);
            }
        };

    private static void UpdateTint(Window window, Border tint)
    {
        var level = window.ActualTransparencyLevel;
        var blurred = level == WindowTransparencyLevel.AcrylicBlur
            || level == WindowTransparencyLevel.Blur
            || level == WindowTransparencyLevel.Mica;
        var alpha = blurred ? BLURRED_TINT_ALPHA
            : level == WindowTransparencyLevel.Transparent ? UNBLURRED_TINT_ALPHA
            : OPAQUE_TINT_ALPHA;

        tint.Background = new SolidColorBrush(Color.FromArgb(alpha, _tintColor.R, _tintColor.G, _tintColor.B));

        // Windows rounds the frame itself; elsewhere round our own edges when the corners can be transparent.
        tint.CornerRadius = !OperatingSystem.IsWindows() && level != WindowTransparencyLevel.None
            ? new CornerRadius(FRAMELESS_CORNER_RADIUS)
            : default;
    }
}
