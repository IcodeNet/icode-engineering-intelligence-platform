using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class AiAuditBuilderTests
{
    private static AiCallRecord Usage(int? input = 12_000, int? output = 3_000, string status = "completed") => new()
    {
        Status = status,
        Provider = "stub-provider",
        Model = "gpt-test",
        PromptVersion = "review-v1",
        PromptSha256 = new string('a', 64),
        Usage = input == null && output == null ? null : new AiUsage(input, output),
        Truncated = true,
        Redactions = new AiRedactionCounts(1, 2, 3, 4)
    };

    private static Finding Ai(string id, double? confidence, string rule = "AI-Security") => new()
    {
        Id = id,
        Severity = Severity.Major,
        Rule = rule,
        Message = "m",
        File = "a.cs",
        Category = "Security",
        Confidence = confidence,
        SourcePlugin = AIPluginNames.AICodeReview
    };

    [Fact]
    public void Build_ASkippedCallWithAReason_CarriesTheReason_AndACompletedOneHasNone()
    {
        var skipped = AiAuditBuilder.Build(new AIConfig { Enabled = true }, Usage(null, null, AiAuditStatus.Skipped) with { Reason = AiAuditReasons.DiffRedactionTimedOut }, 0, 0);
        var completed = AiAuditBuilder.Build(new AIConfig { Enabled = true }, Usage(), 0, 0);

        Assert.Equal("skipped", skipped.Status);
        Assert.Equal("diff-redaction-timed-out", skipped.Reason);
        Assert.Null(completed.Reason);
        Assert.Null(AiAuditBuilder.Disabled.Reason);
    }

    [Fact]
    public void Disabled_IsTheDocumentedShape()
    {
        var audit = AiAuditBuilder.Build(new AIConfig { Enabled = false }, Usage(), 5, 1);

        Assert.False(audit.Enabled);
        Assert.Equal("disabled", audit.Status);
        Assert.Null(audit.Model);
        Assert.Null(audit.Provider);
        Assert.Null(audit.PromptSha256);
        Assert.Null(audit.InputTokens);
        Assert.Null(audit.EstimatedCost);
        Assert.Null(audit.Redactions);
        Assert.Null(audit.FindingsReturned);
        Assert.Null(audit.FindingsKept);
    }

    [Fact]
    public void RunSummary_WithoutAnAuditArgument_CarriesTheDisabledBlock()
    {
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true);
        var dir = Path.Combine(Path.GetTempPath(), $"eip-ai-{Guid.NewGuid():N}");
        try
        {
            RunSummaryWriter.Write(dir, summary);
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "run-summary.json")));
            Assert.Equal("1.13", doc.RootElement.GetProperty("SchemaVersion").GetString());
            var ai = doc.RootElement.GetProperty("Ai");
            Assert.False(ai.GetProperty("Enabled").GetBoolean());
            Assert.Equal("disabled", ai.GetProperty("Status").GetString());
            Assert.Equal(JsonValueKind.Null, ai.GetProperty("Model").ValueKind);
            Assert.Equal(JsonValueKind.Null, ai.GetProperty("InputTokens").ValueKind);
            Assert.Equal(JsonValueKind.Null, ai.GetProperty("EstimatedCost").ValueKind);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Build_WithUsage_CopiesTheFields()
    {
        var config = new AIConfig { Enabled = true, MinConfidence = 0.5 };
        var audit = AiAuditBuilder.Build(config, Usage(), returned: 4, belowMinConfidence: 1);

        Assert.True(audit.Enabled);
        Assert.Equal("completed", audit.Status);
        Assert.Equal("gpt-test", audit.Model);
        Assert.Equal("stub-provider", audit.Provider);
        Assert.Equal("review-v1", audit.PromptVersion);
        Assert.Equal(new string('a', 64), audit.PromptSha256);
        Assert.Equal(12_000, audit.InputTokens);
        Assert.Equal(3_000, audit.OutputTokens);
        Assert.True(audit.Truncated);
        Assert.Equal(new AiRedactionCounts(1, 2, 3, 4), audit.Redactions);
        Assert.Equal(4, audit.FindingsReturned);
        Assert.Equal(3, audit.FindingsKept);
        Assert.Equal(1, audit.FindingsBelowMinConfidence);
        Assert.Equal(0.5, audit.MinConfidence);
    }

    [Fact]
    public void Build_EnabledWithoutUsage_IsSkipped_OrFailedWhenThePluginFailed()
    {
        var config = new AIConfig { Enabled = true };

        var skipped = AiAuditBuilder.Build(config, null, 0, 0);
        Assert.True(skipped.Enabled);
        Assert.Equal("skipped", skipped.Status);
        Assert.Null(skipped.Model);
        Assert.Null(skipped.Redactions);

        var failed = AiAuditBuilder.Build(config, null, 0, 0, pluginFailed: true);
        Assert.Equal("failed", failed.Status);
    }

    [Fact]
    public void EstimatedCost_WithRates_IsTokensTimesRateOverOneMillion()
    {
        var config = new AIConfig { Enabled = true, CostPerMillionInputTokens = 2.50m, CostPerMillionOutputTokens = 10.00m };
        var audit = AiAuditBuilder.Build(config, Usage(12_000, 3_000), 0, 0);

        Assert.Equal(0.06m, audit.EstimatedCost);
        Assert.Equal("USD", audit.Currency);
    }

    [Fact]
    public void EstimatedCost_UsesTheConfiguredCurrency()
    {
        var config = new AIConfig { Enabled = true, CostPerMillionInputTokens = 2m, CostPerMillionOutputTokens = 8m, CostCurrency = "EUR" };
        var audit = AiAuditBuilder.Build(config, Usage(1_000_000, 500_000), 0, 0);

        Assert.Equal(6m, audit.EstimatedCost);
        Assert.Equal("EUR", audit.Currency);
    }

    [Fact]
    public void EstimatedCost_WithoutRates_IsNull_AndSoIsTheCurrency()
    {
        var audit = AiAuditBuilder.Build(new AIConfig { Enabled = true }, Usage(), 0, 0);

        Assert.Null(audit.EstimatedCost);
        Assert.Null(audit.Currency);
        Assert.Equal(12_000, audit.InputTokens);
    }

    [Fact]
    public void EstimatedCost_WithOneRateOnly_IsNull()
    {
        var onlyInput = new AIConfig { Enabled = true, CostPerMillionInputTokens = 2.50m };
        var onlyOutput = new AIConfig { Enabled = true, CostPerMillionOutputTokens = 10m };

        Assert.Null(AiAuditBuilder.Build(onlyInput, Usage(), 0, 0).EstimatedCost);
        Assert.Null(AiAuditBuilder.Build(onlyOutput, Usage(), 0, 0).EstimatedCost);
    }

    [Fact]
    public void EstimatedCost_WithoutReportedTokens_IsNull()
    {
        var config = new AIConfig { Enabled = true, CostPerMillionInputTokens = 2.50m, CostPerMillionOutputTokens = 10m };

        Assert.Null(AiAuditBuilder.Build(config, Usage(null, null), 0, 0).EstimatedCost);
        Assert.Null(AiAuditBuilder.EstimateCost(100, null, 1m, 1m));
    }

    [Fact]
    public void EstimateCost_RoundsToSixDecimalPlaces()
    {
        Assert.Equal(0.000003m, AiAuditBuilder.EstimateCost(1, 0, 3m, 0m));
        Assert.Equal(0.000001m, AiAuditBuilder.EstimateCost(1, 0, 1.4m, 0m));
    }

    [Fact]
    public void DropBelowMinConfidence_DropsOnlyAiFindingsBelowTheThreshold()
    {
        var findings = new List<Finding>
        {
            Ai("keep-high", 0.9),
            Ai("keep-equal", 0.7),
            Ai("drop-low", 0.69),
            Ai("drop-none", null),
            new() { Id = "det", Severity = Severity.Minor, Rule = "SecretScan", Message = "m", File = "a.cs", Category = "Security", Confidence = 0.1, SourcePlugin = "SecretScan" },
            new() { Id = "cfg", Severity = Severity.Info, Rule = "EIP-Config", Message = "m", File = "", Category = "Config" },
            Ai("failure", 1.0, rule: PluginRunner.PluginFailureRule) with { Confidence = null }
        };

        var kept = AiAuditBuilder.DropBelowMinConfidence(findings, 0.7, out var dropped);

        Assert.Equal(2, dropped);
        Assert.Equal(new[] { "keep-high", "keep-equal", "det", "cfg", "failure" }, kept.Select(f => f.Id).ToArray());
    }

    [Fact]
    public void DropBelowMinConfidence_ZeroKeepsEverything()
    {
        var findings = new List<Finding> { Ai("a", 0.0), Ai("b", null) };

        var kept = AiAuditBuilder.DropBelowMinConfidence(findings, 0, out var dropped);

        Assert.Equal(0, dropped);
        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void IsAiFinding_IsFalseForPluginFailureNotices()
    {
        Assert.True(AiAuditBuilder.IsAiFinding(Ai("a", 0.5)));
        Assert.False(AiAuditBuilder.IsAiFinding(Ai("f", 0.5, rule: PluginRunner.PluginFailureRule)));
        Assert.False(AiAuditBuilder.IsAiFinding(Ai("a", 0.5) with { SourcePlugin = "SecretScan" }));
    }

    [Fact]
    public void Build_CopiesAttemptsFormatFinishReasonAndValidationCounts_FromTheCall()
    {
        var call = Usage() with
        {
            Attempts = 3,
            ResponseFormat = "json-object",
            ResponseFormatFallback = true,
            FinishReason = "stop",
            OutputTruncated = false,
            Validation = new AiValidationCounts(1, 2, 3, 4, 5)
        };

        var audit = AiAuditBuilder.Build(new AIConfig { Enabled = true }, call, 4, 0);

        Assert.Equal(3, audit.Attempts);
        Assert.Equal("json-object", audit.ResponseFormat);
        Assert.True(audit.ResponseFormatFallback);
        Assert.Equal("stop", audit.FinishReason);
        Assert.False(audit.OutputTruncated);
        Assert.Equal(new AiValidationCounts(1, 2, 3, 4, 5), audit.Validation);
    }

    [Fact]
    public void Build_WithoutTheNewFields_LeavesThemNull_AndAFailedCallKeepsItsReason()
    {
        var plain = AiAuditBuilder.Build(new AIConfig { Enabled = true }, Usage(), 0, 0);
        var failed = AiAuditBuilder.Build(new AIConfig { Enabled = true }, Usage(null, null, AiAuditStatus.Failed) with { Reason = AiAuditReasons.ForHttpStatus(429) }, 0, 0);

        Assert.Null(plain.Attempts);
        Assert.Null(plain.ResponseFormat);
        Assert.Null(plain.ResponseFormatFallback);
        Assert.Null(plain.FinishReason);
        Assert.Null(plain.OutputTruncated);
        Assert.Null(plain.Validation);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("http-429", failed.Reason);
        Assert.Null(AiAuditBuilder.Disabled.Attempts);
        Assert.Null(AiAuditBuilder.Disabled.Validation);
    }
}
