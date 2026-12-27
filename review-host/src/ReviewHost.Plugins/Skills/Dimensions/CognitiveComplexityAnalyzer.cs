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
            // The PR total scores the dimension and appears in the summary. A function over its limit gets one finding for all its metrics, which PrRiskSkill builds, so this dimension has none.
            var limit = config.WarnIfFunctionCognitiveOver;
            var offenders = AstFindingBuilder.Offenders(AstMetricsCache.Metrics, f => f.CognitiveComplexity, limit);
            return new DimensionResult
            {
                Dimension = Name, RawScore = rawScore, Weight = 1.5,
                Level = DeriveLevel(rawScore),
                Summary = AstFindingBuilder.BuildSummary(
                    $"Cognitive complexity: PR total {total} (AST, scored against {thresholdForLevel}).", offenders, f => f.CognitiveComplexity, limit)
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

    /// <summary>
    /// The cognitive complexity proxy of the added lines and the score of each file, with the first line that scored. A file is keyed by its
    /// <c>+++</c> header as the diff reader keys it (<see cref="DiffLineWalker"/>).
    /// </summary>
    internal static (int Total, List<FileCognitiveScore> PerFile) ComputeCognitiveComplexityWithLocations(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return (0, []);

        var scorer = new CognitiveScorer();
        foreach (var line in unifiedDiff.Split('\n'))
            scorer.Read(line);
        return (scorer.Total, scorer.PerFile());
    }

    /// <summary>Scores a diff one line at a time for <see cref="ComputeCognitiveComplexityWithLocations"/>.</summary>
    private sealed class CognitiveScorer
    {
        private readonly DiffLineWalker _walker = new();
        private readonly Dictionary<string, (int Score, int FirstLine)> _fileScores = new(StringComparer.OrdinalIgnoreCase);
        private int _nestingLevel;

        public int Total { get; private set; }

        public void Read(string line)
        {
            var kind = _walker.Read(line);
            if (kind == DiffLineKind.FileHeader)
                _nestingLevel = 0;
            else if (kind == DiffLineKind.NewSide)
                ReadNewSide(line);
        }

        public List<FileCognitiveScore> PerFile() =>
            _fileScores.Select(kv => new FileCognitiveScore(kv.Key, kv.Value.FirstLine, kv.Value.Score)).ToList();

        // An added line is scored at the nesting before it; the braces of added and context lines then move the nesting.
        private void ReadNewSide(string line)
        {
            if (DiffLineWalker.AddedCode(line) is { } code)
                Score(code.TrimStart());
            foreach (var ch in line[1..])
            {
                if (ch == '{') _nestingLevel++;
                else if (ch == '}') _nestingLevel = Math.Max(0, _nestingLevel - 1);
            }
            _walker.Advance();
        }

        private void Score(string code)
        {
            var lineScore = 0;
            var branchKeywords = CountMatches(code, @"\bif\b|\belse\s+if\b|\bfor\b|\bforeach\b|\bwhile\b|\bdo\b|\bswitch\b");
            if (branchKeywords > 0)
                lineScore += branchKeywords * (1 + _nestingLevel);
            lineScore += CountMatches(code, @"&&|\|\|");
            Total += lineScore;
            if (lineScore > 0 && !string.IsNullOrEmpty(_walker.File))
                AddToFile(lineScore);
        }

        private void AddToFile(int lineScore)
        {
            var file = _walker.File;
            _fileScores[file] = _fileScores.TryGetValue(file, out var existing)
                ? (existing.Score + lineScore, existing.FirstLine)
                : (lineScore, _walker.Line);
        }
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
