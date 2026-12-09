using System.Text;
using Avalonia;
using NotClip.Platform;

namespace NotClip.Core;

/// <summary>
/// Picks what was dragged over from characters read off the screen, each with where it's drawn: the same on every OS,
/// whatever accessibility interface the characters came from.
/// </summary>
internal static class ScreenTextLayout
{
    private const int MERGE_GAP_PX = 3;
    private const char LINE_BREAK = '\n';
    private const double TALL_BOX_FACTOR = 1.6;
    private const int MIN_MIRRORED_PAIRS = 3;

    /// <summary>A gap this many line heights wide between text on one line splits it into separate columns.</summary>
    private const double COLUMN_GAP_FACTOR = 2.5;

    /// <summary>
    /// Boxes with each line that's drawn mirrored put right: some apps (Chrome on Linux) report a right-to-left line's
    /// characters flipped end for end, so its letters run the wrong way across the screen. A line counts as flipped where
    /// most neighbouring letters of one direction run against it (left-to-right letters leftwards, right-to-left ones
    /// rightwards); its boxes are then turned around within the line.
    /// </summary>
    public static PixelRect?[] Unmirror(IReadOnlyList<string> texts, IReadOnlyList<PixelRect?> boxes)
    {
        var result = boxes.ToArray();
        var heights = boxes.Where(box => box is not null).Select(box => box!.Value.Height).Order().ToList();
        if (heights.Count == 0)
        {
            return result;
        }

        var lineHeight = heights[heights.Count / 2];
        var rows = new List<(int Top, int Bottom)>();
        var members = new List<List<int>>();
        for (var i = 0; i < texts.Count; i++)
        {
            if (boxes[i] is not { } box || box.Height > lineHeight * TALL_BOX_FACTOR)
            {
                continue;
            }

            var count = rows.Count;
            var row = JoinRow(rows, box, lineHeight);
            if (row == count)
            {
                members.Add([]);
            }

            members[row].Add(i);
        }

        foreach (var row in members)
        {
            var (along, against) = (0, 0);
            for (var k = 1; k < row.Count; k++)
            {
                var (before, after) = (row[k - 1], row[k]);
                if (after != before + 1 || RtlText.LetterDirection(texts[before]) is not { } rtl || RtlText.LetterDirection(texts[after]) != rtl)
                {
                    continue;
                }

                var forwards = boxes[after]!.Value.X > boxes[before]!.Value.X;
                if (forwards != rtl)
                {
                    along++;
                }
                else
                {
                    against++;
                }
            }

            if (against < MIN_MIRRORED_PAIRS || against <= along * 2)
            {
                continue;
            }

            var left = row.Min(i => boxes[i]!.Value.X);
            var right = row.Max(i => boxes[i]!.Value.Right);
            foreach (var i in row)
            {
                var box = boxes[i]!.Value;
                result[i] = new PixelRect(left + right - box.Right, box.Y, box.Width, box.Height);
            }
        }

        return result;
    }

    /// <summary>
    /// Where letters the app skipped are drawn: the gap between the letters either side of them on the line, shared
    /// out in reading order (rightwards, or leftwards where the line runs right to left); with nothing before them, just
    /// before the letter after them. Null boxes where it can't be told.
    /// </summary>
    public static PixelRect?[] GapBoxes(PixelRect? before, PixelRect? after, int count, bool rightToLeft = false)
    {
        var boxes = new PixelRect?[count];
        if (count > 0 && before is null && after is { } next)
        {
            // Nothing before them (the start of a stretch): as wide as the letter after them, just before it.
            for (var i = 0; i < count; i++)
            {
                var x = rightToLeft ? next.Right + ((count - 1 - i) * next.Width) : next.X - ((count - i) * next.Width);
                boxes[i] = new PixelRect(x, next.Y, next.Width, next.Height);
            }

            return boxes;
        }

        if (count == 0 || before is not { } left || after is not { } right || Math.Abs((left.Y + (left.Height / 2)) - (right.Y + (right.Height / 2))) > left.Height / 2)
        {
            return boxes;
        }

        var leftwards = right.Right <= left.X;
        var (from, to) = leftwards ? (right.Right, left.X) : (left.Right, right.X);
        if (to - from < count)
        {
            return boxes;
        }

        var width = (to - from) / count;
        for (var i = 0; i < count; i++)
        {
            var x = leftwards ? to - ((i + 1) * width) : from + (i * width);
            boxes[i] = new PixelRect(x, Math.Min(left.Y, right.Y), width, Math.Max(left.Height, right.Height));
        }

        return boxes;
    }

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
    /// point. Rows come from where the characters are drawn, not from the app. The text is read in the app's order (so
    /// each word reads right, see <see cref="ScreenTextOrder"/>), then each line is put as it stands on screen, words
    /// left to right (<see cref="ScreenOrder"/>). With <paramref name="everything"/>, every character drawn is taken (the
    /// app's own selection, broken into the lines on screen). With <paramref name="inReadingOrder"/>, the app's order is
    /// taken as the reading order (it gives its text that way), and where letters are drawn only decides what's selected.
    /// </summary>
    public static (ScreenTextSelection? Selection, int First, int Last) Select(IReadOnlyList<string> texts, IReadOnlyList<PixelRect?> characterBoxes, PixelPoint a, PixelPoint b, bool wholeRow, bool everything,
        Func<PixelRect?[], int[], int, int, IReadOnlyDictionary<int, bool>>? directionsOf = null, bool inReadingOrder = false)
    {
        // Lines on screen: each character joins the line whose middle is nearest its own, if close enough. Line-sized
        // boxes go first; a box much taller than a line (some apps give a wrapped space, or a letter, a box over both
        // lines) then counts as having no box when it covers two lines or more, and otherwise (a heading in a large font)
        // forms or joins a line like any other.
        var heights = characterBoxes.Where(box => box is not null).Select(box => box!.Value.Height).Order().ToList();
        var lineHeight = heights.Count > 0 ? heights[heights.Count / 2] : 0;
        var boxes = characterBoxes.ToArray();
        var rows = new List<(int Top, int Bottom)>();
        var rowOf = Enumerable.Repeat(-1, texts.Count).ToArray();
        for (var i = 0; i < texts.Count; i++)
        {
            if (boxes[i] is { } box && box.Height <= lineHeight * TALL_BOX_FACTOR)
            {
                rowOf[i] = JoinRow(rows, box, lineHeight);
            }
        }

        var normalRows = rows.Select(row => (row.Top + row.Bottom) / 2.0).ToList();
        for (var i = 0; i < texts.Count; i++)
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
        var selected = new bool[texts.Count];
        for (var i = 0; i < texts.Count; i++)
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

        // The lines dragged over, whole, put in reading order before cutting to the selection: where an app's order isn't
        // the reading order, what lies between the first and last character selected differs between the two.
        var selectedRows = Enumerable.Range(first, lastSelected - first + 1).Where(i => selected[i]).Select(i => rowOf[i]).ToHashSet();
        var lineIndexes = Enumerable.Range(0, texts.Count).Where(i => rowOf[i] >= 0 && selectedRows.Contains(rowOf[i])).ToList();
        var (lineFirst, lineLast) = (Math.Min(first, lineIndexes.Min()), Math.Max(lastSelected, lineIndexes.Max()));
        var directions = directionsOf?.Invoke(boxes, rowOf, lineFirst, lineLast);
        var reading = inReadingOrder ? [.. Enumerable.Range(lineFirst, lineLast - lineFirst + 1)]
            : ScreenTextOrder.ReadingOrder(texts, boxes, rowOf, lineFirst, lineLast, lineHeight, directions);
        var from = reading.FindIndex(i => selected[i]);
        var to = reading.FindLastIndex(i => selected[i]);
        var previousIndex = -1;
        foreach (var i in reading.Skip(from).Take(to - from + 1))
        {
            var character = texts[i];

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

        var lines = text.ToString().Trim().ReplaceLineEndings(LINE_BREAK.ToString()).Split(LINE_BREAK);
        var result = string.Join(LINE_BREAK, lines.Select(ScreenOrder.OfLine));
        return (result.Length == 0 ? null : new ScreenTextSelection(result, [.. boxesByRow.Values.SelectMany(MergeRuns)]), first, lastSelected);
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

        // A line between with nothing beside it (an English line between right-aligned Arabic ones) is part of what's
        // dragged over, wherever it sits across: only text beside the column, on a line it shares, is left out.
        foreach (var row in Enumerable.Range(0, pieces.Count).GroupBy(p => pieces[p].Row))
        {
            var rowTop = rows[row.Key].Top;
            if (row.Count() == 1 && rowTop > top && rowTop < bottom)
            {
                inPiece[row.First()] = true;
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
}
