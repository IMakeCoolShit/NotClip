using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotClip.Core;
using NotClip.Platform;

namespace NotClip.UI;

/// <summary>
/// The Bookmarks page of NotClip's window: a lazy-susan of folders over their cards.
/// Docked along the top/bottom the cards form a horizontal carousel; otherwise a vertical list.
/// </summary>
internal sealed partial class BookmarksView : UserControl
{
    private const double VERTICAL_CAROUSEL_WIDTH = 380;
    private const double HORIZONTAL_CAROUSEL_WIDTH = 720;
    private const double MIN_CAROUSEL_WIDTH = 160;
    private const double CARD_ENTRY_SHIFT_PX = 36;
    private const double CARD_RISE_SHIFT_PX = 18;
    private const int MAX_STAGGERED_CARDS = 10;
    private static readonly TimeSpan _cardEntryDuration = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan _cardStagger = TimeSpan.FromMilliseconds(32);
    private const double WHEEL_STEP_PX = 80;
    private static readonly TimeSpan _toastDuration = TimeSpan.FromSeconds(2.2);
    private static readonly TimeSpan _searchSettle = TimeSpan.FromMilliseconds(120);
    private const double CARD_SPACING = 16;
    private const string HORIZONTAL_CLASS = "horizontal";
    private const string CARD_CLASS = "shelfCard";
    private const string EDIT_TAG = "edit";
    private const string REMOVE_TAG = "remove";
    private const string SELECT_TAG = "select";
    private const double TOP_ROW_SPACING = 12;
    private const double TABS_SIDE_MARGIN = 16;

    // Each folder gets a colour dot, like a pinboard.
    private static readonly IBrush[] _folderPalette =
        new[] { "#FF8A3D", "#3B82F6", "#10B981", "#A855F7", "#EF4444", "#14B8A6", "#EAB308", "#EC4899" }
            .Select(color => (IBrush)Brush.Parse(color)).ToArray();

    private const string VERTICAL_CLASS = "vertical";

    private readonly BookmarkStore _store;
    private readonly ISnapshotFactory? _snapshots;
    private readonly ThumbnailCache? _thumbnails;
    private bool _ctrlClick;
    private readonly double _maxCarouselWidth;
    private bool _pairing;
    private Guid _lastChosenId;
    private DateTimeOffset _lastChosenAt;
    private static readonly TimeSpan _repeatChooseWindow = TimeSpan.FromMilliseconds(500);
    private Vector _cardEntryShift = new(0, CARD_RISE_SHIFT_PX);
    private Guid? _folderFilter;
    private List<DrawerCardView> _cards = [];
    private List<CarouselFolder> _carouselItems = [];
    private DialogMode _dialogMode;
    private Guid _dialogFolderId;
    private DrawerCardView? _editingCard;
    private DrawerCardView? _renamingCard;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _searchTimer;

    // Required by the XAML loader / designer.
    public BookmarksView()
        : this(BookmarkStore.Load(), horizontal: true, null, null, null, null)
    {
    }

    public BookmarksView(
        BookmarkStore store,
        bool horizontal,
        Guid? initialFolderId,
        BookmarkFolderKind? initialKindFilter,
        ISnapshotFactory? snapshots,
        ThumbnailCache? thumbnails)
    {
        _snapshots = snapshots;
        _thumbnails = thumbnails;
        InitializeComponent();

        _store = store;
        _kindFilter = initialKindFilter;
        _folderFilter = initialFolderId is { } initial && store.Find(initial) is not null ? initial : store.Folders.FirstOrDefault()?.Id;
        TypeFilterText.Text = KindFilterLabel(_kindFilter);
        IsHorizontal = horizontal;

        CardList.Classes.Add(horizontal ? HORIZONTAL_CLASS : VERTICAL_CLASS);
        CardList.ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel
        {
            Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = CARD_SPACING,
        });
        CardScroller.HorizontalScrollBarVisibility = horizontal ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        CardScroller.VerticalScrollBarVisibility = horizontal ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        FolderCarousel.SelectedChanged += (_, folderId) =>
        {
            _folderFilter = folderId;
            ShowSelection();
            _cardEntryShift = new Vector(FolderCarousel.LastDirection * CARD_ENTRY_SHIFT_PX, 0); // Cards sweep in the way it turned.
            RefreshCards();
            FolderChanged?.Invoke(this, folderId);
        };
        FolderCarousel.AddHandler(ContextRequestedEvent, OnFolderContextRequested);
        CardList.AddHandler(ContextRequestedEvent, OnCardContextRequested);
        if (horizontal)
        {
            // A normal mouse wheel scrolls the card carousel sideways.
            CardScroller.AddHandler(PointerWheelChangedEvent, OnSidewaysWheel, RoutingStrategies.Tunnel);

            // Docked along the top/bottom the window is short: the time bar joins the top row, beside search,
            // instead of taking a row of its own that would push the cards off the bottom.
            var topBar = (Grid)SearchBox.Parent!;
            ((Panel)TimeBar.Parent!).Children.Remove(TimeBar);
            topBar.Children.Remove(SearchBox);
            TimeBar.Margin = default;
            Grid.SetRow(TimeBar, 0);
            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = TOP_ROW_SPACING, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            right.Children.Add(TimeBar);
            right.Children.Add(SearchBox);
            Grid.SetColumn(right, 2);
            topBar.Children.Add(right);
        }
        else
        {
            // Narrow layout: search takes the top row and the folder turntable gets its own row under it.
            CarouselHost.Width = VERTICAL_CAROUSEL_WIDTH;
            ((Panel)TabsHost.Parent!).Children.Remove(TabsHost);
            TabsHost.HorizontalAlignment = HorizontalAlignment.Center;
            TabsHost.Margin = new Thickness(0, 10, 0, 0);
            // Favorites go above the turntable here: the title bar of a narrow window has no room for them.
            _favoritesBar.HorizontalAlignment = HorizontalAlignment.Center;
            _favoritesBar.Margin = new Thickness(0, 8, 0, 0);
            var carouselRow = new StackPanel { Children = { _favoritesBar, TabsHost } };
            Grid.SetRow(carouselRow, 1);
            ((Grid)CardScroller.Parent!.Parent!).Children.Add(carouselRow);
            ((Grid)SearchBox.Parent!).ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto");
            SearchBox.Width = double.NaN;
            SearchBox.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(SearchBox, 1);
        }

        // The turntable gives way when its row is short (a narrow window, or the time bar sharing the top row), so
        // the buttons beside it and the time bar never end up under it or past the window's edge.
        _maxCarouselWidth = horizontal ? HORIZONTAL_CAROUSEL_WIDTH : VERTICAL_CAROUSEL_WIDTH;
        LayoutUpdated += (_, _) => FitCarousel();

        CardList.AddHandler(Button.ClickEvent, OnCardClick);
        ManageButton.Click += (_, _) => HistoryRequested?.Invoke(this, EventArgs.Empty);
        SearchBox.TextChanged += (_, _) =>
        {
            // Rebuilding every card per keystroke stutters on big folders: wait for typing to pause.
            _searchTimer ??= new DispatcherTimer(_searchSettle, DispatcherPriority.Input, (_, _) =>
            {
                _searchTimer!.Stop();
                _cardEntryShift = default;
                RefreshCards();
            });
            _searchTimer.Stop();
            _searchTimer.Start();
        };
        NewFolderButton.Click += (_, _) => BeginNewFolder();
        TypeFilterButton.Click += (_, _) => ShowKindFilterMenu();
        AddZoneButton.Click += (_, _) => ShowAddZoneFlyout();
        TimeNowButton.Click += (_, _) => SetReferenceTime(null);
        TimeDatePicker.SelectedDateChanged += (_, _) => OnPickedTime();
        TimeTimePicker.SelectedTimeChanged += (_, _) => OnPickedTime();
        TimeZoneBox.SelectionChanged += (_, _) => OnPickedZone();
        _clockTimer = new DispatcherTimer(_clockTick, DispatcherPriority.Background, (_, _) => OnClockTick());
        SetReferenceTime(null);
        PickColorButton.Click += async (_, _) => await PickIntoPaletteAsync();
        if (ScreenCaptures.UnavailableReason is { } captureReason)
        {
            PickColorButton.IsEnabled = false;
            ToolTip.SetTip(PickColorButton, captureReason);
        }
        NewFolderBox.MaxLength = AppConstants.MAX_FOLDER_NAME_LENGTH;
        NewFolderCreate.Click += (_, _) => ConfirmDialog();
        NewFolderCancel.Click += (_, _) => CloseDialog();
        NoteBox.AddHandler(KeyDownEvent, OnNoteKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnTabKey, RoutingStrategies.Tunnel);
        CardList.ContainerPrepared += OnCardPrepared;
        CardList.AddHandler(PointerPressedEvent, (_, e) => _ctrlClick = e.KeyModifiers.HasFlag(KeyModifiers.Control), RoutingStrategies.Tunnel);
        PairButton.Click += async (_, _) => await PairSelectedAsync();
        PairCancel.Click += (_, _) => ClearSelection();
        BuildFolderStrip();
        RefreshCards();
    }

    public event EventHandler<ClipboardSnapshot>? ItemChosen;

    /// <summary>The empty state's "save from history" link: show the Settings page, where history lives.</summary>
    public event EventHandler? HistoryRequested;

    /// <summary>Esc with nothing selected: the window hides.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>True while a text box (search, folder name) has focus, so Ctrl+V should paste text into it.</summary>
    public bool IsTypingText =>
        SearchBox.IsFocused || IsTypingInTimeBar || (NewFolderOverlay.IsVisible && (NewFolderBox.IsFocused || NoteBox.IsFocused))
        || _zoneSearchBox is { IsFocused: true };

    /// <summary>The date box (a text box) in the time bar has focus: digits and Ctrl+V are the user's typing.</summary>
    private bool IsTypingInTimeBar =>
        TimeBar.IsKeyboardFocusWithin && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;

    /// <summary>The folder at the front of the carousel changed, so it can be reopened next time.</summary>
    public event EventHandler<Guid?>? FolderChanged;

    /// <summary>The folder type filter changed (null = all types), so it can be kept next time.</summary>
    public event EventHandler<BookmarkFolderKind?>? KindFilterChanged;

    private enum DialogMode
    {
        NewFolder,
        RenameFolder,
        RenameCard,
        DeleteFolder,
        EditNote,
    }

    /// <summary>Cards run sideways (docked top/bottom) rather than down.</summary>
    public bool IsHorizontal { get; }

    private IReadOnlyList<BookmarkFolder> Folders => _store.Folders;

    /// <summary>The folders the type filter lets onto the turntable.</summary>
    private List<BookmarkFolder> VisibleFolders => Folders.Where(folder => _kindFilter is not { } kind || folder.Kind == kind).ToList();

    /// <summary>Called when the page comes into view: picks up changes made elsewhere (★ in history) and focuses the first card.</summary>
    public void Present()
    {
        _cardEntryShift = new Vector(0, CARD_RISE_SHIFT_PX);
        Reload();
        Dispatcher.UIThread.Post(FocusFirstCard, DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _clockTimer.Start();
        OnClockTick();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _toastTimer?.Stop();
        _clockTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (NewFolderOverlay.IsVisible)
        {
            if (e.Key == Key.Enter && !NoteBox.IsFocused)
            {
                e.Handled = true;
                ConfirmDialog();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseDialog();
            }

            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (SelectedCards.Count > 0)
            {
                ClearSelection(); // First Esc drops the selection, the next hides the window.
            }
            else
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        if (SearchBox.IsFocused)
        {
            if (e.Key is Key.Down or Key.Enter)
            {
                e.Handled = true;
                FocusFirstCard();
            }

            return;
        }

        // Typing a date ("12/9"): those keys belong to the date box.
        if (IsTypingInTimeBar)
        {
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.OemCloseBrackets:
            case Key.Right when ctrl:
                e.Handled = true;
                FolderCarousel.Rotate(1);
                return;
            case Key.OemOpenBrackets:
            case Key.Left when ctrl:
                e.Handled = true;
                FolderCarousel.Rotate(-1);
                return;
            case Key.F2 when FocusedCard() is { } renaming:
                e.Handled = true;
                BeginRenameCard(renaming);
                return;
            case Key.Delete when FocusedCard() is { } focused:
                e.Handled = true;
                RemoveCard(focused);
                return;
            case Key.Right or Key.Down:
                e.Handled = true;
                MoveFocus(1);
                return;
            case Key.Left or Key.Up:
                e.Handled = true;
                MoveFocus(-1);
                return;
        }

        var index = e.Key switch
        {
            >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
            >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1,
            _ => -1,
        };

        if (index >= 0 && index < _cards.Count)
        {
            e.Handled = true;
            _ = ChooseCardAsync(_cards[index]);
        }
    }

    /// <summary>Cards cascade in one after another, offset by <see cref="_cardEntryShift"/>.</summary>
    private void OnCardPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        var card = e.Container;
        if (e.Index >= MAX_STAGGERED_CARDS)
        {
            card.Opacity = 1;
            card.RenderTransform = null;
            return;
        }

        var shift = _cardEntryShift;
        var transform = new TranslateTransform();
        card.RenderTransform = transform;
        Tween.Run(
            _cardEntryDuration,
            Tween.EaseOutCubic,
            t =>
            {
                card.Opacity = t;
                transform.X = shift.X * (1 - t);
                transform.Y = shift.Y * (1 - t);
            },
            delay: _cardStagger * e.Index);
    }

    /// <summary>Tab / Shift+Tab turn the folder carousel (unless you're typing).</summary>
    private void OnTabKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || IsTypingText || NewFolderOverlay.IsVisible)
        {
            return;
        }

        e.Handled = true;
        FolderCarousel.Rotate(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
    }

    /// <summary>Loads the folders the type filter allows onto the turntable, keeping the current folder at the front.</summary>
    private void BuildFolderStrip()
    {
        var visible = VisibleFolders;
        if (!visible.Any(folder => folder.Id == _folderFilter))
        {
            _folderFilter = visible.FirstOrDefault()?.Id;
            FolderChanged?.Invoke(this, _folderFilter);
        }

        // Favorites have their place at the top: the carousel holds everything else.
        _carouselItems = visible.Where(folder => !folder.IsFavorite)
            .Select(folder => new CarouselFolder(folder.Id, folder.Name, folder.Items.Count, folder.Kind)).ToList();
        FolderCarousel.SetFolders(_carouselItems, _folderFilter);
        CarouselHost.IsVisible = _carouselItems.Count > 0;
        BuildFavorites(visible);
        ShowSelection();
        NewFolderButton.IsEnabled = Folders.Count < AppConstants.MAX_BOOKMARK_FOLDERS;
    }

    /// <summary>Sizes the turntable to the room its row has left, between a minimum and its full width.</summary>
    private void FitCarousel()
    {
        double available;
        if (TabsHost.Parent is Grid { ColumnDefinitions.Count: > 1 } topBar && Grid.GetColumn(TabsHost) == 1)
        {
            if (topBar.Bounds.Width <= 0)
            {
                return; // Not laid out yet.
            }

            // Docked top/bottom: the middle of the top row, with as much room kept on the left as the right needs.
            var sides = topBar.Children.Where(child => child != TabsHost && child.IsVisible).Select(NaturalWidth).DefaultIfEmpty(0).Max();
            available = topBar.Bounds.Width - (2 * sides);
        }
        else if (TabsHost.Parent is Control { Bounds.Width: > 0 } host)
        {
            available = host.Bounds.Width; // Docked left/right: a row of its own.
        }
        else
        {
            return;
        }

        // The buttons either side of the turntable differ in width: pad the narrower side so the turntable itself is centred.
        var others = TabsHost.Children.Where(child => child != CarouselHost && child.IsVisible).ToList();
        var carouselAt = TabsHost.Children.IndexOf(CarouselHost);
        var left = others.Where(child => TabsHost.Children.IndexOf(child) < carouselAt).Sum(child => child.DesiredSize.Width + TabsHost.Spacing);
        var right = others.Where(child => TabsHost.Children.IndexOf(child) > carouselAt).Sum(child => child.DesiredSize.Width + TabsHost.Spacing);
        var side = IsHorizontal ? TABS_SIDE_MARGIN : 0;
        var margin = new Thickness(side + Math.Max(right - left, 0), TabsHost.Margin.Top, side + Math.Max(left - right, 0), TabsHost.Margin.Bottom);
        if (TabsHost.Margin != margin)
        {
            TabsHost.Margin = margin;
        }

        var used = left + right + margin.Left + margin.Right;
        var width = Math.Clamp(available - used, MIN_CAROUSEL_WIDTH, _maxCarouselWidth);
        if (Math.Abs(CarouselHost.Width - width) > 1)
        {
            CarouselHost.Width = width;
        }
    }

    /// <summary>
    /// How wide a top-bar side wants to be. A row is added up from its children, which it measures without a limit: its
    /// own measured width is already cut to the room the turntable left it.
    /// </summary>
    private static double NaturalWidth(Control control)
    {
        if (control is StackPanel { Orientation: Orientation.Horizontal } row)
        {
            var shown = row.Children.Where(child => child.IsVisible).ToList();
            return shown.Sum(child => child.DesiredSize.Width) + (row.Spacing * Math.Max(shown.Count - 1, 0)) + row.Margin.Left + row.Margin.Right;
        }

        return control.DesiredSize.Width;
    }

    private static IBrush FolderBrush(int index) => _folderPalette[index % _folderPalette.Length];

    /// <summary>Saves a pasted item into the folder at the front of the carousel.</summary>
    public async Task AddToFrontFolderAsync(ClipboardSnapshot snapshot)
    {
        var folder = (_folderFilter is { } id ? _store.Find(id) : null) ?? VisibleFolders.FirstOrDefault();
        if (folder is null)
        {
            ShowToast(_kindFilter is { } kind ? $"No {kind.ToLabel().ToLowerInvariant()} folder yet: make one with +" : "Make a folder first with +");
            return;
        }

        if (folder.Kind == BookmarkFolderKind.TimeZones)
        {
            if (TimeZoneLookup.TryFind(snapshot.Text, out var zone))
            {
                await AddZoneAsync(folder, zone);
            }
            else
            {
                ShowToast($"“{folder.Name}” holds time zones: paste a city like Tokyo, or use the clock button");
            }

            return;
        }

        if (folder.Kind == BookmarkFolderKind.ColorPalette)
        {
            if (ColorText.TryParse(snapshot.Text, out var color))
            {
                await AddColorAsync(folder, color);
            }
            else
            {
                ShowToast($"“{folder.Name}” holds colours: paste a code like #FF8A3D");
            }

            return;
        }

        // Several files arrive as separate bookmarks; pair them later if they belong together.
        var parts = CanSplit(snapshot) ? await SplitFilesAsync(snapshot) : [snapshot];
        var added = _store.AddMany(folder.Id, parts);
        if (added == 0)
        {
            ShowToast($"“{folder.Name}” is full");
            return;
        }

        SearchBox.Text = string.Empty;
        Reload();
        ShowToast(added == 1 ? $"✓ Added to {folder.Name}" : $"✓ Added {added} items to {folder.Name}");
        Dispatcher.UIThread.Post(() => FocusCardAt(0), DispatcherPriority.Loaded);
    }

    private BookmarkFolder? OpenFolder() => _folderFilter is { } id ? _store.Find(id) : null;

    /// <summary>Pastes a card: a time zone card pastes the time there, everything else its saved content.</summary>
    private async Task ChooseCardAsync(DrawerCardView card)
    {
        // A double-click is two clicks: paste once.
        var now = DateTimeOffset.UtcNow;
        if (card.BookmarkId == _lastChosenId && now - _lastChosenAt < _repeatChooseWindow)
        {
            return;
        }

        _lastChosenId = card.BookmarkId;
        _lastChosenAt = now;
        if (card.PasteText is not { } text)
        {
            Choose(card.Snapshot);
            return;
        }

        if (_snapshots is not null && await _snapshots.CreateTextSnapshotAsync(text) is { } converted)
        {
            Choose(converted);
        }
    }

    /// <summary>Fills in picture/video thumbnails as they load; cards show a file tile until then.</summary>
    private void LoadFileThumbnails(IEnumerable<DrawerCardView> cards)
    {
        if (_thumbnails is null)
        {
            return;
        }

        foreach (var preview in cards.SelectMany(card => card.FilePreviews).Where(preview => preview.WantsThumbnail))
        {
            _ = LoadThumbnailAsync(preview);
        }
    }

    private async Task LoadThumbnailAsync(FilePreviewView preview)
    {
        try
        {
            preview.Thumbnail = await _thumbnails!.GetAsync(preview.FilePath);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Thumbnail failed for '{preview.FilePath}': {ex.Message}");
        }
    }

    private static bool CanSplit(ClipboardSnapshot snapshot) => snapshot.Kind == ClipboardContentKind.Files && snapshot.Files.Count > 1;

    private async Task<List<ClipboardSnapshot>> SplitFilesAsync(ClipboardSnapshot snapshot)
    {
        var parts = new List<ClipboardSnapshot>();
        if (_snapshots is null)
        {
            return [snapshot];
        }

        foreach (var file in snapshot.Files)
        {
            if (await _snapshots.CreateFilesSnapshotAsync([file]) is { } part)
            {
                parts.Add(part);
            }
        }

        return parts.Count > 0 ? parts : [snapshot];
    }

    private List<DrawerCardView> SelectedCards => _cards.Where(card => card.IsSelected).ToList();

    private void ToggleSelection(DrawerCardView card)
    {
        if (!card.CanPair)
        {
            ShowToast("Only files and pictures can be paired");
            return;
        }

        card.IsSelected = !card.IsSelected;
        UpdatePairBar();
    }

    private void ClearSelection()
    {
        foreach (var card in _cards)
        {
            card.IsSelected = false;
        }

        UpdatePairBar();
    }

    private void UpdatePairBar()
    {
        var count = SelectedCards.Count;
        PairBar.IsVisible = count > 0;
        PairBarText.Text = count == 1 ? "1 selected" : $"{count} selected";
        PairBarHint.Text = count < 2 ? "Select another file or picture to pair" : string.Empty;
        PairBarHint.IsVisible = count < 2;
        PairButton.IsEnabled = count >= 2;
        PairButton.Content = count >= 2 ? $"Pair {count} into one" : "Pair into one";
    }

    /// <summary>Pairs the selected files/pictures into one bookmark that copies them all together.</summary>
    private async Task PairSelectedAsync()
    {
        var selected = SelectedCards;
        if (selected.Count < 2 || _snapshots is null || _pairing)
        {
            return;
        }

        _pairing = true;
        PairButton.IsEnabled = false;
        try
        {
            var paths = new List<string>();
            foreach (var card in selected)
            {
                if (card.Snapshot.Kind == ClipboardContentKind.Files)
                {
                    paths.AddRange(card.Snapshot.Files);
                }
                else if (await SaveImageFileAsync(card) is { } imagePath)
                {
                    paths.Add(imagePath);
                }
            }

            if (paths.Count < 2 || await _snapshots.CreateFilesSnapshotAsync(paths.Distinct().ToList()) is not { } combined)
            {
                ShowToast("Could not pair those items");
                return;
            }

            _store.Pair(selected.Select(card => (card.FolderId, card.BookmarkId)).ToList(), combined);
            Reload();
            ShowToast($"✓ Paired {selected.Count} items into one");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError($"Could not pair bookmarks: {ex.Message}");
            ShowToast("Could not save a picture for pairing");
        }
        finally
        {
            _pairing = false;
            PairButton.IsEnabled = true;
        }
    }

    /// <summary>A picture has no file of its own: save it next to the bookmarks so it can travel as a file.</summary>
    private async Task<string?> SaveImageFileAsync(DrawerCardView card)
    {
        if (_snapshots?.ExportImage(card.Snapshot) is not { } image)
        {
            return null;
        }

        var folder = AppSettings.PairedImagesDirectory;
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, $"{card.BookmarkId:N}.{image.Extension}");
        if (!File.Exists(path))
        {
            await File.WriteAllBytesAsync(path, image.Data);
        }

        return path;
    }

    private async Task SplitCardAsync(DrawerCardView card)
    {
        var parts = await SplitFilesAsync(card.Snapshot);
        if (parts.Count < 2)
        {
            return;
        }

        if (!_store.Split(card.FolderId, card.BookmarkId, parts))
        {
            ShowToast($"Not enough room in this folder to split into {parts.Count} items");
            return;
        }

        Reload();
        ShowToast($"✓ Split into {parts.Count} items");
    }

    public void ShowToast(string text)
    {
        AddedToastText.Text = text;
        AddedToast.Opacity = 1;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer(_toastDuration, DispatcherPriority.Normal, (_, _) =>
        {
            _toastTimer?.Stop();
            AddedToast.Opacity = 0;
        });
        _toastTimer.Start();
    }

    private void BeginNewFolder() => OpenDialog(DialogMode.NewFolder, Guid.Empty, "New folder", null, string.Empty, "Create");

    private void OpenDialog(DialogMode mode, Guid folderId, string title, string? message, string? name, string confirm)
    {
        _dialogMode = mode;
        _dialogFolderId = folderId;
        NewFolderBox.MaxLength = AppConstants.MAX_FOLDER_NAME_LENGTH;
        DialogTitle.Text = title;
        DialogMessage.Text = message;
        DialogMessage.IsVisible = message is not null;
        var editingNote = mode == DialogMode.EditNote;
        NewFolderBox.IsVisible = name is not null && !editingNote;
        NewFolderBox.Text = editingNote ? string.Empty : name ?? string.Empty;
        NoteBox.IsVisible = editingNote;
        NoteBox.Text = editingNote ? name : string.Empty;
        NewFolderDialog.Classes.Set("wide", editingNote);
        NewFolderCreate.Content = confirm;
        NewFolderCreate.Classes.Set("danger", mode == DialogMode.DeleteFolder);
        NewFolderOverlay.IsVisible = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (NoteBox.IsVisible)
            {
                NoteBox.Focus();
                NoteBox.CaretIndex = NoteBox.Text?.Length ?? 0;
            }
            else if (NewFolderBox.IsVisible)
            {
                NewFolderBox.Focus();
                NewFolderBox.SelectAll();
            }
            else
            {
                NewFolderCreate.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private void ConfirmDialog()
    {
        if (_dialogMode == DialogMode.EditNote)
        {
            _ = SaveNoteAsync();
            return;
        }

        var name = NewFolderBox.Text?.Trim();
        if (_dialogMode is not (DialogMode.DeleteFolder or DialogMode.RenameCard) && string.IsNullOrEmpty(name))
        {
            NewFolderBox.Focus();
            return;
        }

        CloseDialog();
        switch (_dialogMode)
        {
            case DialogMode.NewFolder when (Folders.Count, _store.CreateFolder(name!)) is (var before, { } created):
                if (_kindFilter is { } kind && Folders.Count > before)
                {
                    // Made while showing one type: it's that type. An existing folder of the same name keeps its own.
                    _store.SetFolderKind(created.Id, kind);
                }

                if (_kindFilter is { } filter && created.Kind != filter)
                {
                    SetKindFilter(null); // The same-named folder is another type: show all types so it can come to the front.
                }

                // Rebuild the turntable, then spin the new (or same-named existing) folder round to the front. With a
                // single folder the turntable doesn't move or report a change, so refresh the cards here too.
                BuildFolderStrip();
                FolderCarousel.TurnTo(created.Id);
                if (_folderFilter != created.Id)
                {
                    // The turntable didn't report it: already at the front (a favorite was open), or it's a favorite
                    // (not on the turntable at all). Open it here.
                    _folderFilter = created.Id;
                    ShowSelection();
                    FolderChanged?.Invoke(this, created.Id);
                }

                RefreshCards();
                break;
            case DialogMode.NewFolder:
                Trace.TraceWarning($"Could not create bookmark folder '{name}' (limit {AppConstants.MAX_BOOKMARK_FOLDERS}).");
                break;
            case DialogMode.RenameFolder:
                _store.RenameFolder(_dialogFolderId, name!);
                Reload();
                break;
            case DialogMode.RenameCard when _renamingCard is { } card:
                _renamingCard = null;
                _store.RenameBookmark(card.FolderId, card.BookmarkId, name ?? string.Empty);
                Reload();
                break;
            case DialogMode.DeleteFolder:
                _store.DeleteFolder(_dialogFolderId);
                if (_folderFilter == _dialogFolderId)
                {
                    _folderFilter = Folders.FirstOrDefault()?.Id;
                    FolderChanged?.Invoke(this, _folderFilter);
                }

                Reload();
                break;
        }
    }

    /// <summary>Names a card (its header): anything you like; empty goes back to "Text", "Time zone"….</summary>
    private void BeginRenameCard(DrawerCardView card)
    {
        _renamingCard = card;
        OpenDialog(DialogMode.RenameCard, card.FolderId, "Rename card", $"Leave it empty to show “{card.DefaultTitle}” again.", card.CustomTitle ?? card.DefaultTitle, "Rename");
        NewFolderBox.MaxLength = AppConstants.MAX_CARD_TITLE_LENGTH;
    }

    private void BeginEditNote(DrawerCardView card)
    {
        _editingCard = card;
        var message = card.Snapshot.Kind == ClipboardContentKind.RichText ? "Saving keeps the text but drops its formatting." : null;
        OpenDialog(DialogMode.EditNote, card.FolderId, "Edit note", message, card.Snapshot.Text, "Save");
    }

    private async Task SaveNoteAsync()
    {
        if (_editingCard is not { } card)
        {
            return;
        }

        var text = NoteBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            NoteBox.Focus(); // Empty notes aren't saved; use Remove to delete one.
            return;
        }

        CloseDialog();
        _editingCard = null;
        if (text == card.Snapshot.Text)
        {
            return;
        }

        try
        {
            if (_snapshots is not null && await _snapshots.CreateTextSnapshotAsync(text) is { } edited)
            {
                _store.Replace(card.FolderId, card.BookmarkId, edited);
                Reload();
                ShowToast("✓ Note saved");
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Could not save the edited note: {ex.Message}");
            ShowToast("Could not save the note");
        }
    }

    private void OnNoteKeyDown(object? sender, KeyEventArgs e)
    {
        // Enter adds a line; Ctrl+Enter saves.
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            ConfirmDialog();
        }
    }

    private void CloseDialog()
    {
        NewFolderOverlay.IsVisible = false;
        FocusFirstCard();
    }

    private void Reload()
    {
        BuildFolderStrip();
        RefreshCards();
    }

    private void OnFolderContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Control)?.FindAncestorOfType<Button>(includeSelf: true) is not { Tag: int index } item
            || index >= _carouselItems.Count
            || _carouselItems[index] is not { Id: { } folderId })
        {
            return;
        }

        e.Handled = true;
        ShowFolderMenu(folderId, item);
    }

    /// <summary>A folder's menu (on the carousel or a favorite): favorite, type, rename, delete.</summary>
    private void ShowFolderMenu(Guid folderId, Control anchor)
    {
        if (_store.Find(folderId) is not { } folder)
        {
            return;
        }

        var currentKind = folder.Kind;
        var type = new MenuItem
        {
            Header = "Folder type",
            ItemsSource = Enum.GetValues<BookmarkFolderKind>()
                .Select(kind =>
                {
                    var option = new MenuItem { Header = kind.ToLabel(), ToggleType = MenuItemToggleType.Radio, IsChecked = kind == currentKind };
                    option.Click += (_, _) => ChangeFolderKind(folderId, kind);
                    return option;
                })
                .ToList(),
        };
        var rename = new MenuItem { Header = "Rename…" };
        rename.Click += (_, _) => OpenDialog(DialogMode.RenameFolder, folderId, "Rename folder", null, folder.Name, "Rename");
        var delete = new MenuItem { Header = "Delete folder…", IsEnabled = Folders.Count > 1 }; // Always keep one folder to paste into.
        delete.Click += (_, _) => OpenDialog(
            DialogMode.DeleteFolder,
            folderId,
            $"Delete “{folder.Name}”?",
            folder.Items.Count == 0 ? "The folder is empty." : $"Its {Count(folder.Items.Count, "bookmark")} will be removed too.",
            null,
            "Delete");
        new ContextMenu { ItemsSource = new[] { FavoriteMenuItem(folder), type, rename, delete } }.Open(anchor);
    }

    private void OnCardContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Control)?.FindAncestorOfType<Button>(includeSelf: true) is not { DataContext: DrawerCardView card } button)
        {
            return;
        }

        e.Handled = true;
        var paste = new MenuItem { Header = "Paste" };
        paste.Click += async (_, _) => await ChooseCardAsync(card);
        var move = new MenuItem { Header = "Move to" };
        move.ItemsSource = Folders
            .Where(folder => folder.Id != card.FolderId)
            .Select(folder =>
            {
                var target = new MenuItem { Header = folder.Name };
                target.Click += (_, _) => MoveCard(card, folder.Id);
                return target;
            })
            .ToList();
        move.IsEnabled = Folders.Count > 1;
        var rename = new MenuItem { Header = "Rename…", InputGesture = new KeyGesture(Key.F2) };
        rename.Click += (_, _) => BeginRenameCard(card);
        var edit = new MenuItem { Header = "Edit note…", IsEnabled = card.CanEdit };
        edit.Click += (_, _) => BeginEditNote(card);
        var remove = new MenuItem { Header = "Remove bookmark" };
        remove.Click += (_, _) => RemoveCard(card);
        var select = new MenuItem { Header = card.IsSelected ? "Deselect" : "Select to pair", IsEnabled = card.CanPair };
        select.Click += (_, _) => ToggleSelection(card);
        var split = new MenuItem { Header = $"Split into {card.Snapshot.Files.Count} items", IsVisible = card.CanSplit };
        split.Click += async (_, _) => await SplitCardAsync(card);
        new ContextMenu { ItemsSource = new[] { paste, rename, edit, select, split, move, remove } }.Open(button);
    }

    private void MoveCard(DrawerCardView card, Guid targetFolderId)
    {
        if (_store.Add(targetFolderId, card.Snapshot, card.CustomTitle))
        {
            _store.Remove(card.FolderId, card.BookmarkId);
        }
        else if (_store.Find(targetFolderId) is { } target)
        {
            ShowToast($"“{target.Name}” is full");
        }

        Reload();
    }

    private void RemoveCard(DrawerCardView card)
    {
        var index = _cards.IndexOf(card);
        _store.Remove(card.FolderId, card.BookmarkId);
        Reload();
        Dispatcher.UIThread.Post(() => FocusCardAt(Math.Min(index, _cards.Count - 1)), DispatcherPriority.Loaded);
    }

    private DrawerCardView? FocusedCard() =>
        CardButtons().FirstOrDefault(button => button.IsFocused)?.DataContext as DrawerCardView;

    private void FocusCardAt(int index)
    {
        var buttons = CardButtons();
        if (index >= 0 && index < buttons.Count)
        {
            buttons[index].Focus(NavigationMethod.Directional);
            buttons[index].BringIntoView();
        }
    }

    private void RefreshCards()
    {
        var filter = SearchBox.Text?.Trim() ?? string.Empty;
        var searching = filter.Length > 0;
        var now = DateTimeOffset.UtcNow;
        var number = 0;

        // Browsing shows the front folder; searching looks through every folder.
        var folderIndex = Folders.Select((folder, index) => (folder.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        _cards = VisibleFolders
            .Where(folder => searching || folder.Id == _folderFilter)
            .SelectMany(folder => folder.Items.Select(bookmark => (folder, bookmark, brush: FolderBrush(folderIndex[folder.Id]))))
            .Where(pair => !searching
                || pair.bookmark.Snapshot.SearchText.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || (pair.bookmark.Title?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
                || pair.folder.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(pair => new DrawerCardView(++number, pair.folder.Id, pair.bookmark.Id, pair.bookmark.Snapshot, pair.folder.Name, pair.brush, now - pair.bookmark.AddedAt, SwatchFor(pair.folder, pair.bookmark.Snapshot), ClockFor(pair.folder, pair.bookmark.Snapshot), pair.bookmark.Title))
            .ToList();

        CardList.ItemsSource = _cards;
        KeepKeyboard();
        UpdatePairBar();
        CardScroller.Offset = default;
        LoadFileThumbnails(_cards);

        var empty = _cards.Count == 0;
        var openFolder = _folderFilter is { } id ? _store.Find(id) : null;
        var scopeEmpty = !searching && (openFolder?.Items.Count ?? 0) == 0;
        PickColorButton.IsVisible = openFolder?.Kind == BookmarkFolderKind.ColorPalette;
        AddZoneButton.IsVisible = TimeBar.IsVisible = openFolder?.Kind == BookmarkFolderKind.TimeZones;
        RefreshZoneChoices(openFolder);
        UpdateClocks();
        CardScroller.IsVisible = !empty;
        EmptyState.IsVisible = empty;
        (EmptyTitle.Text, EmptyBody.Text) = (scopeEmpty, openFolder) switch
        {
            (false, _) => ("No matches", "Nothing in any folder matches that search."),
            (true, { Kind: BookmarkFolderKind.TimeZones } zones) => ($"“{zones.Name}” has no time zones yet", "Use the clock button next to + to add one, or press Ctrl+V to paste a city like Tokyo."),
            (true, { Kind: BookmarkFolderKind.ColorPalette } palette) => ($"“{palette.Name}” has no colours yet", "Use the eyedropper next to + to pick colours from your screen, or press Ctrl+V to paste a code like #FF8A3D."),
            (true, { } folder) => ($"“{folder.Name}” is empty", "Press Ctrl+V to paste into this folder (hold it to pick from history), or use the ★ on NotClip's history."),
            _ when _kindFilter is { } kind && Folders.Count > 0 => ($"No {kind.ToLabel()} folders", "Use + to create one, or right-click a folder → Folder type to change it. Switch to All types to see every folder."),
            _ => ("No folders yet", "Use + to create a folder, then press Ctrl+V to paste into it."),
        };
        ManageButton.IsVisible = scopeEmpty && openFolder?.Kind is not (BookmarkFolderKind.ColorPalette or BookmarkFolderKind.TimeZones);
    }

    private static void OnSidewaysWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scroller)
        {
            return;
        }

        var maxX = Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width);
        var delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
        scroller.Offset = new Vector(Math.Clamp(scroller.Offset.X - delta * WHEEL_STEP_PX, 0, maxX), 0);
        e.Handled = true;
    }

    private void OnCardClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: DrawerCardView card } button)
        {
            return;
        }

        e.Handled = true;
        var ctrlClick = _ctrlClick;
        _ctrlClick = false; // Only for this click: Enter on a card later must paste, not select.
        switch (button.Tag)
        {
            case SELECT_TAG:
                ToggleSelection(card);
                break;
            case null when ctrlClick || SelectedCards.Count > 0:
                ToggleSelection(card); // While picking cards to pair, clicks select instead of paste.
                break;
            case EDIT_TAG:
                BeginEditNote(card);
                break;
            case REMOVE_TAG:
                RemoveCard(card);
                break;
            default:
                _ = ChooseCardAsync(card);
                break;
        }
    }

    private List<Button> CardButtons() =>
        CardList.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains(CARD_CLASS)).ToList();

    private void FocusFirstCard() => CardButtons().FirstOrDefault()?.Focus(NavigationMethod.Directional);

    /// <summary>
    /// After the cards are rebuilt (or a favorite in the title bar is clicked), keyboard focus goes back to the cards
    /// when it was lost with them or is outside the page; otherwise the page's keys (1–9, Enter, arrows, F2, Del,
    /// Tab) stop working. Typing in a box keeps its focus.
    /// </summary>
    private void KeepKeyboard() => Dispatcher.UIThread.Post(() =>
    {
        if (TopLevel.GetTopLevel(this) is not { } top || !IsEffectivelyVisible)
        {
            return;
        }

        var focused = top.FocusManager?.GetFocusedElement();
        if (focused is TextBox || (focused is Visual visual && this.IsVisualAncestorOf(visual)))
        {
            return;
        }

        FocusFirstCard();
    }, DispatcherPriority.Loaded);

    private void MoveFocus(int step)
    {
        var buttons = CardButtons();
        if (buttons.Count == 0)
        {
            return;
        }

        var current = buttons.FindIndex(button => button.IsFocused);
        var next = current < 0 ? 0 : Math.Clamp(current + step, 0, buttons.Count - 1);
        buttons[next].Focus(NavigationMethod.Directional);
        buttons[next].BringIntoView();
    }

    private void Choose(ClipboardSnapshot snapshot) => ItemChosen?.Invoke(this, snapshot);

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}
