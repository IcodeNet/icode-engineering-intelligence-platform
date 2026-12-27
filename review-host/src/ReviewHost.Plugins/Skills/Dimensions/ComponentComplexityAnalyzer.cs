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
    /// Only the added lines of source files count (<see cref="ChangedFileClassifier.Classify"/> gives <see cref="ChangedFileKind.Source"/>):
    /// documentation (including any file under a <c>docs</c> directory), config-only and binary files add nothing, so the words "if" or
    /// "return" in a sentence are not read as code. A diff with no source lines gives 0 conditional, 0 branching, no contributions and a
    /// cyclomatic proxy of 1 (one path, no decisions), the same as an empty diff.
    /// </summary>
    internal static (int Conditional, int Branching, int CyclomaticProxy, IReadOnlyList<CyclomaticContribution> Contributions) AnalyzeDiffComplexitySignalsWithLocations(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return (0, 0, 1, Array.Empty<CyclomaticContribution>());

        var walker = new DiffLineWalker();
        var contributions = new List<CyclomaticContribution>();
        // Whether the current file is source code; a line before the first header (no file) counts, as before.
        var isSource = true;
        foreach (var line in unifiedDiff.Split('\n'))
        {
            var kind = walker.Read(line);
            if (kind == DiffLineKind.FileHeader)
                isSource = walker.File.Length == 0 || ChangedFileClassifier.Classify(walker.File) == ChangedFileKind.Source;
            if (kind != DiffLineKind.NewSide)
                continue;
            if (isSource && walker.AddedCode(line) is { } code)
                contributions.Add(Signals(walker, code));
            walker.Advance();
        }

        var conditional = contributions.Sum(c => c.Conditional);
        var branching = contributions.Sum(c => c.Branching);
        contributions.RemoveAll(c => string.IsNullOrEmpty(c.File) || c.Total == 0);
        return (conditional, branching, conditional + branching + 1, contributions);
    }

    // The conditional and branching counts of one added line, at the walker's file and line.
    private static CyclomaticContribution Signals(DiffLineWalker walker, string code)
    {
        var c = CountMatches(code, @"\bif\b|\belse\s+if\b|\bswitch\b|\?\s*[^:]*\s*:");
        var b = CountMatches(code, @"\bcase\b|\bcatch\b|\breturn\b|\bthrow\b|\bbreak\b|\bcontinue\b");
        c += CountMatches(code, @"&&|\|\|");
        return new CyclomaticContribution(walker.File, walker.Line, c, b);
    }

    internal readonly record struct CyclomaticContribution(string File, int Line, int Conditional, int Branching)
    {
        public int Total => Conditional + Branching;
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
