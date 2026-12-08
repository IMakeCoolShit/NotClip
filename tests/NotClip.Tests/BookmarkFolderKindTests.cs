using NotClip.Core;
using Xunit;

namespace NotClip.Tests;

/// <summary>
/// Pins the folder kinds' stored numbers and labels. The numbers are written to bookmarks.json, so renumbering one
/// would silently turn every saved folder of that kind into another kind.
/// </summary>
public sealed class BookmarkFolderKindTests
{
    [Theory]
    [InlineData(nameof(BookmarkFolderKind.General), 0, "General")]
    [InlineData(nameof(BookmarkFolderKind.ColorPalette), 1, "Colour palette")]
    [InlineData(nameof(BookmarkFolderKind.TimeZones), 2, "Time zones")]
    public void Kind_KeepsItsNumberAndLabel(string name, int stored, string label)
    {
        var kind = Enum.Parse<BookmarkFolderKind>(name);

        Assert.Equal(stored, (int)kind);
        Assert.Equal(label, kind.ToLabel());
    }
}
