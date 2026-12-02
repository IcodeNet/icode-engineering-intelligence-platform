using ReviewHost.Skills.AstMetrics;
using TreeSitter;

namespace ReviewHost.Skills.CallGraph;

/// <summary>One call site inside a function: the name of the function called and the receiver text, if any (<c>this</c>, <c>self</c>, <c>repo</c>).</summary>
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
/// Reads the named functions and their call sites from a tree-sitter tree. A function without a name (a lambda, a callback, an arrow function
/// passed as an argument) is not a function of its own: its calls belong to the named function around it. A named function nested in another one
/// is its own function, so its calls are not counted twice.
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

    /// <summary>The named functions of one file, in source order. Returns an empty list when the tree has none.</summary>
    public static IReadOnlyList<ParsedFunction> Extract(string file, Node root)
    {
        var results = new List<ParsedFunction>();
        Walk(file, root, results);
        return results;
    }

    private static void Walk(string file, Node node, List<ParsedFunction> results)
    {
        if (LanguageMap.FunctionNodeTypes.Contains(node.Type) && FunctionName(node) is { } name)
        {
            var calls = new List<CallSite>();
            CollectCalls(node, calls, isRoot: true);
            var (ownerKey, ownerLabel) = Owner(file, node);
            results.Add(new ParsedFunction(
                file, name, ownerKey, ownerLabel,
                (int)node.StartPosition.Row + 1, (int)node.EndPosition.Row + 1, (int)node.StartPosition.Column,
                calls));
        }

        foreach (var child in node.NamedChildren)
            Walk(file, child, results);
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
            case "member_binding_expression": // C# a?.B()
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

    /// <summary>The class around a function (innermost first in the key), or the module of the file when no class holds it.</summary>
    private static (string Key, string Label) Owner(string file, Node function)
    {
        var names = new List<string>();
        for (var parent = function.Parent; parent != null; parent = parent.Parent)
        {
            if (!ClassNodeTypes.Contains(parent.Type))
                continue;
            var name = Field(parent, "name") is { } n ? Identifier(n) : null;
            names.Add(name ?? "(class)");
        }
        if (names.Count == 0)
        {
            var slash = file.LastIndexOf('/');
            return (file, slash < 0 ? file : file[(slash + 1)..]);
        }
        names.Reverse();
        return (file + "#" + string.Join('.', names), names[^1]);
    }

    private static Node? Field(Node node, string name)
    {
        try { return node[name]; }
        catch { return null; }
    }
}
