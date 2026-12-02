using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class PrRiskSkillTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
        foreach (var d in _tempDirs) try { Directory.Delete(d, recursive: true); } catch { }
    }

    /// <summary>A repository with one TypeScript function, <c>classifyOrder</c>, at line 2: 20 ifs and 21 returns (cyclomatic 21, 20 conditionals, 21 branches).</summary>
    private string WriteClassifyOrderRepo()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-skill-prrisk-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src", "orders"));
        _tempDirs.Add(root);
        var code = new System.Text.StringBuilder("// Order classification for acme-orders-web.\nfunction classifyOrder(orderValue: number): string {\n");
        for (var i = 1; i <= 20; i++)
            code.Append($"  if (orderValue < {i}) {{ return \"class-{i}\"; }}\n");
        code.Append("  return \"class-last\";\n}\n");
        File.WriteAllText(Path.Combine(root, "src", "orders", "orderRules.ts"), code.ToString());
        return root;
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-skill-prrisk-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    [Fact]
    public void ManyFilesOverThreshold_ReturnsFinding()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 5
              warnIfDiffLinesOver: 1000
              warnIfDeletesUnderPaths: []
            """);
        var skill = new PrRiskSkill();
        var changedFiles = Enumerable.Range(1, 10).Select(i => $"src/file{i}.ts").ToList();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = changedFiles
        };
        var findings = skill.Evaluate(ctx);
        Assert.Contains(findings, f => f.Id == "PrRisk-ChangedFilesOver" && f.Severity == Severity.Info);
    }

    [Fact]
    public void DeletesUnderPath_ReturnsFinding()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 50
              warnIfDiffLinesOver: 1500
              warnIfDeletesUnderPaths: [src/core]
            """);
        var diff = """
            --- a/src/core/old.ts
            +++ /dev/null
            -export const x = 1;
            """;
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            UnifiedDiff = diff,
            ChangedFiles = new[] { "src/core/old.ts" }
        };
        var findings = skill.Evaluate(ctx);
        Assert.Contains(findings, f => f.Id == "PrRisk-DeletesUnderPath");
    }

    [Fact]
    public void HighBranchingAndApiTouch_ProducesDimensionFindings()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 100
              warnIfDiffLinesOver: 5000
              warnIfDeletesUnderPaths: []
              warnIfComponentComplexityOver: 1
              warnIfConditionalLogicOver: 1
              warnIfBranchingLogicOver: 1
              warnIfCyclomaticComplexityOver: 2
              warnIfDataApiDependencyFilesOver: 0
              warnIfRiskScoreOver: 10
            """);
        var diff = """
            +if (a && b) { return value; }
            +switch(kind) { case 1: break; default: break; }
            +if (x || y) { throw new Error(); }
            """;
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            UnifiedDiff = diff,
            ChangedFiles = new[] { "src/components/Widget.tsx", "src/api/ordersClient.ts" }
        };

        var findings = skill.Evaluate(ctx);
        Assert.Contains(findings, f => f.Id == "PrRisk-ComponentComplexity");
        Assert.Contains(findings, f => f.Id == "PrRisk-ConditionalLogic");
        Assert.Contains(findings, f => f.Id == "PrRisk-BranchingLogic");
        Assert.Contains(findings, f => f.Id == "PrRisk-CyclomaticComplexity");
        Assert.Contains(findings, f => f.Id == "PrRisk-DataApiDependency");
        Assert.Contains(findings, f => f.Id == "PrRisk-RiskScore");
    }

    [Fact]
    public void SourceChangesWithoutTests_ProducesTestImpactGap()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 100
              warnIfDiffLinesOver: 5000
              warnIfDeletesUnderPaths: []
            """);
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "src/core/service.ts" }
        };

        var findings = skill.Evaluate(ctx);
        Assert.Contains(findings, f => f.Id == "PrRisk-TestImpactGap");
        Assert.Contains(findings, f => f.Id == "PrRisk-RiskUnknowns");
    }

    [Fact]
    public void SourceChangesWithTests_DoesNotProduceTestImpactGap()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 100
              warnIfDiffLinesOver: 5000
              warnIfDeletesUnderPaths: []
            """);
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "src/core/service.ts", "src/core/service.test.ts" }
        };

        var findings = skill.Evaluate(ctx);
        Assert.DoesNotContain(findings, f => f.Id == "PrRisk-TestImpactGap");
    }

    [Fact]
    public void DisabledDimension_DoesNotProduceFinding()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 100
              warnIfDiffLinesOver: 5000
              warnIfDeletesUnderPaths: []
              dimensions:
                analyzers:
                  TestImpact: { enabled: false }
            """);
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = new[] { "src/core/service.ts" } };
        var findings = skill.Evaluate(ctx);
        Assert.DoesNotContain(findings, f => f.Id == "PrRisk-TestImpactGap");
    }

    [Fact]
    public void FunctionOverSeveralLimits_RaisesOneFindingForTheFunction_AndNoFindingFromTheDimensions()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfRiskScoreOver: 100
            """);
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext { RepoRoot = WriteClassifyOrderRepo(), PolicyPath = policy, ChangedFiles = new[] { "src/orders/orderRules.ts" } };

        var findings = skill.Evaluate(ctx);

        var finding = Assert.Single(findings, f => f.Id == "PrRisk-FunctionComplexity");
        Assert.Equal("src/orders/orderRules.ts", finding.File);
        Assert.Equal(2, finding.Line);
        Assert.StartsWith("Function `classifyOrder` is over its per-function limits: cyclomatic complexity 21 (limit 15); cognitive complexity ", finding.Message);
        Assert.Contains("conditional(s) (limit 15)", finding.Message);
        Assert.Contains("branch(es) (limit 15)", finding.Message);
        Assert.DoesNotContain("nesting depth", finding.Message);
        foreach (var id in new[] { "PrRisk-CyclomaticComplexity", "PrRisk-CognitiveComplexity", "PrRisk-ConditionalLogic", "PrRisk-BranchingLogic", "PrRisk-NestingDepth" })
            Assert.DoesNotContain(findings, f => f.Id == id);

        // The dimension still scores from the PR total and names the function in its summary.
        var cyclomatic = Assert.Single(skill.LastAggregatedResult!.DimensionResults, d => d.Dimension == "CyclomaticComplexity");
        Assert.True(cyclomatic.RawScore > 0);
        Assert.Contains("classifyOrder", cyclomatic.Summary);
        Assert.Empty(cyclomatic.Findings);
    }

    [Fact]
    public void FunctionFinding_ListsOnlyTheMetricsOfDimensionsThatAreSwitchedOn()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfRiskScoreOver: 100
              dimensions:
                analyzers:
                  CognitiveComplexity: { enabled: false }
                  ConditionalLogic: { enabled: false }
                  BranchingLogic: { enabled: false }
            """);
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext { RepoRoot = WriteClassifyOrderRepo(), PolicyPath = policy, ChangedFiles = new[] { "src/orders/orderRules.ts" } };

        var finding = Assert.Single(skill.Evaluate(ctx), f => f.Id == "PrRisk-FunctionComplexity");

        Assert.Equal("Function `classifyOrder` is over its per-function limits: cyclomatic complexity 21 (limit 15).", finding.Message);
    }

    [Fact]
    public void FunctionWithinItsLimits_HasNoFunctionFinding()
    {
        var policy = WriteTempPolicy("""
            prRisk:
              enabled: true
              warnIfRiskScoreOver: 100
              warnIfFunctionCyclomaticOver: 30
              warnIfFunctionCognitiveOver: 30
              warnIfFunctionConditionalOver: 30
              warnIfFunctionBranchingOver: 30
            """);
        var skill = new PrRiskSkill();
        var ctx = new ReviewContext { RepoRoot = WriteClassifyOrderRepo(), PolicyPath = policy, ChangedFiles = new[] { "src/orders/orderRules.ts" } };

        Assert.DoesNotContain(skill.Evaluate(ctx), f => f.Id == "PrRisk-FunctionComplexity");
    }
}
