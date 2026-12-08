using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class RunSummaryWriterTests
{
    [Fact]
    public void Build_EmptyFindings_ProducesCorrectSummary()
    {
        var findings = Array.Empty<Finding>();
        var metadata = new ArtifactMetadata
        {
            RunId = "run-1",
            Repository = "org/repo",
            PullRequestNumber = 42,
            Branch = "feature/test",
            BaseSha = "abc123",
            HeadSha = "def456",
            Timestamp = new DateTime(2030, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            ChangedFileCount = 5,
            DiffLineCount = 100,
            ExecutionDurationMs = 1500,
            PluginOutcomes = new List<PluginOutcome>
            {
                new() { Name = "SecretScan", Status = "success", FindingCount = 0, DurationMs = 200 }
            }
        };

        var summary = RunSummaryWriter.Build(findings, metadata, gatePassed: true);

        Assert.Equal("1.13", summary.SchemaVersion);
        Assert.Equal("org/repo", summary.Repository);
        Assert.Equal(42, summary.PullRequestNumber);
        Assert.Equal("feature/test", summary.Branch);
        Assert.True(summary.GatePassed);
        Assert.Equal(0, summary.TotalFindings);
        Assert.Equal(0, summary.ActiveFindings);
        Assert.Equal(0, summary.SuppressedFindings);
        Assert.Empty(summary.CountsBySeverity);
        Assert.Empty(summary.CountsByRule);
        Assert.Equal(5, summary.ChangedFileCount);
        Assert.Equal(100, summary.DiffLineCount);
        Assert.Equal(1500, summary.ExecutionDurationMs);
        Assert.Single(summary.PluginOutcomes);
    }

    [Fact]
    public void Build_AnalysedFileCount_IsTheChangedFilesLessThoseThatPathsExcludeRemoved()
    {
        var metadata = new ArtifactMetadata { ChangedFileCount = 12, AnalysedFileCount = 9 };

        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), metadata, gatePassed: true);

        Assert.Equal(12, summary.ChangedFileCount);
        Assert.Equal(9, summary.AnalysedFileCount);
    }

    [Fact]
    public void Build_AnalysedFileCount_EqualsTheChangedFileCountWhenNothingIsExcluded()
    {
        var withoutExclusion = RunSummaryWriter.Build(Array.Empty<Finding>(), new ArtifactMetadata { ChangedFileCount = 7 }, gatePassed: true);
        var withoutMetadata = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true);

        Assert.Equal(7, withoutExclusion.AnalysedFileCount);
        Assert.Equal(0, withoutMetadata.AnalysedFileCount);
    }

    [Fact]
    public void Build_WithFindings_CountsBySeverityAndRule()
    {
        var findings = new List<Finding>
        {
            new() { Id = "1", Severity = Severity.Major, Rule = "SecretScan", Message = "m", File = "a.cs", Category = "Security" },
            new() { Id = "2", Severity = Severity.Major, Rule = "SecretScan", Message = "m", File = "b.cs", Category = "Security" },
            new() { Id = "3", Severity = Severity.Minor, Rule = "TestExpectation", Message = "m", File = "c.cs", Category = "Testing" },
            new() { Id = "4", Severity = Severity.Info, Rule = "PrRisk", Message = "m", File = "d.cs", Category = "Risk", IsSuppressed = true, SuppressionReason = "policy" },
        };

        var summary = RunSummaryWriter.Build(findings, null, gatePassed: false);

        Assert.False(summary.GatePassed);
        Assert.Equal(4, summary.TotalFindings);
        Assert.Equal(3, summary.ActiveFindings);
        Assert.Equal(1, summary.SuppressedFindings);

        Assert.Equal(2, summary.CountsBySeverity["Major"]);
        Assert.Equal(1, summary.CountsBySeverity["Minor"]);
        Assert.False(summary.CountsBySeverity.ContainsKey("Info"));

        Assert.Equal(2, summary.CountsByRule["SecretScan"]);
        Assert.Equal(1, summary.CountsByRule["TestExpectation"]);
        Assert.False(summary.CountsByRule.ContainsKey("PrRisk"));
    }

    [Fact]
    public void Build_WithPrRiskFindings_ProducesPrRiskMetrics()
    {
        var findings = new List<Finding>
        {
            new() { Id = "PrRisk-ConditionalLogic", Severity = Severity.Minor, Rule = "PrRisk", Message = "conditional", File = "a.ts", Category = "Risk" },
            new() { Id = "PrRisk-TestImpactGap", Severity = Severity.Minor, Rule = "PrRisk", Message = "tests missing", File = "b.ts", Category = "Risk" },
            new() { Id = "PrRisk-RiskScore", Severity = Severity.Minor, Rule = "PrRisk", Message = "PR risk score is 73/100; threshold is 70.", File = "", Category = "Risk" }
        };

        var metadata = new ArtifactMetadata
        {
            ChangedFileCount = 12,
            DiffLineCount = 640
        };

        var summary = RunSummaryWriter.Build(findings, metadata, gatePassed: true);
        Assert.NotNull(summary.PrRiskMetrics);
        Assert.Equal(73, summary.PrRiskMetrics!.RiskScore);
        Assert.Equal("Medium", summary.PrRiskMetrics.RiskTier);
        Assert.Equal(3, summary.PrRiskMetrics.ActivePrRiskFindings);
        Assert.Equal(12, summary.PrRiskMetrics.ChangedFileCount);
        Assert.Equal(640, summary.PrRiskMetrics.DiffLineCount);
        Assert.True(summary.PrRiskMetrics.HasTestImpactGap);
        Assert.Contains("PrRisk-RiskScore", summary.PrRiskMetrics.TriggeredSignals);
    }

    [Fact]
    public void Build_WithFindings_PopulatesTrendAggregates()
    {
        var findings = new List<Finding>
        {
            new() { Id = "1", Severity = Severity.Major, Rule = "SecretScan", Message = "m", File = "src/a.cs", Category = "Security" },
            new() { Id = "2", Severity = Severity.Major, Rule = "SecretScan", Message = "m", File = "src/a.cs", Category = "Security" },
            new() { Id = "3", Severity = Severity.Minor, Rule = "PrRisk", Message = "m", File = "src/b.cs", Category = "Risk" },
            new() { Id = "PrRisk-RiskScore", Severity = Severity.Minor, Rule = "PrRisk", Message = "score 65/100", File = "", Category = "Risk" }
        };
        var metadata = new ArtifactMetadata { ChangedFileCount = 2, DiffLineCount = 50 };
        var summary = RunSummaryWriter.Build(findings, metadata, gatePassed: true);

        Assert.NotNull(summary.Trend);
        Assert.Equal("Medium", summary.Trend!.RiskTier);
        Assert.Equal(65, summary.Trend.RiskScore);
        Assert.True(summary.Trend.TopRecurringRules.Count >= 1);
        Assert.Equal("SecretScan", summary.Trend.TopRecurringRules[0].Rule);
        Assert.Equal(2, summary.Trend.TopRecurringRules[0].Count);
        Assert.Equal(2, summary.Trend.TopFilesByFindings.Count);
        var aCount = summary.Trend.TopFilesByFindings.FirstOrDefault(f => f.File == "src/a.cs");
        Assert.NotNull(aCount);
        Assert.Equal(2, aCount!.Count);
    }

    [Fact]
    public void Write_CreatesFile()
    {
        var outputDir = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}");
        try
        {
            var summary = new RunSummary
            {
                SchemaVersion = "1.0",
                GatePassed = true,
            };

            RunSummaryWriter.Write(outputDir, summary);

            var path = Path.Combine(outputDir, "run-summary.json");
            Assert.True(File.Exists(path));
            var content = File.ReadAllText(path);
            Assert.Contains("\"SchemaVersion\"", content);
            Assert.Contains("\"GatePassed\"", content);
        }
        finally
        {
            if (Directory.Exists(outputDir))
                Directory.Delete(outputDir, recursive: true);
        }
    }
}
