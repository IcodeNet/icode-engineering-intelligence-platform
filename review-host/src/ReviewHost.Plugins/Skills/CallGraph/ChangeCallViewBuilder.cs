using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;
using ReviewHost.Skills.Dimensions;
using TreeSitter;

namespace ReviewHost.Skills.CallGraph;

/// <summary>
/// Builds the call view of a change for <c>report.md</c>: the changed functions (diff lines mapped to the spans of the functions that tree-sitter
/// parses), their direct callers and callees in the changed files, and the calls between them. Deterministic and display-only: it never adds a
/// finding and never affects the gate. A call is drawn only when <see cref="ResolutionIndex"/> resolves it to one class or module of the parsed files
/// from what the caller's file declares (its own class or module, a typed name, a <c>new</c>, or an import); any other call is not drawn. When the view is larger than
/// <see cref="CallViewMermaid.MaxParticipants"/> participants or <see cref="CallViewMermaid.MaxMessages"/> messages, or when no call resolves,
/// there is no diagram and one analysis limit in the area <see cref="CallViewMermaid.LimitArea"/> says why.
/// </summary>
public sealed class ChangeCallViewBuilder : IDisposable
{
    /// <summary>The most changed source files that are parsed for the call view; a larger change has no diagram.</summary>
    public const int MaxFiles = 40;

    /// <summary>The most functions that are read from the changed source files for the call view; a larger change has no diagram.</summary>
    public const int MaxFunctions = 5_000;

    /// <summary>The most characters of changed source that are parsed for the call view in one run; a larger change has no diagram.</summary>
    public const int MaxCharacters = 2_000_000;

    private readonly Dictionary<string, Language> _languages = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>
    /// The call view, or null when there is none. <paramref name="changedFiles"/> are the analysed files (after <c>paths.exclude</c>) and
    /// <paramref name="unifiedDiff"/> their diff. Without a diff every parsed function counts as changed; with one, a file whose diff has no hunk (a rename) has no changed function.
    /// </summary>
    public CallViewDiagram? Build(string repoRoot, IReadOnlyList<string> changedFiles, string? unifiedDiff, AnalysisLimits? limits = null)
    {
        var sources = changedFiles
            .Select(f => f.Replace('\\', '/'))
            .Where(f => LanguageMap.IsSupported(f) && !ChangedFileClassifier.IsSkipped(f))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        if (sources.Count == 0)
            return null;
        if (sources.Count > MaxFiles)
        {
            limits?.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Cap,
                $"No call view is drawn: {sources.Count} changed source files are more than the {MaxFiles} that are parsed for it.", sources.Count);
            return null;
        }

        var changedLines = ChangedLines(unifiedDiff);
        var withoutDiff = string.IsNullOrWhiteSpace(unifiedDiff);
        var files = new List<ParsedFile>();
        var changed = new HashSet<ParsedFunction>(ReferenceEqualityComparer.Instance);
        var functionCount = 0;
        long characters = 0;
        foreach (var file in sources)
        {
            var read = SafeFileReader.ReadText(repoRoot, file);
            if (read.Status != SafeReadStatus.Ok || string.IsNullOrWhiteSpace(read.Text) || read.Text.Length > AstMetricsService.MaxFileCharacters)
                continue;
            characters += read.Text.Length;
            if (characters > MaxCharacters)
            {
                limits?.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Cap,
                    $"No call view is drawn: the changed source files hold more than the {MaxCharacters} characters that are parsed for it.");
                return null;
            }
            var parsed = Parse(file, read.Text, MaxFunctions - functionCount);
            if (parsed == null)
                continue;
            functionCount += parsed.Functions.Count;
            if (functionCount > MaxFunctions)
            {
                limits?.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Cap,
                    $"No call view is drawn: the changed source files hold more than the {MaxFunctions} functions that are read for it.");
                return null;
            }
            files.Add(parsed);
            if (withoutDiff)
            {
                foreach (var function in parsed.Functions)
                    changed.Add(function);
            }
            else if (changedLines.TryGetValue(file, out var lines))
            {
                MarkChanged(parsed.Functions, lines, changed);
            }
        }
        if (changed.Count == 0)
            return null;

        return Assemble(files, changed, limits);
    }

    /// <summary>The diagram of parsed files, the changed functions marked. Stops as soon as the view is larger than a diagram holds. Internal for tests.</summary>
    internal static CallViewDiagram? Assemble(IReadOnlyList<ParsedFile> files, IReadOnlySet<ParsedFunction> changed, AnalysisLimits? limits)
    {
        var index = new ResolutionIndex(files);
        var changedOwnerNames = new HashSet<(string Owner, string Name)>(changed.Select(f => (f.OwnerKey, f.Name)));
        var changedNames = new HashSet<string>(changed.Select(f => f.Name), StringComparer.Ordinal);

        var edges = new List<(string From, string To, string Callee)>();
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            foreach (var caller in file.Functions.OrderBy(f => f.StartLine).ThenBy(f => f.StartColumn))
            {
                foreach (var call in caller.Calls.OrderBy(c => c.Line).ThenBy(c => c.Column))
                {
                    var callerChanged = changed.Contains(caller);
                    // A call that neither leaves nor reaches a changed function is not resolved at all.
                    if (!callerChanged && !changedNames.Contains(call.Callee))
                        continue;
                    var owner = index.Resolve(file, caller, call);
                    if (owner == null)
                        continue;
                    if (!callerChanged && !changedOwnerNames.Contains((owner, call.Callee)))
                        continue;
                    edges.Add((caller.OwnerKey, owner, call.Callee));
                    foreach (var key in new[] { caller.OwnerKey, owner })
                    {
                        if (seen.Add(key))
                            order.Add(key);
                    }
                    if (order.Count > CallViewMermaid.MaxParticipants || edges.Count > CallViewMermaid.MaxMessages)
                    {
                        limits?.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Cap,
                            $"No call view is drawn: the change has more than the {CallViewMermaid.MaxParticipants} participants or {CallViewMermaid.MaxMessages} calls a diagram holds.");
                        return null;
                    }
                }
            }
        }

        if (edges.Count == 0)
        {
            limits?.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Skip,
                $"No call view is drawn: no call to or from the {changed.Count} changed function(s) resolves within the parsed files.", changed.Count);
            return null;
        }

        // Two participants with the same name (two `index.ts` modules, two `Handler` classes) are told apart by their path.
        var labels = order.ToDictionary(k => k, index.LabelOf, StringComparer.Ordinal);
        var duplicate = order.GroupBy(k => labels[k].Label, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var participants = order.Select(k =>
        {
            var (label, file) = labels[k];
            return new CallViewParticipant(k, duplicate.Contains(label) ? $"{label} ({file})" : label);
        }).ToList();
        var position = order.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i, StringComparer.Ordinal);
        var messages = edges.Select(e => new CallViewMessage(position[e.From], position[e.To], e.Callee)).ToList();
        return new CallViewDiagram(participants, messages);
    }

    /// <summary>The functions, types and imports of one file, or null when the language is not parsed or the parse fails.</summary>
    internal ParsedFile? Parse(string file, string content, int maxFunctions = MaxFunctions)
    {
        var languageId = LanguageMap.GetLanguageId(file);
        if (languageId == null)
            return null;
        try
        {
            NativeLibraryLocator.EnsureBaseDirectory();
            if (!_languages.TryGetValue(languageId, out var language))
            {
                language = LanguageMap.CreateLanguage(languageId);
                _languages[languageId] = language;
            }
            using var parser = new Parser(language);
            using var tree = parser.Parse(content);
            return tree?.RootNode == null ? null : CallGraphExtractor.Extract(file, tree.RootNode, maxFunctions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Marks each function that holds a changed line outside every named function nested in it. The functions are swept once in start order with a
    /// stack of the open spans, and the sorted changed lines are walked alongside: each line marks the innermost open function, and any other open
    /// function with the same span. Cost: one sort of the functions and of the lines.
    /// </summary>
    internal static void MarkChanged(IReadOnlyList<ParsedFunction> functions, IReadOnlySet<int> changedLines, ISet<ParsedFunction> changed)
    {
        if (functions.Count == 0 || changedLines.Count == 0)
            return;
        var sorted = functions.OrderBy(f => f.StartLine).ThenByDescending(f => f.EndLine).ThenBy(f => f.StartColumn).ToList();
        var lines = changedLines.OrderBy(l => l).ToArray();
        var stack = new List<ParsedFunction>();
        var next = 0;
        foreach (var line in lines)
        {
            while (next < sorted.Count && sorted[next].StartLine <= line)
            {
                var opening = sorted[next++];
                while (stack.Count > 0 && stack[^1].EndLine < opening.StartLine)
                    stack.RemoveAt(stack.Count - 1);
                stack.Add(opening);
            }
            while (stack.Count > 0 && stack[^1].EndLine < line)
                stack.RemoveAt(stack.Count - 1);
            if (stack.Count == 0)
                continue;
            // The innermost open function holds the line; an open function with the same span (one-line functions side by side) is changed too.
            var innermost = stack[^1];
            for (var i = stack.Count - 1; i >= 0 && stack[i].StartLine == innermost.StartLine && stack[i].EndLine == innermost.EndLine; i--)
                changed.Add(stack[i]);
        }
    }

    /// <summary>
    /// The changed lines of each file, as new-file line numbers: every added line, and for a removed line the new-file line where it was.
    /// Context lines are not changes. A file the diff names with no hunk has no entry. A file is keyed by its <c>+++</c> header as the diff reader
    /// keys it (<see cref="GitQuotedPath.NewHeaderPath"/>): a name git writes in quotes is decoded, and one that is not valid UTF-8 keeps the quoted text.
    /// </summary>
    internal static Dictionary<string, HashSet<int>> ChangedLines(string? unifiedDiff)
    {
        var reader = new ChangedLineReader();
        if (!string.IsNullOrEmpty(unifiedDiff))
        {
            foreach (var raw in unifiedDiff.Split('\n'))
                reader.Read(raw.TrimEnd('\r'));
        }
        return reader.Result;
    }

    /// <summary>Reads a diff one line at a time for <see cref="ChangedLines"/>.</summary>
    private sealed class ChangedLineReader
    {
        private string? _file;
        private int _newLine;
        private bool _inHunk;

        public Dictionary<string, HashSet<int>> Result { get; } = new(StringComparer.Ordinal);

        public void Read(string line)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                _file = null;
                _inHunk = false;
            }
            else if (!_inHunk && line.StartsWith("+++ ", StringComparison.Ordinal))
                _file = GitQuotedPath.NewHeaderPath(line[4..]);
            else if (line.StartsWith("@@ ", StringComparison.Ordinal))
                StartHunk(line);
            else if (_inHunk && _file != null)
                ReadHunkLine(line, _file);
        }

        // The new-file start of a hunk header; a header that does not read ends the hunk.
        private void StartHunk(string line)
        {
            var plus = line.IndexOf(" +", StringComparison.Ordinal);
            var end = plus < 0 ? -1 : line.IndexOfAny(new[] { ',', ' ' }, plus + 2);
            _inHunk = plus >= 0 && end > plus && int.TryParse(line[(plus + 2)..end], out _newLine);
        }

        private void ReadHunkLine(string line, string file)
        {
            if (line.StartsWith('+'))
            {
                Add(Result, file, _newLine);
                _newLine++;
            }
            else if (line.StartsWith('-'))
                Add(Result, file, _newLine);
            else if (line.StartsWith(' ') || line.Length == 0)
                _newLine++;
        }
    }

    private static void Add(Dictionary<string, HashSet<int>> result, string file, int line)
    {
        if (!result.TryGetValue(file, out var set))
        {
            set = new HashSet<int>();
            result[file] = set;
        }
        set.Add(line);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var language in _languages.Values)
            language.Dispose();
        _languages.Clear();
    }
}
