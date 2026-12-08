using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins how a Time zones folder finds a zone from what the user pastes, and the id it saves.</summary>
/// <remarks>
/// The saved id has to be the IANA one: a bookmarks file written on Windows is read on Linux, where Windows zone
/// ids do not exist.
/// </remarks>
public sealed class TimeZoneLookupTests
{
    [Theory]
    [InlineData("Asia/Tokyo")]
    [InlineData("Tokyo")]
    [InlineData("tokyo")]
    [InlineData("  Tokyo  ")]
    public void TryFind_IdOrCity_FindsTheZone(string text)
    {
        Assert.True(TimeZoneLookup.TryFind(text, out var zone));
        Assert.Equal("Asia/Tokyo", TimeZoneLookup.StorageId(zone));
    }

    [Fact]
    public void City_IsTakenFromTheIanaId()
    {
        Assert.True(TimeZoneLookup.TryFind("America/New_York", out var zone));
        Assert.Equal("New York", TimeZoneLookup.City(zone));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Nowhere/Atlantis")]
    [InlineData("Tokyo\nOsaka")]
    public void TryFind_Unknown_IsRejected(string? text)
    {
        Assert.False(TimeZoneLookup.TryFind(text, out _));
    }

    [Fact]
    public void TryFindStored_OverlongId_IsRejected()
    {
        Assert.False(TimeZoneLookup.TryFindStored(new string('a', 81), out _));
    }
}
