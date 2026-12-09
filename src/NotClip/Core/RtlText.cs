using System.Globalization;
using System.Text;

namespace NotClip.Core;

/// <summary>
/// Repairs right-to-left text (Arabic, Persian, Urdu, Hebrew) that was copied in the wrong order, and prepares it for
/// apps that can't show it.
/// </summary>
/// <remarks>
/// Many PDFs store Arabic as the glyphs on the page: in display order (left to right) and already in their joined
/// shapes (the Unicode "presentation forms"). Copying such text gives reversed words made of letters that no longer
/// join, search or spell-check. The shapes give the order away: a word that starts with a final form and ends with an
/// initial one was copied backwards.
/// </remarks>
internal static class RtlText
{
    private const char LAM = 'ل';
    private const char TATWEEL = 'ـ';
    private const char ZERO_WIDTH_JOINER = '‍';
    private const char SPACE = ' ';
    private const char RIGHT_TO_LEFT_MARK = '\u200F';

    // Presentation-form blocks: Arabic Presentation Forms-A, then -B (B is listed first so its four-form letters win).
    private const int FORMS_B_START = 0xFE70;
    private const int FORMS_B_END = 0xFEFC;
    private const int FORMS_A_START = 0xFB50;
    private const int FORMS_A_END = 0xFDFF;
    private const int FORMS_A_LETTERS_END = 0xFBFF;

    // In a block, a letter's forms come in this order: isolated, final, initial, medial.
    private const int ISOLATED = 0;
    private const int FINAL = 1;
    private const int INITIAL = 2;
    private const int MEDIAL = 3;
    private const int DUAL_JOINING_FORM_COUNT = 4;
    private const int RIGHT_JOINING_FORM_COUNT = 2;

    private static readonly Dictionary<char, char[]> _formsByLetter = [];
    private static readonly Dictionary<char, int> _formOfShape = [];
    private static readonly Dictionary<char, char[]> _lamAlefByAlef = [];

    private static readonly Dictionary<int, int> _mirrors = new()
    {
        ['('] = ')',
        [')'] = '(',
        ['['] = ']',
        [']'] = '[',
        ['{'] = '}',
        ['}'] = '{',
        ['<'] = '>',
        ['>'] = '<',
        ['«'] = '»',
        ['»'] = '«',
        ['‹'] = '›',
        ['›'] = '‹',
    };

    private enum Joining
    {
        None,
        Right,
        Dual,
        Causing,
        Transparent,
    }

    static RtlText()
    {
        AddFormsFrom(FORMS_B_START, FORMS_B_END);
        AddFormsFrom(FORMS_A_START, FORMS_A_LETTERS_END);
    }

    /// <summary>
    /// For text just copied: returns it repaired if it was copied in joined shapes (from a PDF, usually), in reading
    /// order with plain letters; null if it needs nothing.
    /// </summary>
    public static string? FixCopied(string text)
    {
        if (!HasPresentationForms(text))
        {
            return null;
        }

        var repaired = LooksReversed(text) ? MapLines(text, line => Reorder(line, CountsAsRtl(line), keepMarksAfterBase: false)) : text;
        repaired = ToPlainLetters(repaired);
        return repaired == text ? null : repaired;
    }

    /// <summary>Puts right-to-left text that reads backwards into reading order, and turns joined shapes into plain letters.</summary>
    public static string ToReadingOrder(string text) =>
        ToPlainLetters(MapLines(text, line => HasRtl(line) ? Reorder(line, CountsAsRtl(line), keepMarksAfterBase: false) : line));

    /// <summary>
    /// For apps without right-to-left support: joins the letters into their shapes and lays each line out left to right,
    /// so it shows correctly in an app that draws characters one by one in the order they come.
    /// </summary>
    public static string ToDisplayOrder(string text) =>
        MapLines(ToPlainLetters(text), line => HasRtl(line) ? Reorder(Shape(line), StartsRtl(line), keepMarksAfterBase: true) : line);

    /// <summary>True if the text holds any right-to-left letters.</summary>
    public static bool HasRtl(string text) => text.EnumerateRunes().Any(IsRtl);

    /// <summary>
    /// Keeps right-to-left lines right to left where they're pasted, as they were on screen: an invisible right-to-left
    /// mark starts each line that's mostly right-to-left text, so apps that take the direction from the text lay it out
    /// from the right even when it starts with an English word or a number.
    /// </summary>
    public static string KeepDirection(string text) =>
        MapLines(text, line => HasRtl(line) && CountsAsRtl(line) && !line.StartsWith(RIGHT_TO_LEFT_MARK) ? RIGHT_TO_LEFT_MARK + line : line);

    private static void AddFormsFrom(int start, int end)
    {
        var code = start;
        while (code <= end)
        {
            var key = Decompose((char)code);
            var next = code + 1;
            while (next <= end && Decompose((char)next) == key)
            {
                next++;
            }

            var count = next - code;
            if (key.Length == 1 && IsArabicLetter(key[0]) && count is 1 or RIGHT_JOINING_FORM_COUNT or DUAL_JOINING_FORM_COUNT
                && _formsByLetter.TryAdd(key[0], Enumerable.Range(code, count).Select(shape => (char)shape).ToArray()))
            {
                for (var form = 0; form < count; form++)
                {
                    _formOfShape[(char)(code + form)] = form;
                }
            }
            else if (key.Length == 2 && key[0] == LAM && IsArabicLetter(key[1]) && count == RIGHT_JOINING_FORM_COUNT)
            {
                _lamAlefByAlef.TryAdd(key[1], [(char)code, (char)(code + 1)]);
                _formOfShape[(char)code] = ISOLATED;
                _formOfShape[(char)(code + 1)] = FINAL;
            }

            code = next;
        }
    }

    private static string Decompose(char shape) => shape.ToString().Normalize(NormalizationForm.FormKC);

    private static bool IsArabicLetter(char c) =>
        c is >= 'ؠ' and <= 'ۿ' && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.OtherLetter;

    private static bool IsPresentationForm(int code) => code is >= FORMS_A_START and <= FORMS_A_END or >= FORMS_B_START and <= FORMS_B_END;

    // Vectorised: this runs on every copy, and a copy can be tens of millions of characters.
    private static bool HasPresentationForms(string text) =>
        text.AsSpan().IndexOfAnyInRange((char)FORMS_A_START, (char)FORMS_A_END) >= 0
        || text.AsSpan().IndexOfAnyInRange((char)FORMS_B_START, (char)FORMS_B_END) >= 0;

    private static bool IsRtl(Rune rune) =>
        rune.Value is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFF or >= 0x10800 and <= 0x10FFF or >= 0x1E800 and <= 0x1EFFF
        && !IsNumber(rune);

    private static bool IsNumber(Rune rune) => Rune.IsDigit(rune);

    /// <summary>Letters and numbers that run left to right, even inside right-to-left text.</summary>
    private static bool IsLtr(Rune rune) => !IsRtl(rune) && Rune.IsLetterOrDigit(rune);

    private static bool IsMark(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark;

    /// <summary>True for a right-to-left letter, false for a left-to-right one, null for anything else (spaces, marks).</summary>
    public static bool? LetterDirection(string character) =>
        character.EnumerateRunes().FirstOrDefault() is var rune && Rune.IsLetter(rune) ? IsRtl(rune) : null;

    /// <summary>True if a line has at least as many right-to-left letters as left-to-right ones.</summary>
    public static bool CountsAsRtl(string line)
    {
        var rtl = 0;
        var ltr = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (IsRtl(rune) && Rune.IsLetter(rune))
            {
                rtl++;
            }
            else if (IsLtr(rune) && Rune.IsLetter(rune))
            {
                ltr++;
            }
        }

        return rtl >= ltr;
    }

    /// <summary>The paragraph direction an app would pick: that of the first letter with a direction.</summary>
    private static bool StartsRtl(string line)
    {
        foreach (var rune in line.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
            {
                return IsRtl(rune);
            }
        }

        return false;
    }

    /// <summary>Copied backwards if more words start with a final shape (or end with an initial one) than the other way round.</summary>
    private static bool LooksReversed(string text)
    {
        var reversed = 0;
        var forwards = 0;
        var word = new List<int>();
        foreach (var c in text + SPACE)
        {
            if (_formOfShape.TryGetValue(c, out var form))
            {
                word.Add(form);
                continue;
            }

            if (Rune.TryCreate(c, out var rune) && IsMark(rune) && word.Count > 0)
            {
                continue;
            }

            if (word.Count >= 2)
            {
                reversed += (word[0] == FINAL ? 1 : 0) + (word[^1] == INITIAL ? 1 : 0);
                forwards += (word[0] == INITIAL ? 1 : 0) + (word[^1] == FINAL ? 1 : 0);
            }

            word.Clear();
        }

        return reversed > forwards;
    }

    /// <summary>Replaces joined shapes with the plain letters they stand for.</summary>
    private static string ToPlainLetters(string text)
    {
        if (!HasPresentationForms(text))
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (!IsPresentationForm(c))
            {
                result.Append(c);
                continue;
            }

            // Stand-alone vowel marks decompose to a space plus the mark: keep only the mark.
            var plain = Decompose(c);
            result.Append(c >= FORMS_B_START && plain.Length > 1 && plain[0] == SPACE ? plain[1..] : plain);
        }

        return result.ToString();
    }

    /// <summary>Applies <paramref name="map"/> to each line, keeping the line breaks as they were.</summary>
    private static string MapLines(string text, Func<string, string> map)
    {
        var result = new StringBuilder(text.Length);
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '\r' or '\n')
            {
                result.Append(map(text[start..i])).Append(text[i]);
                start = i + 1;
            }
        }

        return result.Append(map(text[start..])).ToString();
    }

    /// <summary>
    /// Flips a line between reading order and display order. The flip is its own inverse: runs of left-to-right letters
    /// and numbers keep their order, everything else is reversed, and brackets swap sides.
    /// </summary>
    /// <param name="rtlParagraph">The line as a whole reads right to left; otherwise only its right-to-left stretches flip.</param>
    /// <param name="keepMarksAfterBase">Vowel marks stay after their letter (reading order in, display order out).</param>
    private static string Reorder(string line, bool rtlParagraph, bool keepMarksAfterBase)
    {
        var runes = line.EnumerateRunes().ToList();
        if (rtlParagraph)
        {
            return FlipRtl(runes, keepMarksAfterBase);
        }

        // A left-to-right line: flip each right-to-left stretch (numbers inside it included) in place.
        var result = new StringBuilder(line.Length);
        var i = 0;
        while (i < runes.Count)
        {
            if (!IsRtl(runes[i]))
            {
                result.Append(runes[i].ToString());
                i++;
                continue;
            }

            var end = i;
            for (var j = i + 1; j < runes.Count && !(IsLtr(runes[j]) && !IsNumber(runes[j])); j++)
            {
                if (IsRtl(runes[j]) || (IsMark(runes[j]) && keepMarksAfterBase))
                {
                    end = j;
                }
            }

            result.Append(FlipRtl(runes.GetRange(i, end - i + 1), keepMarksAfterBase));
            i = end + 1;
        }

        return result.ToString();
    }

    private static string FlipRtl(List<Rune> runes, bool keepMarksAfterBase)
    {
        var pieces = new List<string>();
        var i = 0;
        while (i < runes.Count)
        {
            var start = i;
            if (IsLtr(runes[i]))
            {
                // A left-to-right run: up to its last letter or number before the next right-to-left letter.
                var end = i;
                for (var j = i + 1; j < runes.Count && !IsRtl(runes[j]); j++)
                {
                    if (IsLtr(runes[j]))
                    {
                        end = j;
                    }
                }

                i = end + 1;
            }
            else
            {
                i++;
                while (keepMarksAfterBase && i < runes.Count && IsMark(runes[i]))
                {
                    i++;
                }
            }

            var piece = new StringBuilder();
            for (var k = start; k < i; k++)
            {
                piece.Append(runes[k].ToString());
            }

            pieces.Add(i - start == 1 && _mirrors.TryGetValue(runes[start].Value, out var mirror) ? ((char)mirror).ToString() : piece.ToString());
        }

        pieces.Reverse();
        return string.Concat(pieces);
    }

    /// <summary>Joins Arabic letters in reading order into the shapes they take next to their neighbours.</summary>
    private static string Shape(string line)
    {
        var result = new StringBuilder(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (!_formsByLetter.TryGetValue(c, out var forms))
            {
                result.Append(c);
                continue;
            }

            var previous = Neighbour(line, i, -1);
            var joinsPrevious = previous >= 0 && GetJoining(line[previous]) is Joining.Dual or Joining.Causing;

            var next = Neighbour(line, i, 1);
            if (c == LAM && next >= 0 && _lamAlefByAlef.TryGetValue(line[next], out var ligature))
            {
                result.Append(ligature[joinsPrevious ? FINAL : ISOLATED]).Append(line, i + 1, next - i - 1);
                i = next;
                continue;
            }

            var joinsNext = GetJoining(c) == Joining.Dual && next >= 0 && GetJoining(line[next]) is Joining.Dual or Joining.Right or Joining.Causing;
            var form = (joinsPrevious, joinsNext) switch
            {
                (true, true) => MEDIAL,
                (true, false) => FINAL,
                (false, true) => INITIAL,
                _ => ISOLATED,
            };

            result.Append(forms[Math.Min(form, forms.Length - 1)]);
        }

        return result.ToString();
    }

    /// <summary>The index of the nearest character before (-1) or after (1) <paramref name="index"/> that isn't a vowel mark; -1 if none.</summary>
    private static int Neighbour(string line, int index, int step)
    {
        for (var i = index + step; i >= 0 && i < line.Length; i += step)
        {
            if (GetJoining(line[i]) != Joining.Transparent)
            {
                return i;
            }
        }

        return -1;
    }

    private static Joining GetJoining(char c)
    {
        if (_formsByLetter.TryGetValue(c, out var forms))
        {
            return forms.Length switch
            {
                DUAL_JOINING_FORM_COUNT => Joining.Dual,
                RIGHT_JOINING_FORM_COUNT => Joining.Right,
                _ => Joining.None,
            };
        }

        if (c is TATWEEL or ZERO_WIDTH_JOINER)
        {
            return Joining.Causing;
        }

        return CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark
            ? Joining.Transparent
            : Joining.None;
    }
}
