using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class TestImpactAnalyzer : IDimensionAnalyzer
{
    public string Name => "TestImpact";

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        var testExpectation = LoadTestExpectation(context);
        var normalizedPaths = context.ChangedFiles.Select(NormalizePath).ToList();
        var hasTestChange = normalizedPaths.Any(p => MatchesAnyIndicator(p, config.TestPathIndicators));
        // Only treat as "source that needs tests" when file is under watchPathPrefixes (if set), and looks like source
        var hasSourceChange = HasRelevantSourceChange(normalizedPaths, testExpectation) && !hasTestChange;
        var rawScore = hasSourceChange ? 1.0 : 0.0;
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (hasSourceChange)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-TestImpactGap",
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = "Source changes were detected without any matching test file changes.",
                File = "",
                Category = "TestDiscipline",
                Suggestion = "Add or update tests to cover newly changed logic and branch paths.",
                Confidence = 0.9,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-TestImpactGap")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = config.Weights.TestImpact,
            Level = level,
            Summary = hasSourceChange ? "Source changes without test changes detected." : "Test coverage appears aligned.",
            Findings = findings
        };
    }

    /// <summary>
    /// True when at least one changed file is "source we expect tests for":
    /// - If testExpectation has watchPathPrefixes, only files under those prefixes count.
    /// - Otherwise any IsLikelySourcePath file (backward compatible).
    /// </summary>
    private static bool HasRelevantSourceChange(IReadOnlyList<string> normalizedPaths, TestExpectationConfig? testExpectation)
    {
        var watchPrefixes = testExpectation?.WatchPathPrefixes ?? Array.Empty<string>();
        if (watchPrefixes.Count == 0)
            return normalizedPaths.Any(IsLikelySourcePath);
        return normalizedPaths.Any(p => IsLikelySourcePath(p) && MatchesAnyPrefix(p, watchPrefixes));
    }

    private static TestExpectationConfig? LoadTestExpectation(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return null;
        return PolicyLoader.LoadTestExpectation(context.PolicyPath);
    }

    internal bool HasTestGap(ReviewContext context) => Analyze(context).RawScore > 0;

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
