using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Builds findings and summary text from AST function metrics.
/// Used by the complexity dimension analyzers that support AST mode.
/// A finding exists only for a function whose own value is above the per-function limit. The PR total is a property of the dimension, not of a function:
/// it scores the dimension and appears in the dimension summary, never in a finding message.
/// </summary>
internal static class AstFindingBuilder
{
    /// <summary>Most function findings one dimension reports. The summary says how many more functions are over the limit.</summary>
    public const int MaxFunctionFindings = 5;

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

    /// <summary>
    /// One finding for each of the first <see cref="MaxFunctionFindings"/> functions in <paramref name="offenders"/> (see <see cref="Offenders"/>).
    /// Each points to the function's file and start line. The message states the function's own value and the limit per function:
    /// <c>Function `Name` has &lt;value text&gt;; the limit per function is N.</c> <paramref name="valueText"/> is a format with <c>{0}</c> for the value,
    /// for example <c>cyclomatic complexity {0}</c>.
    /// </summary>
    public static List<Finding> BuildFindings(
        string findingId,
        IReadOnlyList<FunctionMetrics> offenders,
        Func<FunctionMetrics, int> selector,
        int limit,
        string valueText,
        string suggestion = "Consider reducing complexity and introducing smaller functions with focused tests.")
    {
        var findings = new List<Finding>();
        foreach (var f in offenders.Take(MaxFunctionFindings))
        {
            findings.Add(new Finding
            {
                Id = findingId,
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"Function `{f.FunctionName}` has {string.Format(valueText, selector(f))}; the limit per function is {limit}.",
                File = f.File,
                Line = f.StartLine,
                Category = "Risk",
                Suggestion = suggestion,
                Confidence = 0.9,
                RuleDocUrl = PrRiskRuleDocs.GetUrl(findingId)
            });
        }

        return findings;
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
