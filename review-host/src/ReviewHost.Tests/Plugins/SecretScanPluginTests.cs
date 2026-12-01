using ReviewHost.Contracts;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

public class SecretScanPluginTests : IDisposable
{
    private readonly string _repoRoot;
    private readonly List<string> _tempFiles = new();

    public SecretScanPluginTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), $"eip-secret-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoRoot);
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
        try { Directory.Delete(_repoRoot, true); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-secret-policy-{Guid.NewGuid():N}.yml");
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

    private static string DefaultSecretPolicy => """
        secretScan:
          enabled: true
          severity: Blocker
          patterns:
            - id: aws-access-key
              regex: "AKIA[0-9A-Z]{16}"
            - id: github-pat
              regex: "ghp_[A-Za-z0-9]{36,}"
        """;

    [Fact]
    public void Disabled_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("secretScan:\n  enabled: false\n  patterns: []");
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "file.txt" },
            PolicyPath = policy
        };
        Assert.Empty(new SecretScanPlugin().Run(ctx));
    }

    [Fact]
    public void NoPolicyPath_ReturnsEmpty()
    {
        var ctx = new ReviewContext { RepoRoot = _repoRoot };
        Assert.Empty(new SecretScanPlugin().Run(ctx));
    }

    [Fact]
    public void DetectsAwsKey_InDiff()
    {
        var policy = WriteTempPolicy(DefaultSecretPolicy);
        var diff = "+++ b/config.yml\n@@ -0,0 +1,1 @@\n+aws_key: AKIAIOSFODNN7EXAMPLE\n";
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            UnifiedDiff = diff,
            PolicyPath = policy
        };

        var findings = new SecretScanPlugin().Run(ctx);
        Assert.Single(findings);
        Assert.Equal(Severity.Blocker, findings[0].Severity);
        Assert.Contains("aws-access-key", findings[0].Id);
    }

    [Fact]
    public void DetectsGitHubPat_InDiff()
    {
        var policy = WriteTempPolicy(DefaultSecretPolicy);
        var fakePat = "ghp_" + new string('A', 36);
        var diff = $"+++ b/script.sh\n@@ -0,0 +1,1 @@\n+TOKEN={fakePat}\n";
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            UnifiedDiff = diff,
            PolicyPath = policy
        };

        var findings = new SecretScanPlugin().Run(ctx);
        Assert.Single(findings);
        Assert.Contains("github-pat", findings[0].Id);
    }

    [Fact]
    public void CleanDiff_NoSecrets_ReturnsEmpty()
    {
        var policy = WriteTempPolicy(DefaultSecretPolicy);
        var diff = "+++ b/app.ts\n@@ -0,0 +1,1 @@\n+console.log('hello world');\n";
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            UnifiedDiff = diff,
            PolicyPath = policy
        };

        Assert.Empty(new SecretScanPlugin().Run(ctx));
    }

    [Fact]
    public void FallsBackToFileContent_WhenNoDiff()
    {
        var policy = WriteTempPolicy(DefaultSecretPolicy);
        WriteRepoFile("config.yml", "aws_key: AKIAIOSFODNN7EXAMPLE\n");

        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "config.yml" },
            PolicyPath = policy,
            UnifiedDiff = null
        };

        var findings = new SecretScanPlugin().Run(ctx);
        Assert.Single(findings);
        Assert.Equal("config.yml", findings[0].File);
    }

    [Fact]
    public void EmptyDiff_NoChangedFiles_ReturnsEmpty()
    {
        var policy = WriteTempPolicy(DefaultSecretPolicy);
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = Array.Empty<string>(),
            PolicyPath = policy
        };

        Assert.Empty(new SecretScanPlugin().Run(ctx));
    }
}
