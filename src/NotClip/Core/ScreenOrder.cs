using System.Text;

namespace NotClip.Core;

/// <summary>
/// Puts a line of text, in the order it was typed, in the order its words stand on screen, left to right: copied text
/// reads as the screen shows it, whatever it's pasted into. Each word is kept as it's written; only whole words move,
/// the way the Unicode bidirectional algorithm lays them out.
/// </summary>
internal static class ScreenOrder
{
    private const char WORD_SEPARATOR = ' ';
    private const int LEFT_TO_RIGHT_MARK = 0x200E;
    private const int RIGHT_TO_LEFT_MARK = 0x200F;
    private const int ARABIC_LETTER_MARK = 0x061C;
    private static readonly char[] _mentionSigns = ['@', '#'];

    private enum Direction
    {
        Neutral,
        LeftToRight,
        RightToLeft,
    }

    /// <summary>The line's words left to right as drawn; a line with no right-to-left text is returned as it is.</summary>
    public static string OfLine(string line)
    {
        // Direction marks are invisible: they decide the line's direction (a mark first makes the line right to left),
        // then are left out, so the copy holds only what's seen.
        var marked = FirstMark(line);
        line = new string([.. line.Where(character => !IsDirectionControl(character))]);
        if (!RtlText.HasRtl(line))
        {
            // A mention picked out of a right-to-left line on its own still comes with its sign after the name.
            return string.Join(WORD_SEPARATOR, line.Split(WORD_SEPARATOR).Select(MentionFirst));
        }

        var words = line.Split(WORD_SEPARATOR, StringSplitOptions.RemoveEmptyEntries).Select(MentionFirst).ToArray();
        // A line's direction is its first letter's, as apps lay out text (dir="auto", plain text boxes).
        var paragraph = (marked ?? line.EnumerateRunes().Select(rune => RtlText.LetterDirection(rune.ToString())).FirstOrDefault(rtl => rtl is not null)) == true
            ? Direction.RightToLeft : Direction.LeftToRight;
        var directions = Resolve(words, paragraph);

        // A right-to-left line is drawn from its end; runs going against the line keep their own order within it.
        var order = Enumerable.Range(0, words.Length).ToList();
        var against = paragraph == Direction.RightToLeft ? Direction.LeftToRight : Direction.RightToLeft;
        if (paragraph == Direction.RightToLeft)
        {
            order.Reverse();
        }

        for (var start = 0; start < order.Count;)
        {
            if (directions[order[start]] != against)
            {
                start++;
                continue;
            }

            var end = start;
            while (end + 1 < order.Count && directions[order[end + 1]] == against)
            {
                end++;
            }

            order.Reverse(start, end - start + 1);
            start = end + 1;
        }

        return string.Join(WORD_SEPARATOR, order.Select(i => words[i]));
    }

    /// <summary>
    /// Each word's direction: its letters'; a word with none (a number, punctuation) takes its neighbours' where they
    /// agree, a number after left-to-right text goes with it, and otherwise the line's.
    /// </summary>
    private static Direction[] Resolve(string[] words, Direction paragraph)
    {
        var own = words.Select(Of).ToArray();
        var resolved = new Direction[words.Length];
        for (var i = 0; i < words.Length; i++)
        {
            if (own[i] != Direction.Neutral)
            {
                resolved[i] = own[i];
                continue;
            }

            var before = Enumerable.Range(0, i).Reverse().Select(k => own[k]).FirstOrDefault(d => d != Direction.Neutral, paragraph);
            var after = Enumerable.Range(i + 1, words.Length - i - 1).Select(k => own[k]).FirstOrDefault(d => d != Direction.Neutral, paragraph);
            resolved[i] = before == after ? before
                : words[i].Any(char.IsDigit) && before == Direction.LeftToRight ? Direction.LeftToRight
                : paragraph;
        }

        return resolved;
    }

    /// <summary>
    /// Chrome and Edge give a mention in a right-to-left line ("@Sara") with its sign after the name, where it's drawn:
    /// the sign goes back in front. A trailing punctuation mark after the sign (a comma) stays at the end.
    /// </summary>
    private static string MentionFirst(string word)
    {
        var end = word.Length;
        while (end > 0 && char.IsPunctuation(word[end - 1]) && !_mentionSigns.Contains(word[end - 1]))
        {
            end--;
        }

        if (end < 2 || !_mentionSigns.Contains(word[end - 1]) || RtlText.HasRtl(word) || !char.IsLetterOrDigit(word[end - 2])
            || _mentionSigns.Contains(word[0]))
        {
            return word;
        }

        return word[end - 1] + word[..(end - 1)] + word[end..];
    }

    /// <summary>True if a right-to-left mark comes before any letter, false for a left-to-right one, otherwise null.</summary>
    private static bool? FirstMark(string line)
    {
        foreach (var rune in line.EnumerateRunes())
        {
            if (rune.Value is RIGHT_TO_LEFT_MARK or ARABIC_LETTER_MARK)
            {
                return true;
            }

            if (rune.Value == LEFT_TO_RIGHT_MARK)
            {
                return false;
            }

            if (Rune.IsLetter(rune))
            {
                return null;
            }
        }

        return null;
    }

    private static bool IsDirectionControl(char character) =>
        character is (char)LEFT_TO_RIGHT_MARK or (char)RIGHT_TO_LEFT_MARK or (char)ARABIC_LETTER_MARK
            or >= '‪' and <= '‮' or >= '⁦' and <= '⁩';

    private static Direction Of(string word) =>
        RtlText.HasRtl(word) ? Direction.RightToLeft
        : word.Any(char.IsLetter) ? Direction.LeftToRight
        : Direction.Neutral;
}
