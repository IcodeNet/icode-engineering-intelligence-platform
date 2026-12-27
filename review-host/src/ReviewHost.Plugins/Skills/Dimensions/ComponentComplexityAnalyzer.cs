using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class ComponentComplexityAnalyzer : IDimensionAnalyzer
{
    public string Name => "ComponentComplexity";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var normalizedPaths = context.ChangedFiles.Select(NormalizePath).ToList();
        var componentFilesTouched = normalizedPaths.Count(p => MatchesAnyIndicator(p, config.ComponentPathIndicators));

        var (conditionalCount, branchingCount, _) = AnalyzeDiffComplexitySignals(context.UnifiedDiff);
        // Only add diff complexity when at least one component file is touched; otherwise 0 component files => low component complexity
        var score = componentFilesTouched * 3 + (componentFilesTouched > 0 ? conditionalCount + branchingCount : 0);
        var threshold = config.WarnIfComponentComplexityOver;
        var rawScore = NormalizeToUnit(score, threshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (score > threshold)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-ComponentComplexity",
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"Component complexity signal is {score}; threshold is {threshold}.",
                File = "",
                Category = "Risk",
                Suggestion = "Focus review on heavily changed components and split UI logic into smaller units where possible.",
                Confidence = 0.85,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-ComponentComplexity")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = config.Weights.ComponentComplexity,
            Level = level,
            Summary = $"{componentFilesTouched} component file(s), complexity signal {score}.",
            Findings = findings
        };
    }

    internal static (int Conditional, int Branching, int CyclomaticProxy) AnalyzeDiffComplexitySignals(string? unifiedDiff)
    {
        var (c, b, proxy, _) = AnalyzeDiffComplexitySignalsWithLocations(unifiedDiff);
        return (c, b, proxy);
    }

    /// <summary>
    /// Parses unified diff and returns complexity totals plus per-file/line contributions
    /// so callers can attach findings to specific locations (industry practice: link to file:line).
    /// </summary>
    internal static (int Conditional, int Branching, int CyclomaticProxy, IReadOnlyList<CyclomaticContribution> Contributions) AnalyzeDiffComplexitySignalsWithLocations(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return (0, 0, 1, Array.Empty<CyclomaticContribution>());

        var contributions = new List<CyclomaticContribution>();
        var conditional = 0;
        var branching = 0;
        string currentFile = "";
        int newLineNum = 0;

        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (line.StartsWith("+++ "))
            {
                var path = line.Length > 4 ? line[4..].Trim() : "";
                currentFile = path.StartsWith("a/") || path.StartsWith("b/") ? path[2..] : path;
                continue;
            }

            if (line.StartsWith("@@ "))
            {
                var match = System.Text.RegularExpressions.Regex.Match(line, @"@@\s+-?\d+,?\d*\s+\+(\d+),?\d*\s+@@");
                newLineNum = match.Success && int.TryParse(match.Groups[1].Value, out var n) ? n : 1;
                continue;
            }

            if (line.StartsWith(' ') || line.StartsWith('+'))
            {
                if (line.StartsWith('+') && !line.StartsWith("+++"))
                {
                    var code = line[1..];
                    var c = CountMatches(code, @"\bif\b|\belse\s+if\b|\bswitch\b|\?\s*[^:]*\s*:");
                    var b = CountMatches(code, @"\bcase\b|\bcatch\b|\breturn\b|\bthrow\b|\bbreak\b|\bcontinue\b");
                    c += CountMatches(code, @"&&|\|\|");
                    conditional += c;
                    branching += b;
                    if (!string.IsNullOrEmpty(currentFile) && (c > 0 || b > 0))
                        contributions.Add(new CyclomaticContribution(currentFile, newLineNum, c, b));
                }
                newLineNum++;
            }
        }

        var cyclomaticProxy = conditional + branching + 1;
        return (conditional, branching, cyclomaticProxy, contributions);
    }

    internal readonly record struct CyclomaticContribution(string File, int Line, int Conditional, int Branching)
    {
        public int Total => Conditional + Branching;
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
