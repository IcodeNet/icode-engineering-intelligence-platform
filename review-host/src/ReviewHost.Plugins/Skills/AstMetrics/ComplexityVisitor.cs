using TreeSitter;

namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Walks a tree-sitter AST to compute per-function complexity metrics.
/// Produces one <see cref="FunctionMetrics"/> per function/method found in the tree.
/// </summary>
internal sealed class ComplexityVisitor
{
    private readonly string _filePath;
    private readonly List<FunctionMetrics> _results = new();

    public ComplexityVisitor(string filePath)
    {
        _filePath = filePath;
    }

    public IReadOnlyList<FunctionMetrics> Visit(Node root)
    {
        _results.Clear();
        WalkForFunctions(root);
        return _results;
    }

    private void WalkForFunctions(Node node)
    {
        if (LanguageMap.FunctionNodeTypes.Contains(node.Type))
        {
            var metrics = AnalyzeFunction(node);
            _results.Add(metrics);
            return;
        }

        foreach (var child in node.NamedChildren)
            WalkForFunctions(child);
    }

    private FunctionMetrics AnalyzeFunction(Node funcNode)
    {
        var name = ResolveFunctionName(funcNode);
        var startLine = (int)funcNode.StartPosition.Row + 1;
        var endLine = (int)funcNode.EndPosition.Row + 1;

        int cyclomatic = 1;
        int cognitive = 0;
        int maxNesting = 0;
        int conditionals = 0;
        int branching = 0;

        WalkComplexity(funcNode, parent: null, isElseBranch: false, nestingLevel: 0, ref cyclomatic, ref cognitive, ref maxNesting, ref conditionals, ref branching);

        return new FunctionMetrics
        {
            File = _filePath,
            FunctionName = name,
            StartLine = startLine,
            EndLine = endLine,
            CyclomaticComplexity = cyclomatic,
            CognitiveComplexity = cognitive,
            MaxNestingDepth = maxNesting,
            ConditionalCount = conditionals,
            BranchingCount = branching,
        };
    }

    private static void WalkComplexity(
        Node node, Node? parent, bool isElseBranch, int nestingLevel,
        ref int cyclomatic, ref int cognitive, ref int maxNesting,
        ref int conditionals, ref int branching)
    {
        var nodeType = node.Type;
        var isDecision = LanguageMap.IsCyclomaticDecision(node);
        var isNesting = LanguageMap.NestingStructureTypes.Contains(nodeType);
        var isFlatCognitive = LanguageMap.FlatCognitiveOnlyTypes.Contains(nodeType);
        var isBranch = LanguageMap.BranchKeywordTypes.Contains(nodeType);

        if (isDecision)
        {
            cyclomatic++;
            conditionals++;
        }

        if (isNesting)
        {
            cognitive += 1 + nestingLevel;
            if (nestingLevel + 1 > maxNesting)
                maxNesting = nestingLevel + 1;
        }

        // SonarSource: else adds +1 cognitive without nesting increment for the keyword itself
        if (isFlatCognitive)
            cognitive += 1;
        if (isElseBranch)
            cognitive += 1;

        if (isBranch)
            branching++;

        CheckLogicalOperators(node, parent, ref cyclomatic, ref cognitive, ref conditionals);

        var childNesting = nestingLevel;
        if (isNesting)
            childNesting = nestingLevel + 1;
        else if (isFlatCognitive || isElseBranch)
            childNesting = nestingLevel + 1;

        WalkChildren(node, childNesting, ref cyclomatic, ref cognitive, ref maxNesting, ref conditionals, ref branching);
    }

    /// <summary>
    /// Walks the named children of <paramref name="node"/>, skipping nested functions, which get no metrics of their own (see issue 449).
    /// Only the third named child of an <c>if_statement</c> counts as its else branch.
    /// </summary>
    private static void WalkChildren(
        Node node, int childNesting,
        ref int cyclomatic, ref int cognitive, ref int maxNesting,
        ref int conditionals, ref int branching)
    {
        var named = node.NamedChildren;
        for (int i = 0; i < named.Count; i++)
        {
            var child = named[i];
            if (LanguageMap.FunctionNodeTypes.Contains(child.Type))
                continue;
            bool childIsElse = (node.Type == "if_statement" && named.Count >= 3 && i == 2);
            WalkComplexity(child, node, childIsElse, childNesting, ref cyclomatic, ref cognitive, ref maxNesting, ref conditionals, ref branching);
        }
    }

    /// <summary>
    /// Logical operators per SonarSource: +1 cyclomatic per operator; +1 cognitive per "run" of same operator.
    /// Only processes at the root of a logical chain to avoid double-counting; flattens chain and counts runs.
    /// </summary>
    private static void CheckLogicalOperators(Node node, Node? parent, ref int cyclomatic, ref int cognitive, ref int conditionals)
    {
        if (node.Type is not ("binary_expression" or "boolean_operator"))
            return;

        var op = GetLogicalOperatorType(node);
        if (op == null) return;
        if (parent != null && (parent.Type is "binary_expression" or "boolean_operator") && GetLogicalOperatorType(parent) != null)
            return;

        var operators = new List<string>();
        FlattenLogicalOperators(node, operators);

        if (operators.Count == 0) return;

        cyclomatic += operators.Count;
        conditionals += operators.Count;

        int runs = 1;
        for (int i = 1; i < operators.Count; i++)
            if (operators[i] != operators[i - 1]) runs++;
        cognitive += runs;
    }

    private static string? GetLogicalOperatorType(Node n)
    {
        foreach (var c in n.Children)
        {
            if (c.IsNamed) continue;
            if (LanguageMap.LogicalOperatorTypes.Contains(c.Type)) return c.Type;
        }
        return null;
    }

    /// <summary>In-order flatten of a logical expression tree; collects operator tokens in evaluation order.</summary>
    private static void FlattenLogicalOperators(Node n, List<string> operators)
    {
        if (n.Type is not ("binary_expression" or "boolean_operator")) return;
        var childOp = GetLogicalOperatorType(n);
        if (childOp == null) return;
        var named = n.NamedChildren;
        if (named.Count >= 1) FlattenLogicalOperators(named[0], operators);
        operators.Add(childOp);
        if (named.Count >= 2) FlattenLogicalOperators(named[1], operators);
    }

    private static string ResolveFunctionName(Node funcNode)
    {
        var nameField = TryGetField(funcNode, "name");
        if (nameField != null)
            return nameField.Text ?? nameField.Type;

        if (funcNode.Type == "arrow_function" || funcNode.Type == "function_expression")
        {
            var parent = funcNode.Parent;
            if (parent?.Type is "variable_declarator" or "assignment_expression" or "pair")
            {
                var lhs = TryGetField(parent, "name") ?? TryGetField(parent, "key") ?? TryGetField(parent, "left");
                if (lhs != null)
                    return lhs.Text ?? "(anonymous)";
            }
            return "(anonymous)";
        }

        return funcNode.Type;
    }

    private static Node? TryGetField(Node node, string fieldName)
    {
        try { return node[fieldName]; }
        catch { return null; }
    }
}
