using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Detects modifications to public API surfaces, exported interfaces, and type contracts.
/// Interface changes carry backward-compatibility risk for downstream consumers.
/// </summary>
public sealed class InterfaceChangeRiskAnalyzer : IDimensionAnalyzer
{
    public string Name => "InterfaceChangeRisk";

    private const int DefaultThreshold = 5;

    private static readonly string InterfacePattern =
        @"\bpublic\s+(interface|class|record|enum|abstract\s+class|sealed\s+class)\b" +
        @"|\bexport\s+(interface|type|class|enum|function|const|default)\b" +
        @"|\bexport\s+\{" +
        @"|\b(public|protected)\s+(virtual|abstract|override)\s+" +
        @"|\bdef\s+\w+\s*\(";

    /// <summary>Most files that get a finding in one run. A summary says how many more files have interface changes, and the run records a cap limit.</summary>
    public const int MaxFileFindings = 5;

    private const string FindingId = "PrRisk-InterfaceChangeRisk";

    /// <summary>One added line that matches the interface pattern: the file it is in (empty when the diff names none) and its line in the new file (null when no hunk header gave it).</summary>
    internal readonly record struct InterfaceChange(string File, int? Line);

    public DimensionResult Analyze(ReviewContext context)
    {
        var changes = FindInterfaceChanges(context.UnifiedDiff);
        var changeCount = changes.Count;
        var rawScore = NormalizeToUnit(changeCount, DefaultThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();
        var omitted = 0;

        if (changeCount >= DefaultThreshold)
        {
            var perFile = changes
                .GroupBy(c => c.File, StringComparer.Ordinal)
                .Select(g => (File: g.Key, Count: g.Count(), First: g.Min(c => c.Line)))
                .OrderByDescending(f => f.Count)
                .ThenBy(f => f.File, StringComparer.Ordinal)
                .ToList();

            // Each file has its own finding, so a baseline dismissal can name it and a reader sees where the change is.
            // A diff without file headers gives one group with no file, and so one finding with no file.
            omitted = Math.Max(0, perFile.Count - MaxFileFindings);
            if (omitted > 0)
                context.Limits.Record("PrRisk.InterfaceChangeRisk", AnalysisLimitKinds.Cap,
                    $"{perFile.Count} files change public interfaces; findings are raised for the {MaxFileFindings} with the most changes, and {omitted} more are not listed.", omitted);

            foreach (var file in perFile.Take(MaxFileFindings))
            {
                var where = file.First is { } line ? $", the first at line {line}" : "";
                findings.Add(new Finding
                {
                    Id = FindingId,
                    Severity = Severity.Minor,
                    Rule = "PrRisk",
                    Message = $"Changes {file.Count} public interface/API surface(s) here{where}; the PR changes {changeCount} in {perFile.Count} file(s), threshold is {DefaultThreshold}.",
                    File = file.File,
                    Line = file.First,
                    Category = "Risk",
                    Suggestion = "Verify backward compatibility and update contract tests for modified public interfaces.",
                    Confidence = 0.75,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl(FindingId)
                });
            }
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = 1.3,
            Level = level,
            Summary = $"{changeCount} public interface/API change(s) detected." +
                      (omitted > 0 ? $" {omitted} more file(s) with interface changes are not listed." : ""),
            Findings = findings
        };
    }

    internal static int CountInterfaceChanges(string? unifiedDiff) => FindInterfaceChanges(unifiedDiff).Count;

    /// <summary>
    /// Every added line that matches the interface pattern, with its file and its line in the new file, in diff order.
    /// A diff with no file headers gives changes with an empty file; one with no hunk header gives changes with no line.
    /// </summary>
    internal static List<InterfaceChange> FindInterfaceChanges(string? unifiedDiff)
    {
        var result = new List<InterfaceChange>();
        if (string.IsNullOrEmpty(unifiedDiff))
            return result;

        var file = "";
        int? newLine = null;
        foreach (var raw in unifiedDiff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                file = "";
                newLine = null;
                continue;
            }
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                file = NewPathOf(line[4..]);
                continue;
            }
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                var m = Regex.Match(line, @"^@@ -\d{1,9}(?:,\d{1,9})? \+(\d{1,9})(?:,\d{1,9})? @@");
                newLine = m.Success ? int.Parse(m.Groups[1].Value) : null;
                continue;
            }
            if (line.StartsWith('+'))
            {
                if (Regex.IsMatch(line[1..], InterfacePattern, RegexOptions.IgnoreCase))
                    result.Add(new InterfaceChange(file, newLine));
                newLine++;
            }
            else if (line.StartsWith(' '))
            {
                newLine++;
            }
        }
        return result;
    }

    // The new path of a "+++ " header: "b/" and a trailing tab-separated timestamp removed, "/dev/null" is no file.
    private static string NewPathOf(string header)
    {
        var path = header.Split('\t')[0].Trim();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1];
        if (path == "/dev/null")
            return "";
        return NormalizePath(path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path);
    }
}
