using Avalonia;

namespace NotClip.Core;

/// <summary>
/// Puts characters read off the screen into reading order. Most apps report a line's text in reading order, but
/// Chrome and Edge report a line that mixes right-to-left and left-to-right text piece by piece as it's drawn, left
/// to right: "موعد Design Review يوم" comes as "يوم", then "Design Review", then "موعد".
/// </summary>
internal static class ScreenTextOrder
{
    /// <summary>Boxes this close (in line heights) count as drawn next to each other, in one piece of a line.</summary>
    private const double ADJACENT_FACTOR = 0.35;
    private const int MIN_ADJACENT_PX = 2;

    /// <summary>A gap this wide (in line heights) between two pieces is a space.</summary>
    private const double SPACE_GAP_FACTOR = 0.15;

    /// <summary>
    /// The characters from <paramref name="first"/> to <paramref name="last"/> in reading order: the app's order, except
    /// on a mostly right-to-left line whose pieces the app gave from left to right, where the pieces are put right to
    /// left (the order a right-to-left line is read in), whatever order the app gave them in. Characters without a box
    /// stay with the piece before them.
    /// A character's direction is its paragraph's, as the app gives it (<paramref name="directions"/>, by character, true for
    /// right to left): a line holding two paragraphs side by side (an English label beside an Arabic line) is two pieces,
    /// each read its own way. Where the app doesn't say, a line counts as right to left if it has at least as many
    /// right-to-left letters as others.
    /// </summary>
    public static List<int> ReadingOrder(IReadOnlyList<string> texts, IReadOnlyList<PixelRect?> boxes, IReadOnlyList<int> rowOf, int first, int last, double lineHeight,
        IReadOnlyDictionary<int, bool>? directions = null)
    {
        var order = new List<int>(Math.Max(0, last - first + 1));
        var tolerance = Math.Max(MIN_ADJACENT_PX, lineHeight * ADJACENT_FACTOR);
        // Whether a line reads right to left depends on all of it, not on the part dragged over.
        var rtlRows = Enumerable.Range(0, texts.Count).Where(i => rowOf[i] >= 0).GroupBy(i => rowOf[i])
            .Where(row => RtlText.CountsAsRtl(string.Concat(row.Select(i => texts[i]))))
            .Select(row => row.Key).ToHashSet();
        var span = new List<int>();
        var spanRow = -1;
        bool? spanRtl = null;
        for (var i = first; i <= last; i++)
        {
            if (boxes[i] is not null && rowOf[i] >= 0)
            {
                bool? rtl = directions is not null && !string.IsNullOrWhiteSpace(texts[i]) && directions.TryGetValue(i, out var known) ? known : null;
                if (spanRow >= 0 && (rowOf[i] != spanRow || rtl is not null && spanRtl is not null && rtl != spanRtl))
                {
                    order.AddRange(OrderRow(texts, boxes, span, tolerance, lineHeight, spanRtl ?? rtlRows.Contains(spanRow)));
                    span.Clear();
                    spanRtl = null;
                }

                spanRow = rowOf[i];
                spanRtl ??= rtl;
            }

            span.Add(i);
        }

        order.AddRange(OrderRow(texts, boxes, span, tolerance, lineHeight, spanRtl ?? rtlRows.Contains(spanRow)));
        return order;
    }

    /// <summary>One line's characters: split into the pieces drawn side by side, and reversed if they came left to right.</summary>
    private static IEnumerable<int> OrderRow(IReadOnlyList<string> texts, IReadOnlyList<PixelRect?> boxes, List<int> span, double tolerance, double lineHeight, bool rightToLeft)
    {
        var pieces = new List<List<int>>();
        PixelRect? previous = null;
        foreach (var i in span)
        {
            if (boxes[i] is { } box)
            {
                if (previous is { } last && !Adjacent(last, box, tolerance))
                {
                    pieces.Add([]);
                }

                previous = box;
            }

            if (pieces.Count == 0)
            {
                pieces.Add([]);
            }

            pieces[^1].Add(i);
        }

        // A right-to-left line reads its pieces from the rightmost to the leftmost, in whatever order the app gave them:
        // Chrome and Edge give them left to right, or element by element where a line is split (a highlighted word).
        var middles = pieces.Select(piece => Middle(boxes, piece)).ToList();
        var inReadingOrder = middles.Zip(middles.Skip(1)).All(pair => pair.First > pair.Second);
        if (!rightToLeft || middles.Count < 2 || middles.Any(middle => middle is null) || inReadingOrder)
        {
            return span;
        }

        // The spaces at a piece's edge are no longer between the same pieces once they're turned round. Each goes back
        // where it's drawn: in the gap between the two pieces it sits between on screen (pieces that touch get none).
        var spaces = new List<int>();
        var cores = new List<List<int>>();
        foreach (var piece in pieces)
        {
            var start = 0;
            var end = piece.Count;
            while (start < end && string.IsNullOrWhiteSpace(texts[piece[start]]))
            {
                spaces.Add(piece[start++]);
            }

            while (end > start && string.IsNullOrWhiteSpace(texts[piece[end - 1]]))
            {
                spaces.Add(piece[--end]);
            }

            if (end <= start)
            {
                continue;
            }

            var core = piece.GetRange(start, end - start);
            if (Middle(boxes, core) is null && cores.Count > 0)
            {
                // Nothing in it drawn (a direction mark on its own): it stays with the piece before it.
                cores[^1].AddRange(core);
                continue;
            }

            cores.Add(core);
        }

        if (cores.Count > 1 && Middle(boxes, cores[0]) is null)
        {
            cores[1].InsertRange(0, cores[0]);
            cores.RemoveAt(0);
        }

        cores.Sort((a, b) => Middle(boxes, b)!.Value.CompareTo(Middle(boxes, a)!.Value));
        KeepLeftToRightRuns(texts, cores);
        var ordered = new List<int>(span.Count);
        for (var p = 0; p < cores.Count; p++)
        {
            if (p > 0 && Extent(boxes, cores[p]) is { } one && Extent(boxes, cores[p - 1]) is { } other)
            {
                var (left, right) = one.Left <= other.Left ? (one, other) : (other, one);
                var between = spaces.FirstOrDefault(i => texts[i] == " " && boxes[i] is { } box && box.X + (box.Width / 2.0) >= left.Right - tolerance
                    && box.X + (box.Width / 2.0) <= right.Left + tolerance, -1);

                // Edge gives some spaces no box: a space-wide gap takes one of those.
                if (between < 0 && right.Left - left.Right >= lineHeight * SPACE_GAP_FACTOR)
                {
                    between = spaces.FirstOrDefault(i => boxes[i] is null && texts[i] == " ", -1);
                }
                if (between >= 0)
                {
                    spaces.Remove(between);
                    ordered.Add(between);
                }
            }

            ordered.AddRange(cores[p]);
        }

        return ordered;
    }

    /// <summary>
    /// Pieces of English (or other left-to-right text) next to each other in a right-to-left line are one run read left
    /// to right, though the app gave them apart ("Design" and "Review" in two elements): put back left to right, with
    /// neutral pieces between them (spaces, numbers, punctuation) going along.
    /// </summary>
    private static void KeepLeftToRightRuns(IReadOnlyList<string> texts, List<List<int>> cores)
    {
        var kinds = cores.Select(core => Kind(string.Concat(core.Select(i => texts[i])))).ToList();
        var start = 0;
        while (start < cores.Count)
        {
            if (kinds[start] != PieceKind.LeftToRight)
            {
                start++;
                continue;
            }

            var end = start;
            for (var next = start + 1; next < cores.Count && kinds[next] != PieceKind.RightToLeft; next++)
            {
                if (kinds[next] == PieceKind.LeftToRight)
                {
                    end = next;
                }
            }

            cores.Reverse(start, end - start + 1);
            kinds.Reverse(start, end - start + 1);
            start = end + 1;
        }
    }

    private enum PieceKind
    {
        Neutral,
        LeftToRight,
        RightToLeft,
    }

    private static PieceKind Kind(string text)
    {
        if (RtlText.HasRtl(text))
        {
            return PieceKind.RightToLeft;
        }

        return text.Any(char.IsLetter) ? PieceKind.LeftToRight : PieceKind.Neutral;
    }

    /// <summary>Where a piece is drawn, from its leftmost box to its rightmost.</summary>
    private static (int Left, int Right)? Extent(IReadOnlyList<PixelRect?> boxes, List<int> piece)
    {
        var drawn = piece.Where(i => boxes[i] is not null).Select(i => boxes[i]!.Value).ToList();
        return drawn.Count == 0 ? null : (drawn.Min(box => box.X), drawn.Max(box => box.Right));
    }

    /// <summary>True if <paramref name="next"/> is drawn right after <paramref name="previous"/>, on either side.</summary>
    private static bool Adjacent(PixelRect previous, PixelRect next, double tolerance) =>
        Math.Abs(next.X - previous.Right) <= tolerance || Math.Abs(previous.X - next.Right) <= tolerance;

    private static double? Middle(IReadOnlyList<PixelRect?> boxes, List<int> piece)
    {
        var drawn = piece.Where(i => boxes[i] is not null).Select(i => boxes[i]!.Value).ToList();
        return drawn.Count == 0 ? null : (drawn.Min(box => box.X) + drawn.Max(box => box.Right)) / 2.0;
    }
}
