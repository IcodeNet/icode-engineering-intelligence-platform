using System.Globalization;
using System.Text;

namespace ReviewHost.Core;

/// <summary>
/// The one place that normalises untrusted text before it is redacted, matched or escaped. The order on every path is: normalise (<see cref="StripInvisibleCharacters"/>,
/// and <see cref="StripUnsafeCharacters"/> where the text must stay on one line), then redact, then escape. A secret split by an invisible character still reads as the
/// secret but matches no pattern, so the invisible characters go first. Both methods, and <see cref="IsUnsafeForMessage"/>, share the character classes defined here.
/// </summary>
public static class TextNormaliser
{
    /// <summary>
    /// Removes the characters that are invisible or reorder text, so that they cannot split a secret:
    /// every Unicode format character (category Cf: zero-width space, joiners, the word joiner U+2060, the soft hyphen U+00AD, the byte order mark U+FEFF,
    /// the bidirectional controls and the tag characters outside the Basic Multilingual Plane); the invisible characters of other categories
    /// (U+034F, U+115F, U+1160, U+17B4, U+17B5, U+180B to U+180F, U+2800, U+3164, U+FE00 to U+FE0F, U+FFA0, U+FFFC and U+E0100 to U+E01EF);
    /// and the control characters other than tab, line feed, carriage return and NEL (U+0085): the C0 controls, U+007F and the other C1 controls U+0080 to U+009F.
    /// NEL is a line break, so it is kept like line feed: deleting it would join the tokens on either side, and regular expressions read it as white space and a word break.
    /// Everything else, including line breaks and unpaired surrogates, is kept. Text without such a character is returned as the same instance.
    /// </summary>
    public static string StripInvisibleCharacters(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";

        StringBuilder? sb = null;
        var i = 0;
        while (i < text.Length)
        {
            var width = 1;
            bool drop;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && Rune.TryCreate(text[i], text[i + 1], out var rune))
            {
                width = 2;
                drop = Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format || rune.Value is >= 0xE0100 and <= 0xE01EF;
            }
            else
            {
                drop = IsInvisible(text[i]);
            }

            if (drop)
            {
                sb ??= new StringBuilder(text.Length).Append(text, 0, i);
            }
            else
            {
                sb?.Append(text, i, width);
            }
            i += width;
        }

        return sb?.ToString() ?? text;
    }

    /// <summary>
    /// Removes characters that can disguise or reshape a policy or scanner string and keeps it on one line: every control character (C0, U+007F and C1,
    /// including tab and the line breaks) becomes a space, and the format characters of the Basic Multilingual Plane (bidirectional controls, zero-width
    /// characters, byte order mark) and the line and paragraph separators are dropped. The text is not shortened. A null or empty value gives an empty string.
    /// Callers that also need the supplementary format characters and the other invisible characters removed run <see cref="StripInvisibleCharacters"/> first.
    /// </summary>
    public static string StripUnsafeCharacters(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsControl(c))
                sb.Append(' ');
            else if (!IsUnsafeForMessage(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// True for a character that must not be echoed in a one-line message: a control character (C0, U+007F or C1), a format character (category Cf)
    /// or a line or paragraph separator. Surrogate halves are judged one by one, so a supplementary character is never matched here.
    /// </summary>
    public static bool IsUnsafeForMessage(char c)
    {
        if (char.IsControl(c))
            return true;
        return char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
    }

    /// <summary>The bidirectional controls, named so that the list stays explicit even though each one is also category Cf.</summary>
    public static bool IsBidiControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static bool IsInvisible(char c) =>
        IsBidiControl(c)
        || c is '\u034F' or '\u115F' or '\u1160' or '\u17B4' or '\u17B5' or (>= '\u180B' and <= '\u180F') or '\u2800' or '\u3164' or (>= '\uFE00' and <= '\uFE0F') or '\uFFA0' or '\uFFFC'
        || (char.IsControl(c) && c is not ('\t' or '\n' or '\r' or '\u0085'))
        || char.GetUnicodeCategory(c) == UnicodeCategory.Format;

    /// <summary>Removes HTML comments (<c>&lt;!-- ... --&gt;</c>), which pull request templates use for guidance, and folds CRLF line ends to LF. An unclosed comment runs to the end of the text.</summary>
    public static string StripHtmlComments(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var start = text.IndexOf("<!--", i, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(text, i, text.Length - i);
                break;
            }
            sb.Append(text, i, start - i);
            var end = text.IndexOf("-->", start + 4, StringComparison.Ordinal);
            if (end < 0)
                break;
            i = end + 3;
        }
        return sb.ToString().Replace("\r\n", "\n");
    }
}
