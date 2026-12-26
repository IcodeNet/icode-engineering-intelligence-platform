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
/// <c>EIP-Config</c> findings, never exceptions. A rule with a <c>replacement</c> also gives the finding a <see cref="FindingFix"/>, but only for a matched
/// line that is an added line of the diff (with the same text), because a suggestion can only be placed on the lines that the pull request adds.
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
            var longLines = new HashSet<string>(StringComparer.Ordinal);
            Scan(context, config.Rules, budget, findings, warnings, context.ReadSkips, longLines);
            if (longLines.Count > 0)
                context.Limits.Record("CustomRules", AnalysisLimitKinds.Truncated, $"{longLines.Count} line(s) are longer than {CustomRuleLimits.MaxLineLength} characters; the rules matched only the first {CustomRuleLimits.MaxLineLength} characters of each.", longLines.Count);
        }

        var result = new List<Finding>(ConfigFindings.FromWarnings(warnings));
        result.AddRange(findings);
        return result;
    }

    private void Scan(ReviewContext context, IReadOnlyList<CustomRule> rules, CustomRuleBudget budget, List<Finding> findings, List<string> warnings, SafeReadSkips skips, HashSet<string> longLines)
    {
        var hasDiff = !string.IsNullOrEmpty(context.UnifiedDiff);
        var added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff);
        IReadOnlyList<string> files = context.ChangedFiles.Count > 0 ? context.ChangedFiles : added.Order;

        var stopped = new HashSet<CustomRule>();
        var capNoted = new HashSet<CustomRule>();
        var used = new Dictionary<CustomRule, TimeSpan>();
        var linesCapNoted = false;
        var scanStart = _clock();
        // Added lines per file (number to text), built when a rule with a replacement first matches in the file.
        var addedByNumber = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);

        bool RunBudgetSpent()
        {
            if (_clock() - scanStart <= budget.TotalTime)
                return false;
            warnings.Add($"customRules: the rules used more than {budget.TotalTime.TotalSeconds:0.#} s in total; the remaining rules are skipped");
            context.Limits.Record("CustomRules", AnalysisLimitKinds.Timeout, $"The custom rules used more than {budget.TotalTime.TotalSeconds:0.#} s in total; the remaining rules were skipped.");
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
            context.Limits.Record("CustomRules", AnalysisLimitKinds.Timeout, $"The custom rule '{rule.Id}' used more than {budget.RuleTime.TotalSeconds:0.#} s and was skipped for the rest of the run.");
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
                    wholeFile ??= ReadWholeFile(context.RepoRoot, file, skips);
                    lines = wholeFile;
                }

                // A pattern on the backtracking engine can spend the whole match timeout on every line, so its budget is checked
                // on every line; the linear-time engine is checked every BudgetCheckInterval lines.
                var checkEvery = rule.Pattern.Options.HasFlag(RegexOptions.NonBacktracking) ? CustomRuleLimits.BudgetCheckInterval : 1;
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
                            context.Limits.Record("CustomRules", AnalysisLimitKinds.Cap, $"A file has more than {CustomRuleLimits.MaxLinesPerFile} lines to scan; only the first {CustomRuleLimits.MaxLinesPerFile} are scanned.");
                        }
                        break;
                    }

                    if (scanned % checkEvery == 0)
                    {
                        if (RuleOverBudget(rule, ref mark))
                            break;
                        if (RunBudgetSpent())
                            return;
                    }

                    if (line.Text.Length > CustomRuleLimits.MaxLineLength)
                        longLines.Add($"{file}:{line.Number}");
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
                        context.Limits.Record("CustomRules", AnalysisLimitKinds.Timeout, $"The pattern of the custom rule '{rule.Id}' took longer than {(int)CustomRuleLimits.MatchTimeout.TotalMilliseconds} ms on one line; the rule was skipped for the rest of the run.");
                        break;
                    }
                    if (!hit)
                        continue;

                    FindingFix? fix = null;
                    if (rule.Replacement != null && hasDiff && text.Length == line.Text.Length)
                    {
                        if (!addedByNumber.TryGetValue(file, out var addedNumbers))
                        {
                            addedNumbers = new Dictionary<int, string>();
                            if (added.ByFile.TryGetValue(file, out var addedForFile) && !added.UnparsedFiles.Contains(file))
                            {
                                foreach (var addedLine in addedForFile)
                                    addedNumbers[addedLine.Number] = addedLine.Text;
                            }
                            addedByNumber[file] = addedNumbers;
                        }
                        // The fix must replace a line of the pull request head that the diff adds, and the text it was built from must be that line.
                        if (addedNumbers.TryGetValue(line.Number, out var addedText) && string.Equals(addedText, line.Text, StringComparison.Ordinal))
                            fix = BuildFix(rule, line.Text, line.Number, added.NoFinalNewline.TryGetValue(file, out var lastLine) && lastLine == line.Number);
                    }

                    findings.Add(CreateFinding(rule, file, line.Number, fix));
                    if (findings.Count >= CustomRuleLimits.MaxFindings)
                    {
                        warnings.Add($"customRules: reached {CustomRuleLimits.MaxFindings} findings; the rest are not reported");
                        context.Limits.Record("CustomRules", AnalysisLimitKinds.Cap, $"The custom rules reached {CustomRuleLimits.MaxFindings} findings; the rest are not reported.");
                        return;
                    }
                    if (++matches >= CustomRuleLimits.MaxMatchesPerRulePerFile)
                    {
                        if (capNoted.Add(rule))
                        {
                            warnings.Add($"customRules rule '{rule.Id}': more than {CustomRuleLimits.MaxMatchesPerRulePerFile} matches in one file; only the first {CustomRuleLimits.MaxMatchesPerRulePerFile} per file are reported");
                            context.Limits.Record("CustomRules", AnalysisLimitKinds.Cap, $"The custom rule '{rule.Id}' has more than {CustomRuleLimits.MaxMatchesPerRulePerFile} matches in one file; only the first {CustomRuleLimits.MaxMatchesPerRulePerFile} per file are reported.");
                        }
                        break;
                    }
                }

                if (!stopped.Contains(rule))
                    RuleOverBudget(rule, ref mark);
            }
        }
    }

    /// <summary>Reads the lines of a changed file for whole-file rules through <see cref="SafeFileReader"/>; an unsafe file gives no lines and is counted in <paramref name="skips"/>.</summary>
    private static IReadOnlyList<ScanLine> ReadWholeFile(string repoRoot, string file, SafeReadSkips skips)
    {
        var result = SafeFileReader.ReadLines(repoRoot, file, CustomRuleLimits.MaxLinesPerFile);
        skips.Record(result.Status, file);
        return result.Lines.Select(l => new ScanLine(l.Number, l.Text)).ToList();
    }

    /// <summary>
    /// Applies the rule's replacement to the matched line. Returns null when the replacement changes nothing, the pattern times out, or the result is
    /// longer than <see cref="CustomRuleLimits.MaxFixLength"/> characters or has more than <see cref="CustomRuleLimits.MaxFixLines"/> lines.
    /// </summary>
    private static FindingFix? BuildFix(CustomRule rule, string lineText, int number, bool lastLineWithoutNewline)
    {
        if (rule.Replacement == null)
            return null;
        string replaced;
        try
        {
            replaced = rule.Pattern.Replace(lineText, rule.Replacement);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (string.Equals(replaced, lineText, StringComparison.Ordinal))
            return null;
        if (replaced.Length > CustomRuleLimits.MaxFixLength || replaced.Count(c => c == '\n') + 1 > CustomRuleLimits.MaxFixLines)
            return null;
        return new FindingFix
        {
            StartLine = number,
            EndLine = number,
            ReplacementText = replaced,
            Description = rule.Suggestion ?? $"Apply the replacement of rule '{rule.Id}'.",
            FinalLineLength = lastLineWithoutNewline ? lineText.Length : null
        };
    }

    private static Finding CreateFinding(CustomRule rule, string file, int line, FindingFix? fix) => new()
    {
        Id = rule.RuleName,
        Severity = rule.Severity,
        Rule = rule.RuleName,
        Message = rule.Message ?? $"Custom rule '{rule.Id}' matched.",
        File = file,
        Line = line,
        Category = "CustomRule",
        Suggestion = rule.Suggestion,
        Fix = fix,
        Confidence = 0.9
    };

    // The path as git writes it, keyed as the diff reader keys it (GitQuotedPath.Normalise): a backslash or a trailing space is part of the name.
    private static string NormalisePath(string path) => GitQuotedPath.Normalise(path);
}
