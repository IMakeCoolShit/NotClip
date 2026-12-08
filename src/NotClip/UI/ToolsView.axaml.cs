using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using NotClip.Core;
using NotClip.Platform;

namespace NotClip.UI;

/// <summary>A swatch in the colour picker's recent row.</summary>
internal sealed record RecentColorView(string Hex, IBrush Brush);

/// <summary>The Tools page: a screen colour picker.</summary>
internal sealed partial class ToolsView : UserControl, IDisposable
{
    private const int MAX_RECENT_COLORS = 12;
    private static readonly Color _defaultColor = Color.Parse("#FF8A3D");
    private static readonly TimeSpan _copiedNoticeDuration = TimeSpan.FromSeconds(2.5);

    private readonly AppSettings _settings;
    private readonly Window _host;
    private readonly PasteController? _controller;
    private readonly IScreenCapture _capture = ScreenCaptures.Create();
    private readonly DispatcherTimer _copiedReset;
    private Color _color;
    private bool _picking;

    // Required by the XAML loader / designer.
    public ToolsView()
        : this(new AppSettings(), new Window(), null)
    {
    }

    public ToolsView(AppSettings settings, Window host, PasteController? controller)
    {
        InitializeComponent();
        _settings = settings;
        _host = host;
        _controller = controller;
        _copiedReset = new DispatcherTimer(_copiedNoticeDuration, DispatcherPriority.Background, (_, _) =>
        {
            _copiedReset!.Stop();
            CopiedText.Text = string.Empty;
        });

        ShowColor(_settings.RecentColors.Select(ParseColor).FirstOrDefault(color => color is not null) ?? _defaultColor);
        RefreshRecent();

        PickButton.Click += async (_, _) => await PickAsync();
        HexButton.Click += async (_, _) => await CopyAsync(ColorText.Hex(_color));
        RgbButton.Click += async (_, _) => await CopyAsync(ColorText.Rgb(_color));
        HslButton.Click += async (_, _) => await CopyAsync(ColorText.Hsl(_color));
        RecentList.AddHandler(Button.ClickEvent, OnRecentClickAsync);

        if (ScreenCaptures.UnavailableReason is { } captureReason)
        {
            PickButton.IsEnabled = false;
            ToolTip.SetTip(PickButton, captureReason);
        }
    }

    public void Dispose()
    {
        _copiedReset.Stop();
    }

    private static Color? ParseColor(string text) => Color.TryParse(text, out var color) ? color : null;

    private async Task PickAsync()
    {
        if (_picking)
        {
            return;
        }

        _picking = true;
        try
        {
            if (await ColorPickerOverlay.PickHidingAsync(_host, _capture) is { } color)
            {
                ShowColor(color);
                Remember(color);
                await CopyAsync(ColorText.Hex(color));
            }
        }
        finally
        {
            _picking = false;
        }
    }

    private void ShowColor(Color color)
    {
        _color = color;
        Swatch.Background = new SolidColorBrush(color);
        HexText.Text = ColorText.Hex(color);
        RgbText.Text = ColorText.Rgb(color);
        HslText.Text = ColorText.Hsl(color);
    }

    private void Remember(Color color)
    {
        var hex = ColorText.Hex(color);
        _settings.RecentColors.RemoveAll(existing => string.Equals(existing, hex, StringComparison.OrdinalIgnoreCase));
        _settings.RecentColors.Insert(0, hex);
        if (_settings.RecentColors.Count > MAX_RECENT_COLORS)
        {
            _settings.RecentColors.RemoveRange(MAX_RECENT_COLORS, _settings.RecentColors.Count - MAX_RECENT_COLORS);
        }

        _settings.Save();
        RefreshRecent();
    }

    private void RefreshRecent() =>
        RecentList.ItemsSource = _settings.RecentColors
            .Select(hex => ParseColor(hex) is { } color ? new RecentColorView(ColorText.Hex(color), new SolidColorBrush(color)) : null)
            .OfType<RecentColorView>()
            .ToList();

    private async void OnRecentClickAsync(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: RecentColorView recent } || ParseColor(recent.Hex) is not { } color)
        {
            return;
        }

        e.Handled = true;
        ShowColor(color);
        await CopyAsync(recent.Hex);
    }

    private async Task CopyAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            CopiedText.Text = $"✓ Copied {text}";
            _copiedReset.Stop();
            _copiedReset.Start();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Copying a colour failed: {ex.Message}");
        }
    }
}
