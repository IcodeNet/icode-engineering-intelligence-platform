using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Detects modifications to public API surfaces, exported interfaces, and type contracts.
/// Interface changes carry backward-compatibility risk for downstream consumers.
/// </summary>
public sealed class InterfaceChangeRiskAnalyzer : IDimensionAnalyzer
{
    public string Name => "InterfaceChangeRisk";

    private const int DefaultThreshold = 5;

    private static readonly string InterfacePattern =
        @"\bpublic\s+(interface|class|record|enum|abstract\s+class|sealed\s+class)\b" +
        @"|\bexport\s+(interface|type|class|enum|function|const|default)\b" +
        @"|\bexport\s+\{" +
        @"|\b(public|protected)\s+(virtual|abstract|override)\s+" +
        @"|\bdef\s+\w+\s*\(";

    public DimensionResult Analyze(ReviewContext context)
    {
        var changeCount = CountInterfaceChanges(context.UnifiedDiff);
        var rawScore = NormalizeToUnit(changeCount, DefaultThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (changeCount >= DefaultThreshold)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-InterfaceChangeRisk",
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"PR modifies {changeCount} public interface/API surface(s); threshold is {DefaultThreshold}.",
                File = "",
                Category = "Risk",
                Suggestion = "Verify backward compatibility and update contract tests for modified public interfaces.",
                Confidence = 0.75,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-InterfaceChangeRisk")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = 1.3,
            Level = level,
            Summary = $"{changeCount} public interface/API change(s) detected.",
            Findings = findings
        };
    }

    internal static int CountInterfaceChanges(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return 0;

        var count = 0;
        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (!line.StartsWith('+') || line.StartsWith("+++"))
                continue;

            var code = line[1..];
            if (Regex.IsMatch(code, InterfacePattern, RegexOptions.IgnoreCase))
                count++;
        }
        return count;
    }
}
