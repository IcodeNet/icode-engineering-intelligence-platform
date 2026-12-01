using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class TestExpectationSkillTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-skill-testexp-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    [Fact]
    public void NoWatchChange_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("""
            testExpectation:
              enabled: true
              watchPathPrefixes: [apps/web/src]
              testPathPrefixes: [apps/web/src]
              testFileNameRegexes: ["\\.test\\.(ts|tsx)$"]
            """);
        var skill = new TestExpectationSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "docs/readme.md" }
        };
        Assert.True(skill.IsApplicable(ctx));
        Assert.Empty(skill.Evaluate(ctx));
    }

    [Fact]
    public void WatchChangeWithoutTestChange_ReturnsFinding()
    {
        var policy = WriteTempPolicy("""
            testExpectation:
              enabled: true
              watchPathPrefixes: [apps/web/src]
              testPathPrefixes: [apps/web/src]
              testFileNameRegexes: ["\\.test\\.(ts|tsx)$"]
            """);
        var skill = new TestExpectationSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "apps/web/src/Button.tsx" }
        };
        var findings = skill.Evaluate(ctx);
        Assert.Single(findings);
        Assert.Equal("TestExpectation-MissingTest", findings[0].Id);
        Assert.Equal(Severity.Minor, findings[0].Severity);
    }

    [Fact]
    public void WatchPrefix_DoesNotMatchSiblingDirectoryWithSharedStem()
    {
        var policy = WriteTempPolicy("""
            testExpectation:
              enabled: true
              watchPathPrefixes: [apps/web/src]
              testPathPrefixes: [apps/web/tests]
            """);
        var skill = new TestExpectationSkill();
        var ctx = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policy,
            ChangedFiles = new[] { "apps/web/src-legacy/old.ts" }
        };
        Assert.Empty(skill.Evaluate(ctx));
    }
}
