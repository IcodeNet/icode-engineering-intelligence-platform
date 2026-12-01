namespace ReviewHost.Contracts;

/// <summary>
/// Marker for AI/reasoning plugins. Findings from every AI plugin are excluded from the gate,
/// whatever the policy says. <see cref="AIPluginNames"/> is the single source of truth for the names.
/// </summary>
public interface IAIReviewPlugin : IReviewPlugin
{
}

/// <summary>Names of all plugins that implement <see cref="IAIReviewPlugin"/>. AI findings never gate a merge.</summary>
public static class AIPluginNames
{
    public const string AICodeReview = "AICodeReview";
    public const string ReasoningStub = "ReasoningStub";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AICodeReview, ReasoningStub };

    public static bool IsAIPlugin(string? name) => name != null && All.Contains(name);
}
