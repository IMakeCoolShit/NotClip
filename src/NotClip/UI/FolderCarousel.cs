using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>One folder on the carousel. A null id means "All".</summary>
internal sealed record CarouselFolder(Guid? Id, string Name, int Count, BookmarkFolderKind Kind = BookmarkFolderKind.General);

/// <summary>
/// Folders laid out around a turntable ("lazy susan"): the selected folder sits at the front,
/// neighbours shrink and fade towards the back. The wheel, a click, or <see cref="Rotate"/> turns it.
/// </summary>
internal sealed class FolderCarousel : Panel
{
    private const double STEP_ANGLE = 36 * Math.PI / 180;
    private const double FADE_ANGLE = 14 * Math.PI / 180;
    private const double BACK_SCALE = 0.6;
    private const double BACK_OPACITY = 0.3;
    private const double ITEM_GAP_PX = 10;
    private const double EDGE_MARGIN_PX = 24;
    private const int MAX_NEIGHBOURS = 2;
    private const double EASE_FACTOR = 0.2;
    private const double SNAP_EPSILON = 0.002;
    private const int FRAME_MS = 15;
    private const string ITEM_CLASS = "susanItem";
    private const string FRONT_CLASS = "front";

    private readonly DispatcherTimer _timer;
    private IReadOnlyList<CarouselFolder> _folders = [];
    private bool _frontHighlighted = true;
    private double _rotation;
    private double _target;
    private double _wheelBuffer;

    public FolderCarousel()
    {
        ClipToBounds = true; // Outer folders peek in from the edges.
        Background = Brushes.Transparent; // Hit-testable everywhere so the wheel works between items.
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(FRAME_MS), DispatcherPriority.Render, OnFrame);
        PointerWheelChanged += OnWheel;
        AddHandler(Button.ClickEvent, OnItemClick);
    }

    /// <summary>Raised as soon as a new folder is turned to the front (while it is still spinning).</summary>
    public event EventHandler<Guid?>? SelectedChanged;


    /// <summary>+1 if the last turn brought in the right-hand neighbour, -1 for the left.</summary>
    public int LastDirection { get; private set; }

    private int Count => _folders.Count;

    private int SelectedIndex => Count == 0 ? -1 : Mod((int)Math.Round(_target), Count);

    /// <summary>
    /// Whether the front folder is lit as the open one; off while a favorite (shown outside the carousel) is open.
    /// </summary>
    public bool FrontHighlighted
    {
        get => _frontHighlighted;
        set
        {
            if (_frontHighlighted != value)
            {
                _frontHighlighted = value;
                InvalidateArrange();
            }
        }
    }

    public void SetFolders(IReadOnlyList<CarouselFolder> folders, Guid? selectedId)
    {
        _folders = folders;
        Children.Clear();
        for (var i = 0; i < folders.Count; i++)
        {
            Children.Add(CreateItem(folders[i], i));
        }

        var index = Math.Max(0, folders.ToList().FindIndex(folder => folder.Id == selectedId));
        _rotation = _target = index;
        InvalidateMeasure();
    }

    /// <summary>Turns the carousel by whole folders (positive = towards the right-hand neighbour).</summary>
    public void Rotate(int steps)
    {
        if (Count < 2 || steps == 0)
        {
            return;
        }

        _target += steps;
        LastDirection = Math.Sign(steps);
        Spin();
        SelectedChanged?.Invoke(this, _folders[SelectedIndex].Id);
    }

    /// <summary>Turns the shortest way round to the given folder.</summary>
    public void TurnTo(Guid? folderId)
    {
        var index = _folders.ToList().FindIndex(folder => folder.Id == folderId);
        if (index >= 0)
        {
            Rotate(ShortestSteps(index - _target));
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = 0d;
        foreach (var child in Children)
        {
            child.Measure(Size.Infinity);
            height = Math.Max(height, child.DesiredSize.Height);
        }

        var width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Count == 0)
        {
            return finalSize;
        }

        // Space by the widest folder so the first neighbour never covers the front one.
        var widest = Children.Max(child => child.DesiredSize.Width);
        var neighbourScale = ScaleAt(STEP_ANGLE);
        var radius = (widest * (1 + neighbourScale) / 2 + ITEM_GAP_PX) / Math.Sin(STEP_ANGLE);

        // Show as many neighbours as have their centre on screen (at least one, clipped if it must).
        var halfWidth = finalSize.Width / 2;
        var neighbours = 1;
        while (neighbours < MAX_NEIGHBOURS && radius * Math.Sin((neighbours + 1) * STEP_ANGLE) <= halfWidth - EDGE_MARGIN_PX)
        {
            neighbours++;
        }

        var maxAngle = (neighbours + 0.4) * STEP_ANGLE;
        var front = SelectedIndex;

        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            var angle = WrapOffset(i - _rotation) * STEP_ANGLE;
            var depth = Math.Cos(angle);
            var visible = Math.Abs(angle) <= maxAngle;
            var size = child.DesiredSize;
            var x = finalSize.Width / 2 + radius * Math.Sin(angle) - size.Width / 2;
            var y = (finalSize.Height - size.Height) / 2;
            child.Arrange(new Rect(new Point(x, y), size));

            var scale = ScaleAt(angle);
            child.RenderTransform = new ScaleTransform(scale, scale);
            var edgeFade = Math.Clamp((maxAngle - Math.Abs(angle)) / FADE_ANGLE, 0, 1);
            child.Opacity = visible ? (BACK_OPACITY + (1 - BACK_OPACITY) * Math.Max(0, depth)) * edgeFade : 0;
            child.IsHitTestVisible = visible;
            child.ZIndex = (int)Math.Round(depth * 100);
            child.Classes.Set(FRONT_CLASS, i == front && _frontHighlighted);
        }

        return finalSize;
    }

    private static double ScaleAt(double angle) => BACK_SCALE + (1 - BACK_SCALE) * Math.Max(0, Math.Cos(angle));

    private static int Mod(int value, int modulus) => ((value % modulus) + modulus) % modulus;

    private Button CreateItem(CarouselFolder folder, int index)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        if (this.TryFindResource(folder switch { { Id: null } => "IconStar", { Kind: BookmarkFolderKind.ColorPalette } => "IconEyedropper", { Kind: BookmarkFolderKind.TimeZones } => "IconClock", _ => "IconFolder" }, out var icon) && icon is Geometry geometry)
        {
            content.Children.Add(new PathIcon { Data = geometry, Width = 13, Height = 13 });
        }

        content.Children.Add(new TextBlock { Text = folder.Name, MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var count = new TextBlock { Text = folder.Count.ToString(), Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(count);

        var item = new Button { Content = content, Tag = index, RenderTransformOrigin = RelativePoint.Center };
        item.Classes.Add("flat");
        item.Classes.Add(ITEM_CLASS);
        Avalonia.Automation.AutomationProperties.SetName(item, $"{folder.Name}, {folder.Count} items");
        return item;
    }

    private void OnItemClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Tag: int index })
        {
            e.Handled = true;
            var steps = ShortestSteps(index - _target);
            if (steps == 0)
            {
                SelectedChanged?.Invoke(this, _folders[index].Id); // The front folder again (back from a favorite).
            }
            else
            {
                Rotate(steps);
            }
        }
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        // Buffer small trackpad deltas so one notch = one folder.
        _wheelBuffer += Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : -e.Delta.Y;
        var steps = (int)_wheelBuffer;
        _wheelBuffer -= steps;
        Rotate(steps);
        e.Handled = true;
    }

    /// <summary>Wraps an index offset into (-Count/2, Count/2] so the carousel turns the short way round.</summary>
    private int ShortestSteps(double offset) => (int)Math.Round(WrapOffset(offset));

    private double WrapOffset(double offset)
    {
        var half = Count / 2.0;
        var wrapped = offset % Count;
        if (wrapped > half)
        {
            wrapped -= Count;
        }
        else if (wrapped <= -half)
        {
            wrapped += Count;
        }

        return wrapped;
    }

    private void Spin()
    {
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var remaining = _target - _rotation;
        if (Math.Abs(remaining) < SNAP_EPSILON)
        {
            _rotation = _target;
            _timer.Stop();
        }
        else
        {
            _rotation += remaining * EASE_FACTOR;
        }

        InvalidateArrange();
    }
}
