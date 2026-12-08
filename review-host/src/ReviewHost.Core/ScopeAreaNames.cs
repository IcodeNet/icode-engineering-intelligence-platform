// Reads the area names that a pull request declares for the prHygiene.scope check: from the "Scope" section of the description and from the
// "Affected areas" field of a linked issue. Both texts are untrusted: nothing here uses a regular expression, every list and string has a cap, and
// invisible characters are removed first.

using System.Text;

namespace ReviewHost.Core;

/// <summary>
/// Pure text reading for the <c>prHygiene.scope</c> check. An <b>area name</b> is a word of the policy's <c>templates.areas</c> map, such as <c>web</c> or
/// <c>api</c>. A pull request declares areas by writing their names, one per line or separated by commas, with list bullets and backticks around a name
/// ignored. A name is never matched loosely: it equals an area of the policy (case ignored) or it is unknown.
/// </summary>
public static class ScopeAreaNames
{
    /// <summary>The text GitHub writes into an issue body for an issue form field that was left empty.</summary>
    public const string NoResponseText = "_No response_";

    /// <summary>The heading (without the <c>###</c>) of the issue form field that lists the affected areas.</summary>
    public const string IssueAreasHeading = "Affected areas";

    /// <summary>
    /// The text under the <c>### Affected areas</c> heading of an issue body, or null when the body has no such heading. The heading must be level 3
    /// (GitHub writes each issue form field under a <c>###</c> heading), its words are compared with white space folded and case ignored, a heading inside
    /// a code fence does not count, and the section ends at the next heading of level 1 to 3. HTML comments and invisible characters are removed first. The
    /// text is cut to <see cref="PrHygieneLimits.MaxIssueAreasChars"/> characters and <see cref="PrHygieneLimits.MaxIssueAreasLines"/> lines, and
    /// the empty-field text <see cref="NoResponseText"/> is dropped, so an empty field gives an empty string.
    /// </summary>
    public static string? ExtractIssueSection(string? issueBody)
    {
        if (string.IsNullOrEmpty(issueBody))
            return null;
        var text = TextNormaliser.StripHtmlComments(TextNormaliser.StripInvisibleCharacters(issueBody));
        var inFence = false;
        var found = false;
        var lines = 0;
        var sb = new StringBuilder();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue; // a fence line is never a heading and never an area name
            }
            if (!inFence && HeadingLevel(line, out var headingText) is var level and > 0)
            {
                if (found && level <= 3)
                    break;
                if (!found && level == 3 && string.Equals(Fold(headingText), IssueAreasHeading, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    continue;
                }
            }
            if (!found || trimmed.Length == 0 || string.Equals(trimmed, NoResponseText, StringComparison.OrdinalIgnoreCase))
                continue;
            if (lines >= PrHygieneLimits.MaxIssueAreasLines || sb.Length + trimmed.Length + 1 > PrHygieneLimits.MaxIssueAreasChars)
                break;
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(trimmed);
            lines++;
        }
        return found ? sb.ToString() : null;
    }

    /// <summary>
    /// The area names written in <paramref name="lines"/>: each line is split at commas, a list bullet (<c>-</c>, <c>*</c> or <c>+</c>) at the start of a line and
    /// a pair of backticks around a name are removed, a Markdown heading line and a code block (its fence lines and the lines inside) are skipped, white space inside a name is folded to one space, and the empty-field text is skipped. Names are kept in
    /// the order written, without repeats (case ignored), at most <see cref="PrHygieneLimits.MaxDeclaredNames"/>; <paramref name="truncated"/> is true when more were written.
    /// </summary>
    public static IReadOnlyList<string> Parse(IEnumerable<string> lines, out bool truncated)
    {
        truncated = false;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inFence = false;
        foreach (var rawLine in lines)
        {
            var line = TextNormaliser.StripInvisibleCharacters(rawLine).Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue; // a code fence line is never an area name, and neither is the text inside the fence
            }
            if (inFence)
                continue;
            if (HeadingLevel(line, out _) > 0)
                continue; // a heading inside the section (such as "### Notes") is not an area name
            if (line.Length > 1 && (line[0] is '-' or '*' or '+') && char.IsWhiteSpace(line[1]))
                line = line[1..];
            foreach (var part in line.Split(','))
            {
                var name = Fold(part);
                if (name.Length >= 2 && name[0] == '`' && name[^1] == '`')
                    name = Fold(name[1..^1]);
                if (name.Length == 0 || string.Equals(name, NoResponseText, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!seen.Add(name))
                    continue;
                if (names.Count >= PrHygieneLimits.MaxDeclaredNames)
                {
                    truncated = true;
                    return names;
                }
                names.Add(name);
            }
        }
        return names;
    }

    /// <summary>The names in an <c>Affected areas</c> section returned by <see cref="ExtractIssueSection"/>.</summary>
    public static IReadOnlyList<string> ParseSection(string? section, out bool truncated)
    {
        truncated = false;
        return string.IsNullOrEmpty(section) ? Array.Empty<string>() : Parse(section.Split('\n'), out truncated);
    }

    /// <summary>The level (1 to 6) of a Markdown heading line and its text, or 0 for any other line. Up to three spaces, then <c>#</c>s, then a space or tab.</summary>
    private static int HeadingLevel(string line, out string text)
    {
        text = "";
        var i = 0;
        while (i < line.Length && i < 4 && line[i] == ' ')
            i++;
        if (i > 3)
            return 0;
        var start = i;
        while (i < line.Length && line[i] == '#')
            i++;
        var level = i - start;
        if (level is < 1 or > 6 || (i < line.Length && line[i] != ' ' && line[i] != '\t'))
            return 0;
        var heading = line[i..].Trim();
        var closing = heading.TrimEnd('#');
        if (closing.Length < heading.Length && (closing.Length == 0 || closing.EndsWith(' ') || closing.EndsWith('\t')))
            heading = closing.Trim();
        text = heading;
        return level;
    }

    /// <summary>Folds every run of white space to one space and trims the ends.</summary>
    internal static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length);
        var pending = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                pending = sb.Length > 0;
                continue;
            }
            if (pending)
                sb.Append(' ');
            pending = false;
            sb.Append(c);
        }
        return sb.ToString();
    }
}
