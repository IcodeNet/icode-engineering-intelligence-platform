using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Builds findings and summary text from AST function metrics.
/// Used by all complexity dimension analyzers that support AST mode.
/// </summary>
internal static class AstFindingBuilder
{
    /// <summary>
    /// Creates per-function findings for the top N functions by the given metric selector.
    /// Each finding points to the function's file and start line.
    /// </summary>
    public static List<Finding> BuildFindings(
        string findingId,
        string overallMessage,
        string perFunctionTemplate,
        Func<FunctionMetrics, int> selector,
        int maxFindings = 3)
    {
        var findings = new List<Finding>();
        var top = AstMetricsCache.TopBy(selector, maxFindings);

        foreach (var f in top)
        {
            findings.Add(new Finding
            {
                Id = findingId,
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"{overallMessage} {string.Format(perFunctionTemplate, f.FunctionName, selector(f))}",
                File = f.File,
                Line = f.StartLine,
                Category = "Risk",
                Suggestion = "Consider reducing complexity and introducing smaller functions with focused tests.",
                Confidence = 0.9,
                RuleDocUrl = PrRiskRuleDocs.GetUrl(findingId)
            });
        }

        return findings;
    }

    /// <summary>
    /// Builds a summary string showing the top functions by a metric, with file and line.
    /// </summary>
    public static string BuildSummary(
        string baseSummary,
        Func<FunctionMetrics, int> selector,
        int maxFunctions = 3)
    {
        var top = AstMetricsCache.TopBy(selector, maxFunctions);
        if (top.Count == 0)
            return baseSummary;

        var refs = top.Select(f =>
            $"`{f.File}:{f.FunctionName}` (line {f.StartLine}, {selector(f)})");
        return $"{baseSummary} Top functions: {string.Join(", ", refs)}.";
    }
}
