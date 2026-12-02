using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>AI audit and redaction: a stub client stands in for the model, so no test makes a network call.</summary>
public class AiAuditTests
{
    // Built from two parts so that no complete key sits in the source.
    private static readonly string FakeKey = "AKIA" + "IOSFODNN7EXAMPLE";

    private static readonly IReadOnlyList<SecretPattern> Patterns = [new SecretPattern("aws-key", "AKIA[0-9A-Z]{16}")];

    private const string Reply = """
        {"findings": [
          {"rule": "AI-Security", "severity": "Major", "message": "m1", "file": "src/a.cs", "line": 3, "suggestion": "s", "category": "Security", "confidence": 0.9},
          {"rule": "AI-Style", "severity": "Minor", "message": "m2", "file": "src/b.cs", "line": 5, "suggestion": "s", "category": "Style", "confidence": 0.4}
        ]}
        """;

    private sealed class StubChatClient : IAiChatClient
    {
        public string ReplyText { get; init; } = Reply;
        public int? InputTokens { get; init; } = 1200;
        public int? OutputTokens { get; init; } = 300;
        public string Provider => "stub-provider";
        public Exception? Throw { get; init; }
        public int Calls { get; private set; }
        public string? LastDeployment { get; private set; }
        public string? LastSystemPrompt { get; private set; }
        public string? LastUserMessage { get; private set; }

        public AiChatResponse Complete(string deployment, string systemPrompt, string userMessage, int maxOutputTokens)
        {
            Calls++;
            LastDeployment = deployment;
            LastSystemPrompt = systemPrompt;
            LastUserMessage = userMessage;
            if (Throw != null)
                throw Throw;
            return new AiChatResponse(ReplyText, new AiUsage(InputTokens, OutputTokens));
        }
    }

    private static ReviewContext Context(string? body = null, string? title = null, LinkedWorkItemSummary? workItems = null, string? diff = null) => new()
    {
        RepoRoot = ".",
        UnifiedDiff = diff ?? "+++ b/src/a.cs\n+var x = 1;\n+++ b/src/b.cs\n+var y = 2;\n",
        PrTitle = title,
        PrBody = body,
        LinkedWorkItemSummary = workItems
    };

    private static IReadOnlyList<Finding> Review(ReviewContext context, StubChatClient stub, AIConfig? config = null, string deployment = "gpt-test") =>
        new AICodeReviewPlugin().Review(context, config ?? new AIConfig { Enabled = true }, deployment, Patterns, stub);

    [Fact]
    public void Review_RedactsASecretInThePrBody_BeforeTheModelSeesIt()
    {
        var stub = new StubChatClient();
        var context = Context(body: $"Rotate {FakeKey} and ask dev@acme-co.example to confirm.");

        Review(context, stub);

        Assert.DoesNotContain(FakeKey, stub.LastUserMessage);
        Assert.DoesNotContain("dev@acme-co.example", stub.LastUserMessage);
        Assert.Contains("[REDACTED:aws-key]", stub.LastUserMessage);
        Assert.Contains("[REDACTED:email]", stub.LastUserMessage);
        Assert.Equal(2, context.AiAudit.Call!.Redactions.PrBody);
    }

    [Fact]
    public void Review_RedactsASecretInTheTitleAndInWorkItemText_CountedBySource()
    {
        var stub = new StubChatClient();
        var workItems = new LinkedWorkItemSummary
        {
            Primary = [new WorkItemRef(7, $"Rotate {FakeKey}", "Task", "Active", null)],
            RecentComments = [new WorkItemCommentRef($"The old key was {FakeKey}", "alice", DateTimeOffset.UtcNow)]
        };
        var context = Context(title: $"fix: rotate {FakeKey}", workItems: workItems, diff: $"+++ b/src/a.cs\n+var key = \"{FakeKey}\";\n");

        Review(context, stub);

        Assert.DoesNotContain(FakeKey, stub.LastUserMessage);
        var counts = context.AiAudit.Call!.Redactions;
        Assert.Equal(1, counts.Diff);
        Assert.Equal(1, counts.PrTitle);
        Assert.Equal(0, counts.PrBody);
        Assert.Equal(2, counts.WorkItems);
    }

    [Fact]
    public void Review_RedactsBeforeTruncating_SoACutNeverLeavesPartOfASecret()
    {
        var stub = new StubChatClient();
        // The key starts 4090 characters in; the body is cut at 4096, so an unredacted cut would leave "AKIAI".
        var body = new string('x', 4090) + " " + FakeKey + " tail";
        var context = Context(body: body);

        Review(context, stub);

        Assert.DoesNotContain("AKIA", stub.LastUserMessage);
        Assert.True(context.AiAudit.Call!.Truncated);
        Assert.Equal(1, context.AiAudit.Call.Redactions.PrBody);
    }

    [Fact]
    public void BuildPrIntentSection_WithoutPatterns_LeavesTextAsWritten()
    {
        var context = Context(body: $"see {FakeKey}");
        Assert.Contains(FakeKey, AICodeReviewPlugin.BuildPrIntentSection(context, []));
    }

    [Fact]
    public void BuildPrIntentSection_WithPatterns_RedactsTheText()
    {
        var context = Context(body: $"see {FakeKey}");
        var intent = AICodeReviewPlugin.BuildPrIntentSection(context, [new SecretPattern("aws-access-key", "AKIA[0-9A-Z]{16}")]);
        Assert.DoesNotContain("AKIA", intent);
        Assert.Contains("[REDACTED:aws-access-key]", intent);
    }

    [Fact]
    public void Review_RedactionTimeoutInThePrBody_SendsOnlyTheMarkerAndCountsTheTimeout()
    {
        var stub = new StubChatClient();
        var hostileBody = new string('a', 60) + "!";
        var context = Context(body: hostileBody);
        IReadOnlyList<SecretPattern> patterns = [new SecretPattern("slow", "^(a|aa)+$")];

        new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "gpt-test", patterns, stub);

        Assert.Contains(SecretRedactionService.TimeoutMarker, stub.LastUserMessage);
        Assert.DoesNotContain("aaaa", stub.LastUserMessage);
        var counts = context.AiAudit.Call!.Redactions;
        Assert.Equal(1, counts.Timeouts);
        Assert.Equal(0, counts.Diff);
    }

    [Fact]
    public void Review_ADiffThatTimesOutInRedaction_SkipsTheCall_AndAuditsSkippedWithAReason()
    {
        var stub = new StubChatClient();
        var context = Context(diff: new string('a', 60) + "!");
        IReadOnlyList<SecretPattern> patterns = [new SecretPattern("slow", "^(a|aa)+$")];

        // The budget bounds the match, so the test does not wait for the two-second match timeout.
        var findings = new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "gpt-test", patterns, stub, TimeSpan.FromMilliseconds(150));

        Assert.Empty(findings);
        Assert.Equal(0, stub.Calls);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Skipped, call.Status);
        Assert.Equal(AiAuditReasons.DiffRedactionTimedOut, call.Reason);
        Assert.Equal("stub-provider", call.Provider);
        Assert.Equal("gpt-test", call.Model);
        Assert.Null(call.Usage);
        Assert.Equal(1, call.Redactions.Timeouts);
        Assert.Equal(0, call.Redactions.Diff);

        var audit = AiAuditBuilder.Build(new AIConfig { Enabled = true }, call, 0, 0);
        Assert.Equal("skipped", audit.Status);
        Assert.Equal("diff-redaction-timed-out", audit.Reason);
        Assert.Equal("stub-provider", audit.Provider);
        Assert.Null(audit.InputTokens);
        Assert.Null(audit.EstimatedCost);
    }

    [Fact]
    public void Review_AnExhaustedRedactionBudget_SkipsTheCall_WithoutSendingAnyText()
    {
        var stub = new StubChatClient();
        var context = Context(body: $"see {FakeKey}", title: "fix the build");

        var findings = new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "gpt-test", Patterns, stub, TimeSpan.Zero);

        Assert.Empty(findings);
        Assert.Equal(0, stub.Calls);
        Assert.Null(stub.LastUserMessage);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Skipped, call.Status);
        Assert.Equal(AiAuditReasons.DiffRedactionTimedOut, call.Reason);
        Assert.Equal(1, call.Redactions.Timeouts);
    }

    [Fact]
    public void BuildPrIntentSection_WithAnExhaustedBudget_ReplacesEveryTextWhole_AndCountsEachTimeout()
    {
        var workItems = new LinkedWorkItemSummary { Primary = [new WorkItemRef(7, $"Rotate {FakeKey}", "Task", "Active", null)] };
        var context = Context(body: $"see {FakeKey}", title: "fix the build", workItems: workItems);
        var tally = new AiRedactionTally();

        var intent = AICodeReviewPlugin.BuildPrIntentSection(context, Patterns, tally, new RedactionBudget(TimeSpan.Zero));

        Assert.DoesNotContain("AKIA", intent);
        Assert.DoesNotContain("fix the build", intent);
        Assert.DoesNotContain("Rotate", intent);
        Assert.Contains(SecretRedactionService.TimeoutMarker, intent);
        var counts = tally.ToCounts();
        Assert.Equal(0, counts.PrTitle);
        Assert.Equal(0, counts.PrBody);
        Assert.Equal(0, counts.WorkItems);
        // The title, the body and the three work-item texts (title, type, state) are each replaced whole and counted once.
        Assert.Equal(5, counts.Timeouts);
    }

    [Fact]
    public void Review_FillsTheAuditFromTheStubUsage()
    {
        var stub = new StubChatClient { InputTokens = 1200, OutputTokens = 300 };
        var context = Context();

        var findings = Review(context, stub, deployment: "gpt-test");

        Assert.Equal(1, stub.Calls);
        Assert.Equal("gpt-test", stub.LastDeployment);
        Assert.Equal(2, findings.Count);
        var usage = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Completed, usage.Status);
        Assert.Equal("gpt-test", usage.Model);
        Assert.Equal("stub-provider", usage.Provider);
        Assert.Equal(AICodeReviewPlugin.PromptVersion, usage.PromptVersion);
        Assert.Matches("^[0-9a-f]{64}$", usage.PromptSha256);
        Assert.Equal(1200, usage.Usage!.InputTokens);
        Assert.Equal(300, usage.Usage!.OutputTokens);
        Assert.False(usage.Truncated);
        Assert.Equal(new AiRedactionCounts(0, 0, 0, 0), usage.Redactions);
    }

    [Fact]
    public void Review_TruncatesTheDiffToTheBudget_AndSaysSo()
    {
        var stub = new StubChatClient();
        var context = Context(diff: "+++ b/src/a.cs\n" + string.Concat(Enumerable.Repeat("+var value = 1;\n", 4000)));
        // 0.0001 at the fallback rate allows about 40 input tokens, so the diff is cut to the 500-character floor.
        var config = new AIConfig { Enabled = true, CostBudgetPerRun = 0.0001m };

        Review(context, stub, config);

        Assert.True(context.AiAudit.Call!.Truncated);
        Assert.True(stub.LastUserMessage!.Length < 5000);
    }

    [Fact]
    public void Review_ADiffCutToTheBudget_IsRecordedAsALimit()
    {
        var stub = new StubChatClient();
        var context = Context(diff: "+++ b/src/a.cs\n" + string.Concat(Enumerable.Repeat("+var value = 1;\n", 4000)));

        Review(context, stub, new AIConfig { Enabled = true, CostBudgetPerRun = 0.0001m });

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("AI", limit.Area);
        Assert.Equal("truncated", limit.Kind);
        Assert.Contains("ai.costBudgetPerRun", limit.Detail);
        Assert.True(limit.Count > 0);
    }

    [Fact]
    public void Review_APrBodyCutToItsLengthLimit_IsRecordedAsALimit()
    {
        var stub = new StubChatClient();
        var context = Context(body: new string('x', 5000));

        Review(context, stub);

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("AI", limit.Area);
        Assert.Equal("truncated", limit.Kind);
        Assert.Contains("title, description or work-item text", limit.Detail);
    }

    [Fact]
    public void Review_WithNothingCut_RecordsNoLimit()
    {
        var context = Context(body: "A short description.");

        Review(context, new StubChatClient());

        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void Review_ADiffShorterThanTheTruncationFloor_DoesNotThrow()
    {
        var stub = new StubChatClient();
        var context = Context(diff: "+x\n");
        var config = new AIConfig { Enabled = true, CostBudgetPerRun = 0m };

        Review(context, stub, config);

        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public void Review_PolicyInputRateDrivesTheBudget()
    {
        // About 1,100 input tokens (diff and system prompt). At 0.01 per million tokens that costs far less than the budget; at 1,000 per million it costs more, so the diff is cut.
        var diff = "+++ b/src/a.cs\n" + string.Concat(Enumerable.Repeat("+var value = 1;\n", 200));
        var cheap = new StubChatClient();
        Review(Context(diff: diff), cheap, new AIConfig { Enabled = true, CostBudgetPerRun = 0.001m, CostPerMillionInputTokens = 0.01m });
        var expensive = new StubChatClient();
        var expensiveContext = Context(diff: diff);
        Review(expensiveContext, expensive, new AIConfig { Enabled = true, CostBudgetPerRun = 0.001m, CostPerMillionInputTokens = 1000m });

        Assert.Contains(diff.TrimEnd(), cheap.LastUserMessage);
        Assert.True(expensiveContext.AiAudit.Call!.Truncated);
    }

    [Fact]
    public void PromptHash_DoesNotDependOnPrContent_ButChangesWithThePrompt()
    {
        var first = Context(body: "one", diff: "+a\n");
        var second = Context(body: "two", title: "another", diff: "+b\n+c\n");
        Review(first, new StubChatClient());
        Review(second, new StubChatClient());
        Assert.Equal(first.AiAudit.Call!.PromptSha256, second.AiAudit.Call!.PromptSha256);

        var overridden = Context();
        Review(overridden, new StubChatClient(), new AIConfig { Enabled = true, SystemPrompt = "Review for naming only." });
        Assert.NotEqual(first.AiAudit.Call.PromptSha256, overridden.AiAudit.Call!.PromptSha256);
        Assert.Matches("^[0-9a-f]{64}$", overridden.AiAudit.Call.PromptSha256);
    }

    [Fact]
    public void Review_AFailedCall_RecordsFailedWithoutTokens_AndReturnsNoFindings()
    {
        var stub = new StubChatClient { Throw = new InvalidOperationException("request to https://private-endpoint.example failed") };
        var context = Context(body: $"uses {FakeKey}");

        var findings = Review(context, stub);

        Assert.Empty(findings);
        var usage = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, usage.Status);
        Assert.Null(usage.Usage);
        Assert.Equal(1, usage.Redactions.PrBody);
        Assert.DoesNotContain("private-endpoint", JsonSerializer.Serialize(usage));
    }

    [Fact]
    public void Review_AResponseWithoutUsage_RecordsNullTokens()
    {
        var context = Context();
        Review(context, new StubChatClient { InputTokens = null, OutputTokens = null });
        Assert.Null(context.AiAudit.Call!.Usage!.InputTokens);
        Assert.Null(context.AiAudit.Call.Usage.OutputTokens);
    }

    [Fact]
    public void EndToEnd_StubReview_MinConfidenceAndAuditBlock()
    {
        var stub = new StubChatClient { InputTokens = 12_000, OutputTokens = 3_000 };
        var context = Context(body: $"uses {FakeKey}");
        var config = new AIConfig
        {
            Enabled = true,
            MinConfidence = 0.7,
            CostPerMillionInputTokens = 2.50m,
            CostPerMillionOutputTokens = 10.00m
        };

        var findings = Review(context, stub, config).Select(f => f with { SourcePlugin = AIPluginNames.AICodeReview }).ToList();
        var returned = findings.Count(AiAuditBuilder.IsAiFinding);
        var kept = AiAuditBuilder.DropBelowMinConfidence(findings, config.MinConfidence, out var dropped);
        var audit = AiAuditBuilder.Build(config, context.AiAudit.Call, returned, dropped);

        Assert.Single(kept);
        Assert.Equal(0.9, kept[0].Confidence);
        Assert.Equal(2, audit.FindingsReturned);
        Assert.Equal(1, audit.FindingsKept);
        Assert.Equal(1, audit.FindingsBelowMinConfidence);
        Assert.Equal(0.06m, audit.EstimatedCost);

        var summary = RunSummaryWriter.Build(kept, null, gatePassed: true, ai: audit);
        var dir = Path.Combine(Path.GetTempPath(), $"eip-ai-{Guid.NewGuid():N}");
        try
        {
            RunSummaryWriter.Write(dir, summary);
            var text = File.ReadAllText(Path.Combine(dir, "run-summary.json"));
            using var doc = JsonDocument.Parse(text);
            var ai = doc.RootElement.GetProperty("Ai");
            Assert.True(ai.GetProperty("Enabled").GetBoolean());
            Assert.Equal("completed", ai.GetProperty("Status").GetString());
            Assert.Equal("stub-provider", ai.GetProperty("Provider").GetString());
            Assert.Equal("gpt-test", ai.GetProperty("Model").GetString());
            Assert.Equal(AICodeReviewPlugin.PromptVersion, ai.GetProperty("PromptVersion").GetString());
            Assert.Matches("^[0-9a-f]{64}$", ai.GetProperty("PromptSha256").GetString()!);
            Assert.Equal(12_000, ai.GetProperty("InputTokens").GetInt32());
            Assert.Equal(3_000, ai.GetProperty("OutputTokens").GetInt32());
            Assert.Equal(0.06m, ai.GetProperty("EstimatedCost").GetDecimal());
            Assert.Equal("USD", ai.GetProperty("Currency").GetString());
            Assert.False(ai.GetProperty("Truncated").GetBoolean());
            Assert.Equal(1, ai.GetProperty("Redactions").GetProperty("PrBody").GetInt32());
            Assert.Equal(2, ai.GetProperty("FindingsReturned").GetInt32());
            Assert.Equal(1, ai.GetProperty("FindingsKept").GetInt32());
            Assert.DoesNotContain(FakeKey, text);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
