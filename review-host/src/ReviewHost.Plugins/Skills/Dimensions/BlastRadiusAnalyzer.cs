using ReviewHost.Core;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Estimates blast radius by scanning the repo for files that import/reference the changed modules.
/// Files that import changed modules propagate breakage risk (DRS-OSS change metrics concept).
/// </summary>
public sealed class BlastRadiusAnalyzer : IDimensionAnalyzer
{
    public string Name => "BlastRadius";

    private const int DefaultThreshold = 20;

    public DimensionResult Analyze(ReviewContext context)
    {
        var skippedDirectories = new SkippedDirectoryCounter();
        var importerCount = EstimateImporterCount(context, skippedDirectories);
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
            Weight = 1.2,
            Level = level,
            Summary = $"~{importerCount} downstream importer(s) of changed modules." + SkippedNote(skippedDirectories.Count),
            Findings = findings
        };
    }

    // The note appears only when at least one directory is skipped, so the score and the usual summary are unchanged.
    private static string SkippedNote(int skipped) =>
        skipped > 0 ? $" {skipped} {(skipped == 1 ? "directory" : "directories")} could not be read and {(skipped == 1 ? "was" : "were")} skipped." : "";

    private sealed class SkippedDirectoryCounter
    {
        public int Count { get; set; }
    }

    private static int EstimateImporterCount(ReviewContext context, SkippedDirectoryCounter skippedDirectories)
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

        var pattern = string.Join("|", changedModuleNames.Select(Regex.Escape));
        var importPattern = $@"(?:import\s|require\s*\(|from\s+['""]|using\s).*(?:{pattern})";

        var importerCount = 0;
        try
        {
            var sourceExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".cs", ".ts", ".tsx", ".js", ".jsx", ".py", ".java" };

            var repoDir = new DirectoryInfo(context.RepoRoot);
            if (!repoDir.Exists)
                return 0;

            var changedSet = new HashSet<string>(
                context.ChangedFiles.Select(f => NormalizePath(f)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var fileInfo in EnumerateWorkspaceFiles(repoDir, skippedDirectories))
            {
                if (!sourceExtensions.Contains(fileInfo.Extension))
                    continue;

                var relativePath = Path.GetRelativePath(context.RepoRoot, fileInfo.FullName).Replace('\\', '/');
                if (changedSet.Contains(relativePath))
                    continue;

                if (fileInfo.Length > 512 * 1024)
                    continue;

                try
                {
                    var read = SafeFileReader.ReadText(context.RepoRoot, relativePath);
                    if (read.Status != SafeReadStatus.Ok)
                        continue;
                    var content = read.Text;
                    if (Regex.IsMatch(content, importPattern, RegexOptions.IgnoreCase))
                        importerCount++;
                }
                catch { }

                if (importerCount >= 100)
                    break;
            }
        }
        catch { }

        return importerCount;
    }

    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".eip-repo", ".eip-out", "node_modules", "bin", "obj" };

    /// <summary>
    /// Walks the workspace without entering skipped directories (EIP's own checkout and output, build and VCS folders)
    /// or symlinked / reparse-point directories. Directories that fail with an IO or permission error are skipped
    /// and counted in <paramref name="skippedDirectories"/>.
    /// </summary>
    private static IEnumerable<FileInfo> EnumerateWorkspaceFiles(DirectoryInfo root, SkippedDirectoryCounter skippedDirectories)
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
                skippedDirectories.Count++;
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
