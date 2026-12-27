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
    /// <summary>The longest file, in characters, that is parsed for function metrics.</summary>
    public const int MaxFileCharacters = 500_000;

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
        SafeReadSkips? skips = null,
        AnalysisLimits? limits = null)
    {
        var results = new List<FunctionMetrics>();
        var tooLong = 0;
        var changedRanges = DiffHunkParser.Parse(unifiedDiff);

        foreach (var relativePath in changedFiles)
        {
            var langId = LanguageMap.GetLanguageId(relativePath);
            if (langId == null)
                continue;

            // The path as git writes it, the key the hunk reader gives: a backslash is part of a name, so src\\x.js is not src/x.js.
            var normalizedRelative = relativePath;
            var read = SafeFileReader.ReadText(repoRoot, relativePath);
            skips?.Record(read.Status, relativePath);
            if (read.Status != SafeReadStatus.Ok)
                continue;
            var content = read.Text;

            if (string.IsNullOrWhiteSpace(content))
                continue;
            if (content.Length > MaxFileCharacters)
            {
                tooLong++;
                continue;
            }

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

        if (tooLong > 0)
            limits?.Record("PrRisk.AstMetrics", AnalysisLimitKinds.Skip, $"{tooLong} changed file(s) of more than {MaxFileCharacters} characters were not parsed, so their per-function complexity is not measured.", tooLong);

        return results;
    }

    /// <summary>
    /// Parses a single file and returns per-function metrics for all functions in it.
    /// </summary>
    public IReadOnlyList<FunctionMetrics> ParseFile(string filePath, string content, string languageId) =>
        TryParseFile(filePath, content, languageId) ?? Array.Empty<FunctionMetrics>();

    /// <summary>
    /// Parses a single file and returns per-function metrics for all functions in it, or null when the file could not be parsed (the parser for the
    /// language could not be loaded, or it gave no tree), so a caller can tell "no functions" from "not read".
    /// </summary>
    internal IReadOnlyList<FunctionMetrics>? TryParseFile(string filePath, string content, string languageId) =>
        TryParse(content, languageId, root => new ComplexityVisitor(filePath).Visit(root));

    /// <summary>
    /// Parses a single file and returns the named declarations that the docstring check counts (<see cref="DocCommentReader.FindDeclarations"/>), or null
    /// when the file could not be parsed, as <see cref="TryParseFile"/> does. The complexity traversal is not used, so its numbers do not change.
    /// </summary>
    internal IReadOnlyList<DocumentableFunction>? TryFindDocumentable(string content, string languageId) =>
        TryParse(content, languageId, root => DocCommentReader.FindDeclarations(root, languageId));

    // Parses content and reads the tree with read before the tree is freed, or gives null when the grammar cannot be loaded or gives no tree.
    private T? TryParse<T>(string content, string languageId, Func<Node, T> read) where T : class
    {
        try
        {
            NativeLibraryLocator.EnsureBaseDirectory();
            var language = GetOrCreateLanguage(languageId);
            using var parser = new Parser(language);
            using var tree = parser.Parse(content);
            return tree?.RootNode == null ? null : read(tree.RootNode);
        }
        catch
        {
            return null;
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
