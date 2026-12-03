using System.Globalization;
using System.Text;

namespace ReviewHost.Core;

/// <summary>
/// The one place that normalises untrusted text before it is redacted, matched or escaped. The order on every path is: normalise (<see cref="StripInvisibleCharacters"/>),
/// then redact, then escape. A secret split by an invisible character still reads as the secret but matches no pattern, so the invisible characters go first.
/// </summary>
public static class TextNormaliser
{
    /// <summary>
    /// Removes the characters that are invisible or reorder text, so that they cannot split a secret:
    /// every Unicode format character (category Cf: zero-width space, joiners, the word joiner U+2060, the soft hyphen U+00AD, the byte order mark U+FEFF,
    /// the bidirectional controls and the tag characters outside the Basic Multilingual Plane); the invisible characters of other categories
    /// (U+034F, U+115F, U+1160, U+17B4, U+17B5, U+180B to U+180F, U+2800, U+3164, U+FE00 to U+FE0F, U+FFA0, U+FFFC and U+E0100 to U+E01EF);
    /// and the C0 control characters other than tab, line feed and carriage return, with U+007F.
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

    /// <summary>The bidirectional controls, named so that the list stays explicit even though each one is also category Cf.</summary>
    public static bool IsBidiControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static bool IsInvisible(char c) =>
        IsBidiControl(c)
        || c is '\u034F' or '\u115F' or '\u1160' or '\u17B4' or '\u17B5' or (>= '\u180B' and <= '\u180F') or '\u2800' or '\u3164' or (>= '\uFE00' and <= '\uFE0F') or '\uFFA0' or '\uFFFC'
        || (c < ' ' && c is not ('\t' or '\n' or '\r')) || c == '\u007F'
        || char.GetUnicodeCategory(c) == UnicodeCategory.Format;
}
