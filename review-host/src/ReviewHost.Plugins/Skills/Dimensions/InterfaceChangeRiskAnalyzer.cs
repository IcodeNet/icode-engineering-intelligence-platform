using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Detects modifications to public API surfaces, exported interfaces, and type contracts.
/// Interface changes carry backward-compatibility risk for downstream consumers.
/// Test files (<see cref="ReviewEffortEstimator.IsTest"/>, the test-expectation stacks and the common test folders and names) are no interface and
/// are not counted. In a Python file a public module-level <c>def</c>, <c>async def</c> or <c>class</c> counts (one at the start of its line, whose
/// name has no leading <c>_</c>, and, when the file at head lists its names in <c>__all__</c>, one of those names), and so does a public method or
/// nested class (an indented <c>def</c>, <c>async def</c> or <c>class</c> whose name has no leading <c>_</c>, so no dunder).
/// </summary>
public sealed class InterfaceChangeRiskAnalyzer : IDimensionAnalyzer
{
    public string Name => "InterfaceChangeRisk";

    private const int DefaultThreshold = 5;

    private static readonly string InterfacePattern =
        @"\bpublic\s+(interface|class|record|enum|abstract\s+class|sealed\s+class)\b" +
        @"|\bexport\s+(interface|type|class|enum|function|const|default)\b" +
        @"|\bexport\s+\{" +
        @"|\b(public|protected)\s+(virtual|abstract|override)\s+" +
        @"|\bdef\s+\w+\s*\(";

    // A Python definition at module level: at the very start of the line, so a method or a nested function (indented) is not one.
    private static readonly Regex PythonDefinition = new(
        @"^(?:async[ \t]+def|def|class)[ \t]+([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A Python def, async def or class inside a class or function: indented.
    private static readonly Regex PythonMethod = new(
        @"^[ \t]+(?:async[ \t]+def|def|class)[ \t]+([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Most files that get a finding in one run. A summary says how many more files have interface changes, and the run records a cap limit.</summary>
    public const int MaxFileFindings = 5;

    private const string FindingId = "PrRisk-InterfaceChangeRisk";

    /// <summary>
    /// One added line that matches the interface pattern: the file it is in (empty when the diff names none), its line in the new file (null when no
    /// hunk header gave it) and, in a Python file, the name it defines.
    /// </summary>
    internal readonly record struct InterfaceChange(string File, int? Line, string? Name = null);

    public DimensionResult Analyze(ReviewContext context)
    {
        var changes = RespectAll(context.RepoRoot, FindInterfaceChanges(context.UnifiedDiff));
        var changeCount = changes.Count;
        var rawScore = NormalizeToUnit(changeCount, DefaultThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();
        var omitted = 0;

        if (changeCount >= DefaultThreshold)
        {
            var perFile = changes
                .GroupBy(c => c.File, StringComparer.Ordinal)
                .Select(g => (File: g.Key, Count: g.Count(), First: g.Min(c => c.Line)))
                .OrderByDescending(f => f.Count)
                .ThenBy(f => f.File, StringComparer.Ordinal)
                .ToList();

            // Each file has its own finding, so a baseline dismissal can name it and a reader sees where the change is.
            // A diff without file headers gives one group with no file, and so one finding with no file.
            omitted = Math.Max(0, perFile.Count - MaxFileFindings);
            if (omitted > 0)
                context.Limits.Record("PrRisk.InterfaceChangeRisk", AnalysisLimitKinds.Cap,
                    $"{perFile.Count} files change public interfaces; findings are raised for the {MaxFileFindings} with the most changes, and {omitted} more are not listed.", omitted);

            foreach (var file in perFile.Take(MaxFileFindings))
            {
                var where = file.First is { } line ? $", the first at line {line}" : "";
                findings.Add(new Finding
                {
                    Id = FindingId,
                    Severity = Severity.Minor,
                    Rule = "PrRisk",
                    Message = $"Changes {file.Count} public interface/API surface(s) here{where}; the PR changes {changeCount} in {perFile.Count} file(s), threshold is {DefaultThreshold}.",
                    File = file.File,
                    Line = file.First,
                    Category = "Risk",
                    Suggestion = "Verify backward compatibility and update contract tests for modified public interfaces.",
                    Confidence = 0.75,
                    RuleDocUrl = PrRiskRuleDocs.GetUrl(FindingId)
                });
            }
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = 1.3,
            Level = level,
            Summary = $"{changeCount} public interface/API change(s) detected." +
                      (omitted > 0 ? $" {omitted} more file(s) with interface changes are not listed." : ""),
            Findings = findings
        };
    }

    internal static int CountInterfaceChanges(string? unifiedDiff) => FindInterfaceChanges(unifiedDiff).Count;

    /// <summary>
    /// Every added line that matches the interface pattern, with its file and its line in the new file, in diff order.
    /// The parse follows the hunk counts of each <c>@@ -a,b +c,d @@</c> header, so a <c>+++ </c> line is a file header only outside a hunk
    /// and directly after a <c>--- </c> line; an added line whose text starts with <c>++</c> never changes the file.
    /// An added line whose text starts with <c>++</c> is not counted. A diff with no file headers gives changes with an empty file;
    /// one with no hunk header gives changes with no line.
    /// </summary>
    internal static List<InterfaceChange> FindInterfaceChanges(string? unifiedDiff)
    {
        var walker = new DiffWalker();
        if (!string.IsNullOrEmpty(unifiedDiff))
        {
            foreach (var raw in unifiedDiff.Split('\n'))
                walker.Read(raw.TrimEnd('\r'));
        }
        return walker.Changes;
    }

    // Walks a unified diff line by line, following the hunk counts, and collects the added lines that are interface changes.
    private sealed class DiffWalker
    {
        public List<InterfaceChange> Changes { get; } = [];
        private string _file = "";
        private string? _oldHeader;
        private int _oldRemaining;
        private int _newRemaining;
        private int? _newLine;

        public void Read(string line)
        {
            // A header where the counts promised more lines is not a content line: the hunk was cut short.
            if (InHunk && (line.StartsWith("diff --git ", StringComparison.Ordinal) || HunkHeader.IsMatch(line)))
            {
                _oldRemaining = 0;
                _newRemaining = 0;
            }
            if (InHunk)
                ReadHunkLine(line);
            else
                ReadHeaderLine(line);
        }

        private bool InHunk => _oldRemaining > 0 || _newRemaining > 0;

        private void ReadHunkLine(string line)
        {
            if (line.StartsWith('\\'))
                return;
            if (line.StartsWith('+'))
            {
                if (!line.StartsWith("+++", StringComparison.Ordinal))
                    Added(line[1..]);
                _newLine++;
                _newRemaining--;
                return;
            }
            _oldRemaining--;
            if (line.StartsWith('-'))
                return;
            _newLine++;
            _newRemaining--;
        }

        // Each kind of line outside a hunk has its own step; the first that takes the line ends the read.
        private void ReadHeaderLine(string line)
        {
            if (FileStart(line) || OldHeader(line) || NewHeader(line) || RenameTo(line) || HunkStart(line))
                return;
            LooseAddedLine(line);
        }

        private bool FileStart(string line)
        {
            if (!line.StartsWith("diff --git ", StringComparison.Ordinal))
                return false;
            _file = "";
            _oldHeader = null;
            _newLine = null;
            return true;
        }

        private bool OldHeader(string line)
        {
            if (!line.StartsWith("--- ", StringComparison.Ordinal))
                return false;
            _oldHeader = line[4..];
            return true;
        }

        private bool NewHeader(string line)
        {
            if (!line.StartsWith("+++ ", StringComparison.Ordinal) || _oldHeader == null)
                return false;
            _file = NewPathOf(line[4..], _oldHeader);
            _oldHeader = null;
            return true;
        }

        private bool RenameTo(string line)
        {
            if (!line.StartsWith("rename to ", StringComparison.Ordinal))
                return false;
            _file = NormalizePath(GitQuotedPath.Unquote(line["rename to ".Length..].Trim()));
            return true;
        }

        private bool HunkStart(string line)
        {
            var m = HunkHeader.Match(line);
            if (!m.Success)
                return false;
            StartHunk(m);
            return true;
        }

        // An added line outside any hunk (a diff without hunk headers) still counts, with the line it has when known.
        private void LooseAddedLine(string line)
        {
            if (!line.StartsWith('+') || line.StartsWith("+++", StringComparison.Ordinal))
                return;
            Added(line[1..]);
            _newLine++;
        }

        private void StartHunk(Match m)
        {
            _oldRemaining = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1;
            _newLine = int.Parse(m.Groups[2].Value);
            _newRemaining = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1;
        }

        private void Added(string text)
        {
            if (Match(_file, text) is { } name)
                Changes.Add(new InterfaceChange(_file, _newLine, name.Length == 0 ? null : name));
        }
    }

    // Null when the added line is no interface change; otherwise the Python name it defines, or "" in any other file. A test file and a
    // documentation file (ChangedFileClassifier: Markdown and other doc types, and any file under a docs folder) have none.
    private static string? Match(string file, string text)
    {
        if (file.Length > 0 && (IsTestFile(file) || ChangedFileClassifier.Classify(file) == ChangedFileKind.Documentation))
            return null;
        if (!IsPython(file))
            return Regex.IsMatch(text, InterfacePattern, RegexOptions.IgnoreCase) ? "" : null;
        var definition = PythonDefinition.Match(text);
        if (definition.Success)
            return definition.Groups[1].Value.StartsWith('_') ? null : definition.Groups[1].Value;
        // A public method or nested class (an indented def, async def or class): counted, but not filtered by __all__, which lists module-level names only.
        var method = PythonMethod.Match(text);
        return method.Success && !method.Groups[1].Value.StartsWith('_') ? "" : null;
    }

    /// <summary>
    /// A test file for the interface count: <see cref="ReviewEffortEstimator.IsTest"/>, except that a file named only by a <c>Spec</c> or <c>Specs</c>
    /// suffix (<c>OrderSpec.cs</c>) is a test only inside a test folder or test project, because outside one such a name is often a production type
    /// (a specification object).
    /// </summary>
    internal static bool IsTestFile(string path)
    {
        if (!ReviewEffortEstimator.IsTest(path))
            return false;
        return !SpecSuffix.IsMatch(path) || TestFolder.IsMatch(path);
    }

    private static readonly Regex SpecSuffix = new(
        @"(^|/)[^/]*Specs?\.(cs|fs|vb|java|kt|kts|scala)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex TestFolder = new(
        @"(^|/)([Tt]ests?|__tests__|[Ss]pecs?|[^/]*\.(Tests?|Specs?|UnitTests|IntegrationTests))/|(^|/)src/test/",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static bool IsPython(string file) =>
        file.EndsWith(".py", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pyi", StringComparison.OrdinalIgnoreCase);

    // Drops the Python definitions whose name the file's __all__ (read at head) does not list. A file without a readable, literal __all__ keeps them all.
    internal static List<InterfaceChange> RespectAll(string repoRoot, List<InterfaceChange> changes)
    {
        var lists = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        return changes.Where(change =>
        {
            if (change.Name == null)
                return true;
            if (!lists.TryGetValue(change.File, out var names))
                lists[change.File] = names = PythonAllNames.Read(repoRoot, change.File);
            return names == null || names.Contains(change.Name);
        }).ToList();
    }

    private static readonly Regex HunkHeader = new(
        @"^@@ -\d{1,9}(?:,(\d{1,9}))? \+(\d{1,9})(?:,(\d{1,9}))? @@",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    // The new path of a "+++ " header: a trailing tab-separated timestamp removed, a C-quoted path unquoted, "/dev/null" is no file.
    // A leading "b/" is the diff prefix, and is removed only when the old header has its "a/" (or is /dev/null).
    private static string NewPathOf(string header, string oldHeader)
    {
        var path = GitQuotedPath.Unquote(header.Split('\t')[0].Trim());
        if (path == "/dev/null")
            return "";
        var old = GitQuotedPath.Unquote(oldHeader.Split('\t')[0].Trim());
        var prefixed = old == "/dev/null" || old.StartsWith("a/", StringComparison.Ordinal);
        return NormalizePath(prefixed && path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path);
    }
}
