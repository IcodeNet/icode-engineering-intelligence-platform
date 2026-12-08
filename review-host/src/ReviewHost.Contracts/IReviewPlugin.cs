namespace ReviewHost.Contracts;

/// <summary>
/// Plugin contract: returns structured findings.
/// </summary>
public interface IReviewPlugin
{
    string Name { get; }
    IReadOnlyList<Finding> Run(ReviewContext context);
}

/// <summary>
/// Context passed to plugins (ChangedFiles, UnifiedDiff).
/// </summary>
public sealed record ReviewContext
{
    public required string RepoRoot { get; init; }
    public IReadOnlyList<string> ChangedFiles { get; init; } = Array.Empty<string>();
    /// <summary>Full unified diff (base..head) when base/head refs are available.</summary>
    public string? UnifiedDiff { get; init; }
    /// <summary>Path to policy.yml so plugins can load their section.</summary>
    public string? PolicyPath { get; init; }
    /// <summary>
    /// Where the repository policy of the run came from (<c>EIP_POLICY_SOURCE</c>): <c>base</c>, <c>head</c> or <c>head-fallback</c>, or null for a run outside the workflow.
    /// Policy text that is sent to a model as maintainer guidance (<c>ai.pathNotes</c>) is used only when the pull request does not control the policy.
    /// </summary>
    public string? PolicySource { get; init; }
    /// <summary>The repository policy file of the run (the repository layer before the base and organisation layers are merged), or null or empty when there is none.</summary>
    public string? RepositoryPolicyPath { get; init; }
    /// <summary>
    /// The base commit of the pull request (<c>EIP_BASE_SHA</c>), or null for a run without one. A check that reads a file as the pull request started from it
    /// (the repository's own pull request template) reads it at this commit, never from the checkout.
    /// </summary>
    public string? BaseSha { get; init; }
    /// <summary>PR title when running in CI (from EIP_PR_TITLE).</summary>
    public string? PrTitle { get; init; }
    /// <summary>PR body/description when running in CI (from EIP_PR_BODY).</summary>
    public string? PrBody { get; init; }
    /// <summary>Full work-item context when fetchFullContext enabled and Azure DevOps available (title, description, parent, related, comments).</summary>
    public LinkedWorkItemSummary? LinkedWorkItemSummary { get; init; }
    /// <summary>
    /// The issues the pull request closes, as the host read them from the GitHub REST API for the <c>prHygiene.linkedIssue</c> rule and the issue source of
    /// <c>prHygiene.scope</c>; null when the host did not look (neither is on, or the run has no pull request title). Holds no token and no issue title or body;
    /// of the body only the text under its "Affected areas" heading.
    /// </summary>
    public LinkedIssueLookup? LinkedIssues { get; init; }
    /// <summary>
    /// Every path the pull request changes, as git reports it, before the file filter (binary, oversized and deleted files stay) and before <c>paths.exclude</c>:
    /// a renamed file by its new path, a deleted file by its old one. Null when the host did not list them (a run without base and head commits); the
    /// <c>prHygiene.scope</c> check then reads <see cref="ChangedFiles"/>.
    /// </summary>
    public IReadOnlyList<string>? PullRequestPaths { get; init; }
    /// <summary>
    /// The changed files before <c>paths.exclude</c> removed any, or null when none was removed. Checks that must still see an excluded
    /// path (<c>SecretScan</c> and SARIF ingest) read <see cref="AllChangedFiles"/>.
    /// </summary>
    public IReadOnlyList<string>? ChangedFilesBeforeExclusion { get; init; }
    /// <summary>The unified diff before <c>paths.exclude</c> removed any file, or null when none was removed. Read through <see cref="FullUnifiedDiff"/>.</summary>
    public string? UnifiedDiffBeforeExclusion { get; init; }
    /// <summary>Every changed file, <c>paths.exclude</c> not applied. Equal to <see cref="ChangedFiles"/> when no path was excluded.</summary>
    public IReadOnlyList<string> AllChangedFiles => ChangedFilesBeforeExclusion ?? ChangedFiles;
    /// <summary>The whole unified diff, <c>paths.exclude</c> not applied. Equal to <see cref="UnifiedDiff"/> when no path was excluded.</summary>
    public string? FullUnifiedDiff => UnifiedDiffBeforeExclusion ?? UnifiedDiff;
    /// <summary>Changed files that plugins skipped because they were not safe to read. Shared by every plugin of a run; the host reports one combined note.</summary>
    public SafeReadSkips ReadSkips { get; init; } = new();
    /// <summary>Where the checks record that their analysis was limited (a cap reached, a part skipped, a time limit hit, an input cut). Shared by every plugin of a run; the host writes them to <c>report.md</c> and <c>run-summary.json</c>.</summary>
    public AnalysisLimits Limits { get; init; } = new();
    /// <summary>Where the AI plugin records what its call used (tokens, redaction counts, prompt hash). Shared by every plugin of a run.</summary>
    public AiAuditSink AiAudit { get; init; } = new();
}

/// <summary>One work item reference (id, title, type, state, description snippet).</summary>
public sealed record WorkItemRef(int Id, string? Title, string? Type, string? State, string? DescriptionSnippet);

/// <summary>Related or parent work item (id, title, link type).</summary>
public sealed record RelatedWorkItemRef(int Id, string? Title, string? LinkType);

/// <summary>One work item comment (text snippet, author, created).</summary>
public sealed record WorkItemCommentRef(string? TextSnippet, string? Author, DateTimeOffset? Created);

/// <summary>Aggregated context for work items linked from the PR (for plugins and future AI).</summary>
public sealed record LinkedWorkItemSummary
{
    /// <summary>Primary work items parsed from PR (e.g. AB#123).</summary>
    public IReadOnlyList<WorkItemRef> Primary { get; init; } = [];
    /// <summary>Parent work items (e.g. parent of a task).</summary>
    public IReadOnlyList<RelatedWorkItemRef> Parents { get; init; } = [];
    /// <summary>Related work items (siblings, related, etc.).</summary>
    public IReadOnlyList<RelatedWorkItemRef> Related { get; init; } = [];
    /// <summary>Recent comments across primary items (capped, truncated).</summary>
    public IReadOnlyList<WorkItemCommentRef> RecentComments { get; init; } = [];
    /// <summary>When not empty, some work item data was truncated; user should be aware (e.g. more linked items or comments than limits).</summary>
    public IReadOnlyList<string> TruncationWarnings { get; init; } = [];
}
