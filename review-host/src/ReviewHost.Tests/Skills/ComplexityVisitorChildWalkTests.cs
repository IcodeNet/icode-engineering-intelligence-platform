using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// Pins how <see cref="ComplexityVisitor"/> walks the children of a node: nested functions are skipped (they get metrics of their own),
/// only the third named child of an <c>if_statement</c> is treated as its else branch, and each child knows its parent,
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
    public void ALocalFunction_IsNotCountedInTheEnclosingMethod_AndGetsItsOwnMetrics()
    {
        var results = _service.ParseFile("src/Foo.cs", """
            public class Foo {
                public int Outer() {
                    int Inner(int x) {
                        if (x > 0) { return 1; }
                        return 0;
                    }
                    return Inner(1);
                }
            }
            """, "c_sharp");

        Assert.Equal(new[] { "Outer", "Inner" }, results.Select(f => f.FunctionName));
        var metrics = results[0];
        Assert.Equal(1, metrics.CyclomaticComplexity);
        Assert.Equal(0, metrics.CognitiveComplexity);
        Assert.Equal(0, metrics.MaxNestingDepth);
        Assert.Equal(0, metrics.ConditionalCount);
        Assert.Equal((2, 1, 1), (results[1].CyclomaticComplexity, results[1].CognitiveComplexity, results[1].ConditionalCount));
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

    [Fact]
    public void InAPythonIfWithElifAndElse_OnlyTheThirdChildCountsAsTheElseBranch()
    {
        // A Python if_statement with elif and else has four named children: condition, body, elif_clause, else_clause.
        var code = """
            def bar(x):
                if x > 0:
                    return 1
                elif x < 0:
                    return 2
                else:
                    return 3
            """;
        var metrics = Assert.Single(_service.ParseFile("src/foo.py", code, "python"));

        Assert.Equal("bar", metrics.FunctionName);
        // if +1; elif_clause (third child, so the else branch) +1 for nesting, +1 for its depth and +1 as the else
        // branch; else_clause +1 as a flat else. Counting the fourth child as an else branch too would add 1 more.
        Assert.Equal(5, metrics.CognitiveComplexity);
        Assert.Equal(2, metrics.MaxNestingDepth);
    }
}
