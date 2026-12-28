using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

public sealed class ComponentComplexityAnalyzer : IDimensionAnalyzer
{
    public string Name => "ComponentComplexity";

    /// <summary>The points that each changed component file adds to the signal, before the keywords of its added lines.</summary>
    internal const int PointsPerComponentFile = 3;

    // The extensions of front-end source code. A file under a component folder counts only with one of these, so a C# or Python file in a
    // folder named "components" is not a UI component.
    private static readonly HashSet<string> FrontEndExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".mts", ".cts", ".vue", ".svelte" };

    // The endings of TypeScript type declaration files, which describe types and hold no component.
    private static readonly string[] TypeDeclarationEndings = [".d.ts", ".d.mts", ".d.cts"];

    public DimensionResult Analyze(ReviewContext context)
    {
        var config = LoadConfig(context);
        // Files are keyed as git writes them, the key the diff readers give, so src/a.tsx and src\a.tsx stay two files; only matching reads a
        // normalised form. A file the diff deletes is not counted, also when the changed file list still names it: it has no added lines and is
        // gone. A path the diff deletes and adds again (a type change, such as a link replaced by a file) is a file at head and still counts.
        var (added, deletedPaths) = ChangeWalkthroughBuilder.AddedAndDeleted(context.UnifiedDiff);
        var deleted = deletedPaths.Where(p => !added.Contains(p)).ToHashSet(StringComparer.Ordinal);
        var componentFiles = context.ChangedFiles
            .Where(p => !deleted.Contains(p) && IsComponentFile(p, config.ComponentPathIndicators))
            .ToHashSet(StringComparer.Ordinal);

        // Only the keywords of the component files' added lines count: tests, other source files and documentation add nothing.
        var (_, _, _, contributions) = AnalyzeDiffComplexitySignalsWithLocations(context.UnifiedDiff);
        var keywords = contributions.Where(c => componentFiles.Contains(c.File)).Sum(c => c.Total);
        var score = componentFiles.Count * PointsPerComponentFile + keywords;
        var threshold = config.WarnIfComponentComplexityOver;
        var rawScore = NormalizeToUnit(score, threshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (score > threshold)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-ComponentComplexity",
                Severity = Severity.Minor,
                Rule = "PrRisk",
                Message = $"Component complexity signal is {score}; threshold is {threshold}.",
                File = "",
                Category = "Risk",
                Suggestion = "Focus review on heavily changed components and split UI logic into smaller units where possible.",
                Confidence = 0.85,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-ComponentComplexity")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = config.Weights.ComponentComplexity,
            Level = level,
            Summary = $"{componentFiles.Count} component file(s), complexity signal {score}.",
            Findings = findings
        };
    }

    /// <summary>
    /// True when <paramref name="path"/> is a UI component file by one of <paramref name="indicators"/> (<c>prRisk.componentPathIndicators</c>) and is
    /// not a test file (<see cref="ReviewEffortEstimator.IsTest"/>), a type declaration file or a Storybook story (<see cref="IsTypeDeclarationOrStory"/>).
    /// An indicator that starts with a dot is a file extension, such as <c>.tsx</c>;
    /// any other indicator is a folder name or folder path, such as <c>components</c>, and matches a file under that folder that has a front-end
    /// source extension (<c>.ts</c>, <c>.js</c>, <c>.tsx</c>, <c>.jsx</c>, <c>.vue</c>, <c>.svelte</c> and the module forms of TypeScript and
    /// JavaScript). Letter case is ignored. A name that is not valid UTF-8, which git writes quoted (<c>"src/app/bad\377.tsx"</c>), is matched as it
    /// reads as text (<see cref="GitQuotedPath.DisplayForm"/>), and backslashes are read as folder separators for matching only.
    /// </summary>
    internal static bool IsComponentFile(string path, IReadOnlyList<string> indicators)
    {
        var normalized = NormalizePath(GitQuotedPath.DisplayForm(path));
        return !ReviewEffortEstimator.IsTest(normalized) && !IsTypeDeclarationOrStory(normalized) && indicators.Any(i => MatchesComponentIndicator(normalized, i));
    }

    /// <summary>
    /// True when the file name of <paramref name="path"/> is a TypeScript type declaration file (<c>.d.ts</c>, <c>.d.mts</c> or <c>.d.cts</c>), which only
    /// describes types, or a Storybook story (<c>.stories.</c> or the older <c>.story.</c> in the name, such as <c>Button.stories.tsx</c>), which only
    /// shows a component. Letter case is ignored; only the file name is read, so a folder named <c>stories</c> does not count. Fixed, not set by policy.
    /// </summary>
    private static bool IsTypeDeclarationOrStory(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return TypeDeclarationEndings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            || name.Contains(".stories.", StringComparison.OrdinalIgnoreCase)
            || name.Contains(".story.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesComponentIndicator(string path, string? indicator)
    {
        var i = NormalizePath(indicator ?? string.Empty).Trim().Trim('/');
        if (i.Length == 0)
            return false;
        if (i.StartsWith('.'))
            return path.EndsWith(i, StringComparison.OrdinalIgnoreCase);
        var slash = path.LastIndexOf('/');
        var folder = slash < 0 ? "/" : "/" + path[..slash] + "/";
        return FrontEndExtensions.Contains(Path.GetExtension(path)) && folder.Contains("/" + i + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses unified diff and returns complexity totals plus per-file/line contributions
    /// so callers can attach findings to specific locations (industry practice: link to file:line).
    /// Only the added lines of files that carry code count, by the same rule as the cognitive complexity diff proxy (<see cref="ChangedFileClassifier.IsSkippedForChurn"/>):
    /// documentation (including any file under a <c>docs</c> directory), binaries and config-only files such as lock files add nothing, so the words "if" or
    /// "return" in a sentence are not read as code. CI and deploy definitions (such as <c>.github/workflows/*.yml</c>) and dependency manifests (<c>package.json</c>)
    /// do count: a workflow's <c>if:</c> keys and <c>run:</c> scripts are decision logic. A diff with none of these lines gives 0 conditional, 0 branching,
    /// no contributions and a cyclomatic proxy of 1 (one path, no decisions), the same as an empty diff.
    /// </summary>
    internal static (int Conditional, int Branching, int CyclomaticProxy, IReadOnlyList<CyclomaticContribution> Contributions) AnalyzeDiffComplexitySignalsWithLocations(string? unifiedDiff)
    {
        if (string.IsNullOrEmpty(unifiedDiff))
            return (0, 0, 1, Array.Empty<CyclomaticContribution>());

        var walker = new DiffLineWalker();
        var contributions = new List<CyclomaticContribution>();
        // Whether the current file's lines count. A line before the first header, or after "+++ /dev/null", has no file and counts, as before
        // (the classifier calls an empty path Source).
        var counts = true;
        foreach (var line in unifiedDiff.Split('\n'))
        {
            var kind = walker.Read(line);
            if (kind == DiffLineKind.FileHeader)
                counts = !ChangedFileClassifier.IsSkippedForChurn(walker.File);
            if (kind != DiffLineKind.NewSide)
                continue;
            if (counts && walker.AddedCode(line) is { } code)
                contributions.Add(Signals(walker, code));
            walker.Advance();
        }

        var conditional = contributions.Sum(c => c.Conditional);
        var branching = contributions.Sum(c => c.Branching);
        contributions.RemoveAll(c => string.IsNullOrEmpty(c.File) || c.Total == 0);
        return (conditional, branching, conditional + branching + 1, contributions);
    }

    // The conditional and branching counts of one added line, at the walker's file and line.
    private static CyclomaticContribution Signals(DiffLineWalker walker, string code)
    {
        var c = CountMatches(code, @"\bif\b|\belse\s+if\b|\bswitch\b|\?\s*[^:]*\s*:");
        var b = CountMatches(code, @"\bcase\b|\bcatch\b|\breturn\b|\bthrow\b|\bbreak\b|\bcontinue\b");
        c += CountMatches(code, @"&&|\|\|");
        return new CyclomaticContribution(walker.File, walker.Line, c, b);
    }

    internal readonly record struct CyclomaticContribution(string File, int Line, int Conditional, int Branching)
    {
        public int Total => Conditional + Branching;
    }

    private static PrRiskConfig LoadConfig(ReviewContext context) =>
        string.IsNullOrEmpty(context.PolicyPath) ? new PrRiskConfig() : PolicyLoader.LoadPrRisk(context.PolicyPath);
}
