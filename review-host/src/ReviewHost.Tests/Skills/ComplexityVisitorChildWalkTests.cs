using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// Pins how <see cref="ComplexityVisitor"/> walks the children of a node: nested functions are skipped,
/// the third child of an <c>if_statement</c> is treated as its else branch, and each child knows its parent,
/// so a chain of logical operators is counted once.
/// </summary>
public class ComplexityVisitorChildWalkTests : IDisposable
{
    private readonly AstMetricsService _service = new();

    public void Dispose() => _service.Dispose();

    private FunctionMetrics Single(string code)
    {
        var results = _service.ParseFile("src/Foo.cs", code, "c_sharp");
        return Assert.Single(results);
    }

    [Fact]
    public void ALocalFunction_IsNotCountedInTheEnclosingMethod()
    {
        var metrics = Single("""
            public class Foo {
                public int Outer() {
                    int Inner(int x) {
                        if (x > 0) { return 1; }
                        return 0;
                    }
                    return Inner(1);
                }
            }
            """);

        Assert.Equal("Outer", metrics.FunctionName);
        Assert.Equal(1, metrics.CyclomaticComplexity);
        Assert.Equal(0, metrics.CognitiveComplexity);
        Assert.Equal(0, metrics.MaxNestingDepth);
        Assert.Equal(0, metrics.ConditionalCount);
    }

    [Fact]
    public void TheElseBranch_AddsOneAndNestsWhatIsInsideIt()
    {
        var metrics = Single("""
            public class Foo {
                public int Bar(int x, int y) {
                    if (x > 0) {
                        return 1;
                    } else {
                        if (y > 0) { return 2; }
                        return 3;
                    }
                }
            }
            """);

        Assert.Equal(3, metrics.CyclomaticComplexity);
        Assert.Equal(5, metrics.CognitiveComplexity);
        Assert.Equal(3, metrics.MaxNestingDepth);
    }

    [Fact]
    public void AChainOfTheSameLogicalOperator_IsCountedOnce()
    {
        var metrics = Single("""
            public class Foo {
                public int Bar(bool a, bool b, bool c) {
                    if (a && b && c) { return 1; }
                    return 0;
                }
            }
            """);

        Assert.Equal(4, metrics.CyclomaticComplexity);
        Assert.Equal(2, metrics.CognitiveComplexity);
        Assert.Equal(3, metrics.ConditionalCount);
    }
}
