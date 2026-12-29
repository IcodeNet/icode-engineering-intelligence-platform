using ReviewHost.Contracts;
using ReviewHost.Core;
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
    public void CSharp_ALambdaInAPropertyInitialiser_IsNamedByTheProperty()
    {
        // An auto-property with an initialiser (a value given after the accessors, "{ get; } = ...") names its lambda, like a variable or a field.
        // An expression-bodied property ("=> ...") returns a new lambda on each read, so that lambda is not the property's value and keeps its position name.
        var results = Parse("src/Rules.cs", "c_sharp", """
            public class Rules {
                public Func<int, bool> IsLarge { get; } = x => x > 10;
                private Func<int, int> clamp = x => x > 100 ? 100 : x;
                public Func<int, bool> IsSmall => x => x < 0;
            }
            """);

        Assert.Equal(new[] { "IsLarge", "clamp", "<anonymous>@L4:C39" }, results.Select(f => f.FunctionName));
        var isLarge = Named(results, "IsLarge");
        Assert.Equal((1, 0, 0, 2, 2), (isLarge.CyclomaticComplexity, isLarge.CognitiveComplexity, isLarge.MaxNestingDepth, isLarge.StartLine, isLarge.EndLine));
        Assert.Equal(2, Named(results, "clamp").CyclomaticComplexity);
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
    public void ACallbackAfterNonAsciiText_IsNamedByItsColumnInUtf16CodeUnits()
    {
        // The column counts UTF-16 code units, as .NET and VS Code do: "é" is two bytes in UTF-8 but one code unit, and an emoji outside the
        // Basic Multilingual Plane, such as "😀", is two code units.
        var accent = Parse("src/greet.ts", "typescript", """
            export function greet(xs: string[]): string[] {
              const s = "é"; return xs.map((x) => x + s);
            }
            """);
        var emoji = Parse("src/greet.ts", "typescript", """
            export function greet(xs: string[]): string[] {
              const s = "😀"; return xs.map((x) => x + s);
            }
            """);

        Assert.Equal(new[] { "greet", "<anonymous>@L2:C32" }, accent.Select(f => f.FunctionName));
        Assert.Equal(new[] { "greet", "<anonymous>@L2:C33" }, emoji.Select(f => f.FunctionName));
    }

    /// <summary>The <c>PrRisk-FunctionComplexity</c> findings of <paramref name="code"/>, with their v2 fingerprints, as a run gives them.</summary>
    private List<Finding> OverLimitFindings(string path, string language, string code)
    {
        var findings = AstFindingBuilder.BuildFunctionFindings(Parse(path, language, code), new PrRiskConfig(), _ => true);
        return FingerprintHelper.PopulateFingerprintsV2(findings).ToList();
    }

    private static string Conditions(string name) =>
        string.Join(" && ", Enumerable.Range(1, 16).Select(i => $"{name} > {i} || {name} < -{i}"));

    [Fact]
    public void AnUnnamedCallbackMovedDownOneLine_KeepsItsFingerprintV2()
    {
        // A dismissal is matched by the v2 fingerprint, which has no line number; the position in "<anonymous>@L<line>:C<column>" must not
        // bring one back, or moving the callback would undo the dismissal.
        var before = OverLimitFindings("src/filter.ts", "typescript", $$"""
            export function filter(xs: number[]): number[] {
              return xs.filter((x) => {{Conditions("x")}});
            }
            """);
        var after = OverLimitFindings("src/filter.ts", "typescript", $$"""
            export function filter(xs: number[]): number[] {
              const ys = xs;
                return ys.filter((x) => {{Conditions("x")}});
            }
            """);

        var moved = (Assert.Single(before), Assert.Single(after));
        Assert.Contains("`<anonymous>@L2:C20`", moved.Item1.Message);
        Assert.Contains("`<anonymous>@L3:C22`", moved.Item2.Message);
        Assert.Equal(moved.Item1.FingerprintV2, moved.Item2.FingerprintV2);
    }

    [Fact]
    public void TwoUnnamedCallbacksOnOneLine_KeepDistinctFingerprintV2Values()
    {
        // The normalised text of the two findings is the same, so the occurrence index (their order by line, then by column, left to right) keeps them apart.
        var findings = OverLimitFindings("src/pick.ts", "typescript", $$"""
            export function pick(xs: number[]): number[] {
              return xs.map((x) => ({{Conditions("x")}}) ? x : 0).filter((y) => {{Conditions("y")}});
            }
            """);

        Assert.Equal(2, findings.Count);
        Assert.NotEqual(findings[0].Message, findings[1].Message);
        Assert.Equal(FingerprintHelper.NormaliseText(findings[0]), FingerprintHelper.NormaliseText(findings[1]));
        Assert.NotEqual(findings[0].FingerprintV2, findings[1].FingerprintV2);
    }

    /// <summary><paramref name="count"/> pairs of conditions on <paramref name="name"/>, joined by <c>&amp;&amp;</c>; each pair adds to the callback's complexity.</summary>
    private static string Conditions(string name, int count) =>
        string.Join(" && ", Enumerable.Range(1, count).Select(i => $"{name} > {i} || {name} < -{i}"));

    /// <summary>A function whose one line holds two chained unnamed callbacks, the line indented by <paramref name="indent"/> spaces.</summary>
    private static string TwoChainedCallbacks(int indent, int leftCount, int rightCount) =>
        "export function keep(xs: number[]): number[] {\n"
        + new string(' ', indent) + $"return xs.filter((x) => {Conditions("x", leftCount)}).filter((y) => {Conditions("y", rightCount)});\n"
        + "}\n";

    /// <summary>The v2 fingerprints of the findings, left callback first (ordered by the column in the name <c>&lt;anonymous&gt;@L2:C&lt;column&gt;</c>).</summary>
    private static List<string?> FingerprintsLeftToRight(List<Finding> findings) =>
        findings
            .OrderBy(f => int.Parse(System.Text.RegularExpressions.Regex.Match(f.Message, @"@L\d+:C(\d+)").Groups[1].Value))
            .Select(f => f.FingerprintV2)
            .ToList();

    [Fact]
    public void TwoUnnamedCallbacksOnOneLine_KeepTheirFingerprintV2_WhenTheLineIsReindented()
    {
        // With 2 spaces the callbacks are C20 and C350; with 80 spaces they are C98 and C428. Compared as text, C20 comes before C350 but C428
        // comes before C98, so an order that falls back to the name would swap the occurrence index and so the fingerprints of the two callbacks.
        var narrow = OverLimitFindings("src/keep.ts", "typescript", TwoChainedCallbacks(2, 16, 16));
        var wide = OverLimitFindings("src/keep.ts", "typescript", TwoChainedCallbacks(80, 16, 16));

        Assert.Equal(2, narrow.Count);
        Assert.Contains(narrow, f => f.Message.Contains("`<anonymous>@L2:C20`"));
        Assert.Contains(wide, f => f.Message.Contains("`<anonymous>@L2:C428`"));
        Assert.Equal(FingerprintsLeftToRight(narrow), FingerprintsLeftToRight(wide));
        Assert.Equal(2, FingerprintsLeftToRight(narrow).Distinct().Count());
    }

    [Fact]
    public void TwoUnnamedCallbacksOnOneLine_KeepTheirFingerprintV2_WhenTheirExcessOrderFlips()
    {
        // The findings are listed most over their limits first. The left callback is the most over before and, simplified, the least over after;
        // both stay over their limits, and each must keep its fingerprint.
        var before = OverLimitFindings("src/keep.ts", "typescript", TwoChainedCallbacks(2, 20, 18));
        var after = OverLimitFindings("src/keep.ts", "typescript", TwoChainedCallbacks(2, 16, 18));

        Assert.Equal(2, before.Count);
        Assert.Contains("`<anonymous>@L2:C20`", before[0].Message);
        Assert.Contains("`<anonymous>@L2:C20`", after[1].Message);
        Assert.Equal(FingerprintsLeftToRight(before), FingerprintsLeftToRight(after));
    }

    [Fact]
    public void ANestedFunctionOverItsLimit_IsReportedOnItsOwn_WhileTheEnclosingFunctionStaysWithinItsLimits()
    {
        var code = $$"""
            export function filter(xs: number[]): number[] {
              return xs.filter((x) => {{Conditions("x")}});
            }
            """;
        var results = Parse("src/filter.ts", "typescript", code);

        var outer = Named(results, "filter");
        Assert.Equal(1, outer.CyclomaticComplexity);
        var callback = Named(results, "<anonymous>@L2:C20");
        Assert.True(callback.CyclomaticComplexity > 15, $"cyclomatic {callback.CyclomaticComplexity}");
        var finding = Assert.Single(OverLimitFindings("src/filter.ts", "typescript", code));
        Assert.Contains("`<anonymous>@L2:C20`", finding.Message);
        Assert.DoesNotContain("`filter`", finding.Message);
    }

    /// <summary>
    /// A named function expression inside another function has a name of its own, so it is named by it and is not a nested lambda; an unnamed one
    /// is named by the variable it is assigned to and is a nested lambda.
    /// </summary>
    [Theory]
    [InlineData("src/orders.ts", "typescript")]
    [InlineData("src/orders.js", "javascript")]
    public void ANamedFunctionExpression_IsNotANestedLambda(string path, string language)
    {
        var results = Parse(path, language, """
            function outer() {
              const named = function inner() { return 1; };
              const unnamed = function () { return 2; };
              return named() + unnamed();
            }
            """);

        Assert.Equal(new[] { "outer", "inner", "unnamed" }, results.Select(f => f.FunctionName));
        Assert.Equal((false, 1), (Named(results, "inner").IsNestedLambda, Named(results, "inner").CyclomaticInPrTotal));
        Assert.Equal((true, 0), (Named(results, "unnamed").IsNestedLambda, Named(results, "unnamed").CyclomaticInPrTotal));
    }
}
