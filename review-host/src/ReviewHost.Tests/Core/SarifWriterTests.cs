using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class SarifWriterTests : IDisposable
{
    private readonly string _outputDir;

    public SarifWriterTests()
    {
        _outputDir = Path.Combine(Path.GetTempPath(), $"eip-sarif-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outputDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
    }

    private string OutputPath => Path.Combine(_outputDir, "results.sarif");

    [Fact]
    public void Write_EmptyFindings_ProducesValidSarif()
    {
        SarifWriter.Write(OutputPath, Array.Empty<Finding>(), "1.0.0");

        Assert.True(File.Exists(OutputPath));
        var json = File.ReadAllText(OutputPath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("2.1.0", doc.RootElement.GetProperty("version").GetString());
        Assert.True(doc.RootElement.TryGetProperty("$schema", out _));
        var runs = doc.RootElement.GetProperty("runs");
        Assert.Equal(1, runs.GetArrayLength());
        var run = runs[0];
        Assert.Equal("EIP", run.GetProperty("tool").GetProperty("driver").GetProperty("name").GetString());
        Assert.Equal(0, run.GetProperty("results").GetArrayLength());
    }

    [Fact]
    public void Write_WithFindings_ProducesCorrectResults()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "F1", Severity = Severity.Blocker, Rule = "SecretScan",
                Message = "Token found", File = "src/config.ts", Category = "Security",
                Line = 10, Suggestion = "Remove the token"
            },
            new Finding
            {
                Id = "F2", Severity = Severity.Minor, Rule = "TestExpectation",
                Message = "Missing tests", File = "src/app.ts", Category = "Quality"
            }
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");

        var json = File.ReadAllText(OutputPath);
        using var doc = JsonDocument.Parse(json);
        var run = doc.RootElement.GetProperty("runs")[0];
        var results = run.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());

        // First result: Blocker -> error
        var r1 = results[0];
        Assert.Equal("SecretScan", r1.GetProperty("ruleId").GetString());
        Assert.Equal("error", r1.GetProperty("level").GetString());
        Assert.StartsWith("Token found", r1.GetProperty("message").GetProperty("text").GetString());
        var loc = r1.GetProperty("locations")[0].GetProperty("physicalLocation");
        Assert.Equal("src/config.ts", loc.GetProperty("artifactLocation").GetProperty("uri").GetString());
        Assert.Equal(10, loc.GetProperty("region").GetProperty("startLine").GetInt32());
        // Suggestion is embedded in message text and properties (not in fixes, which requires artifactChanges)
        Assert.Contains("Suggestion: Remove the token", r1.GetProperty("message").GetProperty("text").GetString());
        Assert.False(r1.TryGetProperty("fixes", out _));
        Assert.Equal("Remove the token", r1.GetProperty("properties").GetProperty("eip/suggestion").GetString());

        // Second result: Minor -> warning, no line
        var r2 = results[1];
        Assert.Equal("TestExpectation", r2.GetProperty("ruleId").GetString());
        Assert.Equal("warning", r2.GetProperty("level").GetString());
    }

    [Fact]
    public void Write_SeverityMapping_IsCorrect()
    {
        var findings = new[]
        {
            MakeFinding("B", Severity.Blocker),
            MakeFinding("M", Severity.Major),
            MakeFinding("m", Severity.Minor),
            MakeFinding("I", Severity.Info)
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");

        Assert.Equal("error", results[0].GetProperty("level").GetString());   // Blocker
        Assert.Equal("error", results[1].GetProperty("level").GetString());   // Major
        Assert.Equal("warning", results[2].GetProperty("level").GetString()); // Minor
        Assert.Equal("note", results[3].GetProperty("level").GetString());    // Info
    }

    [Fact]
    public void Write_RuleDescriptors_DeduplicateByRuleId()
    {
        var findings = new[]
        {
            MakeFinding("1", Severity.Major, "SecretScan"),
            MakeFinding("2", Severity.Minor, "SecretScan"),
            MakeFinding("3", Severity.Info, "TestExpectation")
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var driver = doc.RootElement.GetProperty("runs")[0].GetProperty("tool").GetProperty("driver");
        var rules = driver.GetProperty("rules");
        Assert.Equal(2, rules.GetArrayLength()); // SecretScan + TestExpectation
    }

    [Fact]
    public void Write_WithFingerprint_IncludesPartialFingerprints()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "FP1", Severity = Severity.Major, Rule = "SecretScan",
                Message = "Token", File = "a.ts", Category = "Sec",
                Fingerprint = "abc123def456"
            }
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var r = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        var fp = r.GetProperty("partialFingerprints").GetProperty("eip/v1").GetString();
        Assert.Equal("abc123def456", fp);
    }

    [Fact]
    public void Write_WithoutFingerprint_OmitsPartialFingerprints()
    {
        var findings = new[]
        {
            new Finding
            {
                Id = "NF1", Severity = Severity.Info, Rule = "PrRisk",
                Message = "Some risk", File = "a.ts", Category = "Risk"
            }
        };

        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var r = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        Assert.False(r.TryGetProperty("partialFingerprints", out _));
    }

    [Fact]
    public void Write_ToolVersionMatchesInput()
    {
        SarifWriter.Write(OutputPath, Array.Empty<Finding>(), "1.0.0-custom");

        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var version = doc.RootElement.GetProperty("runs")[0]
            .GetProperty("tool").GetProperty("driver").GetProperty("version").GetString();
        Assert.Equal("1.0.0-custom", version);
    }

    [Fact]
    public void ArtifactWriter_Write_CreatesSarifFile()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>());

        var sarifPath = Path.Combine(_outputDir, "results.sarif");
        Assert.True(File.Exists(sarifPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(sarifPath));
        Assert.Equal("2.1.0", doc.RootElement.GetProperty("version").GetString());
    }

    private static Finding MakeFinding(string id, Severity severity, string rule = "TestRule")
    {
        return new Finding
        {
            Id = id, Severity = severity, Rule = rule,
            Message = $"Test {id}", File = "test.ts", Category = "Test"
        };
    }

    [Fact]
    public void Write_SourcePlugin_IsAResultProperty_WhenPresent()
    {
        var findings = new[]
        {
            new Finding { Id = "A", Severity = Severity.Minor, Rule = "SecretScan", Message = "m", File = "a.ts", Category = "Sec", SourcePlugin = "SecretScan", Suggestion = "fix" },
            new Finding { Id = "B", Severity = Severity.Info, Rule = "EIP-Config", Message = "m", File = "", Category = "Config" }
        };
        SarifWriter.Write(OutputPath, findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(OutputPath));
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");
        var props = results[0].GetProperty("properties");
        Assert.Equal("SecretScan", props.GetProperty("sourcePlugin").GetString());
        Assert.Equal("fix", props.GetProperty("eip/suggestion").GetString());
        Assert.False(results[1].TryGetProperty("properties", out _));
    }
}
