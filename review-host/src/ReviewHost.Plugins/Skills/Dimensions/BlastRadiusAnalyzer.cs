using System.Diagnostics;
using System.Text.RegularExpressions;
using ReviewHost.Core;
using ReviewHost.Contracts;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Estimates blast radius by scanning the repo for files that import/reference the changed modules.
/// Files that import changed modules propagate breakage risk (DRS-OSS change metrics concept).
/// The scan finds an import keyword, then looks for any changed module name in the rest of that line with one
/// automaton lookup, so its cost does not grow with the number of changed files. It is bounded by a file cap and a
/// wall-clock budget; when either stops it, the summary says so and the count is a lower bound.
/// </summary>
public sealed class BlastRadiusAnalyzer : IBudgetedDimensionAnalyzer
{
    public string Name => "BlastRadius";

    private const int DefaultThreshold = 20;
    private const double Weight = 1.2;
    private const int MaxImporters = 100;
    private const long MaxFileBytes = 512 * 1024;

    /// <summary>The most source files one run reads.</summary>
    public const int DefaultMaxFiles = 20000;

    /// <summary>The longest the scan runs.</summary>
    public static readonly TimeSpan DefaultTimeBudget = TimeSpan.FromSeconds(10);

    // An import keyword; the changed module name must follow it on the same line.
    private static readonly Regex ImportKeyword = new(
        @"(?:import\s|require\s*\(|from\s+['""]|using\s)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(2));

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".ts", ".tsx", ".js", ".jsx", ".py", ".java" };

    private readonly TimeSpan _timeBudget;
    private readonly int _maxFiles;

    public BlastRadiusAnalyzer(TimeSpan? timeBudget = null, int maxFiles = DefaultMaxFiles)
    {
        _timeBudget = timeBudget ?? DefaultTimeBudget;
        _maxFiles = maxFiles > 0 ? maxFiles : DefaultMaxFiles;
    }

    public DimensionResult Analyze(ReviewContext context) => Analyze(context, AnalysisBudget.Unlimited());

    public DimensionResult Analyze(ReviewContext context, AnalysisBudget budget)
    {
        if (budget.IsExhausted)
            return SkippedDimension.Result(Name, "Blast radius", "time budget", Weight);

        var scan = new ScanState();
        var importerCount = EstimateImporterCount(context, scan, budget.RemainingUpTo(_timeBudget));
        RecordLimits(context, scan);
        var rawScore = NormalizeToUnit(importerCount, DefaultThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (importerCount >= DefaultThreshold)
        {
            findings.Add(new Finding
            {
                Id = "PrRisk-BlastRadius",
                Severity = Severity.Info,
                Rule = "PrRisk",
                Message = $"Estimated blast radius: {importerCount} file(s) import changed modules; threshold is {DefaultThreshold}.",
                File = "",
                Category = "Risk",
                Suggestion = "Verify downstream consumers are unaffected or update integration tests accordingly.",
                Confidence = 0.65,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-BlastRadius")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = Weight,
            Level = level,
            Summary = $"~{importerCount} downstream importer(s) of changed modules." + SkippedNote(scan.SkippedDirectories) + CapNote(scan),
            Findings = findings
        };
    }

    // Each note appears only when it applies, so the score and the usual summary are unchanged.
    private static string SkippedNote(int skipped) =>
        skipped > 0 ? $" {skipped} {(skipped == 1 ? "directory" : "directories")} could not be read and {(skipped == 1 ? "was" : "were")} skipped." : "";

    private string CapNote(ScanState scan)
    {
        var note = "";
        if (scan.PatternTimeouts > 0)
            note += $" {scan.PatternTimeouts} {(scan.PatternTimeouts == 1 ? "file was" : "files were")} skipped because matching its text took too long.";
        if (scan.Cap == ScanCap.Time)
            note += $" The scan stopped at its time budget after {scan.FilesScanned} source file(s), so the count is a lower bound.";
        else if (scan.Cap == ScanCap.Files)
            note += $" The scan stopped at its limit of {_maxFiles} source files, so the count is a lower bound.";
        return note;
    }

    /// <summary>Records what stopped or narrowed the scan on <see cref="ReviewContext.Limits"/>, so the report and the run summary say that the count is a lower bound.</summary>
    private void RecordLimits(ReviewContext context, ScanState scan)
    {
        const string area = "PrRisk.BlastRadius";
        if (scan.Cap == ScanCap.Time)
            context.Limits.Record(area, AnalysisLimitKinds.Timeout, $"The importer scan stopped at its time budget after {scan.FilesScanned} source file(s); the blast radius count is a lower bound.", scan.FilesScanned);
        else if (scan.Cap == ScanCap.Files)
            context.Limits.Record(area, AnalysisLimitKinds.Cap, $"The importer scan stopped at its limit of {_maxFiles} source files; the blast radius count is a lower bound.", _maxFiles);
        if (scan.PatternTimeouts > 0)
            context.Limits.Record(area, AnalysisLimitKinds.Timeout, $"{scan.PatternTimeouts} source file(s) were skipped because matching their text took too long; the blast radius count is a lower bound.", scan.PatternTimeouts);
        if (scan.OversizeFiles > 0)
            context.Limits.Record(area, AnalysisLimitKinds.Skip, $"{scan.OversizeFiles} source file(s) larger than {MaxFileBytes / 1024} KB were not scanned for imports; the blast radius count is a lower bound.", scan.OversizeFiles);
        if (scan.SkippedDirectories > 0)
            context.Limits.Record(area, AnalysisLimitKinds.Skip, $"{scan.SkippedDirectories} director{(scan.SkippedDirectories == 1 ? "y" : "ies")} could not be read and {(scan.SkippedDirectories == 1 ? "was" : "were")} not scanned; the blast radius count is a lower bound.", scan.SkippedDirectories);
    }

    private enum ScanCap
    {
        None,
        Time,
        Files
    }

    private sealed class ScanState
    {
        public int SkippedDirectories { get; set; }
        public int FilesScanned { get; set; }
        public int PatternTimeouts { get; set; }
        public int OversizeFiles { get; set; }
        public ScanCap Cap { get; set; }
    }

    private int EstimateImporterCount(ReviewContext context, ScanState scan, TimeSpan timeLimit)
    {
        var changedModuleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in context.ChangedFiles)
        {
            var n = NormalizePath(file);
            if (!IsImportableFile(n))
                continue;
            var name = Path.GetFileNameWithoutExtension(n);
            if (!string.IsNullOrEmpty(name))
                changedModuleNames.Add(name);
        }

        if (changedModuleNames.Count == 0)
            return 0;

        var matcher = new ModuleNameMatcher(changedModuleNames);

        var importerCount = 0;
        try
        {
            var repoDir = new DirectoryInfo(context.RepoRoot);
            if (!repoDir.Exists)
                return 0;

            var changedSet = new HashSet<string>(
                context.ChangedFiles.Select(f => NormalizePath(f)),
                StringComparer.OrdinalIgnoreCase);

            var clock = Stopwatch.StartNew();
            foreach (var fileInfo in EnumerateWorkspaceFiles(repoDir, scan))
            {
                if (clock.Elapsed >= timeLimit)
                {
                    scan.Cap = ScanCap.Time;
                    break;
                }

                if (!SourceExtensions.Contains(fileInfo.Extension))
                    continue;

                var relativePath = Path.GetRelativePath(context.RepoRoot, fileInfo.FullName).Replace('\\', '/');
                if (changedSet.Contains(relativePath))
                    continue;

                if (fileInfo.Length > MaxFileBytes)
                {
                    scan.OversizeFiles++;
                    continue;
                }

                if (scan.FilesScanned >= _maxFiles)
                {
                    scan.Cap = ScanCap.Files;
                    break;
                }
                scan.FilesScanned++;

                try
                {
                    var read = SafeFileReader.ReadText(context.RepoRoot, relativePath);
                    if (read.Status != SafeReadStatus.Ok)
                        continue;
                    if (ImportsAnyModule(read.Text, matcher))
                        importerCount++;
                }
                catch (RegexMatchTimeoutException)
                {
                    scan.PatternTimeouts++;
                }
                catch { }

                if (importerCount >= MaxImporters)
                    break;
            }
        }
        catch { }

        return importerCount;
    }

    /// <summary>
    /// True when a line holds an import keyword followed, later on that line, by the name of a changed module (any case).
    /// The text after the first keyword of a line holds the text after every later keyword of that line, so a line is
    /// checked once. A keyword whose whitespace runs over a line break reads the next line, as the keyword pattern does.
    /// </summary>
    private static bool ImportsAnyModule(string content, ModuleNameMatcher matcher)
    {
        var text = content.AsSpan();
        var checkedUpTo = -1;
        foreach (var keyword in ImportKeyword.EnumerateMatches(text))
        {
            var tailStart = keyword.Index + keyword.Length;
            if (tailStart <= checkedUpTo)
                continue;

            var lineLength = text[tailStart..].IndexOf('\n');
            var tailEnd = lineLength < 0 ? text.Length : tailStart + lineLength;
            if (matcher.ContainsAny(text[tailStart..tailEnd]))
                return true;
            checkedUpTo = tailEnd;
        }
        return false;
    }

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".eip-repo", ".eip-out", "node_modules", "bin", "obj" };

    /// <summary>
    /// Walks the workspace without entering skipped directories (EIP's own checkout and output, build and VCS folders)
    /// or symlinked / reparse-point directories. Directories that fail with an IO or permission error are skipped
    /// and counted in <paramref name="scan"/>.
    /// </summary>
    private static IEnumerable<FileInfo> EnumerateWorkspaceFiles(DirectoryInfo root, ScanState scan)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<DirectoryInfo> subDirs;
            IEnumerable<FileInfo> files;
            try
            {
                subDirs = dir.EnumerateDirectories().ToList();
                files = dir.EnumerateFiles().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                scan.SkippedDirectories++;
                continue;
            }

            foreach (var file in files)
                yield return file;

            foreach (var sub in subDirs)
            {
                if (SkippedDirectoryNames.Contains(sub.Name))
                    continue;
                if (sub.LinkTarget != null || sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                pending.Push(sub);
            }
        }
    }

    private static bool IsImportableFile(string path) =>
        path.EndsWith(".cs") || path.EndsWith(".ts") || path.EndsWith(".tsx") ||
        path.EndsWith(".js") || path.EndsWith(".jsx") || path.EndsWith(".py") || path.EndsWith(".java");
}
