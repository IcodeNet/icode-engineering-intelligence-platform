using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Applies inline and policy-level suppressions to findings.
/// Runs after all plugins complete but before gate logic.
/// Suppressed findings remain in the list (audit trail) with IsSuppressed = true.
/// </summary>
public static class SuppressionEngine
{
    /// <summary>Matches <c>// eip-ignore:RULE</c>, <c># eip-ignore:RULE</c>, <c>/* eip-ignore:RULE */</c>.</summary>
    private static readonly Regex InlineMarkerPattern = new(
        @"(?://|#|/\*)\s*eip-ignore\s*:\s*(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Apply suppressions to findings. Returns a new list with suppression metadata set.
    /// </summary>
    /// <param name="findings">Findings from plugin execution.</param>
    /// <param name="repoRoot">Repo root for reading file contents.</param>
    /// <param name="changedFiles">Changed files (for inline suppression scanning).</param>
    /// <param name="policySuppressions">Policy-level suppressions from policy.yml.</param>
    /// <param name="referenceDate">Date to check expiry against (defaults to UtcNow).</param>
    /// <param name="allowInline">
    /// When false, inline markers are ignored and policy suppressions still apply. If the changed files
    /// hold markers, one Info <see cref="GateLogic.ConfigurationRule"/> finding reports how many were ignored.
    /// </param>
    public static IReadOnlyList<Finding> Apply(
        IReadOnlyList<Finding> findings,
        string repoRoot,
        IReadOnlyList<string> changedFiles,
        IReadOnlyList<PolicySuppression> policySuppressions,
        DateTime? referenceDate = null,
        bool allowInline = true)
    {
        var ignoredMarkers = allowInline ? 0 : CountInlineMarkers(repoRoot, changedFiles);
        if (findings.Count == 0 && ignoredMarkers == 0)
            return findings;

        var today = referenceDate ?? DateTime.UtcNow.Date;

        // Build inline suppression lookup: file -> line -> set of suppressed rule IDs
        var inlineSuppressions = allowInline
            ? BuildInlineSuppressions(repoRoot, changedFiles)
            : new Dictionary<string, Dictionary<int, HashSet<string>>>(StringComparer.OrdinalIgnoreCase);

        // Build active policy suppressions (filter expired)
        var activePolicy = policySuppressions
            .Where(s => !s.Expires.HasValue || s.Expires.Value.Date >= today)
            .ToList();

        var result = new List<Finding>(findings.Count);
        var suppressedCount = 0;

        foreach (var f in findings)
        {
            // Check inline suppression first
            if (IsInlineSuppressed(f, inlineSuppressions, out var inlineRule))
            {
                result.Add(f with
                {
                    IsSuppressed = true,
                    SuppressionReason = $"Inline eip-ignore:{inlineRule}",
                    SuppressionSource = "inline"
                });
                suppressedCount++;
                continue;
            }

            // Check policy-level suppression
            var matchedPolicy = activePolicy.FirstOrDefault(s => PolicyMatches(s, f));
            if (matchedPolicy != null)
            {
                result.Add(f with
                {
                    IsSuppressed = true,
                    SuppressionReason = matchedPolicy.Reason,
                    SuppressionSource = "policy"
                });
                suppressedCount++;
                continue;
            }

            result.Add(f);
        }

        if (suppressedCount > 0)
            Console.WriteLine($"Suppression engine: {suppressedCount} finding(s) suppressed ({result.Count(r => r is { IsSuppressed: true, SuppressionSource: "inline" })} inline, {result.Count(r => r is { IsSuppressed: true, SuppressionSource: "policy" })} policy).");

        if (ignoredMarkers > 0)
        {
            Console.WriteLine($"Suppression engine: inline suppressions are disabled; {ignoredMarkers} eip-ignore marker(s) ignored.");
            result.Add(new Finding
            {
                Id = GateLogic.ConfigurationRule,
                Severity = Severity.Info,
                Rule = GateLogic.ConfigurationRule,
                Message = $"Inline suppressions are disabled by policy (inlineSuppressions.enabled: false); {ignoredMarkers} eip-ignore marker(s) in changed files were ignored. Policy suppressions still apply.",
                File = "",
                Category = "Configuration",
                Confidence = 1.0
            });
        }

        return result;
    }

    /// <summary>Counts <c>eip-ignore</c> markers in the changed files.</summary>
    internal static int CountInlineMarkers(string repoRoot, IReadOnlyList<string> changedFiles)
    {
        var count = 0;
        foreach (var relPath in changedFiles)
        {
            var fullPath = Path.Combine(repoRoot, relPath);
            if (!File.Exists(fullPath))
                continue;
            try
            {
                foreach (var line in File.ReadAllLines(fullPath))
                    count += InlineMarkerPattern.Matches(line).Count;
            }
            catch { }
        }
        return count;
    }

    /// <summary>
    /// Scans changed files for <c>eip-ignore</c> markers. Returns a dictionary:
    /// normalizedFile -> lineNumber -> set of rule IDs suppressed on that line.
    /// A marker on line N suppresses findings on lines N and N+1 (same line or line below).
    /// </summary>
    internal static Dictionary<string, Dictionary<int, HashSet<string>>> BuildInlineSuppressions(
        string repoRoot, IReadOnlyList<string> changedFiles)
    {
        var result = new Dictionary<string, Dictionary<int, HashSet<string>>>(StringComparer.OrdinalIgnoreCase);

        foreach (var relPath in changedFiles)
        {
            var fullPath = Path.Combine(repoRoot, relPath);
            if (!File.Exists(fullPath))
                continue;

            string[] lines;
            try { lines = File.ReadAllLines(fullPath); }
            catch { continue; }

            var fileSuppressions = new Dictionary<int, HashSet<string>>();
            for (var i = 0; i < lines.Length; i++)
            {
                var matches = InlineMarkerPattern.Matches(lines[i]);
                foreach (Match m in matches)
                {
                    var ruleId = m.Groups[1].Value.Trim();
                    var lineNumber = i + 1; // 1-based

                    // Suppress on this line
                    AddSuppression(fileSuppressions, lineNumber, ruleId);
                    // Also suppress the line below (marker can be on the line above)
                    AddSuppression(fileSuppressions, lineNumber + 1, ruleId);
                }
            }

            if (fileSuppressions.Count > 0)
            {
                var normalized = relPath.Replace('\\', '/');
                result[normalized] = fileSuppressions;
            }
        }

        return result;
    }

    private static void AddSuppression(Dictionary<int, HashSet<string>> dict, int line, string ruleId)
    {
        if (!dict.TryGetValue(line, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            dict[line] = set;
        }
        set.Add(ruleId);
    }

    private static bool IsInlineSuppressed(
        Finding f,
        Dictionary<string, Dictionary<int, HashSet<string>>> inlineSuppressions,
        out string matchedRule)
    {
        matchedRule = "";
        if (!f.Line.HasValue || string.IsNullOrEmpty(f.File))
            return false;

        var normalizedFile = f.File.Replace('\\', '/');
        if (!inlineSuppressions.TryGetValue(normalizedFile, out var lineMap))
            return false;

        if (!lineMap.TryGetValue(f.Line.Value, out var rules))
            return false;

        // Check if the finding's rule matches any suppression on this line
        // Support wildcard "*" to suppress all rules on a line
        if (rules.Contains("*") || rules.Contains(f.Rule))
        {
            matchedRule = rules.Contains(f.Rule) ? f.Rule : "*";
            return true;
        }

        return false;
    }

    private static bool PolicyMatches(PolicySuppression suppression, Finding finding)
    {
        // Rule must match (exact or wildcard)
        if (suppression.Rule != "*" && !string.Equals(suppression.Rule, finding.Rule, StringComparison.OrdinalIgnoreCase))
            return false;

        // File glob is optional; if present, finding file must match
        if (!string.IsNullOrWhiteSpace(suppression.FileGlob))
        {
            var normalizedFile = finding.File.Replace('\\', '/');
            if (!GlobMatches(suppression.FileGlob, normalizedFile))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Simple glob matching supporting ** (any path) and * (any segment).
    /// </summary>
    public static bool GlobMatches(string pattern, string path)
    {
        // Convert glob to regex
        var escaped = Regex.Escape(pattern.Replace('\\', '/'));
        // ** matches any number of path segments
        escaped = escaped.Replace("\\*\\*", ".*");
        // * matches anything except /
        escaped = escaped.Replace("\\*", "[^/]*");
        escaped = "^" + escaped + "$";

        return Regex.IsMatch(path, escaped, RegexOptions.IgnoreCase);
    }
}
