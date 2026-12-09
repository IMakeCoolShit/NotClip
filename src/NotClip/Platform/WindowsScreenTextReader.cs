using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using NotClip.Core;

namespace NotClip.Platform;

/// <summary>
/// Reads text from other apps through Windows UI Automation (what screen readers use): the app hands over its real
/// characters and where each one is drawn. Calls run one at a time on the thread pool (UI Automation must not be
/// called from the UI thread).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsScreenTextReader(Func<bool> leftToRight) : IScreenTextReader
{
    private const string CUI_AUTOMATION_CLSID = "ff48dba4-60ef-4201-aa87-54103eef594e";
    private const int TEXT_PATTERN_ID = 10014;
    private const int TEXT_FLOW_DIRECTIONS_ATTRIBUTE_ID = 40028;
    private const int FLOW_RIGHT_TO_LEFT = 1;
    private const int UNIT_CHARACTER = 0;
    private const int UNIT_LINE = 3;
    private const int ENDPOINT_START = 0;
    private const int ENDPOINT_END = 1;
    private const int MAX_ANCESTORS = 64;
    private const int MAX_VISIBLE_CHARACTERS = 8000;
    private const int MAX_JOINED_GAP_CHARACTERS = 300;
    private const int MAX_LINES = 5000;
    private const int MAX_LINES_NOT_SHOWN = 60;
    private static readonly TimeSpan _lineScanBudget = TimeSpan.FromMilliseconds(400);
    private const int MAX_TEXT_LENGTH = 100_000;
    private const int RECT_VALUES = 4;
    private const int SELECT_SETTLE_MS = 40;
    private const char EMBEDDED_OBJECT = '\uFFFC';
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEY_EVENT_F_KEY_UP = 0x0002;
    private const uint MAP_VK_TO_VSC = 0;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_C = 0x43;
    private const int KEY_PRESSED_BIT = 0x8000;
    private const int TEXT_PEEK_LENGTH = 256;
    private static readonly TimeSpan _snapshotLifetime = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<bool> _leftToRight = leftToRight;
    private IUIAutomation? _automation;
    private IUIAutomation? _checkAutomation;
    private int _preloading;
    private IUIAutomationElement? _owner;
    private List<CharBox> _characters = [];
    private List<TextLine> _lines = [];
    private DateTime _readAt;
    private PixelPoint _start;
    private ScreenTextSelection? _element;
    private IUIAutomationTextRange? _lastSpan;
    private int _processId;
    private bool _appSelects;
    private IUIAutomationTextPattern? _pattern;

    /// <summary>
    /// Says at once whether the app under the point shares its text: a few quick questions, on a connection of its own,
    /// so it's never stuck behind a long read (the pointer moves while Ctrl is held, and every place is asked about).
    /// Where it does, the text is then read ahead for a drag in the background, one read at a time.
    /// </summary>
    public async Task<ScreenTextPlace> PrepareAsync(PixelPoint point)
    {
        ScreenTextPlace place;
        try
        {
            place = await Task.Run(() => Check(point)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidCastException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Checking for screen text failed: {ex.Message}");
            return new ScreenTextPlace(TextShared: false, AppSelects: true); // The app doesn't answer: a drag is still its own.
        }

        if (place.TextShared && Interlocked.Exchange(ref _preloading, 1) == 0)
        {
            _ = RunAsync(() => Load(point), false).ContinueWith(_ => Volatile.Write(ref _preloading, 0), TaskScheduler.Default);
        }

        return place;
    }

    /// <summary>Whether the app at a point shares text that's on screen; nothing to say over NotClip itself or a password.</summary>
    private ScreenTextPlace Check(PixelPoint point)
    {
        if (IsIgnoredAt(point))
        {
            return new ScreenTextPlace(false, false);
        }

        _checkAutomation ??= (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(CUI_AUTOMATION_CLSID), throwOnError: true)!)!;

        // Checks run on every pointer move while Ctrl is held: let go of what each one asked for at once, rather than
        // leaving the app's accessibility objects alive until a garbage collection gets round to them.
        var owned = new List<object>();
        try
        {
            var element = _checkAutomation.ElementFromPoint(new UiaPoint(point.X, point.Y));
            if (element is null)
            {
                return new ScreenTextPlace(false, false);
            }

            owned.Add(element);
            if (element.CurrentProcessId == Environment.ProcessId || IsPassword(element))
            {
                return new ScreenTextPlace(false, false);
            }

            // As Load does: the outermost text container in the app, from what's under the pointer up.
            var processId = element.CurrentProcessId;
            var walker = _checkAutomation.RawViewWalker;
            owned.Add(walker);
            IUIAutomationTextPattern? pattern = null;
            var current = element;
            for (var depth = 0; current is not null && depth < MAX_ANCESTORS && current.CurrentProcessId == processId; depth++)
            {
                if (current.GetCurrentPattern(TEXT_PATTERN_ID) is IUIAutomationTextPattern found)
                {
                    owned.Add(found);
                    pattern = found;
                }

                current = walker.GetParentElement(current);
                if (current is not null)
                {
                    owned.Add(current);
                }
            }

            var shared = pattern is not null && HasVisibleText(pattern, point);
            return new ScreenTextPlace(shared, !shared || !_leftToRight());
        }
        finally
        {
            foreach (var comObject in owned)
            {
                Marshal.ReleaseComObject(comObject);
            }
        }
    }

    /// <summary>
    /// True if the window at a point is an ignored app's: then it's never asked about its text (asking goes into the
    /// app). Told by the window's process, from the system, before anything reaches the app.
    /// </summary>
    private static bool IsIgnoredAt(PixelPoint point) => IgnoreList.IsIgnoredWindow(WindowFromPoint(new WindowPoint(point.X, point.Y)));

    /// <summary>True if some of the text is on screen (a peek at its start, not a read of it all).</summary>
    private static bool HasVisibleText(IUIAutomationTextPattern pattern, PixelPoint point)
    {
        // The line under the pointer first: asking for everything visible takes a chat app's whole history, which can
        // take longer than the system waits.
        if (LineAt(pattern, point) is { } line)
        {
            return HasText(line) || HasText(pattern.DocumentRange);
        }

        if (pattern.GetVisibleRanges() is { Length: > 0 } visible)
        {
            for (var i = 0; i < visible.Length; i++)
            {
                if (HasText(visible.GetElement(i)))
                {
                    return true;
                }
            }

            return false;
        }

        return HasText(pattern.DocumentRange);
    }

    private static bool HasText(IUIAutomationTextRange range) =>
        range.GetText(TEXT_PEEK_LENGTH) is { } text && text.Any(letter => !char.IsWhiteSpace(letter) && letter != EMBEDDED_OBJECT);

    public Task<ScreenTextSelection?> AppSelectionAsync(PixelPoint point) => RunAsync(() =>
    {
        Thread.Sleep(SELECT_SETTLE_MS); // The app takes the button's release first.
        try
        {
            Load(point);
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidCastException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The app doesn't answer about its text (or only in part): its own copy is still taken.
            Trace.TraceWarning($"Reading the app's selection failed: {ex.Message}");
            _pattern = null;
        }

        // Its own copy copies what it selected, in the window the drag went to.
        _lastSpan = null;
        _appSelects = true;
        if (GetWindowThreadProcessId(GetForegroundWindow(), out var foreground) != 0 && !IgnoreList.IsIgnoredProcess((int)foreground))
        {
            _processId = (int)foreground;
        }

        var ranges = new List<IUIAutomationTextRange>();
        if (_pattern?.GetSelection() is { } selection)
        {
            for (var i = 0; i < selection.Length; i++)
            {
                ranges.Add(selection.GetElement(i));
            }
        }

        var characters = ReadRanges(ranges);
        return characters.Count == 0 ? null : Select(characters, default, default, wholeRow: false, everything: true).Selection;
    }, null);

    public Task<bool> BeginAsync(PixelPoint start) => RunAsync(() =>
    {
        _start = start;
        _lastSpan = null;
        return Load(start);
    }, false);

    public Task<ScreenTextSelection?> LineAsync() => RunAsync(() => Pick(_start, _start, wholeRow: true), null);

    public Task<ScreenTextSelection?> SelectAsync(PixelPoint end) => RunAsync(() => Pick(_start, end, wholeRow: false), null);

    /// <summary>
    /// Finds the text under <paramref name="point"/> and reads every character of it that's on screen, with where each
    /// one is drawn. Done once when the gesture starts (kept for a few seconds), so dragging needs no more questions to
    /// the app: some apps (Chrome) answer "what's at this point" and "where does this line end" unreliably.
    /// </summary>
    private bool Load(PixelPoint point)
    {
        _automation ??= (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(CUI_AUTOMATION_CLSID), throwOnError: true)!)!;
        _element = null;
        _appSelects = false;
        _pattern = null;
        if (IsIgnoredAt(point))
        {
            _owner = null;
            _characters = [];
            _lines = [];
            return false;
        }

        var element = _automation.ElementFromPoint(new UiaPoint(point.X, point.Y));
        if (element is null || element.CurrentProcessId == Environment.ProcessId || IsPassword(element))
        {
            _owner = null;
            _characters = [];
            _lines = [];
            return false;
        }

        _processId = element.CurrentProcessId;

        // The text belongs to a container (a document, an edit box) some levels up from what's under the pointer. The
        // outermost one in the app is taken: some apps (browsers) also give each paragraph text of its own, which would
        // keep a selection from running on into the next paragraph.
        var walker = _automation.RawViewWalker;
        (IUIAutomationElement Element, IUIAutomationTextPattern Pattern)? container = null;
        var current = element;
        for (var depth = 0; current is not null && depth < MAX_ANCESTORS && current.CurrentProcessId == _processId; depth++)
        {
            if (current.GetCurrentPattern(TEXT_PATTERN_ID) is IUIAutomationTextPattern found)
            {
                container = (current, found);
            }

            current = walker.GetParentElement(current);
        }

        if (container is var (owner, pattern))
        {
            _pattern = pattern;
            var fresh = DateTime.UtcNow - _readAt < _snapshotLifetime;
            if (!fresh || _owner is null || !IsSame(_automation, _owner, owner))
            {
                _owner = owner;
                var box = owner.CurrentBoundingRectangle;
                var shown = new PixelRect(box.Left, box.Top, Math.Max(0, box.Right - box.Left), Math.Max(0, box.Bottom - box.Top));
                _lines = LinesAround(pattern, point, shown) is { Count: > 0 } around ? around : VisibleLines(pattern, shown);
                _readAt = DateTime.UtcNow;
            }

            if (_lines.Count > 0)
            {
                // The rows around the point now; others when a drag reaches them.
                _characters = CharactersBetween(point.Y, point.Y);
                return true;
            }
        }

        _owner = null;
        _characters = [];
        _lines = [];

        // No text shared (a PDF viewer drawing its own pages, an app that keeps its text to itself): a drag is the app's
        // to select and copy. A click takes the element's own name as its text (a label, a button, a file name).
        _appSelects = true;
        var name = element.CurrentName;
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        var bounds = element.CurrentBoundingRectangle;
        _element = new ScreenTextSelection(name.Trim(), [new PixelRect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top)]);
        return true;
    }

    /// <summary>
    /// True if two elements are the same. One from a window that has since closed can't be compared (the system says so
    /// with an error): it isn't the same, so the text is read afresh rather than every gesture failing until it expires.
    /// </summary>
    private static bool IsSame(IUIAutomation automation, IUIAutomationElement first, IUIAutomationElement second)
    {
        try
        {
            return automation.CompareElements(first, second);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Trace.TraceInformation($"The text read before is gone ({ex.Message}): reading it afresh.");
            return false;
        }
    }

    /// <summary>A password box: never read. Some apps don't answer the question (not implemented): then it isn't one.</summary>
    private static bool IsPassword(IUIAutomationElement element)
    {
        try
        {
            return element.CurrentIsPassword != 0;
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or TimeoutException or InvalidOperationException)
        {
            return true; // Can't tell: treat it as a password and leave it alone.
        }
    }

    /// <summary>The lines on screen, in the app's order, with where each is drawn; their characters are read when needed.</summary>
    private static List<TextLine> VisibleLines(IUIAutomationTextPattern pattern, PixelRect shown)
    {
        var ranges = new List<IUIAutomationTextRange>();
        if (pattern.GetVisibleRanges() is { } visible)
        {
            // Each visible stretch widened to whole lines, in the text's order: apps leave pieces of a line out of the
            // stretches they list (a browser gave only the last piece of a line split by a highlighted word) and give
            // them out of order.
            var widened = new List<IUIAutomationTextRange>();
            for (var i = 0; i < visible.Length; i++)
            {
                widened.Add(WholeLines(visible.GetElement(i)));
            }

            widened.Sort((x, y) => x.CompareEndpoints(ENDPOINT_START, y, ENDPOINT_START));

            // Stretches close together in the text are joined, so a piece left out between them is read too. Far apart
            // they stay apart: a page's menu stuck to the top of the window is visible with the part scrolled to, and all
            // the page between them is not (joined, it was read instead of what's on screen, and took seconds).
            IUIAutomationTextRange? current = null;
            foreach (var range in widened)
            {
                if (current is null)
                {
                    current = range;
                    continue;
                }

                if (range.CompareEndpoints(ENDPOINT_START, current, ENDPOINT_END) <= 0 || IsShortGap(current, range))
                {
                    if (range.CompareEndpoints(ENDPOINT_END, current, ENDPOINT_END) > 0)
                    {
                        current.MoveEndpointByRange(ENDPOINT_END, range, ENDPOINT_END);
                    }

                    continue;
                }

                ranges.Add(current);
                current = range;
            }

            if (current is not null)
            {
                ranges.Add(current);
            }
        }

        if (ranges.Count == 0)
        {
            ranges.Add(pattern.DocumentRange);
        }

        var lines = new List<TextLine>();
        var watch = Stopwatch.StartNew();
        foreach (var range in ranges)
        {
            if (watch.Elapsed > _lineScanBudget)
            {
                break;
            }

            SplitLines(range, lines, shown, watch);
        }

        return lines;
    }

    /// <summary>The line of text under a point, or null if the app can't say (then what's visible is asked instead).</summary>
    private static IUIAutomationTextRange? LineAt(IUIAutomationTextPattern pattern, PixelPoint point)
    {
        try
        {
            var range = pattern.RangeFromPoint(new UiaPoint(point.X, point.Y));
            range?.ExpandToEnclosingUnit(UNIT_LINE);
            return range;
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The lines on screen, found from the one under the point outwards to the edges of the text's area: as quick in a
    /// chat app holding years of messages as in a short page. Null if the app can't say what's under a point.
    /// </summary>
    private static List<TextLine>? LinesAround(IUIAutomationTextPattern pattern, PixelPoint point, PixelRect shown)
    {
        if (shown.Width <= 0 || shown.Height <= 0 || LineAt(pattern, point) is not { } here)
        {
            return null;
        }

        try
        {
            var watch = Stopwatch.StartNew();
            var above = WalkLines(here, -1, shown, watch);
            var below = WalkLines(here, 1, shown, watch);
            above.Reverse();
            if (Where(here) is { } area)
            {
                above.Add(new TextLine(here, area));
            }

            above.AddRange(below);
            return WithoutOverlaps(above);
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidOperationException)
        {
            Trace.TraceWarning($"Finding the lines around the pointer failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Lines that share no text: Chrome's lines can overlap (a line holding bold text, found once from each side), and
    /// a letter in two of them would be copied twice. A line starting inside the one before it starts where that ends.
    /// </summary>
    private static List<TextLine> WithoutOverlaps(List<TextLine> lines)
    {
        var result = new List<TextLine>(lines.Count);
        foreach (var line in lines)
        {
            if (result.Count == 0 || line.Range.CompareEndpoints(ENDPOINT_START, result[^1].Range, ENDPOINT_END) >= 0)
            {
                result.Add(line);
                continue;
            }

            if (line.Range.CompareEndpoints(ENDPOINT_END, result[^1].Range, ENDPOINT_END) <= 0)
            {
                continue; // All of it is in the line before.
            }

            var rest = line.Range.Clone();
            rest.MoveEndpointByRange(ENDPOINT_START, result[^1].Range, ENDPOINT_END);
            if (Where(rest) is { } area)
            {
                result.Add(new TextLine(rest, area));
            }
        }

        return result;
    }

    /// <summary>Lines one after another from <paramref name="from"/> (up: -1, down: 1) while they're within what's shown.</summary>
    private static List<TextLine> WalkLines(IUIAutomationTextRange from, int step, PixelRect shown, Stopwatch watch)
    {
        var lines = new List<TextLine>();
        var line = from.Clone();
        var missed = 0;
        for (var count = 0; count < MAX_LINES && missed < MAX_LINES_NOT_SHOWN && watch.Elapsed <= _lineScanBudget; count++)
        {
            var previous = line.Clone();
            if (line.Move(UNIT_LINE, step) == 0)
            {
                break;
            }

            line.ExpandToEnclosingUnit(UNIT_LINE);
            if (line.CompareEndpoints(ENDPOINT_START, previous, ENDPOINT_START) == 0)
            {
                break; // It didn't really move: the start or end of the text.
            }

            // Chrome, moving a line at a time, can land past the start of the next line when that line holds a link or
            // bold text, so its first words belong to no line: the text between the two lines joins the new one.
            if (step > 0 && line.CompareEndpoints(ENDPOINT_START, previous, ENDPOINT_END) > 0 && IsShortGap(previous, line))
            {
                line.MoveEndpointByRange(ENDPOINT_START, previous, ENDPOINT_END);
            }
            else if (step < 0 && line.CompareEndpoints(ENDPOINT_END, previous, ENDPOINT_START) < 0 && IsShortGap(line, previous))
            {
                line.MoveEndpointByRange(ENDPOINT_END, previous, ENDPOINT_START);
            }

            var area = Where(line);
            if (area is { } drawn && drawn.Intersects(shown))
            {
                lines.Add(new TextLine(line.Clone(), drawn));
                missed = 0;
            }
            else if (area is { } beyond && (step < 0 ? beyond.Bottom <= shown.Y : beyond.Y >= shown.Bottom))
            {
                break; // Past the edge of what's shown.
            }
            else
            {
                missed++;
            }
        }

        return lines;
    }

    /// <summary>
    /// A stretch of text cut into the lines drawn on screen. Asking where a line is takes as long as asking where one
    /// letter is: a whole screen of lines is found in a few milliseconds, where reading every letter on a big screen took
    /// over a second. Lines not drawn (scrolled away, hidden) are left out. An app that can't cut its text into lines
    /// gives the stretch as one line, whose letters are all read.
    /// </summary>
    private static void SplitLines(IUIAutomationTextRange range, List<TextLine> lines, PixelRect shown, Stopwatch watch)
    {
        // Chat apps (Discord, Teams) say their whole history is visible: thousands of lines, nearly all scrolled away.
        // Only lines inside the text's own area on screen count; the scan stops past its bottom, after a long run of
        // lines not drawn, or when it has taken long enough, so a gesture never waits on it.
        var hasShown = shown.Width > 0 && shown.Height > 0;
        try
        {
            var line = range.Clone();
            line.MoveEndpointByRange(ENDPOINT_END, line, ENDPOINT_START);
            var anyLine = false;
            var missed = 0;
            for (var count = 0; count < MAX_LINES && missed < MAX_LINES_NOT_SHOWN && watch.Elapsed <= _lineScanBudget
                && line.MoveEndpointByUnit(ENDPOINT_END, UNIT_LINE, 1) != 0; count++)
            {
                anyLine = true;
                var last = line.CompareEndpoints(ENDPOINT_END, range, ENDPOINT_END) >= 0;
                if (last)
                {
                    line.MoveEndpointByRange(ENDPOINT_END, range, ENDPOINT_END);
                }

                var area = Where(line);
                if (area is { } drawn && (!hasShown || drawn.Intersects(shown)))
                {
                    lines.Add(new TextLine(line.Clone(), drawn));
                    missed = 0;
                }
                else if (area is { } below && hasShown && below.Y >= shown.Bottom)
                {
                    return; // Past the bottom of what's shown: the rest is further down.
                }
                else
                {
                    missed++;
                }

                if (last)
                {
                    return;
                }

                line.MoveEndpointByRange(ENDPOINT_START, line, ENDPOINT_END);
            }

            if (anyLine)
            {
                return; // Lines found, if none on screen: nothing of this stretch to read.
            }
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidOperationException)
        {
            Trace.TraceWarning($"Finding the lines on screen failed: {ex.Message}");
        }

        // An app that can't cut its text into lines: the stretch as one, read whole.
        lines.Add(new TextLine(range, null));
    }

    /// <summary>
    /// Where a line is drawn, or null if it isn't. Chrome gives no boxes for a line that starts partway through an
    /// element (a line split by a highlighted word): then its first and last letters say where it is.
    /// </summary>
    private static PixelRect? Where(IUIAutomationTextRange line)
    {
        var rects = ToRects(line.GetBoundingRectangles());
        if (rects.Count == 0)
        {
            var first = line.Clone();
            first.MoveEndpointByRange(ENDPOINT_END, first, ENDPOINT_START);
            first.MoveEndpointByUnit(ENDPOINT_END, UNIT_CHARACTER, 1);
            var last = line.Clone();
            last.MoveEndpointByRange(ENDPOINT_START, last, ENDPOINT_END);
            last.MoveEndpointByUnit(ENDPOINT_START, UNIT_CHARACTER, -1);
            rects = [.. ToRects(first.GetBoundingRectangles()), .. ToRects(last.GetBoundingRectangles())];
        }

        return rects.Count > 0 ? rects.Aggregate((all, rect) => all.Union(rect)) : null;
    }

    /// <summary>
    /// The characters of every line drawn between two heights (a line's height around them, so the nearest line to a
    /// point in a gap is in), in the app's order; the nearest lines if none is. Each line is read once per snapshot.
    /// </summary>
    private List<CharBox> CharactersBetween(int top, int bottom)
    {
        var heights = _lines.Where(line => line.Area is not null).Select(line => line.Area!.Value.Height).Order().ToList();
        var margin = heights.Count > 0 ? heights[heights.Count / 2] : 0;
        var wanted = _lines.Where(line => line.Area is not { } area || (area.Bottom >= top - margin && area.Y <= bottom + margin)).ToList();
        if (!wanted.Any(line => line.Area is not null))
        {
            var distance = (TextLine line) => line.Area is { } area ? Math.Max(0, Math.Max(area.Y - bottom, top - area.Bottom)) : int.MaxValue;
            if (_lines.Where(line => line.Area is not null).MinBy(distance) is { } nearest)
            {
                var gap = distance(nearest);
                wanted = _lines.Where(line => line.Area is null || distance(line) <= gap + margin).ToList();
            }
        }

        var characters = new List<CharBox>();
        foreach (var line in _lines)
        {
            if (!wanted.Contains(line) || characters.Count >= MAX_VISIBLE_CHARACTERS)
            {
                continue;
            }

            line.Characters ??= ReadRanges([line.Range]);
            characters.AddRange(line.Characters);
        }

        return characters;
    }

    /// <summary>True if little text lies between the end of one stretch and the start of a later one.</summary>
    private static bool IsShortGap(IUIAutomationTextRange before, IUIAutomationTextRange after)
    {
        var gap = before.Clone();
        gap.MoveEndpointByRange(ENDPOINT_START, before, ENDPOINT_END);
        gap.MoveEndpointByRange(ENDPOINT_END, after, ENDPOINT_START);
        return (gap.GetText(MAX_JOINED_GAP_CHARACTERS + 1)?.Length ?? 0) <= MAX_JOINED_GAP_CHARACTERS;
    }

    /// <summary>
    /// A visible stretch of text widened to whole lines. Some apps (WPF) work out what's visible from the window's
    /// top-left and bottom-right corners, which on a right-to-left line are its end and its start: the first line would
    /// start at its last word, and the last line stop after its first.
    /// </summary>
    private static IUIAutomationTextRange WholeLines(IUIAutomationTextRange range)
    {
        try
        {
            var first = range.Clone();
            first.MoveEndpointByRange(ENDPOINT_END, first, ENDPOINT_START);
            first.ExpandToEnclosingUnit(UNIT_LINE);
            if (first.CompareEndpoints(ENDPOINT_START, range, ENDPOINT_START) < 0)
            {
                range.MoveEndpointByRange(ENDPOINT_START, first, ENDPOINT_START);
            }

            var last = range.Clone();
            last.MoveEndpointByRange(ENDPOINT_START, last, ENDPOINT_END);
            last.ExpandToEnclosingUnit(UNIT_LINE);
            if (last.CompareEndpoints(ENDPOINT_END, range, ENDPOINT_END) > 0)
            {
                range.MoveEndpointByRange(ENDPOINT_END, last, ENDPOINT_END);
            }
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidOperationException)
        {
            // The app can't say where its lines are: the stretch as it gave it.
            Trace.TraceWarning($"Widening visible text to whole lines failed: {ex.Message}");
        }

        return range;
    }

    /// <summary>Every character of some stretches of the app's text, in its order, with its box.</summary>
    private static List<CharBox> ReadRanges(List<IUIAutomationTextRange> ranges)
    {
        var characters = new List<CharBox>();
        foreach (var range in ranges)
        {
            var first = characters.Count;
            var character = range.Clone();
            character.MoveEndpointByRange(ENDPOINT_END, character, ENDPOINT_START);
            while (characters.Count < MAX_VISIBLE_CHARACTERS
                && character.MoveEndpointByUnit(ENDPOINT_END, UNIT_CHARACTER, 1) != 0
                && character.CompareEndpoints(ENDPOINT_END, range, ENDPOINT_END) <= 0)
            {
                var text = character.GetText(MAX_TEXT_LENGTH);
                if (!text.Contains(EMBEDDED_OBJECT))
                {
                    // Pictures and other objects stand in the text as a placeholder: not text, never copied.
                    // Chrome and Edge give the first letter of a piece of a mixed-direction line a 1-pixel box where
                    // the piece before it ends, then its real box: the widest is the letter.
                    var boxes = ToRects(character.GetBoundingRectangles());
                    characters.Add(new CharBox(text, boxes.Count > 0 ? boxes.MaxBy(box => box.Width) : null, character.Clone()));
                }

                character.MoveEndpointByRange(ENDPOINT_START, character, ENDPOINT_END);
            }

            InTextOrder(characters, first, range.GetText(MAX_TEXT_LENGTH));
            PlaceUnboxedLetters(characters, first);
        }

        return characters;
    }

    /// <summary>
    /// Chrome, stepping a letter at a time through an element of a right-to-left line, can give its letters out of order
    /// ("@Sara" as "Sara@"): when the letters read are the stretch's own text rearranged, they're put back in its order.
    /// </summary>
    private static void InTextOrder(List<CharBox> characters, int first, string whole)
    {
        var read = characters.GetRange(first, characters.Count - first);
        var text = whole.Replace(EMBEDDED_OBJECT.ToString(), string.Empty, StringComparison.Ordinal);
        if (string.Concat(read.Select(character => character.Text)) is var got && (got == text || got.Length != text.Length))
        {
            return;
        }

        var ordered = new List<CharBox>(read.Count);
        var used = new bool[read.Count];
        var at = 0;
        while (at < text.Length)
        {
            var next = Enumerable.Range(0, read.Count).FirstOrDefault(i => !used[i] && read[i].Text.Length > 0
                && string.CompareOrdinal(text, at, read[i].Text, 0, read[i].Text.Length) == 0, -1);
            if (next < 0)
            {
                return; // Not the same letters: left as read.
            }

            used[next] = true;
            ordered.Add(read[next]);
            at += read[next].Text.Length;
        }

        characters.RemoveRange(first, read.Count);
        characters.AddRange(ordered);
    }

    /// <summary>
    /// Chrome gives the first letter of a link or of bold text no box ("Visit the docs" lost its "t"): such a letter is
    /// put in the gap between the letters either side of it.
    /// </summary>
    private static void PlaceUnboxedLetters(List<CharBox> characters, int first)
    {
        for (var i = first; i < characters.Count; i++)
        {
            if (characters[i].Box is not null || string.IsNullOrWhiteSpace(characters[i].Text))
            {
                continue;
            }

            var end = i;
            while (end + 1 < characters.Count && characters[end + 1].Box is null && !string.IsNullOrWhiteSpace(characters[end + 1].Text))
            {
                end++;
            }

            var before = i > first ? characters[i - 1].Box : null;
            var after = end + 1 < characters.Count ? characters[end + 1].Box : null;
            var letters = string.Concat(characters.Skip(i).Take(end - i + 1).Select(character => character.Text));
            var gap = ScreenTextLayout.GapBoxes(before, after, end - i + 1, RtlText.CountsAsRtl(letters));
            for (var k = i; k <= end; k++)
            {
                characters[k] = characters[k] with { Box = gap[k - i] };
            }

            i = end;
        }
    }

    private static (ScreenTextSelection? Selection, int First, int Last) Select(List<CharBox> characters, PixelPoint a, PixelPoint b, bool wholeRow, bool everything) =>
        ScreenTextLayout.Select([.. characters.Select(character => character.Text)], [.. characters.Select(character => character.Box)], a, b, wholeRow, everything,
            (boxes, rowOf, first, last) => Directions(characters, boxes, rowOf, first, last));

    private ScreenTextSelection? Pick(PixelPoint from, PixelPoint to, bool wholeRow)
    {
        _lastSpan = null;
        if (_lines.Count == 0)
        {
            return _element;
        }

        _characters = CharactersBetween(Math.Min(from.Y, to.Y), Math.Max(from.Y, to.Y));
        if (_characters.Count == 0)
        {
            return null;
        }

        var (selection, firstSelected, lastSelected) = Select(_characters, from, to, wholeRow, everything: false);
        if (selection is not null)
        {
            // The stretch of the app's text the selection covers, for checking against the app's own copy.
            var span = _characters[firstSelected].Range.Clone();
            span.MoveEndpointByRange(ENDPOINT_END, _characters[lastSelected].Range, ENDPOINT_END);
            _lastSpan = span;
        }

        return selection;
    }

    public Task ClearAppSelectionAsync() => RunAsync(() =>
    {
        if (_lastSpan is null)
        {
            return false;
        }

        try
        {
            // An empty selection where the text starts: no highlight left in the app.
            var empty = _lastSpan.Clone();
            empty.MoveEndpointByRange(ENDPOINT_END, empty, ENDPOINT_START);
            empty.Select();
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Trace.TraceWarning($"Clearing the app's selection failed: {ex.Message}");
            return false;
        }
    }, false);

    public Task<bool> CopyInAppAsync() => RunAsync(() =>
    {
        // Ctrl+C goes to the app in front: only when that's the app the text came from.
        if ((_lastSpan is null && !_appSelects) || GetWindowThreadProcessId(GetForegroundWindow(), out var foreground) == 0 || foreground != (uint)_processId
            || IgnoreList.IsIgnoredProcess((int)foreground))
        {
            return false;
        }

        if (_lastSpan is not null)
        {
            _lastSpan.Select();
        }

        Thread.Sleep(SELECT_SETTLE_MS);
        var ctrlHeld = (GetAsyncKeyState(VK_CONTROL) & KEY_PRESSED_BIT) != 0;
        var inputs = new List<Input>();
        if (!ctrlHeld)
        {
            inputs.Add(KeyInput(VK_CONTROL, keyUp: false));
        }

        inputs.Add(KeyInput(VK_C, keyUp: false));
        inputs.Add(KeyInput(VK_C, keyUp: true));
        if (!ctrlHeld)
        {
            inputs.Add(KeyInput(VK_CONTROL, keyUp: true));
        }

        return SendInput((uint)inputs.Count, [.. inputs], Marshal.SizeOf<Input>()) == inputs.Count;
    }, false);

    public void Dispose() => _gate.Dispose();

    /// <summary>
    /// Each character's direction (true for right to left) as the app gives it: its paragraph's. Asked once for a whole
    /// line, and only where a line holds paragraphs of both directions, character by character.
    /// </summary>
    private static Dictionary<int, bool> Directions(List<CharBox> characters, PixelRect?[] boxes, int[] rowOf, int first, int last)
    {
        var directions = new Dictionary<int, bool>();
        foreach (var row in Enumerable.Range(first, last - first + 1).Where(i => boxes[i] is not null && rowOf[i] >= 0).GroupBy(i => rowOf[i]))
        {
            var indexes = row.ToList();
            var line = characters[indexes[0]].Range.Clone();
            line.MoveEndpointByRange(ENDPOINT_END, characters[indexes[^1]].Range, ENDPOINT_END);
            if (Direction(line) is { } whole)
            {
                indexes.ForEach(i => directions[i] = whole);
                continue;
            }

            foreach (var i in indexes.Where(i => !string.IsNullOrWhiteSpace(characters[i].Text)))
            {
                if (Direction(characters[i].Range) is { } own)
                {
                    directions[i] = own;
                }
            }
        }

        return directions;
    }

    /// <summary>True for right to left, false for left to right, null where the app can't say or the text is mixed.</summary>
    private static bool? Direction(IUIAutomationTextRange range)
    {
        try
        {
            // A number, or a "mixed" or "not supported" object.
            return range.GetAttributeValue(TEXT_FLOW_DIRECTIONS_ATTRIBUTE_ID) is int flow ? (flow & FLOW_RIGHT_TO_LEFT) != 0 : null;
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidCastException)
        {
            Trace.TraceWarning($"Reading the text's direction failed: {ex.Message}");
            return null;
        }
    }


    private static List<PixelRect> ToRects(double[]? values)
    {
        var rects = new List<PixelRect>();
        for (var i = 0; values is not null && i + RECT_VALUES <= values.Length; i += RECT_VALUES)
        {
            var width = (int)Math.Round(values[i + 2]);
            var height = (int)Math.Round(values[i + 3]);
            if (width > 0 && height > 0)
            {
                rects.Add(new PixelRect((int)Math.Round(values[i]), (int)Math.Round(values[i + 1]), width, height));
            }
        }

        return rects;
    }

    private async Task<T> RunAsync<T>(Func<T> read, T failed)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(read).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The app went away, doesn't answer, or doesn't really support what it advertised.
            Trace.TraceWarning($"{DateTime.Now:HH:mm:ss.fff} Reading screen text failed: {ex}");
            return failed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record CharBox(string Text, PixelRect? Box, IUIAutomationTextRange Range);

    /// <summary>A line of the app's text and where it's drawn (null: the app can't say, so it's always read); its characters once read.</summary>
    private sealed class TextLine(IUIAutomationTextRange range, PixelRect? area)
    {
        public IUIAutomationTextRange Range { get; } = range;

        public PixelRect? Area { get; } = area;

        public List<CharBox>? Characters { get; set; }
    }

    private static Input KeyInput(ushort virtualKey, bool keyUp) => new()
    {
        Type = INPUT_KEYBOARD,
        Union = new InputUnion
        {
            Keyboard = new KeybdInput
            {
                WVk = virtualKey,
                WScan = (ushort)MapVirtualKey(virtualKey, MAP_VK_TO_VSC),
                DwFlags = keyUp ? KEY_EVENT_F_KEY_UP : 0,
                DwExtraInfo = OwnInput.MARKER,
            },
        },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeybdInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(WindowPoint point);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WindowPoint(int X, int Y);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
}
