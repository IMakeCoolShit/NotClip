using Avalonia.Media;
using NotClip.UI;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins what a Colour palette folder accepts as a pasted colour code, and how it writes one back.</summary>
/// <remarks>
/// A card pastes <see cref="ColorText.Hex"/>, so a round trip that drifts by one channel would hand the user a
/// different colour from the swatch they clicked.
/// </remarks>
public sealed class ColorTextTests
{
    [Theory]
    [InlineData("#FF8A3D")]
    [InlineData("FF8A3D")]
    [InlineData("  #ff8a3d  ")]
    [InlineData("rgb(255, 138, 61)")]
    [InlineData("RGB(255,138,61)")]
    public void TryParse_KnownFormats_ReadTheSameColour(string text)
    {
        Assert.True(ColorText.TryParse(text, out var color));
        Assert.Equal("#FF8A3D", ColorText.Hex(color));
    }

    [Theory]
    [InlineData("#FF8A3D80")]
    [InlineData("FF8A3D80")]
    public void TryParse_EightDigitHex_IsCssRgba(string text)
    {
        Assert.True(ColorText.TryParse(text, out var color));
        Assert.Equal("#FF8A3D", ColorText.Hex(color));
        Assert.Equal(0x80, color.A);
    }

    [Fact]
    public void TryParse_ShortHex_Expands()
    {
        Assert.True(ColorText.TryParse("#F83", out var color));
        Assert.Equal("#FF8833", ColorText.Hex(color));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#FF8A3D\n#000000")]
    [InlineData("rgb(256, 0, 0)")]
    [InlineData("rgb(1, 2)")]
    [InlineData("not a colour")]
    [InlineData("12345")]
    public void TryParse_NotAColour_IsRejected(string? text)
    {
        Assert.False(ColorText.TryParse(text, out _));
    }

    [Fact]
    public void Formats_WriteEveryChannel()
    {
        var color = Color.FromRgb(255, 138, 61);

        Assert.Equal("#FF8A3D", ColorText.Hex(color));
        Assert.Equal("rgb(255, 138, 61)", ColorText.Rgb(color));
        Assert.StartsWith("hsl(", ColorText.Hsl(color));
    }
}
