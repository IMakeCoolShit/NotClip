using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins how backwards Arabic (as copied from PDFs) is put right, and how text is laid out for apps without Arabic support.</summary>
public sealed class RtlTextTests
{
    // "سلام" in display order with joined shapes: meem (isolated), lam-alef (final), seen (initial).
    private const string SALAM_AS_DISPLAYED = "ﻡﻼﺳ";
    private const string SALAM = "سلام";

    [Fact]
    public void ToDisplayOrder_JoinsLettersAndLaysThemOutLeftToRight()
    {
        Assert.Equal(SALAM_AS_DISPLAYED, RtlText.ToDisplayOrder(SALAM));
    }

    [Fact]
    public void FixCopied_BackwardsShapes_ComeBackInReadingOrder()
    {
        Assert.Equal(SALAM, RtlText.FixCopied(SALAM_AS_DISPLAYED));
    }

    [Theory]
    [InlineData("مرحبا بالعالم")]
    [InlineData("السعر 250 دولار")]
    [InlineData("قال (مرحبا) ثم ذهب")]
    [InlineData("السطر الأول\r\nالسطر الثاني")]
    [InlineData("كتابة مع NotClip في الوسط")]
    [InlineData("خوش آمدید به گروه")]
    public void FixCopied_UndoesDisplayOrder(string text)
    {
        Assert.Equal(text, RtlText.FixCopied(RtlText.ToDisplayOrder(text)));
    }

    [Fact]
    public void FixCopied_ShapesInReadingOrder_OnlyBecomePlainLetters()
    {
        // seen (initial), lam-alef (final), meem (isolated): already in reading order.
        Assert.Equal(SALAM, RtlText.FixCopied("ﺳﻼﻡ"));
    }

    [Theory]
    [InlineData("Hello world")]
    [InlineData("مرحبا بالعالم")]
    [InlineData("")]
    public void FixCopied_NormalText_IsLeftAlone(string text)
    {
        Assert.Null(RtlText.FixCopied(text));
    }

    [Fact]
    public void ToReadingOrder_ReversesPlainLetters()
    {
        Assert.Equal(SALAM, RtlText.ToReadingOrder("مالس"));
    }

    [Fact]
    public void ToReadingOrder_InAnEnglishLine_OnlyFlipsTheArabic()
    {
        Assert.Equal("Hello سلام world", RtlText.ToReadingOrder("Hello مالس world"));
    }

    [Fact]
    public void KeepDirection_MarksLinesThatAreMostlyArabic()
    {
        Assert.Equal(
            "\u200FGETTY صدر الصورة\nHello مرحبا world\r\n\u200Fمرحبا",
            RtlText.KeepDirection("GETTY صدر الصورة\nHello مرحبا world\r\nمرحبا"));
    }

    [Fact]
    public void KeepDirection_IsNotAppliedTwice()
    {
        Assert.Equal("\u200Fسلام", RtlText.KeepDirection("\u200Fسلام"));
    }

    [Fact]
    public void ToReadingOrder_LeavesTextWithoutArabicAlone()
    {
        Assert.Equal("Plain (text) 123", RtlText.ToReadingOrder("Plain (text) 123"));
    }
}
