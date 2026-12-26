// The share of the pull request's added or changed executable lines that a coverage report from the caller's own test job marks as run.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Reads the coverage reports (Cobertura XML or LCOV) that the caller's test job wrote into the checkout, finds which added or changed lines of
/// the pull request are executable (the report lists them) and whether the tests ran each one, and reports the share that ran. Below
/// <c>changedLineCoverage.minimumPercent</c>, one finding at the configured severity; for each file with changed lines that did not run, one Info
/// finding that lists them (at most <see cref="MaxFindings"/>). It never runs tests. A missing, unreadable or unrecognised report fails nothing:
/// an Analysis limits entry says so. A report that the pull request itself adds or changes is not used, because the pull request could write any
/// numbers into it. Off by default (<c>changedLineCoverage.enabled</c>).
/// </summary>
public sealed class ChangedLineCoverageSkill : IReviewSkill
{
    /// <summary>The rule of every finding of this check, and the Analysis limits area of its notes.</summary>
    public const string RuleName = "ChangedLineCoverage";

    /// <summary>The id of the finding for coverage below the minimum.</summary>
    public const string BelowMinimumId = "ChangedLineCoverage-BelowMinimum";

    /// <summary>The id of the Info finding that gives the share when it meets the minimum.</summary>
    public const string TotalId = "ChangedLineCoverage-Total";

    /// <summary>The id of the Info finding per file that lists its changed lines the tests did not run.</summary>
    public const string UncoveredId = "ChangedLineCoverage-Uncovered";

    /// <summary>Files with uncovered lines reported per run; the rest are counted in one Analysis limits entry.</summary>
    public const int MaxFindings = 50;

    /// <summary>Line ranges listed in one file's finding; the rest are counted in its message.</summary>
    public const int MaxRangesListed = 20;

    public string Name => RuleName;
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) => !string.IsNullOrEmpty(context.PolicyPath);

    /// <summary>The coverage of one changed file: its changed executable lines and those of them the tests did not run.</summary>
    internal sealed record FileCoverage(string File, int Executable, IReadOnlyList<int> Uncovered);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadChangedLineCoverage(context.PolicyPath);
        if (!config.Enabled)
            return [];
        if (string.IsNullOrEmpty(context.UnifiedDiff))
        {
            Note(context, AnalysisLimitKinds.Skip, "There is no diff for this run, so the changed lines are not known and their coverage was not measured.");
            return [];
        }

        var expectedHead = Environment.GetEnvironmentVariable("EIP_HEAD_SHA") ?? Environment.GetEnvironmentVariable("GITHUB_HEAD_SHA");
        if (CheckoutMismatchNote(expectedHead, ReadCheckoutHead(context.RepoRoot)) is { } mismatch)
        {
            Note(context, AnalysisLimitKinds.Skip, mismatch);
            return [];
        }

        var changed = ChangedLines(context, config);
        if (changed.Count == 0)
            return [];
        var reports = ReadReports(context, config, changed.Keys);
        if (reports.Count == 0)
            return [];
        var files = Measure(context, changed, reports);
        return ToFindings(files, config, context.Limits);
    }

    /// <summary>The added lines per changed file, without the files that <c>changedLineCoverage.exclude</c> names. A file whose diff could not be followed is noted.</summary>
    private static Dictionary<string, List<int>> ChangedLines(ReviewContext context, ChangedLineCoverageConfig config)
    {
        var added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff);
        var result = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var file in added.Order.Where(f => !PathExclusion.IsExcluded(config.Exclude, f)))
            result[file] = added.ByFile[file].Select(l => l.Number).Distinct().ToList();
        var unparsed = added.UnparsedFiles.Count(f => !PathExclusion.IsExcluded(config.Exclude, f));
        if (unparsed > 0)
            Note(context, AnalysisLimitKinds.Skip, $"The diff of {unparsed} changed file(s) could not be followed, so some of their changed lines may not be counted.", unparsed);
        return result;
    }

    /// <summary>
    /// The reports that match <c>changedLineCoverage.reports</c> and can be read, holding only the files whose name matches a changed file.
    /// Each report that is skipped, and the case of no report at all, is noted in plain words.
    /// </summary>
    private static List<CoverageReport> ReadReports(ReviewContext context, ChangedLineCoverageConfig config, IEnumerable<string> changedFiles)
    {
        var names = new HashSet<string>(changedFiles.Select(CoveragePathMatcher.FileName), StringComparer.OrdinalIgnoreCase);
        var paths = CoverageReportFinder.Find(context.RepoRoot, config.Reports, out var truncated);
        if (truncated)
            Note(context, AnalysisLimitKinds.Cap, $"The search for coverage reports stopped at its limit ({CoverageLimits.MaxEntriesListed} entries or {CoverageLimits.MaxDepth} folder levels), so a report may have been missed.");
        var reports = new List<CoverageReport>();
        foreach (var path in TrustedReports(context, paths))
        {
            if (ReadOne(context, path, names) is { } report)
                reports.Add(report);
        }
        if (reports.Count == 0)
            Note(context, AnalysisLimitKinds.Skip, NoReportNote(config, paths.Count));
        return reports;
    }

    // The report paths that the pull request does not change, at most MaxReports of them.
    private static IEnumerable<string> TrustedReports(ReviewContext context, IReadOnlyList<string> paths)
    {
        var changedByPr = ChangedByPullRequest(context);
        var trusted = new List<string>();
        foreach (var path in paths)
        {
            if (changedByPr.Contains(path))
                Note(context, AnalysisLimitKinds.Skip, $"The coverage report '{PolicyLoader.SanitiseForMessage(path)}' is added or changed by this pull request, so it is not trusted and was not read.");
            else
                trusted.Add(path);
        }
        if (trusted.Count > CoverageLimits.MaxReports)
            Note(context, AnalysisLimitKinds.Cap, $"More than {CoverageLimits.MaxReports} coverage reports match; {trusted.Count - CoverageLimits.MaxReports} were not read.", trusted.Count - CoverageLimits.MaxReports);
        return trusted.Take(CoverageLimits.MaxReports);
    }

    /// <summary>Every path the pull request adds, changes or renames, read before <c>paths.exclude</c>, so excluding a report path does not hide a change to it.</summary>
    internal static HashSet<string> ChangedByPullRequest(ReviewContext context)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Paths as git writes them: a change to coverage\lcov.info (a backslash in the name) does not make coverage/lcov.info untrusted.
        foreach (var path in (context.PullRequestPaths ?? []).Concat(context.AllChangedFiles))
            set.Add(path.TrimStart('/'));
        var diff = context.FullUnifiedDiff;
        if (!string.IsNullOrEmpty(diff))
            set.UnionWith(UnifiedDiffLines.ParseAddedLines(diff).Files);
        return set;
    }

    private static CoverageReport? ReadOne(ReviewContext context, string path, IReadOnlySet<string> names)
    {
        var shown = PolicyLoader.SanitiseForMessage(path);
        var text = CoverageReportFinder.ReadReport(context.RepoRoot, path, out var status);
        if (text == null)
        {
            Note(context, AnalysisLimitKinds.Skip, $"The coverage report '{shown}' was not read ({Describe(status)}).");
            return null;
        }
        var report = CoverageReportParser.Parse(text, p => names.Contains(CoveragePathMatcher.FileName(p)));
        if (report == null)
            Note(context, AnalysisLimitKinds.Skip, $"The coverage report '{shown}' could not be understood as Cobertura XML or LCOV, so it was not used.");
        return report;
    }

    private static string Describe(SafeReadStatus status) => status switch
    {
        SafeReadStatus.SymbolicLink => "it is a symbolic link or under one",
        SafeReadStatus.TooLarge => $"it is larger than {CoverageLimits.MaxReportBytes / (1024 * 1024)} MB",
        SafeReadStatus.NotRegularFile => "it is not a regular file",
        SafeReadStatus.OutsideRepository => "it is outside the checkout",
        _ => "it could not be read",
    };

    private static string NoReportNote(ChangedLineCoverageConfig config, int found)
    {
        var globs = string.Join(", ", config.Reports.Select(g => $"'{PolicyLoader.SanitiseForMessage(g)}'"));
        return found == 0
            ? $"No coverage report matches changedLineCoverage.reports ({globs}), so the coverage of the changed lines was not measured. Check that the test job writes its report there before EIP runs."
            : "No coverage report could be used, so the coverage of the changed lines was not measured.";
    }

    /// <summary>The coverage of each changed file that a report names. Files that no report names, and report paths that match several changed files, are counted in notes.</summary>
    private static List<FileCoverage> Measure(ReviewContext context, Dictionary<string, List<int>> changed, IReadOnlyList<CoverageReport> reports)
    {
        var map = CoveragePathMatcher.Map(context.RepoRoot, reports, changed.Keys, out var ambiguous);
        var files = new List<FileCoverage>();
        foreach (var (file, lines) in changed)
        {
            if (!map.TryGetValue(file, out var hits))
                continue;
            var executable = lines.Where(hits.ContainsKey).OrderBy(l => l).ToList();
            files.Add(new FileCoverage(file, executable.Count, executable.Where(l => hits[l] <= 0).ToList()));
        }
        var missing = changed.Count - files.Count;
        if (missing > 0)
            Note(context, AnalysisLimitKinds.Skip, $"{missing} changed file(s) are not in any coverage report (for example documentation, configuration or code the tests never load), so their lines were not counted.", missing);
        if (ambiguous > 0)
            Note(context, AnalysisLimitKinds.Skip, $"{ambiguous} path(s) in the coverage reports match more than one changed file by their trailing folder names, so they were not used.", ambiguous);
        return files;
    }

    /// <summary>The share finding (below the minimum, or Info when it meets it) and one Info finding per file with uncovered lines, at most <see cref="MaxFindings"/>.</summary>
    internal static List<Finding> ToFindings(IReadOnlyList<FileCoverage> files, ChangedLineCoverageConfig config, AnalysisLimits limits)
    {
        var executable = files.Sum(f => f.Executable);
        if (executable == 0)
            return [];
        var uncovered = files.Sum(f => f.Uncovered.Count);
        var findings = new List<Finding> { TotalFinding(executable, executable - uncovered, config) };
        var withGaps = files.Where(f => f.Uncovered.Count > 0).OrderByDescending(f => f.Uncovered.Count).ThenBy(f => f.File, StringComparer.Ordinal).ToList();
        findings.AddRange(withGaps.Take(MaxFindings).Select(FileFinding));
        if (withGaps.Count > MaxFindings)
            limits.Record(RuleName, AnalysisLimitKinds.Cap,
                $"More than {MaxFindings} files have changed lines the tests did not run; {withGaps.Count - MaxFindings} more were not reported.", withGaps.Count - MaxFindings);
        return findings;
    }

    /// <summary>The share of covered lines as a percentage rounded down to one decimal place, so a share just under the minimum never shows as equal to it.</summary>
    public static double Percent(int covered, int executable) => Math.Floor(covered * 1000.0 / executable) / 10;

    /// <summary>
    /// True when covered / executable is below minimumPercent. Compared in decimal arithmetic, so a share that exactly meets a minimum with a
    /// decimal part (161 of 250 against 64.4) is not reported as below it because of a binary rounding error.
    /// </summary>
    internal static bool IsBelowMinimum(int covered, int executable, double minimumPercent) =>
        covered * 100m < (decimal)minimumPercent * executable;

    private static Finding TotalFinding(int executable, int covered, ChangedLineCoverageConfig config)
    {
        var percent = Percent(covered, executable);
        var below = IsBelowMinimum(covered, executable, config.MinimumPercent);
        var shown = percent.ToString("0.#", CultureInfo.InvariantCulture);
        var minimum = config.MinimumPercent.ToString("0.#", CultureInfo.InvariantCulture);
        return new Finding
        {
            Id = below ? BelowMinimumId : TotalId,
            Severity = below ? config.Severity : Severity.Info,
            Rule = RuleName,
            Message = $"The tests run {shown}% of the changed executable lines ({covered} of {executable}); the minimum is {minimum}%.",
            File = "",
            Category = "TestDiscipline",
            Suggestion = below ? "Add or extend tests that run the changed lines listed per file, or exclude generated code with changedLineCoverage.exclude." : null,
            Confidence = 0.9
        };
    }

    private static Finding FileFinding(FileCoverage file) => new()
    {
        Id = UncoveredId,
        Severity = Severity.Info,
        Rule = RuleName,
        Message = $"{file.Uncovered.Count} of the {file.Executable} changed executable lines in this file did not run in the tests: lines {Ranges(file.Uncovered)}.",
        File = file.File,
        Line = file.Uncovered[0],
        Category = "TestDiscipline",
        Suggestion = "Add a test that runs these lines.",
        Confidence = 0.9
    };

    /// <summary>Sorted line numbers as ranges (<c>3-5, 9</c>), at most <see cref="MaxRangesListed"/>, then a count of the ranges left out.</summary>
    internal static string Ranges(IReadOnlyList<int> lines)
    {
        var ranges = new List<(int Start, int End)>();
        foreach (var line in lines)
        {
            if (ranges.Count > 0 && ranges[^1].End + 1 == line)
                ranges[^1] = (ranges[^1].Start, line);
            else
                ranges.Add((line, line));
        }
        var text = string.Join(", ", ranges.Take(MaxRangesListed).Select(r => r.Start == r.End ? $"{r.Start}" : $"{r.Start}-{r.End}"));
        return ranges.Count > MaxRangesListed ? $"{text} and {ranges.Count - MaxRangesListed} more range(s)" : text;
    }

    /// <summary>
    /// The note to record when the checkout is not the pull request's head commit, or null when it is or either commit is unknown.
    /// The changed line numbers come from the diff of the head commit's files. On a <c>pull_request</c> event, <c>actions/checkout</c>
    /// checks out a test merge with the base by default, where a coverage report's line numbers can be shifted, so measuring would
    /// quietly use the wrong lines.
    /// </summary>
    internal static string? CheckoutMismatchNote(string? expectedHead, string? checkoutHead)
    {
        var expected = expectedHead?.Trim();
        var actual = checkoutHead?.Trim();
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual))
            return null;
        if (string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            return null;
        return "The checkout is not the pull request's head commit (it may be the test merge with the base that actions/checkout uses by default), "
            + "so a coverage report's line numbers may not match the changed lines and coverage was not measured. "
            + "Check out the head commit (ref: the pull request's head SHA) in the job that runs the tests and EIP.";
    }

    /// <summary>How long `git rev-parse HEAD` may take before it is stopped and the commit counts as unknown.</summary>
    internal const int GitTimeLimitMs = 10_000;

    // The commit the checkout is on, from `git rev-parse HEAD`, or null when git cannot say within GitTimeLimitMs.
    private static string? ReadCheckoutHead(string repoRoot)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add("-C");
            start.ArgumentList.Add(repoRoot);
            start.ArgumentList.Add("rev-parse");
            start.ArgumentList.Add("HEAD");
            using var process = System.Diagnostics.Process.Start(start);
            if (process == null)
                return null;
            // Read both streams in the background, so a full pipe cannot block git, and the time limit below holds.
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(GitTimeLimitMs))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                return null;
            }
            return process.ExitCode == 0 && output.Wait(GitTimeLimitMs) ? output.Result.Trim() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static void Note(ReviewContext context, string kind, string detail, int? count = null) =>
        context.Limits.Record(RuleName, kind, detail, count);
}
