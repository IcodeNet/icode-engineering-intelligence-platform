// The docstring check (prHygiene.docstrings): the share of changed functions that have a doc comment, read from the parsed source with no AI.
// A changed function is a named function or method (DocCommentReader.NamedDeclarationTypes) with at least one added line of the diff.

using System.Globalization;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Skills;

/// <summary>Whether the docstring check could measure the coverage of a run.</summary>
public enum DocstringCoverageState
{
    /// <summary>At least one changed function was found, so the coverage was measured.</summary>
    Measured,
    /// <summary>No changed function was found in a file the check reads, so there is nothing to document.</summary>
    NoFunctions,
    /// <summary>The run had no diff, or no changed file of a language the check reads could be parsed, so the check could not decide.</summary>
    NotMeasured
}

/// <summary>A changed function without a doc comment: its file, its name as the source writes it and the line it starts on.</summary>
public sealed record UndocumentedFunction(string File, string Name, int Line);

/// <summary>
/// The docstring coverage of a run: how many changed functions were found, how many have a doc comment, and the ones that do not.
/// <paramref name="Capped"/> is true when the file cap (<see cref="PrHygieneLimits.MaxDocstringFiles"/>) left changed files of a language the check reads unread,
/// so the counts cover only part of the change.
/// </summary>
public sealed record DocstringCoverage(DocstringCoverageState State, int Total, int Documented, IReadOnlyList<UndocumentedFunction> Undocumented, bool Capped = false)
{
    /// <summary>The coverage that the check could not measure.</summary>
    public static DocstringCoverage NotMeasured { get; } = new(DocstringCoverageState.NotMeasured, 0, 0, []);

    /// <summary>The share of changed functions with a doc comment, in whole per cent rounded down, so 79.9 per cent shows as 79 and never looks like 80.</summary>
    public int Percent => Total == 0 ? 100 : Documented * 100 / Total;

    /// <summary>True when the coverage reaches <paramref name="minCoverage"/> per cent, compared exactly (not on the rounded figure).</summary>
    public bool Meets(int minCoverage) => State != DocstringCoverageState.Measured || Documented * 100 >= minCoverage * Total;
}

/// <summary>The steps of <c>prHygiene.docstrings</c>: measuring the coverage of the changed functions, then judging it against the policy.</summary>
public static class DocstringCoverageCheck
{
    /// <summary>Finding id: the docstring coverage of the changed functions is below <c>prHygiene.docstrings.minCoverage</c>.</summary>
    public const string CoverageId = "PrHygiene-DocstringCoverage";
    /// <summary>The area of the Analysis limits entries of the docstring check.</summary>
    public const string LimitArea = "PrHygiene.Docstrings";
    /// <summary>The languages the check reads, for the sentences a person reads.</summary>
    public const string Languages = "C#, TypeScript, JavaScript, Python or Java";

    /// <summary>The "Why" of the Pre-merge checks row when no changed function was found.</summary>
    public const string NoFunctionsWhy = "No named function or method with an added line was found in a " + Languages + " file, so there is nothing to document.";
    /// <summary>The "Why" of a row that would pass but whose counts leave out changed files, because of the file cap.</summary>
    public static readonly string CappedWhy = string.Create(CultureInfo.InvariantCulture,
        $"More than {PrHygieneLimits.MaxDocstringFiles} changed {Languages} files have an added line and only the first {PrHygieneLimits.MaxDocstringFiles} were read, so the check did not decide.");
    /// <summary>The "Why" of the row when the check could not decide.</summary>
    public const string NotMeasuredWhy = "The changed source could not be parsed, or the run had no diff, so the docstring coverage was not measured.";

    /// <summary>The Analysis limits sentence when the check failed before it could count, for example because the parser library could not be loaded.</summary>
    public const string FailedDetail = "The docstring check could not parse the changed source (the parser could not be loaded or failed), so the coverage was not measured.";

    /// <summary>
    /// Measures the coverage. <paramref name="changedFiles"/> are the analysed files (after <c>paths.exclude</c>); a file that matches
    /// <see cref="PrDocstringsRule.ExcludePaths"/>, is not of a language the check reads or has no added line is not parsed. At most
    /// <see cref="PrHygieneLimits.MaxDocstringFiles"/> files are parsed: the rest are counted under Analysis limits and the result is marked
    /// <see cref="DocstringCoverage.Capped"/>, so its row cannot pass. A file that cannot be read or parsed is counted under Analysis limits.
    /// It never throws: the host calls it outside the plugin isolation, so any failure, a parser that cannot load included, gives
    /// <see cref="DocstringCoverage.NotMeasured"/> and one <see cref="LimitArea"/> skip entry.
    /// </summary>
    public static DocstringCoverage Measure(PrDocstringsRule rule, string repoRoot, IReadOnlyList<string> changedFiles, string? unifiedDiff, SafeReadSkips? skips, AnalysisLimits? limits) =>
        Measure(rule, repoRoot, changedFiles, unifiedDiff, skips, limits, () => new AstMetricsService());

    /// <summary><see cref="Measure(PrDocstringsRule, string, IReadOnlyList{string}, string?, SafeReadSkips?, AnalysisLimits?)"/> with the parser from <paramref name="serviceFactory"/> (tests).</summary>
    internal static DocstringCoverage Measure(PrDocstringsRule rule, string repoRoot, IReadOnlyList<string> changedFiles, string? unifiedDiff, SafeReadSkips? skips, AnalysisLimits? limits,
        Func<AstMetricsService> serviceFactory)
    {
        try
        {
            return MeasureFiles(rule, repoRoot, changedFiles, unifiedDiff, skips, limits, serviceFactory);
        }
        catch (Exception)
        {
            limits?.Record(LimitArea, AnalysisLimitKinds.Skip, FailedDetail);
            return DocstringCoverage.NotMeasured;
        }
    }

    private static DocstringCoverage MeasureFiles(PrDocstringsRule rule, string repoRoot, IReadOnlyList<string> changedFiles, string? unifiedDiff, SafeReadSkips? skips, AnalysisLimits? limits,
        Func<AstMetricsService> serviceFactory)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return DocstringCoverage.NotMeasured;
        // Paths compared exactly: src/A.py and src/a.py are two files, so neither lends its added lines to the other.
        var added = UnifiedDiffLines.ParseAddedLines(unifiedDiff, StringComparer.Ordinal);
        var files = changedFiles
            .Where(f => LanguageMap.IsSupported(f) && !PathExclusion.IsExcluded(rule.ExcludePaths, f) && added.ByFile.TryGetValue(f, out var lines) && lines.Count > 0)
            .ToList();
        if (files.Count == 0)
            return new DocstringCoverage(DocstringCoverageState.NoFunctions, 0, 0, []);
        var capped = files.Count > PrHygieneLimits.MaxDocstringFiles;
        if (capped)
        {
            limits?.Record(LimitArea, AnalysisLimitKinds.Cap, Invariant($"{files.Count - PrHygieneLimits.MaxDocstringFiles} changed file(s) beyond the first {PrHygieneLimits.MaxDocstringFiles} were not parsed, so their functions are not counted in the docstring coverage."), files.Count - PrHygieneLimits.MaxDocstringFiles);
            files = files.Take(PrHygieneLimits.MaxDocstringFiles).ToList();
        }

        using var service = serviceFactory();
        return Count(service, repoRoot, files, added, skips, limits) with { Capped = capped };
    }

    private static DocstringCoverage Count(AstMetricsService service, string repoRoot, List<string> files, AddedLines added, SafeReadSkips? skips, AnalysisLimits? limits)
    {
        int total = 0, documented = 0, unread = 0;
        var undocumented = new List<UndocumentedFunction>();
        foreach (var file in files)
        {
            var functions = Parse(service, repoRoot, file, skips);
            if (functions == null)
            {
                unread++;
                continue;
            }
            var addedLines = added.ByFile[file].Select(l => l.Number).ToHashSet();
            foreach (var function in functions.Where(f => HasAddedLine(f, addedLines)))
            {
                total++;
                if (function.HasDocComment)
                    documented++;
                else
                    undocumented.Add(new UndocumentedFunction(file, function.Name, function.StartLine));
            }
        }
        if (unread > 0)
            limits?.Record(LimitArea, AnalysisLimitKinds.Skip, Invariant($"{unread} changed file(s) could not be read or parsed, so their functions are not counted in the docstring coverage."), unread);
        if (total == 0)
            return unread > 0 ? DocstringCoverage.NotMeasured : new DocstringCoverage(DocstringCoverageState.NoFunctions, 0, 0, []);
        return new DocstringCoverage(DocstringCoverageState.Measured, total, documented, undocumented);
    }

    private static IReadOnlyList<DocumentableFunction>? Parse(AstMetricsService service, string repoRoot, string file, SafeReadSkips? skips)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        skips?.Record(read.Status, file);
        if (read.Status != SafeReadStatus.Ok || read.Text.Length > AstMetricsService.MaxFileCharacters)
            return null;
        return LanguageMap.GetLanguageId(file) is { } language ? service.TryFindDocumentable(read.Text, language) : null;
    }

    private static bool HasAddedLine(DocumentableFunction function, HashSet<int> addedLines)
    {
        for (var line = function.StartLine; line <= function.EndLine; line++)
        {
            if (addedLines.Contains(line))
                return true;
        }
        return false;
    }

    /// <summary>The finding of a coverage below <see cref="PrDocstringsRule.MinCoverage"/>, or none: one finding for the run, naming up to <see cref="PrHygieneLimits.MaxDocstringFunctionsNamed"/> functions without a doc comment.</summary>
    public static IReadOnlyList<Finding> Evaluate(PrDocstringsRule rule, DocstringCoverage coverage)
    {
        if (coverage.Meets(rule.MinCoverage))
            return [];
        var named = coverage.Undocumented.Take(PrHygieneLimits.MaxDocstringFunctionsNamed)
            .Select(f => Invariant($"{SafeName(f.Name)} ({f.File}:{f.Line})"));
        var more = coverage.Undocumented.Count - PrHygieneLimits.MaxDocstringFunctionsNamed;
        var list = string.Join(", ", named) + (more > 0 ? Invariant($" and {more} more") : "");
        return
        [
            PrHygieneSkill.Make(CoverageId, PrHygieneSkill.DocstringsRule, rule.Severity, rule.Mode,
                Invariant($"{CoverageSentence(coverage)}; the policy asks for at least {rule.MinCoverage}% (prHygiene.docstrings.minCoverage). Without a doc comment: {list}."),
                "Add a doc comment to each function listed: a /// or /** */ comment right above it in C#, a /** */ comment in TypeScript, JavaScript or Java, or a docstring as the first line of the body in Python.")
        ];
    }

    /// <summary>The counts in a sentence, for example "Doc comments on 3 of 5 changed functions (60%)".</summary>
    public static string CoverageSentence(DocstringCoverage coverage) =>
        Invariant($"Doc comments on {coverage.Documented} of {coverage.Total} changed {(coverage.Total == 1 ? "function" : "functions")} ({coverage.Percent}%)");

    /// <summary>The "Why" of a passing row with a measured coverage.</summary>
    public static string PassWhy(DocstringCoverage coverage, int minCoverage) =>
        Invariant($"{CoverageSentence(coverage)}, which meets the policy minimum of {minCoverage}%.");

    /// <summary>The "Why" of a row whose coverage is below the minimum, before the words that say whether it blocks the merge.</summary>
    public static string BelowWhy(DocstringCoverage coverage, int minCoverage) =>
        Invariant($"{CoverageSentence(coverage)}, below the policy minimum of {minCoverage}%");

    // A function name as the source writes it, kept to letters, digits, '_', '.' and '$', and cut to 80 characters, so no Markdown or HTML reaches the message.
    private static string SafeName(string name)
    {
        var kept = new string(TextNormaliser.StripInvisibleCharacters(name).Where(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '$').ToArray());
        if (kept.Length == 0)
            return "(unnamed)";
        return kept.Length > 80 ? kept[..79] + "…" : kept;
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
