using System.Globalization;
using System.Text;

namespace ReviewHost.Core;

/// <summary>
/// The one place that normalises untrusted text before it is redacted, matched or escaped. The order on every path is: normalise (<see cref="StripFormatCharacters"/>),
/// then redact, then escape. A secret split by an invisible character still reads as the secret but matches no pattern, so the invisible characters go first.
/// </summary>
public static class TextNormaliser
{
    /// <summary>
    /// Removes every Unicode format character (category Cf): zero-width space, joiners and non-joiners, the word joiner U+2060, the soft hyphen U+00AD, the byte order mark U+FEFF,
    /// the bidirectional controls (U+061C, U+200E, U+200F, U+202A to U+202E, U+2066 to U+2069) and the characters outside the Basic Multilingual Plane of the same category (the tag characters).
    /// Everything else, including line breaks and unpaired surrogates, is kept. Text without such a character is returned as the same instance.
    /// </summary>
    public static string StripFormatCharacters(string? text)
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
                drop = Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format;
            }
            else
            {
                drop = IsBidiControl(text[i]) || char.GetUnicodeCategory(text[i]) == UnicodeCategory.Format;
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
        c is '؜' or '‎' or '‏' or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩');
}
