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

        var sourceFilesWithoutTest = SourceFilesWithoutTest(normalizedPaths, config.TestPathIndicators);
        var criticalPathFiles = normalizedPaths.Where(p => MatchesAnyPrefix(p, config.CriticalPathPrefixes)).ToList();
        var deletePathPrefixes = GetPathPrefixesWithDeletes(context.UnifiedDiff, config.WarnIfDeletesUnderPaths);
        var hasSensitiveDelete = deletePathPrefixes.Count > 0;

        var signals = (hasSensitiveDelete ? 1 : 0) + (sourceFilesWithoutTest.Count > 0 ? 1 : 0) + (criticalPathFiles.Count > 0 ? 1 : 0);
        var rawScore = signals > 0 ? Math.Clamp(signals / 3.0, 0.0, 1.0) : 0.0;
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (signals > 0)
            findings.Add(BuildFinding(deletePathPrefixes, criticalPathFiles, sourceFilesWithoutTest));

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

    // The changed source files, when the pull request changes no test file; none when it changes a test.
    private static List<string> SourceFilesWithoutTest(List<string> paths, IReadOnlyList<string> testIndicators)
    {
        if (paths.Any(p => MatchesAnyIndicator(p, testIndicators)))
            return new List<string>();
        return paths.Where(IsLikelySourcePath).ToList();
    }

    private static Finding BuildFinding(List<string> deletePathPrefixes, List<string> criticalPathFiles, List<string> sourceFilesWithoutTest)
    {
        var reasons = new List<string>();
        if (deletePathPrefixes.Count > 0)
            reasons.Add($"Sensitive deletes under: {string.Join(", ", deletePathPrefixes.Select(p => "`" + p + "`"))}");
        if (criticalPathFiles.Count > 0)
            reasons.Add($"Critical path(s) touched: {FirstFiveWithRest(criticalPathFiles)}");
        if (sourceFilesWithoutTest.Count > 0)
            reasons.Add($"Source changed without test change: {FirstFiveWithRest(sourceFilesWithoutTest)}");

        return new Finding
        {
            Id = "PrRisk-RiskUnknowns",
            Severity = Severity.Info,
            Rule = "PrRisk",
            Message = "Risk unknowns: " + string.Join(" ", reasons) + ".",
            File = criticalPathFiles.FirstOrDefault() ?? sourceFilesWithoutTest.FirstOrDefault() ?? "",
            Category = "Risk",
            Suggestion = "Call out unknowns explicitly in the PR and add targeted validation steps.",
            Confidence = 0.75,
            RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-RiskUnknowns")
        };
    }

    // The first five files as code spans, then "(+N more)" when there are more.
    private static string FirstFiveWithRest(List<string> files) =>
        string.Join(", ", files.Take(5).Select(f => "`" + f + "`")) + (files.Count > 5 ? " (+" + (files.Count - 5) + " more)" : "");

    private static List<string> GetPathPrefixesWithDeletes(string? unifiedDiff, IReadOnlyList<string> pathPrefixes)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(unifiedDiff))
            return result;
        var headers = ChangeWalkthroughBuilder.ReadHeaders(unifiedDiff);
        foreach (var pathPrefix in pathPrefixes)
        {
            if (string.IsNullOrWhiteSpace(pathPrefix))
                continue;
            var prefix = pathPrefix.Replace('\\', '/').TrimEnd('/');
            if (HasDeletesUnderPath(headers, prefix))
                result.Add(prefix);
        }
        return result;
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
