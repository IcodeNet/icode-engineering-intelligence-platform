// The diff reading behind the callers and operators line: inputs and outputs of actions and reusable workflows, policy and schema keys, and environment
// variable names. Counts only: no key, name or line text leaves this file.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills;

/// <summary>
/// The checkout and the repository policy file, and the files read from the checkout, at most <see cref="CallerImpactBuilder.MaxFilesRead"/>; and the
/// files read at the head commit, at most as many again.
/// </summary>
internal sealed class CallerImpactFileRules(string? repoRoot, string? repositoryPolicyPath, string? headSha = null)
{
    private readonly Dictionary<string, string[]?> _read = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]?> _atHead = new(StringComparer.Ordinal);
    private readonly GitBaseCommitReader? _headReader =
        string.IsNullOrEmpty(repoRoot) || string.IsNullOrWhiteSpace(headSha) ? null : new GitBaseCommitReader(repoRoot, headSha, SafeFileReader.MaxFileBytes);

    public string? RepositoryPolicyPath { get; } = repositoryPolicyPath;

    /// <summary>The matches of the run that ran past their time limit.</summary>
    public CallerImpactTimeouts Timeouts { get; } = new();

    /// <summary>The lines of the file at head, or null when there is no checkout, the file cannot be read safely, or the read cap is spent.</summary>
    public string[]? HeadLines(string file)
    {
        if (string.IsNullOrEmpty(repoRoot) || file.Length == 0)
            return null;
        if (_read.TryGetValue(file, out var cached))
            return cached;
        if (_read.Count >= CallerImpactBuilder.MaxFilesRead)
            return null;
        var result = SafeFileReader.ReadText(repoRoot, file);
        var lines = result.Status == SafeReadStatus.Ok ? result.Text.Replace("\r", "", StringComparison.Ordinal).Split('\n') : null;
        _read[file] = lines;
        return lines;
    }

    /// <summary>
    /// The lines of the file at the head commit, read with <c>git cat-file blob</c> (<see cref="GitBaseCommitReader"/>, given the head commit), or null when
    /// there is no checkout or head commit, the commit id is not a full one or is not in the checkout, the file is not in it, git ran past its time limit, or
    /// the read cap is spent.
    /// </summary>
    public string[]? HeadCommitLines(string file)
    {
        if (_headReader == null || file.Length == 0)
            return null;
        if (_atHead.TryGetValue(file, out var cached))
            return cached;
        if (_atHead.Count >= CallerImpactBuilder.MaxFilesRead)
            return null;
        var result = _headReader.Read(file);
        var lines = result.Status == BaseFileStatus.Read ? result.Content!.Replace("\r", "", StringComparison.Ordinal).Split('\n') : null;
        _atHead[file] = lines;
        return lines;
    }
}

/// <summary>What a file is to the scan.</summary>
internal enum CallerImpactFileKind
{
    None,
    Action,
    ReusableWorkflow,
    Policy,
    Schema,
    ExampleEnvironment,
    Source
}

/// <summary>One key line of YAML: the keys of the mappings it sits in, outermost first, its own key and its value (empty for a mapping that opens).</summary>
internal readonly record struct YamlKeyLine(string[] Parents, string Key, string Value)
{
    /// <summary>The key path of the line: its parents and its own key, joined by <see cref="YamlKeyTracker.PathSeparator"/>.</summary>
    public string Path => YamlKeyTracker.Join(Parents, Key);
}

/// <summary>
/// Follows the keys of a YAML file line by line by their indentation, so a line of a hunk can be placed in its section (for example
/// <c>on.workflow_call.inputs</c>). It reads key lines only, so a list item or a block of text does not move it; the lines inside a quoted value that runs
/// over several lines, and those inside a block scalar (also after an anchor or a tag, and also one that is a list entry, as in <c>- |</c> or <c>- - |</c>), are no keys. A mapping that carries only an anchor (<c>gate: &amp;settings</c>) is a parent like any other. A flow mapping on one line
/// (<c>{id: a, mode: error}</c>, as a value or as a list entry) gives the key paths of its keys through <see cref="ReadPaths"/>. Bounded: a regex with a match
/// timeout per line; a match that runs past it counts as no match and is counted in the <see cref="CallerImpactTimeouts"/> the tracker is given.
/// </summary>
internal sealed class YamlKeyTracker(CallerImpactTimeouts? timeouts = null)
{
    private readonly CallerImpactTimeouts _timeouts = timeouts ?? CallerImpactTimeouts.Uncounted;

    /// <summary>Joins the keys of a path; the key pattern never matches it, so a key with a dot in it is not read as two keys.</summary>
    public const char PathSeparator = '\u001f';

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex KeyLine = new(
        @"^(?<lead>[ ]*(?:-[ ]+)?)[""']?(?<key>[A-Za-z0-9_$][A-Za-z0-9_.$/-]*)[""']?[ ]*:(?:[ ]+(?<value>.*)|[ ]*)$",
        RegexOptions.CultureInvariant, MatchTimeout);

    // A list entry that is no key line: its lead (indentation and dash), the dashes of the list entries nested in it on the same line (as in - - |),
    // and the rest of the line after them.
    private static readonly Regex ItemLine = new(@"^(?<lead>[ ]*-[ ]+)(?<inner>(?:-[ ]+)*)(?<rest>.*)$", RegexOptions.CultureInvariant, MatchTimeout);

    // A key of a flow mapping, unquoted.
    private static readonly Regex FlowKey = new(@"^[A-Za-z0-9_$][A-Za-z0-9_.$/-]*$", RegexOptions.CultureInvariant, MatchTimeout);

    // The anchors (&name) and tags (!tag or !!str) before a value, which a quoted value can follow.
    private static readonly Regex Properties = new(@"^(?:[&!][^\s]*[ ]+)*", RegexOptions.CultureInvariant, MatchTimeout);

    // An anchor alone: the name of a mapping that opens on the next lines.
    private static readonly Regex AnchorOnly = new(@"^&[^\s]+$", RegexOptions.CultureInvariant, MatchTimeout);

    // The mappings above the line, with Block true for a block scalar (also after an anchor or a tag), whose lines are text in which a quote opens nothing.
    // A list entry that is a block scalar (- |, or - - | nested) is held at the indentation of its innermost dash, with no key of its own.
    private readonly List<(int Indent, string Key, bool Block)> _stack = [];
    private char _quote;
    private string[] _itemKeys = [];

    /// <summary>True while the line read last ends inside a quoted value, so the structure of a file that ends here cannot be read.</summary>
    public bool InQuote => _quote != '\0';

    public static string Join(IEnumerable<string> parents, string key) => string.Join(PathSeparator, parents.Append(key));

    public void Reset()
    {
        _stack.Clear();
        _quote = '\0';
    }

    /// <summary>Takes the keys of another tracker, for a hunk that starts where it stopped.</summary>
    public void CopyFrom(YamlKeyTracker other)
    {
        _stack.Clear();
        _stack.AddRange(other._stack);
        _quote = other._quote;
    }

    /// <summary>Reads one line; the key line it is, or null when it is no key line.</summary>
    public YamlKeyLine? Read(string code)
    {
        _itemKeys = [];
        if (InQuote)
        {
            _quote = OpenQuote(code, 0, _quote);
            return null;
        }
        CloseBlock(code);
        if (Match(KeyLine, code) is not { } match)
        {
            ReadItem(code);
            return null;
        }
        var parents = ParentsAt(match.Groups["lead"].Length);
        // A line inside a block scalar is text that only looks like a key: it opens no quote and gives no key path.
        if (InBlock(int.MaxValue))
            return null;
        var key = match.Groups["key"].Value;
        var raw = match.Groups["value"].Value.Trim();
        _quote = StartQuote(raw);
        var value = Value(raw);
        if (Match(AnchorOnly, value) != null)
            value = "";
        // The value after its anchors and tags: an empty one opens a mapping, and one that starts with | or > a block scalar.
        var body = Body(value);
        if (body.Length == 0 || StartsBlock(body))
            _stack.Add((match.Groups["lead"].Length, key, body.Length > 0));
        return new YamlKeyLine(parents, key, value);
    }

    /// <summary>Reads one line; every key path it holds: a key line's own path and those of the keys of its flow mapping value, or the paths of a flow list entry.</summary>
    public List<string> ReadPaths(string code)
    {
        if (Read(code) is { } line)
            return [line.Path, .. FlowKeys(line.Value).Select(k => line.Path + PathSeparator + k)];
        var parents = _stack.Select(s => s.Key).ToArray();
        return _itemKeys.Select(k => Join(parents, k)).ToList();
    }

    // The keys of the mappings above a line at the given indentation.
    private string[] ParentsAt(int indent)
    {
        while (_stack.Count > 0 && _stack[^1].Indent >= indent)
            _stack.RemoveAt(_stack.Count - 1);
        return _stack.Select(s => s.Key).ToArray();
    }

    // A list entry that opens a quoted value or a block scalar, or a flow mapping entry, whose keys sit under the mappings above its dash. A block scalar
    // that is a nested list entry (- - |) is held at the indentation of the innermost dash.
    private void ReadItem(string code)
    {
        if (Match(ItemLine, code) is not { } match || InBlock(match.Groups["lead"].Length))
            return;
        if (StartsBlock(Body(Value(match.Groups["rest"].Value.Trim()))))
        {
            ParentsAt(match.Groups["lead"].Length);
            _stack.Add((InnermostDash(code, match), "", true));
            return;
        }
        var rest = (match.Groups["inner"].Value + match.Groups["rest"].Value).Trim();
        _quote = StartQuote(rest);
        var keys = FlowKeys(Value(rest));
        if (keys.Count == 0)
            return;
        ParentsAt(match.Groups["lead"].Length);
        _itemKeys = [.. keys];
    }

    // The keys of a flow mapping on one line, or none when the text is no such mapping or holds quotes or nested brackets, which it does not read.
    private List<string> FlowKeys(string text)
    {
        if (text.Length < 2 || text[0] != '{' || text[^1] != '}' || text[1..^1].IndexOfAny(['{', '}', '[', ']', '"', '\'']) >= 0)
            return [];
        return text[1..^1].Split(',')
            .Select(part => part.Split(':', 2)[0].Trim())
            .Where(key => key.Length > 0 && Match(FlowKey, key) != null)
            .ToList();
    }

    // Ends the block scalar on top of the stack at a line that is not blank and is indented no deeper than the block's own line (its key or its dash).
    private void CloseBlock(string code)
    {
        if (_stack.Count > 0 && _stack[^1].Block && code.Trim().Length > 0 && Indentation(code) <= _stack[^1].Indent)
            _stack.RemoveAt(_stack.Count - 1);
    }

    private static int Indentation(string code) => code.Length - code.TrimStart(' ').Length;

    // The column of the last dash of a list entry line: its own dash, or that of the innermost list entry nested in it on the same line.
    private static int InnermostDash(string code, Match item)
    {
        var inner = item.Groups["inner"].Value.TrimEnd(' ');
        return inner.Length == 0 ? Indentation(code) : item.Groups["lead"].Length + inner.Length - 1;
    }

    // The value after its anchors (&name) and tags (!!str).
    private string Body(string value) => value[Math.Min(value.Length, Match(Properties, value + " ")?.Length ?? 0)..];

    // True when the value (after its anchors and tags) starts a block scalar: | or >, with any chomping or indentation indicators after it.
    private static bool StartsBlock(string body) => body.Length > 0 && body[0] is '|' or '>';

    // True when a block scalar above a line at the given indentation holds it, so the line is text.
    private bool InBlock(int indent) => _stack.Any(s => s.Block && s.Indent < indent);

    // The quote that a value opens, after its anchors and tags, and does not close on its line, or none.
    private char StartQuote(string raw)
    {
        var text = raw[(Match(Properties, raw)?.Length ?? 0)..];
        return text.Length > 0 && text[0] is '"' or '\'' ? OpenQuote(text, 1, text[0]) : '\0';
    }

    // The quote still open after the text from the given index, or none when the text closes it: a backslash escapes in double quotes, '' in single quotes.
    private static char OpenQuote(string text, int start, char quote)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (quote == '"' && text[i] == '\\')
                i++;
            else if (text[i] == quote && quote == '\'' && i + 1 < text.Length && text[i + 1] == '\'')
                i++;
            else if (text[i] == quote)
                return '\0';
        }
        return quote;
    }

    private Match? Match(Regex regex, string code) => _timeouts.Match(regex, code);

    // The value without a trailing comment; a value that is only a comment is empty.
    private static string Value(string raw)
    {
        var value = raw.Trim();
        if (value.StartsWith('#'))
            return "";
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        return comment < 0 ? value : value[..comment].TrimEnd();
    }
}

/// <summary>The counts of the diff scan for <see cref="CallerImpactBuilder"/>.</summary>
internal sealed record CallerImpactScanResult(
    int RequiredInputs,
    int InputsBecomeRequired,
    int RemovedInputsOrOutputs,
    int RemovedPolicyKeys,
    int NewEnvironmentVariables,
    int RemovedEnvironmentVariables);

/// <summary>Reads the whole diff once and counts the kinds of change of the callers and operators line that need the diff lines.</summary>
internal static class CallerImpactDiffScan
{
    public static CallerImpactScanResult Run(string? diff, CallerImpactFileRules rules)
    {
        var files = new List<CallerImpactFileScan>();
        if (!string.IsNullOrEmpty(diff))
            Walk(diff, rules, files);
        return Total(files);
    }

    private static void Walk(string diff, CallerImpactFileRules rules, List<CallerImpactFileScan> files)
    {
        var reader = new DiffReader(rules, files);
        foreach (var raw in diff.Split('\n'))
            reader.Read(raw.TrimEnd('\r'));
    }

    // Follows the file, whether it is new, and the hunks of the diff, and hands each hunk line to the scan of its file.
    private sealed class DiffReader(CallerImpactFileRules rules, List<CallerImpactFileScan> files)
    {
        private readonly DiffLineWalker _walker = new();
        private CallerImpactFileScan? _current;
        private string _oldFile = "";
        private bool _newFile;

        public void Read(string line)
        {
            var kind = _walker.Read(line);
            if (kind == DiffLineKind.Other && line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                StartFile(line);
                return;
            }
            _newFile |= kind == DiffLineKind.Other && IsNewFileLine(line);
            if (kind == DiffLineKind.FileHeader || (kind == DiffLineKind.HunkHeader && _current == null))
                _current = Open(files, rules, CallerImpactBuilder.Normalise(_walker.File.Length > 0 ? _walker.File : _oldFile), _newFile);
            if (kind == DiffLineKind.HunkHeader)
                _current?.StartHunk(_walker.Line, line);
            else
                _current?.Read(_walker.AddedCode(line), _walker.RemovedCode(line), kind == DiffLineKind.NewSide && line.StartsWith(' ') ? line[1..] : null);
            if (kind == DiffLineKind.NewSide)
                _walker.Advance();
        }

        private void StartFile(string line)
        {
            _oldFile = GitQuotedPath.GitHeaderPaths(line["diff --git ".Length..]).Old ?? "";
            _newFile = false;
            _current = null;
        }

        // A "new file mode" line or a "--- /dev/null" header, outside a hunk.
        private bool IsNewFileLine(string line) =>
            _walker.RemovedCode(line) == null && (line.StartsWith("new file mode", StringComparison.Ordinal) || line == "--- /dev/null");
    }

    private static CallerImpactFileScan? Open(List<CallerImpactFileScan> files, CallerImpactFileRules rules, string file, bool newFile)
    {
        var kind = KindOf(file, rules.RepositoryPolicyPath);
        if (kind == CallerImpactFileKind.None)
            return null;
        var scan = new CallerImpactFileScan(file, kind, newFile, rules);
        files.Add(scan);
        return scan;
    }

    /// <summary>What a changed file is to the scan; a test or documentation file is nothing.</summary>
    internal static CallerImpactFileKind KindOf(string file, string? repositoryPolicyPath)
    {
        if (file.Length == 0 || CallerImpactBuilder.IsExcluded(file))
            return CallerImpactFileKind.None;
        if (CallerImpactBuilder.IsActionFile(file))
            return CallerImpactFileKind.Action;
        if (ActionPinningSkill.IsWorkflowFile(file))
            return CallerImpactFileKind.ReusableWorkflow;
        if (CallerImpactBuilder.IsPolicyFile(file, repositoryPolicyPath))
            return CallerImpactFileKind.Policy;
        if (CallerImpactBuilder.IsSchemaFile(file))
            return CallerImpactFileKind.Schema;
        if (CallerImpactBuilder.IsExampleEnvironmentFile(file))
            return CallerImpactFileKind.ExampleEnvironment;
        return ChangedFileClassifier.Classify(file) == ChangedFileKind.Source ? CallerImpactFileKind.Source : CallerImpactFileKind.None;
    }

    private static CallerImpactScanResult Total(List<CallerImpactFileScan> files)
    {
        var added = files.SelectMany(f => f.AddedNames).ToHashSet(StringComparer.Ordinal);
        var removed = files.SelectMany(f => f.RemovedNames).ToHashSet(StringComparer.Ordinal);
        var newNames = files.SelectMany(f => f.NewNames()).Where(n => !removed.Contains(n)).Distinct(StringComparer.Ordinal).Count();
        var goneNames = files.SelectMany(f => f.GoneNames()).Where(n => !added.Contains(n)).Distinct(StringComparer.Ordinal).Count();
        return new CallerImpactScanResult(
            files.Sum(f => f.RequiredInputs()),
            files.Sum(f => f.InputsBecomeRequired()),
            files.Sum(f => f.RemovedInputsOrOutputs()),
            files.Sum(f => f.RemovedKeys()),
            newNames,
            goneNames);
    }
}
