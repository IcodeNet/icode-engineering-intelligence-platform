using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class SecretScanSkillTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    [Fact]
    public void NoPolicyPath_ReturnsEmpty()
    {
        var skill = new SecretScanSkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = null };
        Assert.False(skill.IsApplicable(ctx));
        Assert.Empty(skill.Evaluate(ctx));
    }

    [Fact]
    public void SecretInDiff_ReturnsFinding()
    {
        var policy = WriteTempPolicy("""
            secretScan:
              enabled: true
              severity: Blocker
              patterns:
                - id: AwsKey
                  regex: "AKIA[0-9A-Z]{16}"
            """);
        var diff = """
            +++ b/src/config.ts
            +const key = "AKIA1234567890ABCDEF";
            """;
        var skill = new SecretScanSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            UnifiedDiff = diff,
            ChangedFiles = new[] { "src/config.ts" }
        };
        var findings = skill.Evaluate(ctx);
        Assert.Single(findings);
        Assert.Equal("SecretScan-AwsKey", findings[0].Id);
        Assert.Equal(Severity.Blocker, findings[0].Severity);
    }
}
