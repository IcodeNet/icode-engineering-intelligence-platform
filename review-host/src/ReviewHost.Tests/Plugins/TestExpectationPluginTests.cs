using ReviewHost.Contracts;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

public class TestExpectationPluginTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-te-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private static string EnabledPolicy => """
        testExpectation:
          enabled: true
          watchPathPrefixes:
            - src/app
          testPathPrefixes:
            - src/app
          testFileNameRegexes:
            - "\\.test\\.ts$"
        """;

    [Fact]
    public void Disabled_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("testExpectation:\n  enabled: false");
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "src/app/main.ts" },
            PolicyPath = policy
        };
        Assert.Empty(new TestExpectationPlugin().Run(ctx));
    }

    [Fact]
    public void NoPolicyPath_ReturnsEmpty()
    {
        var ctx = new ReviewContext { RepoRoot = "." };
        Assert.Empty(new TestExpectationPlugin().Run(ctx));
    }

    [Fact]
    public void SourceChangedWithTest_ReturnsEmpty()
    {
        var policy = WriteTempPolicy(EnabledPolicy);
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "src/app/main.ts", "src/app/main.test.ts" },
            PolicyPath = policy
        };
        Assert.Empty(new TestExpectationPlugin().Run(ctx));
    }

    [Fact]
    public void SourceChangedWithoutTest_ReturnsFinding()
    {
        var policy = WriteTempPolicy(EnabledPolicy);
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "src/app/main.ts" },
            PolicyPath = policy
        };

        var findings = new TestExpectationPlugin().Run(ctx);
        Assert.Single(findings);
        Assert.Equal(Severity.Minor, findings[0].Severity);
        Assert.Equal("TestExpectation", findings[0].Rule);
    }

    [Fact]
    public void NoWatchedPathChanged_ReturnsEmpty()
    {
        var policy = WriteTempPolicy(EnabledPolicy);
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "docs/readme.md" },
            PolicyPath = policy
        };
        Assert.Empty(new TestExpectationPlugin().Run(ctx));
    }

    [Fact]
    public void EmptyChangedFiles_ReturnsEmpty()
    {
        var policy = WriteTempPolicy(EnabledPolicy);
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = Array.Empty<string>(),
            PolicyPath = policy
        };
        Assert.Empty(new TestExpectationPlugin().Run(ctx));
    }
}
