namespace NotClip.Core;

/// <summary>Shortens text without cutting an emoji (or any other two-part character) in half.</summary>
internal static class TextCut
{
    /// <summary>The first <paramref name="maxLength"/> characters at most, one fewer if that would split a pair.</summary>
    public static string Head(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var length = maxLength > 0 && char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength;
        return text[..length];
    }
}
