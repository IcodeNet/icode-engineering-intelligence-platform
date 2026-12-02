namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Provides optional rule documentation URLs for PrRisk findings.
/// Set EIP_RULE_DOC_BASE_URL (e.g. https://wiki.myorg.com/eip-rules) to enable links; fragments are appended per rule.
/// </summary>
internal static class PrRiskRuleDocs
{
    private const string EnvBaseUrl = "EIP_RULE_DOC_BASE_URL";

    private static readonly Dictionary<string, string> IdToFragment = new(StringComparer.Ordinal)
    {
        ["PrRisk-CyclomaticComplexity"] = "#cyclomatic-complexity",
        ["PrRisk-CognitiveComplexity"] = "#cognitive-complexity",
        ["PrRisk-ConditionalLogic"] = "#conditional-logic",
        ["PrRisk-BranchingLogic"] = "#branching-logic",
        ["PrRisk-NestingDepth"] = "#nesting-depth",
        ["PrRisk-FunctionComplexity"] = "#function-complexity",
        ["PrRisk-ComponentComplexity"] = "#component-complexity",
        ["PrRisk-DataApiDependency"] = "#data-api-dependency",
        ["PrRisk-TestImpactGap"] = "#test-impact",
        ["PrRisk-RiskUnknowns"] = "#risk-unknowns",
        ["PrRisk-RiskScore"] = "#risk-score",
        ["PrRisk-ChangedFilesOver"] = "#files-touched",
        ["PrRisk-DiffLinesOver"] = "#diff-lines",
        ["PrRisk-DeletesUnderPath"] = "#deletes-under-path",
        ["PrRisk-OwnershipDispersion"] = "#ownership-dispersion",
        ["PrRisk-BlastRadius"] = "#blast-radius",
        ["PrRisk-HotspotChurn"] = "#hotspot-churn",
        ["PrRisk-DimensionSkipped"] = "#dimension-skipped",
        ["PrRisk-InterfaceChangeRisk"] = "#interface-change-risk",
    };

    /// <summary>Returns the rule doc URL for the given finding Id, or null if base URL is not configured.</summary>
    public static string? GetUrl(string findingId)
    {
        var baseUrl = Environment.GetEnvironmentVariable(EnvBaseUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return null;
        baseUrl = baseUrl.TrimEnd('#', '/');
        if (!IdToFragment.TryGetValue(findingId, out var fragment))
            return baseUrl;
        return baseUrl + fragment;
    }
}
