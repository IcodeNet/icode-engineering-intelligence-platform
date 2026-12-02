using System.Text.RegularExpressions;

namespace ReviewHost.Skills.CallGraph;

/// <summary>
/// Resolves a call site to the class or module of the parsed files that declares the function called. A call is resolved only from what the
/// caller's own file shows, never by the name alone:
/// <list type="bullet">
/// <item>No receiver: the caller's own class, then the caller's own module (file), then a symbol the file imports from a module that one parsed file is.</item>
/// <item><c>this</c> or <c>self</c>: the caller's own class or module.</item>
/// <item>Another receiver: its type, when the receiver is <c>new T(...)</c>, a constructor call <c>T(...)</c>, the class name <c>T</c> of a class the caller
/// can see (declared in its own file, imported by name, or in C# in its own namespace or one it imports with <c>using</c>), or a field,
/// property, parameter or local that the caller's file declares with the one type <c>T</c> (<c>this.</c> and <c>self.</c> are dropped first); the call
/// resolves when exactly one parsed class named <c>T</c> declares the function. A receiver that is an imported module alias resolves to that module.</item>
/// </list>
/// Everything else (a library call such as <c>list.Add</c>, <c>print</c> or <c>fetch</c>, a receiver of unknown type, a type no parsed class has, or a
/// name that two classes of that name declare) is not resolved.
/// </summary>
internal sealed class ResolutionIndex
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex NewExpression = new(@"^new\s+([A-Za-z_$][\w$.]*)", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex ConstructorCall = new(@"^([A-Za-z_$][\w$.]*)\s*\(", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex Identifier = new(@"^[A-Za-z_$][\w$]*$", RegexOptions.CultureInvariant, MatchTimeout);

    private readonly HashSet<(string Owner, string Name)> _declared = new();
    private readonly Dictionary<(string Label, string Name), HashSet<string>> _byClassLabel = new();
    private readonly HashSet<string> _classLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _moduleFunctionFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Label, string File)> _labels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ParsedFile> _files = new(StringComparer.Ordinal);

    public ResolutionIndex(IReadOnlyList<ParsedFile> files)
    {
        foreach (var file in files)
        {
            _files.TryAdd(file.File, file);
            foreach (var f in file.Functions)
            {
                _declared.Add((f.OwnerKey, f.Name));
                _names.Add(f.Name);
                _labels.TryAdd(f.OwnerKey, (f.OwnerLabel, f.File));
                if (f.OwnerKey == f.File)
                {
                    if (!_moduleFunctionFiles.TryGetValue(f.Name, out var list))
                        _moduleFunctionFiles[f.Name] = list = new List<string>();
                    if (!list.Contains(f.File))
                        list.Add(f.File);
                }
                else
                {
                    _classLabels.Add(f.OwnerLabel);
                    if (!_byClassLabel.TryGetValue((f.OwnerLabel, f.Name), out var owners))
                        _byClassLabel[(f.OwnerLabel, f.Name)] = owners = new HashSet<string>(StringComparer.Ordinal);
                    owners.Add(f.OwnerKey);
                }
            }
        }
    }

    /// <summary>The label and file of an owner.</summary>
    public (string Label, string File) LabelOf(string owner) => _labels[owner];

    /// <summary>The owner the call resolves to, or null.</summary>
    public string? Resolve(ParsedFile file, ParsedFunction caller, CallSite call)
    {
        var name = call.Callee;
        if (!_names.Contains(name))
            return null;

        var receiver = call.Receiver?.Trim();
        if (receiver is null or "this" or "self")
        {
            if (_declared.Contains((caller.OwnerKey, name)))
                return caller.OwnerKey;
            if (_declared.Contains((caller.File, name)))
                return caller.File;
            if (receiver == null && file.ImportedSymbols.TryGetValue(name, out var module))
                return ModuleFunction(module, name);
            return null;
        }

        foreach (var prefix in new[] { "this.", "self." })
        {
            if (receiver.StartsWith(prefix, StringComparison.Ordinal))
                receiver = receiver[prefix.Length..];
        }

        string? type = null;
        try
        {
            if (NewExpression.Match(receiver) is { Success: true } created)
                type = ParsedFile.TypeName(created.Groups[1].Value);
            else if (ConstructorCall.Match(receiver) is { Success: true } constructed && receiver.EndsWith(')'))
                type = ParsedFile.TypeName(constructed.Groups[1].Value);
            else if (Identifier.IsMatch(receiver))
            {
                if (file.ModuleAliases.TryGetValue(receiver, out var aliased))
                    return ModuleFunction(aliased, name);
                type = file.TypeOf(receiver);
                if (type == null && _classLabels.Contains(receiver))
                {
                    // A class name: only a class that the caller's file can see, never one of the same name elsewhere.
                    return _byClassLabel.TryGetValue((receiver, name), out var named)
                        && named.Where(owner => Visible(file, receiver, owner)).ToList() is { Count: 1 } visible ? visible[0] : null;
                }
            }
            else if (file.ModuleAliases.TryGetValue(receiver, out var dotted))
                return ModuleFunction(dotted, name);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (type == null || !_byClassLabel.TryGetValue((type, name), out var owners) || owners.Count != 1)
            return null;
        return owners.First();
    }

    /// <summary>
    /// True when the class <paramref name="owner"/> named <paramref name="className"/> is visible from <paramref name="file"/>: declared in it, imported by
    /// name from the module that is the class's file, or (C#) declared in a namespace that the file declares or imports with <c>using</c>.
    /// </summary>
    private bool Visible(ParsedFile file, string className, string owner)
    {
        var ownerFile = _labels[owner].File;
        if (ownerFile == file.File)
            return true;
        if (file.ImportedSymbols.TryGetValue(className, out var module) && module.Matches(WithoutExtension(ownerFile)))
            return true;
        return _files.TryGetValue(ownerFile, out var declaring)
            && declaring.Namespaces.Any(ns => file.Namespaces.Contains(ns) || file.Usings.Contains(ns));
    }

    /// <summary>The one parsed module (file) that is <paramref name="module"/> and declares <paramref name="name"/> at module level, or null.</summary>
    private string? ModuleFunction(ModuleRef module, string name)
    {
        if (!_moduleFunctionFiles.TryGetValue(name, out var files))
            return null;
        var matches = files.Where(f => module.Matches(WithoutExtension(f))).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string WithoutExtension(string path)
    {
        var dot = path.LastIndexOf('.');
        var slash = path.LastIndexOf('/');
        return dot > slash ? path[..dot] : path;
    }
}
