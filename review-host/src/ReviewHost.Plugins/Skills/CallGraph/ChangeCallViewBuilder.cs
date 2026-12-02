using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;
using ReviewHost.Skills.Dimensions;
using TreeSitter;

namespace ReviewHost.Skills.CallGraph;

/// <summary>
/// Builds the call view of a change for <c>report.md</c>: the changed functions (diff lines mapped to the spans of the functions that tree-sitter
/// parses), their direct callers and callees in the changed files, and the calls between them. Deterministic and display-only: it never adds a
/// finding and never affects the gate. A call is drawn only when its name resolves within the parsed files to the functions of one class or module;
/// a name that two classes declare, or that no parsed file declares, is not drawn. When the view is larger than
/// <see cref="CallViewMermaid.MaxParticipants"/> participants or <see cref="CallViewMermaid.MaxMessages"/> messages, or when no call resolves,
/// there is no diagram and one analysis limit in the area <see cref="CallViewMermaid.LimitArea"/> says why.
/// </summary>
public sealed class ChangeCallViewBuilder : IDisposable
{
    /// <summary>The most changed source files that are parsed for the call view; a larger change has no diagram.</summary>
    public const int MaxFiles = 40;

    private static readonly HashSet<string> SelfReceivers = new(StringComparer.Ordinal) { "this", "self" };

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
        var functions = new List<ParsedFunction>();
        var changed = new HashSet<ParsedFunction>(ReferenceEqualityComparer.Instance);
        foreach (var file in sources)
        {
            var read = SafeFileReader.ReadText(repoRoot, file);
            if (read.Status != SafeReadStatus.Ok || string.IsNullOrWhiteSpace(read.Text) || read.Text.Length > AstMetricsService.MaxFileCharacters)
                continue;
            var parsed = Parse(file, read.Text);
            functions.AddRange(parsed);
            changedLines.TryGetValue(file, out var lines);
            foreach (var function in parsed)
            {
                if (withoutDiff || (lines != null && IsTouched(function, lines, parsed)))
                    changed.Add(function);
            }
        }
        if (changed.Count == 0)
            return null;

        return Assemble(functions, changed, limits);
    }

    /// <summary>The diagram of parsed functions, the changed ones marked. Internal for tests.</summary>
    internal static CallViewDiagram? Assemble(IReadOnlyList<ParsedFunction> functions, IReadOnlySet<ParsedFunction> changed, AnalysisLimits? limits)
    {
        var byName = functions.GroupBy(f => f.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var changedOwnersByName = new HashSet<(string Owner, string Name)>(changed.Select(f => (f.OwnerKey, f.Name)));
        var labels = new Dictionary<string, (string Label, string File)>(StringComparer.Ordinal);
        foreach (var f in functions)
            labels.TryAdd(f.OwnerKey, (f.OwnerLabel, f.File));

        var edges = new List<(string From, string To, string Callee)>();
        foreach (var caller in functions.OrderBy(f => f.File, StringComparer.Ordinal).ThenBy(f => f.StartLine).ThenBy(f => f.StartColumn))
        {
            foreach (var call in caller.Calls.OrderBy(c => c.Line).ThenBy(c => c.Column))
            {
                var owner = Resolve(caller, call, byName);
                if (owner == null)
                    continue;
                if (!changed.Contains(caller) && !changedOwnersByName.Contains((owner, call.Callee)))
                    continue;
                edges.Add((caller.OwnerKey, owner, call.Callee));
            }
        }

        if (edges.Count == 0)
        {
            limits?.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Skip,
                $"No call view is drawn: no call to or from the {changed.Count} changed function(s) resolves by name within the parsed files.", changed.Count);
            return null;
        }

        var order = new List<string>();
        foreach (var (from, to, _) in edges)
        {
            if (!order.Contains(from)) order.Add(from);
            if (!order.Contains(to)) order.Add(to);
        }
        if (order.Count > CallViewMermaid.MaxParticipants || edges.Count > CallViewMermaid.MaxMessages)
        {
            limits?.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Cap,
                $"No call view is drawn: the change has {order.Count} participant(s) and {edges.Count} call(s), more than the {CallViewMermaid.MaxParticipants} participants or {CallViewMermaid.MaxMessages} calls a diagram holds.",
                edges.Count);
            return null;
        }

        // Two participants with the same name (two `index.ts` modules, two `Handler` classes) are told apart by their path.
        var duplicate = order.GroupBy(k => labels[k].Label, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var participants = order.Select(k =>
        {
            var (label, file) = labels[k];
            return new CallViewParticipant(k, duplicate.Contains(label) ? $"{label} ({file})" : label);
        }).ToList();
        var index = order.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i, StringComparer.Ordinal);
        var messages = edges.Select(e => new CallViewMessage(index[e.From], index[e.To], e.Callee)).ToList();
        return new CallViewDiagram(participants, messages);
    }

    /// <summary>
    /// The owner the call resolves to, or null. A call on <c>this</c>, <c>self</c> or with no receiver resolves to the caller's own class or module when that
    /// declares the name. Otherwise it resolves when every parsed function of that name belongs to one class or module.
    /// </summary>
    internal static string? Resolve(ParsedFunction caller, CallSite call, IReadOnlyDictionary<string, List<ParsedFunction>> byName)
    {
        if (!byName.TryGetValue(call.Callee, out var candidates) || candidates.Count == 0)
            return null;
        if ((call.Receiver == null || SelfReceivers.Contains(call.Receiver)) && candidates.Any(c => c.OwnerKey == caller.OwnerKey))
            return caller.OwnerKey;
        var owners = candidates.Select(c => c.OwnerKey).Distinct(StringComparer.Ordinal).ToList();
        return owners.Count == 1 ? owners[0] : null;
    }

    /// <summary>The functions of one file, or none when the language is not parsed or the parse fails.</summary>
    internal IReadOnlyList<ParsedFunction> Parse(string file, string content)
    {
        var languageId = LanguageMap.GetLanguageId(file);
        if (languageId == null)
            return Array.Empty<ParsedFunction>();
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
            return tree?.RootNode == null ? Array.Empty<ParsedFunction>() : CallGraphExtractor.Extract(file, tree.RootNode);
        }
        catch
        {
            return Array.Empty<ParsedFunction>();
        }
    }

    /// <summary>
    /// A function is changed when a changed line falls inside its span and not inside a named function nested in it, so a change to a nested
    /// function does not mark the one around it.
    /// </summary>
    private static bool IsTouched(ParsedFunction function, IReadOnlySet<int> lines, IReadOnlyList<ParsedFunction> fileFunctions)
    {
        foreach (var line in lines)
        {
            if (line < function.StartLine || line > function.EndLine)
                continue;
            var nested = fileFunctions.Any(other => !ReferenceEquals(other, function)
                && other.StartLine >= function.StartLine && other.EndLine <= function.EndLine
                && (other.StartLine > function.StartLine || other.EndLine < function.EndLine)
                && line >= other.StartLine && line <= other.EndLine);
            if (!nested)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The changed lines of each file, as new-file line numbers: every added line, and for a removed line the new-file line where it was.
    /// Context lines are not changes. A file the diff names with no hunk has no entry.
    /// </summary>
    internal static Dictionary<string, HashSet<int>> ChangedLines(string? unifiedDiff)
    {
        var result = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(unifiedDiff))
            return result;
        string? file = null;
        var newLine = 0;
        var inHunk = false;
        foreach (var raw in unifiedDiff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                file = null;
                inHunk = false;
                continue;
            }
            if (!inHunk && line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var path = line[4..].Trim();
                file = path == "/dev/null" ? null : path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
                continue;
            }
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                var plus = line.IndexOf(" +", StringComparison.Ordinal);
                var end = plus < 0 ? -1 : line.IndexOfAny(new[] { ',', ' ' }, plus + 2);
                inHunk = plus >= 0 && end > plus && int.TryParse(line[(plus + 2)..end], out newLine);
                continue;
            }
            if (!inHunk || file == null)
                continue;
            if (line.StartsWith('+'))
            {
                Add(result, file, newLine);
                newLine++;
            }
            else if (line.StartsWith('-'))
                Add(result, file, newLine);
            else if (line.StartsWith(' ') || line.Length == 0)
                newLine++;
        }
        return result;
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
