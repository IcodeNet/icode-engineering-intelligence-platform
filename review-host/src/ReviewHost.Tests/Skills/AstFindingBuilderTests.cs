using ReviewHost.Contracts;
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
        Assert.Empty(AstFindingBuilder.BuildFindings("PrRisk-CyclomaticComplexity", Array.Empty<FunctionMetrics>(), Cyclomatic, 15, "cyclomatic complexity {0}"));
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
    public void BuildFindings_OneFindingPerOffendingFunction_AtItsFileAndLine()
    {
        var offenders = new[] { Fn("route", 21, line: 12, file: "src/orders/router.ts"), Fn("price", 18, line: 40) };

        var findings = AstFindingBuilder.BuildFindings("PrRisk-CyclomaticComplexity", offenders, Cyclomatic, 15, "cyclomatic complexity {0}");

        Assert.Equal(2, findings.Count);
        Assert.All(findings, f =>
        {
            Assert.Equal("PrRisk-CyclomaticComplexity", f.Id);
            Assert.Equal("PrRisk", f.Rule);
            Assert.Equal(Severity.Minor, f.Severity);
        });
        Assert.Equal("src/orders/router.ts", findings[0].File);
        Assert.Equal(12, findings[0].Line);
        Assert.Equal("src/orders/rules.ts", findings[1].File);
        Assert.Equal(40, findings[1].Line);
    }

    [Fact]
    public void BuildFindings_MessageStatesTheFunctionValueAndTheLimit_AndNoPrTotal()
    {
        var finding = Assert.Single(AstFindingBuilder.BuildFindings(
            "PrRisk-CyclomaticComplexity", new[] { Fn("route", 21) }, Cyclomatic, 15, "cyclomatic complexity {0}"));

        Assert.Equal("Function `route` has cyclomatic complexity 21; the limit per function is 15.", finding.Message);
    }

    [Fact]
    public void BuildFindings_AreCappedAtTheTopFiveByValue()
    {
        var metrics = Enumerable.Range(1, 8).Select(i => Fn($"f{i}", 15 + i, line: i * 20)).ToArray();
        var offenders = AstFindingBuilder.Offenders(metrics, Cyclomatic, 15);

        var findings = AstFindingBuilder.BuildFindings("PrRisk-CyclomaticComplexity", offenders, Cyclomatic, 15, "cyclomatic complexity {0}");

        Assert.Equal(5, findings.Count);
        Assert.Equal(new[] { "f8", "f7", "f6", "f5", "f4" }, findings.Select(f => f.Message.Split('`')[1]).ToArray());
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
    public void BuildFindings_UsesTheSuggestionItIsGiven()
    {
        var finding = Assert.Single(AstFindingBuilder.BuildFindings(
            "PrRisk-NestingDepth", new[] { Fn("deep", 7) }, Cyclomatic, 5, "nesting depth {0}", "Extract deeply nested logic into helper functions."));

        Assert.Equal("Extract deeply nested logic into helper functions.", finding.Suggestion);
        Assert.Equal("Function `deep` has nesting depth 7; the limit per function is 5.", finding.Message);
    }
}
