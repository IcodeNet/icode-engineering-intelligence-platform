using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

public class AstFindingBuilderTests
{
    private static FunctionMetrics Fn(string name, int cyclomatic, int line = 1, string file = "src/orders/rules.ts") => new()
    {
        File = file,
        FunctionName = name,
        StartLine = line,
        EndLine = line + 10,
        CyclomaticComplexity = cyclomatic
    };

    private static FunctionMetrics Multi(string name, int cyclomatic = 0, int cognitive = 0, int conditional = 0, int branching = 0, int nesting = 0, int line = 1, string file = "src/orders/rules.ts") => new()
    {
        File = file,
        FunctionName = name,
        StartLine = line,
        EndLine = line + 10,
        CyclomaticComplexity = cyclomatic,
        CognitiveComplexity = cognitive,
        ConditionalCount = conditional,
        BranchingCount = branching,
        MaxNestingDepth = nesting
    };

    private static readonly Func<string, bool> AllEnabled = _ => true;

    private static Func<FunctionMetrics, int> Cyclomatic => f => f.CyclomaticComplexity;

    [Fact]
    public void Offenders_AreOnlyTheFunctionsAboveTheLimit()
    {
        var metrics = new[] { Fn("low", 3), Fn("atLimit", 15), Fn("over", 16), Fn("wayOver", 40) };

        var offenders = AstFindingBuilder.Offenders(metrics, Cyclomatic, 15);

        Assert.Equal(new[] { "wayOver", "over" }, offenders.Select(f => f.FunctionName).ToArray());
    }

    [Fact]
    public void Offenders_WhenNoFunctionIsOverTheLimit_IsEmptyEvenIfThePrTotalIsHigh()
    {
        var metrics = Enumerable.Range(0, 10).Select(i => Fn($"f{i}", 14, line: i * 20 + 1)).ToArray();

        Assert.Equal(140, metrics.Sum(f => f.CyclomaticComplexity));
        Assert.Empty(AstFindingBuilder.Offenders(metrics, Cyclomatic, 15));
        Assert.Empty(AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), AllEnabled));
    }

    [Fact]
    public void Offenders_OrderEqualValuesByFileLineAndName_WhateverTheInputOrder()
    {
        var a = Fn("b", 20, line: 5, file: "src/a.ts");
        var b = Fn("a", 20, line: 9, file: "src/a.ts");
        var c = Fn("z", 20, line: 1, file: "src/b.ts");
        var d = Fn("big", 30, line: 99, file: "src/z.ts");

        var forward = AstFindingBuilder.Offenders(new[] { a, b, c, d }, Cyclomatic, 15).Select(f => f.FunctionName).ToArray();
        var backward = AstFindingBuilder.Offenders(new[] { d, c, b, a }, Cyclomatic, 15).Select(f => f.FunctionName).ToArray();

        Assert.Equal(new[] { "big", "b", "a", "z" }, forward);
        Assert.Equal(forward, backward);
    }

    [Fact]
    public void BuildSummary_ListsTheOffendersAndSaysHowManyMoreAreNotListed()
    {
        var metrics = Enumerable.Range(1, 8).Select(i => Fn($"f{i}", 15 + i, line: i * 20)).ToArray();
        var offenders = AstFindingBuilder.Offenders(metrics, Cyclomatic, 15);

        var summary = AstFindingBuilder.BuildSummary("Cyclomatic complexity: PR total 200.", offenders, Cyclomatic, 15);

        Assert.StartsWith("Cyclomatic complexity: PR total 200. Over the limit of 15 per function: ", summary);
        Assert.Contains("`src/orders/rules.ts:f8` (line 160, 23)", summary);
        Assert.Contains("3 more function(s) over the limit are not listed.", summary);
        Assert.DoesNotContain("f3`", summary);
    }

    [Fact]
    public void BuildSummary_WithFiveOrFewerOffenders_HasNoMoreNote()
    {
        var offenders = AstFindingBuilder.Offenders(new[] { Fn("a", 20), Fn("b", 30) }, Cyclomatic, 15);

        var summary = AstFindingBuilder.BuildSummary("PR total 50.", offenders, Cyclomatic, 15);

        Assert.DoesNotContain("more function(s)", summary);
        Assert.Contains("`src/orders/rules.ts:b` (line 1, 30)", summary);
    }

    [Fact]
    public void BuildSummary_WithNoOffenders_SaysSo()
    {
        var summary = AstFindingBuilder.BuildSummary("Cyclomatic complexity: PR total 140.", Array.Empty<FunctionMetrics>(), Cyclomatic, 15);

        Assert.Equal("Cyclomatic complexity: PR total 140. No function is over the limit of 15 per function.", summary);
    }

    [Fact]
    public void BuildFunctionFindings_OneFindingForAFunctionOverSeveralLimits_ListingEveryMetric()
    {
        var metrics = new[] { Multi("classifyOrder", cyclomatic: 21, cognitive: 20, conditional: 20, branching: 21, nesting: 1, line: 13) };

        var finding = Assert.Single(AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), AllEnabled));

        Assert.Equal("PrRisk-FunctionComplexity", finding.Id);
        Assert.Equal("PrRisk", finding.Rule);
        Assert.Equal(Severity.Minor, finding.Severity);
        Assert.Equal("src/orders/rules.ts", finding.File);
        Assert.Equal(13, finding.Line);
        Assert.Equal(
            "Function `classifyOrder` is over its per-function limits: cyclomatic complexity 21 (limit 15); cognitive complexity 20 (limit 15); 20 conditional(s) (limit 15); 21 branch(es) (limit 15).",
            finding.Message);
    }

    [Fact]
    public void BuildFunctionFindings_ListsOnlyTheMetricsThatAreOverTheirLimit()
    {
        var metrics = new[] { Multi("route", cyclomatic: 21, cognitive: 15, conditional: 3, branching: 2, nesting: 6) };

        var finding = Assert.Single(AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), AllEnabled));

        Assert.Equal("Function `route` is over its per-function limits: cyclomatic complexity 21 (limit 15); nesting depth 6 (limit 5).", finding.Message);
    }

    [Fact]
    public void BuildFunctionFindings_UsesTheConfiguredLimits()
    {
        var metrics = new[] { Multi("route", cyclomatic: 12, cognitive: 12) };
        var config = new PrRiskConfig { WarnIfFunctionCyclomaticOver = 10, WarnIfFunctionCognitiveOver = 20 };

        var finding = Assert.Single(AstFindingBuilder.BuildFunctionFindings(metrics, config, AllEnabled));

        Assert.Equal("Function `route` is over its per-function limits: cyclomatic complexity 12 (limit 10).", finding.Message);
    }

    [Fact]
    public void BuildFunctionFindings_AFunctionAtItsLimitsHasNoFinding_WhateverThePrTotal()
    {
        var metrics = Enumerable.Range(0, 10).Select(i => Multi($"f{i}", cyclomatic: 15, cognitive: 15, conditional: 15, branching: 15, nesting: 5, line: i * 20 + 1)).ToArray();

        Assert.Empty(AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), AllEnabled));
    }

    [Fact]
    public void BuildFunctionFindings_IgnoresADimensionWhoseAnalyzerIsSwitchedOff()
    {
        var metrics = new[] { Multi("route", cyclomatic: 21, cognitive: 20, nesting: 7), Multi("onlyCognitive", cognitive: 30, line: 50) };

        var findings = AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), name => name != "CognitiveComplexity" && name != "NestingDepth");

        var finding = Assert.Single(findings);
        Assert.Equal("Function `route` is over its per-function limits: cyclomatic complexity 21 (limit 15).", finding.Message);
    }

    [Fact]
    public void BuildFunctionFindings_AreCappedAtFiveFunctionsOverall_MostOverTheirLimitsFirst()
    {
        // f1..f7 are over the cyclomatic limit by 1..7; "wide" is over four limits by 1 each (excess 4), so it ties with f4 and comes after it (same file, later line).
        var metrics = Enumerable.Range(1, 7).Select(i => Multi($"f{i}", cyclomatic: 15 + i, line: i * 20))
            .Append(Multi("wide", cyclomatic: 16, cognitive: 16, conditional: 16, branching: 16, line: 500))
            .ToArray();

        var findings = AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), AllEnabled);

        Assert.Equal(5, findings.Count);
        Assert.Equal(new[] { "f7", "f6", "f5", "f4", "wide" }, findings.Select(f => f.Message.Split('`')[1]).ToArray());
    }

    [Fact]
    public void BuildFunctionFindings_MoreThanFiveFunctionsOverTheirLimits_IsRecordedAsACap()
    {
        var metrics = Enumerable.Range(1, 7).Select(i => Multi($"f{i}", cyclomatic: 15 + i, line: i * 20)).ToArray();
        var limits = new AnalysisLimits();

        var findings = AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), AllEnabled, limits);

        Assert.Equal(5, findings.Count);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal("PrRisk.FunctionComplexity", limit.Area);
        Assert.Equal("cap", limit.Kind);
        Assert.Equal(2, limit.Count);
        Assert.Contains("7 functions are over their per-function limits", limit.Detail);
    }

    [Fact]
    public void BuildFunctionFindings_FiveFunctionsOrFewer_RecordNoLimit()
    {
        var metrics = Enumerable.Range(1, 5).Select(i => Multi($"f{i}", cyclomatic: 15 + i, line: i * 20)).ToArray();
        var limits = new AnalysisLimits();

        Assert.Equal(5, AstFindingBuilder.BuildFunctionFindings(metrics, new PrRiskConfig(), AllEnabled, limits).Count);

        Assert.True(limits.IsEmpty);
    }

    [Fact]
    public void BuildFunctionFindings_OrderEqualExcessByFileLineAndName_WhateverTheInputOrder()
    {
        var a = Multi("b", cyclomatic: 20, line: 5, file: "src/a.ts");
        var b = Multi("a", cyclomatic: 20, line: 9, file: "src/a.ts");
        var c = Multi("z", cyclomatic: 20, line: 1, file: "src/b.ts");

        var forward = AstFindingBuilder.BuildFunctionFindings(new[] { a, b, c }, new PrRiskConfig(), AllEnabled).Select(f => f.Message.Split('`')[1]).ToArray();
        var backward = AstFindingBuilder.BuildFunctionFindings(new[] { c, b, a }, new PrRiskConfig(), AllEnabled).Select(f => f.Message.Split('`')[1]).ToArray();

        Assert.Equal(new[] { "b", "a", "z" }, forward);
        Assert.Equal(forward, backward);
    }
}
