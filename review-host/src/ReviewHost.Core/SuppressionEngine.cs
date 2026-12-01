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
        var skips = new SafeReadSkips();
        var ignoredMarkers = allowInline ? 0 : CountInlineMarkers(repoRoot, changedFiles, skips);
        if (findings.Count == 0 && ignoredMarkers == 0)
            return skips.ToNote("inline suppressions") is { } note
                ? new List<Finding>(ConfigFindings.FromWarnings(new[] { note + "; eip-ignore markers in them are not read" }))
                : findings;

        var today = referenceDate ?? DateTime.UtcNow.Date;

        // Build inline suppression lookup: file -> line -> set of suppressed rule IDs
        var inlineSuppressions = allowInline
            ? BuildInlineSuppressions(repoRoot, changedFiles, skips)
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

        if (skips.ToNote("inline suppressions") is { } skipNote)
            result.AddRange(ConfigFindings.FromWarnings(new[] { skipNote + "; eip-ignore markers in them are not read" }));

        return result;
    }

    /// <summary>
    /// Counts <c>eip-ignore</c> markers in the changed files. Files that are not safe to read (see <see cref="SafeFileReader"/>)
    /// are skipped and counted in <paramref name="skips"/>.
    /// </summary>
    internal static int CountInlineMarkers(string repoRoot, IReadOnlyList<string> changedFiles, SafeReadSkips? skips = null)
    {
        var count = 0;
        foreach (var relPath in changedFiles)
        {
            var read = SafeFileReader.ReadLines(repoRoot, relPath);
            skips?.Record(read.Status);
            foreach (var line in read.Lines)
                count += InlineMarkerPattern.Matches(line.Text).Count;
        }
        return count;
    }

    /// <summary>
    /// Scans changed files for <c>eip-ignore</c> markers. Returns a dictionary:
    /// normalizedFile -> lineNumber -> set of rule IDs suppressed on that line.
    /// A marker on line N suppresses findings on lines N and N+1 (same line or line below).
    /// </summary>
    internal static Dictionary<string, Dictionary<int, HashSet<string>>> BuildInlineSuppressions(
        string repoRoot, IReadOnlyList<string> changedFiles, SafeReadSkips? skips = null)
    {
        var result = new Dictionary<string, Dictionary<int, HashSet<string>>>(StringComparer.OrdinalIgnoreCase);

        foreach (var relPath in changedFiles)
        {
            var read = SafeFileReader.ReadLines(repoRoot, relPath);
            skips?.Record(read.Status);

            var fileSuppressions = new Dictionary<int, HashSet<string>>();
            foreach (var line in read.Lines)
            {
                var matches = InlineMarkerPattern.Matches(line.Text);
                foreach (Match m in matches)
                {
                    var ruleId = m.Groups[1].Value.Trim();
                    var lineNumber = line.Number; // 1-based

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
    /// Glob matching shared with custom rules (<see cref="CustomRuleGlob"/>): <c>**</c> matches any number of path segments,
    /// <c>**/</c> also matches none, <c>*</c> and <c>?</c> stay inside one segment, a leading <c>./</c> is ignored,
    /// and matching is case-insensitive over the whole path.
    /// </summary>
    public static bool GlobMatches(string pattern, string path) => CustomRuleGlob.Matches(pattern, path);
}
