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

    /// <summary>Node types that represent function/method declarations per language.</summary>
    internal static readonly HashSet<string> FunctionNodeTypes = new(StringComparer.Ordinal)
    {
        // C#
        "method_declaration", "constructor_declaration", "local_function_statement",
        "operator_declaration", "conversion_operator_declaration",
        // TypeScript / JavaScript
        "function_declaration", "method_definition", "arrow_function", "function_expression",
        "generator_function_declaration", "generator_function",
        // Python
        "function_definition",
        // Java
        // method_declaration and constructor_declaration already covered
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
    /// Whether the node adds +1 to cyclomatic complexity and to the conditional count: a node type in <see cref="CyclomaticDecisionTypes"/>,
    /// or a label in <see cref="CaseLabelDecisionTypes"/> whose first token is <c>case</c> (a <c>default</c> label is not a decision).
    /// </summary>
    internal static bool IsCyclomaticDecision(Node node)
    {
        var nodeType = node.Type;
        if (CyclomaticDecisionTypes.Contains(nodeType))
            return true;
        if (!CaseLabelDecisionTypes.Contains(nodeType))
            return false;
        var children = node.Children;
        return children.Count > 0 && children[0].Type == "case";
    }

    /// <summary>
    /// Node types that create nesting for cognitive complexity.
    /// These contribute (1 + nesting_level) when nested.
    /// </summary>
    internal static readonly HashSet<string> NestingStructureTypes = new(StringComparer.Ordinal)
    {
        "if_statement", "elif_clause",
        "for_statement", "for_in_statement", "enhanced_for_statement", "foreach_statement",
        "while_statement", "do_statement",
        "switch_statement",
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
