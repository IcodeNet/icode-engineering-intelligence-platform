using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class FilesTouchedAnalyzer : IDimensionAnalyzer
{
    public string Name => "FilesTouched";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var count = context.ChangedFiles.Count;
        var threshold = config.WarnIfChangedFilesOver;
        var rawScore = NormalizeToUnit(count, threshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (count > threshold)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-ChangedFilesOver",
                Severity = Severity.Info,
                Rule = "PrRisk",
                Message = $"PR changes {count} file(s); threshold is {threshold}. Consider splitting.",
                File = "",
                Category = "Risk",
                Suggestion = "Consider splitting into smaller PRs for easier review.",
                Confidence = 1.0,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-ChangedFilesOver")
            });
        }

        var lineCount = 0;
        if (!string.IsNullOrEmpty(context.UnifiedDiff))
        {
            lineCount = context.UnifiedDiff.Split('\n').Length;
            if (lineCount > config.WarnIfDiffLinesOver)
            {
                findings.Add(new Finding
                {
                    Id = "PrRisk-DiffLinesOver",
                    Severity = Severity.Info,
                    Rule = "PrRisk",
                    Message = $"PR diff has {lineCount} lines; threshold is {config.WarnIfDiffLinesOver}. Consider splitting.",
                    File = "",
                    Category = "Risk",
                    Suggestion = "Consider splitting into smaller PRs.",
                    Confidence = 1.0,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-DiffLinesOver")
                });
            }
        }

        foreach (var pathPrefix in config.WarnIfDeletesUnderPaths)
        {
            if (string.IsNullOrWhiteSpace(pathPrefix))
                continue;
            var prefix = pathPrefix.Replace('\\', '/').TrimEnd('/');
            if (!string.IsNullOrEmpty(context.UnifiedDiff) && HasDeletesUnderPath(context.UnifiedDiff, prefix))
            {
                findings.Add(new Finding
                {
                    Id = "PrRisk-DeletesUnderPath",
                    Severity = Severity.Minor,
                    Rule = "PrRisk",
                    Message = $"PR deletes files under '{pathPrefix}'. Verify this is intentional.",
                    File = "",
                    Category = "Risk",
                    Suggestion = "Confirm deletions under sensitive paths are intended.",
                    Confidence = 1.0,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-DeletesUnderPath")
                });
                break;
            }
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = config.Weights.FilesTouched,
            Level = level,
            Summary = $"{count} file(s) changed, {lineCount} diff lines.",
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

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
