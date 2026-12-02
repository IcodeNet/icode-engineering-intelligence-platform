using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>
/// One merged pull request that touched the files or modules of the change under review: its number, its title as the merge commit gives it (untrusted text),
/// the commit time of the merge on the base branch, and how many of the changed files and modules it touched.
/// </summary>
public sealed record RelatedPullRequest(int Number, string Title, DateTimeOffset MergedAt, int SharedFiles, int SharedModules);

/// <summary>
/// The related pull requests of a run, in list order, the repository (<c>owner/name</c>) their links point to, or null for no links, and the GitHub server
/// of those links (validated again with <see cref="RelatedPullRequestsMarkdown.ServerUrl"/> when a link is built).
/// </summary>
public sealed record RelatedPullRequestList(string? Repository, IReadOnlyList<RelatedPullRequest> Items, string ServerUrl = RelatedPullRequestsMarkdown.DefaultServerUrl);

/// <summary>
/// Writes the collapsed "Related pull requests" section of <c>report.md</c>: at most <see cref="MaxItems"/> merged pull requests, each a link built from
/// the repository slug and the validated number, the escaped title, the merge date and the number of shared files. No URL is taken from text.
/// </summary>
public static class RelatedPullRequestsMarkdown
{
    /// <summary>The area of the analysis limits this section records.</summary>
    public const string LimitArea = "Report.RelatedPullRequests";

    /// <summary>At most this many pull requests are listed.</summary>
    public const int MaxItems = 5;

    /// <summary>A title is cut to this many characters before it is escaped.</summary>
    public const int TitleMax = 100;

    /// <summary>Only pull requests merged in this many days before the run are listed.</summary>
    public const int WindowDays = 90;

    /// <summary>The title shown when the merge commit gives none.</summary>
    public const string NoTitle = "(no title)";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // owner/name as GitHub allows them: an owner of letters, digits and single hyphens, a name of letters, digits, '.', '_' and '-'.
    private static readonly Regex RepositorySlug = new(
        @"^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}/[A-Za-z0-9._-]{1,100}$",
        RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>True when <paramref name="repository"/> is an <c>owner/name</c> slug that can go into a link as it is.</summary>
    public static bool IsValidRepository(string? repository)
    {
        if (string.IsNullOrEmpty(repository) || !RepositorySlug.IsMatch(repository))
            return false;
        var name = repository[(repository.IndexOf('/') + 1)..];
        return name != "." && name != "..";
    }

    /// <summary>The server of the links when <c>GITHUB_SERVER_URL</c> is missing or not valid.</summary>
    public const string DefaultServerUrl = "https://github.com";

    // A DNS host name: labels of letters, digits and inner hyphens, separated by single dots.
    private static readonly Regex HostName = new(
        @"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$",
        RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// The GitHub server of the links, from <c>GITHUB_SERVER_URL</c>: an absolute <c>https</c> URL with a host name, an optional port and no user
    /// information, path (a lone trailing slash is allowed), query or fragment, rebuilt from its parts as <c>https://host[:port]</c> in lower case.
    /// Any other value (white space included), and no value, gives <see cref="DefaultServerUrl"/>.
    /// </summary>
    public static string ServerUrl(string? value)
    {
        var text = value;
        if (string.IsNullOrEmpty(text) || text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return DefaultServerUrl;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.HostNameType != UriHostNameType.Dns
            || !HostName.IsMatch(uri.Host)
            || uri.UserInfo.Length > 0
            || uri.AbsolutePath != "/"
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
            return DefaultServerUrl;
        // The raw text must be exactly the parts, so nothing that Uri drops or normalises (such as "/./" or an empty "?" or "#") gets through.
        var withPort = string.Create(CultureInfo.InvariantCulture, $"https://{uri.Host}:{uri.Port}");
        var canonical = uri.IsDefaultPort ? "https://" + uri.Host : withPort;
        var bare = text.EndsWith('/') ? text[..^1] : text;
        var matches = string.Equals(bare, withPort, StringComparison.OrdinalIgnoreCase)
            || (uri.IsDefaultPort && string.Equals(bare, canonical, StringComparison.OrdinalIgnoreCase));
        return matches ? canonical.ToLowerInvariant() : DefaultServerUrl;
    }

    /// <summary>
    /// The pull request URL of this repository on <paramref name="serverUrl"/> (validated with <see cref="ServerUrl"/>), or null when the slug is not
    /// valid or the number is not positive.
    /// </summary>
    public static string? PullRequestUrl(string? repository, int number, string? serverUrl = DefaultServerUrl)
    {
        if (number <= 0 || !IsValidRepository(repository))
            return null;
        return string.Create(CultureInfo.InvariantCulture, $"{ServerUrl(serverUrl)}/{repository}/pull/{number}");
    }

    /// <summary>
    /// An untrusted title as inline text: format characters (such as a right-to-left override) go, control characters and runs of white space fold to one
    /// space, the text is cut to <see cref="TitleMax"/> characters with an ellipsis and then escaped with <see cref="MarkdownText.Escape"/>, so it cannot
    /// form a link, an image, HTML, a mention or a line of its own. An empty title is <see cref="NoTitle"/>.
    /// </summary>
    public static string TitleText(string? title)
    {
        var sb = new StringBuilder();
        var space = false;
        foreach (var c in title ?? "")
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
                sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        var flat = sb.ToString();
        if (flat.Length > TitleMax)
        {
            var cut = TitleMax - 1;
            // Never split a surrogate pair.
            if (char.IsHighSurrogate(flat[cut - 1]))
                cut--;
            flat = flat[..cut].TrimEnd() + "…";
        }
        return flat.Length == 0 ? NoTitle : BreakAutolinks(MarkdownText.Escape(flat));
    }

    /// <summary>The word joiner (U+2060): invisible; placed before an <c>&amp;#64;</c> it stops an e-mail address from becoming a link.</summary>
    public const char WordJoiner = '\u2060';

    private static readonly Regex SchemeSeparator = new("://", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex WwwPrefix = new(@"(?<![A-Za-z0-9])(www)\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex MailScheme = new(@"(?<![A-Za-z0-9])(mailto|xmpp):", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex IssueReference = new(@"(?<=\\)#(?=[0-9])", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex GhReference = new(@"(?<![A-Za-z0-9])(GH)-(?=[0-9])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);

    /// <summary>
    /// Breaks, in text that <see cref="MarkdownText.Escape"/> has escaped, everything GitHub would turn into a link or a reference. The text reads the same:
    /// <list type="bullet">
    /// <item>the colon of every <c>scheme://</c> is escaped (<c>https\://</c>), so no scheme forms a URL autolink;</item>
    /// <item>the dot of a <c>www.</c> that starts a word (any case) is escaped (<c>www\.</c>);</item>
    /// <item>the colon of a <c>mailto:</c> or <c>xmpp:</c> that starts a word is escaped, and a word joiner goes before every <c>&amp;#64;</c> (the escaped
    /// <c>@</c>), so an e-mail address is not linked;</item>
    /// <item>a word joiner goes between an escaped <c>\#</c> and a digit, and the hyphen of <c>GH-</c> before a digit is escaped, so the text cannot
    /// reference an issue or pull request.</item>
    /// </list>
    /// </summary>
    public static string BreakAutolinks(string escaped)
    {
        var text = SchemeSeparator.Replace(escaped, "\\://");
        text = WwwPrefix.Replace(text, m => m.Groups[1].Value + "\\.");
        text = MailScheme.Replace(text, m => m.Groups[1].Value + "\\:");
        text = text.Replace("&#64;", WordJoiner + "&#64;", StringComparison.Ordinal);
        text = IssueReference.Replace(text, "#" + WordJoiner);
        return GhReference.Replace(text, m => m.Groups[1].Value + "\\-");
    }

    /// <summary>One list line: the linked number, the title, the merge date (UTC) and the shared files, with the shared modules when no file is shared.</summary>
    public static string Line(string? repository, RelatedPullRequest pr, string? serverUrl = DefaultServerUrl)
    {
        var number = pr.Number.ToString(CultureInfo.InvariantCulture);
        var url = PullRequestUrl(repository, pr.Number, serverUrl);
        var reference = url == null ? $"#{number}" : $"[#{number}]({url})";
        var date = pr.MergedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var touched = string.Create(CultureInfo.InvariantCulture, $"touched {pr.SharedFiles} of these files");
        if (pr.SharedFiles == 0)
            touched += string.Create(CultureInfo.InvariantCulture, $", {pr.SharedModules} of these modules");
        return $"- {reference} {TitleText(pr.Title)} · merged {date} · {touched}";
    }

    /// <summary>Appends the section, with a blank line after it, when <paramref name="related"/> has an item. Appends nothing otherwise.</summary>
    public static void AppendSection(List<string> lines, RelatedPullRequestList? related)
    {
        if (related == null || related.Items.Count == 0)
            return;
        var items = related.Items.Take(MaxItems).ToList();
        lines.Add("<details>");
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"<summary><strong>Related pull requests ({items.Count})</strong></summary>"));
        lines.Add("");
        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"Pull requests merged into the base branch in the last {WindowDays} days that touched the same files or modules as this change, most shared files first, then most shared modules, then the most recent. Read from the git history, not by AI."));
        lines.Add("");
        foreach (var pr in items)
            lines.Add(Line(related.Repository, pr, related.ServerUrl));
        lines.Add("");
        lines.Add("</details>");
        lines.Add("");
    }
}
