using ReviewHost.Contracts;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

public class PrRiskPluginTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-risk-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private static string DefaultPolicy => """
        prRisk:
          enabled: true
          warnIfChangedFilesOver: 3
          warnIfDiffLinesOver: 10
          warnIfDeletesUnderPaths:
            - src/core
        """;

    [Fact]
    public void Disabled_ReturnsEmpty()
    {
        var policy = WriteTempPolicy("prRisk:\n  enabled: false");
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = Enumerable.Range(0, 100).Select(i => $"f{i}.ts").ToArray(),
            PolicyPath = policy
        };
        Assert.Empty(new PrRiskPlugin().Run(ctx));
    }

    [Fact]
    public void NoPolicyPath_ReturnsEmpty()
    {
        var ctx = new ReviewContext { RepoRoot = "." };
        Assert.Empty(new PrRiskPlugin().Run(ctx));
    }

    [Fact]
    public void TooManyFiles_ProducesInfoFinding()
    {
        var policy = WriteTempPolicy(DefaultPolicy);
        var files = Enumerable.Range(0, 5).Select(i => $"src/f{i}.ts").ToArray();
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = files,
            PolicyPath = policy
        };

        var findings = new PrRiskPlugin().Run(ctx);
        Assert.Contains(findings, f => f.Id == "PrRisk-ChangedFilesOver");
        Assert.All(findings.Where(f => f.Id == "PrRisk-ChangedFilesOver"),
            f => Assert.Equal(Severity.Info, f.Severity));
    }

    [Fact]
    public void FilesUnderThreshold_NoConcern()
    {
        var policy = WriteTempPolicy(DefaultPolicy);
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "a.ts", "b.ts" },
            PolicyPath = policy
        };
        var findings = new PrRiskPlugin().Run(ctx);
        Assert.DoesNotContain(findings, f => f.Id == "PrRisk-ChangedFilesOver");
    }

    [Fact]
    public void LargeDiff_ProducesDiffLinesFinding()
    {
        var policy = WriteTempPolicy(DefaultPolicy);
        var diffLines = string.Join("\n", Enumerable.Range(0, 20).Select(i => $"+line {i}"));
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "a.ts" },
            UnifiedDiff = diffLines,
            PolicyPath = policy
        };

        var findings = new PrRiskPlugin().Run(ctx);
        Assert.Contains(findings, f => f.Id == "PrRisk-DiffLinesOver");
    }

    [Fact]
    public void DeletesUnderSensitivePath_ProducesFinding()
    {
        var policy = WriteTempPolicy(DefaultPolicy);
        var diff = "diff --git a/src/core/module.ts b/src/core/module.ts\ndeleted file mode 100644\n--- a/src/core/module.ts\n+++ /dev/null\n@@ -1,1 +0,0 @@\n-export const foo = 1;\n";
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "src/core/module.ts" },
            UnifiedDiff = diff,
            PolicyPath = policy
        };

        var findings = new PrRiskPlugin().Run(ctx);
        Assert.Contains(findings, f => f.Id == "PrRisk-DeletesUnderPath");
    }

    [Fact]
    public void SmallCleanPr_NoFindings()
    {
        var policy = WriteTempPolicy(DefaultPolicy);
        var ctx = new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = new[] { "docs/readme.md" },
            UnifiedDiff = "+++ b/docs/readme.md\n+Hello\n",
            PolicyPath = policy
        };

        Assert.Empty(new PrRiskPlugin().Run(ctx));
    }
}
