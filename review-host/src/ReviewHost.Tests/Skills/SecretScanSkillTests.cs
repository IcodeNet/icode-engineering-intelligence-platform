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

    private static string FallbackPolicy(string dir)
    {
        var path = Path.Combine(dir, "policy.yml");
        File.WriteAllText(path, "secretScan:\n  enabled: true\n  severity: Blocker\n  patterns:\n    - id: AwsKey\n      regex: \"AKIA[0-9A-Z]{16}\"\n");
        return path;
    }

    [Fact]
    public void NoDiffFallback_ReadsASmallFile_AndSkipsOneOverTwoMegabytes_RecordingTheSkip()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "small.ts"), "const key = \"AKIA1234567890ABCDEF\";\n");
            File.WriteAllText(Path.Combine(dir, "big.ts"), "const key = \"AKIA1234567890ABCDEF\";\n" + new string('x', (int)SafeReadLimits.MaxFileBytes));
            var ctx = new ReviewContext
            {
                RepoRoot = dir,
                PolicyPath = FallbackPolicy(dir),
                ChangedFiles = ["small.ts", "big.ts"]
            };

            var findings = new SecretScanSkill().Evaluate(ctx);

            var finding = Assert.Single(findings);
            Assert.Equal("small.ts", finding.File);
            Assert.Equal(1, ctx.ReadSkips.TooLarge);
            Assert.Equal("Safe file reads: 1 changed file(s) were not read (larger than 2 MB: 1)", ctx.ReadSkips.ToNote("Safe file reads"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [SymlinkFact]
    public void NoDiffFallback_SkipsASymlink_RecordingTheSkip()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-skill-secret-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "real.ts"), "const key = \"AKIA1234567890ABCDEF\";\n");
            File.CreateSymbolicLink(Path.Combine(dir, "link.ts"), Path.Combine(dir, "real.ts"));
            var ctx = new ReviewContext { RepoRoot = dir, PolicyPath = FallbackPolicy(dir), ChangedFiles = ["link.ts"] };

            Assert.Empty(new SecretScanSkill().Evaluate(ctx));

            Assert.Equal(1, ctx.ReadSkips.SymbolicLinks);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
