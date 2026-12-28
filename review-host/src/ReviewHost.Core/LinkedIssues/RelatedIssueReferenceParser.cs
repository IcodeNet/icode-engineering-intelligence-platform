// Finds the issues that a pull request names without closing them ("Part of #12", "See #12", a #12 in a list item, fix/12-… as the branch), for the
// related issues list of report.md. Display only: the linked issue check reads closing references (LinkedIssueReferenceParser) and nothing here.

using System.Text;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>Where a related issue was named: the description, the branch name, or both.</summary>
[Flags]
public enum RelatedIssueSources
{
    None = 0,
    Description = 1,
    Branch = 2
}

/// <summary>One related issue of this repository: its number and where it was named.</summary>
public sealed record RelatedIssue(int Number, RelatedIssueSources Sources);

/// <summary>
/// Reads the related issues of a pull request, in this order: the references of the description that do not close an issue, then the issue number of the
/// branch name. Only issues of this repository count; an issue that the title or the description closes is left out, since the linked issue check reads it.
/// </summary>
/// <remarks>
/// Description forms, outside fenced code blocks, inline code and HTML comments, each followed by <c>#12</c>, <c>&lt;org&gt;/&lt;repo&gt;#12</c> of this
/// repository or this repository's issue URL on the run's server: <c>Part of</c>, <c>Related to</c>, <c>Relates to</c>, <c>Related</c>, <c>See</c>,
/// <c>See also</c>, <c>Ref</c>, <c>Refs</c>, <c>Reference</c> and <c>References</c>, in any case and with an optional colon. A list item (a line that starts
/// with <c>-</c>, <c>*</c>, <c>+</c> or <c>1.</c>) also counts every bare <c>#12</c> and <c>&lt;org&gt;/&lt;repo&gt;#12</c> in it. The branch name counts a number
/// at the start of a segment after a type prefix (<c>fix/12-rounding</c>), at its very start (<c>12-rounding</c>), or after <c>issue</c>, <c>issues</c> or
/// <c>gh</c> (<c>issue-12</c>, <c>feature/issues/12</c>, <c>gh-12</c>).
/// </remarks>
public static class RelatedIssueReferenceParser
{
    /// <summary>A branch name longer than this is not read.</summary>
    public const int MaxBranchLength = 255;

    /// <summary>A description longer than this is read only up to this many characters.</summary>
    public const int MaxBodyLength = 65_536;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private const string Target =
        @"(?:https?://(?<uhost>[A-Za-z0-9.:-]+)/(?<uowner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<urepo>[A-Za-z0-9._-]{1,100})/issues/(?<unum>[0-9]{1,9})" +
        @"|(?<owner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<repo>[A-Za-z0-9._-]{1,100})#(?<num>[0-9]{1,9})" +
        @"|#(?<bnum>[0-9]{1,9}))(?![\w/#-])";

    private static readonly Regex Keyword = new(
        @"(?<![\w-])(?:part\s+of|relate[sd]\s+to|related|see(?:\s+also)?|refs?|references?):?\s+" + Target,
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);

    private static readonly Regex ListItem = new(@"^\s{0,6}(?:[-*+]|[0-9]{1,3}[.)])\s+", RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex ListReference = new(
        @"(?<![\w/&#.-])(?:(?<owner>[A-Za-z0-9][A-Za-z0-9-]{0,38})/(?<repo>[A-Za-z0-9._-]{1,100}))?#(?<bnum>[0-9]{1,9})(?![\w/#-])",
        RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex Fence = new(@"^\s{0,3}(`{3,}|~{3,})(.*)$", RegexOptions.CultureInvariant, MatchTimeout);

    // A code span: a run of backticks, then text up to a run of the same length (CommonMark), across line breaks but not across a blank line.
    private static readonly Regex InlineCode = new(@"(?<!`)(`+)(?!`)(?:(?!\n[ \t]*\n).)*?(?<!`)\1(?!`)", RegexOptions.CultureInvariant | RegexOptions.Singleline, MatchTimeout);

    // A branch segment that names an issue: "12", "12-rounding", "issue-12", "issues_12", "gh-12".
    private static readonly Regex BranchSegment = new(@"^(?:(?<word>issues?|gh)[-_]?)?(?<num>[0-9]{1,9})(?:[-_.].*)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);

    /// <summary>
    /// The related issues, at most <paramref name="max"/>, and how many more were found. <paramref name="title"/> and <paramref name="body"/> are the pull
    /// request text, <paramref name="branch"/> its head branch (<c>GITHUB_HEAD_REF</c>), <paramref name="thisRepository"/> <c>&lt;org&gt;/&lt;repo&gt;</c> of
    /// the run and <paramref name="serverUrl"/> its <c>GITHUB_SERVER_URL</c>.
    /// </summary>
    public static (IReadOnlyList<RelatedIssue> Items, int BeyondCap) Parse(
        string? title, string? body, string? branch, string? thisRepository, string? serverUrl, int max)
    {
        var closing = LinkedIssueReferenceParser.Parse(LinkedIssueLookupRunner.ReferenceText(title, body), thisRepository, serverUrl)
            .Where(r => IsThisRepository(r.Repository, thisRepository))
            .Select(r => r.Number)
            .ToHashSet();
        var found = new List<RelatedIssue>();
        foreach (var number in DescriptionNumbers(body, thisRepository, serverUrl))
            Add(found, closing, number, RelatedIssueSources.Description);
        if (BranchNumber(branch) is { } branchNumber)
            Add(found, closing, branchNumber, RelatedIssueSources.Branch);
        var taken = found.Take(Math.Max(0, max)).ToList();
        return (taken, found.Count - taken.Count);
    }

    private static void Add(List<RelatedIssue> found, HashSet<int> closing, int number, RelatedIssueSources source)
    {
        if (closing.Contains(number))
            return;
        var index = found.FindIndex(r => r.Number == number);
        if (index < 0)
            found.Add(new RelatedIssue(number, source));
        else
            found[index] = found[index] with { Sources = found[index].Sources | source };
    }

    private static bool IsThisRepository(string? repository, string? thisRepository) =>
        repository == null || string.Equals(repository, thisRepository, StringComparison.OrdinalIgnoreCase);

    /// <summary>The issue numbers of this repository that the description names without closing them, in order, repeats included.</summary>
    internal static IEnumerable<int> DescriptionNumbers(string? body, string? thisRepository, string? serverUrl)
    {
        var serverAuthority = LinkedIssueReferenceParser.ServerAuthority(serverUrl);
        var numbers = new List<int>();
        try
        {
            foreach (var line in ProseText(body).Split('\n'))
            {
                var matches = Keyword.Matches(line).Concat(ListItem.IsMatch(line) ? ListReference.Matches(line) : Enumerable.Empty<Match>());
                numbers.AddRange(matches.OrderBy(m => m.Index).Select(m => NumberOf(m, thisRepository, serverAuthority)).OfType<int>());
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Keep what was found before the time-out.
        }
        return numbers;
    }

    /// <summary>The number of one match when it names an issue of this repository on the run's server, or null.</summary>
    private static int? NumberOf(Match m, string? thisRepository, string serverAuthority)
    {
        if (m.Groups["uhost"].Success && (!Ascii.IsValid(m.Groups["uhost"].ValueSpan)
            || !string.Equals(m.Groups["uhost"].Value, serverAuthority, StringComparison.OrdinalIgnoreCase)))
            return null;
        var (repository, number) = m.Groups["unum"].Success ? ($"{m.Groups["uowner"].Value}/{m.Groups["urepo"].Value}", m.Groups["unum"].Value)
            : m.Groups["num"].Success ? ($"{m.Groups["owner"].Value}/{m.Groups["repo"].Value}", m.Groups["num"].Value)
            : (m.Groups["owner"].Success ? $"{m.Groups["owner"].Value}/{m.Groups["repo"].Value}" : null, m.Groups["bnum"].Value);
        if (repository != null && (thisRepository == null || !IsThisRepository(repository, thisRepository)))
            return null;
        var value = int.Parse(number, System.Globalization.CultureInfo.InvariantCulture);
        return value < 1 ? null : value;
    }

    /// <summary>
    /// The description as prose: HTML comments, fenced code blocks (<c>```</c> or <c>~~~</c>) and inline code spans removed, line breaks as <c>\n</c>, cut to
    /// <see cref="MaxBodyLength"/> characters. The change type reads the words "no behaviour change" from the same text.
    /// </summary>
    public static string ProseText(string? body)
    {
        var text = TextNormaliser.StripHtmlComments(body).Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.Length > MaxBodyLength)
            text = text[..MaxBodyLength];
        var sb = new StringBuilder();
        string? fence = null;
        foreach (var line in text.Split('\n'))
        {
            var open = Fence.Match(line);
            if (fence == null && open.Success)
                fence = open.Groups[1].Value;
            else if (fence != null && IsClosingFence(open, fence))
                fence = null;
            else if (fence == null)
                sb.Append(line).Append('\n');
        }
        // A span is replaced by its line breaks only, so the lines around it stay lines of their own.
        return InlineCode.Replace(sb.ToString(), m => new string('\n', m.Value.Count(c => c == '\n')) + " ");
    }

    // A closing fence: the marker of the open fence, at least as long, with only spaces or tabs after it.
    private static bool IsClosingFence(Match line, string fence) =>
        line.Success && line.Groups[1].Value[0] == fence[0] && line.Groups[1].Length >= fence.Length && line.Groups[2].Value.Trim(' ', '\t').Length == 0;

    /// <summary>
    /// The branch name as untrusted text: null when it is missing, longer than <see cref="MaxBranchLength"/> or holds a control or format character or
    /// white space; otherwise the name without a leading <c>refs/heads/</c>.
    /// </summary>
    public static string? SafeBranch(string? branch)
    {
        if (string.IsNullOrEmpty(branch) || branch.Length > MaxBranchLength)
            return null;
        if (branch.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            return null;
        return branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch;
    }

    /// <summary>
    /// The issue number of the branch name, or null: the first segment that is a number (<c>12-rounding</c>) at the start of the name or after a type prefix
    /// such as <c>fix/</c>, or a segment that starts with <c>issue</c>, <c>issues</c> or <c>gh</c> and a number (<c>issue-12</c>).
    /// </summary>
    public static int? BranchNumber(string? branch)
    {
        if (SafeBranch(branch) is not { } name)
            return null;
        var segments = name.Split('/');
        try
        {
            for (var i = 0; i < segments.Length; i++)
            {
                var match = BranchSegment.Match(segments[i]);
                if (match.Success && (match.Groups["word"].Success || i == 0 || BranchPrefixes.IsTypeWord(segments[i - 1]) || IsIssueWord(segments[i - 1]))
                    && int.Parse(match.Groups["num"].Value, System.Globalization.CultureInfo.InvariantCulture) is > 0 and var number)
                    return number;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        return null;
    }

    private static bool IsIssueWord(string segment) =>
        segment.Equals("issue", StringComparison.OrdinalIgnoreCase) || segment.Equals("issues", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The type words that a branch name or a title starts with (<c>fix</c>, <c>feat</c>, <c>refactor</c> and the others), shared by the change type and the related issues.</summary>
public static class BranchPrefixes
{
    private static readonly HashSet<string> TypeWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "fix", "bugfix", "hotfix", "feat", "feature", "perf", "refactor", "docs", "doc", "test", "tests", "build", "ci", "chore", "deps", "style", "revert"
    };

    /// <summary>The type words, for the change type's own table to match.</summary>
    public static IReadOnlyCollection<string> All => TypeWords;

    /// <summary>True when <paramref name="segment"/> is a type word such as <c>fix</c> or <c>refactor</c>, in any case.</summary>
    public static bool IsTypeWord(string segment) => TypeWords.Contains(segment);
}
