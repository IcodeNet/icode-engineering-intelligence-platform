using System.Text;

namespace ReviewHost.Core;

/// <summary>
/// Escapes untrusted text (finding messages, file paths, policy-supplied rule ids) before it is written into
/// Markdown that GitHub renders. Escaped text shows the original characters and cannot create links, images,
/// tables, HTML or comments.
/// </summary>
public static class MarkdownText
{
    private const string Special = "\\`*_{}[]()#+!|~";

    /// <summary>Escapes inline text. Newlines become spaces; <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c> and <c>@</c> are HTML-encoded, so a finding cannot @-mention a user or team. Bare URLs are left as they are.</summary>
    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length + 8);
        var previousWasBreak = false;
        foreach (var c in text)
        {
            if (c is '\r' or '\n' or '\t' || char.IsControl(c))
            {
                if (!previousWasBreak)
                    sb.Append(' ');
                previousWasBreak = true;
                continue;
            }
            previousWasBreak = false;
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '@': sb.Append("&#64;"); break;
                default:
                    if (Special.Contains(c))
                        sb.Append('\\');
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Escapes text for a table cell. Pipes are escaped and newlines collapse, so a cell cannot end its row.</summary>
    public static string EscapeTableCell(string? text) => Escape(text);

    /// <summary>
    /// Wraps text in a code span whose fence is longer than any backtick run inside it. Newlines collapse to spaces.
    /// Code spans render their content literally, so nothing else is escaped.
    /// </summary>
    public static string CodeSpan(string? text)
    {
        var flat = Flatten(text);
        if (flat.Length == 0)
            return "";
        var longest = 0;
        var run = 0;
        foreach (var c in flat)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        var fence = new string('`', longest + 1);
        var pad = flat[0] == '`' || flat[^1] == '`' ? " " : "";
        return fence + pad + flat + pad + fence;
    }

    /// <summary>
    /// Returns an absolute http(s) URL that is safe as a Markdown link destination, or null when the value is not one.
    /// </summary>
    public static string? SafeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;
        return uri.AbsoluteUri
            .Replace("(", "%28", StringComparison.Ordinal)
            .Replace(")", "%29", StringComparison.Ordinal)
            .Replace("<", "%3C", StringComparison.Ordinal)
            .Replace(">", "%3E", StringComparison.Ordinal);
    }

    /// <summary>Percent-encodes each segment of a slash-separated path.</summary>
    public static string EncodePath(string path) =>
        string.Join("/", path.Split('/').Select(Uri.EscapeDataString));

    private static string Flatten(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length);
        var previousWasBreak = false;
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                if (!previousWasBreak)
                    sb.Append(' ');
                previousWasBreak = true;
                continue;
            }
            previousWasBreak = false;
            sb.Append(c);
        }
        return sb.ToString();
    }
}
