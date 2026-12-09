using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins how a screen-text copy uses the app's own copy: word order only, never more than was on screen.</summary>
public sealed class ScreenTextCheckTests
{
    [Fact]
    public void Choose_SameText_KeepsTheScreensLinesInTheAppsLineBreaks()
    {
        Assert.Equal("First line\r\nSecond line", ScreenTextCheck.Choose("First line\nSecond line", "First line\r\nSecond line\r\n"));
    }

    [Fact]
    public void Choose_AppLeftOutAQuoteOnItsOwn_KeepsTheScreensLine()
    {
        // Edge's copy of a drag starting at a lone closing quote: its run of words doesn't reach the quote.
        Assert.Equal("\" ثم [غادر]", ScreenTextCheck.Choose("\" ثم [غادر]", "ثم [غادر]"));
    }

    [Fact]
    public void Choose_AppBrokeAScreenLine_KeepsItOneLine()
    {
        Assert.Equal("First line Second line", ScreenTextCheck.Choose("First line Second line", "First line\r\nSecond line"));
    }

    [Fact]
    public void Choose_SameWordsInAnotherOrder_TakesTheAppsOrder()
    {
        // Some apps report mixed Arabic and numbers jumbled to accessibility but copy them in the right order.
        Assert.Equal("عند 737 ألفاً و369 شخصاً.", ScreenTextCheck.Choose("شخصاً.369 ألفاً و737 عند", "عند 737 ألفاً و369 شخصاً."));
    }

    [Fact]
    public void Choose_BbcParagraph_EveryScreenLineItsOwnLineInTheAppsOrder()
    {
        // As read from a BBC Arabic article in Chrome: the paragraph wraps after "عام", and Chrome reports the second
        // line jumbled to accessibility while copying the whole paragraph as one line.
        var ours = "بحسب مديرية إدارة الهجرة التركية، بلغ عدد السوريين الخاضعين للحماية المؤقتة ذروته في عام\n"
            + " شخصاً.369 ألفاً و737 عند ثلاثة ملايين و2021\n"
            + "ومنذ ذلك الحين، واصل العدد تراجعه بشكل مطرد.";
        var app = "بحسب مديرية إدارة الهجرة التركية، بلغ عدد السوريين الخاضعين للحماية المؤقتة ذروته في عام 2021 عند ثلاثة ملايين و737 ألفاً و369 شخصاً.\r\n\r\n"
            + "ومنذ ذلك الحين، واصل العدد تراجعه بشكل مطرد.";
        Assert.Equal(
            "بحسب مديرية إدارة الهجرة التركية، بلغ عدد السوريين الخاضعين للحماية المؤقتة ذروته في عام\r\n"
            + "2021 عند ثلاثة ملايين و737 ألفاً و369 شخصاً.\r\n\r\n"
            + "ومنذ ذلك الحين، واصل العدد تراجعه بشكل مطرد.",
            ScreenTextCheck.Choose(ours, app));
    }

    [Fact]
    public void Choose_AppAlsoCopiedAPicturesDescription_LeavesItOut()
    {
        // Chrome copies a picture's description along with its caption; only what was drawn is kept.
        var ours = "صدر الصورة،GETTY IMAGES\nالتعليق على الصورة،سوريون يحملون أمتعتهم";
        var app = "سوريون يحملون أمتعتهم\r\nصدر الصورة،Getty Images\r\nالتعليق على الصورة،سوريون يحملون أمتعتهم";
        Assert.Equal("صدر الصورة،Getty Images\r\nالتعليق على الصورة،سوريون يحملون أمتعتهم", ScreenTextCheck.Choose(ours, app));
    }

    [Fact]
    public void Choose_AppCopiedASidePanelInBetween_LeavesItOut()
    {
        Assert.Equal("one two\r\nthree four", ScreenTextCheck.Choose("one two\nthree four", "one two\r\nMost read\r\nSomething else\r\nthree four"));
    }

    [Fact]
    public void Choose_AppJoinedWrappedLines_BreaksThemAsOnScreen()
    {
        Assert.Equal("one two\r\nthree four\r\n\r\nfive", ScreenTextCheck.Choose("one two\nthree four\nfive", "one two three four\r\n\r\nfive"));
    }

    [Fact]
    public void Choose_AppCopiedMore_KeepsOnlyTheScreensLines()
    {
        Assert.Equal("Second\r\nThird", ScreenTextCheck.Choose("Second\nThird", "First\r\nSecond\r\nThird\r\nFourth"));
    }

    [Fact]
    public void Choose_AppCopiedNothing_KeepsNotClips()
    {
        Assert.Equal("مرحبا", ScreenTextCheck.Choose("مرحبا", null));
    }

    [Fact]
    public void Choose_AppCopiedArabicInBackwardsShapes_TakesItRepaired()
    {
        // A PDF-style copy: "سلام" in display order and joined shapes. Repaired, it matches.
        Assert.Equal("سلام", ScreenTextCheck.Choose("سلام", "ﻡﻼﺳ"));
    }

    [Fact]
    public void Choose_NothingReadAndTheAppCopiedBrokenArabic_TakesItRepaired()
    {
        // An app that shares no text (Acrobat) selected and copied a PDF's Arabic: backwards, in joined shapes.
        Assert.Equal("سلام عليكم", ScreenTextCheck.Choose(string.Empty, "ﻢﻜﻴﻠﻋ ﻡﻼﺳ\r\n"));
    }

    [Fact]
    public void Choose_NothingReadNorCopied_IsEmpty()
    {
        Assert.Equal(string.Empty, ScreenTextCheck.Choose(string.Empty, null));
    }

    [Fact]
    public void Choose_AppCopiedLettersBackwards_KeepsNotClips()
    {
        Assert.Equal("سلام", ScreenTextCheck.Choose("سلام", "مالس"));
    }
}
