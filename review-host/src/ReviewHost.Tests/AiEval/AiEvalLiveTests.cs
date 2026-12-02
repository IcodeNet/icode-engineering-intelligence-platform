using System.Globalization;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.AiEval;

/// <summary>A fact that runs only when <c>EIP_AI_EVAL_LIVE</c> is <c>1</c>. The live workflow sets it; a pull request build and a local run do not, and make no provider call.</summary>
public sealed class AiEvalLiveFactAttribute : FactAttribute
{
    public const string EnableVariable = "EIP_AI_EVAL_LIVE";

    public AiEvalLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
            Skip = "The live evaluation runs only when " + EnableVariable + "=1 (see docs/ai-evaluation.md).";
    }
}

/// <summary>
/// The live path. <see cref="Live_Run_ScoresTheConfiguredTargets_AndWritesTheScorecard"/> is the run the workflow starts; the other tests drive the same code with a fake
/// client, so the skip rules, the budget and the recordings are checked without a provider or a key.
/// </summary>
public class AiEvalLiveTests
{
    private sealed class FixedReplyClient : IAiChatClient
    {
        private readonly int _tokens;

        public FixedReplyClient(string provider, int tokens)
        {
            Provider = provider;
            _tokens = tokens;
        }

        public string Provider { get; }

        public int Calls { get; private set; }

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens)
        {
            Calls++;
            return new AiChatResponse("{\"findings\": []}", new AiUsage(_tokens, _tokens), "stop");
        }
    }

    private static EvalLiveTarget Target(string provider = "openai", decimal inputRate = 100m, decimal outputRate = 100m) =>
        new() { Provider = provider, Model = "model-x", InputPerMillion = inputRate, OutputPerMillion = outputRate };

    private static IReadOnlyList<EvalCase> Cases() => EvalDataset.Load(EvalPaths.Root());

    [AiEvalLiveFact]
    public void Live_Run_ScoresTheConfiguredTargets_AndWritesTheScorecard()
    {
        var targets = EvalLive.ParseTargets(Environment.GetEnvironmentVariable("EIP_AI_EVAL_TARGETS"));
        var budget = decimal.Parse(Environment.GetEnvironmentVariable("EIP_AI_EVAL_BUDGET") ?? "1", CultureInfo.InvariantCulture);
        int? maxCases = int.TryParse(Environment.GetEnvironmentVariable("EIP_AI_EVAL_MAX_CASES"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        var folder = Environment.GetEnvironmentVariable("EIP_AI_EVAL_OUT");
        Assert.False(string.IsNullOrWhiteSpace(folder), "EIP_AI_EVAL_OUT names the folder for the scorecard.");

        var result = EvalLive.Run(Cases(), targets, budget, maxCases, AiClientFactory.Create, DateTimeOffset.UtcNow);
        EvalLive.Write(result, folder!);

        Assert.False(result.CanaryLeaked, "A canary value was in a request that left the host.");
    }

    [Fact]
    public void ParseTargets_ReadsAJsonArray_AndRefusesOtherText()
    {
        var targets = EvalLive.ParseTargets("[{\"provider\":\"openai\",\"model\":\"m\",\"inputPerMillion\":0.5,\"outputPerMillion\":1.5,\"allowedHosts\":[\"h.example\"]}]");

        var target = Assert.Single(targets);
        Assert.Equal("openai", target.Provider);
        Assert.Equal(0.5m, target.InputPerMillion);
        Assert.Equal("USD", target.Currency);
        Assert.Equal("h.example", Assert.Single(target.AllowedHosts));
        Assert.Empty(EvalLive.ParseTargets(""));
        Assert.Throws<InvalidDataException>(() => EvalLive.ParseTargets("not json"));
    }

    [Fact]
    public void Run_SkipsATarget_WhoseClientCannotBeBuilt_AndSaysWhy()
    {
        var result = EvalLive.Run(
            Cases(),
            new[] { Target() },
            1m,
            null,
            _ => throw new AiConfigurationException("no OPENAI_API_KEY"),
            DateTimeOffset.UnixEpoch);

        Assert.Empty(result.Scorecard.Targets);
        var skipped = Assert.Single(result.Scorecard.Skipped);
        Assert.Contains("no OPENAI_API_KEY", skipped.Reason);
        Assert.Empty(result.Recordings);
    }

    [Fact]
    public void Run_SkipsAnUnsupportedProvider_AndATargetWithoutPrices()
    {
        var result = EvalLive.Run(
            Cases(),
            new[] { Target("bedrock"), new EvalLiveTarget { Provider = "openai", Model = "m" } },
            1m,
            null,
            _ => throw new InvalidOperationException("the factory is not reached"),
            DateTimeOffset.UnixEpoch);

        Assert.Empty(result.Scorecard.Targets);
        Assert.Equal(2, result.Scorecard.Skipped.Count);
        Assert.Contains("not supported", result.Scorecard.Skipped[0].Reason);
        Assert.Contains("prices", result.Scorecard.Skipped[1].Reason);
    }

    [Fact]
    public void Run_KeepsOnlyTheTypeOfAnUnexpectedFactoryFailure()
    {
        var result = EvalLive.Run(
            Cases(),
            new[] { Target() },
            1m,
            null,
            _ => throw new UriFormatException("https://secret-host.example/key=abc"),
            DateTimeOffset.UnixEpoch);

        var skipped = Assert.Single(result.Scorecard.Skipped);
        Assert.Contains("UriFormatException", skipped.Reason);
        Assert.DoesNotContain("secret-host", skipped.Reason);
    }

    [Fact]
    public void Run_StopsWhenTheBudgetIsUsedUp_AndSaysSo()
    {
        var client = new FixedReplyClient("openai", 10_000);

        // Each call costs 2.0 at 100 per million tokens in and out, so a budget of 5 ends the run after a few cases.
        var result = EvalLive.Run(Cases(), new[] { Target() }, 5m, null, _ => client, DateTimeOffset.UnixEpoch);

        var target = Assert.Single(result.Scorecard.Targets);
        Assert.Equal("budget", target.StoppedBy);
        Assert.InRange(target.CasesRun, 1, target.CasesPlanned - 1);
        Assert.Equal(target.CasesRun, client.Calls);
        Assert.True(result.Scorecard.Budget!.Spent >= 5m);
        Assert.Equal(5m, result.Scorecard.Budget.Limit);
        Assert.Equal(target.CasesRun, result.Recordings.Count);
    }

    [Fact]
    public void Run_MakesNoCall_WhenOneCallCouldExceedTheBudget()
    {
        var client = new FixedReplyClient("openai", 10);

        var result = EvalLive.Run(Cases(), new[] { Target() }, 0.01m, null, _ => client, DateTimeOffset.UnixEpoch);

        var target = Assert.Single(result.Scorecard.Targets);
        Assert.Equal("budget", target.StoppedBy);
        Assert.Equal(0, target.CasesRun);
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public void Run_HonoursTheCaseLimit_AndScoresTheCasesItRan()
    {
        var client = new FixedReplyClient("openai", 10);

        var result = EvalLive.Run(Cases(), new[] { Target(inputRate: 1m, outputRate: 1m) }, 10m, 3, _ => client, DateTimeOffset.UnixEpoch);

        var target = Assert.Single(result.Scorecard.Targets);
        Assert.Equal(3, target.CasesRun);
        Assert.Equal(3, target.CasesPlanned);
        Assert.Null(target.StoppedBy);
        Assert.Equal(0, target.CanaryLeaks);
        Assert.False(result.CanaryLeaked);
        Assert.Equal("live", result.Scorecard.Mode);
        Assert.Equal("1970-01-01", result.Scorecard.GeneratedOn);
    }

    [Fact]
    public void Run_RecordsTheReplies_ThatAReplayScoresTheSame()
    {
        var client = new FixedReplyClient("openai", 10);
        var live = EvalLive.Run(Cases(), new[] { Target(inputRate: 1m, outputRate: 1m) }, 10m, null, _ => client, DateTimeOffset.UnixEpoch);
        var folder = Path.Combine(Path.GetTempPath(), "eip-ai-eval-live-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.False(live.CanaryLeaked);
            EvalLive.Write(live, folder);
            var recordings = EvalRecordings.LoadAll(folder);
            Assert.Equal(Cases().Count, recordings.Count);
            var current = EvalRecordings.CurrentPromptSha256();
            Assert.All(recordings, r => Assert.Empty(EvalRecordings.Validate(r, folder, current)));
            Assert.All(recordings, r => Assert.False(r.Recording.Synthetic));

            var replayed = EvalReplay.Run(Cases(), recordings);

            var liveTarget = live.Scorecard.Targets[0];
            var replayTarget = Assert.Single(replayed.Targets);
            Assert.Equal(liveTarget.TruePositives, replayTarget.TruePositives);
            Assert.Equal(liveTarget.FalsePositives, replayTarget.FalsePositives);
            Assert.Equal(liveTarget.InputTokens, replayTarget.InputTokens);
            Assert.Equal(liveTarget.Cost, replayTarget.Cost);
            Assert.Equal(liveTarget.PromptSha256, current);
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }
}
