using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>NotClip's window: Settings (with history) and Bookmarks pages. Snaps to the chosen screen area; closing hides it to the tray.</summary>
internal sealed partial class MainWindow : Window
{
    private const string WAYLAND_SESSION_TYPE = "wayland";
    private const string SESSION_TYPE_VARIABLE = "XDG_SESSION_TYPE";
    private const string RETENTION_GROUP = "retention";
    private const string DOCK_GROUP = "dock";
    private const string ROW_ACTION_REMOVE = "remove";
    private const string ROW_ACTION_BOOKMARK = "bookmark";

    // Window sizes in device-independent pixels.
    private const double CENTER_WIDTH = 540;
    private const double CENTER_MAX_HEIGHT = 1000;
    private const double CENTER_HEIGHT_SHARE = 0.9; // Of the screen's working area, so history gets real room.
    private const double SIDE_WIDTH = 500;
    private const double EDGE_HEIGHT = 440;
    private const double EDGE_HEADER_COLUMN_WIDTH = 440;
    private const double EDGE_OPTIONS_COLUMN_WIDTH = 400;
    private const double SECTION_GAP = 24;
    private const double STACKED_GAP = 16;

    private static readonly TimeSpan _ageRefreshInterval = TimeSpan.FromSeconds(5);

    private static readonly (DockPosition Dock, string Label)[] _dockOptions =
    [
        (DockPosition.Center, "Center"),
        (DockPosition.Top, "Top"),
        (DockPosition.Bottom, "Bottom"),
        (DockPosition.Left, "Left"),
        (DockPosition.Right, "Right"),
    ];

    private readonly List<ModeOptionView> _modeOptions = [];
    private readonly Dictionary<ClipboardRetention, RadioButton> _retentionChips = [];
    private readonly Dictionary<DockPosition, RadioButton> _dockChips = [];
    private readonly ObservableCollection<HistoryItemView> _historyItems = [];
    private readonly DispatcherTimer _ageTimer;
    private PasteController? _controller;
    private ClipboardHistory? _history;
    private BookmarkStore? _bookmarks;
    private AppSettings? _settings;
    private DockPosition? _appliedDock;
    private bool _refreshing;

    public MainWindow()
    {
        InitializeComponent();
        GlassEffect.Apply(this, Tint);
        GlassEffect.MakeDraggable(this, TitleBar, () => _controller?.Dock == DockPosition.Center);
        TitleBar.LayoutUpdated += (_, _) => FitTitleCenter();
        _ageTimer = new DispatcherTimer(_ageRefreshInterval, DispatcherPriority.Background, (_, _) => RefreshHistory());
        HistoryList.ItemsSource = _historyItems;
    }

    public event EventHandler? QuitRequested;

    public bool AllowClose { get; set; }

    public void Initialize(PasteController controller, ClipboardHistory history, BookmarkStore bookmarks, AppSettings settings)
    {
        _settings = settings;
        _controller = controller;
        controller.AttachShell(this);
        _history = history;
        _bookmarks = bookmarks;

        _modeOptions.Add(ModeOption(ClipboardMode.Normal, "Normal", "Ctrl+V", "IconClipboard",
            "Your clipboard, exactly as it is today. Hold Ctrl+V to keep pasting."));
        if (controller.CanIntercept)
        {
            _modeOptions.Add(ModeOption(ClipboardMode.Queue, "Queue", "Ctrl+V → next", "IconQueue",
                "Each Ctrl+V pastes the next item in the order you copied them. Username, then password."));
        }

        ModeBox.ItemsSource = _modeOptions;
        ModeBox.SelectionChanged += (_, _) =>
        {
            if (!_refreshing && ModeBox.SelectedItem is ModeOptionView option)
            {
                controller.SetMode(option.Mode);
            }
        };

        PickerCard.IsEnabled = controller.CanIntercept;
        LeftToRightCard.IsEnabled = OperatingSystem.IsWindows();
        LeftToRightSwitch.IsChecked = settings.ScreenTextLeftToRight;
        InitializeIgnoreList();
        LeftToRightSwitch.IsCheckedChanged += (_, _) =>
        {
            settings.ScreenTextLeftToRight = LeftToRightSwitch.IsChecked == true;
            settings.Save();
        };
        PickerSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!_refreshing)
            {
                controller.SetPickerEnabled(PickerSwitch.IsChecked == true);
            }
        };

        foreach (var retention in Enum.GetValues<ClipboardRetention>())
        {
            _retentionChips[retention] = AddChip(RetentionChips, retention.ToLabel(), RETENTION_GROUP, () => controller.SetRetention(retention));
        }

        foreach (var (dock, label) in _dockOptions)
        {
            _dockChips[dock] = AddChip(DockChips, label, DOCK_GROUP, () => controller.SetDock(dock));
        }

        HideButton.Click += (_, _) => Hide();
        CloseButton.Click += (_, _) => Hide();
        QuitButton.Click += (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty);
        ClearQueueButton.Click += (_, _) => history.ClearQueue();
        ClearHistoryButton.Click += (_, _) => history.ClearAll();
        SearchBox.TextChanged += (_, _) => RefreshHistory();
        HistoryList.AddHandler(Button.ClickEvent, OnHistoryButtonClick);
        InitializeBookmarks(bookmarks);
        Screens.Changed += (_, _) => SnapToDock();

        FooterNote.Text = PlatformNote() ?? "Closing this window keeps NotClip running in the tray.";

        history.Changed += (_, _) => Refresh();
        controller.SettingsChanged += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>Shows the window snapped to its dock position and brings it to the front.</summary>
    public void ShowDocked()
    {
        Show();
        RefreshHistory(); // History isn't redrawn while hidden: catch up on copies (and expiries) since.
        WindowState = WindowState.Normal;
        SnapToDock();
        Activate();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        SnapToDock();
        _ageTimer.Start();
        RefreshHistory();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Closing the window only hides it (NotClip lives in the tray), but never stand in the way of Windows shutting
        // down or signing out, or of the app itself exiting.
        if (!AllowClose && e.CloseReason is not (WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown))
        {
            e.Cancel = true;
            Hide();
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _ageTimer.Stop();
        _toolsView?.Dispose();
        base.OnClosed(e);
    }

    private RadioButton AddChip(Panel parent, string label, string group, Action onChecked)
    {
        var chip = new RadioButton { Content = label, GroupName = group };
        chip.Classes.Add("chip");
        chip.IsCheckedChanged += (_, _) =>
        {
            if (!_refreshing && chip.IsChecked == true)
            {
                onChecked();
            }
        };
        parent.Children.Add(chip);
        return chip;
    }

    private void OnHistoryButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_controller is null || e.Source is not Button { Tag: string action, DataContext: HistoryItemView item } button)
        {
            return;
        }

        e.Handled = true;
        switch (action)
        {
            case ROW_ACTION_REMOVE:
                _controller.RemoveFromHistory(item.Key);
                break;
            case ROW_ACTION_BOOKMARK:
                ShowSaveToFolderMenu(button, item.Snapshot);
                break;
            default:
                _ = _controller.CopyToClipboardAsync(item.Snapshot);
                break;
        }
    }

    private void Refresh()
    {
        if (_controller is null || _history is null)
        {
            return;
        }

        _refreshing = true;
        try
        {
            ModeBox.SelectedItem = _modeOptions.FirstOrDefault(option => option.Mode == _controller.Mode);
            PickerSwitch.IsChecked = _controller.PickerEnabled;
            foreach (var (retention, chip) in _retentionChips)
            {
                chip.IsChecked = retention == _controller.Retention;
            }

            foreach (var (dock, chip) in _dockChips)
            {
                chip.IsChecked = dock == _controller.Dock;
            }
        }
        finally
        {
            _refreshing = false;
        }

        PickerCard.Classes.Set("on", _controller.PickerEnabled);
        var status = _controller.Mode == ClipboardMode.Queue
            ? _history.QueueCount == 0 ? "Queue mode · copy something to line it up" : $"Queue mode · {_history.QueueCount} waiting"
            : "Normal mode · Ctrl+V works as usual";
        StatusText.Text = _controller.PickerEnabled ? $"{status} · hold for picker" : status;

        QueueStrip.IsVisible = _controller.Mode == ClipboardMode.Queue;
        QueueCountText.Text = _history.QueueCount.ToString();
        QueueNextText.Text = _history.PeekQueue() is { } next
            ? next.Snapshot.Preview
            : "Nothing queued yet. Copy items in the order you'll paste them.";

        if (_appliedDock != _controller.Dock)
        {
            SnapToDock();
        }

        RefreshHistory();
    }

    /// <summary>
    /// Syncs the visible history list. If the same items are shown, only their age/expiry text changes,
    /// so the scroll position is kept.
    /// </summary>
    private void RefreshHistory()
    {
        if (_controller is null || _history is null || !IsVisible)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var keepFor = _controller.Retention.ToTimeSpan();
        var queued = _history.QueuedSignatures;
        var filter = SearchBox.Text?.Trim();

        var entries = _history.Entries
            .Where(entry => string.IsNullOrEmpty(filter)
                || entry.Snapshot.SearchText.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (entry.Snapshot.KindLabel?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        var sameItems = entries.Count == _historyItems.Count
            && entries.Select(entry => entry.Signature).SequenceEqual(_historyItems.Select(item => item.Key));
        if (sameItems)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                _historyItems[i].Meta = Meta(entries[i], now, keepFor, queued);
            }

            // Bookmark stars can change without the list changing.
            if (_historyItems.Any(item => item.IsBookmarked != IsBookmarked(item.Snapshot)))
            {
                sameItems = false;
            }
        }

        if (!sameItems)
        {
            _historyItems.Clear();
            foreach (var entry in entries)
            {
                _historyItems.Add(new HistoryItemView(entry.Signature, entry.Snapshot, Meta(entry, now, keepFor, queued), IsBookmarked(entry.Snapshot)));
            }
        }

        HistoryCountText.Text = _history.Entries.Count.ToString();
        EmptyState.IsVisible = entries.Count == 0;
        HistoryList.IsVisible = entries.Count > 0;
        var searching = !string.IsNullOrEmpty(filter) && _history.Entries.Count > 0;
        EmptyTitle.Text = searching ? "No matches" : "Nothing copied yet";
        EmptyBody.Text = searching ? "Try a different search." : "Copy something and it'll show up here.";
    }

    private string Meta(HistoryEntry entry, DateTimeOffset now, TimeSpan? keepFor, IReadOnlyList<string> queued)
    {
        var meta = entry.Snapshot.KindLabel is { } kind
            ? $"{kind} · {TimeText.Ago(entry.CopiedAt, now)}"
            : TimeText.Ago(entry.CopiedAt, now);
        if (_bookmarks?.FoldersContaining(entry.Signature) is { Count: > 0 } folders)
        {
            meta += $" · ★ {string.Join(", ", folders)}";
        }

        if (keepFor is { } span)
        {
            meta += $" · expires in {TimeText.Short(entry.CopiedAt + span - now)}";
        }

        if (_controller!.Mode == ClipboardMode.Queue)
        {
            for (var i = 0; i < queued.Count; i++)
            {
                if (queued[i] == entry.Signature)
                {
                    meta += $" · queued #{i + 1}";
                    break;
                }
            }
        }

        return meta;
    }

    /// <summary>Sizes, lays out and positions the window for the chosen dock position.</summary>
    private void SnapToDock()
    {
        if (_controller is null)
        {
            return;
        }

        var dock = _controller.Dock;
        ApplyLayout(sideBySide: dock is DockPosition.Top or DockPosition.Bottom);
        SyncBookmarksLayout();

        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var areaWidth = area.Width / scale;
        var areaHeight = area.Height / scale;

        var (width, height) = dock switch
        {
            DockPosition.Left or DockPosition.Right => (Math.Min(SIDE_WIDTH, areaWidth), areaHeight),
            DockPosition.Top or DockPosition.Bottom => (areaWidth, Math.Min(EDGE_HEIGHT, areaHeight)),
            _ => (Math.Min(CENTER_WIDTH, areaWidth), Math.Min(CENTER_MAX_HEIGHT, areaHeight * CENTER_HEIGHT_SHARE)),
        };

        Width = width;
        Height = height;
        var pixelWidth = (int)Math.Round(width * scale);
        var pixelHeight = (int)Math.Round(height * scale);

        Position = dock switch
        {
            DockPosition.Left => new PixelPoint(area.X, area.Y),
            DockPosition.Right => new PixelPoint(area.Right - pixelWidth, area.Y),
            DockPosition.Top => new PixelPoint(area.X, area.Y),
            DockPosition.Bottom => new PixelPoint(area.X, area.Bottom - pixelHeight),
            _ => new PixelPoint(area.X + (area.Width - pixelWidth) / 2, area.Y + (area.Height - pixelHeight) / 2),
        };

        _appliedDock = dock;
    }

    /// <summary>Stacked sections for Center/Left/Right; header | options | history side by side for Top/Bottom.</summary>
    private void ApplyLayout(bool sideBySide)
    {
        if (sideBySide)
        {
            LayoutRoot.RowDefinitions = new RowDefinitions("*,Auto");
            LayoutRoot.ColumnDefinitions = new ColumnDefinitions($"{EDGE_HEADER_COLUMN_WIDTH},{EDGE_OPTIONS_COLUMN_WIDTH},*");
            Place(HeaderSection, row: 0, column: 0, new Thickness(0));
            // The footer sits under the header only: the options column is the tallest and needs the full height, or
            // its last rows (the ignore list) run under the Quit button.
            Place(OptionsSection, row: 0, column: 1, new Thickness(SECTION_GAP, 0, 0, 0), rowSpan: 2);
            Place(HistorySection, row: 0, column: 2, new Thickness(SECTION_GAP, 0, 0, 0), rowSpan: 2);
            Place(FooterSection, row: 1, column: 0, new Thickness(0, 8, 0, 0));
        }
        else
        {
            LayoutRoot.RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto");
            LayoutRoot.ColumnDefinitions = new ColumnDefinitions("*");
            Place(HeaderSection, row: 0, column: 0, new Thickness(0));
            Place(OptionsSection, row: 1, column: 0, new Thickness(0, STACKED_GAP, 0, 0));
            Place(HistorySection, row: 2, column: 0, new Thickness(0, STACKED_GAP, 0, 0));
            Place(FooterSection, row: 3, column: 0, new Thickness(0, 12, 0, 0));
        }
    }

    private static void Place(Control section, int row, int column, Thickness margin, int rowSpan = 1, int columnSpan = 1)
    {
        Grid.SetRow(section, row);
        Grid.SetColumn(section, column);
        Grid.SetRowSpan(section, rowSpan);
        Grid.SetColumnSpan(section, columnSpan);
        section.Margin = margin;
    }

    private ModeOptionView ModeOption(ClipboardMode mode, string title, string keyHint, string iconKey, string description) =>
        new(mode, title, keyHint, description, this.TryFindResource(iconKey, out var icon) ? icon as Geometry : null);

    private string? PlatformNote()
    {
        if (!_controller!.CanIntercept)
        {
            return "Global Ctrl+V interception isn't available here, so only Normal mode works.";
        }

        if (OperatingSystem.IsLinux()
            && string.Equals(Environment.GetEnvironmentVariable(SESSION_TYPE_VARIABLE), WAYLAND_SESSION_TYPE, StringComparison.OrdinalIgnoreCase))
        {
            return "Wayland session: Queue and Picker only work in X11/XWayland apps.";
        }

        return null;
    }
}
