using TreeSitter;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>A named declaration that the docstring check counts: its name as the source writes it, its first and last lines, and whether it has a doc comment.</summary>
internal sealed record DocumentableFunction(string Name, int StartLine, int EndLine, bool HasDocComment);

/// <summary>
/// Finds, in the parsed source, the named declarations that the docstring check counts and tells whether each has a doc comment.
/// A doc comment is the comment right above the declaration that the language's documentation tools read: <c>///</c> or <c>/** */</c> in C#,
/// <c>/** */</c> in TypeScript, JavaScript and Java, and a docstring (a string as the first statement of the body) in Python. Decorators and
/// annotations may stand between the comment and the declaration; a blank line or a plain comment (<c>//</c>, <c>/* */</c>) may not.
/// </summary>
internal static class DocCommentReader
{
    /// <summary>
    /// The function node types that have a name of their own and so can carry a doc comment. Arrow functions, function expressions, generators
    /// written as expressions and C# local functions are left out: a documentation tool does not read a comment on them.
    /// </summary>
    internal static readonly HashSet<string> NamedDeclarationTypes = new(StringComparer.Ordinal)
    {
        // C#
        "method_declaration", "constructor_declaration", "operator_declaration", "conversion_operator_declaration",
        // TypeScript / JavaScript
        "function_declaration", "generator_function_declaration", "method_definition",
        // Python
        "function_definition",
        // Java: method_declaration and constructor_declaration are listed under C#
    };

    // Nodes that may stand between a doc comment and its declaration.
    private static readonly HashSet<string> BetweenTypes = new(StringComparer.Ordinal) { "decorator", "annotation", "marker_annotation" };

    // Nodes that wrap a declaration, so the comment stands above the wrapper (export function f, a decorated Python function).
    private static readonly HashSet<string> WrapperTypes = new(StringComparer.Ordinal) { "export_statement", "decorated_definition" };

    /// <summary>True when <paramref name="funcNode"/> is a named declaration (<see cref="NamedDeclarationTypes"/>).</summary>
    public static bool IsNamedDeclaration(Node funcNode) => NamedDeclarationTypes.Contains(funcNode.Type);

    /// <summary>
    /// The named declarations under <paramref name="root"/>, in source order. This traversal is the docstring check's own, apart from the complexity one
    /// (<see cref="ComplexityVisitor"/>): it goes through anonymous functions (an arrow function, a function expression, a C# local function) to the named
    /// declarations inside them, so <c>(() => { function run() {} })();</c> finds <c>run</c>. It does not look inside a named declaration, so a function
    /// nested in a named one is not counted; the complexity traversal, unlike it, gives every nested function metrics of its own.
    /// </summary>
    public static IReadOnlyList<DocumentableFunction> FindDeclarations(Node root, string? languageId)
    {
        var found = new List<DocumentableFunction>();
        var pending = new Stack<Node>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (IsNamedDeclaration(node))
            {
                found.Add(Describe(node, languageId));
                continue;
            }
            // Pushed last to first, so the first child is read first and the declarations stay in source order.
            var children = node.NamedChildren;
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push(children[i]);
        }
        return found;
    }

    private static DocumentableFunction Describe(Node declaration, string? languageId)
    {
        var name = TryGetField(declaration, "name");
        return new DocumentableFunction(name?.Text ?? declaration.Type, (int)declaration.StartPosition.Row + 1, (int)declaration.EndPosition.Row + 1,
            HasDocComment(declaration, languageId));
    }

    /// <summary>True when the declaration has a doc comment: a docstring for Python (<paramref name="languageId"/> <c>python</c>), the comment above it otherwise.</summary>
    public static bool HasDocComment(Node funcNode, string? languageId) =>
        languageId == "python" ? HasPythonDocstring(funcNode) : HasCommentAbove(funcNode, languageId == "c_sharp");

    private static bool HasPythonDocstring(Node funcNode)
    {
        var body = TryGetField(funcNode, "body");
        if (body == null || body.NamedChildren.Count == 0)
            return false;
        // The grammar writes a docstring as a string straight under the block; older grammars wrap it in an expression statement.
        var first = body.NamedChildren[0];
        return first.Type == "string"
            || (first.Type == "expression_statement" && first.NamedChildren.Count > 0 && first.NamedChildren[0].Type == "string");
    }

    private static bool HasCommentAbove(Node funcNode, bool csharp)
    {
        var anchor = funcNode;
        while (anchor.Parent is { } parent && WrapperTypes.Contains(parent.Type))
            anchor = parent;

        var previous = anchor.PreviousSibling;
        while (previous != null && BetweenTypes.Contains(previous.Type))
        {
            anchor = previous;
            previous = previous.PreviousSibling;
        }
        if (previous == null || !previous.Type.Contains("comment", StringComparison.Ordinal))
            return false;
        // The comment must end on the line above the declaration (or on its first line): a blank line in between makes it a comment about something else.
        if (previous.EndPosition.Row + 1 < anchor.StartPosition.Row)
            return false;
        var text = previous.Text?.TrimStart() ?? "";
        return text.StartsWith("/**", StringComparison.Ordinal) || (csharp && text.StartsWith("///", StringComparison.Ordinal));
    }

    private static Node? TryGetField(Node node, string fieldName)
    {
        try { return node[fieldName]; }
        catch { return null; }
    }
}
