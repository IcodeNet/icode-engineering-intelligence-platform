using ReviewHost.Skills.AstMetrics;
using TreeSitter;

namespace ReviewHost.Skills.CallGraph;

/// <summary>One call site inside a function: the name of the function called and the receiver text, if any (<c>this</c>, <c>self</c>, <c>_stock</c>, <c>new Ledger()</c>).</summary>
internal sealed record CallSite(string Callee, string? Receiver, int Line, int Column);

/// <summary>One named function or method of a parsed file, its owner (class or module) and the calls in its body, in source order.</summary>
internal sealed record ParsedFunction(
    string File,
    string Name,
    string OwnerKey,
    string OwnerLabel,
    int StartLine,
    int EndLine,
    int StartColumn,
    IReadOnlyList<CallSite> Calls);

/// <summary>
/// A module an import names, as the repository-relative paths (without extension) it can be. A relative import has one path. A Python absolute
/// import is anchored, never matched by a free suffix: at the repository root, under <c>src/</c>, and under each directory of the importer's own path
/// whose next segment is the module's top-level package (so <c>from orders.billing import x</c> in <c>services/orders/api.py</c> can be
/// <c>services/orders/billing.py</c>). A file matches when it is one of the paths, or its <c>index</c> or <c>__init__</c> file.
/// </summary>
internal sealed record ModuleRef(IReadOnlyList<string> Paths)
{
    public ModuleRef(string path) : this(new[] { path }) { }

    /// <summary>True when <paramref name="fileWithoutExtension"/> is this module (or its <c>index</c> or <c>__init__</c> file).</summary>
    public bool Matches(string fileWithoutExtension)
    {
        foreach (var path in Paths)
        {
            if (fileWithoutExtension == path || fileWithoutExtension == path + "/index" || fileWithoutExtension == path + "/__init__")
                return true;
        }
        return false;
    }
}

/// <summary>
/// What one parsed file declares that a call can be resolved with: its functions, the type each declared name has (fields, properties, parameters
/// and locals, from a type annotation or a <c>new</c>), the symbols it imports and the module aliases it imports.
/// </summary>
internal sealed class ParsedFile
{
    public required string File { get; init; }
    public List<ParsedFunction> Functions { get; } = new();

    /// <summary>Declared name to the type names it is given in the file. A name given two types is ambiguous and resolves nothing.</summary>
    public Dictionary<string, HashSet<string>> Bindings { get; } = new(StringComparer.Ordinal);

    /// <summary>An imported symbol (<c>import { a } from './m'</c>, <c>from m import a</c>) to the module it comes from.</summary>
    public Dictionary<string, ModuleRef> ImportedSymbols { get; } = new(StringComparer.Ordinal);

    /// <summary>An imported module alias (<c>import * as m from './m'</c>, <c>import a.m as m</c>) to the module.</summary>
    public Dictionary<string, ModuleRef> ModuleAliases { get; } = new(StringComparer.Ordinal);

    /// <summary>C#: the namespaces the file declares.</summary>
    public HashSet<string> Namespaces { get; } = new(StringComparer.Ordinal);

    /// <summary>C#: the namespaces the file imports with a plain <c>using</c> directive.</summary>
    public HashSet<string> Usings { get; } = new(StringComparer.Ordinal);

    public void Bind(string? name, string? type)
    {
        var cleanName = Clean(name);
        var cleanType = TypeName(type);
        if (cleanName == null || cleanType == null)
            return;
        if (!Bindings.TryGetValue(cleanName, out var types))
        {
            types = new HashSet<string>(StringComparer.Ordinal);
            Bindings[cleanName] = types;
        }
        types.Add(cleanType);
    }

    /// <summary>The one type a declared name has, or null when it has none or more than one.</summary>
    public string? TypeOf(string name) => Bindings.TryGetValue(name, out var types) && types.Count == 1 ? types.First() : null;

    /// <summary>The simple type name of a type text: <c>: Acme.StockClient&lt;T&gt; | null</c> gives <c>StockClient</c>.</summary>
    internal static string? TypeName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var t = text.Trim().TrimStart(':').Trim();
        var end = 0;
        while (end < t.Length && (char.IsLetterOrDigit(t[end]) || t[end] is '_' or '.' or '$'))
            end++;
        t = t[..end].Trim('.');
        var dot = t.LastIndexOf('.');
        if (dot >= 0)
            t = t[(dot + 1)..];
        return t.Length == 0 || t == "var" || char.IsDigit(t[0]) ? null : t;
    }

    private static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var n = name.Trim();
        foreach (var prefix in new[] { "this.", "self." })
        {
            if (n.StartsWith(prefix, StringComparison.Ordinal))
                n = n[prefix.Length..];
        }
        foreach (var c in n)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '$'))
                return null;
        }
        return n.Length == 0 ? null : n;
    }
}

/// <summary>
/// Reads the named functions and their call sites, the declared types of names and the imports from a tree-sitter tree. A function without a name
/// (a lambda, a callback, an arrow function passed as an argument) is not a function of its own: its calls belong to the named function around it.
/// A named function nested in another one is its own function, so its calls are not counted twice. Reading stops once the file holds more than
/// <paramref name="maxFunctions"/> functions.
/// </summary>
internal static class CallGraphExtractor
{
    private static readonly HashSet<string> ClassNodeTypes = new(StringComparer.Ordinal)
    {
        // C#
        "class_declaration", "struct_declaration", "record_declaration", "record_struct_declaration", "interface_declaration",
        // TypeScript / JavaScript
        "abstract_class_declaration", "class",
        // Python
        "class_definition",
        // Java
        "enum_declaration",
    };

    private static readonly HashSet<string> CallNodeTypes = new(StringComparer.Ordinal)
    {
        "invocation_expression", // C#
        "call_expression",       // TypeScript / JavaScript
        "call",                  // Python
        "method_invocation",     // Java
    };

    /// <summary>What the file declares, in source order. The function list stops after <paramref name="maxFunctions"/> + 1 entries.</summary>
    public static ParsedFile Extract(string file, Node root, int maxFunctions = int.MaxValue)
    {
        var parsed = new ParsedFile { File = file };
        Walk(file, root, parsed, maxFunctions, new List<string>());
        return parsed;
    }

    private static void Walk(string file, Node node, ParsedFile parsed, int maxFunctions, List<string> classes)
    {
        if (parsed.Functions.Count > maxFunctions)
            return;

        ReadDeclaration(node, parsed);

        if (LanguageMap.FunctionNodeTypes.Contains(node.Type) && FunctionName(node) is { } name)
        {
            var calls = new List<CallSite>();
            CollectCalls(node, calls, isRoot: true);
            var (ownerKey, ownerLabel) = classes.Count == 0
                ? (file, file[(file.LastIndexOf('/') + 1)..])
                : (file + "#" + string.Join('.', classes), classes[^1]);
            parsed.Functions.Add(new ParsedFunction(
                file, name, ownerKey, ownerLabel,
                (int)node.StartPosition.Row + 1, (int)node.EndPosition.Row + 1, (int)node.StartPosition.Column,
                calls));
        }

        var isClass = ClassNodeTypes.Contains(node.Type);
        if (isClass)
            classes.Add(Field(node, "name") is { } n && Identifier(n) is { } className ? className : "(class)");
        foreach (var child in node.NamedChildren)
            Walk(file, child, parsed, maxFunctions, classes);
        if (isClass)
            classes.RemoveAt(classes.Count - 1);
    }

    private static void CollectCalls(Node node, List<CallSite> calls, bool isRoot)
    {
        // A named function inside this one holds its own calls.
        if (!isRoot && LanguageMap.FunctionNodeTypes.Contains(node.Type) && FunctionName(node) != null)
            return;

        if (CallNodeTypes.Contains(node.Type) && CallTarget(node) is { } target)
            calls.Add(new CallSite(target.Name, target.Receiver, (int)node.StartPosition.Row + 1, (int)node.StartPosition.Column));

        foreach (var child in node.NamedChildren)
            CollectCalls(child, calls, isRoot: false);
    }

    // ---- Declared types and imports -----------------------------------------------------------

    private static void ReadDeclaration(Node node, ParsedFile parsed)
    {
        switch (node.Type)
        {
            // C# fields and locals, Java fields and locals: a type and one or more declarators.
            case "variable_declaration":
            case "field_declaration" when Field(node, "type") != null:
            case "local_variable_declaration":
            {
                var type = Field(node, "type");
                foreach (var declarator in node.NamedChildren.Where(c => c.Type == "variable_declarator"))
                {
                    var declaredName = Field(declarator, "name") ?? declarator.NamedChildren.FirstOrDefault(c => c.Type == "identifier");
                    var typeText = type?.Text;
                    if (typeText is null or "var" && CreatedType(declarator) is { } created)
                        typeText = created;
                    parsed.Bind(declaredName?.Text, typeText);
                }
                break;
            }
            // C# properties and parameters, Java parameters.
            case "property_declaration":
            case "parameter":
            case "formal_parameter":
                parsed.Bind(Field(node, "name")?.Text, Field(node, "type")?.Text);
                break;
            // TypeScript parameters (constructor parameter properties included) and class fields.
            case "required_parameter":
            case "optional_parameter":
                parsed.Bind(Field(node, "pattern")?.Text, Field(node, "type")?.Text);
                break;
            case "public_field_definition":
            case "field_definition":
                parsed.Bind((Field(node, "name") ?? Field(node, "property"))?.Text, Field(node, "type")?.Text ?? NewType(Field(node, "value")));
                break;
            // TypeScript and JavaScript locals: `const list: PriceList` or `const list = new PriceList()`.
            case "variable_declarator" when Field(node, "type") != null || Field(node, "value") != null:
                parsed.Bind(Field(node, "name")?.Text, Field(node, "type")?.Text ?? NewType(Field(node, "value")));
                break;
            // `this.stock = new StockClient()`.
            case "assignment_expression":
                parsed.Bind(Field(node, "left")?.Text, NewType(Field(node, "right")));
                break;
            // Python: typed parameters, `x: Gateway = ...`, `self.gateway = Gateway()`.
            case "typed_parameter":
                parsed.Bind(node.NamedChildren.FirstOrDefault(c => c.Type == "identifier")?.Text, Field(node, "type")?.Text);
                break;
            case "assignment":
                parsed.Bind(Field(node, "left")?.Text, Field(node, "type")?.Text ?? PythonCallType(Field(node, "right")));
                break;
            // C#: declared namespaces and plain using directives, so a class name is visible only from its own namespace or a using of it.
            case "namespace_declaration":
            case "file_scoped_namespace_declaration":
                if (Field(node, "name")?.Text is { Length: > 0 } ns)
                    parsed.Namespaces.Add(ns);
                break;
            case "using_directive":
                if (node.NamedChildren.Count == 1 && node.NamedChildren[0].Type is "qualified_name" or "identifier"
                    && !(node.Text ?? "").Contains("static", StringComparison.Ordinal))
                    parsed.Usings.Add(node.NamedChildren[0].Text);
                break;
            case "import_statement" when Field(node, "source") is { } source:
                ReadScriptImport(node, source, parsed);
                break;
            case "import_from_statement":
                ReadPythonFromImport(node, parsed);
                break;
            case "import_statement":
                ReadPythonImport(node, parsed);
                break;
        }
    }

    /// <summary>The type of a <c>new T()</c> expression (C#, Java), or null.</summary>
    private static string? CreatedType(Node declarator)
    {
        foreach (var child in declarator.NamedChildren)
        {
            var target = child.Type == "equals_value_clause" ? child.NamedChildren.FirstOrDefault() : child;
            if (target?.Type == "object_creation_expression")
                return Field(target, "type")?.Text;
        }
        return null;
    }

    /// <summary>The class of a TypeScript or JavaScript <c>new T()</c>, or null.</summary>
    private static string? NewType(Node? value) =>
        value?.Type == "new_expression" ? Field(value, "constructor")?.Text : null;

    /// <summary>The callee of a Python call used as a constructor (<c>Gateway()</c>, <c>steps.Gateway()</c>), or null.</summary>
    private static string? PythonCallType(Node? value) =>
        value?.Type == "call" ? Field(value, "function")?.Text : null;

    private static void ReadScriptImport(Node node, Node source, ParsedFile parsed)
    {
        var specifier = source.Text?.Trim().Trim('\'', '"', '`');
        if (string.IsNullOrEmpty(specifier) || !(specifier.StartsWith("./", StringComparison.Ordinal) || specifier.StartsWith("../", StringComparison.Ordinal)))
            return; // A package or an alias: the file it names is not known.
        var resolved = ResolveRelative(DirectoryOf(parsed.File), StripScriptExtension(specifier));
        if (resolved == null)
            return;
        var module = new ModuleRef(resolved);
        foreach (var clause in node.NamedChildren.Where(c => c.Type == "import_clause"))
        {
            foreach (var part in clause.NamedChildren)
            {
                switch (part.Type)
                {
                    case "identifier":
                        parsed.ImportedSymbols[part.Text] = module;
                        break;
                    case "namespace_import":
                        if (part.NamedChildren.FirstOrDefault(c => c.Type == "identifier") is { } alias)
                            parsed.ModuleAliases[alias.Text] = module;
                        break;
                    case "named_imports":
                        foreach (var spec in part.NamedChildren.Where(c => c.Type == "import_specifier"))
                        {
                            var local = Field(spec, "alias") ?? Field(spec, "name");
                            if (local?.Text is { Length: > 0 } localName)
                                parsed.ImportedSymbols[localName] = module;
                        }
                        break;
                }
            }
        }
    }

    private static void ReadPythonFromImport(Node node, ParsedFile parsed)
    {
        var moduleNode = Field(node, "module_name");
        if (moduleNode == null)
            return;
        var module = PythonModule(parsed.File, moduleNode.Text ?? "");
        if (module == null)
            return;
        foreach (var child in node.NamedChildren)
        {
            if (child.StartPosition.Row == moduleNode.StartPosition.Row && child.StartPosition.Column == moduleNode.StartPosition.Column)
                continue;
            switch (child.Type)
            {
                case "dotted_name":
                    parsed.ImportedSymbols[child.Text] = module;
                    break;
                case "aliased_import":
                    if (Field(child, "alias")?.Text is { Length: > 0 } alias)
                        parsed.ImportedSymbols[alias] = module;
                    break;
            }
        }
    }

    private static void ReadPythonImport(Node node, ParsedFile parsed)
    {
        foreach (var child in node.NamedChildren)
        {
            var (name, alias) = child.Type switch
            {
                "dotted_name" => (child.Text, child.Text),
                "aliased_import" => (Field(child, "name")?.Text, Field(child, "alias")?.Text),
                _ => (null, null)
            };
            if (name == null || alias == null)
                continue;
            if (PythonModule(parsed.File, name) is { } module)
                parsed.ModuleAliases[alias] = module;
        }
    }

    /// <summary>A Python module path: <c>a.b</c> gives the suffix <c>a/b</c>; <c>..b</c> resolves against the importer's package.</summary>
    private static ModuleRef? PythonModule(string importer, string dotted)
    {
        var dots = 0;
        while (dots < dotted.Length && dotted[dots] == '.')
            dots++;
        var rest = dotted[dots..].Replace('.', '/');
        if (dots == 0)
            return rest.Length == 0 ? null : AnchoredPythonModule(importer, rest);
        var directory = DirectoryOf(importer);
        for (var i = 1; i < dots; i++)
        {
            if (directory.Length == 0)
                return null;
            directory = DirectoryOf(directory);
        }
        var path = rest.Length == 0 ? directory : directory.Length == 0 ? rest : directory + "/" + rest;
        return path.Length == 0 ? null : new ModuleRef(path);
    }

    /// <summary>The anchored paths of a Python absolute module <paramref name="module"/> (<c>a/b</c>) imported by <paramref name="importer"/>.</summary>
    private static ModuleRef AnchoredPythonModule(string importer, string module)
    {
        var paths = new List<string> { module, "src/" + module };
        var top = module.Split('/')[0];
        var segments = DirectoryOf(importer).Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < segments.Length; i++)
        {
            if (segments[i] == top)
            {
                var anchored = string.Join('/', segments[..i]) + "/" + module;
                if (!paths.Contains(anchored))
                    paths.Add(anchored);
            }
        }
        return new ModuleRef(paths);
    }

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash <= 0 ? "" : path[..slash];
    }

    private static string StripScriptExtension(string specifier)
    {
        foreach (var extension in new[] { ".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs", ".mts", ".cts" })
        {
            if (specifier.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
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
        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    // ---- Names ------------------------------------------------------------------------------

    /// <summary>The name a function is declared with, or null for a function that has none.</summary>
    internal static string? FunctionName(Node node)
    {
        if (Field(node, "name") is { } nameNode)
            return Identifier(nameNode);

        if (node.Type is "arrow_function" or "function_expression" or "function")
        {
            var parent = node.Parent;
            if (parent == null)
                return null;
            var holder = parent.Type switch
            {
                "variable_declarator" => Field(parent, "name"),
                "public_field_definition" or "field_definition" => Field(parent, "name") ?? Field(parent, "property"),
                "pair" => Field(parent, "key"),
                "assignment_expression" => Field(parent, "left"),
                _ => null
            };
            if (holder == null)
                return null;
            if (holder.Type == "member_expression" && Field(holder, "property") is { } property)
                return Identifier(property);
            return Identifier(holder);
        }
        return null;
    }

    private static string? Identifier(Node node)
    {
        var text = node.Text;
        if (string.IsNullOrEmpty(text))
            return null;
        // A generic name (`Load<T>`) is called by its identifier.
        var angle = text.IndexOf('<');
        if (angle > 0)
            text = text[..angle];
        text = text.Trim();
        foreach (var c in text)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '$' or '#'))
                return null;
        }
        return text.Length == 0 ? null : text.TrimStart('#');
    }

    private static (string Name, string? Receiver)? CallTarget(Node call)
    {
        if (call.Type == "method_invocation")
        {
            // Java: name and an optional object.
            var name = Field(call, "name") is { } n ? Identifier(n) : null;
            return name == null ? null : (name, Field(call, "object")?.Text);
        }

        var function = Field(call, "function");
        if (function == null)
            return null;
        switch (function.Type)
        {
            case "identifier":
                return Identifier(function) is { } bare ? (bare, null) : null;
            case "generic_name":
                return Identifier(function) is { } generic ? (generic, null) : null;
            case "member_access_expression": // C#
                return Member(function, "name", "expression");
            case "member_expression": // TypeScript / JavaScript
                return Member(function, "property", "object");
            case "attribute": // Python
                return Member(function, "attribute", "object");
            case "member_binding_expression": // C# a?.B(): the receiver is not known here.
                return Field(function, "name") is { } bound && Identifier(bound) is { } boundName ? (boundName, "?") : null;
            default:
                return null;
        }
    }

    private static (string Name, string? Receiver)? Member(Node member, string nameField, string receiverField)
    {
        var nameNode = Field(member, nameField);
        if (nameNode == null || Identifier(nameNode) is not { } name)
            return null;
        return (name, Field(member, receiverField)?.Text ?? "?");
    }

    private static Node? Field(Node? node, string name)
    {
        if (node == null)
            return null;
        try { return node[name]; }
        catch { return null; }
    }
}
