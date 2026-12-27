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
}
