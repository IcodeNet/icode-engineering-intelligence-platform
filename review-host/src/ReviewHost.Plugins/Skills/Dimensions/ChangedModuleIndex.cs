using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills.Dimensions;

/// <summary>How a file was matched to a changed module. Only <see cref="High"/> and <see cref="Medium"/> matches count towards the blast radius score.</summary>
internal enum ImportConfidence
{
    /// <summary>No match.</summary>
    None = 0,

    /// <summary>Base name only: the import names a module with the same base name as a changed file, with no path or qualifier to confirm it.</summary>
    Low = 1,

    /// <summary>Qualified name: the import names the changed module by a dotted or slashed suffix of its path, or by its directory and file name, but the root it is relative to is not known.</summary>
    Medium = 2,

    /// <summary>Path resolved: the import resolves to the changed file's own path (a relative specifier, a repository path, a dotted module path from the repository root, or a declared namespace and type).</summary>
    High = 3
}

/// <summary>Module base names that say nothing about which module is meant. They never match on the base name alone.</summary>
internal static class CommonModuleNames
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
        { "index", "utils", "util", "types", "helpers", "helper", "common", "constants", "__init__" };

    internal static bool IsCommon(string baseName) => Names.Contains(baseName);
}

/// <summary>
/// The changed source files of a pull request, indexed by the names an importer can use for them, and the resolution of the
/// imports of one file against that index. TypeScript and JavaScript match by resolved path, Python and Java by dotted module path,
/// C# by namespace and type. See <see cref="ImportConfidence"/> for the three levels.
/// </summary>
internal sealed class ChangedModuleIndex
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    // The module text of an import: a quoted specifier after from, import or require.
    private static readonly Regex ScriptSpecifier = new(
        @"(?:\bfrom\s*|\bimport\s*\(?\s*|\brequire\s*\(\s*)(['""])([^'""\r\n]+)\1",
        RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex PythonFrom = new(
        @"^[ \t]*from[ \t]+(\.*)([A-Za-z_][\w\.]*)?[ \t]+import[ \t]+(\([^)]*\)|[^\r\n#]+)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex PythonImport = new(
        @"^[ \t]*import[ \t]+([A-Za-z_][\w\.]*(?:[ \t]+as[ \t]+\w+)?(?:[ \t]*,[ \t]*[A-Za-z_][\w\.]*(?:[ \t]+as[ \t]+\w+)?)*)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex JavaImport = new(
        @"^[ \t]*import[ \t]+(?:static[ \t]+)?([A-Za-z_][\w\.]*)[ \t]*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex CSharpUsing = new(
        @"^[ \t]*(?:global[ \t]+)?using[ \t]+(?:static[ \t]+)?(?:[A-Za-z_]\w*[ \t]*=[ \t]*)?([A-Za-z_][\w\.]*)[ \t]*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex NamespaceDeclaration = new(
        @"^[ \t]*namespace[ \t]+([A-Za-z_][\w\.]*)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly string[] ScriptExtensions = { ".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs", ".mts", ".cts" };

    private sealed record CSharpModule(string BaseName, string? ParentDirectory, string? Namespace);

    private readonly KeyIndex _script = new('/');
    private readonly KeyIndex _python = new('.');
    private readonly KeyIndex _java = new('.');
    private readonly Dictionary<string, List<CSharpModule>> _csharp = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _prefilterNames = new(StringComparer.OrdinalIgnoreCase);
    private ModuleNameMatcher? _matcher;

    /// <summary>The number of changed files that were added.</summary>
    public int Count { get; private set; }

    /// <summary>The namespace a C# file declares (file-scoped or block), or null when it has none or cannot be read.</summary>
    public static string? ReadDeclaredNamespace(string repoRoot, string relativePath)
    {
        try
        {
            var read = SafeFileReader.ReadText(repoRoot, relativePath);
            if (read.Status != SafeReadStatus.Ok)
                return null;
            var match = NamespaceDeclaration.Match(read.Text);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Adds a changed source file. <paramref name="declaredNamespace"/> is used for C# files only.</summary>
    public void Add(string path, string? declaredNamespace = null)
    {
        var n = DiffAnalysisHelpers.NormalizePath(path);
        while (n.StartsWith("./", StringComparison.Ordinal))
            n = n[2..];
        n = n.TrimStart('/');

        var extension = Path.GetExtension(n).ToLowerInvariant();
        if (extension.Length == 0)
            return;
        var withoutExtension = n[..^extension.Length];
        var baseName = Path.GetFileNameWithoutExtension(n);
        if (withoutExtension.Length == 0 || baseName.Length == 0)
            return;

        switch (extension)
        {
            case ".ts":
            case ".tsx":
            case ".js":
            case ".jsx":
                AddScript(withoutExtension, baseName);
                break;
            case ".py":
                AddDotted(_python, withoutExtension, baseName, "__init__");
                break;
            case ".java":
                AddDotted(_java, withoutExtension, baseName, null);
                break;
            case ".cs":
                AddCSharp(withoutExtension, baseName, declaredNamespace);
                break;
            default:
                return;
        }
        Count++;
    }

    /// <summary>
    /// The best confidence with which any import in <paramref name="text"/>, the content of <paramref name="importerPath"/>, names a changed module.
    /// May throw <see cref="RegexMatchTimeoutException"/> when matching the text takes too long.
    /// </summary>
    public ImportConfidence Resolve(string importerPath, string text)
    {
        // One automaton pass skips every file that holds no changed base name (or, for an index file, its directory name) at all.
        _matcher ??= new ModuleNameMatcher(_prefilterNames);
        if (!_matcher.ContainsAny(text.AsSpan()))
            return ImportConfidence.None;

        var normalized = DiffAnalysisHelpers.NormalizePath(importerPath);
        return Path.GetExtension(normalized).ToLowerInvariant() switch
        {
            ".ts" or ".tsx" or ".js" or ".jsx" => ResolveScript(normalized, text),
            ".py" => ResolvePython(normalized, text),
            ".java" => ResolveJava(text),
            ".cs" => ResolveCSharp(text),
            _ => ImportConfidence.None
        };
    }

    private void AddPrefilter(string name)
    {
        if (name.Length > 0)
            _prefilterNames.Add(name);
    }

    private void AddScript(string withoutExtension, string baseName)
    {
        _script.AddKey(withoutExtension);
        if (baseName.Equals("index", StringComparison.OrdinalIgnoreCase))
        {
            // An index file is the module of its directory: `./lib` and `./lib/index` both resolve to it.
            var slash = withoutExtension.LastIndexOf('/');
            if (slash > 0)
            {
                var directory = withoutExtension[..slash];
                _script.AddKey(directory);
                AddPrefilter(directory[(directory.LastIndexOf('/') + 1)..]);
            }
            AddPrefilter(baseName);
            return;
        }

        if (!CommonModuleNames.IsCommon(baseName))
            _script.BaseNames.Add(baseName);
        AddPrefilter(baseName);
    }

    private void AddDotted(KeyIndex index, string withoutExtension, string baseName, string? packageFileName)
    {
        var dotted = withoutExtension.Replace('/', '.');
        if (packageFileName != null && baseName.Equals(packageFileName, StringComparison.OrdinalIgnoreCase))
        {
            // A package file (__init__.py) is the module of its directory.
            var cut = dotted.LastIndexOf('.');
            if (cut <= 0)
                return;
            dotted = dotted[..cut];
            index.AddKey(dotted);
            AddPrefilter(dotted[(dotted.LastIndexOf('.') + 1)..]);
            return;
        }

        index.AddKey(dotted);
        if (!CommonModuleNames.IsCommon(baseName))
            index.BaseNames.Add(baseName);
        AddPrefilter(baseName);
    }

    private void AddCSharp(string withoutExtension, string baseName, string? declaredNamespace)
    {
        string? parent = null;
        var slash = withoutExtension.LastIndexOf('/');
        if (slash > 0)
        {
            var directory = withoutExtension[..slash];
            parent = directory[(directory.LastIndexOf('/') + 1)..];
        }

        if (!_csharp.TryGetValue(baseName, out var modules))
        {
            modules = new List<CSharpModule>();
            _csharp[baseName] = modules;
        }
        modules.Add(new CSharpModule(baseName, parent, declaredNamespace));
        AddPrefilter(baseName);
    }

    private static ImportConfidence Max(ImportConfidence a, ImportConfidence b) => a >= b ? a : b;

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash <= 0 ? "" : path[..slash];
    }

    // ---- TypeScript and JavaScript ------------------------------------------------------------

    private ImportConfidence ResolveScript(string importerPath, string text)
    {
        var directory = DirectoryOf(importerPath);
        var best = ImportConfidence.None;
        foreach (Match match in ScriptSpecifier.Matches(text))
        {
            best = Max(best, ResolveScriptSpecifier(directory, match.Groups[2].Value));
            if (best == ImportConfidence.High)
                break;
        }
        return best;
    }

    internal ImportConfidence ResolveScriptSpecifier(string importerDirectory, string specifier)
    {
        var spec = StripScriptExtension(specifier.Trim());
        if (spec.Length == 0)
            return ImportConfidence.None;

        if (spec == "." || spec == ".." || spec.StartsWith("./", StringComparison.Ordinal) || spec.StartsWith("../", StringComparison.Ordinal))
        {
            // A relative specifier names one path. It matches when that path is a changed module, never by its base name.
            var resolved = ResolveRelative(importerDirectory, spec);
            return resolved != null && _script.Exact.Contains(resolved) ? ImportConfidence.High : ImportConfidence.None;
        }

        // A package-relative path: a repository path, or one under an assumed alias root (`@/`, `~/`, `#/`).
        if (spec.Length > 2 && spec[1] == '/' && (spec[0] == '@' || spec[0] == '~' || spec[0] == '#'))
            spec = spec[2..];
        return _script.Lookup(spec.TrimStart('/'));
    }

    private static string StripScriptExtension(string specifier)
    {
        foreach (var extension in ScriptExtensions)
        {
            if (specifier.Length > extension.Length && specifier.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return specifier[..^extension.Length];
        }
        return specifier;
    }

    private static string? ResolveRelative(string directory, string specifier)
    {
        var segments = new List<string>(directory.Length == 0 ? Array.Empty<string>() : directory.Split('/'));
        foreach (var part in specifier.Split('/'))
        {
            if (part.Length == 0 || part == ".")
                continue;
            if (part == "..")
            {
                if (segments.Count == 0)
                    return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(part);
        }
        return string.Join('/', segments);
    }

    // ---- Python -------------------------------------------------------------------------------

    private ImportConfidence ResolvePython(string importerPath, string text)
    {
        var best = ImportConfidence.None;
        var importerPackage = DirectoryOf(importerPath).Replace('/', '.');

        foreach (Match match in PythonFrom.Matches(text))
        {
            var dots = match.Groups[1].Value.Length;
            var module = match.Groups[2].Value;
            var relative = dots > 0;
            string? prefix = module;
            if (relative)
            {
                prefix = RelativePrefix(importerPackage, dots, module);
                if (prefix == null)
                    continue;
            }

            if (prefix.Length > 0)
                best = Max(best, relative ? ExactOnly(_python, prefix) : _python.Lookup(prefix));
            foreach (var name in PythonNames(match.Groups[3].Value))
            {
                var candidate = prefix.Length > 0 ? prefix + "." + name : name;
                best = Max(best, relative ? ExactOnly(_python, candidate) : _python.Lookup(candidate));
            }
            if (best == ImportConfidence.High)
                return best;
        }

        foreach (Match match in PythonImport.Matches(text))
        {
            foreach (var part in match.Groups[1].Value.Split(','))
            {
                var name = FirstWord(part);
                if (name.Length > 0)
                    best = Max(best, _python.Lookup(name));
            }
            if (best == ImportConfidence.High)
                return best;
        }
        return best;
    }

    private static ImportConfidence ExactOnly(KeyIndex index, string key) =>
        index.Exact.Contains(key) ? ImportConfidence.High : ImportConfidence.None;

    // `from ..lib import x` in package `a.b.c` names the module `a.b.lib`: one dot is the importer's own package, each more goes one up.
    private static string? RelativePrefix(string importerPackage, int dots, string module)
    {
        var parts = new List<string>(importerPackage.Length == 0 ? Array.Empty<string>() : importerPackage.Split('.'));
        var up = dots - 1;
        if (up > parts.Count)
            return null;
        parts.RemoveRange(parts.Count - up, up);
        if (module.Length > 0)
            parts.AddRange(module.Split('.'));
        return string.Join('.', parts);
    }

    private static List<string> PythonNames(string importedList)
    {
        var names = new List<string>();
        var cleaned = importedList.Replace('(', ' ').Replace(')', ' ').Replace('\\', ' ');
        foreach (var part in cleaned.Split(','))
        {
            var name = FirstWord(part);
            if (name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_'))
                names.Add(name);
        }
        return names;
    }

    private static string FirstWord(string text)
    {
        var trimmed = text.Trim();
        var space = trimmed.IndexOfAny(new[] { ' ', '\t' });
        return space > 0 ? trimmed[..space] : trimmed;
    }

    // ---- Java ---------------------------------------------------------------------------------

    private ImportConfidence ResolveJava(string text)
    {
        var best = ImportConfidence.None;
        foreach (Match match in JavaImport.Matches(text))
        {
            var target = match.Groups[1].Value;
            best = Max(best, _java.Lookup(target));
            // `import static a.b.Type.member` names the type one segment up.
            var cut = target.LastIndexOf('.');
            if (cut > 0)
                best = Max(best, _java.Lookup(target[..cut]));
            if (best == ImportConfidence.High)
                break;
        }
        return best;
    }

    // ---- C# -----------------------------------------------------------------------------------

    private ImportConfidence ResolveCSharp(string text)
    {
        var best = ImportConfidence.None;
        foreach (Match match in CSharpUsing.Matches(text))
        {
            var target = match.Groups[1].Value;
            var cut = target.LastIndexOf('.');
            var last = cut < 0 ? target : target[(cut + 1)..];
            if (!_csharp.TryGetValue(last, out var modules))
                continue;
            foreach (var module in modules)
                best = Max(best, ClassifyCSharp(target, module));
            if (best == ImportConfidence.High)
                break;
        }
        return best;
    }

    private static ImportConfidence ClassifyCSharp(string target, CSharpModule module)
    {
        // The declared namespace and the type name give the full name: `using static Acme.Orders.Checkout;`.
        if (module.Namespace != null && target.Equals(module.Namespace + "." + module.BaseName, StringComparison.OrdinalIgnoreCase))
            return ImportConfidence.High;

        // The file declares a namespace and the using names another one: the directory name is a coincidence, not a match.
        if (module.Namespace != null)
            return CommonModuleNames.IsCommon(module.BaseName) ? ImportConfidence.None : ImportConfidence.Low;

        // The directory and file name qualify the name when the file declares no namespace.
        if (module.ParentDirectory != null)
        {
            var qualified = module.ParentDirectory + "." + module.BaseName;
            if (target.Equals(qualified, StringComparison.OrdinalIgnoreCase) || target.EndsWith("." + qualified, StringComparison.OrdinalIgnoreCase))
                return ImportConfidence.Medium;
        }

        return CommonModuleNames.IsCommon(module.BaseName) ? ImportConfidence.None : ImportConfidence.Low;
    }

    // ---- Name sets ----------------------------------------------------------------------------

    /// <summary>The names under which one language can reach a changed module: its full key, the suffixes of it that keep two or more segments, and its non-common base name.</summary>
    private sealed class KeyIndex
    {
        private readonly char _separator;

        public KeyIndex(char separator) => _separator = separator;

        /// <summary>The whole path or dotted name of a changed module (from the repository root).</summary>
        public HashSet<string> Exact { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Proper suffixes of an <see cref="Exact"/> key that keep at least two segments: a name relative to an unknown root.</summary>
        public HashSet<string> Qualified { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Base names of changed modules, without the common names.</summary>
        public HashSet<string> BaseNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AddKey(string key)
        {
            if (key.Length == 0)
                return;
            Exact.Add(key);
            var parts = key.Split(_separator);
            for (var i = 1; i < parts.Length - 1; i++)
                Qualified.Add(string.Join(_separator, parts[i..]));
        }

        public ImportConfidence Lookup(string key)
        {
            if (key.Length == 0)
                return ImportConfidence.None;
            if (Exact.Contains(key))
                return ImportConfidence.High;
            if (Qualified.Contains(key))
                return ImportConfidence.Medium;
            if (key.IndexOf(_separator) < 0 && BaseNames.Contains(key))
                return ImportConfidence.Low;
            return ImportConfidence.None;
        }
    }
}
