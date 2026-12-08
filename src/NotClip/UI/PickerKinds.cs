using System.Text.RegularExpressions;
using Avalonia.Media;
using NotClip.Core;

namespace NotClip.UI;

/// <summary>Tells the picker what a copied item is at a glance: a link, code, a path, a colour, an image or files.</summary>
internal static partial class PickerKinds
{
    private const string LINK = "Link";
    private const string CODE = "Code";
    private const string PATH = "Path";
    private const string COLOUR = "Colour";
    private const string EMAIL = "Email";
    private const int MAX_TAGGED_LENGTH = 2048;

    public static string? Tag(ClipboardSnapshot snapshot)
    {
        if (snapshot.Kind is not (ClipboardContentKind.Text or ClipboardContentKind.RichText))
        {
            return snapshot.KindLabel;
        }

        var text = snapshot.Text?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MAX_TAGGED_LENGTH)
        {
            return snapshot.KindLabel;
        }

        return ColourCode(text) is not null ? COLOUR
            : !text.Contains(' ') && Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? LINK
            : EmailPattern().IsMatch(text) ? EMAIL
            : !text.Contains('\n') && PathPattern().IsMatch(text) ? PATH
            : LooksLikeCode(text) ? CODE
            : snapshot.KindLabel;
    }

    public static IBrush? Swatch(ClipboardSnapshot snapshot) =>
        snapshot.Kind is ClipboardContentKind.Text or ClipboardContentKind.RichText
        && ColourCode(snapshot.Text?.Trim() ?? string.Empty) is { } colour ? new SolidColorBrush(colour) : null;

    // Only with the "#": a bare 123456 is far more often a code or a number than a colour. Read as everywhere else in
    // NotClip (ColorText): eight digits are RRGGBBAA, as design tools and CSS write them.
    private static Color? ColourCode(string text) =>
        HexPattern().IsMatch(text) && ColorText.TryParse(text, out var colour) ? colour : null;

    private static bool LooksLikeCode(string text)
    {
        var lines = text.Split('\n');
        var codeLines = lines.Count(line => CodeLinePattern().IsMatch(line));
        return codeLines > 0 && codeLines * 2 >= lines.Length;
    }

    [GeneratedRegex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")]
    private static partial Regex HexPattern();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[A-Za-z]{2,}$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^(?:[A-Za-z]:[\\/]|\\\\|~?/)[^\n<>|""?*]*$")]
    private static partial Regex PathPattern();

    // A keyword alone isn't enough ("let me know", "for the record"): the line must also carry code punctuation.
    [GeneratedRegex(@"[;{}]\s*$|=>|&&|\(\)|^\s*(?:public|private|internal|class|def|function|const|let|var|import|using|return|if|for|while|SELECT|INSERT|UPDATE)\b.*[;{}()=]")]
    private static partial Regex CodeLinePattern();
}
