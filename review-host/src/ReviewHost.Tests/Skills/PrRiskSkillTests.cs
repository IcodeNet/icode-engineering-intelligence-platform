using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class PrRiskSkillTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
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
}
