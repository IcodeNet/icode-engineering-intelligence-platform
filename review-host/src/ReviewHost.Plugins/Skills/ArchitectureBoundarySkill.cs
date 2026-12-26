// Extracted from ArchitectureBoundaryPlugin. Enforces forbidden dependencies (path-based rules).

using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Enforces <c>architecture.forbiddenDependencies</c>. In <c>substring</c> mode (the default) a changed file under
/// <c>fromPrefix</c> that contains the <c>toPrefix</c> text anywhere is a finding, without a line number. In <c>imports</c> mode
/// the import statements of C#, TypeScript, JavaScript, Python and Java files are read with comments and strings ignored, and an
/// import on an added line that names <c>toPrefix</c> is a finding at that line; files of other languages are checked as text.
/// </summary>
public sealed class ArchitectureBoundarySkill : IReviewSkill
{
    public string Name => "ArchitectureBoundary";
    public string Version => "1.1";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath) && context.ChangedFiles.Count > 0;

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadArchitecture(context.PolicyPath);
        var findings = new List<Finding>(ConfigFindings.FromWarnings(config.Warnings));
        if (config.ForbiddenDependencies.Count == 0)
            return findings;

        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');
        var scan = config.MatchMode == ArchitectureMatchMode.Imports ? new ImportScan(context, repoRoot) : null;

        foreach (var rule in config.ForbiddenDependencies)
        {
            var fromPrefix = rule.FromPrefix.Replace('\\', '/').TrimEnd('/');
            var toPrefix = rule.ToPrefix.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(fromPrefix) || string.IsNullOrEmpty(toPrefix))
                continue;

            foreach (var file in context.ChangedFiles)
            {
                if (!PathPrefix.Matches(file, fromPrefix))
                    continue;

                var language = scan == null ? ImportLanguage.None : ImportExtractor.LanguageOf(file);
                var fileImports = scan != null && language != ImportLanguage.None ? scan.Get(file, language) : null;
                if (scan != null && language != ImportLanguage.None)
                {
                    if (fileImports == null)
                        continue;
                    if (!fileImports.Failed)
                    {
                        CheckImports(findings, fromPrefix, toPrefix, file, fileImports, scan);
                        continue;
                    }
                }

                CheckSubstring(context, repoRoot, findings, fromPrefix, toPrefix, file);
            }
        }

        return findings;
    }

    private static void CheckSubstring(ReviewContext context, string repoRoot, List<Finding> findings, string fromPrefix, string toPrefix, string file)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        context.ReadSkips.Record(read.Status, file);
        if (read.Status != SafeReadStatus.Ok)
            return;

        try
        {
            var content = read.Text;
            if (content.Contains(toPrefix, System.StringComparison.Ordinal))
            {
                findings.Add(new Finding
                {
                    Id = $"ArchitectureBoundary-{fromPrefix}-{toPrefix}",
                    Severity = Severity.Major,
                    Rule = "ArchitectureBoundary",
                    Message = $"File under '{fromPrefix}' must not reference '{toPrefix}'.",
                    File = file,
                    Category = "Architecture",
                    Suggestion = "Remove the dependency or move the code to satisfy layering.",
                    Confidence = 0.9
                });
            }
        }
        catch
        {
            // Skip unreadable files
        }
    }

    private static void CheckImports(List<Finding> findings, string fromPrefix, string toPrefix, string file, FileImports fileImports, ImportScan scan)
    {
        var path = file.Replace('\\', '/');
        while (path.StartsWith("./", System.StringComparison.Ordinal))
            path = path[2..];
        TsConfigPaths? tsConfig = null;
        if (fileImports.Language == ImportLanguage.Script)
        {
            try
            {
                tsConfig = scan.TsConfigFor(path);
            }
            catch (System.Exception)
            {
                // A tsconfig the host cannot use only turns alias resolution off for the file.
            }
        }
        var flagged = new HashSet<int>();

        foreach (var import in fileImports.Imports)
        {
            var line = FirstCheckedLine(import, fileImports.AddedLines);
            if (line == null)
                continue;
            var candidates = ImportResolver.Candidates(fileImports.Language, import, path, tsConfig);
            var matched = ImportResolver.FindMatch(candidates, toPrefix);
            if (matched == null || !flagged.Add(line.Value))
                continue;

            findings.Add(new Finding
            {
                Id = $"ArchitectureBoundary-{fromPrefix}-{toPrefix}",
                Severity = Severity.Major,
                Rule = "ArchitectureBoundary",
                Message = $"File under '{fromPrefix}' must not import '{toPrefix}': {Describe(matched, import)}.",
                File = file,
                Line = line.Value,
                Category = "Architecture",
                Suggestion = "Remove the import or move the code to satisfy layering.",
                Confidence = 0.95
            });
        }
    }

    /// <summary>The line to report: the first added line of the statement, or its first line when every line counts. Null when no line of the statement is added.</summary>
    private static int? FirstCheckedLine(ImportReference import, HashSet<int>? added)
    {
        if (added == null)
            return import.Line;
        for (var line = import.Line; line <= import.EndLine && line - import.Line < 5000; line++)
        {
            if (added.Contains(line))
                return line;
        }
        return null;
    }

    private static string Describe(string matched, ImportReference import)
    {
        var text = $"resolved import '{Echo(matched)}'";
        if (!string.Equals(matched, import.Specifier, System.StringComparison.Ordinal))
            text += $" (written as '{Echo(import.Specifier)}')";
        if (!string.IsNullOrEmpty(import.Alias))
            text += $", alias '{Echo(import.Alias)}'";
        return text;
    }

    /// <summary>File text is untrusted: control and format characters become <c>?</c> and long text is cut.</summary>
    private static string Echo(string value)
    {
        var cleaned = new string(value.Select(c => IsUnsafe(c) ? '?' : c).ToArray());
        return cleaned.Length <= 120 ? cleaned : cleaned[..120] + "...";
    }

    private static bool IsUnsafe(char c)
    {
        if (char.IsControl(c))
            return true;
        var category = char.GetUnicodeCategory(c);
        return category == System.Globalization.UnicodeCategory.Format
            || category == System.Globalization.UnicodeCategory.LineSeparator
            || category == System.Globalization.UnicodeCategory.ParagraphSeparator;
    }

    /// <summary>The imports of one file and the lines the pull request added to it. <see cref="AddedLines"/> is null when every line counts.</summary>
    private sealed class FileImports
    {
        public FileImports(ImportLanguage language, IReadOnlyList<ImportReference> imports, HashSet<int>? addedLines, bool failed)
        {
            Language = language;
            Imports = imports;
            AddedLines = addedLines;
            Failed = failed;
        }

        public ImportLanguage Language { get; }
        public IReadOnlyList<ImportReference> Imports { get; }
        public HashSet<int>? AddedLines { get; }

        /// <summary>True when the import reader failed on the file, so it is checked as text.</summary>
        public bool Failed { get; }
    }

    /// <summary>Reads each file once for all rules and caches the added lines and the tsconfig files.</summary>
    private sealed class ImportScan
    {
        private readonly ReviewContext _context;
        private readonly string _repoRoot;
        private readonly bool _hasDiff;
        private readonly AddedLines _added;
        private readonly Dictionary<string, FileImports?> _files = new(System.StringComparer.Ordinal);
        private readonly Dictionary<string, (bool Exists, TsConfigPaths? Config)> _tsConfigs = new(System.StringComparer.Ordinal);

        public ImportScan(ReviewContext context, string repoRoot)
        {
            _context = context;
            _repoRoot = repoRoot;
            _hasDiff = !string.IsNullOrEmpty(context.UnifiedDiff);
            _added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff);
        }

        /// <summary>The imports of a file, or null when it is not safe to read.</summary>
        public FileImports? Get(string file, ImportLanguage language)
        {
            if (_files.TryGetValue(file, out var cached))
                return cached;

            FileImports? result = null;
            var read = SafeFileReader.ReadText(_repoRoot, file);
            _context.ReadSkips.Record(read.Status, file);
            if (read.Status == SafeReadStatus.Ok)
            {
                var added = AddedLinesOf(file);
                try
                {
                    result = new FileImports(language, ImportExtractor.Extract(language, read.Text), added, false);
                }
                catch (System.Exception)
                {
                    result = new FileImports(language, [], added, true);
                }
            }
            _files[file] = result;
            return result;
        }

        /// <summary>The nearest <c>tsconfig.json</c> at or above the file's directory that has a <c>baseUrl</c> or <c>paths</c>, read from the checkout.</summary>
        public TsConfigPaths? TsConfigFor(string file)
        {
            var directory = ImportResolver.DirectoryOf(file);
            while (true)
            {
                var path = directory.Length == 0 ? "tsconfig.json" : directory + "/tsconfig.json";
                if (!_tsConfigs.TryGetValue(path, out var entry))
                {
                    var read = SafeFileReader.ReadText(_repoRoot, path);
                    _context.ReadSkips.Record(read.Status, path);
                    if (read.Status == SafeReadStatus.Ok)
                        entry = (true, TsConfigPaths.Parse(read.Text, directory));
                    else
                        entry = (false, null);
                    _tsConfigs[path] = entry;
                }
                if (entry.Exists)
                    return entry.Config;
                if (directory.Length == 0)
                    return null;
                directory = ImportResolver.DirectoryOf(directory);
            }
        }

        private HashSet<int>? AddedLinesOf(string file)
        {
            if (!_hasDiff)
                return null;
            // Keyed as the diff reader keys it, so the added lines of src\x.js are never taken for those of src/x.js.
            var path = GitQuotedPath.Normalise(file);
            if (_added.UnparsedFiles.Contains(path))
                return null;
            if (_added.ByFile.TryGetValue(path, out var lines))
                return lines.Select(l => l.Number).ToHashSet();
            // A file the diff names but adds no line to has nothing to check; a file the diff does not name is checked whole.
            return _added.Files.Contains(path) ? new HashSet<int>() : null;
        }
    }
}
