// Extracted from SecretScanPlugin. Regex-based secret detection.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class SecretScanSkill : IReviewSkill
{
    public string Name => "SecretScan";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadSecretScan(context.PolicyPath);
        if (!config.Enabled || config.Patterns.Count == 0)
            return [];

        var findings = new List<Finding>();
        var matchers = Compile(config);
        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');

        // The secret scan reads the whole change: paths.exclude does not apply to it, because a secret in a generated file leaks all the same.
        // Only secretScan.excludePaths removes a path from the scan.
        var fullDiff = context.FullUnifiedDiff;
        if (!string.IsNullOrEmpty(fullDiff))
        {
            var diff = config.ExcludePaths.Count == 0
                ? fullDiff
                : UnifiedDiffLines.RemoveFiles(fullDiff, p => PathExclusion.IsExcluded(config.ExcludePaths, p));
            if (!string.IsNullOrEmpty(diff))
                ScanDiff(diff, config, matchers, findings, repoRoot, context.ReadSkips);
        }
        else
        {
            foreach (var file in context.AllChangedFiles)
            {
                if (config.ExcludePaths.Count > 0 && PathExclusion.IsExcluded(config.ExcludePaths, file))
                    continue;
                var read = SafeFileReader.ReadText(repoRoot, file);
                context.ReadSkips.Record(read.Status, file);
                if (read.Status == SafeReadStatus.Ok)
                    ScanContent(read.Text, file, config, matchers, findings);
            }
        }

        return findings;
    }

    /// <summary>
    /// Scans the added lines of the diff. A finding's line is the line's number in the file at the pull request head, taken from
    /// the hunk headers, so it matches the file for new and modified files alike. A file whose diff the parser cannot follow
    /// (see <see cref="AddedLines.UnparsedFiles"/>) is scanned whole through <see cref="SafeFileReader"/>, so a secret is never
    /// dropped without a finding; a result already found on the parsed lines is not added twice.
    /// </summary>
    private static void ScanDiff(string diff, SecretScanConfig config, IReadOnlyList<Matcher> matchers, List<Finding> findings, string repoRoot, SafeReadSkips skips)
    {
        var added = UnifiedDiffLines.ParseAddedLines(diff);
        foreach (var file in added.Order)
        {
            foreach (var line in added.ByFile[file])
            {
                foreach (var matcher in matchers)
                {
                    try
                    {
                        if (matcher.Regex.IsMatch(line.Text))
                        {
                            findings.Add(CreateFinding(matcher.Pattern.Severity ?? config.Severity, matcher.Pattern.Id, file, line.Number));
                        }
                    }
                    catch (RegexMatchTimeoutException) { }
                }
            }
        }

        foreach (var file in added.UnparsedFiles)
        {
            var read = SafeFileReader.ReadText(repoRoot, file);
            skips.Record(read.Status, file);
            if (read.Status != SafeReadStatus.Ok)
                continue;
            var whole = new List<Finding>();
            ScanContent(read.Text, file, config, matchers, whole);
            foreach (var f in whole)
            {
                if (!findings.Any(e => e.Id == f.Id && e.File == f.File && e.Line == f.Line))
                    findings.Add(f);
            }
        }
    }

    private static void ScanContent(string content, string file, SecretScanConfig config, IReadOnlyList<Matcher> matchers, List<Finding> findings)
    {
        var lineNum = 0;
        foreach (var line in content.Split('\n'))
        {
            lineNum++;
            foreach (var matcher in matchers)
            {
                try
                {
                    if (matcher.Regex.IsMatch(line))
                    {
                        findings.Add(CreateFinding(matcher.Pattern.Severity ?? config.Severity, matcher.Pattern.Id, file, lineNum));
                    }
                }
                catch (RegexMatchTimeoutException) { }
            }
        }
    }

    private sealed record Matcher(SecretPattern Pattern, Regex Regex);

    /// <summary>
    /// Builds each pattern once per run, culture-invariant and with <see cref="SecretScanLimits.MatchTimeout"/>, so that the scan does not rebuild a pattern per line
    /// (the static <c>Regex</c> cache holds 15 patterns) and a pattern that runs long is skipped for the line instead of stalling the run.
    /// </summary>
    private static IReadOnlyList<Matcher> Compile(SecretScanConfig config) =>
        config.Patterns
            .Select(p => new Matcher(p, new Regex(p.Regex, RegexOptions.CultureInvariant, SecretScanLimits.MatchTimeout)))
            .ToList();

    // The message names the pattern and never the matched text: a finding carries no part of the secret into findings.json, report.md, results.sarif or a log.
    private static Finding CreateFinding(Severity severity, string patternId, string file, int line)
    {
        return new Finding
        {
            Id = $"SecretScan-{patternId}",
            Severity = severity,
            Rule = "SecretScan",
            Message = $"Potential secret detected (pattern: {patternId}).",
            File = file,
            Line = line,
            Category = "Security",
            Suggestion = "Remove the secret and use a secure alternative (e.g. env var, secret store).",
            Confidence = 0.95
        };
    }
}
