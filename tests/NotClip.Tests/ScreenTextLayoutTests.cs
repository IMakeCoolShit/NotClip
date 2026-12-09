using Avalonia;
using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins picking text off the screen with the boxes Chromium on Linux really reports (AT-SPI) for mixed lines.</summary>
public sealed class ScreenTextLayoutTests
{
    private const int HEIGHT = 26;

    /// <summary>"موعد Design Review يوم الخميس عبر Zoom" in a right-to-left paragraph: Chromium reports it drawn end for end.</summary>
    private static readonly (string Text, int X, int Width)[] _mirroredLine =
    [
        ("م", 481, 12), ("و", 492, 14), ("ع", 505, 13), ("د", 517, 19), (" ", 676, 6), ("D", 670, 7), ("e", 660, 11), ("s", 648, 13),
        ("i", 642, 7), ("g", 637, 6), ("n", 631, 7), (" ", 618, 14), ("R", 606, 13), ("e", 600, 7), ("v", 575, 26), ("i", 569, 7),
        ("e", 558, 12), ("w", 551, 8), (" ", 540, 12), ("ي", 535, 6), ("و", 681, 16), ("م", 696, 12), (" ", 707, 10), ("ا", 716, 7),
        ("ل", 722, 13), ("خ", 734, 13), ("م", 746, 6), ("ي", 751, 14), ("س", 764, 12), (" ", 775, 11), ("ع", 785, 6), ("ب", 790, 12),
        ("ر", 801, 17), (" ", 855, 12), ("Z", 845, 11), ("o", 833, 13), ("o", 823, 11), ("m", 817, 7),
    ];

    /// <summary>"פגישה עם David ביום חמישי": Chromium's boxes here follow no order at all.</summary>
    private static readonly (string Text, int X, int Width)[] _scrambledLine =
    [
        ("פ", 718, 6), ("ג", 706, 13), ("י", 702, 5), ("ש", 696, 7), ("ה", 683, 14), (" ", 678, 6), ("ע", 665, 14), ("ם", 651, 15),
        (" ", 647, 5), ("D", 633, 15), ("a", 628, 6), ("v", 723, 16), ("i", 738, 12), ("d", 749, 11), (" ", 759, 6), ("ב", 764, 13),
        ("י", 854, 13), ("ו", 845, 10), ("ם", 841, 5), (" ", 827, 15), ("ח", 814, 14), ("מ", 808, 7), ("י", 796, 13), ("ש", 783, 14),
        ("י", 777, 7),
    ];

    [Fact]
    public void Unmirror_LineDrawnEndForEnd_LettersRunTheirOwnWay()
    {
        var (texts, boxes) = Line(_mirroredLine, 124);

        var fixedBoxes = ScreenTextLayout.Unmirror(texts, boxes);

        Assert.True(fixedBoxes[5]!.Value.X < fixedBoxes[6]!.Value.X, "D comes before e, left to right");
        Assert.True(fixedBoxes[0]!.Value.X > fixedBoxes[1]!.Value.X, "م comes before و, right to left");
    }

    [Fact]
    public void Unmirror_LineDrawnRight_LeftAlone()
    {
        var texts = new List<string> { "a", "b", "c", "d", "e" };
        var boxes = Enumerable.Range(0, 5).Select(i => (PixelRect?)new PixelRect(100 + (i * 10), 50, 10, HEIGHT)).ToList();

        Assert.Equal(boxes, ScreenTextLayout.Unmirror(texts, boxes));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Select_WholeLine_WordsLeftToRightAsOnScreen(int which)
    {
        var line = which == 0 ? _mirroredLine : _scrambledLine;
        var (texts, boxes) = Line(line, 300);

        var selection = ScreenTextLayout.Select(texts, ScreenTextLayout.Unmirror(texts, boxes), new PixelPoint(400, 310), new PixelPoint(900, 310),
            wholeRow: false, everything: false, inReadingOrder: true).Selection;

        Assert.Equal(which == 0 ? "Zoom عبر الخميس يوم Design Review موعد" : "חמישי ביום David עם פגישה", selection?.Text);
    }

    [Fact]
    public void Select_SeveralLines_EachALineOfWordsLeftToRight()
    {
        var (firstTexts, firstBoxes) = Line(_mirroredLine, 300);
        var (secondTexts, secondBoxes) = Line(_scrambledLine, 340);

        var selection = ScreenTextLayout.Select([.. firstTexts, .. secondTexts], [.. firstBoxes, .. secondBoxes], new PixelPoint(400, 310), new PixelPoint(900, 350),
            wholeRow: false, everything: false, inReadingOrder: true).Selection;

        Assert.Equal("Zoom عبر الخميس يوم Design Review موعد\nחמישי ביום David עם פגישה", selection?.Text);
    }

    [Fact]
    public void GapBoxes_LetterSkippedBetweenTwo_FillsTheGap()
    {
        var boxes = ScreenTextLayout.GapBoxes(new PixelRect(115, 736, 7, 41), new PixelRect(133, 736, 19, 41), 1);

        Assert.Equal(new PixelRect(122, 736, 11, 41), boxes[0]);
    }

    [Fact]
    public void GapBoxes_RightToLeft_FillsLeftwards()
    {
        var boxes = ScreenTextLayout.GapBoxes(new PixelRect(200, 10, 10, 20), new PixelRect(170, 10, 10, 20), 2);

        Assert.Equal(new PixelRect(190, 10, 10, 20), boxes[0]);
        Assert.Equal(new PixelRect(180, 10, 10, 20), boxes[1]);
    }

    [Fact]
    public void GapBoxes_NothingBefore_JustBeforeTheNextLetter()
    {
        var boxes = ScreenTextLayout.GapBoxes(null, new PixelRect(133, 736, 19, 41), 1);

        Assert.Equal(new PixelRect(114, 736, 19, 41), boxes[0]);
    }

    private static (List<string> Texts, List<PixelRect?> Boxes) Line((string Text, int X, int Width)[] line, int top) =>
        ([.. line.Select(character => character.Text)], [.. line.Select(character => (PixelRect?)new PixelRect(character.X, top, character.Width, HEIGHT))]);
}
