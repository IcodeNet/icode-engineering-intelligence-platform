// Tests that depend on one operating system: an added test line whose result differs between Windows and Linux or macOS, with no platform guard. Minor.

using System;
using System.Collections.Generic;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;
using ReviewHost.Skills.Portability;

namespace ReviewHost.Skills;

/// <summary>
/// Gives one Minor finding per added line of a test file (C#, Python, Java, JavaScript or TypeScript) that uses something whose result differs between
/// the platforms the policy names, when the test has no platform guard: a path root or the path separator from the platform's API, a drive letter or
/// a <c>/tmp</c> path written in a string, or a file name that differs only in letter case from one earlier in the file. A guard is a platform check
/// (such as <c>OperatingSystem.IsWindows()</c>) or a skip anywhere in the same test. Only added lines are read for findings; the file at the head commit
/// is read for the guards when it agrees with the diff. Source files are not read. Off by default: <c>portability.platforms</c> turns it on.
/// </summary>
public sealed class PortabilitySkill : IReviewSkill
{
    /// <summary>The rule of every finding of this check.</summary>
    public const string RuleName = "Portability";

    /// <summary>The id of every finding of this check.</summary>
    public const string FindingId = "Portability-OsDependentTest";

    /// <summary>Lines reported per run; the rest are counted in one Analysis limits entry.</summary>
    public const int MaxFindings = 50;

    public string Name => RuleName;
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) => !string.IsNullOrEmpty(context.PolicyPath);

    /// <summary>One added line that the check reports.</summary>
    internal sealed record Hit(string File, int Line, string What, string Risk, string Fix);

    // A hit of one pattern, with the guard sentence of the file's language after the pattern's fix.
    private static Hit HitOf(string file, int line, string what, string risk, string fix) =>
        new(file, line, what, risk, fix + PortabilityPatterns.GuardSentence(PortabilityPatterns.LanguageOf(file)));

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadPortability(context.PolicyPath);
        if (!config.Enabled || string.IsNullOrEmpty(context.UnifiedDiff))
            return [];
        var added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff, StringComparer.Ordinal);
        var files = added.Order.Where(f => IsRead(f, config)).ToList();
        var hits = files.SelectMany(f => FileHits(context.RepoRoot, f, added.ByFile[f], config)).ToList();
        RecordUnparsed(added.UnparsedFiles.Count(f => IsRead(f, config)), context.Limits);
        return ToFindings(hits, config, context.Limits);
    }

    /// <summary>A test file of a language the pattern pack reads, not left out by <c>portability.exclude</c>.</summary>
    internal static bool IsRead(string file, PortabilityConfig config) =>
        PortabilityPatterns.LanguageOf(file) != PortabilityLanguage.None
        && InterfaceChangeRiskAnalyzer.IsTestFile(file)
        && (config.Exclude.Count == 0 || !PathExclusion.IsExcluded(config.Exclude, file));

    /// <summary>The reported lines of one test file, in line order.</summary>
    internal static List<Hit> FileHits(string repoRoot, string file, IReadOnlyList<ScanLine> lines, PortabilityConfig config)
    {
        var language = PortabilityPatterns.LanguageOf(file);
        var tests = new TestRegions(ContextOf(repoRoot, file, lines), language);
        var names = new Dictionary<string, (string Name, int Line)>(StringComparer.OrdinalIgnoreCase);
        var hits = new List<Hit>();
        foreach (var line in lines.OrderBy(l => l.Number))
        {
            if (PortabilityPatterns.IsCommentLine(line.Text, language))
                continue;
            var read = PortabilityLine.Read(line.Text, language);
            var caseHit = LetterCaseHit(file, line.Number, read, names);
            var hit = (config.ChecksPathShape ? PathHit(file, line.Number, read, language) : null) ?? (config.ChecksLetterCase ? caseHit : null);
            if (hit != null && !tests.IsGuarded(line.Number))
                hits.Add(hit);
        }
        return hits;
    }

    // The first API pattern found in the code of the line, else a drive letter or /tmp path in its strings.
    private static Hit? PathHit(string file, int number, PortabilityLine read, PortabilityLanguage language)
    {
        var api = PortabilityPatterns.ApiPatterns(language).FirstOrDefault(p => PortabilityPatterns.SafeIsMatch(p.Regex, read.Code));
        var pattern = api ?? new[] { PortabilityPatterns.DriveLetter, PortabilityPatterns.TmpPath }.FirstOrDefault(p => PortabilityPatterns.SafeIsMatch(p.Regex, read.Text));
        return pattern == null ? null : HitOf(file, number, pattern.Name, pattern.Risk, pattern.Fix);
    }

    // A string literal that looks like a file name and differs only in letter case from one seen earlier in the file. Every such literal is remembered.
    private static Hit? LetterCaseHit(string file, int number, PortabilityLine read, Dictionary<string, (string Name, int Line)> names)
    {
        Hit? hit = null;
        foreach (var literal in read.Literals.Where(l => PortabilityPatterns.SafeIsMatch(PortabilityPatterns.FileNameLiteral, l)))
        {
            if (!names.TryGetValue(literal, out var seen))
                names[literal] = (literal, number);
            else if (hit == null && !string.Equals(seen.Name, literal, StringComparison.Ordinal))
                hit = HitOf(file, number, $"{PortabilityPatterns.LetterCaseName} from one on line {seen.Line}", PortabilityPatterns.LetterCaseRisk, PortabilityPatterns.LetterCaseFix);
        }
        return hit;
    }

    /// <summary>
    /// The lines of the file to look for tests and guards in: the whole file at the head commit when it can be read and agrees with every added line,
    /// otherwise only the added lines.
    /// </summary>
    internal static IReadOnlyDictionary<int, string> ContextOf(string repoRoot, string file, IReadOnlyList<ScanLine> added)
    {
        var fallback = added.GroupBy(l => l.Number).ToDictionary(g => g.Key, g => g.First().Text);
        var read = SafeFileReader.ReadText(repoRoot, file);
        if (read.Status != SafeReadStatus.Ok)
            return fallback;
        var lines = read.Text.Split('\n').Select(t => t.TrimEnd('\r')).ToArray();
        var agrees = added.All(l => l.Number >= 1 && l.Number <= lines.Length && lines[l.Number - 1] == l.Text.TrimEnd('\r'));
        return agrees ? lines.Select((text, i) => (text, i)).ToDictionary(x => x.i + 1, x => x.text) : fallback;
    }

    /// <summary>
    /// Where each test of a file starts (its first attribute or decorator line) and which lines hold a guard. A test runs from its start to the line
    /// before the next test's start; lines before the first test form one more region.
    /// </summary>
    internal sealed class TestRegions
    {
        private readonly List<int> _starts;
        private readonly List<int> _guards;
        private readonly int _last;

        public TestRegions(IReadOnlyDictionary<int, string> lines, PortabilityLanguage language)
        {
            var code = lines.Where(kv => !PortabilityPatterns.IsCommentLine(kv.Value, language)).OrderBy(kv => kv.Key).ToList();
            var start = PortabilityPatterns.TestStartOf(language);
            var guard = PortabilityPatterns.GuardOf(language);
            _starts = code.Where(kv => PortabilityPatterns.SafeIsMatch(start, kv.Value)).Select(kv => WithAttributes(lines, kv.Key)).ToList();
            _guards = code.Where(kv => PortabilityPatterns.SafeIsMatch(guard, PortabilityLine.Read(kv.Value, language).Text)).Select(kv => kv.Key).ToList();
            _last = lines.Count == 0 ? 0 : lines.Keys.Max();
        }

        // The first line of the attribute or decorator block right above a test's first line, or the line itself.
        private static int WithAttributes(IReadOnlyDictionary<int, string> lines, int number)
        {
            var first = number;
            while (lines.TryGetValue(first - 1, out var above) && PortabilityPatterns.IsAttributeLine(above))
                first--;
            return first;
        }

        /// <summary>True when the test that holds line <paramref name="number"/> has a guard line.</summary>
        public bool IsGuarded(int number)
        {
            var from = _starts.Where(s => s <= number).DefaultIfEmpty(1).Max();
            var to = _starts.Where(s => s > number).Select(s => s - 1).DefaultIfEmpty(_last).Min();
            return _guards.Any(g => g >= from && g <= to);
        }
    }

    private static void RecordUnparsed(int files, AnalysisLimits limits)
    {
        if (files == 0)
            return;
        limits.Record(
            RuleName,
            AnalysisLimitKinds.Skip,
            $"The diff of {files} test file(s) could not be followed, so some of their added lines may not have been read for tests that depend on one operating system.",
            files);
    }

    private static List<Finding> ToFindings(List<Hit> hits, PortabilityConfig config, AnalysisLimits limits)
    {
        if (hits.Count > MaxFindings)
        {
            limits.Record(
                RuleName,
                AnalysisLimitKinds.Cap,
                $"{hits.Count} added test lines depend on one operating system; the first {MaxFindings} are reported and the other {hits.Count - MaxFindings} are not.",
                hits.Count - MaxFindings);
        }
        var platforms = string.Join(", ", config.Platforms);
        return hits.Take(MaxFindings).Select(h => ToFinding(h, platforms)).ToList();
    }

    // The message names the pattern and the platforms only, never the text of the line.
    private static Finding ToFinding(Hit hit, string platforms) => new()
    {
        Id = FindingId,
        Severity = Severity.Minor,
        Rule = RuleName,
        Message = $"This test line uses {hit.What}. {hit.Risk} The test has no platform check or skip, so it can pass on one of the platforms the policy names ({platforms}) and fail on another.",
        File = hit.File,
        Line = hit.Line,
        Category = "FunctionalCorrectness",
        Suggestion = hit.Fix,
        Confidence = 0.8,
    };
}
