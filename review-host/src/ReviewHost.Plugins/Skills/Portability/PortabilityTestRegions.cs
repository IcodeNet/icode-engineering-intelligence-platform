// Finds the tests of one test file for the portability check, and which of them a platform guard or skip covers: a guard in the test itself, or
// on the class, the module or the describe block that holds it.

using System.Collections.Generic;
using System.Linq;

namespace ReviewHost.Skills.Portability;

/// <summary>One line of the file read for tests and guards: its number, its text, the line as read, and whether it starts as a comment.</summary>
internal sealed record PortabilityFileLine(int Number, string Raw, PortabilityLine Read, bool IsComment)
{
    /// <summary>
    /// Reads <paramref name="lines"/> in line order. A block comment left open on one line goes on to the next line when that line follows it
    /// with no gap, so a comment over several lines is not read as code.
    /// </summary>
    public static List<PortabilityFileLine> ReadAll(IReadOnlyDictionary<int, string> lines, PortabilityLanguage language)
    {
        var result = new List<PortabilityFileLine>();
        var open = false;
        var previous = 0;
        foreach (var (number, text) in lines.OrderBy(kv => kv.Key))
        {
            var read = PortabilityLine.Read(text, language, open && number == previous + 1);
            result.Add(new PortabilityFileLine(number, text, read, PortabilityPatterns.IsCommentLine(text, language)));
            open = read.EndsInBlockComment;
            previous = number;
        }
        return result;
    }

    /// <summary>The width of the white space at the start of the line, a tab counted as one.</summary>
    public int Indent => Raw.Length - Raw.TrimStart().Length;

    /// <summary>True for a line with code on it: not a comment line, and not blank once its comments are taken out.</summary>
    public bool HasCode => !IsComment && Read.Code.Trim().Length > 0;
}

/// <summary>
/// Where each test of a file starts (its first attribute or decorator line) and which lines hold a guard. A test runs from its start to the line
/// before the next test's start; lines before the first test form one more region. A guard on a scope covers every line of that scope: the
/// attributes or decorators of a class in C#, Java and Python, a <c>pytestmark</c> in Python (the module, or the class it sits in), and a guarded
/// <c>describe</c> line in JavaScript and TypeScript, such as <c>describe.skipIf(process.platform !== 'win32')</c>.
/// </summary>
internal sealed class PortabilityTestRegions
{
    private const int MaxStatementLines = 20;

    private readonly List<PortabilityFileLine> _file;
    private readonly PortabilityLanguage _language;
    private readonly PortabilityScan _scan;
    private readonly List<int> _starts;
    private readonly List<int> _guards;
    private readonly List<(int From, int To)> _scopes;
    private readonly int _last;

    public PortabilityTestRegions(List<PortabilityFileLine> file, PortabilityLanguage language, PortabilityScan scan)
    {
        _file = file;
        _language = language;
        _scan = scan;
        _last = file.Count == 0 ? 0 : file[^1].Number;
        var start = PortabilityPatterns.TestStartOf(language);
        _starts = Enumerable.Range(0, file.Count).Where(k => !file[k].IsComment && scan.IsMatch(start, file[k].Read.Code))
            .Select(k => file[AttributesAbove(k)].Number).ToList();
        _guards = file.Where(IsGuard).Select(l => l.Number).ToList();
        _scopes = GuardedScopes();
    }

    /// <summary>True when the test that holds line <paramref name="number"/> has a guard line, or a guarded scope holds the line.</summary>
    public bool IsGuarded(int number)
    {
        if (_scopes.Any(s => s.From <= number && number <= s.To))
            return true;
        var from = _starts.Where(s => s <= number).DefaultIfEmpty(1).Max();
        var to = _starts.Where(s => s > number).Select(s => s - 1).DefaultIfEmpty(_last).Min();
        return _guards.Any(g => g >= from && g <= to);
    }

    private bool IsGuard(PortabilityFileLine line) =>
        !line.IsComment && _scan.IsMatch(PortabilityPatterns.GuardOf(_language), PortabilityPatterns.GuardText(line.Read, _language));

    // The index of the first line of the attribute or decorator block right above line k, or k itself.
    private int AttributesAbove(int k)
    {
        var first = k;
        while (first > 0 && _file[first - 1].Number == _file[first].Number - 1 && PortabilityPatterns.IsAttributeLine(_file[first - 1].Raw, _scan))
            first--;
        return first;
    }

    // The scopes whose guard covers the tests inside them.
    private List<(int From, int To)> GuardedScopes()
    {
        var opener = PortabilityPatterns.ScopeOf(_language);
        var scopes = new List<(int From, int To)>();
        for (var k = 0; k < _file.Count; k++)
        {
            if (!_file[k].HasCode)
                continue;
            if (_scan.IsMatch(opener, _file[k].Read.Code))
                AddOpenerScope(k, scopes);
            else if (_language == PortabilityLanguage.Python && _scan.IsMatch(PortabilityPatterns.PytestMark, _file[k].Read.Code) && StatementIsGuarded(k))
                scopes.Add(Enclosing(k));
        }
        return scopes;
    }

    // A class or describe line, with the attributes or decorators above it: a scope when any of those lines holds a guard.
    private void AddOpenerScope(int k, List<(int From, int To)> scopes)
    {
        var first = AttributesAbove(k);
        if (_file.Skip(first).Take(k - first + 1).Any(IsGuard))
            scopes.Add((_file[first].Number, BlockEnd(k)));
    }

    // The last line of the block that line k opens: in Python the line before the next code line indented no deeper; in the other languages the
    // closing brace at the same indent (or the line before a line indented less). The last line of the file when no end is found.
    private int BlockEnd(int k)
    {
        var indent = _file[k].Indent;
        foreach (var line in _file.Skip(k + 1).Where(l => l.HasCode))
        {
            if (_language == PortabilityLanguage.Python ? line.Indent <= indent : line.Indent < indent)
                return line.Number - 1;
            if (_language != PortabilityLanguage.Python && line.Indent == indent && line.Raw.TrimStart().StartsWith('}'))
                return line.Number;
        }
        return _last;
    }

    // A pytestmark statement holds a guard on its first line or on a line before its brackets close, at most 20 lines.
    private bool StatementIsGuarded(int k)
    {
        var depth = 0;
        foreach (var line in _file.Skip(k).Take(MaxStatementLines))
        {
            if (IsGuard(line))
                return true;
            depth += line.Read.Code.Count(c => c is '(' or '[' or '{') - line.Read.Code.Count(c => c is ')' or ']' or '}');
            if (depth <= 0)
                return false;
        }
        return false;
    }

    // The block that holds line k: the whole file at the top level, otherwise from the nearest code line above indented less to the line before
    // the next code line indented less.
    private (int From, int To) Enclosing(int k)
    {
        var indent = _file[k].Indent;
        if (indent == 0)
            return (1, _last);
        var above = _file.Take(k).LastOrDefault(l => l.HasCode && l.Indent < indent);
        var below = _file.Skip(k + 1).FirstOrDefault(l => l.HasCode && l.Indent < indent);
        return (above?.Number ?? 1, below == null ? _last : below.Number - 1);
    }
}
