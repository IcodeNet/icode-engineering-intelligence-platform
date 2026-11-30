namespace ReviewHost.Core;

/// <summary>
/// Suggested reviewer entry for routing.json (PRD §8.3, §15.1.4).
/// Either login (user) or team (org/team) is set; both can be used by the workflow.
/// </summary>
public sealed record SuggestedReviewer
{
    public string? Login { get; init; }
    public string? Team { get; init; }
}

/// <summary>
/// Result of CODEOWNERS-based routing for the PR (optional artefact).
/// </summary>
public sealed record RoutingResult
{
    public IReadOnlyList<SuggestedReviewer> SuggestedReviewers { get; init; } = Array.Empty<SuggestedReviewer>();
}
