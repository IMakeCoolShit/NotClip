using System.Globalization;
using NotClip.Core;
using NotClip.UI;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins the text a time zone card pastes: the time there only, never the reader's own time.</summary>
public sealed class ZoneClockTests
{
    private static readonly DateTimeOffset _noonUtc = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PasteText_IsTheTimeThereWithItsOffset()
    {
        var clock = CreateClock("America/New_York");

        Assert.Equal("7:00 AM Wed 9 Dec in New York (UTC−05:00)", clock.PasteText);
    }

    [Fact]
    public void PasteText_NeverIncludesYourTime()
    {
        var clock = CreateClock("Asia/Tokyo");

        Assert.DoesNotContain("your time", clock.PasteText, StringComparison.Ordinal);
        Assert.Contains("(UTC+09:00)", clock.PasteText, StringComparison.Ordinal);
    }

    [Fact]
    public void Offset_AtUtc_IsWrittenAsUtc()
    {
        Assert.Equal("UTC", CreateClock("Etc/UTC").Offset);
    }

    private static ZoneClock CreateClock(string id)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        Assert.True(TimeZoneLookup.TryFindStored(id, out var zone));
        var clock = new ZoneClock(zone, TimeZoneLookup.City(zone));
        clock.Set(_noonUtc);
        return clock;
    }
}
