using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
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
    private const int MERGE_GAP_PX = 3;
    private const double TALL_BOX_FACTOR = 1.6;

    /// <summary>A gap this many line heights wide between text on one line splits it into separate columns.</summary>
    private const double COLUMN_GAP_FACTOR = 2.5;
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
            return above;
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or InvalidOperationException)
        {
            Trace.TraceWarning($"Finding the lines around the pointer failed: {ex.Message}");
            return null;
        }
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
        }

        return characters;
    }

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

    /// <summary>The line on screen whose middle is nearest the box's, if close enough; otherwise a new line.</summary>
    private static int JoinRow(List<(int Top, int Bottom)> rows, PixelRect box, double lineHeight)
    {
        var middle = box.Y + (box.Height / 2.0);
        var row = -1;
        var nearest = lineHeight / 2.0;
        for (var candidate = 0; candidate < rows.Count; candidate++)
        {
            var distance = Math.Abs(middle - ((rows[candidate].Top + rows[candidate].Bottom) / 2.0));
            if (distance < nearest)
            {
                row = candidate;
                nearest = distance;
            }
        }

        if (row >= 0)
        {
            return row;
        }

        rows.Add((box.Y, box.Bottom));
        return rows.Count - 1;
    }

    /// <summary>
    /// Picks the characters drawn inside the area dragged over, read left to right as rows on screen: on one row, those
    /// between the two points; across rows, from the upper point to the row's end, whole rows, then up to the lower
    /// point. Rows come from where the characters are drawn, not from the app. The text keeps the app's own order (so
    /// right-to-left text reads right, see <see cref="ScreenTextOrder"/>) and its own spaces and line breaks. With <paramref name="everything"/>, every
    /// character drawn is taken (the app's own selection, broken into the lines on screen).
    /// </summary>
    private static (ScreenTextSelection? Selection, int First, int Last) Select(List<CharBox> characters, PixelPoint a, PixelPoint b, bool wholeRow, bool everything)
    {
        // Lines on screen: each character joins the line whose middle is nearest its own, if close enough. Line-sized
        // boxes go first; a box much taller than a line (some apps give a wrapped space, or a letter, a box over both
        // lines) then counts as having no box when it covers two lines or more, and otherwise (a heading in a large font)
        // forms or joins a line like any other.
        var heights = characters.Where(character => character.Box is not null).Select(character => character.Box!.Value.Height).Order().ToList();
        var lineHeight = heights.Count > 0 ? heights[heights.Count / 2] : 0;
        var boxes = characters.Select(character => character.Box).ToArray();
        var rows = new List<(int Top, int Bottom)>();
        var rowOf = Enumerable.Repeat(-1, characters.Count).ToArray();
        for (var i = 0; i < characters.Count; i++)
        {
            if (boxes[i] is { } box && box.Height <= lineHeight * TALL_BOX_FACTOR)
            {
                rowOf[i] = JoinRow(rows, box, lineHeight);
            }
        }

        var normalRows = rows.Select(row => (row.Top + row.Bottom) / 2.0).ToList();
        for (var i = 0; i < characters.Count; i++)
        {
            if (boxes[i] is not { } box || box.Height <= lineHeight * TALL_BOX_FACTOR)
            {
                continue;
            }

            if (normalRows.Count(middle => middle >= box.Y && middle <= box.Bottom) >= 2)
            {
                boxes[i] = null;
            }
            else
            {
                rowOf[i] = JoinRow(rows, box, lineHeight);
            }
        }

        if (rows.Count == 0)
        {
            return (null, 0, 0);
        }

        var rowA = RowAt(rows, a.Y);
        var rowB = RowAt(rows, b.Y);
        var (upper, upperRow, lower, lowerRow) = rows[rowA].Top <= rows[rowB].Top ? (a, rowA, b, rowB) : (b, rowB, a, rowA);
        var top = rows[upperRow].Top;
        var bottom = rows[lowerRow].Top;

        var inColumn = everything ? [.. boxes.Select(box => box is not null)] : Column(boxes, rowOf, rows, (upper, upperRow), (lower, lowerRow), lineHeight);
        var selected = new bool[characters.Count];
        for (var i = 0; i < characters.Count; i++)
        {
            if (everything)
            {
                selected[i] = boxes[i] is not null && rowOf[i] >= 0;
                continue;
            }

            if (boxes[i] is not { } box || !inColumn[i] || rows[rowOf[i]].Top < top || rows[rowOf[i]].Top > bottom)
            {
                continue;
            }

            var x = box.X + (box.Width / 2.0);
            selected[i] = wholeRow ? rowOf[i] == rowA
                : upperRow == lowerRow ? x >= Math.Min(upper.X, lower.X) && x <= Math.Max(upper.X, lower.X)
                : rowOf[i] == upperRow ? x >= upper.X
                : rowOf[i] == lowerRow ? x <= lower.X
                : true;
        }

        var first = Array.IndexOf(selected, true);
        if (first < 0)
        {
            return (null, 0, 0);
        }

        var lastSelected = Array.LastIndexOf(selected, true);
        var text = new StringBuilder();
        var boxesByRow = new Dictionary<int, List<PixelRect>>();
        var previousRow = -1;
        var texts = characters.Select(character => character.Text).ToList();

        // The lines dragged over, whole, put in reading order before cutting to the selection: where an app's order isn't
        // the reading order, what lies between the first and last character selected differs between the two.
        var selectedRows = Enumerable.Range(first, lastSelected - first + 1).Where(i => selected[i]).Select(i => rowOf[i]).ToHashSet();
        var lineIndexes = Enumerable.Range(0, characters.Count).Where(i => rowOf[i] >= 0 && selectedRows.Contains(rowOf[i])).ToList();
        var (lineFirst, lineLast) = (Math.Min(first, lineIndexes.Min()), Math.Max(lastSelected, lineIndexes.Max()));
        var directions = Directions(characters, boxes, rowOf, lineFirst, lineLast);
        var reading = ScreenTextOrder.ReadingOrder(texts, boxes, rowOf, lineFirst, lineLast, lineHeight, directions);
        var from = reading.FindIndex(i => selected[i]);
        var to = reading.FindLastIndex(i => selected[i]);
        var previousIndex = -1;
        foreach (var i in reading.Skip(from).Take(to - from + 1))
        {
            var character = characters[i].Text;

            // Two spaces brought together by putting the line in reading order (not side by side in the app) are one.
            var joinedSpace = character == " " && text.Length > 0 && text[^1] == ' ' && previousIndex != i - 1;
            previousIndex = i;
            if (joinedSpace)
            {
                continue;
            }

            if (!selected[i])
            {
                // Spaces and line breaks between selected text are kept; skipped-over words are not.
                var isBreak = character.Contains('\n') || character.Contains('\r');
                if ((boxes[i] is null || string.IsNullOrWhiteSpace(character))
                    && (isBreak || text.Length == 0 || !char.IsWhiteSpace(text[^1])))
                {
                    text.Append(character);
                }

                continue;
            }

            if (previousRow >= 0 && rowOf[i] != previousRow)
            {
                // Every line on screen is a line in the copy: where the app only had a space (a wrapped line), break it.
                var trailing = text.Length;
                while (trailing > 0 && char.IsWhiteSpace(text[trailing - 1]))
                {
                    trailing--;
                }

                if (text.ToString(trailing, text.Length - trailing).IndexOfAny(['\r', '\n']) < 0)
                {
                    text.Length = trailing;
                    text.Append('\n');
                }
            }

            text.Append(character);
            previousRow = rowOf[i];
            if (!boxesByRow.TryGetValue(rowOf[i], out var rowBoxes))
            {
                boxesByRow[rowOf[i]] = rowBoxes = [];
            }

            rowBoxes.Add(boxes[i]!.Value);
        }

        var result = text.ToString().Trim();
        return (result.Length == 0 ? null : new ScreenTextSelection(result, [.. boxesByRow.Values.SelectMany(MergeRuns)]), first, lastSelected);
    }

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

    /// <summary>
    /// The characters in the column of text the selection starts and ends in. A line on screen splits into pieces where a
    /// wide gap separates its text (a side panel beside an article); the pieces under the two ends are in, and so is every
    /// piece on the lines between that lines up with those, so text beside the column is left out.
    /// </summary>
    private static bool[] Column(PixelRect?[] boxes, int[] rowOf, List<(int Top, int Bottom)> rows, (PixelPoint Point, int Row) start, (PixelPoint Point, int Row) end, double lineHeight)
    {
        var gap = lineHeight * COLUMN_GAP_FACTOR;
        var pieceOf = new int[boxes.Length];
        var pieces = new List<(int Row, int Left, int Right)>();
        foreach (var row in Enumerable.Range(0, boxes.Length).Where(i => boxes[i] is not null && rowOf[i] >= 0).GroupBy(i => rowOf[i]))
        {
            var piece = -1;
            var right = int.MinValue;
            foreach (var i in row.OrderBy(i => boxes[i]!.Value.X))
            {
                var box = boxes[i]!.Value;
                if (piece < 0 || box.X - right > gap)
                {
                    pieces.Add((row.Key, box.X, box.Right));
                    piece = pieces.Count - 1;
                }

                pieces[piece] = (row.Key, Math.Min(pieces[piece].Left, box.X), Math.Max(pieces[piece].Right, box.Right));
                right = Math.Max(right, box.Right);
                pieceOf[i] = piece;
            }
        }

        var inPiece = new bool[pieces.Count];
        var left = int.MaxValue;
        var rightEdge = int.MinValue;
        foreach (var (point, row) in new[] { start, end })
        {
            var nearest = Enumerable.Range(0, pieces.Count).Where(p => pieces[p].Row == row)
                .MinBy(p => point.X < pieces[p].Left ? pieces[p].Left - point.X : Math.Max(0, point.X - pieces[p].Right));
            inPiece[nearest] = true;
            left = Math.Min(left, pieces[nearest].Left);
            rightEdge = Math.Max(rightEdge, pieces[nearest].Right);
        }

        // Pieces on the lines between that line up with the column widen it, so a column whose ends sit on short lines
        // still takes in full ones.
        var (top, bottom) = (Math.Min(rows[start.Row].Top, rows[end.Row].Top), Math.Max(rows[start.Row].Top, rows[end.Row].Top));
        for (var grew = true; grew;)
        {
            grew = false;
            for (var p = 0; p < pieces.Count; p++)
            {
                var rowTop = rows[pieces[p].Row].Top;
                if (!inPiece[p] && rowTop >= top && rowTop <= bottom && pieces[p].Left < rightEdge && pieces[p].Right > left)
                {
                    inPiece[p] = grew = true;
                    left = Math.Min(left, pieces[p].Left);
                    rightEdge = Math.Max(rightEdge, pieces[p].Right);
                }
            }
        }

        return [.. Enumerable.Range(0, boxes.Length).Select(i => boxes[i] is not null && rowOf[i] >= 0 && inPiece[pieceOf[i]])];
    }

    /// <summary>The row drawn at height <paramref name="y"/>, or the nearest one.</summary>
    private static int RowAt(List<(int Top, int Bottom)> rows, int y)
    {
        var best = 0;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < rows.Count; i++)
        {
            var distance = y < rows[i].Top ? rows[i].Top - y : y >= rows[i].Bottom ? y - rows[i].Bottom + 1 : 0;
            if (distance < bestDistance)
            {
                best = i;
                bestDistance = distance;
            }
        }

        return best;
    }

    private static IEnumerable<PixelRect> MergeRuns(List<PixelRect> boxes)
    {
        PixelRect? run = null;
        foreach (var box in boxes.OrderBy(box => box.X))
        {
            if (run is { } current && box.X <= current.Right + MERGE_GAP_PX)
            {
                run = current.Union(box);
                continue;
            }

            if (run is { } done)
            {
                yield return done;
            }

            run = box;
        }

        if (run is { } lastRun)
        {
            yield return lastRun;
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
