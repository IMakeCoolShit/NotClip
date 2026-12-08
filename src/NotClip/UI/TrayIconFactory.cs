using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace NotClip.UI;

/// <summary>Draws the app icon at runtime so no binary assets are needed.</summary>
internal static class TrayIconFactory
{
    private const int ICON_SIZE = 64;
    private const double CORNER_RADIUS = 14;
    private const double GLYPH_SIZE = 42;
    private const string GLYPH = "N";
    private static readonly Color _gradientStart = Color.FromRgb(0xFF, 0xB5, 0x47);
    private static readonly Color _gradientMiddle = Color.FromRgb(0xFF, 0x6A, 0x3D);
    private static readonly Color _gradientEnd = Color.FromRgb(0xFF, 0x3D, 0x7F);

    public static WindowIcon Create()
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(ICON_SIZE, ICON_SIZE), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var accent = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(_gradientStart, 0),
                    new GradientStop(_gradientMiddle, 0.5),
                    new GradientStop(_gradientEnd, 1),
                },
            };
            context.DrawRectangle(accent, null, new RoundedRect(new Rect(0, 0, ICON_SIZE, ICON_SIZE), CORNER_RADIUS));
            var text = new FormattedText(GLYPH, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Black), GLYPH_SIZE, Brushes.White);
            context.DrawText(text, new Point((ICON_SIZE - text.Width) / 2, (ICON_SIZE - text.Height) / 2));
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream);
        stream.Position = 0;
        return new WindowIcon(stream);
    }
}
