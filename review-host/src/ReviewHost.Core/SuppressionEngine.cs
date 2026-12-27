using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Applies inline and policy-level suppressions to findings.
/// Runs after all plugins complete but before gate logic.
/// Suppressed findings remain in the list (audit trail) with IsSuppressed = true.
/// Two inline markers exist: <c>eip-ignore:RULE</c> suppresses a finding on its own line or the line below, and
/// <c>eip-ignore-file: RULE[, RULE...]</c> in the first <see cref="FileMarkerWindowLines"/> lines of a changed file suppresses
/// the listed rules for the whole file, with or without a line number. A finding with <see cref="Finding.NoInlineSuppression"/> ignores both markers.
/// </summary>
public static class SuppressionEngine
{
    /// <summary>Matches <c>// eip-ignore:RULE</c>, <c># eip-ignore:RULE</c>, <c>/* eip-ignore:RULE */</c>.</summary>
    private static readonly Regex InlineMarkerPattern = new(
        @"(?://|#|/\*)\s*eip-ignore\s*:\s*(\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Matches the start of a file-level marker: <c>// eip-ignore-file:</c>, <c># eip-ignore-file:</c>, <c>/* eip-ignore-file:</c>. The rule list is the rest of the line.</summary>
    private static readonly Regex FileMarkerPattern = new(
        @"(?://|#|/\*)\s*eip-ignore-file\s*:(?<rules>[^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Same shape as a custom rule id: a letter, then letters, digits, '.', '_' or '-', at most 64 characters. <c>*</c> is not an id.</summary>
    private static readonly Regex RuleIdPattern = new(
        "^[A-Za-z][A-Za-z0-9._-]{0,63}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>A file-level marker counts only in the first this many lines of a file.</summary>
    public const int FileMarkerWindowLines = 10;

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
        bool allowInline = true,
        SafeReadSkips? readSkips = null)
    {
        var skips = readSkips ?? new SafeReadSkips();
        var ignoredMarkers = allowInline ? 0 : CountInlineMarkers(repoRoot, changedFiles, skips);
        if (findings.Count == 0 && ignoredMarkers == 0)
            return findings;

        var today = referenceDate ?? DateTime.UtcNow.Date;

        // Build inline suppression lookup: file -> line -> set of suppressed rule IDs
        var markers = allowInline
            ? BuildInlineSuppressions(repoRoot, changedFiles, skips)
            : new InlineSuppressionMap();

        // Build active policy suppressions (filter expired)
        var activePolicy = policySuppressions
            .Where(s => !s.Expires.HasValue || s.Expires.Value.Date >= today)
            .ToList();

        var result = new List<Finding>(findings.Count);
        var suppressedCount = 0;
        var ineffectiveSecretEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in findings)
        {
            // A file marker that names the rule of an ingested secret finding has no effect for it; count each file and rule once to report it.
            if (NamesSecretFindingRule(f, markers.Files))
                ineffectiveSecretEntries.Add($"{f.File.Replace('\\', '/')}\n{f.Rule}");

            // Check inline suppression first
            if (!f.NoInlineSuppression && IsInlineSuppressed(f, markers.Lines, out var inlineRule))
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

            // Then a file-level marker, which needs no line number
            if (!f.NoInlineSuppression && IsFileSuppressed(f, markers.Files, out var fileRule))
            {
                result.Add(f with
                {
                    IsSuppressed = true,
                    SuppressionReason = $"Inline eip-ignore-file:{fileRule}",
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

        if (markers.SecretScanEntries > 0 || ineffectiveSecretEntries.Count > 0 || markers.DroppedEntries > 0)
        {
            var parts = new List<string>();
            if (markers.SecretScanEntries > 0)
                parts.Add($"{markers.SecretScanEntries} eip-ignore-file entry(ies) named SecretScan and were not honoured; use a policy suppression with a file glob, which is read from the base commit");
            if (ineffectiveSecretEntries.Count > 0)
                parts.Add($"{ineffectiveSecretEntries.Count} eip-ignore-file entry(ies) named the rule of an ingested secret-scanner finding, which a file marker cannot suppress, so the entry has no effect for it; use a policy suppression with a file glob, which is read from the base commit");
            if (markers.DroppedEntries > 0)
                parts.Add($"{markers.DroppedEntries} eip-ignore-file entry(ies) were not valid rule ids and were ignored ('*' is not accepted, and a reason belongs on its own comment line)");
            Console.WriteLine($"Suppression engine: {string.Join("; ", parts)}.");
            result.Add(new Finding
            {
                Id = GateLogic.ConfigurationRule,
                Severity = Severity.Info,
                Rule = GateLogic.ConfigurationRule,
                Message = $"File-level suppression markers: {string.Join("; ", parts)}.",
                File = "",
                Category = "Configuration",
                Confidence = 1.0
            });
        }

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

    /// <summary>
    /// Counts <c>eip-ignore</c> markers, and <c>eip-ignore-file</c> markers in the first <see cref="FileMarkerWindowLines"/> lines, in the changed files. Files that are not safe to read (see <see cref="SafeFileReader"/>)
    /// are skipped and counted in <paramref name="skips"/>.
    /// </summary>
    internal static int CountInlineMarkers(string repoRoot, IReadOnlyList<string> changedFiles, SafeReadSkips? skips = null)
    {
        var count = 0;
        foreach (var relPath in changedFiles)
        {
            var read = SafeFileReader.ReadLines(repoRoot, relPath);
            skips?.Record(read.Status, relPath);
            foreach (var line in read.Lines)
            {
                count += InlineMarkerPattern.Matches(line.Text).Count;
                if (line.Number <= FileMarkerWindowLines)
                    count += FileMarkerPattern.Matches(line.Text).Count;
            }
        }
        return count;
    }

    /// <summary>The suppressions that inline markers declare: per line, and per file.</summary>
    internal sealed class InlineSuppressionMap
    {
        /// <summary>normalizedFile -> lineNumber -> rule ids suppressed on that line.</summary>
        public Dictionary<string, Dictionary<int, HashSet<string>>> Lines { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>normalizedFile -> rule ids suppressed for the whole file.</summary>
        public Dictionary<string, HashSet<string>> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>File-marker entries naming <see cref="SecretScanRule"/>, which a file marker does not suppress.</summary>
        public int SecretScanEntries { get; set; }

        /// <summary>File-marker entries that are not valid rule ids (<c>*</c> and a reason on the same line among them).</summary>
        public int DroppedEntries { get; set; }
    }

    /// <summary>The rule that a file-level marker never suppresses: a pull request could hide every secret it adds with one comment.</summary>
    public const string SecretScanRule = "SecretScan";

    /// <summary>
    /// Scans changed files for <c>eip-ignore</c> and <c>eip-ignore-file</c> markers.
    /// A marker on line N suppresses findings on lines N and N+1 (same line or line below).
    /// A file marker in the first <see cref="FileMarkerWindowLines"/> lines suppresses its rules for the whole file.
    /// </summary>
    internal static InlineSuppressionMap BuildInlineSuppressions(
        string repoRoot, IReadOnlyList<string> changedFiles, SafeReadSkips? skips = null)
    {
        var result = new InlineSuppressionMap();
        foreach (var relPath in changedFiles)
        {
            var read = SafeFileReader.ReadLines(repoRoot, relPath);
            skips?.Record(read.Status, relPath);
            ReadMarkers(result, relPath, read.Lines);
        }
        return result;
    }

    // Adds the markers of one file to the map. Keyed by the path as git writes it: a backslash is part of a name, so a marker in src\x.js never
    // applies to src/x.js.
    private static void ReadMarkers(InlineSuppressionMap result, string relPath, IEnumerable<SafeLine> lines)
    {
        var fileSuppressions = new Dictionary<int, HashSet<string>>();
        var wholeFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            AddLineMarkers(fileSuppressions, line);
            if (line.Number <= FileMarkerWindowLines)
                AddFileMarkers(result, wholeFile, line.Text);
        }
        if (fileSuppressions.Count > 0)
            result.Lines[relPath] = fileSuppressions;
        if (wholeFile.Count > 0)
            result.Files[relPath] = wholeFile;
    }

    // A marker on line N suppresses its rule on line N and on the line below (the marker can be on the line above).
    private static void AddLineMarkers(Dictionary<int, HashSet<string>> fileSuppressions, SafeLine line)
    {
        foreach (Match m in InlineMarkerPattern.Matches(line.Text))
        {
            var ruleId = m.Groups[1].Value.Trim();
            AddSuppression(fileSuppressions, line.Number, ruleId);
            AddSuppression(fileSuppressions, line.Number + 1, ruleId);
        }
    }

    // The rules of the file markers on one line; SecretScan entries and invalid entries are counted, not added.
    private static void AddFileMarkers(InlineSuppressionMap result, HashSet<string> wholeFile, string text)
    {
        foreach (Match m in FileMarkerPattern.Matches(text))
        {
            var ids = ParseFileMarkerRules(m.Groups["rules"].Value, out var dropped);
            foreach (var id in ids)
            {
                if (string.Equals(id, SecretScanRule, StringComparison.OrdinalIgnoreCase))
                    result.SecretScanEntries++;
                else
                    wholeFile.Add(id);
            }
            result.DroppedEntries += dropped;
        }
    }

    /// <summary>
    /// Reads the rule list of a file-level marker: ids separated by commas, up to a closing <c>*/</c>. An entry that is not a valid
    /// rule id, <c>*</c> included, is dropped and the other entries still apply, so a typo never widens a suppression.
    /// </summary>
    internal static IReadOnlyList<string> ParseFileMarkerRules(string text) => ParseFileMarkerRules(text, out _);

    /// <summary>As <see cref="ParseFileMarkerRules(string)"/>, and reports in <paramref name="dropped"/> how many non-empty entries were not valid ids.</summary>
    internal static IReadOnlyList<string> ParseFileMarkerRules(string text, out int dropped)
    {
        dropped = 0;
        var end = text.IndexOf("*/", StringComparison.Ordinal);
        if (end >= 0)
            text = text[..end];
        var ids = new List<string>();
        foreach (var part in text.Split(','))
        {
            var id = part.Trim();
            if (RuleIdPattern.IsMatch(id))
                ids.Add(id);
            else if (id.Length > 0)
                dropped++;
        }
        return ids;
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

        if (!inlineSuppressions.TryGetValue(f.File, out var lineMap))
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

    private static bool IsFileSuppressed(
        Finding f,
        Dictionary<string, HashSet<string>> fileSuppressions,
        out string matchedRule)
    {
        matchedRule = "";
        // A file marker never hides a secret finding: a pull request could hide every secret it adds with one comment.
        if (string.IsNullOrEmpty(f.File) || SecretFindings.IsSecret(f))
            return false;

        if (!fileSuppressions.TryGetValue(f.File, out var rules) || !rules.Contains(f.Rule))
            return false;

        matchedRule = f.Rule;
        return true;
    }

    /// <summary>
    /// True when <paramref name="f"/> is a secret finding (<see cref="SecretFindings.IsSecret"/>) and a file marker in its file names its rule. Such an entry
    /// suppresses nothing, because <see cref="IsFileSuppressed"/> never hides a secret finding. <see cref="SecretScanRule"/> never reaches the map, so in practice
    /// this is the rule of an ingested secret-scanner result.
    /// </summary>
    private static bool NamesSecretFindingRule(Finding f, Dictionary<string, HashSet<string>> fileSuppressions) =>
        !string.IsNullOrEmpty(f.File)
        && SecretFindings.IsSecret(f)
        && fileSuppressions.TryGetValue(f.File, out var rules)
        && rules.Contains(f.Rule);

    private static bool PolicyMatches(PolicySuppression suppression, Finding finding)
    {
        // Rule must match (exact or wildcard)
        if (suppression.Rule != "*" && !string.Equals(suppression.Rule, finding.Rule, StringComparison.OrdinalIgnoreCase))
            return false;

        // File glob is optional; if present, the finding's file must match it as written (a backslash is part of a name, not a folder separator).
        if (!string.IsNullOrWhiteSpace(suppression.FileGlob) && !GlobMatches(suppression.FileGlob, finding.File))
            return false;

        return true;
    }

    /// <summary>
    /// Glob matching shared with custom rules (<see cref="CustomRuleGlob"/>): <c>**</c> matches any number of path segments,
    /// <c>**/</c> also matches none, <c>*</c> and <c>?</c> stay inside one segment, a leading <c>./</c> is ignored,
    /// and matching is case-insensitive over the whole path. The path is matched as git writes it (<see cref="CustomRuleGlob.MatchesGitPath"/>):
    /// only <c>/</c> separates folders, so <c>test\fixtures\leak.js</c> is not under <c>test/fixtures/**</c>. A name that is not valid UTF-8 is suppressed only
    /// when the glob matches both its readings (<see cref="CustomRuleGlob.MatchesEveryReading"/>).
    /// </summary>
    public static bool GlobMatches(string pattern, string path) => CustomRuleGlob.MatchesEveryReading(pattern, path);
}
