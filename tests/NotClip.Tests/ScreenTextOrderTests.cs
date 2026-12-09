using Avalonia;
using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins reading order for text read off the screen, with the boxes Edge really reports for a mixed line.</summary>
public sealed class ScreenTextOrderTests
{
    private const string LINE = "موعد Design Review يوم الخميس عبر Zoom";
    private const int TOP = 237;
    private const int HEIGHT = 28;

    /// <summary>"موعد Design Review يوم الخميس عبر Zoom" in a right-to-left paragraph, as Edge reports it to accessibility.</summary>
    private static readonly (string Text, int X, int Width)[] _edgeLine =
    [
        ("Z", 669, 19),
        ("o", 687, 19),
        ("o", 705, 20),
        ("m", 724, 28),
        (" ", 966, 10),
        ("ي", 956, 11),
        ("و", 940, 17),
        ("م", 922, 19),
        (" ", 913, 10),
        ("ا", 905, 9),
        ("ل", 895, 11),
        ("خ", 876, 20),
        ("م", 858, 19),
        ("ي", 847, 12),
        ("س", 810, 38),
        (" ", 802, 9),
        ("ع", 783, 20),
        ("ب", 773, 11),
        ("ر", 760, 14),
        (" ", 751, 10),
        ("D", 975, 23),
        ("e", 997, 18),
        ("s", 1014, 14),
        ("i", 1027, 9),
        ("g", 1035, 19),
        ("n", 1053, 19),
        (" ", 1071, 10),
        ("R", 1080, 18),
        ("e", 1097, 18),
        ("v", 1114, 16),
        ("i", 1129, 9),
        ("e", 1137, 17),
        ("w", 1153, 24),
        ("م", 1234, 19),
        ("و", 1218, 17),
        ("ع", 1199, 20),
        ("د", 1184, 16),
        (" ", 1175, 10),
    ];

    [Fact]
    public void ReadingOrder_EdgeMixedLine_ReadsRightToLeft()
    {
        Assert.Equal(LINE, Read(_edgeLine, 0, _edgeLine.Length - 1).Trim());
    }

    [Fact]
    public void ReadingOrder_EdgeMixedLine_PartDraggedOverKeepsTheEnglishWordFirst()
    {
        // The drag from the user's report: "يوم الخميس" and "Design", with "عبر" between them in Edge's order. It starts
        // at the space drawn between "يوم" and "Design", which Edge lists just before "يوم".
        var from = Array.FindIndex(_edgeLine, character => character.Text == "ي") - 1;
        var to = Array.FindLastIndex(_edgeLine, character => character.Text == "n");
        var text = Read(_edgeLine, from, to);
        Assert.StartsWith("Design", text, StringComparison.Ordinal);
        Assert.Contains("Design يوم", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadingOrder_EdgeMixedLine_MostlyEnglishPartStillReadsRightToLeft()
    {
        // "Review" and "موعد": more English than Arabic dragged over, but the line is Arabic.
        var from = Array.FindIndex(_edgeLine, character => character.Text == "R");
        Assert.Equal("موعد Review", Read(_edgeLine, from, _edgeLine.Length - 1).Trim());
    }

    [Fact]
    public void ReadingOrder_AppSaysTheLineIsRightToLeft_ReversesEvenAMostlyEnglishLine()
    {
        // "Machine Learning يوم" wrapped in an Arabic paragraph, given left to right as drawn: "يوم", then the English.
        var line = new[] { ("ي", 0, 10), ("و", 10, 10), ("م", 20, 10), (" ", 30, 8), ("M", 60, 12), ("a", 72, 10), ("c", 82, 10), ("h", 92, 10), (" ", 102, 8), ("L", 110, 10), ("e", 120, 10) };
        var texts = line.Select(character => character.Item1).ToList();
        var boxes = line.Select(character => (PixelRect?)new PixelRect(character.Item2, TOP, character.Item3, HEIGHT)).ToList();
        var rows = Enumerable.Repeat(0, line.Length).ToList();

        var asTold = ScreenTextOrder.ReadingOrder(texts, boxes, rows, 0, line.Length - 1, HEIGHT, new Dictionary<int, bool> { [0] = true });
        var guessed = ScreenTextOrder.ReadingOrder(texts, boxes, rows, 0, line.Length - 1, HEIGHT);

        Assert.StartsWith("Mach Le", string.Concat(asTold.Select(i => texts[i])), StringComparison.Ordinal);
        Assert.StartsWith("يوم", string.Concat(guessed.Select(i => texts[i])), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadingOrder_AppInReadingOrder_Unchanged()
    {
        // The same line from an app that reports reading order: Edge's pieces, right to left.
        var pieces = new[] { (34, 37), (21, 33), (5, 20), (0, 4) };
        var reading = pieces.SelectMany(piece => Enumerable.Range(piece.Item1, piece.Item2 - piece.Item1 + 1)).Select(i => _edgeLine[i]).ToArray();
        Assert.Equal(string.Concat(reading.Select(character => character.Text)), Read(reading, 0, reading.Length - 1));
    }

    [Fact]
    public void ReadingOrder_EnglishLine_Unchanged()
    {
        var line = new[] { ("H", 0, 10), ("i", 10, 5), (" ", 15, 5), ("y", 20, 10), ("o", 30, 10), ("u", 40, 10) };
        Assert.Equal("Hi you", Read(line, 0, line.Length - 1));
    }

    private static string Read((string Text, int X, int Width)[] line, int first, int last)
    {
        var texts = line.Select(character => character.Text).ToList();
        var boxes = line.Select(character => (PixelRect?)new PixelRect(character.X, TOP, character.Width, HEIGHT)).ToList();
        var rows = Enumerable.Repeat(0, line.Length).ToList();
        return string.Concat(ScreenTextOrder.ReadingOrder(texts, boxes, rows, first, last, HEIGHT).Select(i => texts[i]));
    }
}
