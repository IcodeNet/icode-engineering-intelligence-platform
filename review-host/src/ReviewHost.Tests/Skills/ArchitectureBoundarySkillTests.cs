using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class ArchitectureBoundarySkillTests : IDisposable
{
    private readonly string _repoRoot;
    private readonly List<string> _tempFiles = new();

    public ArchitectureBoundarySkillTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), $"eip-skill-arch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoRoot);
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
        try { Directory.Delete(_repoRoot, true); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-skill-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private void WriteRepoFile(string relativePath, string content)
    {
        var full = Path.Combine(_repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public void NoPolicyPath_ReturnsEmpty()
    {
        var skill = new ArchitectureBoundarySkill();
        var ctx = new ReviewContext { RepoRoot = _repoRoot, ChangedFiles = new[] { "src/app.ts" } };
        Assert.False(skill.IsApplicable(ctx));
        Assert.Empty(skill.Evaluate(ctx));
    }

    [Fact]
    public void ViolationDetected_ReturnsFindings()
    {
        var policy = WriteTempPolicy("""
            architecture:
              forbiddenDependencies:
                - fromPathPrefix: ui
                  forbiddenTextPattern: backend/internal
            """);
        WriteRepoFile("ui/component.ts", "import { service } from 'backend/internal/api';");

        var skill = new ArchitectureBoundarySkill();
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "ui/component.ts" },
            PolicyPath = policy
        };
        Assert.True(skill.IsApplicable(ctx));
        var findings = skill.Evaluate(ctx);
        Assert.Single(findings);
        Assert.Equal("ArchitectureBoundary", findings[0].Rule);
        Assert.Equal(Severity.Major, findings[0].Severity);
    }

    [Theory]
    [InlineData("packages/web/src", "packages/web/src/a.ts", true)]
    [InlineData("packages/web/src", "packages/web/src/nested/a.ts", true)]
    [InlineData("packages/web/src", "packages/web/src", true)]
    [InlineData("packages/web/src", "packages/web/src-legacy/a.ts", false)]
    [InlineData("packages/web/src", "packages/web/srcs", false)]
    [InlineData("packages/web/src/", "packages/web/src/a.ts", true)]
    [InlineData("packages/web/src/", "packages/web/src-legacy/a.ts", false)]
    [InlineData("packages\\web\\src", "packages/web/src/a.ts", true)]
    [InlineData("packages\\web\\src\\", "packages/web/src-legacy/a.ts", false)]
    [InlineData("packages/web/src", "packages\\web\\src\\a.ts", true)]
    [InlineData("Packages/Web/SRC", "packages/web/src/a.ts", true)]
    [InlineData("packages/web/src", "PACKAGES/WEB/SRC-legacy/a.ts", false)]
    public void FromPrefix_MatchesOnWholePathSegments(string fromPrefix, string changedFile, bool expectFinding)
    {
        var policy = WriteTempPolicy($$"""
            architecture:
              forbiddenDependencies:
                - fromPrefix: '{{fromPrefix}}'
                  toPrefix: forbidden-module
            """);
        var repoFile = changedFile.Replace('\\', '/');
        WriteRepoFile(repoFile, "import x from 'forbidden-module';");

        var skill = new ArchitectureBoundarySkill();
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { changedFile },
            PolicyPath = policy
        };

        var findings = skill.Evaluate(ctx);
        Assert.Equal(expectFinding ? 1 : 0, findings.Count);
    }
}
