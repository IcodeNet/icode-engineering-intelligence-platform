// One changed file of the callers and operators scan: the lines of its hunks, read by the kind of the file. Counts only leave it.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReviewHost.Skills;

/// <summary>
/// The scan of one changed file. An action file and a reusable workflow give their input and output names and the <c>required: true</c> lines of their
/// inputs; a policy file gives its key paths and a schema file its property names; a source file and an example environment file give the environment
/// variable names their lines read. A new file has no callers yet, so its inputs and keys do not count.
/// </summary>
internal sealed class CallerImpactFileScan(string file, CallerImpactFileKind kind, bool newFile, CallerImpactFileRules rules)
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    // Reads of an environment variable by a literal name in C#, Python, JavaScript and TypeScript, Java, Go, Ruby and Rust.
    private static readonly Regex EnvironmentRead = new(
        @"\bEnvironment\.GetEnvironmentVariable\(\s*""(?<n>[A-Za-z_][A-Za-z0-9_]*)""" +
        @"|\bos\.environ(?:\.get)?\s*[\[(]\s*['""](?<n>[A-Za-z_][A-Za-z0-9_]*)['""]" +
        @"|\bos\.getenv\(\s*['""](?<n>[A-Za-z_][A-Za-z0-9_]*)['""]" +
        @"|\b(?:process|import\.meta)\.env\.(?<n>[A-Za-z_][A-Za-z0-9_]*)" +
        @"|\bprocess\.env\[\s*['""](?<n>[A-Za-z_][A-Za-z0-9_]*)['""]" +
        @"|\bSystem\.getenv\(\s*""(?<n>[A-Za-z_][A-Za-z0-9_]*)""" +
        @"|\bos\.(?:Getenv|LookupEnv)\(\s*""(?<n>[A-Za-z_][A-Za-z0-9_]*)""" +
        @"|\bENV(?:\.fetch\(\s*|\[\s*)['""](?<n>[A-Za-z_][A-Za-z0-9_]*)['""]" +
        @"|\benv::var\(\s*""(?<n>[A-Za-z_][A-Za-z0-9_]*)""",
        RegexOptions.CultureInvariant, MatchTimeout);

    // A key of an example environment file: NAME=value, or export NAME=value.
    private static readonly Regex EnvironmentKey = new(@"^\s*(?:export\s+)?(?<n>[A-Za-z_][A-Za-z0-9_]*)\s*=", RegexOptions.CultureInvariant, MatchTimeout);

    // A property name of a JSON file: "name": at the start of its line.
    private static readonly Regex JsonKey = new(@"^\s*""(?<k>[^""\\]{1,200})""\s*:", RegexOptions.CultureInvariant, MatchTimeout);

    // JSON Schema keywords: they describe a property, so they are no key of the policy itself.
    private static readonly HashSet<string> SchemaKeywords = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$ref", "$defs", "$comment", "definitions", "title", "description", "type", "properties", "patternProperties",
        "additionalProperties", "required", "items", "prefixItems", "enum", "const", "default", "examples", "pattern", "format", "minimum", "maximum",
        "exclusiveMinimum", "exclusiveMaximum", "minLength", "maxLength", "minItems", "maxItems", "uniqueItems", "minProperties", "maxProperties",
        "oneOf", "anyOf", "allOf", "not", "if", "then", "else", "deprecated", "readOnly", "writeOnly", "contains", "propertyNames", "dependentRequired"
    };

    // The keys above a line: the new side for added and context lines, the old side for removed and context lines, so a removed mapping is never the parent of added lines.
    private readonly YamlKeyTracker _tracker = new(rules.Timeouts);
    private readonly YamlKeyTracker _oldTracker = new(rules.Timeouts);
    private readonly YamlKeyTracker _head = new(rules.Timeouts);
    private int _headLine;
    private bool? _headEndsInQuote;
    private bool _oldStarted;
    private int _newLine;
    // A source file: the new-file number of the next added or context line, and the string state of the file at head, read once when first needed.
    private int _sourceLine;
    private SourceStringScan.FileState? _headState;
    private bool _headStateRead;
    private readonly HashSet<string> _addedInterface = new(StringComparer.Ordinal);
    private readonly HashSet<string> _removedInterface = new(StringComparer.Ordinal);
    private readonly HashSet<string> _requiredAdded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _requiredRemoved = new(StringComparer.Ordinal);
    private readonly HashSet<string> _addedKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _removedKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _contextNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _addedReads = new(StringComparer.Ordinal);

    /// <summary>The environment variable names on added lines.</summary>
    public HashSet<string> AddedNames { get; } = new(StringComparer.Ordinal);

    /// <summary>The environment variable names on removed lines.</summary>
    public HashSet<string> RemovedNames { get; } = new(StringComparer.Ordinal);

    private bool IsYaml => kind is CallerImpactFileKind.Action or CallerImpactFileKind.ReusableWorkflow or CallerImpactFileKind.Policy;

    /// <summary>
    /// Starts a hunk at its first new-file line: the YAML keys above it come from the file at head, or from the hunk header's context text. With the file
    /// at head, the old side of a later hunk goes on from where the last hunk left it, through the unchanged lines between the two, so a mapping that an
    /// earlier hunk removed or renamed is still the parent of removed lines below it.
    /// </summary>
    public void StartHunk(int newStart, string header)
    {
        _sourceLine = newStart;
        if (!IsYaml)
            return;
        if (rules.HeadLines(file) is { } lines && !EndsInQuote(lines))
        {
            StartFromHead(lines, Math.Max(0, newStart - 1));
            return;
        }
        _tracker.Reset();
        _oldTracker.Reset();
        var context = header.LastIndexOf("@@", StringComparison.Ordinal);
        if (context <= 2)
            return;
        _tracker.Read(header[(context + 2)..].Trim());
        _oldTracker.Read(header[(context + 2)..].Trim());
    }

    // True when the file at head ends inside a quoted value, so its structure cannot be read and each hunk is placed from its own lines; read once per file.
    private bool EndsInQuote(string[] lines)
    {
        if (_headEndsInQuote is { } known)
            return known;
        var tracker = new YamlKeyTracker(rules.Timeouts);
        foreach (var line in lines)
            tracker.Read(line);
        _headEndsInQuote = tracker.InQuote;
        return tracker.InQuote;
    }

    // The new side starts from the file at head; the old side too in the first hunk, and in a later hunk it reads the lines since the last hunk.
    // Hunks come in file order, so the file at head is read once, down to each hunk in turn.
    private void StartFromHead(string[] lines, int before)
    {
        AdvanceHead(lines, before);
        _tracker.CopyFrom(_head);
        if (!_oldStarted)
            _oldTracker.CopyFrom(_head);
        for (var line = _newLine; _oldStarted && line < Math.Min(before, lines.Length); line++)
            _oldTracker.Read(lines[line]);
        _oldStarted = true;
        _newLine = before;
    }

    // Reads the head file up to the given line, once, so every hunk of a file costs one pass over it.
    private void AdvanceHead(string[] lines, int upTo)
    {
        for (; _headLine < Math.Min(upTo, lines.Length); _headLine++)
            _head.Read(lines[_headLine]);
    }

    /// <summary>Reads one line of a hunk: its added code, its removed code or its context code (only one is set).</summary>
    public void Read(string? added, string? removed, string? context)
    {
        if (IsYaml)
            ReadYaml(added, removed, context);
        else if (kind == CallerImpactFileKind.Schema)
            ReadSchema(added, removed);
        else
            ReadEnvironment(added, removed, context);
    }

    private void ReadYaml(string? added, string? removed, string? context)
    {
        var code = added ?? removed ?? context;
        if (code == null)
            return;
        if (removed == null)
            _newLine++;
        if (kind == CallerImpactFileKind.Policy)
        {
            ReadPolicy(added, removed, context, code);
            return;
        }
        if (ReadKey(removed != null, context != null, code) is not { } key || context != null || newFile)
            return;
        if (InterfaceName(key) is { } name)
            (added != null ? _addedInterface : _removedInterface).Add(name);
        else if (RequiredInput(key) is { } input)
            (added != null ? _requiredAdded : _requiredRemoved).Add(input);
    }

    // The key paths of a policy line: a key line and the keys of a flow mapping on it.
    private void ReadPolicy(string? added, string? removed, string? context, string code)
    {
        var paths = removed != null ? _oldTracker.ReadPaths(code) : _tracker.ReadPaths(code);
        if (context != null)
            _oldTracker.Read(code);
        if (context == null && !newFile)
            (added != null ? _addedKeys : _removedKeys).UnionWith(paths);
    }

    // A removed line moves the old side only, an added line the new side only and a context line both.
    private YamlKeyLine? ReadKey(bool removed, bool context, string code)
    {
        if (removed)
            return _oldTracker.Read(code);
        var key = _tracker.Read(code);
        if (context)
            _oldTracker.Read(code);
        return key;
    }

    // "inputs/<name>" for the line that opens an input, output or (in a workflow) secret, or null.
    private string? InterfaceName(YamlKeyLine key)
    {
        if (key.Value.Length > 0)
            return null;
        return Section(key.Parents) is { } section ? section + "/" + key.Key : null;
    }

    // "inputs/<name>" for a "required: true" line of an input or secret, or null.
    private string? RequiredInput(YamlKeyLine key)
    {
        if (key.Key != "required" || !IsTrue(key.Value) || key.Parents.Length == 0)
            return null;
        var section = Section(key.Parents[..^1]);
        return section is "inputs" or "secrets" ? section + "/" + key.Parents[^1] : null;
    }

    // The section of an action (top-level inputs or outputs) or of a reusable workflow (on.workflow_call.inputs, outputs or secrets) that the keys name.
    private string? Section(string[] parents)
    {
        if (kind == CallerImpactFileKind.Action)
            return parents is [var top] && top is "inputs" or "outputs" ? top : null;
        return parents is ["on", "workflow_call", var part] && part is "inputs" or "outputs" or "secrets" ? part : null;
    }

    private static bool IsTrue(string value) => value.Trim('"', '\'') is "true" or "True" or "TRUE";

    private void ReadSchema(string? added, string? removed)
    {
        var code = added ?? removed;
        if (code == null || newFile || Match(JsonKey, code, "k") is not { } key || SchemaKeywords.Contains(key))
            return;
        (added != null ? _addedKeys : _removedKeys).Add(key);
    }

    private void ReadEnvironment(string? added, string? removed, string? context)
    {
        // An added or a context line is a line of the file at head; a removed line is not.
        int? line = added != null || context != null ? _sourceLine++ : null;
        foreach (var name in Names(added ?? removed ?? context, line, HeadState))
        {
            if (added != null)
            {
                AddedNames.Add(name);
                _addedReads[name] = _addedReads.GetValueOrDefault(name) + 1;
            }
            else
                (removed != null ? RemovedNames : _contextNames).Add(name);
        }
    }

    // The environment variable names that one line reads (a source file) or sets (an example environment file); a comment line has none. The line
    // number is the 1-based number of the line in the file at head, or null for a removed line; the state gives the cursor over the file at head, or null, and is asked only for a line with a read on it, so a file with no read is not read.
    private IEnumerable<string> Names(string? code, int? line, Func<SourceStringScan.FileState?> state)
    {
        if (code == null || IsComment(code))
            return [];
        if (kind == CallerImpactFileKind.ExampleEnvironment)
            return Match(EnvironmentKey, code, "n") is { } key ? [key] : [];
        var matches = rules.Timeouts.Matches(EnvironmentRead, code);
        if (matches.Count == 0)
            return [];
        // A read inside a string literal is text; on a line with no mask every read counts.
        var inString = StringMask(code, line, state);
        return matches.Where(m => inString == null || !inString[m.Index]).Select(m => m.Groups["n"].Value).ToList();
    }

    // Diff lines come in file order, so one cursor (HeadState) serves every hunk of the file; HeadReads reads the file with a cursor of its own.
    // The mask from the string state of the file at head, when the line's starting state is known and its text is that line of the file; otherwise the
    // mask of the line read on its own, which a line that uses a string form able to run over several lines never gets.
    private bool[]? StringMask(string code, int? line, Func<SourceStringScan.FileState?> state) =>
        (line is { } number ? state()?.MaskAt(number - 1, code) : null) ?? SourceStringScan.StringMask(code, file);

    private SourceStringScan.FileState? HeadState()
    {
        if (_headStateRead)
            return _headState;
        _headStateRead = true;
        _headState = HeadCommitState();
        return _headState;
    }

    // A cursor over the file at the head commit, the commit whose lines the diff's hunks number; null for a language that is read line by line, or
    // when the file cannot be read at that commit. The checkout is not used, because on a pull request it is a test merge with the target branch,
    // whose own changes above a line could open or close a string.
    private SourceStringScan.FileState? HeadCommitState() =>
        kind == CallerImpactFileKind.Source && SourceStringScan.CarriesState(file) && rules.HeadCommitLines(file) is { } lines
            ? SourceStringScan.FileState.Of(lines, file)
            : null;

    private static bool IsComment(string code)
    {
        var trimmed = code.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#') || trimmed.StartsWith("/*", StringComparison.Ordinal) || trimmed.StartsWith('*');
    }

    /// <summary>The names that this file starts to read: on an added line, on no removed or context line, and not read more often at head than the added lines read them.</summary>
    public IEnumerable<string> NewNames()
    {
        var head = HeadReads();
        return AddedNames.Where(n => !RemovedNames.Contains(n) && !_contextNames.Contains(n)
            && (head == null || head.GetValueOrDefault(n) <= _addedReads[n]));
    }

    /// <summary>The names that this file stops reading: on a removed line, on no added or context line, and not read anywhere in the file at head.</summary>
    public IEnumerable<string> GoneNames()
    {
        var head = HeadReads();
        return RemovedNames.Where(n => !AddedNames.Contains(n) && !_contextNames.Contains(n) && (head == null || !head.ContainsKey(n)));
    }

    // How often the file at head reads each name, or null when it cannot be read.
    private Dictionary<string, int>? HeadReads()
    {
        if (AddedNames.Count + RemovedNames.Count == 0 || rules.HeadLines(file) is not { } lines)
            return null;
        var reads = new Dictionary<string, int>(StringComparer.Ordinal);
        // The checkout can be a test merge: its lines carry state only when they are the lines of the file at the head commit.
        var state = kind == CallerImpactFileKind.Source && SourceStringScan.CarriesState(file) && rules.HeadCommitLines(file) is { } atHead
                    && atHead.SequenceEqual(lines, StringComparer.Ordinal)
            ? SourceStringScan.FileState.Of(lines, file)
            : null;
        foreach (var name in lines.SelectMany((code, index) => Names(code, index + 1, () => state)))
            reads[name] = reads.GetValueOrDefault(name) + 1;
        return reads;
    }

    /// <summary>New inputs (or workflow secrets) with <c>required: true</c>.</summary>
    public int RequiredInputs() => NewInterface().Count(_requiredAdded.Contains);

    /// <summary>Inputs that were there and get <c>required: true</c>.</summary>
    public int InputsBecomeRequired()
    {
        var added = NewInterface().ToHashSet(StringComparer.Ordinal);
        return _requiredAdded.Count(i => !_requiredRemoved.Contains(i) && !added.Contains(i));
    }

    /// <summary>Input, output and secret names that are removed and not added back.</summary>
    public int RemovedInputsOrOutputs() => _removedInterface.Count(n => !_addedInterface.Contains(n));

    private IEnumerable<string> NewInterface() => _addedInterface.Where(n => !_removedInterface.Contains(n));

    /// <summary>
    /// Policy key paths or schema property names that are removed and not added back; a key whose parent is removed too counts with its parent. A policy key
    /// path that the file at head still has is not removed: for example the keys of one list entry that the other entries of the list keep.
    /// </summary>
    public int RemovedKeys()
    {
        var head = HeadKeyPaths();
        var gone = _removedKeys.Where(k => !_addedKeys.Contains(k) && (head == null || !head.Contains(k))).ToHashSet(StringComparer.Ordinal);
        return gone.Count(k => k.LastIndexOf(YamlKeyTracker.PathSeparator) is var end && (end < 0 || !gone.Contains(k[..end])));
    }

    // Every key path of a policy file at head, or null for a schema file, when no key is removed, when the file cannot be read or when it ends inside a
    // quoted value, so its structure cannot be read.
    private HashSet<string>? HeadKeyPaths()
    {
        if (kind != CallerImpactFileKind.Policy || _removedKeys.Count == 0 || rules.HeadLines(file) is not { } lines)
            return null;
        var tracker = new YamlKeyTracker(rules.Timeouts);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
            paths.UnionWith(tracker.ReadPaths(line));
        return tracker.InQuote ? null : paths;
    }

    private string? Match(Regex regex, string code, string group) => rules.Timeouts.Match(regex, code)?.Groups[group].Value;
}
