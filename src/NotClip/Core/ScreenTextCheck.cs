using System.Globalization;
using System.Text;

namespace NotClip.Core;

/// <summary>
/// Checks text NotClip read off the screen against the app's own copy of the same text. Works the same for any app:
/// only the two texts are compared.
/// </summary>
internal static class ScreenTextCheck
{
    /// <summary>
    /// The copy holds exactly the lines NotClip saw on screen, one line each, and nothing else: an app's own copy can
    /// bring along what sits between in its document but wasn't dragged over (pictures, side panels). The app's copy only
    /// puts words in order: a screen line whose words the app copied together (in any order) takes the app's order, as
    /// some apps report mixed Arabic and numbers jumbled to accessibility while copying them right. Line breaks follow
    /// the app's style, and a paragraph break the app had between two lines is kept.
    /// </summary>
    public static string Choose(string ours, string? app)
    {
        if (string.IsNullOrWhiteSpace(ours))
        {
            // Nothing read off the screen (the app selected the text itself): its copy, put right if it's broken Arabic.
            return string.IsNullOrWhiteSpace(app) ? string.Empty : (RtlText.FixCopied(app) ?? app).Trim();
        }

        var lines = ours.ReplaceLineEndings("\n").Split('\n');
        if (string.IsNullOrWhiteSpace(app))
        {
            return string.Join('\n', lines);
        }

        var newline = app.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var text = RtlText.FixCopied(app) ?? app;
        var tokens = Tokens(text);
        var result = new StringBuilder(ours.Length);
        var from = 0;
        var previousEnd = -1;
        for (var l = 0; l < lines.Length; l++)
        {
            if (l > 0)
            {
                result.Append(newline);
            }

            var words = Words(lines[l]);
            var run = words.Count == 0 ? null : FindRun(tokens, Count(words), words.Count, from) ?? FindRun(tokens, Count(words), words.Count, 0);
            if (run is not { } found)
            {
                result.Append(lines[l]);
                continue;
            }

            var start = tokens[found.First].Start;
            var end = tokens[found.Last].End;
            var appLine = string.Join(' ', text[start..end].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            // The app's order only if it holds just what was on screen: a quote or bracket standing on its own at the
            // line's edge isn't a word, and the app's run of words would leave it out.
            if (!SameCharacters(appLine, lines[l]))
            {
                result.Append(lines[l]);
                continue;
            }

            if (previousEnd >= 0 && previousEnd <= start && IsParagraphBreak(text.AsSpan(previousEnd, start - previousEnd))
                && l > 0 && lines[l - 1].Length > 0)
            {
                result.Append(newline);
            }

            // One screen line is one line in the copy, however the app joined or broke it.
            result.Append(appLine);
            from = found.Last + 1;
            previousEnd = end;
        }

        return result.ToString();
    }

    /// <summary>True if both hold the same characters, in any order and case (pages can show text in capitals), white space and direction marks aside.</summary>
    private static bool SameCharacters(string a, string b)
    {
        static string Sorted(string text)
        {
            var kept = text.Where(c => !char.IsWhiteSpace(c) && c is not ('\u200E' or '\u200F' or '\u061C')).Select(char.ToUpperInvariant).ToArray();
            Array.Sort(kept);
            return new string(kept);
        }

        return string.Equals(Sorted(a), Sorted(b), StringComparison.Ordinal);
    }

    private readonly record struct Token(int Start, int End, List<string> Words);

    /// <summary>The app's text split at white space, each piece with its words.</summary>
    private static List<Token> Tokens(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            tokens.Add(new Token(start, i, Words(text[start..i])));
        }

        return tokens;
    }

    /// <summary>
    /// The first run of the app's pieces, at or after <paramref name="from"/>, holding exactly the screen line's words
    /// (pieces without words may sit inside it).
    /// </summary>
    private static (int First, int Last)? FindRun(List<Token> tokens, Dictionary<string, int> line, int total, int from)
    {
        for (var first = from; first < tokens.Count; first++)
        {
            if (tokens[first].Words.Count == 0)
            {
                continue;
            }

            var remaining = new Dictionary<string, int>(line);
            var found = 0;
            for (var last = first; last < tokens.Count && Take(remaining, tokens[last].Words); last++)
            {
                found += tokens[last].Words.Count;
                if (found == total)
                {
                    return (first, last);
                }
            }
        }

        return null;
    }

    /// <summary>Takes the words from what the line has left; false if it hasn't all of them.</summary>
    private static bool Take(Dictionary<string, int> remaining, List<string> words)
    {
        foreach (var word in words)
        {
            if (!remaining.TryGetValue(word, out var count) || count == 0)
            {
                return false;
            }

            remaining[word] = count - 1;
        }

        return true;
    }

    /// <summary>
    /// Only two line breaks or more between pieces: a blank line, the way apps mark a new paragraph. (Text left out in
    /// between isn't one: what's kept was next to each other on screen.)
    /// </summary>
    private static bool IsParagraphBreak(ReadOnlySpan<char> between)
    {
        if (!between.IsWhiteSpace())
        {
            return false;
        }

        var breaks = 0;
        for (var i = 0; i < between.Length; i++)
        {
            if (between[i] == '\n' || (between[i] == '\r' && (i + 1 >= between.Length || between[i + 1] != '\n')))
            {
                breaks++;
            }
        }

        return breaks >= 2;
    }

    private static Dictionary<string, int> Count(List<string> words) =>
        words.GroupBy(word => word).ToDictionary(group => group.Key, group => group.Count());

    /// <summary>
    /// The words and numbers in a text, letters in plain form and lower case (an app can show text in capitals it
    /// copies in lower case); spaces, punctuation and invisible marks dropped.
    /// </summary>
    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (char.IsLetterOrDigit(c) || category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
            {
                // Numbers are words of their own: "و737" (and 737) is "و" then "737", however the app glued it.
                if (word.Length > 0 && char.IsLetterOrDigit(c) && char.IsDigit(c) != char.IsDigit(word[^1]))
                {
                    words.Add(word.ToString());
                    word.Clear();
                }

                word.Append(c);
            }
            else if (category != UnicodeCategory.Format && word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (word.Length > 0)
        {
            words.Add(word.ToString());
        }

        return words;
    }
}
