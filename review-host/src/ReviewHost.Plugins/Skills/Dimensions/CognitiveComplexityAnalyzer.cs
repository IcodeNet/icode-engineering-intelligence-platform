using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// SonarSource-style cognitive complexity: weights nested control flow higher than flat branching.
/// Each nesting level adds an incremental penalty, making deeply nested conditions score higher
/// than the same number of flat if-statements.
/// </summary>
public sealed class CognitiveComplexityAnalyzer : IDimensionAnalyzer
{
    public string Name => "CognitiveComplexity";

    private const int DefaultThreshold = 60;

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var policyThreshold = config.WarnIfCyclomaticComplexityOver;
        if (policyThreshold <= 0)
            policyThreshold = 30;
        var thresholdForLevel = Math.Max(policyThreshold, 60);
        var thresholdForFinding = policyThreshold;

        if (AstMetricsCache.HasMetrics)
        {
            var total = AstMetricsCache.TotalCognitiveComplexity;
            var rawScore = NormalizeToUnit(total, thresholdForLevel);
            // A finding exists only for a function whose own complexity is over the per-function limit; the PR total scores the dimension and appears in the summary.
            var limit = config.WarnIfFunctionCognitiveOver;
            var offenders = AstFindingBuilder.Offenders(AstMetricsCache.Metrics, f => f.CognitiveComplexity, limit);
            return new DimensionResult
            {
                Dimension = Name, RawScore = rawScore, Weight = 1.5,
                Level = DeriveLevel(rawScore),
                Summary = AstFindingBuilder.BuildSummary(
                    $"Cognitive complexity: PR total {total} (AST, scored against {thresholdForLevel}).", offenders, f => f.CognitiveComplexity, limit),
                Findings = AstFindingBuilder.BuildFindings(
                    "PrRisk-CognitiveComplexity", offenders, f => f.CognitiveComplexity, limit, "cognitive complexity {0}")
            };
        }

        var (score, perFile) = ComputeCognitiveComplexityWithLocations(context.UnifiedDiff);
        var rs = NormalizeToUnit(score, thresholdForLevel);
        var level = DeriveLevel(rs);
        var f2 = new List<Finding>();

        var topFiles = perFile
            .OrderByDescending(x => x.Score)
            .Take(3)
            .Where(x => !string.IsNullOrEmpty(x.File))
            .ToList();

        if (score > thresholdForFinding)
        {
            foreach (var f in topFiles)
                f2.Add(new Finding
                {
                    Id = "PrRisk-CognitiveComplexity", Severity = Severity.Minor, Rule = "PrRisk",
                    Message = $"Cognitive complexity of added code is {score}; threshold is {thresholdForFinding}. This file contributes {f.Score} cognitive complexity.",
                    File = f.File, Line = f.Line > 0 ? f.Line : null, Category = "Risk",
                    Suggestion = "Reduce nesting and extract complex conditions into well-named helper functions.", Confidence = 0.6,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-CognitiveComplexity")
                });
            if (topFiles.Count == 0) f2.Add(MakeFallback(score, thresholdForFinding));
        }

        var locationParts = topFiles.Select(f =>
        {
            var loc = f.Line > 0 ? $" (line {f.Line})" : "";
            return $"`{f.File}`{loc} ({f.Score})";
        }).ToList();
        var baseSummary = $"Cognitive complexity: {score} (proxy, threshold {thresholdForFinding}).";
        var summary = locationParts.Count > 0
            ? $"{baseSummary} Top: {string.Join(", ", locationParts)}."
            : baseSummary;

        return new DimensionResult
        {
            Dimension = Name, RawScore = rs, Weight = 1.5, Level = level,
            Summary = summary, Findings = f2
        };
    }

    private static Finding MakeFallback(int value, int threshold) => new()
    {
        Id = "PrRisk-CognitiveComplexity", Severity = Severity.Minor, Rule = "PrRisk",
        Message = $"Cognitive complexity is high ({value}); threshold is {threshold}.",
        File = "", Category = "Risk",
        Suggestion = "Reduce nesting and extract complex conditions into well-named helper functions.", Confidence = 0.6,
        RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-CognitiveComplexity")
    };

    internal readonly record struct FileCognitiveScore(string File, int Line, int Score);

    internal static (int Total, List<FileCognitiveScore> PerFile) ComputeCognitiveComplexityWithLocations(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return (0, []);

        var total = 0;
        var nestingLevel = 0;
        string currentFile = "";
        int newLineNum = 0;
        var fileScores = new Dictionary<string, (int Score, int FirstLine)>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (line.StartsWith("+++ "))
            {
                var path = line.Length > 4 ? line[4..].Trim() : "";
                currentFile = path.StartsWith("a/") || path.StartsWith("b/") ? path[2..] : path;
                nestingLevel = 0;
                continue;
            }

            if (line.StartsWith("@@ "))
            {
                var match = Regex.Match(line, @"@@\s+-?\d+,?\d*\s+\+(\d+),?\d*\s+@@");
                newLineNum = match.Success && int.TryParse(match.Groups[1].Value, out var n) ? n : 1;
                continue;
            }

            if (line.StartsWith(' ') || line.StartsWith('+'))
            {
                if (line.StartsWith('+') && !line.StartsWith("+++"))
                {
                    var code = line[1..].TrimStart();
                    var lineScore = 0;

                    var branchKeywords = CountMatches(code, @"\bif\b|\belse\s+if\b|\bfor\b|\bforeach\b|\bwhile\b|\bdo\b|\bswitch\b");
                    if (branchKeywords > 0)
                        lineScore += branchKeywords * (1 + nestingLevel);

                    lineScore += CountMatches(code, @"&&|\|\|");
                    total += lineScore;

                    if (lineScore > 0 && !string.IsNullOrEmpty(currentFile))
                    {
                        if (fileScores.TryGetValue(currentFile, out var existing))
                            fileScores[currentFile] = (existing.Score + lineScore, existing.FirstLine);
                        else
                            fileScores[currentFile] = (lineScore, newLineNum);
                    }
                }

                foreach (var ch in line[1..])
                {
                    if (ch == '{') nestingLevel++;
                    else if (ch == '}') nestingLevel = Math.Max(0, nestingLevel - 1);
                }
                newLineNum++;
            }
        }

        var perFile = fileScores
            .Select(kv => new FileCognitiveScore(kv.Key, kv.Value.FirstLine, kv.Value.Score))
            .ToList();
        return (total, perFile);
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
