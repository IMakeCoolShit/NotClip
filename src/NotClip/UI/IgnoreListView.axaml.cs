using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NotClip.Core;
using NotClip.Platform;

namespace NotClip.UI;

/// <summary>An app with its icon, which arrives after the row is shown (a coloured letter until then, or for good).</summary>
internal abstract class AppIconView(string exePath) : INotifyPropertyChanged
{
    private static readonly IBrush _iconBackground = Brushes.Transparent;
    private static readonly IBrush[] _tiles =
    [
        new SolidColorBrush(Color.Parse("#FF7A45")),
        new SolidColorBrush(Color.Parse("#E0487E")),
        new SolidColorBrush(Color.Parse("#8B5CF6")),
        new SolidColorBrush(Color.Parse("#3B82F6")),
        new SolidColorBrush(Color.Parse("#14B8A6")),
        new SolidColorBrush(Color.Parse("#22A35A")),
        new SolidColorBrush(Color.Parse("#D99A1E")),
    ];

    private Bitmap? _icon;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string ExePath { get; } = exePath;

    public string Name { get; } = IgnoreList.AppName(exePath);

    public string Where { get; } = IgnoreList.AppSource(exePath);

    public string Initial => Name.Length > 0 ? char.ToUpper(Name[0], CultureInfo.CurrentCulture).ToString() : "?";

    public Bitmap? Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            Raise(nameof(Icon));
            Raise(nameof(HasIcon));
            Raise(nameof(Tile));
        }
    }

    public bool HasIcon => _icon is not null;

    /// <summary>Behind the letter: a colour of its own per app (the same every time), so the list isn't a wall of grey.</summary>
    public IBrush Tile => HasIcon ? _iconBackground : _tiles[Name.Sum(letter => letter) % _tiles.Length];

    protected void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>One app on the ignore list, as its card shows it.</summary>
internal sealed class IgnoredAppView(IgnoredApp app, Func<IgnoredAppView, bool, IgnoredApp?> setIgnored) : AppIconView(app.ExePath)
{
    public IgnoredApp App { get; private set; } = app;

    /// <summary>The card's switch: flipping it puts the app on the list or lets NotClip back in.</summary>
    public bool IsIgnored
    {
        get => App.Ignored;
        set
        {
            if (value != App.Ignored && setIgnored(this, value) is { } updated)
            {
                Update(updated);
            }
        }
    }

    /// <summary>A game NotClip has been let into: anti-cheat might notice.</summary>
    public bool IsAtRisk => App.IsGame && !App.Ignored;

    public string SwitchTip => App.Ignored
        ? "Ignored: NotClip stays out of it. Switch off to use NotClip here."
        : App.IsGame ? "NotClip works in this game. Anti-cheat may not like that: your call." : "NotClip works in this app.";

    public string SwitchName => $"Ignore {Name}";

    public string RemoveName => $"Take {Name} off the list";

    public void Update(IgnoredApp app)
    {
        App = app;
        Raise(nameof(App));
        Raise(nameof(IsIgnored));
        Raise(nameof(IsAtRisk));
        Raise(nameof(SwitchTip));
    }
}

/// <summary>An open app that can be added.</summary>
internal sealed class AddableAppView(string exePath) : AppIconView(exePath);

/// <summary>
/// The ignore list page (from Settings): every app NotClip leaves alone with its icon, the ones you added first and the
/// games found by themselves after. A switch per app lets NotClip back in (a game too, at your own risk); "Add app"
/// lists the apps open, or browses for any program.
/// </summary>
internal sealed partial class IgnoreListView : UserControl
{
    private const string BROWSE_TITLE = "Pick an app for NotClip to ignore";
    private const string BROWSE_LABEL = "Browse for a program…";
    private const string NO_OPEN_APPS = "No other apps open right now.";
    private const string NO_MATCH_FORMAT = "No apps match \"{0}\".";
    private const string NOTHING_LISTED = "Nothing on the list yet.";
    private const string GAMES_TITLE_FORMAT = "GAMES · FOUND AUTOMATICALLY · {0}";
    private const int ICON_PX = 64;
    private const double ADD_FLYOUT_WIDTH = 320;
    private const double ADD_FLYOUT_HEIGHT = 300;
    private const double MIN_CARD_WIDTH = 300;
    private const int MAX_COLUMNS = 6;

    private readonly AppSettings _settings;
    private readonly ThumbnailCache? _icons;
    private List<IgnoredAppView> _apps = [];

    // Required by the XAML loader / designer.
    public IgnoreListView()
        : this(new AppSettings(), null)
    {
    }

    public IgnoreListView(AppSettings settings, ThumbnailCache? icons)
    {
        InitializeComponent();
        _settings = settings;
        _icons = icons;
        BackButton.Click += (_, _) => BackRequested?.Invoke(this, EventArgs.Empty);
        AddButton.Click += (_, _) => ShowAddFlyout();
        SearchBox.TextChanged += (_, _) => Filter();
        AddedList.AddHandler(Button.ClickEvent, OnRemoveClick);
        ListScroller.SizeChanged += (_, _) => FitColumns();
        AddedList.Loaded += (_, _) => FitColumns();
        GamesList.Loaded += (_, _) => FitColumns();
    }

    /// <summary>As many columns of cards as fit, so a wide (top or bottom) window isn't one stretched list.</summary>
    private void FitColumns()
    {
        var columns = Math.Clamp((int)(ListScroller.Bounds.Width / MIN_CARD_WIDTH), 1, MAX_COLUMNS);
        foreach (var list in new[] { AddedList, GamesList })
        {
            if (list.ItemsPanelRoot is UniformGrid grid && grid.Columns != columns)
            {
                grid.Columns = columns;
            }
        }
    }

    /// <summary>The back button: return to Settings.</summary>
    public event EventHandler? BackRequested;

    /// <summary>The list changed, so Settings' count is out of date.</summary>
    public event EventHandler? Changed;

    /// <summary>Reads the list again (games found since, apps added elsewhere) and shows it.</summary>
    public void Refresh()
    {
        _apps = IgnoreList.Entries().Select(app => new IgnoredAppView(app, SetIgnored)).ToList();
        foreach (var app in _apps)
        {
            LoadIcon(app);
        }

        Filter();
    }

    /// <summary>Shows the apps matching the search: yours first, then the games, ignored before let in, by name.</summary>
    private void Filter()
    {
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        var shown = _apps
            .Where(app => query.Length == 0
                || app.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || app.ExePath.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var added = shown.Where(app => !app.App.IsGame).ToList();
        var games = shown.Where(app => app.App.IsGame).ToList();

        AddedList.ItemsSource = added;
        GamesList.ItemsSource = games;
        Dispatcher.UIThread.Post(FitColumns, DispatcherPriority.Loaded); // Panels are new after a source change.
        AddedSection.IsVisible = added.Count > 0;
        GamesSection.IsVisible = games.Count > 0;
        GamesTitle.Text = string.Format(CultureInfo.CurrentCulture, GAMES_TITLE_FORMAT, games.Count);
        EmptyText.IsVisible = shown.Count == 0;
        EmptyText.Text = query.Length > 0 ? string.Format(CultureInfo.CurrentCulture, NO_MATCH_FORMAT, query) : NOTHING_LISTED;
        CountText.Text = _apps.Count(app => app.IsIgnored).ToString(CultureInfo.CurrentCulture);
    }

    /// <summary>A card's switch was flipped: applies it and gives the card its new state.</summary>
    private IgnoredApp? SetIgnored(IgnoredAppView app, bool ignore)
    {
        Change(app.ExePath, ignore, remove: false);
        var updated = IgnoreList.Entries().FirstOrDefault(entry => string.Equals(entry.ExePath, app.ExePath, StringComparison.OrdinalIgnoreCase));
        Dispatcher.UIThread.Post(() => CountText.Text = _apps.Count(view => view.IsIgnored).ToString(CultureInfo.CurrentCulture));
        return updated;
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        // The switch is a button too: only the × takes an app off.
        if (e.Source is Button { DataContext: IgnoredAppView app } and not ToggleButton)
        {
            Change(app.ExePath, ignore: false, remove: true);
            Refresh();
        }
    }

    /// <summary>"Add app": the apps open right now, with their icons, and a way to browse for any other.</summary>
    private void ShowAddFlyout()
    {
        var apps = IgnoreList.AddableApps().Select(path => new AddableAppView(path)).OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var app in apps)
        {
            LoadIcon(app);
        }

        var list = new ItemsControl { ItemsSource = apps };
        var empty = new TextBlock { Text = NO_OPEN_APPS, Margin = new(8, 6) };
        empty.Classes.Add("cardBody");
        empty.IsVisible = apps.Count == 0;

        var browse = new Button { Content = BROWSE_LABEL, HorizontalAlignment = HorizontalAlignment.Stretch };
        browse.Classes.Add("flat");
        browse.Classes.Add("ghost");

        var title = new TextBlock { Text = "OPEN APPS", Margin = new(4, 0, 0, 2) };
        title.Classes.Add("sectionTitle");

        var panel = new DockPanel { Width = ADD_FLYOUT_WIDTH, LastChildFill = true };
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(browse, Dock.Bottom);
        panel.Children.Add(title);
        panel.Children.Add(browse);
        var body = new StackPanel { Margin = new(0, 4, 0, 8) };
        body.Children.Add(empty);
        body.Children.Add(list);
        panel.Children.Add(new ScrollViewer { Content = body, MaxHeight = ADD_FLYOUT_HEIGHT });

        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedRight };
        list.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if ((e.Source as Control)?.DataContext is AddableAppView app)
            {
                flyout.Hide();
                Add(app.ExePath);
            }
        });
        browse.Click += async (_, _) =>
        {
            flyout.Hide();
            await BrowseAsync();
        };
        flyout.ShowAt(AddButton);
    }

    private async Task BrowseAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var picked = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = BROWSE_TITLE, AllowMultiple = false });
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path)
        {
            Add(path);
        }
    }

    private void Add(string exePath)
    {
        Change(exePath, ignore: true, remove: false);
        SearchBox.Text = string.Empty;
        Refresh();
    }

    private void LoadIcon(AppIconView app)
    {
        if (_icons is null)
        {
            return;
        }

        _ = LoadIconAsync(app, _icons);
    }

    private static async Task LoadIconAsync(AppIconView app, ThumbnailCache icons)
    {
        try
        {
            var icon = await icons.GetAppIconAsync(app.ExePath, app.Name, ICON_PX);
            Dispatcher.UIThread.Post(() => app.Icon = icon);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"No icon for '{app.ExePath}': {ex.Message}");
        }
    }

    /// <summary>
    /// Ignores an app, lets NotClip back into it (kept on the list so it can be switched back), or takes an app you
    /// added off the list; then saves and applies it at once.
    /// </summary>
    private void Change(string exePath, bool ignore, bool remove)
    {
        bool Same(string path) => string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase);
        var isGame = IgnoreList.Entries().Any(app => app.IsGame && Same(app.ExePath));
        _settings.AllowedGames.RemoveAll(Same);
        if (remove)
        {
            _settings.IgnoredApps.RemoveAll(Same);
        }
        else if (ignore)
        {
            if (!isGame && !_settings.IgnoredApps.Any(Same))
            {
                _settings.IgnoredApps.Add(exePath);
            }
        }
        else
        {
            _settings.AllowedGames.Add(exePath); // Let in, but still listed (games, and apps you added).
        }

        _settings.Save();
        IgnoreList.Configure(_settings);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
