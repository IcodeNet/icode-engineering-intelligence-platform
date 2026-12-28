using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// Pins how nested functions get complexity metrics: a function inside another function (a C# local function, a lambda, a JavaScript or
/// TypeScript arrow function or callback, a Python nested <c>def</c> or <c>lambda</c>) gets its own <see cref="FunctionMetrics"/>, named by the
/// variable, property or assignment target it is assigned to, or <c>&lt;anonymous&gt;@L&lt;line&gt;:C&lt;column&gt;</c> when it has no name. Its decisions count only in its own
/// metrics, never in the enclosing function's, so each decision counts once.
/// </summary>
public class NestedFunctionMetricsTests : IDisposable
{
    private readonly AstMetricsService _service = new();

    public void Dispose() => _service.Dispose();

    private IReadOnlyList<FunctionMetrics> Parse(string path, string language, string code) => _service.ParseFile(path, code, language);

    private static FunctionMetrics Named(IReadOnlyList<FunctionMetrics> results, string name) =>
        Assert.Single(results, f => f.FunctionName == name);

    [Fact]
    public void CSharp_ALocalFunctionAndLambdas_GetTheirOwnMetrics_AndAreNotCountedInTheMethod()
    {
        var results = Parse("src/Orders.cs", "c_sharp", """
            public class Orders {
                public int Total(List<int> items) {
                    int Clamp(int x) {
                        if (x > 100) { return 100; }
                        return x;
                    }
                    Func<int, bool> isLarge = x => { if (x > 10) { return true; } return false; };
                    var labels = items.Select(i => i > 0 ? "plus" : "minus");
                    return Clamp(items.Count);
                }
            }
            """);

        Assert.Equal(new[] { "Total", "Clamp", "isLarge", "<anonymous>@L8:C35" }, results.Select(f => f.FunctionName));
        var total = Named(results, "Total");
        Assert.Equal((1, 0, 0, 0), (total.CyclomaticComplexity, total.CognitiveComplexity, total.MaxNestingDepth, total.ConditionalCount));
        var clamp = Named(results, "Clamp");
        Assert.Equal((2, 1, 1, 1, 2), (clamp.CyclomaticComplexity, clamp.CognitiveComplexity, clamp.MaxNestingDepth, clamp.ConditionalCount, clamp.BranchingCount));
        Assert.Equal((3, 6), (clamp.StartLine, clamp.EndLine));
        var isLarge = Named(results, "isLarge");
        Assert.Equal((2, 1, 1), (isLarge.CyclomaticComplexity, isLarge.CognitiveComplexity, isLarge.MaxNestingDepth));
        var callback = Named(results, "<anonymous>@L8:C35");
        Assert.Equal((2, 1, 1), (callback.CyclomaticComplexity, callback.CognitiveComplexity, callback.ConditionalCount));
    }

    [Fact]
    public void Java_LambdasGetTheirOwnMetrics_AndAreNotCountedInTheMethod()
    {
        var results = Parse("src/Orders.java", "java", """
            class Orders {
                int total(List<Integer> items) {
                    Function<Integer, Integer> clamp = x -> {
                        if (x > 100) { return 100; }
                        return x;
                    };
                    items.forEach(i -> {
                        if (i < 0) { throw new IllegalArgumentException(); }
                    });
                    return clamp.apply(items.size());
                }
            }
            """);

        Assert.Equal(new[] { "total", "clamp", "<anonymous>@L7:C23" }, results.Select(f => f.FunctionName));
        var total = Named(results, "total");
        Assert.Equal((1, 0, 0, 1), (total.CyclomaticComplexity, total.CognitiveComplexity, total.MaxNestingDepth, total.BranchingCount));
        var clamp = Named(results, "clamp");
        Assert.Equal((2, 1, 1, 2), (clamp.CyclomaticComplexity, clamp.CognitiveComplexity, clamp.MaxNestingDepth, clamp.BranchingCount));
        var callback = Named(results, "<anonymous>@L7:C23");
        Assert.Equal((2, 1, 1, 1), (callback.CyclomaticComplexity, callback.CognitiveComplexity, callback.ConditionalCount, callback.BranchingCount));
    }

    [Fact]
    public void JavaScript_AnEventHandlerAndACallbackInsideAComponent_GetTheirOwnMetrics()
    {
        var results = Parse("src/cart.js", "javascript", """
            function Cart(props) {
              const onRemove = (item) => {
                if (item.locked) { return; }
                props.remove(item);
              };
              return props.items.map(function (item) {
                return item.count > 1 && item.visible ? item.name : null;
              });
            }
            """);

        Assert.Equal(new[] { "Cart", "onRemove", "<anonymous>@L6:C26" }, results.Select(f => f.FunctionName));
        var cart = Named(results, "Cart");
        Assert.Equal((1, 0, 0, 1), (cart.CyclomaticComplexity, cart.CognitiveComplexity, cart.ConditionalCount, cart.BranchingCount));
        var onRemove = Named(results, "onRemove");
        Assert.Equal((2, 1, 1, 1), (onRemove.CyclomaticComplexity, onRemove.CognitiveComplexity, onRemove.MaxNestingDepth, onRemove.BranchingCount));
        // The ternary (+1) and the && (+1) are the callback's own: cyclomatic 3, cognitive 2, two conditionals.
        var callback = Named(results, "<anonymous>@L6:C26");
        Assert.Equal((3, 2, 2), (callback.CyclomaticComplexity, callback.CognitiveComplexity, callback.ConditionalCount));
    }

    [Fact]
    public void TypeScript_AnArrowCallbackPassedToMap_GetsItsOwnMetrics_AndAFunctionTwoLevelsDownToo()
    {
        var results = Parse("src/prices.ts", "typescript", """
            export function prices(rows: Row[]): number[] {
              return rows.map((row) => {
                const round = (n: number) => (n < 0 ? 0 : Math.round(n));
                if (row.free) {
                  return 0;
                }
                return round(row.price);
              });
            }
            """);

        Assert.Equal(new[] { "prices", "<anonymous>@L2:C19", "round" }, results.Select(f => f.FunctionName));
        var prices = Named(results, "prices");
        Assert.Equal((1, 0, 0), (prices.CyclomaticComplexity, prices.CognitiveComplexity, prices.MaxNestingDepth));
        var callback = Named(results, "<anonymous>@L2:C19");
        Assert.Equal((2, 1, 1, 2), (callback.CyclomaticComplexity, callback.CognitiveComplexity, callback.MaxNestingDepth, callback.BranchingCount));
        Assert.Equal((2, 8), (callback.StartLine, callback.EndLine));
        var round = Named(results, "round");
        Assert.Equal((2, 1, 1), (round.CyclomaticComplexity, round.CognitiveComplexity, round.MaxNestingDepth));
    }

    [Fact]
    public void Python_ANestedDefAndALambda_GetTheirOwnMetrics_AndAreNotCountedInTheOuterFunction()
    {
        var results = Parse("src/orders.py", "python", """
            def total(order):
                def line_total(line):
                    if line.free:
                        return 0
                    return line.price
                label = lambda n: "many" if n > 1 else "one"
                return sum(line_total(line) for line in order)
            """);

        Assert.Equal(new[] { "total", "line_total", "label" }, results.Select(f => f.FunctionName));
        var total = Named(results, "total");
        Assert.Equal((1, 0, 0, 1), (total.CyclomaticComplexity, total.CognitiveComplexity, total.ConditionalCount, total.BranchingCount));
        var lineTotal = Named(results, "line_total");
        Assert.Equal((2, 1, 1, 2), (lineTotal.CyclomaticComplexity, lineTotal.CognitiveComplexity, lineTotal.MaxNestingDepth, lineTotal.BranchingCount));
        var label = Named(results, "label");
        Assert.Equal((2, 1, 1), (label.CyclomaticComplexity, label.CognitiveComplexity, label.ConditionalCount));
    }

    [Fact]
    public void TwoCallbacksOnOneLine_GetDistinctNames_ByTheirColumn()
    {
        // Both callbacks start on line 2, so the line alone would give them one name, one finding message and one fingerprint.
        var results = Parse("src/pick.ts", "typescript", """
            export function pick(xs: number[]): number[] {
              return xs.map((x) => (x > 0 ? x : 0)).filter((y) => (y > 1 ? true : false));
            }
            """);

        Assert.Equal(new[] { "pick", "<anonymous>@L2:C17", "<anonymous>@L2:C48" }, results.Select(f => f.FunctionName));
        Assert.All(results.Skip(1), f => Assert.Equal((2, 1), (f.CyclomaticComplexity, f.CognitiveComplexity)));
    }

    [Fact]
    public void AFunctionAssignedToAMemberAccess_IsNamedByTheWholeLeftHandSide()
    {
        var csharp = Parse("src/Form.cs", "c_sharp", """
            public class Form {
                public void Wire(Button button) {
                    button.Click += (s, e) => { if (s == null) { return; } };
                }
            }
            """);
        var javascript = Parse("src/obj.js", "javascript", """
            function wire(obj) {
              obj.x = () => 1;
            }
            """);

        Assert.Equal(new[] { "Wire", "button.Click" }, csharp.Select(f => f.FunctionName));
        Assert.Equal(new[] { "wire", "obj.x" }, javascript.Select(f => f.FunctionName));
    }

    [Fact]
    public void ACallbackAfterNonAsciiText_IsNamedByItsColumnInCharacters()
    {
        // "é" is two bytes in UTF-8 but one character, as an editor counts it.
        var results = Parse("src/greet.ts", "typescript", """
            export function greet(xs: string[]): string[] {
              const s = "é"; return xs.map((x) => x + s);
            }
            """);

        Assert.Equal(new[] { "greet", "<anonymous>@L2:C32" }, results.Select(f => f.FunctionName));
    }

    [Fact]
    public void ANestedFunctionOverItsLimit_IsReportedOnItsOwn_WhileTheEnclosingFunctionStaysWithinItsLimits()
    {
        var conditions = string.Join(" && ", Enumerable.Range(1, 16).Select(i => $"x > {i} || x < -{i}"));
        var results = Parse("src/filter.ts", "typescript", $$"""
            export function filter(xs: number[]): number[] {
              return xs.filter((x) => {{conditions}});
            }
            """);

        var outer = Named(results, "filter");
        Assert.Equal(1, outer.CyclomaticComplexity);
        var callback = Named(results, "<anonymous>@L2:C20");
        Assert.True(callback.CyclomaticComplexity > 15, $"cyclomatic {callback.CyclomaticComplexity}");
    }
}
