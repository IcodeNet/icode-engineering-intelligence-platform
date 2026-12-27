namespace ReviewHost.Contracts;

/// <summary>What the host learned about one closing reference of the pull request (<c>Closes #123</c>) for the <c>prHygiene.linkedIssue</c> rule.</summary>
public enum LinkedIssueStatus
{
    /// <summary>GitHub answered 200 (OK): <see cref="LinkedIssueCheck.Issue"/> holds the state, the close reason, the labels and whether the number is a pull request.</summary>
    Read,
    /// <summary>GitHub answered 404 (not found) where that answer means the issue does not exist: in this repository, or in another one read with the <c>issues-token</c> secret.</summary>
    NotFound,
    /// <summary>GitHub answered 301 (moved permanently): the issue was transferred to another repository. The redirect is not followed.</summary>
    Moved,
    /// <summary>GitHub answered 410 (gone): issues are turned off in that repository.</summary>
    Disabled,
    /// <summary>The reference names a repository that is neither this one nor in <c>prHygiene.linkedIssue.allowedRepositories</c>. GitHub is not asked.</summary>
    OutsideAllowedRepositories,
    /// <summary>The issue could not be read (<see cref="LinkedIssueCheck.ReasonCode"/> says why). Not a finding: the check did not decide.</summary>
    NotChecked
}

/// <summary>
/// The facts of one issue that the checks need. Only these are kept: the title of the issue is never read, and of the body only the text under its
/// "Affected areas" heading is kept (<paramref name="AffectedAreas"/>). Nothing here is written to a finding message.
/// </summary>
/// <param name="IsOpen">True when GitHub's <c>state</c> is <c>open</c> (an issue closed and opened again included).</param>
/// <param name="StateReason">GitHub's <c>state_reason</c> as it came: <c>completed</c>, <c>not_planned</c>, <c>duplicate</c>, <c>reopened</c>, or null (an issue closed before GitHub recorded reasons).</param>
/// <param name="IsPullRequest">True when the number is a pull request (the answer has a <c>pull_request</c> field); GitHub numbers issues and pull requests in one sequence.</param>
/// <param name="Labels">The label names of the issue, used to look for <c>prHygiene.linkedIssue.requiredLabel</c> and, for the change type line (<c>report.changeType.enabled</c>), to read the type of the change and the severity of the issue fixed.</param>
/// <param name="AffectedAreas">The text under the <c>### Affected areas</c> heading of the issue body (the field that the issue forms of the <c>templates</c> policy section add), cut to 2,000 characters; null when the body has no such heading. Read only by the <c>prHygiene.scope</c> check, which takes the area names from it.</param>
public sealed record LinkedIssueFacts(bool IsOpen, string? StateReason, bool IsPullRequest, IReadOnlyList<string> Labels, string? AffectedAreas = null);

/// <summary>One closing reference and what the host learned about it.</summary>
/// <param name="Reference">The reference as messages show it: <c>#123</c> for this repository, <c>&lt;org&gt;/&lt;repo&gt;#123</c> for another one. Only letters, digits, <c>.</c>, <c>_</c>, <c>-</c>, <c>/</c> and <c>#</c>.</param>
/// <param name="InThisRepository">True when the issue is in the repository of the run.</param>
/// <param name="Status">The outcome of the lookup.</param>
/// <param name="Issue">The facts of the issue when <paramref name="Status"/> is <see cref="LinkedIssueStatus.Read"/>; otherwise null.</param>
/// <param name="ReasonCode">When <paramref name="Status"/> is <see cref="LinkedIssueStatus.NotChecked"/>, one of the reason codes of <c>LinkedIssueReasons</c> (for example <c>api-unavailable</c>); otherwise null.</param>
public sealed record LinkedIssueCheck(string Reference, bool InThisRepository, LinkedIssueStatus Status, LinkedIssueFacts? Issue = null, string? ReasonCode = null);

/// <summary>
/// The result of the host's lookup of the issues that the pull request closes, for the <c>prHygiene.linkedIssue</c> rule. The host reads the issues
/// before the checks run, so the token stays in the host and never reaches a plugin.
/// </summary>
public sealed record LinkedIssueLookup
{
    /// <summary>The closing references the host looked at, in their order in the title and description, at most the cap of the rule (5).</summary>
    public IReadOnlyList<LinkedIssueCheck> References { get; init; } = [];

    /// <summary>How many more closing references the text held beyond the cap; they were not read.</summary>
    public int ReferencesBeyondCap { get; init; }

    /// <summary>The number of distinct closing references in the title and description, those beyond the cap included.</summary>
    public int TotalReferences => References.Count + ReferencesBeyondCap;

    /// <summary>True when at least one closing reference was not read (a reason code, or beyond the cap), so the check could not decide for it.</summary>
    public bool AnyUndecided => ReferencesBeyondCap > 0 || References.Any(r => r.Status == LinkedIssueStatus.NotChecked);
}
