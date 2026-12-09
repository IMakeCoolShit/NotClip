using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia;
using NotClip.Core;
using Tmds.DBus.Protocol;

namespace NotClip.Platform;

/// <summary>
/// Reads text from other apps through AT-SPI, the Linux accessibility interface screen readers use (GTK, Qt, Chrome,
/// Firefox and Electron apps all answer it): the app hands over its real characters and where each one is drawn. The
/// app under the pointer is found from its window on the X11 desktop. Questions go over D-Bus, many at once, so a read
/// takes about as long as the app's slowest answer rather than the sum of them all.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class AtspiScreenTextReader : IScreenTextReader
{
    private const string LIB_X11 = "libX11.so.6";
    private const string A11Y_BUS_NAME = "org.a11y.Bus";
    private const string A11Y_BUS_PATH = "/org/a11y/bus";
    private const string A11Y_STATUS_INTERFACE = "org.a11y.Status";
    private const string IS_ENABLED_PROPERTY = "IsEnabled";
    private const string PROPERTIES_INTERFACE = "org.freedesktop.DBus.Properties";
    private const string DBUS_NAME = "org.freedesktop.DBus";
    private const string DBUS_PATH = "/org/freedesktop/DBus";
    private const string REGISTRY_NAME = "org.a11y.atspi.Registry";
    private const string ROOT_PATH = "/org/a11y/atspi/accessible/root";
    private const string NULL_PATH = "/org/a11y/atspi/null";
    private const string ACCESSIBLE = "org.a11y.atspi.Accessible";
    private const string COMPONENT = "org.a11y.atspi.Component";
    private const string TEXT = "org.a11y.atspi.Text";
    private const string HYPERTEXT = "org.a11y.atspi.Hypertext";
    private const string HYPERLINK = "org.a11y.atspi.Hyperlink";
    private const uint SCREEN_COORDINATES = 0;
    private const int STATE_ACTIVE = 1;
    private const int STATE_SHOWING = 25;
    private const uint ROLE_PASSWORD_TEXT = 40;
    private const int MAX_DEPTH = 64;
    private const int WAKE_WAIT_MS = 1500;
    private const int WAKE_POLL_MS = 100;
    private const int MAX_WOKEN = 512;
    private const int MAX_CHILDREN = 1000;
    private const int MAX_BLOCK_LENGTH = 20_000;
    private const int VISIBLE_MARGIN_CHARACTERS = 400;
    private const int CHUNK_CHARACTERS = 96;
    private const int MAX_CHARACTERS = 8000;
    private const int TEXT_PEEK_LENGTH = 256;
    private const string EMBEDDED_OBJECT = "￼";
    private static readonly TimeSpan _callTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _readBudget = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan _snapshotLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _appsLifetime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _wakeSettle = TimeSpan.FromSeconds(3);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly Lock _displayLock = new();
    private readonly ConcurrentDictionary<Node, byte> _woken = new();
    private readonly ConcurrentDictionary<string, int> _processOf = new(StringComparer.Ordinal);
    private nint _display;
    private Connection? _bus;
    private bool _connectFailed;
    private List<Node> _apps = [];
    private DateTime _appsReadAt;
    private int _preloading;

    // The snapshot of what's on screen, from Load: one read at a time (under _gate).
    private List<Segment> _segments = [];
    private Node? _scope;
    private DateTime _readAt;
    private DateTime _wokeAt = DateTime.MinValue;
    private bool _reread;
    private PixelPoint _start;

    /// <summary>Writes a call's arguments (by reference: the writer is a struct, and a copy's writes would be lost).</summary>
    private delegate void WriteBody(ref MessageWriter writer);

    private readonly record struct Node(string Name, string Path)
    {
        public bool IsNull => Name.Length == 0 || Path.Length == 0 || Path == NULL_PATH;
    }

    private sealed record Character(string Text, PixelRect? Box);

    /// <summary>A stretch of one object's text (never an embedded object), where it's drawn, and its characters once read.</summary>
    private sealed class Segment(Node owner, int start, string[] letters, PixelRect? area)
    {
        public Node Owner { get; } = owner;

        public int Start { get; } = start;

        public string[] Letters { get; } = letters;

        public PixelRect? Area { get; } = area;

        public List<Character>? Characters { get; set; }
    }

    public async Task<ScreenTextPlace> PrepareAsync(PixelPoint point)
    {
        bool shared;
        try
        {
            shared = await HasTextAtAsync(point).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsAppFailure(ex))
        {
            Trace.TraceWarning($"Checking for screen text failed: {ex.Message}");
            return new ScreenTextPlace(TextShared: false, AppSelects: true);
        }

        if (shared && Interlocked.Exchange(ref _preloading, 1) == 0)
        {
            _ = RunAsync(() => LoadAsync(point), false).ContinueWith(_ => Volatile.Write(ref _preloading, 0), TaskScheduler.Default);
        }

        // NotClip always selects here: "the app selects" only marks a place with no text to read.
        return new ScreenTextPlace(shared, AppSelects: !shared);
    }

    public Task<ScreenTextSelection?> AppSelectionAsync(PixelPoint point) => Task.FromResult<ScreenTextSelection?>(null);

    public Task<bool> BeginAsync(PixelPoint start) => RunAsync(() =>
    {
        _start = start;
        _reread = false;
        return LoadAsync(start);
    }, false);

    public Task<ScreenTextSelection?> LineAsync() => RunAsync(() => PickFreshAsync(_start, _start, wholeRow: true), null);

    public Task<ScreenTextSelection?> SelectAsync(PixelPoint end) => RunAsync(() => PickFreshAsync(_start, end, wholeRow: false), null);

    /// <summary>
    /// What's selected; where the kept read of the screen gives nothing (taken as an app was still bringing out its page,
    /// just after it was woken), the screen is read again, once a drag.
    /// </summary>
    private async Task<ScreenTextSelection?> PickFreshAsync(PixelPoint from, PixelPoint to, bool wholeRow)
    {
        // Read while the page was still being laid out after its app was woken, where its words are drawn may be
        // wrong: it's read again before anything is picked from it.
        if (IsUnsettled && !_reread)
        {
            _reread = true;
            _readAt = DateTime.MinValue;
            await LoadAsync(from).ConfigureAwait(false);
        }

        if (await PickAsync(from, to, wholeRow).ConfigureAwait(false) is { } selection)
        {
            return selection;
        }

        if (_reread)
        {
            return null;
        }

        _reread = true;
        _readAt = DateTime.MinValue;
        return await LoadAsync(from).ConfigureAwait(false) ? await PickAsync(from, to, wholeRow).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// The app's own copy isn't asked for here: AT-SPI apps give their text in reading order, so NotClip's is the copy.
    /// </summary>
    public Task<bool> CopyInAppAsync() => Task.FromResult(false);

    public Task ClearAppSelectionAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _bus?.Dispose();
        lock (_displayLock)
        {
            if (_display != 0)
            {
                _ = XCloseDisplay(_display);
                _display = 0;
            }
        }

        _gate.Dispose();
        _connectGate.Dispose();
    }

    /// <summary>True if the app under the point shares some text there (a peek, not a read).</summary>
    private async Task<bool> HasTextAtAsync(PixelPoint point)
    {
        var chain = await ChainAtAsync(point).ConfigureAwait(false);
        if (chain is null)
        {
            return false;
        }

        for (var i = chain.Count - 1; i >= 0; i--)
        {
            if (!(await InterfacesAsync(chain[i]).ConfigureAwait(false)).Contains(TEXT))
            {
                continue;
            }

            if (await RoleAsync(chain[i]).ConfigureAwait(false) == ROLE_PASSWORD_TEXT)
            {
                return false;
            }

            var peek = await TextAsync(chain[i], 0, TEXT_PEEK_LENGTH).ConfigureAwait(false);
            if (peek.Replace(EMBEDDED_OBJECT, string.Empty, StringComparison.Ordinal).Any(letter => !char.IsWhiteSpace(letter)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Finds the text under <paramref name="point"/> and the text around it that's on screen, in the app's order, split
    /// into short stretches with where each is drawn; the characters themselves are read once a drag reaches them. Kept
    /// for a few seconds, so a drag soon after needs no more questions to the app.
    /// </summary>
    private async Task<bool> LoadAsync(PixelPoint point)
    {
        var chain = await ChainAtAsync(point).ConfigureAwait(false);
        if (chain is null)
        {
            _segments = [];
            _scope = null;
            return false;
        }

        var scope = await ScopeAsync(chain).ConfigureAwait(false);
        if (scope is null)
        {
            _segments = [];
            _scope = null;
            return false;
        }

        if (_scope == scope && _segments.Count > 0 && DateTime.UtcNow - _readAt < _snapshotLifetime && !IsUnsettled)
        {
            return true;
        }

        var shown = await ExtentsAsync(chain[0]).ConfigureAwait(false) ?? new PixelRect(point.X - 2000, point.Y - 2000, 4000, 4000);
        var watch = Stopwatch.StartNew();
        _segments = await VisitAsync(scope.Value, shown, watch, 0, isScope: true).ConfigureAwait(false);
        _scope = scope;
        _readAt = DateTime.UtcNow;
        Trace.TraceInformation($"{DateTime.Now:HH:mm:ss.fff} Screen text: {_segments.Count} stretches found in {watch.ElapsedMilliseconds} ms.");
        return _segments.Count > 0;
    }

    /// <summary>
    /// Where to look for the text around the pointer: the outermost object holding the text there (a web page, whose
    /// paragraphs sit inside it); where only the object under the pointer has text (a label in a window), or none does
    /// (a margin beside the text), the window.
    /// </summary>
    private async Task<Node?> ScopeAsync(List<Node> chain)
    {
        var withText = new List<int>();
        for (var i = 0; i < chain.Count; i++)
        {
            if ((await InterfacesAsync(chain[i]).ConfigureAwait(false)).Contains(TEXT))
            {
                withText.Add(i);
            }
        }

        if (withText.Count == 0)
        {
            return chain[0]; // Beside the text (a margin): the window's text, so the nearest line is found.
        }

        if (await RoleAsync(chain[withText[^1]]).ConfigureAwait(false) == ROLE_PASSWORD_TEXT)
        {
            return null;
        }

        return withText.Count > 1 ? chain[withText[0]] : chain[0];
    }

    /// <summary>
    /// The objects from the app's window down to the one under the point, or null where nothing shares anything (no app
    /// there, NotClip itself, an app on the ignore list).
    /// </summary>
    private async Task<List<Node>?> ChainAtAsync(PixelPoint point)
    {
        var processId = ProcessAt(point);
        if (processId == 0 || processId == Environment.ProcessId || X11Windows.IsIgnoredProcess(processId) || !await ConnectAsync().ConfigureAwait(false))
        {
            return null;
        }

        var frame = await FrameAtAsync(processId, point).ConfigureAwait(false);
        if (frame is null)
        {
            return null;
        }

        // Woken just now, the app shares its page a moment later: it's waited for, so the first drag copies too.
        var chain = await DescendAsync(frame.Value, point).ConfigureAwait(false);
        if (await WakeAsync(frame.Value).ConfigureAwait(false))
        {
            var waited = Stopwatch.StartNew();
            while (!await AnyTextAsync(chain).ConfigureAwait(false) && waited.ElapsedMilliseconds < WAKE_WAIT_MS)
            {
                await Task.Delay(WAKE_POLL_MS).ConfigureAwait(false);
                chain = await DescendAsync(frame.Value, point).ConfigureAwait(false);
            }
        }

        return chain;
    }

    private async Task<bool> AnyTextAsync(List<Node> chain) =>
        (await Task.WhenAll(chain.Skip(1).Select(InterfacesAsync)).ConfigureAwait(false)).Any(interfaces => interfaces.Contains(TEXT));

    /// <summary>True while the kept read was taken soon after an app was woken, before its page settled.</summary>
    private bool IsUnsettled => _readAt - _wokeAt < _wakeSettle;

    /// <summary>The objects from the window down to the one under the point.</summary>
    private async Task<List<Node>> DescendAsync(Node frame, PixelPoint point)
    {
        var chain = new List<Node> { frame };
        var current = frame;
        for (var depth = 0; depth < MAX_DEPTH; depth++)
        {
            var child = await CallAsync(current, COMPONENT, "GetAccessibleAtPoint", "iiu", (ref MessageWriter writer) =>
            {
                writer.WriteInt32(point.X);
                writer.WriteInt32(point.Y);
                writer.WriteUInt32(SCREEN_COORDINATES);
            }, ReadNode).ConfigureAwait(false);
            if (child.IsNull || child == current || chain.Contains(child))
            {
                break;
            }

            chain.Add(child);
            current = child;
        }

        return chain;
    }

    /// <summary>
    /// Chrome and the apps built on it (Discord, Teams, VS Code) share a page's text only once they see a screen reader
    /// at work, which they tell by its asking for an object's relations and attributes: asked once per window. Its text
    /// follows a moment later. True if it was asked just now.
    /// </summary>
    private async Task<bool> WakeAsync(Node frame)
    {
        if (!_woken.TryAdd(frame, 0))
        {
            return false;
        }

        if (_woken.Count > MAX_WOKEN)
        {
            _woken.Clear();
            _woken.TryAdd(frame, 0);
        }

        _wokeAt = DateTime.UtcNow;
        await Task.WhenAll(
            QuietlyAsync(CallAsync(frame, ACCESSIBLE, "GetRelationSet", null, null, (_, _) => true), false),
            QuietlyAsync(CallAsync(frame, ACCESSIBLE, "GetAttributes", null, null, (_, _) => true), false)).ConfigureAwait(false);
        return true;
    }

    /// <summary>The app's window at the point (the active one where several hold it), told by the process that owns it.</summary>
    private async Task<Node?> FrameAtAsync(int processId, PixelPoint point)
    {
        var apps = await AppsAsync().ConfigureAwait(false);
        var processes = await Task.WhenAll(apps.Select(ProcessOfAsync)).ConfigureAwait(false);
        var candidates = apps.Where((_, i) => processes[i] == processId).ToList();

        if (candidates.Count == 0)
        {
            return null; // The app doesn't share its text (or isn't known to AT-SPI yet).
        }

        var frames = (await Task.WhenAll(candidates.Select(ChildrenAsync)).ConfigureAwait(false)).SelectMany(children => children).ToList();
        var checks = await Task.WhenAll(frames.Select(async frame =>
        {
            var states = StatesAsync(frame);
            var contains = CallAsync(frame, COMPONENT, "Contains", "iiu", (ref MessageWriter writer) =>
            {
                writer.WriteInt32(point.X);
                writer.WriteInt32(point.Y);
                writer.WriteUInt32(SCREEN_COORDINATES);
            }, (message, _) => message.GetBodyReader().ReadBool());
            var state = await QuietlyAsync(states, 0UL).ConfigureAwait(false);
            return (Frame: frame, Showing: Has(state, STATE_SHOWING), Active: Has(state, STATE_ACTIVE), Holds: await QuietlyAsync(contains, false).ConfigureAwait(false));
        })).ConfigureAwait(false);
        var holding = checks.Where(check => check.Holds && check.Showing).ToList();
        return holding.Count == 0 ? null : holding.FirstOrDefault(check => check.Active, holding[0]).Frame;
    }

    /// <summary>
    /// The text in an object and everything inside it that's on screen, in the app's order. An object with text is read
    /// as a block (with what's embedded in it, a link in a paragraph, in its place); one without, through its children.
    /// Objects drawn off the window, hidden ones and password fields are left out.
    /// </summary>
    private async Task<List<Segment>> VisitAsync(Node node, PixelRect shown, Stopwatch watch, int depth, bool isScope = false)
    {
        if (depth > MAX_DEPTH || watch.Elapsed > _readBudget)
        {
            return [];
        }

        var interfacesTask = InterfacesAsync(node);
        var statesTask = StatesAsync(node);
        var extentsTask = ExtentsAsync(node);
        var roleTask = RoleAsync(node);
        var interfaces = await QuietlyAsync(interfacesTask, []).ConfigureAwait(false);
        var states = await QuietlyAsync(statesTask, 0UL).ConfigureAwait(false);
        var extents = await QuietlyAsync(extentsTask, null).ConfigureAwait(false);
        var role = await QuietlyAsync(roleTask, 0U).ConfigureAwait(false);
        if (role == ROLE_PASSWORD_TEXT || (!isScope && !Has(states, STATE_SHOWING)))
        {
            return [];
        }

        if (extents is { } area && area.Width > 0 && area.Height > 0 && !area.Intersects(shown))
        {
            return [];
        }

        if (interfaces.Contains(TEXT))
        {
            return await BlockAsync(node, interfaces, extents, shown, watch, depth).ConfigureAwait(false);
        }

        var children = await QuietlyAsync(ChildrenAsync(node), []).ConfigureAwait(false);
        var parts = await Task.WhenAll(children.Take(MAX_CHILDREN).Select(child => VisitAsync(child, shown, watch, depth + 1))).ConfigureAwait(false);
        return [.. parts.SelectMany(part => part)];
    }

    /// <summary>One object's text that's on screen (a long one only around what's shown), with its embedded objects in place.</summary>
    private async Task<List<Segment>> BlockAsync(Node node, string[] interfaces, PixelRect? extents, PixelRect shown, Stopwatch watch, int depth)
    {
        var count = await QuietlyAsync(CallAsync(node, PROPERTIES_INTERFACE, "Get", "ss", (ref MessageWriter writer) =>
        {
            writer.WriteString(TEXT);
            writer.WriteString("CharacterCount");
        }, (message, _) => message.GetBodyReader().ReadVariantValue().GetInt32()), 0).ConfigureAwait(false);
        if (count <= 0)
        {
            return [];
        }

        var (from, to) = (0, count);
        if (count > MAX_BLOCK_LENGTH && extents is { } area)
        {
            // A long document: only around the part that's shown (its first and last characters on screen).
            var visible = area.Intersect(shown);
            var first = await OffsetAtAsync(node, new PixelPoint(visible.X + 1, visible.Y + 1)).ConfigureAwait(false);
            var last = await OffsetAtAsync(node, new PixelPoint(visible.Right - 1, visible.Bottom - 1)).ConfigureAwait(false);
            from = Math.Max(0, Math.Min(first, last) - VISIBLE_MARGIN_CHARACTERS);
            to = Math.Min(count, Math.Max(Math.Max(first, last) + VISIBLE_MARGIN_CHARACTERS, from + MAX_BLOCK_LENGTH / 4));
        }

        var text = await TextAsync(node, from, to).ConfigureAwait(false);
        var letters = Letters(text);
        var hypertext = interfaces.Contains(HYPERTEXT);
        Node[]? children = null;
        var embeddedSeen = 0;
        var parts = new List<Task<List<Segment>>>();
        var runStart = 0;
        for (var i = 0; i <= letters.Length; i++)
        {
            if (i < letters.Length && letters[i] != EMBEDDED_OBJECT)
            {
                continue;
            }

            for (var chunk = runStart; chunk < i; chunk += CHUNK_CHARACTERS)
            {
                var end = Math.Min(i, chunk + CHUNK_CHARACTERS);
                parts.Add(ChunkAsync(node, from + chunk, letters[chunk..end]));
            }

            if (i < letters.Length)
            {
                var offset = from + i;
                if (!hypertext)
                {
                    children ??= await QuietlyAsync(ChildrenAsync(node), []).ConfigureAwait(false);
                }

                var index = embeddedSeen++;
                parts.Add(EmbeddedAsync(node, offset, hypertext ? null : children, index, shown, watch, depth));
            }

            runStart = i + 1;
        }

        var all = await Task.WhenAll(parts).ConfigureAwait(false);
        return [.. all.SelectMany(part => part)];
    }

    private async Task<List<Segment>> ChunkAsync(Node node, int start, string[] letters)
    {
        var area = await QuietlyAsync(CallAsync(node, TEXT, "GetRangeExtents", "iiu", (ref MessageWriter writer) =>
        {
            writer.WriteInt32(start);
            writer.WriteInt32(start + letters.Length);
            writer.WriteUInt32(SCREEN_COORDINATES);
        }, ReadRect), null).ConfigureAwait(false);
        return [new Segment(node, start, letters, area)];
    }

    /// <summary>The object embedded at an offset of a block's text (through its link, or else its children in order), read in its place.</summary>
    private async Task<List<Segment>> EmbeddedAsync(Node node, int offset, Node[]? children, int index, PixelRect shown, Stopwatch watch, int depth)
    {
        Node child;
        if (children is null)
        {
            var link = await QuietlyAsync(CallAsync(node, HYPERTEXT, "GetLinkIndex", "i", (ref MessageWriter writer) => writer.WriteInt32(offset), (message, _) => message.GetBodyReader().ReadInt32()), -1).ConfigureAwait(false);
            if (link < 0)
            {
                return [];
            }

            var hyperlink = await QuietlyAsync(CallAsync(node, HYPERTEXT, "GetLink", "i", (ref MessageWriter writer) => writer.WriteInt32(link), ReadNode), default).ConfigureAwait(false);
            if (hyperlink.IsNull)
            {
                return [];
            }

            child = await QuietlyAsync(CallAsync(hyperlink, HYPERLINK, "GetObject", "i", (ref MessageWriter writer) => writer.WriteInt32(0), ReadNode), default).ConfigureAwait(false);
        }
        else
        {
            child = index < children.Length ? children[index] : default;
        }

        return child.IsNull || child == node ? [] : await VisitAsync(child, shown, watch, depth + 1).ConfigureAwait(false);
    }

    /// <summary>
    /// The characters of every stretch drawn between two heights (a line's height around them), read once per
    /// snapshot, all at once; the nearest stretches if none is.
    /// </summary>
    private async Task<List<Character>> CharactersBetweenAsync(int top, int bottom)
    {
        var heights = _segments.Where(segment => segment.Area is not null).Select(segment => segment.Area!.Value.Height).Order().ToList();
        var margin = heights.Count > 0 ? Math.Min(heights[heights.Count / 2], 64) : 0;
        var wanted = _segments.Where(segment => segment.Area is { } area && area.Bottom >= top - margin && area.Y <= bottom + margin).ToList();
        if (wanted.Count == 0)
        {
            var distance = (Segment segment) => segment.Area is { } area ? Math.Max(0, Math.Max(area.Y - bottom, top - area.Bottom)) : int.MaxValue;
            if (_segments.Where(segment => segment.Area is not null).MinBy(distance) is { } nearest)
            {
                var gap = distance(nearest);
                wanted = _segments.Where(segment => segment.Area is not null && distance(segment) <= gap + margin).ToList();
            }
        }

        await Task.WhenAll(wanted.Where(segment => segment.Characters is null).Select(async segment => segment.Characters = await ReadCharactersAsync(segment).ConfigureAwait(false)))
            .ConfigureAwait(false);
        var characters = new List<Character>();
        foreach (var segment in _segments)
        {
            if (wanted.Contains(segment) && segment.Characters is { } read && characters.Count < MAX_CHARACTERS)
            {
                characters.AddRange(read);
            }
        }

        return characters;
    }

    private async Task<List<Character>> ReadCharactersAsync(Segment segment)
    {
        var boxes = await Task.WhenAll(segment.Letters.Select((_, i) => QuietlyAsync(CallAsync(segment.Owner, TEXT, "GetCharacterExtents", "iu", (ref MessageWriter writer) =>
        {
            writer.WriteInt32(segment.Start + i);
            writer.WriteUInt32(SCREEN_COORDINATES);
        }, ReadRect), null))).ConfigureAwait(false);
        return [.. segment.Letters.Select((letter, i) => new Character(letter, boxes[i]))];
    }

    private async Task<ScreenTextSelection?> PickAsync(PixelPoint from, PixelPoint to, bool wholeRow)
    {
        if (_segments.Count == 0)
        {
            return null;
        }

        var characters = await CharactersBetweenAsync(Math.Min(from.Y, to.Y), Math.Max(from.Y, to.Y)).ConfigureAwait(false);
        if (characters.Count == 0)
        {
            return null;
        }

        var texts = characters.Select(character => character.Text).ToList();
        return ScreenTextLayout.Select(texts, ScreenTextLayout.Unmirror(texts, [.. characters.Select(character => character.Box)]), from, to, wholeRow, everything: false,
            inReadingOrder: true).Selection;
    }

    /// <summary>A string split into what AT-SPI counts as characters (Unicode code points, not UTF-16 units).</summary>
    private static string[] Letters(string text) => [.. text.EnumerateRunes().Select(rune => rune.ToString())];

    /// <summary>
    /// Connects at once: Chrome and the apps built on it see whether accessibility is on only when they start, so it's
    /// said to be on as early as possible, before the apps opened after NotClip.
    /// </summary>
    public AtspiScreenTextReader() => _ = ConnectEarlyAsync();

    private async Task ConnectEarlyAsync()
    {
        try
        {
            await ConnectAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Screen text: connecting to the accessibility bus failed: {ex.Message}");
        }
    }

    private async Task<bool> ConnectAsync()
    {
        if (_bus is not null)
        {
            return true;
        }

        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_bus is not null || _connectFailed)
            {
                return _bus is not null;
            }

            if (Address.Session is not { Length: > 0 } sessionAddress)
            {
                _connectFailed = true;
                Trace.TraceWarning("Screen text: there's no D-Bus session, so other apps' text can't be read.");
                return false;
            }

            using var session = new Connection(sessionAddress);
            await session.ConnectAsync().ConfigureAwait(false);

            // Apps built on Chrome (and Qt) only share their text once accessibility is said to be on, as a screen reader does.
            await QuietlyAsync(EnableAccessibilityAsync(session), false).ConfigureAwait(false);
            var address = await session.CallMethodAsync(AddressCall(session), (message, _) => message.GetBodyReader().ReadString(), null).WaitAsync(_callTimeout).ConfigureAwait(false);
            var bus = new Connection(address);
            await bus.ConnectAsync().ConfigureAwait(false);
            _bus = bus;
            return true;
        }
        catch (Exception ex) when (IsAppFailure(ex))
        {
            _connectFailed = true;
            Trace.TraceWarning($"Screen text: the accessibility bus isn't there ({ex.Message}), so other apps' text can't be read. Install at-spi2-core to use it.");
            return false;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private static async Task<bool> EnableAccessibilityAsync(Connection session)
    {
        MessageBuffer call;
        using (var writer = session.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(A11Y_BUS_NAME, A11Y_BUS_PATH, PROPERTIES_INTERFACE, "Set", "ssv", MessageFlags.None);
            writer.WriteString(A11Y_STATUS_INTERFACE);
            writer.WriteString(IS_ENABLED_PROPERTY);
            writer.WriteVariantBool(true);
            call = writer.CreateMessage();
        }

        await session.CallMethodAsync(call).WaitAsync(_callTimeout).ConfigureAwait(false);
        return true;
    }

    private static MessageBuffer AddressCall(Connection session)
    {
        using var writer = session.GetMessageWriter();
        writer.WriteMethodCallHeader(A11Y_BUS_NAME, A11Y_BUS_PATH, A11Y_BUS_NAME, "GetAddress", null, MessageFlags.None);
        return writer.CreateMessage();
    }

    private async Task<List<Node>> AppsAsync()
    {
        if (DateTime.UtcNow - _appsReadAt < _appsLifetime)
        {
            return _apps;
        }

        _apps = [.. await ChildrenAsync(new Node(REGISTRY_NAME, ROOT_PATH)).ConfigureAwait(false)];
        _appsReadAt = DateTime.UtcNow;
        return _apps;
    }

    private async Task<int> ProcessOfAsync(Node app)
    {
        if (_processOf.TryGetValue(app.Name, out var known))
        {
            return known;
        }

        var processId = await QuietlyAsync(CallAsync(new Node(DBUS_NAME, DBUS_PATH), DBUS_NAME, "GetConnectionUnixProcessID", "s", (ref MessageWriter writer) => writer.WriteString(app.Name),
            (message, _) => (int)message.GetBodyReader().ReadUInt32()), 0).ConfigureAwait(false);
        _processOf[app.Name] = processId;
        return processId;
    }

    private int ProcessAt(PixelPoint point)
    {
        lock (_displayLock)
        {
            if (_display == 0)
            {
                _display = XOpenDisplay(0);
            }

            return _display == 0 ? 0 : X11Windows.ProcessAt(_display, point);
        }
    }

    private Task<Node[]> ChildrenAsync(Node node) => CallAsync(node, ACCESSIBLE, "GetChildren", null, null, ReadNodes);

    private Task<string[]> InterfacesAsync(Node node) => CallAsync(node, ACCESSIBLE, "GetInterfaces", null, null, (message, _) => message.GetBodyReader().ReadArrayOfString());

    private Task<uint> RoleAsync(Node node) => CallAsync(node, ACCESSIBLE, "GetRole", null, null, (message, _) => message.GetBodyReader().ReadUInt32());

    private Task<ulong> StatesAsync(Node node) => CallAsync(node, ACCESSIBLE, "GetState", null, null, (message, _) =>
    {
        var words = message.GetBodyReader().ReadArrayOfUInt32();
        return (words.Length > 0 ? words[0] : 0UL) | (words.Length > 1 ? (ulong)words[1] << 32 : 0UL);
    });

    private async Task<PixelRect?> ExtentsAsync(Node node) => await QuietlyAsync(CallAsync(node, COMPONENT, "GetExtents", "u", (ref MessageWriter writer) => writer.WriteUInt32(SCREEN_COORDINATES), ReadRect), null).ConfigureAwait(false);

    private Task<string> TextAsync(Node node, int start, int end) => CallAsync(node, TEXT, "GetText", "ii", (ref MessageWriter writer) =>
    {
        writer.WriteInt32(start);
        writer.WriteInt32(end);
    }, (message, _) => message.GetBodyReader().ReadString());

    private Task<int> OffsetAtAsync(Node node, PixelPoint point) => QuietlyAsync(CallAsync(node, TEXT, "GetOffsetAtPoint", "iiu", (ref MessageWriter writer) =>
    {
        writer.WriteInt32(point.X);
        writer.WriteInt32(point.Y);
        writer.WriteUInt32(SCREEN_COORDINATES);
    }, (message, _) => message.GetBodyReader().ReadInt32()), 0);

    private Task<T> CallAsync<T>(Node node, string interfaceName, string member, string? signature, WriteBody? write, MessageValueReader<T> read)
    {
        var bus = _bus ?? throw new InvalidOperationException("The accessibility bus isn't connected.");
        return bus.CallMethodAsync(Message(bus, node, interfaceName, member, signature, write), read, null).WaitAsync(_callTimeout);
    }

    /// <summary>A method call, its writer let go before it's sent (the writer's buffers are reused once it is).</summary>
    private static MessageBuffer Message(Connection bus, Node node, string interfaceName, string member, string? signature, WriteBody? write)
    {
        var writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(node.Name, node.Path, interfaceName, member, signature, MessageFlags.NoAutoStart);
            write?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static Node ReadNode(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        reader.AlignStruct();
        return new Node(reader.ReadString(), reader.ReadObjectPathAsString());
    }

    private static Node[] ReadNodes(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        var nodes = new List<Node>();
        var end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            nodes.Add(new Node(reader.ReadString(), reader.ReadObjectPathAsString()));
        }

        return [.. nodes];
    }

    private static PixelRect? ReadRect(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        reader.AlignStruct();
        var (x, y, width, height) = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        return width > 0 && height > 0 ? new PixelRect(x, y, width, height) : null;
    }

    private static bool Has(ulong states, int state) => (states & (1UL << state)) != 0;

    /// <summary>An answer, or <paramref name="failed"/> where the object went away or doesn't do what was asked.</summary>
    private static async Task<T> QuietlyAsync<T>(Task<T> call, T failed)
    {
        try
        {
            return await call.ConfigureAwait(false);
        }
        catch (Exception ex) when (IsAppFailure(ex))
        {
            return failed;
        }
    }

    private static bool IsAppFailure(Exception ex) =>
        ex is DBusException or TimeoutException or DisconnectedException or ConnectException or ProtocolException or InvalidOperationException or IOException or ObjectDisposedException;

    private async Task<T> RunAsync<T>(Func<Task<T>> read, T failed)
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

    [System.Runtime.InteropServices.DllImport(LIB_X11)]
    private static extern nint XOpenDisplay(nint displayName);

    [System.Runtime.InteropServices.DllImport(LIB_X11)]
    private static extern int XCloseDisplay(nint display);
}
