// House rules written in policy: regex rules with a path scope, severity, message and suggestion.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Runs the <c>customRules</c> policy section. Each rule is a regular expression matched against one line at a time, with a
/// match timeout. A rule reports <c>Custom-&lt;id&gt;</c> at the line number in the new file. Rules that scan added lines read
/// them from the unified diff; the others read the whole changed file. Configuration problems and timeouts become Info
/// <c>EIP-Config</c> findings, never exceptions.
/// </summary>
public sealed class CustomRulesSkill : IReviewSkill
{
    private readonly CustomRuleBudget? _budget;
    private readonly Func<TimeSpan> _clock;
    private readonly Func<string?> _policySource;

    /// <summary>Uses the default budgets, the monotonic clock and <c>EIP_POLICY_SOURCE</c>.</summary>
    public CustomRulesSkill() : this(null, null, null)
    {
    }

    /// <param name="budget">Time budgets; null picks <see cref="CustomRuleBudget.Head"/> when the policy source is <c>head</c> or <c>head-fallback</c>, otherwise <see cref="CustomRuleBudget.Default"/>.</param>
    /// <param name="clock">Monotonic elapsed time; null uses a stopwatch. Tests pass a fake clock.</param>
    /// <param name="policySource">The policy source (<c>base</c>, <c>head</c> or <c>head-fallback</c>); null reads <c>EIP_POLICY_SOURCE</c>.</param>
    public CustomRulesSkill(CustomRuleBudget? budget, Func<TimeSpan>? clock, Func<string?>? policySource)
    {
        _budget = budget;
        _clock = clock ?? (() => System.Diagnostics.Stopwatch.GetElapsedTime(0));
        _policySource = policySource ?? (() => Environment.GetEnvironmentVariable("EIP_POLICY_SOURCE"));
    }

    public string Name => "CustomRules";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadCustomRules(context.PolicyPath);
        if (!config.Enabled)
            return [];

        var warnings = new List<string>(config.Warnings);
        var findings = new List<Finding>();
        if (config.Rules.Count > 0)
        {
            var source = _policySource()?.Trim();
            var fromHead = string.Equals(source, "head", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "head-fallback", StringComparison.OrdinalIgnoreCase);
            var budget = _budget ?? (fromHead ? CustomRuleBudget.Head : CustomRuleBudget.Default);
            if (fromHead)
                warnings.Add($"customRules: the policy comes from the pull request head (policy source '{source}'); rules run with a stricter budget of {budget.RuleTime.TotalSeconds:0.#} s per rule and {budget.TotalTime.TotalSeconds:0.#} s in total");
            Scan(context, config.Rules, budget, findings, warnings);
        }

        var result = new List<Finding>(ConfigFindings.FromWarnings(warnings));
        result.AddRange(findings);
        return result;
    }

    private void Scan(ReviewContext context, IReadOnlyList<CustomRule> rules, CustomRuleBudget budget, List<Finding> findings, List<string> warnings)
    {
        var hasDiff = !string.IsNullOrEmpty(context.UnifiedDiff);
        var added = ParseAddedLines(context.UnifiedDiff);
        IReadOnlyList<string> files = context.ChangedFiles.Count > 0 ? context.ChangedFiles : added.Order;

        var stopped = new HashSet<CustomRule>();
        var capNoted = new HashSet<CustomRule>();
        var used = new Dictionary<CustomRule, TimeSpan>();
        var readNotes = new HashSet<string>();
        var linesCapNoted = false;
        var scanStart = _clock();

        bool RunBudgetSpent()
        {
            if (_clock() - scanStart <= budget.TotalTime)
                return false;
            warnings.Add($"customRules: the rules used more than {budget.TotalTime.TotalSeconds:0.#} s in total; the remaining rules are skipped");
            return true;
        }

        // Adds the time since the last mark to the rule's total and reports whether the rule is over budget.
        bool RuleOverBudget(CustomRule rule, ref TimeSpan mark)
        {
            var now = _clock();
            used[rule] = used.GetValueOrDefault(rule) + (now - mark);
            mark = now;
            if (used[rule] <= budget.RuleTime)
                return false;
            stopped.Add(rule);
            warnings.Add($"customRules rule '{rule.Id}': the rule used more than {budget.RuleTime.TotalSeconds:0.#} s; it is skipped for the rest of the run");
            return true;
        }

        foreach (var rawFile in files)
        {
            var file = NormalisePath(rawFile);
            if (file.Length == 0)
                continue;
            var applicable = rules.Where(r => !stopped.Contains(r) && r.AppliesTo(file)).ToList();
            if (applicable.Count == 0)
                continue;

            IReadOnlyList<ScanLine>? wholeFile = null;
            foreach (var rule in applicable)
            {
                if (RunBudgetSpent())
                    return;
                var mark = _clock();

                IReadOnlyList<ScanLine> lines;
                if (rule.AddedLinesOnly && hasDiff)
                {
                    if (added.ByFile.TryGetValue(file, out var addedLines))
                        lines = addedLines;
                    else
                        lines = [];
                }
                else
                {
                    wholeFile ??= ReadLines(context.RepoRoot, file, readNotes, warnings);
                    lines = wholeFile;
                }

                var scanned = 0;
                var matches = 0;
                foreach (var line in lines)
                {
                    if (++scanned > CustomRuleLimits.MaxLinesPerFile)
                    {
                        if (!linesCapNoted)
                        {
                            linesCapNoted = true;
                            warnings.Add($"customRules: a file has more than {CustomRuleLimits.MaxLinesPerFile} lines to scan; only the first {CustomRuleLimits.MaxLinesPerFile} are scanned");
                        }
                        break;
                    }

                    if (scanned % CustomRuleLimits.BudgetCheckInterval == 0)
                    {
                        if (RuleOverBudget(rule, ref mark))
                            break;
                        if (RunBudgetSpent())
                            return;
                    }

                    var text = line.Text.Length > CustomRuleLimits.MaxLineLength ? line.Text[..CustomRuleLimits.MaxLineLength] : line.Text;
                    bool hit;
                    try
                    {
                        hit = rule.Pattern.IsMatch(text);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        stopped.Add(rule);
                        warnings.Add($"customRules rule '{rule.Id}': the pattern took longer than {(int)CustomRuleLimits.MatchTimeout.TotalMilliseconds} ms on one line; the rule is skipped for the rest of the run");
                        break;
                    }
                    if (!hit)
                        continue;

                    findings.Add(CreateFinding(rule, file, line.Number));
                    if (findings.Count >= CustomRuleLimits.MaxFindings)
                    {
                        warnings.Add($"customRules: reached {CustomRuleLimits.MaxFindings} findings; the rest are not reported");
                        return;
                    }
                    if (++matches >= CustomRuleLimits.MaxMatchesPerRulePerFile)
                    {
                        if (capNoted.Add(rule))
                            warnings.Add($"customRules rule '{rule.Id}': more than {CustomRuleLimits.MaxMatchesPerRulePerFile} matches in one file; only the first {CustomRuleLimits.MaxMatchesPerRulePerFile} per file are reported");
                        break;
                    }
                }

                if (!stopped.Contains(rule))
                    RuleOverBudget(rule, ref mark);
            }
        }
    }

    private static Finding CreateFinding(CustomRule rule, string file, int line) => new()
    {
        Id = rule.RuleName,
        Severity = rule.Severity,
        Rule = rule.RuleName,
        Message = rule.Message ?? $"Custom rule '{rule.Id}' matched.",
        File = file,
        Line = line,
        Category = "CustomRule",
        Suggestion = rule.Suggestion,
        Confidence = 0.9
    };

    private static string NormalisePath(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p;
    }

    /// <summary>One line to match and its 1-based number in the new file.</summary>
    internal readonly record struct ScanLine(int Number, string Text);

    /// <summary>Added lines per file (new-file line numbers) and the files in diff order.</summary>
    internal sealed class AddedLines
    {
        public Dictionary<string, List<ScanLine>> ByFile { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Order { get; } = [];
    }

    private static readonly Regex HunkHeader = new(
        @"^@@ -\d{1,9}(?:,(\d{1,9}))? \+(\d{1,9})(?:,(\d{1,9}))? @@",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Reads the added lines of a unified diff with their line numbers in the new file. Hunk headers give the new-file start
    /// and the line counts, so a content line that begins with <c>++</c> or <c>--</c> is not mistaken for a file header.
    /// Deleted files (<c>+++ /dev/null</c>) have no added lines.
    /// </summary>
    internal static AddedLines ParseAddedLines(string? diff)
    {
        var result = new AddedLines();
        if (string.IsNullOrEmpty(diff))
            return result;

        string? file = null;
        var oldRemaining = 0;
        var newRemaining = 0;
        var newLine = 0;

        foreach (var raw in diff.Split('\n'))
        {
            if (oldRemaining > 0 || newRemaining > 0)
            {
                if (raw.StartsWith('+'))
                {
                    if (file != null)
                        Add(result, file, newLine, raw[1..].TrimEnd('\r'));
                    newLine++;
                    newRemaining--;
                }
                else if (raw.StartsWith('-'))
                {
                    oldRemaining--;
                }
                else if (!raw.StartsWith('\\'))
                {
                    newLine++;
                    newRemaining--;
                    oldRemaining--;
                }
                continue;
            }

            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                file = null;
            }
            else if (raw.StartsWith("+++ ", StringComparison.Ordinal))
            {
                file = ParseFileHeader(raw[4..]);
            }
            else if (HunkHeader.Match(raw) is { Success: true } m)
            {
                oldRemaining = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1;
                newLine = int.Parse(m.Groups[2].Value);
                newRemaining = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1;
            }
        }
        return result;
    }

    private static void Add(AddedLines result, string file, int number, string text)
    {
        if (!result.ByFile.TryGetValue(file, out var list))
        {
            list = [];
            result.ByFile[file] = list;
            result.Order.Add(file);
        }
        list.Add(new ScanLine(number, text));
    }

    private static string? ParseFileHeader(string header)
    {
        var path = header.Trim();
        var tab = path.IndexOf('\t');
        if (tab >= 0)
            path = path[..tab];
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1];
        if (path == "/dev/null")
            return null;
        if (path.StartsWith("b/", StringComparison.Ordinal))
            path = path[2..];
        path = NormalisePath(path);
        return path.Length == 0 ? null : path;
    }

    /// <summary>
    /// Reads the lines of a changed file for whole-file rules. The path must stay inside the repository, no component of it may be a
    /// symbolic link or reparse point, and it must be a regular file of at most <see cref="CustomRuleLimits.MaxFileBytes"/> bytes
    /// (a git checkout holds only regular files, symbolic links and submodule directories). Anything else gives no lines, with one
    /// note per kind in <paramref name="warnings"/>. Lines split on <c>\n</c> only, as git counts them, and the reader keeps at most
    /// <see cref="CustomRuleLimits.MaxLineLength"/> characters of a line, so a very long line is never held in memory.
    /// </summary>
    internal static IReadOnlyList<ScanLine> ReadLines(string repoRoot, string file, HashSet<string> notes, List<string> warnings)
    {
        void Note(string text)
        {
            if (notes.Add(text))
                warnings.Add(text);
        }

        try
        {
            var root = Path.GetFullPath(repoRoot);
            var full = Path.GetFullPath(Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar)));
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootWithSeparator, StringComparison.Ordinal))
                return [];

            var current = root;
            foreach (var part in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(current);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return [];
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Note("customRules: a changed file is a symbolic link or is under one; whole-file rules skip it");
                    return [];
                }
            }

            var attrs = File.GetAttributes(full);
            if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                return [];
            if (new FileInfo(full).Length > CustomRuleLimits.MaxFileBytes)
            {
                Note($"customRules: a changed file is larger than {CustomRuleLimits.MaxFileBytes / (1024 * 1024)} MB; whole-file rules skip it");
                return [];
            }

            var lines = new List<ScanLine>();
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var buffer = new char[4096];
            var line = new System.Text.StringBuilder();
            var number = 1;
            var charsRead = 0L;
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                charsRead += read;
                if (charsRead > CustomRuleLimits.MaxFileBytes)
                {
                    Note($"customRules: a changed file is larger than {CustomRuleLimits.MaxFileBytes / (1024 * 1024)} MB; whole-file rules skip it");
                    return [];
                }
                for (var i = 0; i < read; i++)
                {
                    var c = buffer[i];
                    if (c == '\n')
                    {
                        lines.Add(new ScanLine(number++, Finish(line)));
                        if (number > CustomRuleLimits.MaxLinesPerFile + 1)
                            return lines;
                    }
                    else if (line.Length < CustomRuleLimits.MaxLineLength + 1)
                    {
                        line.Append(c);
                    }
                }
            }
            if (line.Length > 0)
                lines.Add(new ScanLine(number, Finish(line)));
            return lines;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    private static string Finish(System.Text.StringBuilder line)
    {
        var text = line.ToString().TrimEnd('\r');
        line.Clear();
        return text;
    }
}
