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

/// <summary>The checkout and the repository policy file, and the files read from the checkout, at most <see cref="CallerImpactBuilder.MaxFilesRead"/>.</summary>
internal sealed class CallerImpactFileRules(string? repoRoot, string? repositoryPolicyPath)
{
    private readonly Dictionary<string, string[]?> _read = new(StringComparer.Ordinal);

    public string? RepositoryPolicyPath { get; } = repositoryPolicyPath;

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
internal readonly record struct YamlKeyLine(string[] Parents, string Key, string Value);

/// <summary>
/// Follows the keys of a YAML file line by line by their indentation, so a line of a hunk can be placed in its section (for example
/// <c>on.workflow_call.inputs</c>). It reads key lines only, so a list item or a block of text does not move it. Bounded: one regex with a match timeout per line.
/// </summary>
internal sealed class YamlKeyTracker
{
    private static readonly Regex KeyLine = new(
        @"^(?<lead>[ ]*(?:-[ ]+)?)[""']?(?<key>[A-Za-z0-9_$][A-Za-z0-9_.$/-]*)[""']?[ ]*:(?:[ ]+(?<value>.*)|[ ]*)$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    private readonly List<(int Indent, string Key)> _stack = [];

    public void Reset() => _stack.Clear();

    /// <summary>Takes the keys of another tracker, for a hunk that starts where it stopped.</summary>
    public void CopyFrom(YamlKeyTracker other)
    {
        _stack.Clear();
        _stack.AddRange(other._stack);
    }

    /// <summary>Reads one line; the key line it is, or null when it is no key line.</summary>
    public YamlKeyLine? Read(string code)
    {
        Match match;
        try
        {
            match = KeyLine.Match(code);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (!match.Success)
            return null;
        var indent = match.Groups["lead"].Length;
        while (_stack.Count > 0 && _stack[^1].Indent >= indent)
            _stack.RemoveAt(_stack.Count - 1);
        var parents = _stack.Select(s => s.Key).ToArray();
        var key = match.Groups["key"].Value;
        var value = Value(match.Groups["value"].Value);
        if (value.Length == 0 || value[0] is '|' or '>')
            _stack.Add((indent, key));
        return new YamlKeyLine(parents, key, value);
    }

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
