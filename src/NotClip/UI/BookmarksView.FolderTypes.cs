using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotClip.Core;
using NotClip.Platform;

namespace NotClip.UI;

/// <summary>
/// The Bookmarks page's folder types: the type filter on the turntable, colour palettes (eyedropper, swatches) and
/// time zones (clocks, the "show times at" bar, the add-zone list).
/// </summary>
internal sealed partial class BookmarksView
{
    private const string ALL_TYPES_LABEL = "All types";
    private const string SELECTED_CLASS = "selected";
    private const string YOUR_TIME_LABEL = "your time";
    private const double ZONE_PICKER_WIDTH = 340;
    private const double ZONE_PICKER_HEIGHT = 300;
    private static readonly TimeSpan _clockTick = TimeSpan.FromSeconds(1);

    private readonly IScreenCapture _capture = ScreenCaptures.Create();
    private readonly DispatcherTimer _clockTimer;
    private BookmarkFolderKind? _kindFilter;
    private bool _picking;
    private DateTime? _referenceTime; // Wall-clock time the time zone cards compare against, in _referenceZone; null = now.
    private TimeZoneInfo? _referenceZone; // Zone the set time is in; null = your own.
    private bool _syncingTime;
    private long _shownMinute = -1;

    // ---- Type filter ----
    private static string KindFilterLabel(BookmarkFolderKind? kind) => kind?.ToLabel() ?? ALL_TYPES_LABEL;

    private void ShowKindFilterMenu()
    {
        var menu = new MenuFlyout();
        foreach (var kind in new BookmarkFolderKind?[] { null }.Concat(Enum.GetValues<BookmarkFolderKind>().Cast<BookmarkFolderKind?>()))
        {
            var option = new MenuItem { Header = KindFilterLabel(kind), ToggleType = MenuItemToggleType.Radio, IsChecked = kind == _kindFilter };
            option.Click += (_, _) => SetKindFilter(kind);
            menu.Items.Add(option);
        }

        menu.ShowAt(TypeFilterButton);
    }

    private void SetKindFilter(BookmarkFolderKind? kind)
    {
        if (kind == _kindFilter)
        {
            return;
        }

        _kindFilter = kind;
        TypeFilterText.Text = KindFilterLabel(kind);
        KindFilterChanged?.Invoke(this, kind);
        _cardEntryShift = new Vector(0, CARD_RISE_SHIFT_PX);
        Reload();
    }

    // ---- Colour palettes, and switching a folder's type ----

    /// <summary>The palette's eyedropper: hides the window, lets you click a colour anywhere, and adds it to the front folder.</summary>
    private async Task PickIntoPaletteAsync()
    {
        if (_picking
            || TopLevel.GetTopLevel(this) is not Window host
            || (_folderFilter is { } id ? _store.Find(id) : null) is not { Kind: BookmarkFolderKind.ColorPalette } folder)
        {
            return;
        }

        _picking = true;
        try
        {
            if (await ColorPickerOverlay.PickHidingAsync(host, _capture) is { } color)
            {
                await AddColorAsync(folder, color);
            }
        }
        finally
        {
            _picking = false;
        }
    }

    /// <summary>Saves a colour (as its hex code, which is what pasting it gives) at the top of a palette.</summary>
    private async Task AddColorAsync(BookmarkFolder folder, Color color)
    {
        var hex = ColorText.Hex(color);
        if (_snapshots is null || await _snapshots.CreateTextSnapshotAsync(hex) is not { } snapshot)
        {
            ShowToast($"Could not add {hex}");
            return;
        }

        if (!_store.Add(folder.Id, snapshot))
        {
            ShowToast($"“{folder.Name}” is full");
            return;
        }

        SearchBox.Text = string.Empty;
        Reload();
        ShowToast($"✓ Added {hex} to {folder.Name}");
        Dispatcher.UIThread.Post(() => FocusCardAt(0), DispatcherPriority.Loaded);
    }

    private void ChangeFolderKind(Guid folderId, BookmarkFolderKind kind)
    {
        if (_store.Find(folderId) is not { } folder || folder.Kind == kind)
        {
            return;
        }

        _store.SetFolderKind(folderId, kind);
        Reload();
        var misfits = folder.Items.Count(item => !Fits(kind, item.Snapshot));
        ShowToast(misfits == 0
            ? $"✓ “{folder.Name}” is now a {kind.ToLabel()} folder"
            : $"✓ “{folder.Name}” is now a {kind.ToLabel()} folder ({Count(misfits, "item")} that don't fit stay as they are)");
    }

    /// <summary>Whether an item shows as this folder type's card (swatch, clock) rather than a plain one.</summary>
    private static bool Fits(BookmarkFolderKind kind, ClipboardSnapshot snapshot) => kind switch
    {
        BookmarkFolderKind.ColorPalette => ColorText.TryParse(snapshot.Text, out _),
        BookmarkFolderKind.TimeZones => TimeZoneLookup.TryFindStored(snapshot.Text, out _),
        _ => true,
    };

    private static Color? SwatchFor(BookmarkFolder folder, ClipboardSnapshot snapshot) =>
        folder.Kind == BookmarkFolderKind.ColorPalette && ColorText.TryParse(snapshot.Text, out var color) ? color : null;

    private ZoneClock? ClockFor(BookmarkFolder folder, ClipboardSnapshot snapshot)
    {
        if (folder.Kind != BookmarkFolderKind.TimeZones || !TimeZoneLookup.TryFindStored(snapshot.Text, out var zone))
        {
            return null;
        }

        var clock = new ZoneClock(zone, TimeZoneLookup.City(zone));
        clock.Set(Moment());
        return clock;
    }

    // ---- Time zones ----

    /// <summary>The moment time zone cards show: the time you set (in the zone you chose), or now.</summary>
    private DateTimeOffset Moment()
    {
        if (_referenceTime is not { } wall)
        {
            return DateTimeOffset.Now;
        }

        var zone = _referenceZone ?? TimeZoneInfo.Local;
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            // Skipped by the clocks going forward (2:30 on a spring-forward night): it means the same hour after.
            unspecified = unspecified.AddHours(1);
        }

        // A time that happens twice (autumn fall-back) means the first one, still on summer time.
        var offset = zone.IsAmbiguousTime(unspecified) ? zone.GetAmbiguousTimeOffsets(unspecified).Max() : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>A different "in [zone]": the time in the pickers now means that zone's clock.</summary>
    private void OnPickedZone()
    {
        if (_syncingTime)
        {
            return;
        }

        _referenceZone = (TimeZoneBox.SelectedItem as ZoneChoice)?.Zone;
        SyncTimePickers();
        UpdateClocks();
    }

    /// <summary>Fills "in [zone]" with your time plus every zone in the open folder, keeping the choice if it's still there.</summary>
    private void RefreshZoneChoices(BookmarkFolder? folder)
    {
        if (folder?.Kind != BookmarkFolderKind.TimeZones)
        {
            return; // No time bar here: keep the choice for when a time zones folder is back in front.
        }

        var choices = new List<ZoneChoice> { new(null, YOUR_TIME_LABEL) };
        foreach (var item in folder.Items)
        {
            if (TimeZoneLookup.TryFindStored(item.Snapshot.Text, out var zone) && choices.All(choice => choice.Zone?.Id != zone.Id))
            {
                choices.Add(new ZoneChoice(zone, TimeZoneLookup.City(zone)));
            }
        }

        var keep = choices.FirstOrDefault(choice => choice.Zone?.Id == _referenceZone?.Id) ?? choices[0];
        var zoneChanged = keep.Zone?.Id != _referenceZone?.Id;
        if (zoneChanged && _referenceTime is not null)
        {
            // The chosen zone is gone: keep the same moment, written in the zone that replaces it.
            _referenceTime = TimeZoneInfo.ConvertTime(Moment(), keep.Zone ?? TimeZoneInfo.Local).DateTime;
        }

        _referenceZone = keep.Zone;
        _syncingTime = true;
        try
        {
            TimeZoneBox.ItemsSource = choices;
            TimeZoneBox.SelectedItem = keep;
        }
        finally
        {
            _syncingTime = false;
        }

        if (zoneChanged)
        {
            SyncTimePickers();
        }
    }

    private void SetReferenceTime(DateTime? local)
    {
        _referenceTime = local;
        TimeNowButton.Classes.Set(SELECTED_CLASS, local is null);
        SyncTimePickers();
        UpdateClocks();
    }

    private void OnPickedTime()
    {
        if (_syncingTime)
        {
            return;
        }

        var date = TimeDatePicker.SelectedDate ?? DateTime.Today;
        var time = TimeTimePicker.SelectedTime ?? TimeSpan.Zero;
        SetReferenceTime(date.Date + time);
    }

    /// <summary>Shows the compared moment in the date/time pickers (on the chosen zone's clock) without treating that as a choice.</summary>
    private void SyncTimePickers()
    {
        var shown = _referenceTime ?? TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _referenceZone ?? TimeZoneInfo.Local).DateTime;
        _syncingTime = true;
        try
        {
            TimeDatePicker.SelectedDate = shown.Date;
            TimeTimePicker.SelectedTime = new TimeSpan(shown.Hour, shown.Minute, 0);
        }
        finally
        {
            _syncingTime = false;
        }
    }

    /// <summary>While showing "now", the clocks keep moving.</summary>
    private void OnClockTick()
    {
        // Ticks every second but only redraws when the minute turns, so "now" is never a minute behind.
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        if (_referenceTime is null && minute != _shownMinute)
        {
            _shownMinute = minute;
            SyncTimePickers();
            UpdateClocks();
        }
    }

    private void UpdateClocks()
    {
        var moment = Moment();
        foreach (var card in _cards.Where(card => card.IsZone))
        {
            card.SetTime(moment);
        }
    }

    private TextBox? _zoneSearchBox;

    /// <summary>The clock button: a searchable list of every time zone; picking one adds it to the front folder.</summary>
    private void ShowAddZoneFlyout()
    {
        if (OpenFolder() is not { Kind: BookmarkFolderKind.TimeZones } folder)
        {
            return;
        }

        var options = TimeZoneLookup.All.Select(zone => new ZoneOption(zone, TimeZoneLookup.Label(zone))).ToList();
        var search = new TextBox { Watermark = "City or time zone, e.g. Tokyo", Width = ZONE_PICKER_WIDTH };
        search.Classes.Add("search");
        _zoneSearchBox = search; // Ctrl+V there is typing, not "save the clipboard into this folder".
        var list = new ListBox { ItemsSource = options, Width = ZONE_PICKER_WIDTH, MaxHeight = ZONE_PICKER_HEIGHT };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(search);
        panel.Children.Add(list);
        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };

        async Task AddAsync(ZoneOption option)
        {
            flyout.Hide();
            await AddZoneAsync(folder, option.Zone);
        }

        search.TextChanged += (_, _) =>
        {
            var query = search.Text?.Trim() ?? string.Empty;
            list.ItemsSource = options.Where(option => option.Label.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        };
        search.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && list.ItemsSource?.OfType<ZoneOption>().FirstOrDefault() is { } first)
            {
                e.Handled = true;
                await AddAsync(first);
            }
        };
        // Added on a click or Enter, not on selection: arrowing through the list only browses it.
        list.Tapped += async (_, e) =>
        {
            // Only a tap on a row: the scrollbar or the empty space below the rows doesn't add anything.
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is ZoneOption option)
            {
                await AddAsync(option);
            }
        };
        list.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is ZoneOption option)
            {
                e.Handled = true;
                await AddAsync(option);
            }
        };
        flyout.Opened += (_, _) => Dispatcher.UIThread.Post(() => search.Focus(), DispatcherPriority.Loaded);
        flyout.ShowAt(AddZoneButton);
    }

    /// <summary>Saves a time zone (by its id) at the top of a time zones folder.</summary>
    private async Task AddZoneAsync(BookmarkFolder folder, TimeZoneInfo zone)
    {
        var id = TimeZoneLookup.StorageId(zone);
        var city = TimeZoneLookup.City(zone);
        if (_snapshots is null || await _snapshots.CreateTextSnapshotAsync(id) is not { } snapshot)
        {
            ShowToast($"Could not add {city}");
            return;
        }

        if (!_store.Add(folder.Id, snapshot))
        {
            ShowToast($"“{folder.Name}” is full");
            return;
        }

        SearchBox.Text = string.Empty;
        Reload();
        ShowToast($"✓ Added {city} to {folder.Name}");
        Dispatcher.UIThread.Post(() => FocusCardAt(0), DispatcherPriority.Loaded);
    }
}
