using System.Globalization;

namespace ReviewHost.Core;

/// <summary>
/// The related issues of a pull request (<see cref="RelatedIssueReferenceParser"/>): the issues of this repository that the description or the branch name
/// names without closing them, at most <see cref="RelatedIssuesMarkdown.MaxItems"/>, how many more there were, the repository and server of the links, and
/// the line about a match by meaning. Every text is fixed or a validated number; no title, description or branch text is kept.
/// </summary>
public sealed record RelatedIssueList(
    IReadOnlyList<RelatedIssue> Items,
    int BeyondCap,
    string? Repository,
    string ServerUrl,
    string AiReading);

/// <summary>Writes the "Related issues" section of <c>report.md</c>, right after the change type line and switched with it (<c>report.changeType.enabled</c>).</summary>
public static class RelatedIssuesMarkdown
{
    public const string StartMarker = "<!-- eip-related-issues:start -->";
    public const string EndMarker = "<!-- eip-related-issues:end -->";

    /// <summary>At most this many related issues are listed.</summary>
    public const int MaxItems = 10;

    /// <summary>The line about a match by meaning when AI review is off.</summary>
    public const string AiOff = "Match by meaning: not checked (AI review is off).";

    /// <summary>The line about a match by meaning when AI review is on: the AI review does not yet look for issues the text does not name.</summary>
    public const string AiNotBuilt = "Match by meaning: not checked (the AI review does not look for issues that the text does not name).";

    /// <summary>
    /// Builds the list from the pull request text and branch name, or null when it names no related issue. <paramref name="serverUrl"/> is validated with
    /// <see cref="RelatedPullRequestsMarkdown.ServerUrl"/>, and the links are left out when <paramref name="repository"/> is not a valid <c>owner/name</c>.
    /// </summary>
    public static RelatedIssueList? Build(string? title, string? body, string? branch, string? repository, string? serverUrl, bool aiOn)
    {
        var (items, beyond) = RelatedIssueReferenceParser.Parse(title, body, branch, repository, serverUrl, MaxItems);
        if (items.Count == 0)
            return null;
        return new RelatedIssueList(items, beyond, RelatedPullRequestsMarkdown.IsValidRepository(repository) ? repository : null,
            RelatedPullRequestsMarkdown.ServerUrl(serverUrl), aiOn ? AiNotBuilt : AiOff);
    }

    /// <summary>One list line: the issue as a link (or plain <c>#12</c> without a repository) and where it was named.</summary>
    public static string ItemLine(RelatedIssue issue, string? repository, string serverUrl)
    {
        var number = issue.Number.ToString(CultureInfo.InvariantCulture);
        var reference = repository == null ? $"#{number}" : $"[#{number}]({RelatedPullRequestsMarkdown.ServerUrl(serverUrl)}/{repository}/issues/{number})";
        var where = issue.Sources switch
        {
            RelatedIssueSources.Description | RelatedIssueSources.Branch => "named in the description and the branch name",
            RelatedIssueSources.Branch => "from the branch name",
            _ => "named in the description",
        };
        return $"- {reference}, {where}";
    }

    /// <summary>Appends the section between its markers, with a blank line after it, when <paramref name="related"/> is set.</summary>
    public static void AppendSection(List<string> lines, RelatedIssueList? related)
    {
        if (related == null)
            return;
        var count = related.Items.Count + related.BeyondCap;
        lines.Add(StartMarker);
        lines.Add("<details>");
        lines.Add($"<summary><strong>Related issues: {count.ToString(CultureInfo.InvariantCulture)}</strong></summary>");
        lines.Add("");
        lines.AddRange(related.Items.Select(i => ItemLine(i, related.Repository, related.ServerUrl)));
        if (related.BeyondCap > 0)
            lines.Add($"- and {related.BeyondCap.ToString(CultureInfo.InvariantCulture)} more, not listed");
        lines.Add("");
        lines.Add(related.AiReading);
        lines.Add("");
        lines.Add("These are the issues of this repository that the description names without closing them (`Part of #12`, `Related to #12`, `See #12`, `Refs #12`, or a `#12` in a list item) and the issue number in the branch name (`fix/12-…`, `issue-12`). Text in code blocks is not read. Issues that the pull request closes (`Fixes #12`) are for the linked issue check, not this list. It is for information only: it never adds a finding or affects the gate.");
        lines.Add("");
        lines.Add("</details>");
        lines.Add(EndMarker);
        lines.Add("");
    }
}
