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
}
