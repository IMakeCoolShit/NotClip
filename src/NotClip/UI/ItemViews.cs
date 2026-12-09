using System.ComponentModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>One entry in the paste-mode dropdown.</summary>
internal sealed record ModeOptionView(ClipboardMode Mode, string Title, string KeyHint, string Description, Geometry? Icon);

/// <summary>One row in the main window's history or bookmark list. Meta updates in place so scrolling isn't reset.</summary>
internal sealed class HistoryItemView(string key, ClipboardSnapshot snapshot, string meta, bool isBookmarked) : INotifyPropertyChanged
{
    private string _meta = meta;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>History: the content signature. Bookmarks: the bookmark id.</summary>
    public string Key { get; } = key;

    public ClipboardSnapshot Snapshot { get; } = snapshot;

    public string Preview => Snapshot.Preview;

    public FlowDirection PreviewDirection => TextDirection.Of(Preview);

    public Bitmap? Thumbnail => Snapshot.Thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    public bool IsBookmarked { get; } = isBookmarked;

    public string Meta
    {
        get => _meta;
        set
        {
            if (_meta != value)
            {
                _meta = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Meta)));
            }
        }
    }
}

/// <summary>
/// One pasteable row in the Ctrl+V picker: a one-line preview, what kind of thing it is (link, code, a path, a colour…)
/// and when it was copied. Selected is the one row Enter pastes, whether the mouse or the arrow keys put it there.
/// </summary>
internal sealed class PickerItemView(int number, ClipboardSnapshot snapshot, string when) : INotifyPropertyChanged
{
    private const int FULL_TEXT_MAX_LENGTH = 600;

    private bool _isSelected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ClipboardSnapshot Snapshot { get; } = snapshot;

    /// <summary>The 1–9 quick key, or empty past the ninth row.</summary>
    public string Number { get; } = number is >= 1 and <= 9 ? number.ToString(CultureInfo.InvariantCulture) : string.Empty;

    public bool HasNumber => Number.Length > 0;

    public string Preview => Snapshot.Preview;

    public FlowDirection PreviewDirection => TextDirection.Of(Preview);

    public string When { get; } = when;

    public Bitmap? Thumbnail => Snapshot.Thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>A small tag naming what this is, or null for plain text.</summary>
    public string? Tag { get; } = PickerKinds.Tag(snapshot);

    public bool HasTag => Tag is not null;

    /// <summary>The colour itself, when the item is a colour code.</summary>
    public IBrush? Swatch { get; } = PickerKinds.Swatch(snapshot);

    public bool HasSwatch => Swatch is not null;

    /// <summary>More of the item than one line holds, for the preview under the list.</summary>
    public string FullText => Snapshot.Text is { } text
        ? (text.Length > FULL_TEXT_MAX_LENGTH ? TextCut.Head(text, FULL_TEXT_MAX_LENGTH) + "…" : text).Trim()
        : Snapshot.Kind == ClipboardContentKind.Files ? string.Join(Environment.NewLine, Snapshot.Files) : Snapshot.Preview;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }
}

/// <summary>One choice in the time bar's "in [zone]" box: null zone = your own time.</summary>
internal sealed record ZoneChoice(TimeZoneInfo? Zone, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One row in the add-time-zone list.</summary>
internal sealed record ZoneOption(TimeZoneInfo Zone, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A time zone card's clock: the time there at a moment you pick (now, or a time you set).</summary>
internal sealed class ZoneClock(TimeZoneInfo zone, string city)
{
    private const string DATE_FORMAT = "ddd d MMM";
    private const string SHORT_TIME_FORMAT = "t";
    private const char NARROW_NO_BREAK_SPACE = ' ';
    private const char NO_BREAK_SPACE = ' ';
    private const char MINUS_SIGN = '\u2212';

    private DateTimeOffset _there;
    private DateTimeOffset _here;

    public string City { get; } = city;

    public string Time => _there.ToString(SHORT_TIME_FORMAT, CultureInfo.CurrentCulture);

    public string Date => _there.ToString(DATE_FORMAT, CultureInfo.CurrentCulture);

    public string Offset => _there.Offset == TimeSpan.Zero
        ? "UTC"
        : $"UTC{(_there.Offset < TimeSpan.Zero ? MINUS_SIGN : '+')}{_there.Offset.Duration():hh\\:mm}";

    public string ZoneName => zone.IsDaylightSavingTime(_there) ? zone.DaylightName : zone.StandardName;

    /// <summary>"5 h ahead", "3 h 30 m behind" or "Same time as you".</summary>
    public string Difference
    {
        get
        {
            var gap = _there.Offset - _here.Offset;
            if (gap == TimeSpan.Zero)
            {
                return "Same time as you";
            }

            var size = gap.Duration();
            var amount = size.Minutes == 0 ? $"{(int)size.TotalHours} h" : $"{(int)size.TotalHours} h {size.Minutes} m";
            return gap > TimeSpan.Zero ? $"{amount} ahead of you" : $"{amount} behind you";
        }
    }

    /// <summary>The same moment in your own time, e.g. "= 8:30 PM your time" (with the date when it's another day).</summary>
    public string YourTime => _here.Date == _there.Date
        ? $"= {_here.ToString(SHORT_TIME_FORMAT, CultureInfo.CurrentCulture)} your time"
        : $"= {_here.ToString(SHORT_TIME_FORMAT, CultureInfo.CurrentCulture)} {_here.ToString(DATE_FORMAT, CultureInfo.CurrentCulture)} your time";

    /// <summary>What clicking the card pastes: just the time there, e.g. "3:30 PM Tue 9 Dec in New York (UTC−05:00)".</summary>
    // Plain spaces in what's pasted: Linux's ICU puts a narrow no-break space before AM/PM, which some apps can't show.
    public string PasteText => $"{Time} {Date} in {City} ({Offset})".Replace(NARROW_NO_BREAK_SPACE, ' ').Replace(NO_BREAK_SPACE, ' ');

    public void Set(DateTimeOffset moment)
    {
        _there = TimeZoneInfo.ConvertTime(moment, zone);
        _here = moment.ToLocalTime();
    }
}

/// <summary>
/// One card in the bookmarks slider: a coloured type header, the content, and a detail footer.
/// In a colour palette folder, <paramref name="swatch"/> turns a colour code into a swatch; in a time zones folder,
/// <paramref name="clock"/> turns a zone into a clock.
/// </summary>
internal sealed class DrawerCardView(int number, Guid folderId, Guid bookmarkId, ClipboardSnapshot snapshot, string folderName, IBrush folderBrush, TimeSpan age, Color? swatch = null, ZoneClock? clock = null, string? title = null)
    : INotifyPropertyChanged
{
    private static readonly string[] _clockProperties = [nameof(ZoneTime), nameof(ZoneDate), nameof(ZoneDifference), nameof(ZoneYourTime), nameof(Footer), nameof(PasteText)];
    private const double DARK_SWATCH_LUMINANCE = 0.55;
    private const int MAX_QUICK_PICK_NUMBER = 9;
    private const int MAX_BODY_CHARS = 400;
    private const int MAX_MOSAIC_FILES = 4;

    private static readonly IBrush _videoHeader = Brush.Parse("#EF4444");
    private static readonly IBrush _textHeader = Brush.Parse("#3B82F6");
    private static readonly IBrush _linkHeader = Brush.Parse("#8B5CF6");
    private static readonly IBrush _richTextHeader = Brush.Parse("#EC4899");
    private static readonly IBrush _imageHeader = Brush.Parse("#10B981");
    private static readonly IBrush _filesHeader = Brush.Parse("#F59E0B");
    private static readonly IBrush _otherHeader = Brush.Parse("#64748B");
    private static readonly IBrush _colorHeader = Brush.Parse("#475569");
    private static readonly IBrush _zoneHeader = Brush.Parse("#0EA5E9");
    private static readonly IBrush _lightOnSwatch = Brushes.White;
    private static readonly IBrush _darkOnSwatch = Brush.Parse("#111827");

    private readonly Uri? _link = TryGetLink(snapshot);

    public Guid FolderId { get; } = folderId;

    public Guid BookmarkId { get; } = bookmarkId;

    public ClipboardSnapshot Snapshot { get; } = snapshot;

    public string FolderName { get; } = folderName;

    public IBrush FolderBrush { get; } = folderBrush;

    public bool HasNumber => number <= MAX_QUICK_PICK_NUMBER;

    public string NumberText => number.ToString();

    public string Preview => Snapshot.Preview;

    public FlowDirection PreviewDirection => TextDirection.Of(Preview);

    public Bitmap? Thumbnail => Snapshot.Thumbnail;

    public bool HasThumbnail => Thumbnail is not null;

    public string Age => $"{TimeText.Short(age)} ago";

    public bool IsSwatch => swatch is not null;

    public IBrush? SwatchBrush => swatch is { } color ? new SolidColorBrush(color) : null;

    public string SwatchHex => swatch is { } color ? ColorText.Hex(color) : string.Empty;

    public string SwatchHsl => swatch is { } color ? ColorText.Hsl(color) : string.Empty;

    public bool IsZone => clock is not null;

    public string ZoneCity => clock?.City ?? string.Empty;

    public string ZoneTime => clock?.Time ?? string.Empty;

    public string ZoneDate => clock?.Date ?? string.Empty;

    public string ZoneDifference => clock?.Difference ?? string.Empty;

    public string ZoneYourTime => clock?.YourTime ?? string.Empty;

    /// <summary>Text to paste instead of the stored content (a time zone card pastes the time there); null to paste the content.</summary>
    public string? PasteText => clock?.PasteText;

    /// <summary>Moves a time zone card's clock to <paramref name="moment"/>.</summary>
    public void SetTime(DateTimeOffset moment)
    {
        if (clock is null)
        {
            return;
        }

        clock.Set(moment);
        foreach (var property in _clockProperties)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
    }

    /// <summary>White text on dark colours, dark text on light ones.</summary>
    public IBrush SwatchForeground => swatch is { } color && Luminance(color) > DARK_SWATCH_LUMINANCE ? _darkOnSwatch : _lightOnSwatch;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Picked for pairing.</summary>
    public bool IsSelected
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    /// <summary>Files and pictures can be paired into one bookmark that pastes them together.</summary>
    public bool CanPair => Snapshot.Kind is ClipboardContentKind.Files or ClipboardContentKind.Image;

    /// <summary>A paired bookmark (several files) can be split back up.</summary>
    public bool CanSplit => Snapshot.Kind == ClipboardContentKind.Files && Snapshot.Files.Count > 1;

    /// <summary>Text notes (and links) can be edited; pictures, files and other data can only be removed.</summary>
    public bool CanEdit => Snapshot.Kind is ClipboardContentKind.Text or ClipboardContentKind.RichText && Snapshot.Text is not null;

    /// <summary>The files on this card (at most a 2×2 mosaic's worth), each with a thumbnail or file tile.</summary>
    public IReadOnlyList<FilePreviewView> FilePreviews { get; } = snapshot.Kind == ClipboardContentKind.Files
        ? snapshot.Files.Take(MAX_MOSAIC_FILES).Select(file => new FilePreviewView(file)).ToList()
        : [];

    public FilePreviewView? SingleFile => Snapshot.Files.Count == 1 ? FilePreviews.FirstOrDefault() : null;

    public bool IsSingleFile => SingleFile is not null;

    public bool IsFileMosaic => Snapshot.Kind == ClipboardContentKind.Files && Snapshot.Files.Count > 1;

    /// <summary>"+3" on the mosaic when more files are paired than it shows.</summary>
    public string MoreFilesText => $"+{Snapshot.Files.Count - MAX_MOSAIC_FILES}";

    public bool HasMoreFiles => Snapshot.Files.Count > MAX_MOSAIC_FILES;

    public bool ShowBodyText => !HasThumbnail && !IsSwatch && !IsZone && Snapshot.Kind != ClipboardContentKind.Files;

    /// <summary>The card's header: the name you gave it, otherwise what kind of content it is.</summary>
    public string KindTitle => title ?? DefaultTitle;

    /// <summary>The name you gave the card, or null.</summary>
    public string? CustomTitle => title;

    public string DefaultTitle => IsZone ? "Time zone" : IsSwatch ? "Colour" : _link is not null ? "Link" : Snapshot.Kind switch
    {
        ClipboardContentKind.Text => "Text",
        ClipboardContentKind.RichText => "Rich text",
        ClipboardContentKind.Image => "Image",
        ClipboardContentKind.Files when SingleFile is { } file => file.Category switch
        {
            FileCategory.Image => "Image",
            FileCategory.Video => "Video",
            FileCategory.Folder => "Folder",
            _ => "File",
        },
        ClipboardContentKind.Files => "Files",
        _ => Snapshot.KindLabel ?? "Other",
    };

    public IBrush HeaderBrush => IsZone ? _zoneHeader : IsSwatch ? _colorHeader : _link is not null ? _linkHeader : Snapshot.Kind switch
    {
        ClipboardContentKind.Text => _textHeader,
        ClipboardContentKind.RichText => _richTextHeader,
        ClipboardContentKind.Image => _imageHeader,
        ClipboardContentKind.Files when SingleFile is { Category: FileCategory.Image } => _imageHeader,
        ClipboardContentKind.Files when SingleFile is { Category: FileCategory.Video } => _videoHeader,
        ClipboardContentKind.Files => _filesHeader,
        _ => _otherHeader,
    };

    /// <summary>Several lines of the content, so cards are recognisable at a glance.</summary>
    public string Body => Snapshot.Kind switch
    {
        ClipboardContentKind.Text or ClipboardContentKind.RichText when Snapshot.Text is { } text =>
            text.Length > MAX_BODY_CHARS ? string.Concat(text.AsSpan(0, MAX_BODY_CHARS), "…") : text,
        ClipboardContentKind.Files => string.Join('\n', Snapshot.Files.Select(file => Path.GetFileName(file.TrimEnd('/', '\\')))),
        _ => Snapshot.Preview,
    };

    public FlowDirection BodyDirection => TextDirection.Of(Body);

    public string Footer => clock is not null ? $"{clock.Offset} · {clock.ZoneName}" : swatch is { } shown ? ColorText.Rgb(shown) : _link is not null ? _link.Host : Snapshot.Kind switch
    {
        ClipboardContentKind.Text or ClipboardContentKind.RichText when Snapshot.Text is { } text =>
            text.Length == 1 ? "1 character" : $"{text.Length:N0} characters",
        ClipboardContentKind.Image when Snapshot.ImageSize is { } size => $"{size.Width} × {size.Height}",
        ClipboardContentKind.Files when SingleFile is { } file => file switch
        {
            { Exists: false } => "File not found",
            { IsFolder: true } => "Folder",
            _ => FilePreviewView.FormatSize(file.Bytes),
        },
        ClipboardContentKind.Files => $"{Snapshot.Files.Count} files · {FilePreviewView.FormatSize(FilePreviews.Sum(file => file.Bytes))}{(HasMoreFiles ? "+" : string.Empty)}",
        _ => Snapshot.KindLabel ?? string.Empty,
    };

    private static double Luminance(Color color) => ((0.299 * color.R) + (0.587 * color.G) + (0.114 * color.B)) / byte.MaxValue;

    private static Uri? TryGetLink(ClipboardSnapshot snapshot) =>
        snapshot.Kind is ClipboardContentKind.Text or ClipboardContentKind.RichText
        && snapshot.Text?.Trim() is { Length: > 0 } text
        && !text.Contains(' ') && !text.Contains('\n')
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
}
