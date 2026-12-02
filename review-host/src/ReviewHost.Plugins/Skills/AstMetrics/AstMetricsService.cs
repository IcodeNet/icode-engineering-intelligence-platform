using ReviewHost.Contracts;
using ReviewHost.Core;
using TreeSitter;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Computes per-function complexity metrics using tree-sitter AST parsing.
/// Falls back gracefully when files can't be read or languages aren't supported.
/// </summary>
public sealed class AstMetricsService : IDisposable
{
    private readonly Dictionary<string, Language> _languages = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>
    /// Analyzes all supported changed files and returns per-function metrics
    /// for functions that overlap with diff-changed lines.
    /// </summary>
    public IReadOnlyList<FunctionMetrics> AnalyzeChangedFunctions(
        string repoRoot,
        IReadOnlyList<string> changedFiles,
        string? unifiedDiff,
        SafeReadSkips? skips = null)
    {
        var results = new List<FunctionMetrics>();
        var changedRanges = DiffHunkParser.Parse(unifiedDiff);

        foreach (var relativePath in changedFiles)
        {
            var langId = LanguageMap.GetLanguageId(relativePath);
            if (langId == null)
                continue;

            var normalizedRelative = relativePath.Replace('\\', '/');
            var read = SafeFileReader.ReadText(repoRoot, relativePath);
            skips?.Record(read.Status, relativePath);
            if (read.Status != SafeReadStatus.Ok)
                continue;
            var content = read.Text;

            if (string.IsNullOrWhiteSpace(content) || content.Length > 500_000)
                continue;

            var fileFunctions = ParseFile(normalizedRelative, content, langId);
            if (fileFunctions.Count == 0)
                continue;

            if (changedRanges.TryGetValue(normalizedRelative, out var ranges))
            {
                results.AddRange(fileFunctions.Where(
                    f => DiffHunkParser.IsTouched(f.StartLine, f.EndLine, ranges)));
            }
            else
            {
                results.AddRange(fileFunctions);
            }
        }

        return results;
    }

    /// <summary>
    /// Parses a single file and returns per-function metrics for all functions in it.
    /// </summary>
    public IReadOnlyList<FunctionMetrics> ParseFile(string filePath, string content, string languageId)
    {
        try
        {
            NativeLibraryLocator.EnsureBaseDirectory();
            var language = GetOrCreateLanguage(languageId);
            using var parser = new Parser(language);
            using var tree = parser.Parse(content);
            if (tree?.RootNode == null)
                return Array.Empty<FunctionMetrics>();

            var visitor = new ComplexityVisitor(filePath);
            return visitor.Visit(tree.RootNode);
        }
        catch
        {
            return Array.Empty<FunctionMetrics>();
        }
    }

    /// <summary>
    /// Convenience: check whether AST analysis is available (repo root exists, at least one file is supported).
    /// </summary>
    public static bool CanAnalyze(string? repoRoot, IReadOnlyList<string> changedFiles)
    {
        if (string.IsNullOrEmpty(repoRoot) || !Directory.Exists(repoRoot))
            return false;
        return changedFiles.Any(LanguageMap.IsSupported);
    }

    private Language GetOrCreateLanguage(string languageId)
    {
        if (!_languages.TryGetValue(languageId, out var lang))
        {
            lang = LanguageMap.CreateLanguage(languageId);
            _languages[languageId] = lang;
        }
        return lang;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var lang in _languages.Values)
            lang.Dispose();
        _languages.Clear();
    }
}
