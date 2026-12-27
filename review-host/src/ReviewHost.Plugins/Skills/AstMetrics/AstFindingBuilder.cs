using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Builds findings and summary text from AST function metrics.
/// The complexity dimension analyzers that support AST mode use it for their summaries; <c>PrRiskSkill</c> uses it for the findings.
/// A finding exists only for a function whose own value is above a per-function limit, and one function has one finding that lists every limit it exceeds.
/// The PR total is a property of the dimension, not of a function: it scores the dimension and appears in the dimension summary, never in a finding message.
/// </summary>
internal static class AstFindingBuilder
{
    /// <summary>Most functions that get a finding in one run, and most functions one dimension summary lists. A dimension summary says how many more functions are over its limit.</summary>
    public const int MaxFunctionFindings = 5;

    /// <summary>Id of the finding for one function that is over at least one of its limits.</summary>
    public const string FunctionFindingId = "PrRisk-FunctionComplexity";

    /// <summary>A function nested deeper than this (depth 6 or more) is over its nesting limit.</summary>
    public const int NestingFunctionLimit = 5;

    /// <summary>
    /// The functions whose own <paramref name="selector"/> value is above <paramref name="limit"/>, highest value first.
    /// Equal values order by file, start line and name, so the result does not depend on the order of the input.
    /// </summary>
    public static List<FunctionMetrics> Offenders(IReadOnlyList<FunctionMetrics> metrics, Func<FunctionMetrics, int> selector, int limit)
    {
        return metrics
            .Where(f => selector(f) > limit)
            .OrderByDescending(selector)
            .ThenBy(f => f.File, StringComparer.Ordinal)
            .ThenBy(f => f.StartLine)
            .ThenBy(f => f.FunctionName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>One metric of a function with its per-function limit. <c>ValueText</c> is a format with <c>{0}</c> for the value.</summary>
    private sealed record MetricLimit(string Name, string ValueText, Func<FunctionMetrics, int> Selector, int Limit);

    /// <summary>
    /// The functions that are over at least one of their limits, as one finding each: the first <see cref="MaxFunctionFindings"/> functions, most over their limits first
    /// (the sum of each value's excess over its limit; equal sums order by file, start line and name). A dimension whose analyzer is switched off
    /// (<paramref name="isEnabled"/> is false for its name) takes no part. Each finding is at the function's file and start line, has the id
    /// <see cref="FunctionFindingId"/> and lists every metric that is over its limit:
    /// <c>Function `Name` is over its per-function limits: cyclomatic complexity 21 (limit 15); cognitive complexity 20 (limit 15).</c>
    /// The per-dimension scores and the tier are not affected: they come from the PR totals.
    /// </summary>
    public static List<Finding> BuildFunctionFindings(IReadOnlyList<FunctionMetrics> metrics, PrRiskConfig config, Func<string, bool> isEnabled, AnalysisLimits? limits = null)
    {
        var dimensions = new[]
        {
            new MetricLimit("CyclomaticComplexity", "cyclomatic complexity {0}", f => f.CyclomaticComplexity, config.WarnIfFunctionCyclomaticOver),
            new MetricLimit("CognitiveComplexity", "cognitive complexity {0}", f => f.CognitiveComplexity, config.WarnIfFunctionCognitiveOver),
            new MetricLimit("ConditionalLogic", "{0} conditional(s)", f => f.ConditionalCount, config.WarnIfFunctionConditionalOver),
            new MetricLimit("BranchingLogic", "{0} branch(es)", f => f.BranchingCount, config.WarnIfFunctionBranchingOver),
            new MetricLimit("NestingDepth", "nesting depth {0}", f => f.MaxNestingDepth, NestingFunctionLimit),
        }.Where(d => isEnabled(d.Name)).ToArray();

        var ranked = new List<(FunctionMetrics Function, int Excess, List<string> Parts, double Ratio)>();
        foreach (var f in metrics)
        {
            var parts = new List<string>();
            var excess = 0;
            var ratio = 0.0;
            foreach (var d in dimensions)
            {
                var value = d.Selector(f);
                if (value <= d.Limit)
                    continue;
                excess += value - d.Limit;
                ratio = Math.Max(ratio, (double)value / Math.Max(1, d.Limit));
                parts.Add($"{string.Format(d.ValueText, value)} (limit {d.Limit})");
            }

            if (parts.Count > 0)
                ranked.Add((f, excess, parts, ratio));
        }

        if (ranked.Count > MaxFunctionFindings)
            limits?.Record("PrRisk.FunctionComplexity", AnalysisLimitKinds.Cap, $"{ranked.Count} functions are over their per-function limits; findings are raised for the {MaxFunctionFindings} that are most over, and {ranked.Count - MaxFunctionFindings} more are not listed.", ranked.Count - MaxFunctionFindings);

        return ranked
            .OrderByDescending(r => r.Excess)
            .ThenBy(r => r.Function.File, StringComparer.Ordinal)
            .ThenBy(r => r.Function.StartLine)
            .ThenBy(r => r.Function.FunctionName, StringComparer.Ordinal)
            .Take(MaxFunctionFindings)
            .Select(r => new Finding
            {
                Id = FunctionFindingId,
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"Function `{r.Function.FunctionName}` is over its per-function limits: {string.Join("; ", r.Parts)}.",
                File = r.Function.File,
                Line = r.Function.StartLine,
                Category = "Risk",
                Suggestion = "Split the function into smaller functions with focused tests, and extract deeply nested logic into helpers.",
                Confidence = 0.9,
                OverLimitRatio = r.Ratio,
                RuleDocUrl = PrRiskRuleDocs.GetUrl(FunctionFindingId)
            })
            .ToList();
    }

    /// <summary>
    /// The dimension summary: <paramref name="baseSummary"/> (the PR total), then the functions over the limit with file, line and value,
    /// and how many more are over the limit than the findings list. With no function over the limit the summary says so.
    /// </summary>
    public static string BuildSummary(
        string baseSummary,
        IReadOnlyList<FunctionMetrics> offenders,
        Func<FunctionMetrics, int> selector,
        int limit)
    {
        if (offenders.Count == 0)
            return $"{baseSummary} No function is over the limit of {limit} per function.";

        var refs = offenders.Take(MaxFunctionFindings).Select(f =>
            $"`{f.File}:{f.FunctionName}` (line {f.StartLine}, {selector(f)})");
        var more = offenders.Count > MaxFunctionFindings
            ? $" {offenders.Count - MaxFunctionFindings} more function(s) over the limit are not listed."
            : "";
        return $"{baseSummary} Over the limit of {limit} per function: {string.Join(", ", refs)}.{more}";
    }
}
