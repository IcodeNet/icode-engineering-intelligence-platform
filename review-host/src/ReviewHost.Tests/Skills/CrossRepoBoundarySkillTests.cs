using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class CrossRepoBoundarySkillTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try
            {
                if (File.Exists(p)) File.Delete(p);
                var dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                    Directory.Delete(dir);
            }
            catch { }
        }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-crossrepo-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private string CreateTempRepoWithFile(string relativePath, string content)
    {
        var repoRoot = Path.Combine(Path.GetTempPath(), $"eip-repo-{Guid.NewGuid():N}");
        var fullPath = Path.Combine(repoRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
        _tempPaths.Add(fullPath);
        _tempPaths.Add(repoRoot);
        return repoRoot;
    }

    [Fact]
    public void CrossRepoDisabled_ReturnsNoFindings()
    {
        var policy = WriteTempPolicy("""
            crossRepo:
              enabled: false
              forbiddenCrossings:
                - fromPrefix: ui
                  toPrefix: orders-api
            """);
        var skill = new CrossRepoBoundarySkill();
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, ChangedFiles = ["ui/App.tsx"] };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }

    [Fact]
    public void FileUnderFromPrefixContainingToPrefix_ReturnsFinding()
    {
        var policy = WriteTempPolicy("""
            crossRepo:
              enabled: true
              forbiddenCrossings:
                - fromPrefix: apps/web
                  toPrefix: orders-api/
            """);
        var repoRoot = CreateTempRepoWithFile("apps/web/src/App.tsx", "import { x } from 'orders-api/client';");
        var skill = new CrossRepoBoundarySkill();
        var ctx = new ReviewContext
        {
            RepoRoot = repoRoot,
            PolicyPath = policy,
            ChangedFiles = ["apps/web/src/App.tsx"]
        };
        var findings = skill.Evaluate(ctx);
        Assert.Contains(findings, f => f.Rule == "CrossRepo-BoundaryViolation" && f.File == "apps/web/src/App.tsx");
    }

    [Fact]
    public void FileNotUnderFromPrefix_ReturnsNoFinding()
    {
        var policy = WriteTempPolicy("""
            crossRepo:
              enabled: true
              forbiddenCrossings:
                - fromPrefix: apps/web
                  toPrefix: orders-api/
            """);
        var repoRoot = CreateTempRepoWithFile("orders-api/client/foo.ts", "something orders-api/ elsewhere");
        var skill = new CrossRepoBoundarySkill();
        var ctx = new ReviewContext { RepoRoot = repoRoot, PolicyPath = policy, ChangedFiles = ["orders-api/client/foo.ts"] };
        var findings = skill.Evaluate(ctx);
        Assert.Empty(findings);
    }
}
