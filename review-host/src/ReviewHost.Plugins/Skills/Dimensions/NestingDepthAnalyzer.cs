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
            // The PR maximum of the source files (tests left out) scores the dimension and appears in the summary. A function nested to the threshold or deeper gets one finding for all its metrics,
            // which PrRiskSkill builds, so this dimension has none. The function limit is one below the threshold.
            const int functionLimit = AstFindingBuilder.NestingFunctionLimit;
            var offenders = AstFindingBuilder.Offenders(AstMetricsCache.Metrics, f => f.MaxNestingDepth, functionLimit);
            return new DimensionResult
            {
                Dimension = Name, RawScore = astRaw, Weight = 1.0,
                Level = DeriveLevel(astRaw),
                Summary = AstFindingBuilder.BuildSummary(
                    $"Max nesting depth: {astMax} in source files (AST, {AstMetricsCache.TestsLeftOutNote}, scored against {DefaultHighThreshold}).", offenders, f => f.MaxNestingDepth, functionLimit)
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

    /// <summary>
    /// The deepest brace nesting reached by the added lines, and each file's deepest nesting with the line that first reached it. A file is keyed by
    /// its <c>+++</c> header as the diff reader keys it (<see cref="DiffLineWalker"/>). Documentation, binaries and config-only files are left out by the
    /// same rule as the cognitive complexity diff proxy (<see cref="ChangedFileClassifier.IsSkippedForChurn"/>), so braces in prose or in JSON data do not
    /// count; CI and deploy definitions and dependency manifests still count. A line with no file (before the first header, or after <c>+++ /dev/null</c>) counts.
    /// </summary>
    internal static (int MaxDepth, List<FileNestingScore> PerFile) ComputeMaxNestingDepthWithLocations(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return (0, []);

        var reader = new NestingReader();
        foreach (var line in unifiedDiff.Split('\n'))
            reader.Read(line);
        return (reader.MaxDepth, reader.PerFile());
    }

    /// <summary>Follows the brace nesting of a diff one line at a time for <see cref="ComputeMaxNestingDepthWithLocations"/>.</summary>
    private sealed class NestingReader
    {
        private readonly DiffLineWalker _walker = new();
        private readonly Dictionary<string, (int MaxDepth, int Line)> _fileData = new(StringComparer.Ordinal);
        private int _currentDepth;
        // Whether the current file is documentation, a binary or a config-only file, whose braces are not read.
        private bool _skipFile;

        public int MaxDepth { get; private set; }

        public void Read(string line)
        {
            var kind = _walker.Read(line);
            if (kind == DiffLineKind.FileHeader)
            {
                _currentDepth = 0;
                _skipFile = ChangedFileClassifier.IsSkippedForChurn(_walker.File);
            }
            else if (kind == DiffLineKind.NewSide)
            {
                if (!_skipFile && _walker.AddedCode(line) is { } code)
                    ReadBraces(code);
                _walker.Advance();
            }
        }

        public List<FileNestingScore> PerFile() =>
            _fileData.Select(kv => new FileNestingScore(kv.Key, kv.Value.Line, kv.Value.MaxDepth)).ToList();

        // Only added lines move the nesting.
        private void ReadBraces(string code)
        {
            foreach (var ch in code)
            {
                if (ch == '{')
                    Open();
                else if (ch == '}')
                    _currentDepth = Math.Max(0, _currentDepth - 1);
            }
        }

        private void Open()
        {
            _currentDepth++;
            if (_currentDepth > MaxDepth)
                MaxDepth = _currentDepth;
            var file = _walker.File;
            if (string.IsNullOrEmpty(file))
                return;
            if (!_fileData.TryGetValue(file, out var existing) || _currentDepth > existing.MaxDepth)
                _fileData[file] = (_currentDepth, _walker.Line);
        }
    }
}
