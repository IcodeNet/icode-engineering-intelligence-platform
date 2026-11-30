using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Skills.AstMetrics;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Measures the maximum nesting depth of control structures in added diff lines.
/// Deep nesting correlates with bugs and maintenance difficulty (SonarQube, CodeScene).
/// </summary>
public sealed class NestingDepthAnalyzer : IDimensionAnalyzer
{
    public string Name => "NestingDepth";

    private const int DefaultHighThreshold = 6;

    public DimensionResult Analyze(ReviewContext context)
    {
        if (AstMetricsCache.HasMetrics)
        {
            var astMax = AstMetricsCache.MaxNestingDepth;
            var astRaw = NormalizeToUnit(astMax, DefaultHighThreshold);
            var astFindings = new List<Finding>();
            if (astMax >= DefaultHighThreshold)
            {
                astFindings.AddRange(AstFindingBuilder.BuildFindings(
                    "PrRisk-NestingDepth",
                    $"Maximum nesting depth is {astMax}; threshold is {DefaultHighThreshold}.",
                    "Function `{0}` has nesting depth {1}.",
                    f => f.MaxNestingDepth));
                if (astFindings.Count == 0)
                    astFindings.Add(new Finding
                    {
                        Id = "PrRisk-NestingDepth", Severity = Severity.Minor, Rule = "PrRisk",
                        Message = $"Maximum nesting depth is {astMax}; threshold is {DefaultHighThreshold}.",
                        File = "", Category = "Risk",
                        Suggestion = "Extract deeply nested logic into helper functions.", Confidence = 0.9,
                        RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-NestingDepth")
                    });
            }
            return new DimensionResult
            {
                Dimension = Name, RawScore = astRaw, Weight = 1.0,
                Level = DeriveLevel(astRaw),
                Summary = AstFindingBuilder.BuildSummary($"Max nesting depth: {astMax} (AST).", f => f.MaxNestingDepth),
                Findings = astFindings
            };
        }

        var (maxDepth, perFile) = ComputeMaxNestingDepthWithLocations(context.UnifiedDiff);
        var rawScore = NormalizeToUnit(maxDepth, DefaultHighThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        var topFiles = perFile
            .Where(f => !string.IsNullOrEmpty(f.File) && f.MaxDepth >= DefaultHighThreshold)
            .OrderByDescending(f => f.MaxDepth)
            .Take(3)
            .ToList();

        if (maxDepth >= DefaultHighThreshold)
        {
            foreach (var f in topFiles)
            {
                findings.Add(new Finding
                {
                    Id = "PrRisk-NestingDepth",
                    Severity = Severity.Minor,
                    Rule = "PrRisk",
                    Message = $"Maximum nesting depth in added code is {maxDepth}; threshold is {DefaultHighThreshold}. " +
                              $"This file reaches depth {f.MaxDepth}.",
                    File = f.File,
                    Line = f.Line > 0 ? f.Line : null,
                    Category = "Risk",
                    Suggestion = "Extract deeply nested logic into helper functions to improve readability and testability.",
                    Confidence = 0.6,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-NestingDepth")
                });
            }

            if (topFiles.Count == 0)
            {
                findings.Add(new Finding
                {
                    Id = "PrRisk-NestingDepth",
                    Severity = Severity.Minor,
                    Rule = "PrRisk",
                    Message = $"Maximum nesting depth in added code is {maxDepth}; threshold is {DefaultHighThreshold}.",
                    File = "",
                    Category = "Risk",
                    Suggestion = "Extract deeply nested logic into helper functions to improve readability and testability.",
                    Confidence = 0.6,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-NestingDepth")
                });
            }
        }

        var allTop = perFile
            .Where(f => !string.IsNullOrEmpty(f.File))
            .OrderByDescending(f => f.MaxDepth)
            .Take(3)
            .ToList();
        var locationParts = allTop.Select(f =>
        {
            var loc = f.Line > 0 ? $" (line {f.Line})" : "";
            return $"`{f.File}`{loc} (depth {f.MaxDepth})";
        }).ToList();
        var baseSummary = $"Max nesting depth: {maxDepth} (proxy).";
        var summary = locationParts.Count > 0
            ? $"{baseSummary} Top: {string.Join(", ", locationParts)}."
            : baseSummary;

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = 1.0,
            Level = level,
            Summary = summary,
            Findings = findings
        };
    }

    internal readonly record struct FileNestingScore(string File, int Line, int MaxDepth);

    internal static (int MaxDepth, List<FileNestingScore> PerFile) ComputeMaxNestingDepthWithLocations(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return (0, []);

        var globalMaxDepth = 0;
        var currentDepth = 0;
        string currentFile = "";
        int newLineNum = 0;
        var fileData = new Dictionary<string, (int MaxDepth, int Line)>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (line.StartsWith("+++ "))
            {
                var path = line.Length > 4 ? line[4..].Trim() : "";
                currentFile = path.StartsWith("a/") || path.StartsWith("b/") ? path[2..] : path;
                currentDepth = 0;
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
                    var code = line[1..];
                    foreach (var ch in code)
                    {
                        if (ch == '{')
                        {
                            currentDepth++;
                            if (currentDepth > globalMaxDepth)
                                globalMaxDepth = currentDepth;

                            if (!string.IsNullOrEmpty(currentFile))
                            {
                                if (fileData.TryGetValue(currentFile, out var existing))
                                {
                                    if (currentDepth > existing.MaxDepth)
                                        fileData[currentFile] = (currentDepth, newLineNum);
                                }
                                else
                                {
                                    fileData[currentFile] = (currentDepth, newLineNum);
                                }
                            }
                        }
                        else if (ch == '}')
                        {
                            currentDepth = Math.Max(0, currentDepth - 1);
                        }
                    }
                }
                newLineNum++;
            }
        }

        var perFile = fileData
            .Select(kv => new FileNestingScore(kv.Key, kv.Value.Line, kv.Value.MaxDepth))
            .ToList();
        return (globalMaxDepth, perFile);
    }
}
