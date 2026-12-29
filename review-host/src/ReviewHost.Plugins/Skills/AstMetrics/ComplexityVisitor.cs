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
        WalkForFunctions(root, insideFunction: false);
        return _results;
    }

    /// <summary>
    /// Adds the metrics of every function under <paramref name="node"/>, in source order, the enclosing function before the functions nested in it.
    /// The walk goes on into a function's body, so a nested function (a local function, a lambda, an arrow function or callback, a nested <c>def</c>)
    /// gets metrics of its own. Its decisions count there only: <see cref="WalkChildren"/> leaves it out of the enclosing function's counts.
    /// A function with no name of its own (<see cref="LanguageMap.AnonymousFunctionNodeTypes"/>) inside another function is marked
    /// <see cref="FunctionMetrics.IsNestedLambda"/>, so the PR total counts its decisions but not its base of 1. A named function expression
    /// (<c>const f = function inner() {}</c>) has a name of its own, so it keeps its base, like a nested function declaration.
    /// </summary>
    private void WalkForFunctions(Node node, bool insideFunction)
    {
        var isFunction = LanguageMap.FunctionNodeTypes.Contains(node.Type);
        if (isFunction)
            _results.Add(AnalyzeFunction(node, isNestedLambda: insideFunction && HasNoNameOfItsOwn(node)));

        foreach (var child in node.NamedChildren)
            WalkForFunctions(child, insideFunction || isFunction);
    }

    private FunctionMetrics AnalyzeFunction(Node funcNode, bool isNestedLambda)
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
            IsNestedLambda = isNestedLambda,
        };
    }

    private static void WalkComplexity(
        Node node, Node? parent, bool isElseBranch, int nestingLevel,
        ref int cyclomatic, ref int cognitive, ref int maxNesting,
        ref int conditionals, ref int branching)
    {
        var nodeType = node.Type;
        var isDecision = LanguageMap.IsCyclomaticDecision(node);
        var isNesting = LanguageMap.IsNestingStructure(node);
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
    /// Walks the named children of <paramref name="node"/>, skipping nested functions, which get metrics of their own (<see cref="WalkForFunctions"/>).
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

    /// <summary>
    /// The function's name: its own name, or for a function with none (<see cref="LanguageMap.AnonymousFunctionNodeTypes"/>) the variable, property
    /// or key it is assigned to (the whole left-hand side of an assignment, such as <c>button.Click</c>), else <c>&lt;anonymous&gt;@L</c> with its
    /// first line and <c>:C</c> with the column of its first character, such as <c>&lt;anonymous&gt;@L12:C17</c> for a callback. The column is
    /// counted from 1 in UTF-16 code units (the 16-bit pieces .NET stores text in), the way .NET and VS Code count, so a character outside the
    /// Basic Multilingual Plane, such as most emoji, counts as 2. The column keeps the messages of two callbacks on one line apart, so a reader can
    /// tell them apart; the v2 fingerprint leaves the line and column out (<see cref="ReviewHost.Core.FingerprintHelper.NormaliseText"/>), so a
    /// dismissal survives a moved callback, and its occurrence index keeps the two fingerprints apart.
    /// Any other node with no name, such as a C# operator, is named by its node type.
    /// </summary>
    private static string ResolveFunctionName(Node funcNode)
    {
        var nameField = TryGetField(funcNode, "name");
        if (nameField != null)
            return nameField.Text ?? nameField.Type;

        if (!LanguageMap.AnonymousFunctionNodeTypes.Contains(funcNode.Type))
            return funcNode.Type;

        return AssignedName(funcNode) ?? $"<anonymous>@L{funcNode.StartPosition.Row + 1}:C{funcNode.StartPosition.Column + 1}";
    }

    /// <summary>
    /// The text of the variable, property or key that a function with no name of its own is assigned to, or null when it is not assigned.
    /// A C# property with an initialiser (<c>public Func&lt;int, bool&gt; IsLarge { get; } = x =&gt; x &gt; 10;</c>) holds the function directly in its
    /// <c>property_declaration</c>, so it names the function too; the body of an expression-bodied property (<c>=&gt; ...</c>) sits in an
    /// <c>arrow_expression_clause</c> and does not.
    /// </summary>
    private static string? AssignedName(Node funcNode)
    {
        var parent = funcNode.Parent;
        if (parent?.Type is not ("variable_declarator" or "assignment_expression" or "assignment" or "pair" or "public_field_definition" or "field_definition" or "property_declaration"))
            return null;
        var holder = TryGetField(parent, "name") ?? TryGetField(parent, "key") ?? TryGetField(parent, "left") ?? TryGetField(parent, "property");
        return string.IsNullOrEmpty(holder?.Text) ? null : holder.Text;
    }

    /// <summary>
    /// True for a function node with no name of its own: one of <see cref="LanguageMap.AnonymousFunctionNodeTypes"/> with no <c>name</c> field.
    /// A JavaScript or TypeScript function expression can carry a name (<c>function inner() {}</c>); then it is not nameless.
    /// </summary>
    private static bool HasNoNameOfItsOwn(Node funcNode) =>
        LanguageMap.AnonymousFunctionNodeTypes.Contains(funcNode.Type) && TryGetField(funcNode, "name") == null;

    private static Node? TryGetField(Node node, string fieldName)
    {
        try { return node[fieldName]; }
        catch { return null; }
    }
}
