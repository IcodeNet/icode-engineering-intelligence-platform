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
            Scan(context, config.Rules, findings, warnings);

        var result = new List<Finding>(ConfigFindings.FromWarnings(warnings));
        result.AddRange(findings);
        return result;
    }

    private static void Scan(ReviewContext context, IReadOnlyList<CustomRule> rules, List<Finding> findings, List<string> warnings)
    {
        var hasDiff = !string.IsNullOrEmpty(context.UnifiedDiff);
        var added = ParseAddedLines(context.UnifiedDiff);
        IReadOnlyList<string> files = context.ChangedFiles.Count > 0 ? context.ChangedFiles : added.Order;

        var stopped = new HashSet<CustomRule>();
        var capNoted = new HashSet<CustomRule>();
        var linesCapNoted = false;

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
                    wholeFile ??= ReadLines(context.RepoRoot, file);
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

    /// <summary>Reads every line of a changed file (at most <see cref="CustomRuleLimits.MaxLinesPerFile"/> + 1). A missing or unreadable file, or a path outside the repository, gives no lines.</summary>
    private static IReadOnlyList<ScanLine> ReadLines(string repoRoot, string file)
    {
        try
        {
            var root = Path.GetFullPath(repoRoot);
            var full = Path.GetFullPath(Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar)));
            var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootWithSeparator, StringComparison.Ordinal) || !File.Exists(full))
                return [];

            var lines = new List<ScanLine>();
            var number = 0;
            foreach (var text in File.ReadLines(full))
            {
                number++;
                lines.Add(new ScanLine(number, text));
                if (number > CustomRuleLimits.MaxLinesPerFile)
                    break;
            }
            return lines;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }
}
