using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using NotClip.Core;
using NotClip.Platform;
using NotClip.UI;

namespace NotClip;

internal sealed class App : Application
{
    private static readonly (ClipboardMode Mode, string Label)[] _modeMenuEntries =
    [
        (ClipboardMode.Normal, "Normal"),
        (ClipboardMode.Queue, "Queue (in order)"),
    ];

    private readonly Dictionary<ClipboardMode, NativeMenuItem> _modeMenuItems = [];
    private IPasteInterceptor? _interceptor;
    private IClipboardBackend? _clipboardBackend;
    private ClipboardWatcher? _watcher;
    private PasteController? _controller;
    private BookmarkStore? _bookmarks;
    private MainWindow? _mainWindow;
    private TrayIcon? _trayIcon;
    private IDisposable? _showRequests;
    private NativeMenuItem? _pickerMenuItem;
    private IScreenTextTrigger? _screenTextTrigger;
    private IScreenTextReader? _screenTextReader;
    private ScreenTextOverlay? _screenText;

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new Theme());
        RequestedThemeVariant = ThemeVariant.Dark;
        Name = AppConstants.APP_NAME;
    }

    /// <summary>Bookmarks of pictures paired under ClipaRoo: point them at NotClip's copies (once; then nothing to do).</summary>
    private static async Task RelinkPairedImagesAsync(BookmarkStore bookmarks, IClipboardBackend clipboard)
    {
        try
        {
            await bookmarks.RelinkMovedPairedImagesAsync(clipboard.CreateFilesSnapshotAsync);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Could not relink paired pictures from ClipaRoo: {ex}");
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // A tray app that quietly disappears loses the user's clipboard history and leaves Ctrl+V unwatched: a bug in
        // one window's event handler is logged and that action dropped, and NotClip keeps running.
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Trace.TraceError($"Unexpected error (NotClip kept running): {e.Exception}");
            e.Handled = true;
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var icon = TrayIconFactory.Create();
            var settings = AppSettings.Load();

            // The ignore list before anything looks at other apps: the window's count, and the hooks' first look at
            // the app in front, must already know what to leave alone.
            if (OperatingSystem.IsWindows())
            {
                WindowsGameCheck.WarmUp();
            }

            IgnoreList.Configure(settings);
            var bookmarks = BookmarkStore.Load();
            _bookmarks = bookmarks;
            var history = new ClipboardHistory();
            _mainWindow = new MainWindow { Icon = icon };
            var clipboard = _mainWindow.Clipboard ?? throw new InvalidOperationException("Clipboard is unavailable.");

            (_interceptor, _clipboardBackend) = PlatformServices.Create(clipboard, _mainWindow.StorageProvider);
            _watcher = new ClipboardWatcher(_clipboardBackend);
            _controller = new PasteController(_interceptor, history, _watcher, _clipboardBackend, settings, bookmarks);
            _mainWindow.Initialize(_controller, history, bookmarks, settings);
            _ = RelinkPairedImagesAsync(bookmarks, _clipboardBackend);
            _mainWindow.QuitRequested += (_, _) =>
            {
                _mainWindow.AllowClose = true;
                desktop.Shutdown();
            };

            _trayIcon = CreateTrayIcon(icon, desktop);
            TrayIcon.SetIcons(this, [_trayIcon]);
            _controller.SettingsChanged += (_, _) => UpdateTray(history);
            history.Changed += (_, _) => UpdateTray(history);
            UpdateTray(history);

            desktop.Exit += (_, _) => Shutdown();
            // The ignore list first: the hooks' first look at the app in front must already know what to leave alone.
            _controller.Start();
            if (ScreenTextServices.Create(() => true, () => settings.ScreenTextLeftToRight) is var (trigger, reader))
            {
                _screenTextTrigger = trigger;
                _screenTextReader = reader;
                _screenText = new ScreenTextOverlay(trigger, reader, _controller);
                trigger.Start();
            }

            _mainWindow.Show();
            _showRequests = ShowRequest.Watch(() => Dispatcher.UIThread.Post(() =>
            {
                Trace.TraceInformation("Started again: showing the window.");
                ShowMainWindow();
            }));
        }

        base.OnFrameworkInitializationCompleted();
    }

    private TrayIcon CreateTrayIcon(WindowIcon icon, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var menu = new NativeMenu();
        var open = new NativeMenuItem("Open NotClip");
        open.Click += (_, _) => ShowMainWindow();
        menu.Items.Add(open);
        var openBookmarks = new NativeMenuItem("Bookmarks…");
        openBookmarks.Click += (_, _) => _controller?.OpenBookmarks();
        menu.Items.Add(openBookmarks);
        menu.Items.Add(new NativeMenuItemSeparator());

        foreach (var (mode, label) in _modeMenuEntries)
        {
            var item = new NativeMenuItem(label)
            {
                ToggleType = NativeMenuItemToggleType.Radio,
                IsEnabled = mode == ClipboardMode.Normal || _controller!.CanIntercept,
            };
            item.Click += (_, _) => _controller!.SetMode(mode);
            _modeMenuItems[mode] = item;
            menu.Items.Add(item);
        }

        _pickerMenuItem = new NativeMenuItem("Picker (hold Ctrl+V)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsEnabled = _controller!.CanIntercept,
        };
        _pickerMenuItem.Click += (_, _) => _controller!.SetPickerEnabled(!_controller.PickerEnabled);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_pickerMenuItem);

        menu.Items.Add(new NativeMenuItemSeparator());
        var exit = new NativeMenuItem("Exit");
        exit.Click += (_, _) =>
        {
            _mainWindow!.AllowClose = true;
            desktop.Shutdown();
        };
        menu.Items.Add(exit);

        var tray = new TrayIcon { Icon = icon, Menu = menu, ToolTipText = $"{AppConstants.APP_NAME} ({AppConstants.FULL_NAME})", IsVisible = true };
        tray.Clicked += (_, _) => ShowMainWindow();
        return tray;
    }

    private void UpdateTray(ClipboardHistory history)
    {
        if (_controller is null || _trayIcon is null)
        {
            return;
        }

        foreach (var (mode, item) in _modeMenuItems)
        {
            item.IsChecked = mode == _controller.Mode;
        }

        if (_pickerMenuItem is not null)
        {
            _pickerMenuItem.IsChecked = _controller.PickerEnabled;
        }

        var detail = _controller.Mode == ClipboardMode.Queue
            ? $"Queue mode, {history.QueueCount} waiting"
            : "Normal mode";
        if (_controller.PickerEnabled)
        {
            detail += ", picker on";
        }

        _trayIcon.ToolTipText = $"{AppConstants.APP_NAME}: {detail}";
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        _mainWindow.ShowSettings();
    }

    private void Shutdown()
    {
        _showRequests?.Dispose();
        _screenTextTrigger?.Dispose();
        _screenText?.Dispose();
        _screenTextReader?.Dispose();
        _controller?.Dispose();
        _watcher?.Dispose();
        _interceptor?.Dispose();
        _clipboardBackend?.Dispose();
        _trayIcon?.Dispose();
        _bookmarks?.WaitForPendingSave();
    }
}
