using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins bugs found in review, so they stay fixed.</summary>
public sealed class BugFixTests
{
    private const string GRINNING_FACE = "\U0001F600";

    [Fact]
    public void FixCopied_ArabicWithAnEmoji_DoesNotThrow()
    {
        // Presentation-form Arabic (as PDFs copy it) next to an emoji used to throw and drop the whole copy.
        var text = "ﻡﻼﺳ " + GRINNING_FACE;
        var exception = Record.Exception(() => RtlText.FixCopied(text));
        Assert.Null(exception);
    }

    [Theory]
    [InlineData("GMT+8", 8)]
    [InlineData("UTC+2", 2)]
    [InlineData("GMT-5", -5)]
    [InlineData("utc+05:30", 5.5)]
    [InlineData("UTC", 0)]
    public void TryFind_FixedOffset_MeansEastIsPlus(string text, double hours)
    {
        Assert.True(TimeZoneLookup.TryFind(text, out var zone));
        Assert.Equal(TimeSpan.FromHours(hours), zone.BaseUtcOffset);
    }

    [Fact]
    public void City_OfAFixedOffsetZone_IsNeverTheInvertedName()
    {
        // Etc/GMT+8 is eight hours behind UTC: it must read "UTC−8", never "GMT+8".
        Assert.True(TimeZoneLookup.TryFindStored("Etc/GMT+8", out var zone));
        Assert.Equal("UTC−8", TimeZoneLookup.City(zone));
    }

    [Fact]
    public void Head_NeverSplitsAnEmoji()
    {
        var text = "abc" + GRINNING_FACE;
        Assert.Equal("abc", TextCut.Head(text, 4));
        Assert.Equal(text, TextCut.Head(text, 5));
        Assert.Equal("ab", TextCut.Head("abcdef", 2));
    }

    [Fact]
    public void Preview_OfHugeText_IsShortAndFast()
    {
        var huge = new string('x', 5_000_000);
        var preview = ClipboardHistory.Preview(huge);
        Assert.True(preview.Length <= AppConstants.PREVIEW_MAX_CHARS + 1);
    }
}
