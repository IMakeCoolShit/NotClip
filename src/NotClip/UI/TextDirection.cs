using Avalonia.Media;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>
/// The direction to lay a piece of copied text out in. Avalonia lays every text out left to right unless told otherwise,
/// and ignores the marks that would say so in the text itself: an Arabic line with English in it showed in the wrong order.
/// </summary>
internal static class TextDirection
{
    public static FlowDirection Of(string? text) => text is not null && RtlText.CountsAsRtl(text) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
}
