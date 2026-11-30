using ReviewHost.Contracts;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

public class ArchitectureBoundaryPluginTests : IDisposable
{
    private readonly string _repoRoot;
    private readonly List<string> _tempFiles = new();

    public ArchitectureBoundaryPluginTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), $"eip-arch-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoRoot);
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
        try { Directory.Delete(_repoRoot, true); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-arch-policy-{Guid.NewGuid():N}.yml");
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
        var plugin = new ArchitectureBoundaryPlugin();
        var ctx = new ReviewContext { RepoRoot = _repoRoot, ChangedFiles = new[] { "src/app.ts" } };
        Assert.Empty(plugin.Run(ctx));
    }

    [Fact]
    public void EmptyRules_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("architecture:\n  forbiddenDependencies: []");
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "src/app.ts" },
            PolicyPath = policy
        };
        Assert.Empty(new ArchitectureBoundaryPlugin().Run(ctx));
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

        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "ui/component.ts" },
            PolicyPath = policy
        };

        var findings = new ArchitectureBoundaryPlugin().Run(ctx);
        Assert.Single(findings);
        Assert.Equal(Severity.Major, findings[0].Severity);
        Assert.Equal("ArchitectureBoundary", findings[0].Rule);
        Assert.Equal("ui/component.ts", findings[0].File);
    }

    [Fact]
    public void NoViolation_CleanFile_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("""
            architecture:
              forbiddenDependencies:
                - fromPathPrefix: ui
                  forbiddenTextPattern: backend/internal
            """);
        WriteRepoFile("ui/component.ts", "import { helper } from './utils';");

        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "ui/component.ts" },
            PolicyPath = policy
        };

        Assert.Empty(new ArchitectureBoundaryPlugin().Run(ctx));
    }

    [Fact]
    public void FileOutsidePrefix_NotScanned()
    {
        var policy = WriteTempPolicy("""
            architecture:
              forbiddenDependencies:
                - fromPathPrefix: ui
                  forbiddenTextPattern: backend/internal
            """);
        WriteRepoFile("api/handler.ts", "import from 'backend/internal/thing';");

        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "api/handler.ts" },
            PolicyPath = policy
        };

        Assert.Empty(new ArchitectureBoundaryPlugin().Run(ctx));
    }

    [Fact]
    public void EmptyDiff_NoChangedFiles_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("""
            architecture:
              forbiddenDependencies:
                - fromPathPrefix: ui
                  forbiddenTextPattern: backend
            """);

        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = Array.Empty<string>(),
            PolicyPath = policy
        };

        Assert.Empty(new ArchitectureBoundaryPlugin().Run(ctx));
    }
}
