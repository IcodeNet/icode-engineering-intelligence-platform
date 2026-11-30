using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class RiskUnknownsAnalyzer : IDimensionAnalyzer
{
    public string Name => "RiskUnknowns";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var normalizedPaths = context.ChangedFiles.Select(NormalizePath).ToList();

        var hasTestChange = normalizedPaths.Any(p => MatchesAnyIndicator(p, config.TestPathIndicators));
        var hasSourceChange = normalizedPaths.Any(IsLikelySourcePath) && !hasTestChange;
        var sourceFilesWithoutTest = hasSourceChange
            ? normalizedPaths.Where(p => IsLikelySourcePath(p) && !MatchesAnyIndicator(p, config.TestPathIndicators)).ToList()
            : new List<string>();
        var criticalPathFiles = config.CriticalPathPrefixes.Count > 0
            ? normalizedPaths.Where(p => MatchesAnyPrefix(p, config.CriticalPathPrefixes)).ToList()
            : new List<string>();
        var deletePathPrefixes = GetPathPrefixesWithDeletes(context.UnifiedDiff, config.WarnIfDeletesUnderPaths);
        var hasSensitiveDelete = deletePathPrefixes.Count > 0;

        var signals = (hasSensitiveDelete ? 1 : 0) + (sourceFilesWithoutTest.Count > 0 ? 1 : 0) + (criticalPathFiles.Count > 0 ? 1 : 0);
        var rawScore = signals > 0 ? Math.Clamp(signals / 3.0, 0.0, 1.0) : 0.0;
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (signals > 0)
        {
            var reasons = new List<string>();
            if (deletePathPrefixes.Count > 0)
                reasons.Add($"Sensitive deletes under: {string.Join(", ", deletePathPrefixes.Select(p => "`" + p + "`"))}");
            if (criticalPathFiles.Count > 0)
                reasons.Add($"Critical path(s) touched: {string.Join(", ", criticalPathFiles.Take(5).Select(f => "`" + f + "`"))}{(criticalPathFiles.Count > 5 ? " (+" + (criticalPathFiles.Count - 5) + " more)" : "")}");
            if (sourceFilesWithoutTest.Count > 0)
                reasons.Add($"Source changed without test change: {string.Join(", ", sourceFilesWithoutTest.Take(5).Select(f => "`" + f + "`"))}{(sourceFilesWithoutTest.Count > 5 ? " (+" + (sourceFilesWithoutTest.Count - 5) + " more)" : "")}");

            var firstFile = criticalPathFiles.FirstOrDefault()
                ?? sourceFilesWithoutTest.FirstOrDefault()
                ?? "";
            var message = "Risk unknowns: " + string.Join(" ", reasons) + ".";
            findings.Add(new Finding
            {
                Id = "PrRisk-RiskUnknowns",
                Severity = Severity.Info,
                Rule = "PrRisk",
                Message = message,
                File = firstFile,
                Category = "Risk",
                Suggestion = "Call out unknowns explicitly in the PR and add targeted validation steps.",
                Confidence = 0.75,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-RiskUnknowns")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = config.Weights.RiskUnknowns,
            Level = level,
            Summary = signals > 0 ? $"{signals} risk unknown(s) detected." : "No risk unknowns detected.",
            Findings = findings
        };
    }

    private static bool HasDeletesUnderPath(string unifiedDiff, string pathPrefix)
    {
        var prefix = pathPrefix + "/";
        string? currentFile = null;
        foreach (var line in unifiedDiff.Split('\n'))
        {
            if (line.StartsWith("--- a/"))
                currentFile = line["--- a/".Length..].Trim();
            else if (line.StartsWith("-") && !line.StartsWith("---") && currentFile != null)
            {
                var normalized = currentFile.Replace('\\', '/');
                if (normalized.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static List<string> GetPathPrefixesWithDeletes(string? unifiedDiff, IReadOnlyList<string> pathPrefixes)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(unifiedDiff))
            return result;
        foreach (var pathPrefix in pathPrefixes)
        {
            if (string.IsNullOrWhiteSpace(pathPrefix))
                continue;
            var prefix = pathPrefix.Replace('\\', '/').TrimEnd('/');
            if (HasDeletesUnderPath(unifiedDiff, prefix))
                result.Add(prefix);
        }
        return result;
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
