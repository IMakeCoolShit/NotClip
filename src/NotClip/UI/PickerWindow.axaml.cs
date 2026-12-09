using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>
/// Glass popup shown just above the paste location with recent history. Type to narrow it down; the arrow keys and the
/// mouse move one highlight, Enter or a click pastes it, 1–9 paste straight away, Tab opens the bookmarks.
/// </summary>
internal sealed partial class PickerWindow : Window
{
    private const int ANCHOR_GAP_PX = 10;
    private const int BELOW_LINE_OFFSET_PX = 28;
    private const int OFF_SCREEN_PX = -32000;
    private const int PAGE_STEP = 5;
    private const double OPEN_START_SCALE = 0.96;
    private const double OPEN_RISE_PX = 6;
    private const double FLY_OUT_DISTANCE_PX = 90;
    private static readonly TimeSpan _openDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan _flyOutDuration = TimeSpan.FromMilliseconds(170);

    private readonly PixelPoint _anchor;
    private readonly IReadOnlyList<HistoryEntry> _history;
    private readonly DateTimeOffset _openedAt = DateTimeOffset.UtcNow;
    private List<PickerItemView> _items = [];
    private int _selected = -1;
    private bool _chosen;

    // Required by the XAML loader / designer.
    public PickerWindow()
        : this([], 0, default)
    {
    }

    public PickerWindow(IReadOnlyList<HistoryEntry> history, int bookmarkCount, PixelPoint anchor)
    {
        InitializeComponent();
        GlassEffect.Apply(this, Tint);

        _anchor = anchor;
        _history = history;

        // Opened out of sight and moved into place once its size is known, so it never shows at the caret then jumps.
        Position = new PixelPoint(OFF_SCREEN_PX, OFF_SCREEN_PX);

        BookmarksEntryCount.Text = bookmarkCount.ToString(CultureInfo.CurrentCulture);
        SearchBox.Watermark = history.Count == 1 ? "Search 1 item…" : $"Search {history.Count} items…";
        SearchBox.TextChanged += (_, _) => Filter();
        Filter();

        ItemsList.AddHandler(Button.ClickEvent, OnItemClick);
        ItemsList.PointerMoved += OnListPointerMoved;
        BookmarksEntry.Click += (_, _) => RequestBookmarks();
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnPreviewTextInput, RoutingStrategies.Tunnel);
        // Windows won't let a window that appears behind another app take the focus, so showing the picker would
        // activate and at once deactivate it, which closes it. It's shown without focus and then brought to the front.
        ShowActivated = !OperatingSystem.IsWindows();
        Deactivated += OnDeactivated;
        ScalingChanged += (_, _) =>
        {
            if (Tint.Opacity > 0)
            {
                PositionAboveAnchor(); // Moved onto a screen with another scaling: its size in pixels changed.
            }
        };
    }

    public event EventHandler<ClipboardSnapshot>? ItemChosen;

    public event EventHandler? BookmarksRequested;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Dispatcher.UIThread.Post(() =>
        {
            // The list keeps the height it opened with, so typing doesn't make the window jump about.
            ListHost.Height = ListHost.Bounds.Height;
            PositionAboveAnchor();
            Tint.Opacity = 1;

            // Pop up from the caret: a slight rise and grow.
            var transform = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } };
            Tint.RenderTransformOrigin = new RelativePoint(0.1, 1, RelativeUnit.Relative);
            Tint.RenderTransform = transform;
            Tween.Run(_openDuration, Tween.EaseOutQuint, t =>
            {
                var scale = Tween.Lerp(OPEN_START_SCALE, 1, t);
                ((ScaleTransform)transform.Children[0]).ScaleX = scale;
                ((ScaleTransform)transform.Children[0]).ScaleY = scale;
                ((TranslateTransform)transform.Children[1]).Y = OPEN_RISE_PX * (1 - t);
            });
            SearchBox.Focus();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Keys are taken before the search box sees them: it only ever gets the text you type.</summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                if (!string.IsNullOrEmpty(SearchBox.Text))
                {
                    SearchBox.Text = string.Empty; // First Esc clears the search, the next closes.
                }
                else
                {
                    Close();
                }

                return;
            case Key.Down or Key.Up:
                e.Handled = true;
                Select(_selected + (e.Key == Key.Down ? 1 : -1), wrap: true);
                return;
            case Key.PageDown or Key.PageUp:
                e.Handled = true;
                Select(_selected + (e.Key == Key.PageDown ? PAGE_STEP : -PAGE_STEP), wrap: false);
                return;
            case Key.Enter:
                e.Handled = true;
                if (_selected >= 0)
                {
                    Choose(_items[_selected].Snapshot);
                }

                return;
            case Key.Tab:
                e.Handled = true;
                RequestBookmarks();
                return;
        }

        // Ctrl+1–9 always pastes that row (exactly Ctrl: AltGr, which types { [ ] on many layouts, reports as Ctrl+Alt).
        // Plain 1–9 are handled as typed characters (OnPreviewTextInput), so # @ ( or é on another layout never are.
        var index = e.Key switch
        {
            >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
            >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1,
            _ => -1,
        };
        if (index >= 0 && index < _items.Count && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            Choose(_items[index].Snapshot);
        }
    }

    /// <summary>A typed 1–9 pastes that row while nothing is being searched for; once you search, digits are text.</summary>
    private void OnPreviewTextInput(object? sender, TextInputEventArgs e)
    {
        if (string.IsNullOrEmpty(SearchBox.Text) && e.Text is [>= '1' and <= '9'] && e.Text[0] - '1' < _items.Count)
        {
            e.Handled = true;
            Choose(_items[e.Text[0] - '1'].Snapshot);
        }
    }

    /// <summary>Glides towards the drawer's edge and fades out, then closes: the picker hands off to the drawer.</summary>
    public void FlyOutTowards(DockPosition side)
    {
        var start = Position;
        var distance = (int)Math.Round(FLY_OUT_DISTANCE_PX * RenderScaling);
        var (dx, dy) = side switch
        {
            DockPosition.Top => (0, -distance),
            DockPosition.Left => (-distance, 0),
            DockPosition.Right => (distance, 0),
            _ => (0, distance),
        };
        Tint.Opacity = 0;
        Tween.Run(
            _flyOutDuration,
            Tween.EaseInCubic,
            t => Position = new PixelPoint(start.X + (int)Math.Round(dx * t), start.Y + (int)Math.Round(dy * t)),
            Close);
    }

    /// <summary>Shows the items whose text holds every word typed, numbered from the top, the first one highlighted.</summary>
    private void Filter()
    {
        var words = (SearchBox.Text ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = _history
            .Where(entry => words.All(word => entry.Snapshot.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase)))
            .ToList();
        _items = matches
            .Select((entry, i) => new PickerItemView(i + 1, entry.Snapshot, TimeText.Ago(entry.CopiedAt, _openedAt)))
            .ToList();
        ItemsList.ItemsSource = _items;
        _selected = -1;
        Select(0, wrap: false);

        var isEmpty = _items.Count == 0;
        Scroller.IsVisible = !isEmpty;
        EmptyState.IsVisible = isEmpty;
        (EmptyTitle.Text, EmptyBody.Text) = _history.Count == 0
            ? ("Your clipboard history is empty", "Copy something first, or open Bookmarks (Tab).")
            : ("Nothing matches", "Try other words, or press Esc to clear the search.");
        if (isEmpty)
        {
            PreviewText.Text = string.Empty;
        }
    }

    private void Select(int index, bool wrap)
    {
        if (_items.Count == 0)
        {
            _selected = -1;
            return;
        }

        index = wrap ? (index + _items.Count) % _items.Count : Math.Clamp(index, 0, _items.Count - 1);
        if (_selected >= 0 && _selected < _items.Count)
        {
            _items[_selected].IsSelected = false;
        }

        _selected = index;
        var item = _items[index];
        item.IsSelected = true;
        PreviewText.Text = item.FullText;
        PreviewText.FlowDirection = TextDirection.Of(item.FullText);
        Dispatcher.UIThread.Post(() => ItemsList.ContainerFromIndex(index)?.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void OnListPointerMoved(object? sender, PointerEventArgs e)
    {
        // The highlight follows the mouse, so there's never one row hovered and another picked.
        if (e.Source is Visual source
            && source.FindAncestorOfType<Button>(includeSelf: true) is { DataContext: PickerItemView item }
            && _items.IndexOf(item) is var index and >= 0 && index != _selected)
        {
            Select(index, wrap: false);
        }
    }

    private void RequestBookmarks()
    {
        if (_chosen)
        {
            return;
        }

        _chosen = true; // Keep the deactivation from racing the hand-off to the drawer.
        BookmarksRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnItemClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { DataContext: PickerItemView item })
        {
            e.Handled = true;
            Choose(item.Snapshot);
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!_chosen)
        {
            Close();
        }
    }

    private void Choose(ClipboardSnapshot snapshot)
    {
        if (_chosen)
        {
            return;
        }

        _chosen = true;
        ItemChosen?.Invoke(this, snapshot);
    }

    private void PositionAboveAnchor()
    {
        // Sized at the scaling of the screen it's going to, not the one it opened on (out of sight): with monitors at
        // different scalings those differ, and the window rescales once it's moved.
        var screen = Screens.ScreenFromPoint(_anchor) ?? Screens.Primary;
        var scaling = screen?.Scaling ?? RenderScaling;
        var width = (int)Math.Ceiling(Bounds.Width * scaling);
        var height = (int)Math.Ceiling(Bounds.Height * scaling);
        var x = _anchor.X;
        var y = _anchor.Y - height - ANCHOR_GAP_PX;

        if (screen is not null)
        {
            var area = screen.WorkingArea;
            if (y < area.Y)
            {
                y = _anchor.Y + BELOW_LINE_OFFSET_PX; // No room above: drop below the line instead.
            }

            x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width));
            y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - height));
        }

        Position = new PixelPoint(x, y);
    }
}
