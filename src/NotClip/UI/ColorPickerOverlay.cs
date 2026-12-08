using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using NotClip.Platform;

namespace NotClip.UI;

/// <summary>
/// The colour picker (Tools page, and colour palette folders): freezes the screen, follows the pointer with a pixel magnifier,
/// and returns the colour you click (Esc or right-click cancels).
/// </summary>
internal static class ColorPickerOverlay
{
    private const int LOUPE_CELLS = 11;
    private const double LOUPE_CELL_SIZE = 12;
    private const double LOUPE_OFFSET = 24;
    private const double STANDARD_DPI = 96;
    private static readonly TimeSpan _hideBeforeCapture = TimeSpan.FromMilliseconds(180); // Let the window fade off screen first.

    /// <summary>Hides <paramref name="host"/> so it isn't in the frozen screen, lets you pick, then brings it back.</summary>
    public static async Task<Color?> PickHidingAsync(Window host, IScreenCapture capture)
    {
        var wasVisible = host.IsVisible;
        try
        {
            host.Hide();
            await Task.Delay(_hideBeforeCapture);
            return await PickAsync(capture, host.Screens);
        }
        finally
        {
            if (wasVisible)
            {
                host.Show();
                host.Activate();
            }
        }
    }

    public static Task<Color?> PickAsync(IScreenCapture capture, Screens screens)
    {
        var image = capture.Capture();
        if (image is null)
        {
            return Task.FromResult<Color?>(null);
        }

        var frozen = ToBitmap(image);
        var done = new TaskCompletionSource<Color?>();
        var windows = new List<Window>();

        void Finish(Color? color)
        {
            if (done.TrySetResult(color))
            {
                foreach (var window in windows)
                {
                    window.Close();
                }

                // Let the closing windows finish with the picture first.
                Dispatcher.UIThread.Post(frozen.Dispose, DispatcherPriority.Background);
            }
        }

        foreach (var screen in screens.All)
        {
            windows.Add(new PickerSurface(image, frozen, screen.Bounds, screen.Scaling, Finish, () => done.Task.IsCompleted));
        }

        foreach (var window in windows)
        {
            window.Show();
        }

        // Keyboard focus (for Esc) goes to the primary monitor's surface.
        var primary = screens.Primary?.Bounds;
        (windows.OfType<PickerSurface>().FirstOrDefault(surface => surface.ScreenBounds == primary) ?? windows.FirstOrDefault())?.Activate();
        return done.Task;
    }

    private static Bitmap ToBitmap(ScreenImage image)
    {
        var handle = GCHandle.Alloc(image.Pixels, GCHandleType.Pinned);
        try
        {
            return new Bitmap(
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque,
                handle.AddrOfPinnedObject(),
                new PixelSize(image.Bounds.Width, image.Bounds.Height),
                new Vector(STANDARD_DPI, STANDARD_DPI),
                image.Stride);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>One monitor's frozen picture with the magnifier on top.</summary>
    private sealed class PickerSurface : Window
    {
        private readonly ScreenImage _image;
        private readonly Bitmap _frozen;
        private readonly double _scale;
        private readonly Action<Color?> _finish;
        private readonly Func<bool> _isFinished;
        private readonly Canvas _canvas = new();
        private readonly Border _loupe;
        private readonly Image _zoom = new() { Width = LOUPE_CELLS * LOUPE_CELL_SIZE, Height = LOUPE_CELLS * LOUPE_CELL_SIZE, Stretch = Stretch.Fill };
        private readonly Border _swatch = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(4), BorderBrush = Brushes.White, BorderThickness = new Thickness(1) };
        private readonly TextBlock _hex = new() { FontWeight = FontWeight.SemiBold, FontSize = 12.5, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };

        public PickerSurface(ScreenImage image, Bitmap frozen, PixelRect screenBounds, double scale, Action<Color?> finish, Func<bool> isFinished)
        {
            _isFinished = isFinished;
            _image = image;
            _frozen = frozen;
            _scale = scale;
            _finish = finish;
            ScreenBounds = screenBounds;

            // Closed any other way (Alt+F4, the session ending): cancel the pick, closing the other screens' surfaces.
            Closed += (_, _) => _finish(null);

            SystemDecorations = SystemDecorations.None;
            Topmost = true;
            ShowInTaskbar = false;
            CanResize = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Title = "NotClip color picker";
            Position = screenBounds.Position;
            Width = screenBounds.Width / scale;
            Height = screenBounds.Height / scale;
            Cursor = new Cursor(StandardCursorType.Cross);

            // This monitor's slice of the frozen desktop, pixel for pixel.
            var slice = new PixelRect(screenBounds.X - image.Bounds.X, screenBounds.Y - image.Bounds.Y, screenBounds.Width, screenBounds.Height);
            var backdrop = new Image { Source = new CroppedBitmap(frozen, slice), Width = Width, Height = Height, Stretch = Stretch.Fill };
            RenderOptions.SetBitmapInterpolationMode(_zoom, BitmapInterpolationMode.None);

            var center = new Border
            {
                Width = LOUPE_CELL_SIZE,
                Height = LOUPE_CELL_SIZE,
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                BoxShadow = BoxShadows.Parse("0 0 0 1 #99000000"),
            };
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(10, 7), Children = { _swatch, _hex } };
            _loupe = new Border
            {
                CornerRadius = new CornerRadius(14),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.Parse("#F21C1F29")),
                BorderBrush = new SolidColorBrush(Color.Parse("#40FFFFFF")),
                BorderThickness = new Thickness(1),
                BoxShadow = BoxShadows.Parse("0 10 30 0 #99000000"),
                IsHitTestVisible = false,
                IsVisible = false,
                Child = new StackPanel { Children = { new Panel { Children = { _zoom, center } }, label } },
            };

            _canvas.Children.Add(backdrop);
            _canvas.Children.Add(_loupe);
            Content = _canvas;

            PointerMoved += (_, e) => Follow(e.GetPosition(_canvas));
            PointerExited += (_, _) => _loupe.IsVisible = false;
            PointerPressed += (_, e) =>
            {
                if (_isFinished())
                {
                    return;
                }

                var point = e.GetCurrentPoint(_canvas);
                e.Handled = true;
                _finish(point.Properties.IsRightButtonPressed ? null : _image.ColorAt(ToDesktop(point.Position)));
            };
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    _finish(null);
                }
            };
        }

        public PixelRect ScreenBounds { get; }

        private PixelPoint ToDesktop(Point position) => new(
            ScreenBounds.X + (int)Math.Floor(position.X * _scale),
            ScreenBounds.Y + (int)Math.Floor(position.Y * _scale));

        private void Follow(Point position)
        {
            // Once a colour is picked the frozen picture is on its way out: a pointer move still queued for a closing
            // surface must not draw from it (that crashed the whole app).
            if (_isFinished())
            {
                return;
            }

            var desktop = ToDesktop(position);
            if (_image.ColorAt(desktop) is not { } color)
            {
                _loupe.IsVisible = false;
                return;
            }

            // The pixels around the pointer, blown up without smoothing.
            var half = LOUPE_CELLS / 2;
            var area = new PixelRect(desktop.X - _image.Bounds.X - half, desktop.Y - _image.Bounds.Y - half, LOUPE_CELLS, LOUPE_CELLS)
                .Intersect(new PixelRect(0, 0, _image.Bounds.Width, _image.Bounds.Height));
            _zoom.Source = new CroppedBitmap(_frozen, area);
            _swatch.Background = new SolidColorBrush(color);
            _hex.Text = ColorText.Hex(color);
            _loupe.IsVisible = true;

            // Sit below-right of the pointer, flipping near the edges.
            _loupe.Measure(Size.Infinity);
            var size = _loupe.DesiredSize;
            var left = position.X + LOUPE_OFFSET + size.Width > Width ? position.X - LOUPE_OFFSET - size.Width : position.X + LOUPE_OFFSET;
            var top = position.Y + LOUPE_OFFSET + size.Height > Height ? position.Y - LOUPE_OFFSET - size.Height : position.Y + LOUPE_OFFSET;
            Canvas.SetLeft(_loupe, left);
            Canvas.SetTop(_loupe, top);
        }
    }
}

/// <summary>Colour formats for display and copying.</summary>
internal static class ColorText
{
    private const int CSS_RGBA_HEX_LENGTH = 8;
    private static readonly int[] _bareHexLengths = [3, 6];

    /// <summary>Reads a colour code someone might paste: #FF8A3D, FF8A3D, #F83, rgb(255, 138, 61) or a colour name.</summary>
    public static bool TryParse(string? text, out Color color)
    {
        color = default;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Contains('\n'))
        {
            return false;
        }

        // Pasted codes are CSS/design-tool style: 8 digits are RRGGBBAA. Avalonia reads #AARRGGBB, so move the alpha.
        var hex = trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
        if (hex.Length == CSS_RGBA_HEX_LENGTH && hex.All(Uri.IsHexDigit))
        {
            return Color.TryParse($"#{hex[6..]}{hex[..6]}", out color);
        }

        if (Color.TryParse(trimmed, out color))
        {
            return true;
        }

        if (_bareHexLengths.Contains(trimmed.Length) && trimmed.All(Uri.IsHexDigit) && Color.TryParse($"#{trimmed}", out color))
        {
            return true;
        }

        return TryParseRgb(trimmed, out color);
    }

    private static bool TryParseRgb(string text, out Color color)
    {
        color = default;
        var open = text.IndexOf('(');
        if (open < 0 || !text.EndsWith(')') || !text[..open].Trim().StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = text[(open + 1)..^1].Split(',');
        if (parts.Length < 3 || !byte.TryParse(parts[0].Trim(), out var r) || !byte.TryParse(parts[1].Trim(), out var g) || !byte.TryParse(parts[2].Trim(), out var b))
        {
            return false;
        }

        color = Color.FromRgb(r, g, b);
        return true;
    }

    public static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    public static string Rgb(Color color) => $"rgb({color.R}, {color.G}, {color.B})";

    public static string Hsl(Color color)
    {
        var hsl = color.ToHsl();
        return $"hsl({Math.Round(hsl.H)}, {Math.Round(hsl.S * 100)}%, {Math.Round(hsl.L * 100)}%)";
    }
}
