using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class ArtifactWriterTests : IDisposable
{
    private readonly string _outputDir;

    public ArtifactWriterTests()
    {
        _outputDir = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
    }

    [Fact]
    public void Write_CreatesOutputDirectory()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>());
        Assert.True(Directory.Exists(_outputDir));
    }

    [Fact]
    public void Write_CreatesFindingsJson()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>());
        var path = Path.Combine(_outputDir, "findings.json");
        Assert.True(File.Exists(path));
        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(ArtifactWriter.SchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("findings").GetArrayLength());
    }

    [Fact]
    public void Write_CreatesReportMd()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>());
        var path = Path.Combine(_outputDir, "report.md");
        Assert.True(File.Exists(path));
        var content = File.ReadAllText(path);
        Assert.Contains("EIP Review Report", content);
        Assert.Contains("**Findings count:** 0", content);
        Assert.Contains("No findings.", content);
    }

    [Fact]
    public void Write_WithFindings_IncludesFindingsInJson()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "Test-1", Severity = Severity.Major, Rule = "TestRule",
                Message = "Problem found", File = "src/app.ts", Category = "Test",
                Line = 42, Suggestion = "Fix it"
            }
        };
        ArtifactWriter.Write(_outputDir, findings);
        var json = File.ReadAllText(Path.Combine(_outputDir, "findings.json"));
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement.GetProperty("findings");
        Assert.Equal(1, arr.GetArrayLength());
        var f = arr[0];
        Assert.Equal("Test-1", f.GetProperty("Id").GetString());
        Assert.Equal("Major", f.GetProperty("severity").GetString());
        Assert.Equal(42, f.GetProperty("Line").GetInt32());
    }

    [Fact]
    public void Write_WithFindings_ReportMdContainsFindingDetails()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "Sec-1", Severity = Severity.Blocker, Rule = "SecretScan",
                Message = "Secret detected", File = "config.yml", Category = "Security",
                Suggestion = "Remove it"
            }
        };
        ArtifactWriter.Write(_outputDir, findings);
        var report = File.ReadAllText(Path.Combine(_outputDir, "report.md"));
        Assert.Contains("**Findings count:** 1", report);
        Assert.Contains("SecretScan", report);
        Assert.Contains("config.yml", report);
        Assert.Contains("Remove it", report);
    }

    [Fact]
    public void Write_WithMetadata_IncludesMetadataInJson()
    {
        var meta = new ArtifactMetadata
        {
            RunId = "12345",
            Repository = "org/repo",
            PullRequestNumber = 99,
            Timestamp = new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc)
        };
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>(), meta);
        var json = File.ReadAllText(Path.Combine(_outputDir, "findings.json"));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("12345", doc.RootElement.GetProperty("runId").GetString());
        Assert.Equal("org/repo", doc.RootElement.GetProperty("repository").GetString());
        Assert.Equal(99, doc.RootElement.GetProperty("pullRequest").GetInt32());
    }

    [Fact]
    public void Write_WithRouting_CreatesRoutingJson()
    {
        var routing = new RoutingResult
        {
            SuggestedReviewers = new[]
            {
                new SuggestedReviewer { Login = "alice" },
                new SuggestedReviewer { Team = "@org/team-a" }
            }
        };
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>(), routing: routing);
        var path = Path.Combine(_outputDir, "routing.json");
        Assert.True(File.Exists(path));
        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(ArtifactWriter.SchemaVersion, doc.RootElement.GetProperty("schemaVersion").GetString());
        var reviewers = doc.RootElement.GetProperty("suggestedReviewers");
        Assert.Equal(2, reviewers.GetArrayLength());
    }

    [Fact]
    public void Write_WithoutRouting_DoesNotCreateRoutingJson()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>());
        var path = Path.Combine(_outputDir, "routing.json");
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Write_SchemaVersion_Is13()
    {
        Assert.Equal("1.6", ArtifactWriter.SchemaVersion);
    }

    [Fact]
    public void Write_WithEnhancedMetadata_IncludesNewFieldsInJson()
    {
        var outcomes = new[]
        {
            new PluginOutcome { Name = "SecretScan", Status = "success", FindingCount = 0, DurationMs = 50 },
            new PluginOutcome { Name = "PrRisk", Status = "failure", FindingCount = 1, DurationMs = 120 }
        };
        var meta = new ArtifactMetadata
        {
            RunId = "999",
            Repository = "org/repo",
            PullRequestNumber = 42,
            Timestamp = new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            ChangedFiles = new[] { "src/a.ts", "src/b.ts" },
            ChangedFileCount = 2,
            DiffLineCount = 150,
            BaseSha = "abc123",
            HeadSha = "def456",
            Branch = "feature/test",
            ExecutionDurationMs = 2500,
            PluginOutcomes = outcomes
        };
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>(), meta);
        var json = File.ReadAllText(Path.Combine(_outputDir, "findings.json"));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("abc123", root.GetProperty("baseSha").GetString());
        Assert.Equal("def456", root.GetProperty("headSha").GetString());
        Assert.Equal("feature/test", root.GetProperty("branch").GetString());
        Assert.Equal(2, root.GetProperty("changedFileCount").GetInt32());
        Assert.Equal(150, root.GetProperty("diffLineCount").GetInt32());
        Assert.Equal(2500, root.GetProperty("executionDurationMs").GetInt64());
        Assert.Equal(2, root.GetProperty("changedFiles").GetArrayLength());
        var po = root.GetProperty("pluginOutcomes");
        Assert.Equal(2, po.GetArrayLength());
        Assert.Equal("SecretScan", po[0].GetProperty("Name").GetString());
        Assert.Equal("success", po[0].GetProperty("Status").GetString());
    }

    [Fact]
    public void Write_WithPrRiskMetrics_IncludesPrRiskMetricsInJson()
    {
        var meta = new ArtifactMetadata
        {
            PrRiskMetrics = new PrRiskMetricsSummary
            {
                RiskScore = 73,
                RiskTier = "High",
                ActivePrRiskFindings = 4,
                TriggeredSignals = new[] { "PrRisk-RiskScore", "PrRisk-ConditionalLogic" },
                SignalCounts = new Dictionary<string, int> { ["PrRisk-RiskScore"] = 1, ["PrRisk-ConditionalLogic"] = 2 },
                ChangedFileCount = 12,
                DiffLineCount = 640,
                HasTestImpactGap = true
            }
        };

        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>(), meta);
        var json = File.ReadAllText(Path.Combine(_outputDir, "findings.json"));
        using var doc = JsonDocument.Parse(json);
        var metrics = doc.RootElement.GetProperty("prRiskMetrics");
        Assert.Equal(73, metrics.GetProperty("RiskScore").GetInt32());
        Assert.Equal("High", metrics.GetProperty("RiskTier").GetString());
        Assert.Equal(4, metrics.GetProperty("ActivePrRiskFindings").GetInt32());
        Assert.Equal(2, metrics.GetProperty("TriggeredSignals").GetArrayLength());
        Assert.True(metrics.GetProperty("HasTestImpactGap").GetBoolean());
    }

    [Fact]
    public void Write_WithSuppressedFinding_ReportMdShowsSuppressedCount()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "S1", Severity = Severity.Major, Rule = "SecretScan",
                Message = "Token", File = "a.ts", Category = "Sec",
                IsSuppressed = true, SuppressionReason = "test", SuppressionSource = "inline"
            },
            new Finding
            {
                Id = "A1", Severity = Severity.Minor, Rule = "PrRisk",
                Message = "Large PR", File = "b.ts", Category = "Risk"
            }
        };
        ArtifactWriter.Write(_outputDir, findings);
        var report = File.ReadAllText(Path.Combine(_outputDir, "report.md"));
        Assert.Contains("**Suppressed findings:** 1", report);
    }

    private static Finding Make(string id, string rule, string? plugin) => new()
    {
        Id = id, Severity = Severity.Major, Rule = rule,
        Message = "msg", File = "a.ts", Category = "Test", SourcePlugin = plugin
    };

    [Fact]
    public void FindingsJson_CarriesSourcePluginAndAdvisoryOnly_MatchingTheGate()
    {
        var advisoryPlugins = new HashSet<string> { "TestExpectation" };
        var findings = new[]
        {
            Make("D1", "SecretScan", "SecretScan"),
            Make("AI1", "AI-Review", AIPluginNames.AICodeReview),
            Make("C1", GateLogic.ConfigurationRule, null),
            Make("T1", "TestExpectation", "TestExpectation"),
            Make("H1", "HostRule", null)
        };
        ArtifactWriter.Write(_outputDir, findings, advisoryOnlyPluginNames: advisoryPlugins);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json")));
        var arr = doc.RootElement.GetProperty("findings");
        Assert.Equal(findings.Length, arr.GetArrayLength());
        for (var i = 0; i < findings.Length; i++)
        {
            var el = arr[i];
            if (findings[i].SourcePlugin == null)
                Assert.Equal(JsonValueKind.Null, el.GetProperty("sourcePlugin").ValueKind);
            else
                Assert.Equal(findings[i].SourcePlugin, el.GetProperty("sourcePlugin").GetString());
            Assert.Equal(!GateLogic.IsGating(findings[i], advisoryPlugins), el.GetProperty("advisoryOnly").GetBoolean());
        }
        Assert.False(arr[0].GetProperty("advisoryOnly").GetBoolean());
        Assert.True(arr[1].GetProperty("advisoryOnly").GetBoolean());
        Assert.True(arr[2].GetProperty("advisoryOnly").GetBoolean());
        Assert.True(arr[3].GetProperty("advisoryOnly").GetBoolean());
        Assert.False(arr[4].GetProperty("advisoryOnly").GetBoolean());
    }


    private static Finding FixFinding(string id, FindingFix? fix) => new()
    {
        Id = id, Severity = Severity.Minor, Rule = id, Message = "m", File = "src/app.ts", Category = "CustomRule", Line = fix?.StartLine, Fix = fix
    };

    [Fact]
    public void Write_FindingWithFix_HasAFixObject_AndOtherFindingsHaveNone()
    {
        var withFix = FixFinding("Custom-a", new FindingFix { StartLine = 4, EndLine = 4, ReplacementText = "  let a = 1;", Description = "Use let." });
        var without = FixFinding("Custom-b", null);

        ArtifactWriter.Write(_outputDir, new[] { withFix, without });

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json")));
        Assert.Equal("1.6", doc.RootElement.GetProperty("schemaVersion").GetString());
        var findings = doc.RootElement.GetProperty("findings");
        var fix = findings[0].GetProperty("fix");
        Assert.Equal(4, fix.GetProperty("startLine").GetInt32());
        Assert.Equal(4, fix.GetProperty("endLine").GetInt32());
        Assert.Equal("  let a = 1;", fix.GetProperty("replacementText").GetString());
        Assert.Equal("Use let.", fix.GetProperty("description").GetString());
        Assert.Equal("Custom-a", findings[0].GetProperty("Id").GetString());
        Assert.False(findings[1].TryGetProperty("fix", out _));
        Assert.Equal("Custom-b", findings[1].GetProperty("Id").GetString());
    }

    [Fact]
    public void Write_EmptyFixText_IsKept()
    {
        ArtifactWriter.Write(_outputDir, new[] { FixFinding("Custom-a", new FindingFix { StartLine = 2, EndLine = 2, ReplacementText = "" }) });

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json")));
        var fix = doc.RootElement.GetProperty("findings")[0].GetProperty("fix");
        Assert.Equal("", fix.GetProperty("replacementText").GetString());
        Assert.Equal(JsonValueKind.Null, fix.GetProperty("description").ValueKind);
    }

    [Fact]
    public void Write_WithoutFixes_AddsNoFixOrSuggestionsProperty()
    {
        ArtifactWriter.Write(_outputDir, new[] { FixFinding("Custom-b", null) }, new ArtifactMetadata { RunId = "1" });

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json")));
        Assert.False(doc.RootElement.TryGetProperty("suggestions", out _));
        Assert.False(doc.RootElement.GetProperty("findings")[0].TryGetProperty("fix", out _));
        Assert.Equal("1", doc.RootElement.GetProperty("runId").GetString());
    }

    [Fact]
    public void Write_SuggestionsEnabled_IsRecordedOnlyWhenTheMetadataSaysSo()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>(), new ArtifactMetadata { SuggestionsEnabled = true });
        using (var on = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json"))))
            Assert.True(on.RootElement.GetProperty("suggestions").GetProperty("enabled").GetBoolean());

        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>(), new ArtifactMetadata { SuggestionsEnabled = false });
        using var off = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "findings.json")));
        Assert.False(off.RootElement.TryGetProperty("suggestions", out _));
    }
}
