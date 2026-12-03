using System.Text;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>
/// Escapes untrusted text (finding messages, file paths, policy-supplied rule ids) before it is written into
/// Markdown that GitHub renders. Escaped text shows the original characters and cannot create links (written or automatic: URL,
/// <c>www.</c> and e-mail autolinks), references, images, tables, HTML or comments.
/// </summary>
public static class MarkdownText
{
    private const string Special = "\\`*_{}[]()#+!|~";

    /// <summary>The word joiner (U+2060): invisible; placed before an <c>&amp;#64;</c> it stops an e-mail address from becoming a link.</summary>
    public const char WordJoiner = '\u2060';

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex SchemeSeparator = new("://", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex WwwPrefix = new(@"(?<![A-Za-z0-9])(www)\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex MailScheme = new(@"(?<![A-Za-z0-9])(mailto|xmpp):", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex IssueReference = new(@"(?<=\\)#(?=[0-9])", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex GhReference = new(@"(?<![A-Za-z0-9])(GH)-(?=[0-9])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);

    /// <summary>
    /// Escapes inline text. Newlines become spaces; <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c> and <c>@</c> are HTML-encoded, so a finding cannot @-mention a user or team.
    /// Everything GitHub would turn into a link or a reference is then broken without changing how the text reads:
    /// <list type="bullet">
    /// <item>the colon of every <c>scheme://</c> is escaped (<c>https\://</c>), so no scheme forms a URL autolink;</item>
    /// <item>the dot of a <c>www.</c> that starts a word (any case) is escaped (<c>www\.</c>);</item>
    /// <item>the colon of a <c>mailto:</c> or <c>xmpp:</c> that starts a word is escaped, and a word joiner goes before every <c>&amp;#64;</c> (the escaped
    /// <c>@</c>), so an e-mail address is not linked;</item>
    /// <item>a word joiner goes between an escaped <c>\#</c> and a digit, and the hyphen of <c>GH-</c> before a digit is escaped, so the text cannot
    /// reference an issue or pull request.</item>
    /// </list>
    /// </summary>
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
        return BreakAutolinks(sb.ToString());
    }

    private static string BreakAutolinks(string escaped)
    {
        var text = SchemeSeparator.Replace(escaped, "\\://");
        text = WwwPrefix.Replace(text, m => m.Groups[1].Value + "\\.");
        text = MailScheme.Replace(text, m => m.Groups[1].Value + "\\:");
        text = text.Replace("&#64;", WordJoiner + "&#64;", StringComparison.Ordinal);
        text = IssueReference.Replace(text, "#" + WordJoiner);
        return GhReference.Replace(text, m => m.Groups[1].Value + "\\-");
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
