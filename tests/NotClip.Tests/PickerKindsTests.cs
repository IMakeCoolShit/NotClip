using NotClip.Core;
using NotClip.UI;
using Xunit;

namespace NotClip.Tests;

/// <summary>Pins the tags the Ctrl+V picker puts on copied text, so you can tell a link from code at a glance.</summary>
public sealed class PickerKindsTests
{
    [Theory]
    [InlineData("https://example.com/a?b=1", "Link")]
    [InlineData("#3B82F6", "Colour")]
    [InlineData("#ff8a3dcc", "Colour")]
    [InlineData("123456", null)]
    [InlineData("decade", null)]
    [InlineData("someone@example.com", "Email")]
    [InlineData(@"C:\Users\Someone\report.docx", "Path")]
    [InlineData("/home/someone/notes.txt", "Path")]
    [InlineData("dotnet build && dotnet test", "Code")]
    [InlineData("var total = items.Sum();", "Code")]
    [InlineData("Thanks, see you at three", null)]
    [InlineData("Order #48213 shipped", null)]
    [InlineData("let me know when you're free", null)]
    [InlineData("for the record, it works", null)]
    [InlineData("SELECT id FROM users WHERE active = 1", "Code")]
    public void TagsText(string text, string? expected) =>
        Assert.Equal(expected, PickerKinds.Tag(Text(text)));

    [Fact]
    public void ColourCode_GetsASwatch_PlainText_DoesNot()
    {
        Assert.NotNull(PickerKinds.Swatch(Text("#3B82F6")));
        Assert.Null(PickerKinds.Swatch(Text("Thanks")));
    }

    private static ClipboardSnapshot Text(string text) =>
        ClipboardSnapshot.FromStored([], ClipboardContentKind.Text, text, [], null, null, text);
}
