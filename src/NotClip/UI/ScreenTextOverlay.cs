using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using NotClip.Core;
using NotClip.Platform;

namespace NotClip.UI;

/// <summary>
/// Hold Ctrl, then click a line to copy it or drag across text to copy exactly that part. NotClip draws its own
/// highlight, left to right as the text looks on screen, and copies the text in reading order. UI thread only.
/// </summary>
internal sealed class ScreenTextOverlay : IDisposable
{
    private const int DRAG_THRESHOLD_PX = 4;

    /// <summary>
    /// Chrome and Edge build what they share with accessibility only once asked: the first check over them finds no text.
    /// A place without text is checked again this many times while Ctrl is held, even if the pointer stays put.
    /// </summary>
    private const int MAX_RECHECKS = 20;
    private static readonly TimeSpan _recheckDelay = TimeSpan.FromMilliseconds(150);
    private const int HINT_OFFSET_PX = 18;
    private const int MIN_AREA_HEIGHT_PX = 24;
    private const string HINT = "Drag across text to copy it, or click a line";
    private const string NO_TEXT_HINT = "⚠ Text not made available by app";
    private static readonly TimeSpan _copiedDisplay = TimeSpan.FromMilliseconds(500);
    private static readonly IBrush _highlightBrush = new SolidColorBrush(Color.Parse("#5539C27A")); // Green while dragging, as copied but lighter.
    private static readonly IBrush _copiedBrush = new SolidColorBrush(Color.Parse("#7739C27A"));
    private static readonly IBrush _warningBrush = new SolidColorBrush(Color.Parse("#E3B341"));
    private static readonly IBrush _copiedIconBrush = new SolidColorBrush(Color.Parse("#39C27A"));

    // The clipboard drawn in NotClip's own windows (Theme.axaml's IconClipboard).
    private static readonly Geometry _clipboardGeometry = Geometry.Parse("F1 M6 4h2V3a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v1h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2zM6 6v14h12V6h-2v1a1 1 0 0 1-1 1H9a1 1 0 0 1-1-1V6H6z");

    private readonly IScreenTextTrigger _trigger;
    private readonly IScreenTextReader _reader;
    private readonly PasteController _controller;
    private readonly OverlayWindow _highlight = new();
    private readonly OverlayWindow _hint = new();
    private readonly DispatcherTimer _fade;
    private Task<bool> _begin = Task.FromResult(false);
    private bool _active;
    private bool _pressed;
    private bool _dragging;
    private bool _selecting;
    private bool _noText;
    private PixelPoint _pressedAt;
    private PixelPoint? _pendingEnd;
    private PixelPoint? _pendingCheck;
    private PixelPoint _pointer;
    private bool _checking;
    private int _rechecks;
    private int _gesture;
    private long _hoverPoint; // The newest hover point (packed X, Y), written on the hook thread.
    private int _hoverPosted;

    public ScreenTextOverlay(IScreenTextTrigger trigger, IScreenTextReader reader, PasteController controller)
    {
        _trigger = trigger;
        _reader = reader;
        _controller = controller;
        _fade = new DispatcherTimer(_copiedDisplay, DispatcherPriority.Background, (_, _) => Fade());

        _trigger.Activated += OnActivated;
        _trigger.Deactivated += OnDeactivated;
        _trigger.Pressed += OnPressed;
        _trigger.Moved += OnMoved;
        _trigger.Hovered += OnHovered;
        _trigger.Released += OnReleased;
    }

    public void Dispose()
    {
        _trigger.Activated -= OnActivated;
        _trigger.Deactivated -= OnDeactivated;
        _trigger.Pressed -= OnPressed;
        _trigger.Moved -= OnMoved;
        _trigger.Hovered -= OnHovered;
        _trigger.Released -= OnReleased;
        _fade.Stop();
        _highlight.CloseForGood();
        _hint.CloseForGood();
    }

    // Trigger events arrive on the hook thread.
    private void OnActivated(object? sender, ScreenPointEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        _active = true;
        _noText = false;
        _rechecks = 0;
        _pointer = e.Point;
        _fade.Stop();
        _highlight.Hide();
        ShowHint(HINT, e.Point);
        _ = PrepareAsync(e.Point);
    });

    /// <summary>The pointer moved with Ctrl held: the hint follows it, and what's under it is checked again.</summary>
    /// Moves come far faster than the UI draws: one post at a time, which takes the newest point when it runs.
    private void OnHovered(object? sender, ScreenPointEventArgs e)
    {
        Interlocked.Exchange(ref _hoverPoint, Pack(e.Point));
        if (Interlocked.Exchange(ref _hoverPosted, 1) == 0)
        {
            Dispatcher.UIThread.Post(OnHoverPosted);
        }
    }

    /// <summary>A screen point in one long, so the hook thread can hand it over atomically (X high, Y low; either may be negative).</summary>
    internal static long Pack(PixelPoint point) => ((long)point.X << 32) | (uint)point.Y;

    internal static PixelPoint Unpack(long packed) => new((int)(packed >> 32), (int)packed);

    private void OnHoverPosted()
    {
        Volatile.Write(ref _hoverPosted, 0);
        var point = Unpack(Interlocked.Read(ref _hoverPoint));
        if (!_active || _pressed)
        {
            return;
        }

        _pointer = point;
        if (!_fade.IsEnabled)
        {
            ShowHint(_noText ? NO_TEXT_HINT : HINT, point, _noText);
        }

        _ = PrepareAsync(point);
    }

    /// <summary>
    /// Reads the text under the pointer while Ctrl is held, and whether a drag there is the app's to select; again as the
    /// pointer moves, one check at a time for its newest place. An app that doesn't share its text is said so at once.
    /// </summary>
    private async Task PrepareAsync(PixelPoint point)
    {
        _pendingCheck = point;
        if (_checking)
        {
            return; // The check in progress picks up the newest place when it's done.
        }

        _checking = true;
        try
        {
            while (_pendingCheck is { } at && _active && !_pressed)
            {
                _pendingCheck = null;
                var place = await _reader.PrepareAsync(at);
                if (!_active || _pressed)
                {
                    return; // A press keeps what was decided before it.
                }

                _trigger.LetAppSelect = place.AppSelects;
                // A browser shares a page's text only once asked (a big page takes over half a second): said to have none
                // only once it still hasn't after every recheck.
                var noText = !place.TextShared && place.AppSelects && _rechecks >= MAX_RECHECKS;
                if (noText != _noText && noText)
                {
                    Trace.TraceInformation($"Hold-Ctrl at {at}: text not made available by the app there.");
                }

                _noText = noText;
                if (!_fade.IsEnabled)
                {
                    ShowHint(_noText ? NO_TEXT_HINT : HINT, _pointer, _noText);
                }

                if (!place.TextShared && place.AppSelects && _pendingCheck is null && _rechecks < MAX_RECHECKS)
                {
                    _rechecks++;
                    await Task.Delay(_recheckDelay);
                    _pendingCheck ??= _pointer;
                }
            }
        }
        finally
        {
            _checking = false;
        }
    }

    private void OnDeactivated(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        _active = false;
        if (!_pressed && !_fade.IsEnabled)
        {
            _hint.Hide();
            _highlight.Hide();
        }
    });

    private void OnPressed(object? sender, ScreenPointEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        _gesture++;
        _pressed = true;
        _dragging = false;
        _pressedAt = e.Point;
        _fade.Stop();

        // Out of the way first: what's under the pointer must be the app, not NotClip's own windows.
        _hint.Hide();
        _highlight.Hide();
        _begin = _reader.BeginAsync(e.Point);
    });

    private void OnMoved(object? sender, ScreenPointEventArgs e) => Dispatcher.UIThread.Post(async () =>
    {
        if (!_pressed)
        {
            return;
        }

        if (!_dragging && Math.Abs(e.Point.X - _pressedAt.X) < DRAG_THRESHOLD_PX && Math.Abs(e.Point.Y - _pressedAt.Y) < DRAG_THRESHOLD_PX)
        {
            return;
        }

        _dragging = true;
        _pendingEnd = e.Point;
        if (_selecting)
        {
            return; // The selection in progress picks up the newest point when it's done.
        }

        _selecting = true;
        try
        {
            var gesture = _gesture;
            while (_pendingEnd is { } end && _pressed && gesture == _gesture)
            {
                _pendingEnd = null;
                if (!await _begin)
                {
                    break;
                }

                var selection = await _reader.SelectAsync(end);
                if (_pressed && gesture == _gesture)
                {
                    ShowHighlight(selection?.Boxes ?? [], _highlightBrush);
                }
            }
        }
        finally
        {
            _selecting = false;
        }
    });

    private void OnReleased(object? sender, ScreenPointEventArgs e) => Dispatcher.UIThread.Post(async () =>
    {
        if (!_pressed)
        {
            return;
        }

        _pressed = false;
        var gesture = _gesture;
        Trace.TraceInformation($"{DateTime.Now:HH:mm:ss.fff} Released at {e.Point}: app selected {e.AppSelected}, dragged {_dragging}.");
        if (e.AppSelected)
        {
            // The app selected the text itself: its copy, put right and broken into the lines on screen.
            var lines = await _reader.AppSelectionAsync(e.Point);
            var ours = lines is null ? string.Empty : RtlText.FixCopied(lines.Text) ?? lines.Text;
            var fromApp = await _controller.CopyScreenTextAsync(ours, _reader.CopyInAppAsync);
            Trace.TraceInformation($"{DateTime.Now:HH:mm:ss.fff} App's selection: read {lines?.Text.Length ?? -1} chars, copied {fromApp?.Length ?? -1}.");
            if (gesture == _gesture)
            {
                if (fromApp is not null)
                {
                    // Green over the lines copied, or over the area dragged where the app doesn't say where they are.
                    ShowHighlight(lines?.Boxes is { Count: > 0 } boxes ? boxes : [DraggedArea(_pressedAt, e.Point)], _copiedBrush);
                }

                ShowCopied(fromApp is not null, "Nothing selected to copy", e.Point);
                _fade.Stop();
                _fade.Start();
            }

            return;
        }

        var began = await _begin;
        var selection = !began ? null : _dragging ? await _reader.SelectAsync(e.Point) : await _reader.LineAsync();
        Trace.TraceInformation($"{DateTime.Now:HH:mm:ss.fff} Read: began {began}, selected {selection?.Text.Length ?? -1} chars.");
        if (gesture != _gesture)
        {
            return; // A newer click took over.
        }

        if (selection is null)
        {
            _highlight.Hide();
            ShowHint(NO_TEXT_HINT, e.Point, warning: true);
        }
        else
        {
            var text = RtlText.FixCopied(selection.Text) ?? selection.Text;
            var copied = await _controller.CopyScreenTextAsync(text, _reader.CopyInAppAsync, _reader.ClearAppSelectionAsync);
            ShowHighlight(selection.Boxes, _copiedBrush);
            ShowCopied(copied is not null, "Couldn't copy: try again", e.Point);
        }

        _fade.Stop();
        _fade.Start();
    });

    /// <summary>The rectangle between two corners, at least a line high so a sideways drag still shows.</summary>
    private static PixelRect DraggedArea(PixelPoint a, PixelPoint b)
    {
        var top = Math.Min(a.Y, b.Y);
        var height = Math.Max(Math.Abs(a.Y - b.Y), MIN_AREA_HEIGHT_PX);
        return new PixelRect(Math.Min(a.X, b.X), top - (height == MIN_AREA_HEIGHT_PX ? MIN_AREA_HEIGHT_PX / 2 : 0), Math.Max(Math.Abs(a.X - b.X), 1), height);
    }


    private void Fade()
    {
        _fade.Stop();
        _highlight.Hide();
        if (_active)
        {
            ShowHint(_noText ? NO_TEXT_HINT : HINT, _pressedAt, _noText);
        }
        else
        {
            _hint.Hide();
        }
    }

    /// <summary>A green clipboard by the pointer for a moment once it's copied (no words to read); otherwise why not.</summary>
    private void ShowCopied(bool copied, string failure, PixelPoint near)
    {
        if (copied)
        {
            _hint.ShowCopied(new PixelPoint(near.X + HINT_OFFSET_PX, near.Y + HINT_OFFSET_PX));
        }
        else
        {
            ShowHint(failure, near);
        }
    }

    private void ShowHint(string message, PixelPoint near, bool warning = false)
    {
        _hint.ShowHint(message, new PixelPoint(near.X + HINT_OFFSET_PX, near.Y + HINT_OFFSET_PX), warning);
    }

    private void ShowHighlight(IReadOnlyList<PixelRect> boxes, IBrush brush)
    {
        if (boxes.Count == 0)
        {
            _highlight.Hide();
            return;
        }

        _highlight.ShowBoxes(boxes, brush);
    }

    /// <summary>A borderless, always-on-top window that never takes focus: the highlight, or the hint by the pointer.</summary>
    private sealed class OverlayWindow : Window
    {
        private const int GWL_EX_STYLE = -20;
        private const nint WS_EX_TRANSPARENT = 0x20;
        private const nint WS_EX_LAYERED = 0x80000;
        private const nint WS_EX_NO_ACTIVATE = 0x8000000;
        private const nint HWND_TOPMOST = -1;
        private const uint SWP_NO_ACTIVATE = 0x0010;
        private const int UNDERLINE_PX = 3;

        private readonly Canvas _canvas = new();
        private bool _closingForGood;

        public OverlayWindow()
        {
            SystemDecorations = SystemDecorations.None;
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            CanResize = false;
            IsHitTestVisible = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Title = "NotClip screen text";
            Content = _canvas;

            // Shown again and again: closed some other way (Alt+F4 once it had focus), the next Show would throw.
            Closing += (_, e) =>
            {
                if (!_closingForGood)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
            Opened += (_, _) => MakeClickThrough();
        }

        public void CloseForGood()
        {
            _closingForGood = true;
            Close();
        }

        /// <summary>
        /// Clicks go straight through to the app underneath, and the window never takes focus (a click on the fading
        /// highlight would otherwise land on NotClip).
        /// </summary>
        private void MakeClickThrough()
        {
            if (TryGetPlatformHandle()?.Handle is not { } handle)
            {
                return;
            }

            if (OperatingSystem.IsLinux())
            {
                X11Windows.MakeClickThrough(handle);
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var style = GetWindowLongPtr(handle, GWL_EX_STYLE);
            SetWindowLongPtr(handle, GWL_EX_STYLE, style | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NO_ACTIVATE);
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern nint GetWindowLongPtr(nint window, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern nint SetWindowLongPtr(nint window, int index, nint value);

        public void ShowBoxes(IReadOnlyList<PixelRect> boxes, IBrush brush)
        {
            // Linux without a compositor: nothing is see-through, so a mark would hide the text under it. It's drawn
            // as a line under the text instead.
            if (OperatingSystem.IsLinux() && ActualTransparencyLevel == WindowTransparencyLevel.None)
            {
                boxes = [.. boxes.Select(box => new PixelRect(box.X, box.Bottom - UNDERLINE_PX, box.Width, UNDERLINE_PX))];
            }

            // Over the screen's work area, so a drag only redraws the marks: a window moved at every step (a drag
            // leftwards) kept showing its old marks until the drag ended.
            var union = boxes.Aggregate((all, box) => all.Union(box));
            var bounds = Screens.ScreenFromPoint(union.Position)?.WorkingArea is { } area && area.Contains(union) ? area : union;
            var scale = ScaleAt(bounds.Position);
            _canvas.Children.Clear();
            foreach (var box in boxes)
            {
                var mark = new Border { Background = brush, CornerRadius = new CornerRadius(2), Width = box.Width / scale, Height = box.Height / scale };
                Canvas.SetLeft(mark, (box.X - bounds.X) / scale);
                Canvas.SetTop(mark, (box.Y - bounds.Y) / scale);
                _canvas.Children.Add(mark);
            }

            Place(bounds.Position, bounds.Width / scale, bounds.Height / scale);

            // Linux: the window is cut to the marks, so without a compositor (no see-through windows) the rest of the
            // screen isn't covered in black.
            if (OperatingSystem.IsLinux() && TryGetPlatformHandle()?.Handle is { } window)
            {
                X11Windows.CutTo(window, [.. boxes.Select(box => new PixelRect(box.X - bounds.X, box.Y - bounds.Y, box.Width, box.Height))]);
            }
        }

        /// <summary>A green clipboard: what's dragged over was copied.</summary>
        public void ShowCopied(PixelPoint at)
        {
            var icon = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#F21C1F29")),
                BorderBrush = _copiedIconBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6),
                Child = new Avalonia.Controls.Shapes.Path { Data = _clipboardGeometry, Fill = _copiedIconBrush, Width = 18, Height = 18, Stretch = Stretch.Uniform },
            };
            _canvas.Children.Clear();
            _canvas.Children.Add(icon);
            icon.Measure(Size.Infinity);
            Place(at, icon.DesiredSize.Width, icon.DesiredSize.Height);
        }

        public void ShowHint(string message, PixelPoint at, bool warning)
        {
            var content = new TextBlock { Text = message, Foreground = Brushes.White, FontSize = 12.5, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis };
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#F21C1F29")),
                BorderBrush = warning ? _warningBrush : new SolidColorBrush(Color.Parse("#40FFFFFF")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 6),
                Child = content,
            };
            // Measured once in the window, in the font it's drawn in: measured on its own it came out too narrow for an
            // Arabic quote, and was cut off.
            _canvas.Children.Clear();
            _canvas.Children.Add(pill);
            pill.Measure(Size.Infinity);
            Place(at, pill.DesiredSize.Width, pill.DesiredSize.Height);
        }

        private void Place(PixelPoint position, double width, double height)
        {
            if (OperatingSystem.IsLinux() && TryGetPlatformHandle()?.Handle is { } window)
            {
                X11Windows.CutTo(window, null);
            }

            if (IsVisible && Position == position && Math.Abs(Width - Math.Max(1, width)) < 0.5 && Math.Abs(Height - Math.Max(1, height)) < 0.5)
            {
                return;
            }

            Position = position;
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            if (!IsVisible)
            {
                Show();
            }

            // Windows: moved and sized at once, now. Avalonia sizes the window on its next layout pass, which a drag
            // keeps putting off: the window sat at its new place with its old size, cutting the start of the drag off.
            if (OperatingSystem.IsWindows() && TryGetPlatformHandle()?.Handle is { } handle)
            {
                var scale = ScaleAt(position);
                SetWindowPos(handle, HWND_TOPMOST, position.X, position.Y, (int)Math.Ceiling(Width * scale), (int)Math.Ceiling(Height * scale), SWP_NO_ACTIVATE);
            }
        }

        private double ScaleAt(PixelPoint point) => Screens.ScreenFromPoint(point)?.Scaling ?? 1;
    }
}
