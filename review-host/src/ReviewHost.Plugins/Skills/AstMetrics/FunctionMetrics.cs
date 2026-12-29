namespace ReviewHost.Skills.AstMetrics;

/// <summary>
/// Complexity metrics for a single function/method, computed via AST analysis.
/// </summary>
public sealed record FunctionMetrics
{
    public required string File { get; init; }
    public required string FunctionName { get; init; }
    public int StartLine { get; init; }
    public int EndLine { get; init; }
    public int CyclomaticComplexity { get; init; }
    public int CognitiveComplexity { get; init; }
    public int MaxNestingDepth { get; init; }
    public int ConditionalCount { get; init; }
    public int BranchingCount { get; init; }

    /// <summary>
    /// True for a function with no name of its own (a lambda, an anonymous method, an arrow function or function expression, often a callback)
    /// that sits inside another function. A named nested function, such as a C# local function, a Python nested <c>def</c> or a named
    /// JavaScript or TypeScript function expression (<c>function inner() {}</c>), is not one.
    /// </summary>
    public bool IsNestedLambda { get; init; }

    /// <summary>
    /// What the function adds to the PR total of the cyclomatic dimension: its <see cref="CyclomaticComplexity"/>, less the base of 1 for a
    /// nested lambda (<see cref="IsNestedLambda"/>), which adds only its decisions. Its own value and its per-function limit do not change.
    /// </summary>
    public int CyclomaticInPrTotal => IsNestedLambda ? CyclomaticComplexity - 1 : CyclomaticComplexity;
}
