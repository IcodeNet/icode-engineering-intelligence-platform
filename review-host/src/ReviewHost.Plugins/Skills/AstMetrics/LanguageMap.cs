using TreeSitter;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Maps file extensions to tree-sitter language identifiers.
/// </summary>
internal static class LanguageMap
{
    private static readonly Dictionary<string, string> ExtensionToLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "c_sharp",
        [".ts"] = "typescript",
        [".tsx"] = "tsx",
        [".js"] = "javascript",
        [".jsx"] = "javascript",
        [".py"] = "python",
        [".java"] = "java",
    };

    /// <summary>
    /// Languages where the native library name doesn't match the convention (hyphens vs underscores).
    /// Key = our language id, Value = (library name, function name).
    /// </summary>
    private static readonly Dictionary<string, (string Library, string Function)> SpecialLibraryNames = new(StringComparer.Ordinal)
    {
        ["c_sharp"] = ("tree-sitter-c-sharp", "tree_sitter_c_sharp"),
    };

    public static string? GetLanguageId(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return string.IsNullOrEmpty(ext) ? null
            : ExtensionToLanguage.GetValueOrDefault(ext);
    }

    public static bool IsSupported(string filePath) => GetLanguageId(filePath) != null;

    /// <summary>
    /// Creates a tree-sitter Language, handling special library naming for C# etc.
    /// </summary>
    public static Language CreateLanguage(string languageId)
    {
        if (SpecialLibraryNames.TryGetValue(languageId, out var special))
            return new Language(special.Library, special.Function);
        return new Language(languageId);
    }

    /// <summary>
    /// Node types that represent a function per language: declarations and methods, and the functions with no name of their own
    /// (<see cref="AnonymousFunctionNodeTypes"/>). Each one gets its own metrics, also when it is nested in another function.
    /// </summary>
    internal static readonly HashSet<string> FunctionNodeTypes = new(StringComparer.Ordinal)
    {
        // C#
        "method_declaration", "constructor_declaration", "local_function_statement",
        "operator_declaration", "conversion_operator_declaration",
        "lambda_expression", "anonymous_method_expression",
        // TypeScript / JavaScript
        "function_declaration", "method_definition", "arrow_function", "function_expression",
        "generator_function_declaration", "generator_function",
        // Python
        "function_definition", "lambda",
        // Java
        // method_declaration, constructor_declaration and lambda_expression already covered
    };

    /// <summary>
    /// Function node types that can have no name of their own: a lambda (a short function written inline, such as <c>x =&gt; x &gt; 0</c>),
    /// a C# anonymous method (<c>delegate { ... }</c>), and a JavaScript or TypeScript arrow function or function expression, often a callback
    /// (a function passed to another function, which calls it). Such a function is named by the variable it is assigned to, or by its line.
    /// </summary>
    internal static readonly HashSet<string> AnonymousFunctionNodeTypes = new(StringComparer.Ordinal)
    {
        "lambda_expression", "anonymous_method_expression", // C#, Java
        "arrow_function", "function_expression", "generator_function", // TypeScript / JavaScript
        "lambda", // Python
    };

    /// <summary>
    /// Node types that are decision points for cyclomatic complexity.
    /// Each occurrence adds +1 to cyclomatic complexity (base is 1).
    /// </summary>
    internal static readonly HashSet<string> CyclomaticDecisionTypes = new(StringComparer.Ordinal)
    {
        "if_statement", "elif_clause",
        "for_statement", "for_in_statement", "enhanced_for_statement", "foreach_statement",
        "while_statement", "do_statement",
        "catch_clause", "except_clause",
        "conditional_expression", "ternary_expression",
        "switch_case", "switch_expression_arm", "switch_section", // C# uses switch_section per case
        "case_clause",
    };

    /// <summary>
    /// Node types that are decision points only when they are a <c>case</c> label, not a <c>default</c> label.
    /// Java's grammar gives every label, <c>case</c> or <c>default</c>, the same node type (<c>switch_label</c>), in both the colon form
    /// (<c>case 1:</c>, inside a <c>switch_block_statement_group</c>) and the arrow form (<c>case 1 -></c>, inside a <c>switch_rule</c>).
    /// Counting the label rather than its group counts each <c>case</c> once, so stacked labels (<c>case 1: case 2:</c>) count once each,
    /// as C# counts each stacked label's <c>switch_section</c>, and <c>case 1, 2 -></c> counts once.
    /// </summary>
    internal static readonly HashSet<string> CaseLabelDecisionTypes = new(StringComparer.Ordinal)
    {
        "switch_label", // Java
    };

    /// <summary>
    /// Whether the node adds +1 to cyclomatic complexity and to the conditional count: a node type in <see cref="CyclomaticDecisionTypes"/>
    /// that is not a default branch (<see cref="IsDefaultBranch"/>), or a label in <see cref="CaseLabelDecisionTypes"/> whose first token
    /// is <c>case</c>. A default branch is the path taken when no <c>case</c> matches, so it is not a decision of its own (issue 437).
    /// </summary>
    internal static bool IsCyclomaticDecision(Node node)
    {
        var nodeType = node.Type;
        if (CaseLabelDecisionTypes.Contains(nodeType))
            return FirstTokenIs(node, "case");
        return CyclomaticDecisionTypes.Contains(nodeType) && !IsDefaultBranch(node);
    }

    /// <summary>
    /// Whether the node is the default branch of a switch or match: the branch taken when nothing before it matched, because its pattern
    /// always matches and it has no guard. That is a C# <c>default:</c> section; a C# <c>case</c> section or switch expression arm whose
    /// pattern is the discard <c>_</c> or <c>var x</c>; or a Python <c>case</c> whose pattern is the wildcard <c>_</c> or a bare name that
    /// captures the value (<c>case y:</c>), also bound with <c>as</c> (<c>_ as y</c>) or in brackets (<c>(_)</c>). An "or" pattern (C#
    /// <c>2 or _</c>, Python <c>2 | _</c>) always matches when any one of its alternatives does by these rules, so it is a default branch
    /// too, also when the "or" is in brackets or inside another "or". A guarded form
    /// (<c>case var x when x &gt; 5:</c>, <c>_ when x =&gt;</c>, <c>case _ if x:</c>, <c>case y if y &gt; 0:</c>) can fail to match, so it stays
    /// a decision. JavaScript and TypeScript give <c>default</c> its own node type (<c>switch_default</c>), and Java's
    /// <c>default</c> label is left out by <see cref="IsCyclomaticDecision"/>.
    /// </summary>
    internal static bool IsDefaultBranch(Node node) => node.Type switch
    {
        "switch_section" => FirstTokenIs(node, "default") || IsUnguardedCatchAll(node),
        "switch_expression_arm" => IsUnguardedCatchAll(node),
        "case_clause" => IsUnguardedWildcardCase(node),
        _ => false,
    };

    /// <summary>C#: a <c>case</c> section or switch expression arm whose first pattern always matches, with no <c>when</c> clause.</summary>
    private static bool IsUnguardedCatchAll(Node sectionOrArm)
    {
        var named = sectionOrArm.NamedChildren;
        return named.Count > 0 && IsCSharpCatchAllPattern(named[0]) && !HasChildOfType(sectionOrArm, "when_clause");
    }

    /// <summary>
    /// C#: the discard <c>_</c>, a <c>var x</c> (or <c>var _</c>) pattern, an <c>or_pattern</c> with at least one alternative that
    /// always matches (<c>2 or _</c>), or any of those in brackets. C# reads <c>not 2 or _</c> as <c>(not 2) or _</c>, which always
    /// matches, but the parser reads it as <c>not (2 or _)</c>, a <c>negated_pattern</c>, so it stays a decision: one path too many, the
    /// safe way.
    /// </summary>
    private static bool IsCSharpCatchAllPattern(Node pattern)
    {
        var named = pattern.NamedChildren;
        return pattern.Type switch
        {
            "discard" => true,
            "parenthesized_pattern" => named.Count == 1 && IsCSharpCatchAllPattern(named[0]),
            "declaration_pattern" => named.Count == 2 && named[0].Type == "implicit_type" && named[1].Type is "identifier" or "discard",
            "or_pattern" => named.Any(IsCSharpCatchAllPattern),
            _ => false,
        };
    }

    /// <summary>Python: a <c>case</c> clause with one pattern that always matches (<see cref="IsPythonCatchAll"/>), and no <c>if</c> guard.</summary>
    private static bool IsUnguardedWildcardCase(Node clause)
    {
        if (HasChildOfType(clause, "if_clause"))
            return false;
        var patterns = clause.NamedChildren.Where(c => c.Type == "case_pattern").ToList();
        return patterns.Count == 1 && IsPythonCatchAll(patterns[0]);
    }

    /// <summary>
    /// Python: a <c>case_pattern</c> that always matches: the wildcard <c>_</c>, a capture pattern (one bare name, such as <c>y</c>, which
    /// takes any value), either of those bound to a name (<c>_ as y</c>), or any of those in brackets. A dotted name such as
    /// <c>Color.RED</c> is a value pattern, which compares and can fail, so only a name of one part counts. The parser reads <c>(_)</c> as a
    /// tuple pattern, but with no comma it is only brackets around the pattern, as Python itself reads it; <c>(_,)</c> is a real one-item
    /// tuple, which matches only a sequence of one item.
    /// </summary>
    private static bool IsPythonCatchAll(Node casePattern)
    {
        var parts = casePattern.Children;
        return parts.Count == 1 && IsPythonCatchAllPart(parts[0]);
    }

    /// <summary>
    /// Python: the one part of a <c>case_pattern</c>, or one alternative of a <c>union_pattern</c>, that always matches (see
    /// <see cref="IsPythonCatchAll"/>). A <c>union_pattern</c> (<c>2 | _</c>) holds its alternatives directly, between <c>|</c> tokens,
    /// and always matches when any one of them does.
    /// </summary>
    private static bool IsPythonCatchAllPart(Node part)
    {
        var named = part.NamedChildren;
        return part.Type switch
        {
            "_" => true,
            "dotted_name" => named.Count == 1 && named[0].Type == "identifier",
            "as_pattern" => named.Count > 0 && named[0].Type == "case_pattern" && IsPythonCatchAll(named[0]),
            "tuple_pattern" => named.Count == 1 && !HasChildOfType(part, ",") && named[0].Type == "case_pattern" && IsPythonCatchAll(named[0]),
            "union_pattern" => part.Children.Any(c => c.Type != "|" && IsPythonCatchAllPart(c)),
            _ => false,
        };
    }

    private static bool FirstTokenIs(Node node, string tokenType)
    {
        var children = node.Children;
        return children.Count > 0 && children[0].Type == tokenType;
    }

    private static bool HasChildOfType(Node node, string childType) => node.Children.Any(c => c.Type == childType);

    /// <summary>
    /// Whether the node is a structure that adds 1 plus the nesting level to cognitive complexity and adds a nesting level for its children
    /// (a node type in <see cref="NestingStructureTypes"/>). A switch counts once, not once per case, in every form: a switch statement,
    /// a Java switch (statement or expression, which the Java grammar both calls <c>switch_expression</c>, issue 438), a C# switch
    /// expression (<c>x switch { ... }</c>, the same node type) and a Python <c>match</c> statement.
    /// </summary>
    internal static bool IsNestingStructure(Node node) => NestingStructureTypes.Contains(node.Type);

    /// <summary>
    /// Node types that create nesting for cognitive complexity.
    /// These contribute (1 + nesting_level) when nested.
    /// </summary>
    internal static readonly HashSet<string> NestingStructureTypes = new(StringComparer.Ordinal)
    {
        "if_statement", "elif_clause",
        "for_statement", "for_in_statement", "enhanced_for_statement", "foreach_statement",
        "while_statement", "do_statement",
        "switch_statement", "switch_expression", "match_statement",
        "catch_clause", "except_clause",
        "conditional_expression", "ternary_expression",
    };

    /// <summary>
    /// Node types that add +1 to cognitive complexity without adding nesting (SonarSource: else adds +1 only).
    /// else_clause is the main one; children of these nodes are still processed at current nesting.
    /// </summary>
    internal static readonly HashSet<string> FlatCognitiveOnlyTypes = new(StringComparer.Ordinal)
    {
        "else_clause", "else",
    };

    /// <summary>
    /// Operators that count as logical complexity (+1 cyclomatic, +1 cognitive).
    /// These appear as anonymous child nodes of binary_expression / boolean_operator.
    /// </summary>
    internal static readonly HashSet<string> LogicalOperatorTypes = new(StringComparer.Ordinal)
    {
        "&&", "||",
        "and", "or",          // Python
        "??",                  // null coalescing (C#, TS/JS)
    };

    /// <summary>
    /// Node types whose conditional children count toward branching (case, break, return, throw, continue).
    /// </summary>
    internal static readonly HashSet<string> BranchKeywordTypes = new(StringComparer.Ordinal)
    {
        "return_statement", "throw_statement", "throw_expression",
        "break_statement", "continue_statement",
        "yield_statement",
    };
}
