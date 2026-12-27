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
/// One pull request that last changed some of the lines this change edits or removes, found with <c>git blame</c> at the merge base: its number and how
/// many of the traced lines it accounts for. Only the number comes from the commit message; no other text of the pull request is kept.
/// </summary>
public sealed record BlamedPullRequest(int Number, int Lines);

/// <summary>
/// The pull requests that last changed the lines this change edits or removes, most lines first (the first one most likely brought in the changed code),
/// and how many lines were traced with <c>git blame</c>.
/// </summary>
public sealed record ChangedLinesBlame(IReadOnlyList<BlamedPullRequest> Items, int TracedLines);

/// <summary>
/// The related pull requests of a run, in list order, the repository (<c>owner/name</c>) their links point to, or null for no links, the GitHub server
/// of those links (validated again with <see cref="RelatedPullRequestsMarkdown.ServerUrl"/> when a link is built), and the pull requests that last changed
/// the edited or removed lines (<see cref="Blame"/>, null when none was found). A number in <see cref="Blame"/> is not repeated in <see cref="Items"/>.
/// </summary>
public sealed record RelatedPullRequestList(
    string? Repository,
    IReadOnlyList<RelatedPullRequest> Items,
    string ServerUrl = RelatedPullRequestsMarkdown.DefaultServerUrl,
    ChangedLinesBlame? Blame = null);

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
        foreach (var c in TextNormaliser.StripInvisibleCharacters(title))
        {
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
        return flat.Length == 0 ? NoTitle : MarkdownText.Escape(flat);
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

    /// <summary>The words that mark the first pull request of the changed-lines list.</summary>
    public const string MostLikelyText = "most likely brought in the changed code";

    /// <summary>
    /// One line of the changed-lines list: the linked number and how many of the traced lines it last changed, with <see cref="MostLikelyText"/> on the
    /// first line. Only the number comes from git; every other word is fixed text.
    /// </summary>
    public static string BlameLine(string? repository, BlamedPullRequest pr, int tracedLines, bool first, string? serverUrl = DefaultServerUrl)
    {
        var number = pr.Number.ToString(CultureInfo.InvariantCulture);
        var url = PullRequestUrl(repository, pr.Number, serverUrl);
        var reference = url == null ? $"#{number}" : $"[#{number}]({url})";
        var mark = first ? $" · {MostLikelyText}" : "";
        var noun = tracedLines == 1 ? "line" : "lines";
        return string.Create(CultureInfo.InvariantCulture, $"- {reference}{mark} · last changed {pr.Lines} of the {tracedLines} {noun} checked");
    }

    /// <summary>
    /// Appends the section, with a blank line after it, when <paramref name="related"/> has an item in either list: first the pull requests that last
    /// changed the edited or removed lines, then those that touched the same files or modules. Appends nothing otherwise.
    /// </summary>
    public static void AppendSection(List<string> lines, RelatedPullRequestList? related)
    {
        if (related == null)
            return;
        var blamed = related.Blame?.Items.Take(MaxItems).ToList() ?? [];
        var items = related.Items.Take(MaxItems).ToList();
        if (blamed.Count == 0 && items.Count == 0)
            return;
        lines.Add("<details>");
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"<summary><strong>Related pull requests ({blamed.Count + items.Count})</strong></summary>"));
        lines.Add("");
        if (blamed.Count > 0)
        {
            lines.Add("Pull requests that last changed the lines this change edits or removes, found with `git blame` (which names the commit that last changed each line) at the point where this branch started, most lines first. Only the number is shown. Read from the git history, not by AI.");
            lines.Add("");
            for (var i = 0; i < blamed.Count; i++)
                lines.Add(BlameLine(related.Repository, blamed[i], related.Blame!.TracedLines, i == 0, related.ServerUrl));
            lines.Add("");
        }
        if (items.Count > 0)
        {
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"Pull requests merged into the base branch in the last {WindowDays} days that touched the same files or modules as this change, most shared files first, then most shared modules, then the most recent. Read from the git history, not by AI."));
            lines.Add("");
            foreach (var pr in items)
                lines.Add(Line(related.Repository, pr, related.ServerUrl));
            lines.Add("");
        }
        lines.Add("</details>");
        lines.Add("");
    }
}
