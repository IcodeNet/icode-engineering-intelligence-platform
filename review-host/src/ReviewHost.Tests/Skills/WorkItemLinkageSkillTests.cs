using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class WorkItemLinkageSkillTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-wi-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    [Fact]
    public void NoPolicyPath_ReturnsNoFindings()
    {
        var skill = new WorkItemLinkageSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PrTitle = "Fix bug", PrBody = "No ref" };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }

    [Fact]
    public void BusinessContextDisabled_ReturnsNoFindings()
    {
        var policy = WriteTempPolicy("""
            businessContext:
              enabled: false
              workItemLinkCheckEnabled: true
              workItemRequireRef: true
            """);
        var skill = new WorkItemLinkageSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "Fix", PrBody = "No ref" };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }

    [Fact]
    public void NoPrTitleOrBody_ReturnsNoFindings()
    {
        var policy = WriteTempPolicy("""
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: true
              workItemRequireRef: true
            """);
        var skill = new WorkItemLinkageSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }

    [Fact]
    public void RequireRefTrue_NoRefInTitleOrBody_ReturnsAdvisoryFinding()
    {
        var policy = WriteTempPolicy("""
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: true
              workItemRequireRef: true
            """);
        var skill = new WorkItemLinkageSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "Fix login", PrBody = "Description with no work item ref" };
        var findings = skill.Evaluate(ctx);
        Assert.Single(findings);
        Assert.Equal("WorkItemLinkage", findings[0].Rule);
        Assert.Equal("WorkItemLinkage-NoRef", findings[0].Id);
        Assert.Equal(Severity.Info, findings[0].Severity);
    }

    [Fact]
    public void RequireRefTrue_GitHubRefInTitle_ReturnsNoFindings()
    {
        var policy = WriteTempPolicy("""
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: true
              workItemRequireRef: true
            """);
        var skill = new WorkItemLinkageSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "Fix login #42", PrBody = "Description" };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }

    [Fact]
    public void RequireRefTrue_AzureDevOpsRefInBody_ReturnsNoFindings()
    {
        var policy = WriteTempPolicy("""
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: true
              workItemRequireRef: true
            """);
        var skill = new WorkItemLinkageSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "Fix", PrBody = "Addresses AB#12345" };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }

    [Fact]
    public void RequireRefFalse_NoRef_ReturnsNoFindings()
    {
        var policy = WriteTempPolicy("""
            businessContext:
              enabled: true
              workItemLinkCheckEnabled: true
              workItemRequireRef: false
            """);
        var skill = new WorkItemLinkageSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, PrTitle = "Fix", PrBody = "No ref" };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }
}
