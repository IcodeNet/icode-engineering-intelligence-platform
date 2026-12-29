using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The AST totals of the conditional, branching, cyclomatic and cognitive dimensions, and the AST maximum of the nesting dimension, read the
/// functions of source files only: functions in test files (<c>ReviewEffortEstimator.IsTest</c>) are left out, so a pull request that is mostly
/// tests does not score as complex code. A function in a test file that is over its own limits still gets its <c>PrRisk-FunctionComplexity</c> finding.
/// In the cyclomatic total a nested lambda or callback adds only its decisions, not its base of 1.
/// </summary>
public class PrRiskComplexityTotalsTests : IDisposable
{
    private static readonly string[] ComplexityDimensions =
        ["ConditionalLogic", "BranchingLogic", "CyclomaticComplexity", "CognitiveComplexity", "NestingDepth"];

    private const string TestFile = "tests/orders/orderRules.test.ts";
    private const string SourceFile = "src/orders/orderRules.ts";

    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { if (Directory.Exists(p)) Directory.Delete(p, recursive: true); else File.Delete(p); } catch { }
        }
    }

    [Fact]
    public void TestOnlyChange_ScoresLowOnEveryComplexityDimension()
    {
        // Eight small test functions with three ifs and a return each (24 conditionals and 8 branches, which alone would score High or Critical)
        // and one nested four levels deep.
        var root = WriteRepo((TestFile, SmallTestFunctions(8) + NestedTestFunction(4)));

        var (skill, findings) = Run(root, TestFile);

        foreach (var name in ComplexityDimensions)
        {
            var dimension = Dimension(skill, name);
            Assert.Equal(0, dimension.RawScore);
            Assert.Equal(DimensionSeverityLevel.Low, dimension.Level);
            Assert.Contains("in source files (AST, 9 test function(s) left out, scored against ", dimension.Summary);
        }

        Assert.StartsWith("0 conditional(s) in source files", Dimension(skill, "ConditionalLogic").Summary);
        Assert.StartsWith("0 branch(es) in source files", Dimension(skill, "BranchingLogic").Summary);
        Assert.DoesNotContain(findings, f => f.Id == "PrRisk-FunctionComplexity");
    }

    [Fact]
    public void SourcePlusTestsChange_CountsOnlyTheSourceFunctions()
    {
        // The source function has 4 ifs that each return, then a last return: 4 conditionals, 5 branches, cyclomatic 5.
        var root = WriteRepo((SourceFile, SourceFunction(4)), (TestFile, SmallTestFunctions(8)));

        var (skill, _) = Run(root, SourceFile, TestFile);

        var conditional = Dimension(skill, "ConditionalLogic");
        Assert.StartsWith("4 conditional(s) in source files (AST, 8 test function(s) left out, scored against 20).", conditional.Summary);
        Assert.Equal(4.0 / 20, conditional.RawScore, 6);
        Assert.Equal(DimensionSeverityLevel.Low, conditional.Level);

        var branching = Dimension(skill, "BranchingLogic");
        Assert.StartsWith("5 branch(es) in source files", branching.Summary);
        Assert.Equal(5.0 / 10, branching.RawScore, 6);

        var cyclomatic = Dimension(skill, "CyclomaticComplexity");
        Assert.StartsWith("Cyclomatic complexity: PR total 5 in source files", cyclomatic.Summary);
        Assert.Equal(5.0 / 30, cyclomatic.RawScore, 6);

        Assert.StartsWith("Max nesting depth: 1 in source files", Dimension(skill, "NestingDepth").Summary);
    }

    [Fact]
    public void SourceOnlyChange_SaysNoTestFunctionsChanged()
    {
        var root = WriteRepo((SourceFile, SourceFunction(4)));

        var (skill, _) = Run(root, SourceFile);

        Assert.StartsWith("4 conditional(s) in source files (AST, no test functions changed, scored against 20).", Dimension(skill, "ConditionalLogic").Summary);
        foreach (var name in ComplexityDimensions)
        {
            Assert.Contains("(AST, no test functions changed, scored against ", Dimension(skill, name).Summary);
            Assert.DoesNotContain("tests left out", Dimension(skill, name).Summary);
        }
    }

    [Fact]
    public void TestFunctionOverItsLimits_StillGetsItsFunctionFinding_ButAddsNothingToTheTotals()
    {
        // One test function with 20 ifs that each return (20 conditionals, 21 branches, cyclomatic 21), nested 6 levels deep: over every limit.
        var root = WriteRepo((TestFile, SourceFunction(20, "routeEveryOrder") + NestedTestFunction(6)));

        var (skill, findings) = Run(root, TestFile);

        var functionFindings = findings.Where(f => f.Id == "PrRisk-FunctionComplexity").ToList();
        Assert.Equal(2, functionFindings.Count);
        Assert.All(functionFindings, f => Assert.Equal(TestFile, f.File));
        Assert.Contains(functionFindings, f => f.Message.StartsWith("Function `routeEveryOrder` is over its per-function limits: cyclomatic complexity 21 (limit 15)", StringComparison.Ordinal));
        Assert.Contains(functionFindings, f => f.Message.Contains("nesting depth 6 (limit 5)", StringComparison.Ordinal));

        var conditional = Dimension(skill, "ConditionalLogic");
        Assert.Equal(DimensionSeverityLevel.Low, conditional.Level);
        // The summary still names the test function that is over the per-function limit, as the finding does.
        Assert.Contains($"`{TestFile}:routeEveryOrder`", conditional.Summary);
        Assert.Equal(DimensionSeverityLevel.Low, Dimension(skill, "NestingDepth").Level);
    }

    /// <summary>
    /// Thirty trivial nested callbacks (such as <c>x =&gt; x.Id</c>) add nothing to the PR total of the cyclomatic dimension: a nested lambda adds
    /// only its decisions, not its base of 1. The enclosing function keeps its base of 1, so the total is 1. Each callback keeps its own value of 1.
    /// </summary>
    [Theory]
    [InlineData("src/orders/OrderIds.cs")]
    [InlineData("src/orders/orderIds.ts")]
    [InlineData("src/orders/orderIds.js")]
    [InlineData("src/orders/order_ids.py")]
    [InlineData("src/orders/OrderIds.java")]
    public void ThirtyTrivialNestedLambdas_AddNothingToThePrCyclomaticTotal(string path)
    {
        var root = WriteRepo((path, LambdaFunction(path, 30, ternary: false)));

        var (skill, findings) = Run(root, path);

        var cyclomatic = Dimension(skill, "CyclomaticComplexity");
        Assert.StartsWith("Cyclomatic complexity: PR total 1 in source files", cyclomatic.Summary);
        Assert.Equal(1.0 / 30, cyclomatic.RawScore, 6);
        Assert.Equal(DimensionSeverityLevel.Low, cyclomatic.Level);
        Assert.DoesNotContain(findings, f => f.Id == "PrRisk-FunctionComplexity");
    }

    /// <summary>A nested lambda with one ternary adds its one decision to the PR total: 1 for the enclosing function plus 1.</summary>
    [Theory]
    [InlineData("src/orders/OrderIds.cs")]
    [InlineData("src/orders/orderIds.ts")]
    [InlineData("src/orders/orderIds.js")]
    [InlineData("src/orders/order_ids.py")]
    [InlineData("src/orders/OrderIds.java")]
    public void ANestedLambdaWithATernary_AddsOneToThePrCyclomaticTotal(string path)
    {
        var root = WriteRepo((path, LambdaFunction(path, 1, ternary: true)));

        var (skill, _) = Run(root, path);

        Assert.StartsWith("Cyclomatic complexity: PR total 2 in source files", Dimension(skill, "CyclomaticComplexity").Summary);
    }

    /// <summary>Each nested lambda keeps its own cyclomatic value (1 plus its decisions), so the per-function limit reads the same value as before.</summary>
    [Theory]
    [InlineData("src/orders/OrderIds.cs", "c_sharp")]
    [InlineData("src/orders/orderIds.ts", "typescript")]
    [InlineData("src/orders/orderIds.js", "javascript")]
    [InlineData("src/orders/order_ids.py", "python")]
    [InlineData("src/orders/OrderIds.java", "java")]
    public void ANestedLambda_KeepsItsOwnCyclomaticValue(string path, string language)
    {
        using var service = new ReviewHost.Skills.AstMetrics.AstMetricsService();
        var functions = service.ParseFile(path, LambdaFunction(path, 2, ternary: true), language);

        Assert.Equal(3, functions.Count);
        Assert.False(functions[0].IsNestedLambda);
        Assert.Equal((1, 1), (functions[0].CyclomaticComplexity, functions[0].CyclomaticInPrTotal));
        Assert.All(functions.Skip(1), f => Assert.True(f.IsNestedLambda));
        Assert.All(functions.Skip(1), f => Assert.Equal((2, 1), (f.CyclomaticComplexity, f.CyclomaticInPrTotal)));
    }

    /// <summary>
    /// A named nested function (a TypeScript nested function declaration, a C# local function, a Python nested <c>def</c>) keeps its base of 1 in the
    /// PR total, as a top-level function does, and so does a lambda that is not inside another function, such as a module-level arrow function.
    /// </summary>
    [Fact]
    public void NamedNestedFunctionsAndTopLevelLambdas_KeepTheirBaseInThePrTotal()
    {
        const string ts = "src/orders/orderIds.ts";
        const string cs = "src/orders/OrderIds.cs";
        const string py = "src/orders/order_ids.py";
        var root = WriteRepo(
            (ts, "export function outer(): number {\n  function inner(): number { return 1; }\n  return inner();\n}\nexport const topLevel = (x: number) => x + 1;\n"),
            (cs, "public class OrderIds {\n  public int Outer() {\n    int Inner() { return 1; }\n    return Inner();\n  }\n}\n"),
            (py, "def outer():\n    def inner():\n        return 1\n    return inner()\n"));

        var (skill, _) = Run(root, ts, cs, py);

        // TypeScript: outer, inner and topLevel; C#: Outer and Inner; Python: outer and inner. Each adds its base of 1.
        Assert.StartsWith("Cyclomatic complexity: PR total 7 in source files", Dimension(skill, "CyclomaticComplexity").Summary);
    }

    /// <summary>
    /// A named function expression (<c>const f = function inner() {}</c>) has a name of its own, so inside another function it keeps its base of 1
    /// in the PR total, like a nested function declaration, and so does a named generator expression (<c>function* gen() {}</c>). An unnamed one
    /// (<c>function () {}</c>, <c>function* () {}</c>) adds only its decisions, here 0.
    /// </summary>
    [Theory]
    [InlineData("src/orders/orderIds.ts", "function inner() { return 1; }", 2)]
    [InlineData("src/orders/orderIds.js", "function inner() { return 1; }", 2)]
    [InlineData("src/orders/orderIds.ts", "function () { return 1; }", 1)]
    [InlineData("src/orders/orderIds.js", "function () { return 1; }", 1)]
    [InlineData("src/orders/orderIds.ts", "function* gen() { yield 1; }", 2)]
    [InlineData("src/orders/orderIds.js", "function* () { yield 1; }", 1)]
    public void ANestedFunctionExpression_KeepsItsBaseOnlyWhenNamed(string path, string expression, int prTotal)
    {
        var root = WriteRepo((path, $"export function outer() {{\n  const f = {expression};\n  return f();\n}}\n"));

        var (skill, _) = Run(root, path);

        Assert.StartsWith($"Cyclomatic complexity: PR total {prTotal} in source files", Dimension(skill, "CyclomaticComplexity").Summary);
    }

    /// <summary>
    /// A C# property or accessor is not a function, so a lambda in a property initialiser (<c>{ get; } = x =&gt; ...</c>) and one returned from a
    /// <c>get { ... }</c> body are not inside a function: each keeps its base of 1 in the PR total, which is 2 with no other function.
    /// </summary>
    [Fact]
    public void LambdasInACSharpPropertyInitialiserAndGetBody_KeepTheirBaseInThePrTotal()
    {
        const string path = "src/orders/OrderRules.cs";
        var root = WriteRepo((path, "public class OrderRules {\n  public Func<int, bool> IsLarge { get; } = x => x > 10;\n  public Func<int, bool> IsSmall { get { return x => x < 10; } }\n}\n"));

        var (skill, _) = Run(root, path);

        Assert.StartsWith("Cyclomatic complexity: PR total 2 in source files", Dimension(skill, "CyclomaticComplexity").Summary);
    }

    /// <summary>
    /// A nested lambda with cyclomatic 16 (its base of 1 plus 15 ternaries) is over the per-function limit of 15, which reads its own value, so it
    /// gets its <c>PrRisk-FunctionComplexity</c> finding; in the PR total it adds only its 15 decisions, so the total is 16 with the enclosing function.
    /// </summary>
    [Fact]
    public void ANestedLambdaOverTheLimit_GetsItsFindingAndAddsOnlyItsDecisionsToThePrTotal()
    {
        const string path = "src/orders/orderIds.ts";
        var ternaries = string.Join(" + ", Enumerable.Range(1, 15).Select(i => $"(x > {i} ? 1 : 0)"));
        var root = WriteRepo((path, $"export function collect(orders: number[]) {{\n  return orders.map(x => {ternaries});\n}}\n"));

        var (skill, findings) = Run(root, path);

        var finding = Assert.Single(findings, f => f.Id == "PrRisk-FunctionComplexity");
        Assert.Contains("cyclomatic complexity 16 (limit 15)", finding.Message);
        Assert.StartsWith("Cyclomatic complexity: PR total 16 in source files", Dimension(skill, "CyclomaticComplexity").Summary);
    }

    private (PrRiskSkill Skill, IReadOnlyList<Finding> Findings) Run(string root, params string[] changedFiles)
    {
        var policy = Path.Combine(Path.GetTempPath(), $"eip-prrisk-totals-{Guid.NewGuid():N}.yml");
        File.WriteAllText(policy, "prRisk:\n  enabled: true\n  warnIfRiskScoreOver: 100\n");
        _tempPaths.Add(policy);
        var skill = new PrRiskSkill();
        var findings = skill.Evaluate(new ReviewContext { RepoRoot = root, PolicyPath = policy, ChangedFiles = changedFiles });
        return (skill, findings);
    }

    private static DimensionResult Dimension(PrRiskSkill skill, string name) =>
        Assert.Single(skill.LastAggregatedResult!.DimensionResults, d => d.Dimension == name);

    private string WriteRepo(params (string Path, string Code)[] files)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-prrisk-totals-repo-{Guid.NewGuid():N}");
        _tempPaths.Add(root);
        foreach (var (path, code) in files)
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, code);
        }
        return root;
    }

    /// <summary>
    /// One function in the language of <paramref name="path"/> holding <paramref name="lambdas"/> nested callbacks, each a trivial <c>x =&gt; x.Id</c>,
    /// or with <paramref name="ternary"/> a callback with one ternary.
    /// </summary>
    private static string LambdaFunction(string path, int lambdas, bool ternary)
    {
        var shape = LambdaShapes.GetValueOrDefault(Path.GetExtension(path), ScriptLambdaShape);
        return shape.Header + string.Concat(Enumerable.Range(1, lambdas).Select(i => shape.Line(i, ternary))) + shape.Footer;
    }

    /// <summary>
    /// How <see cref="LambdaFunction"/> writes its function in each language, by file extension: the text before the callbacks, one line per
    /// callback (given its number and whether it holds a ternary), and the text after them.
    /// </summary>
    private sealed record LambdaShape(string Header, Func<int, bool, string> Line, string Footer);

    /// <summary>The TypeScript and JavaScript shape, used for any extension not in <see cref="LambdaShapes"/>.</summary>
    private static readonly LambdaShape ScriptLambdaShape = new(
        "export function collect(orders) {\n",
        (i, ternary) => ternary ? $"  orders.map(x => x.id > {i} ? x.id : 0);\n" : "  orders.map(x => x.id);\n",
        "}\n");

    private static readonly Dictionary<string, LambdaShape> LambdaShapes = new(StringComparer.Ordinal)
    {
        [".cs"] = new(
            "public class OrderIds {\n  public void Collect(List<Order> orders) {\n",
            (i, ternary) => ternary ? $"    var ids{i} = orders.Select(x => x.Id > {i} ? x.Id : 0);\n" : $"    var ids{i} = orders.Select(x => x.Id);\n",
            "  }\n}\n"),
        [".java"] = new(
            "public class OrderIds {\n  public void collect(List<Order> orders) {\n",
            (i, ternary) => ternary ? $"    var ids{i} = orders.stream().map(x -> x.id > {i} ? x.id : 0);\n" : $"    var ids{i} = orders.stream().map(x -> x.id);\n",
            "  }\n}\n"),
        [".py"] = new(
            "def collect(orders):\n",
            (i, ternary) => ternary ? $"    ids{i} = map(lambda x: x.id if x.id > {i} else 0, orders)\n" : $"    ids{i} = map(lambda x: x.id, orders)\n",
            "    return None\n"),
    };

    /// <summary>A function with <paramref name="ifs"/> flat ifs that each return, then a last return.</summary>
    private static string SourceFunction(int ifs, string name = "classifyOrder")
    {
        var code = new StringBuilder($"export function {name}(orderValue: number): string {{\n");
        for (var i = 1; i <= ifs; i++)
            code.Append($"  if (orderValue < {i}) {{ return \"class-{i}\"; }}\n");
        return code.Append("  return \"class-last\";\n}\n").ToString();
    }

    /// <summary><paramref name="count"/> small test functions, each with three flat ifs and one return: well within every per-function limit.</summary>
    private static string SmallTestFunctions(int count)
    {
        var code = new StringBuilder();
        for (var n = 1; n <= count; n++)
        {
            code.Append($"function checksBand{n}(orderValue: number): boolean {{\n");
            for (var i = 1; i <= 3; i++)
                code.Append($"  if (orderValue === {i}) {{ console.log(\"band-{i}\"); }}\n");
            code.Append("  return orderValue > 0;\n}\n");
        }
        return code.ToString();
    }

    /// <summary>A test function whose ifs are nested <paramref name="depth"/> levels deep.</summary>
    private static string NestedTestFunction(int depth)
    {
        var code = new StringBuilder("function checksNestedBands(orderValue: number): void {\n");
        for (var i = 1; i <= depth; i++)
            code.Append(new string(' ', 2 * i)).Append($"if (orderValue > {i}) {{\n");
        code.Append(new string(' ', 2 * depth + 2)).Append("console.log(\"deep\");\n");
        for (var i = depth; i >= 1; i--)
            code.Append(new string(' ', 2 * i)).Append("}\n");
        return code.Append("}\n").ToString();
    }
}
