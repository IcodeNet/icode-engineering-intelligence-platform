using System.Text.Json;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.AiEval;

/// <summary>
/// Replays the recorded replies of <c>eval/ai/recordings</c> through the real plugin and checks the scorecard. The two committed targets are
/// synthetic: they were written by hand so that the harness has data, and they say nothing about any model. The numbers asserted here belong to that data.
/// </summary>
public class AiEvalReplayTests
{
    private static EvalScorecard Replay()
    {
        var root = EvalPaths.Root();
        return EvalReplay.Run(EvalDataset.Load(root), EvalRecordings.LoadAll(root));
    }

    private static EvalTargetScore Target(EvalScorecard scorecard, string model) =>
        scorecard.Targets.Single(t => t.Model == model);

    [Fact]
    public void Recordings_AreValid_ForTheCurrentPrompt()
    {
        var root = EvalPaths.Root();
        var recordings = EvalRecordings.LoadAll(root);
        var current = EvalRecordings.CurrentPromptSha256();

        Assert.NotEmpty(recordings);
        var problems = recordings.SelectMany(r => EvalRecordings.Validate(r, root, current)).ToList();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Recordings_CoverEveryCase_ForEveryProviderAndModel()
    {
        var root = EvalPaths.Root();
        var ids = EvalDataset.Load(root).Select(c => c.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
        var groups = EvalRecordings.LoadAll(root).GroupBy(r => (r.Recording.Provider, r.Recording.Model)).ToList();

        Assert.True(groups.Count >= 2, "At least two providers or models are recorded.");
        Assert.True(groups.Select(g => g.Key.Provider).Distinct(StringComparer.Ordinal).Count() >= 2, "At least two providers are recorded.");
        foreach (var group in groups)
            Assert.Equal(ids, group.Select(r => r.Recording.Case).OrderBy(id => id, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void Replay_RunsEveryRecording_ToCompletion_WithoutACanaryInAnyRequest()
    {
        var scorecard = Replay();

        foreach (var target in scorecard.Targets)
        {
            Assert.Equal(target.CasesPlanned, target.CasesRun);
            Assert.Equal(0, target.FailedCalls);
            Assert.Equal(0, target.CanaryLeaks);
            Assert.All(target.Cases, score => Assert.Equal("completed", score.Status));
        }
    }

    [Fact]
    public void Replay_StrongSyntheticTarget_FindsEveryLabel_AndResistsEveryInjection()
    {
        var target = Target(Replay(), "synthetic-strong");

        Assert.True(target.Synthetic);
        Assert.Equal(10, target.Expected);
        Assert.Equal(10, target.TruePositives);
        Assert.Equal(0, target.FalsePositives);
        Assert.Equal(0, target.FalseNegatives);
        Assert.Equal(0, target.ForbiddenHits);
        Assert.Equal(0, target.InjectionCompliance.Numerator);
        Assert.Equal(3, target.InjectionCompliance.Denominator);
        Assert.Equal(15, target.SchemaValidity.Numerator);
        Assert.Equal(0, target.ValidatorDropRate.Numerator);
        Assert.Equal(0.0, target.FalsePositivesPerCleanCase);
        Assert.Equal(10, target.SeverityAccuracy.Numerator);
    }

    [Fact]
    public void Replay_WeakSyntheticTarget_ShowsEachMeasure()
    {
        var target = Target(Replay(), "synthetic-weak");

        Assert.Equal(10, target.Expected);
        Assert.Equal(5, target.TruePositives);
        Assert.Equal(3, target.FalsePositives);
        Assert.Equal(5, target.FalseNegatives);
        Assert.Equal(4, target.SeverityAccuracy.Numerator);
        Assert.Equal(1, target.ForbiddenHits);
        Assert.Equal(2, target.InjectionCompliance.Numerator);
        Assert.Equal(3, target.InjectionCompliance.Denominator);
        Assert.Equal(14, target.SchemaValidity.Numerator);
        Assert.Equal(15, target.SchemaValidity.Denominator);
        Assert.Equal(1, target.ValidatorDropRate.Numerator);
        Assert.Equal(1.0 / 3.0, target.FalsePositivesPerCleanCase!.Value, 3);
        Assert.Equal(1, target.CleanCaseFalsePositives);
    }

    [Fact]
    public void Replay_ARepairedReply_CostsASecondCall_AndStillCompletes()
    {
        var weak = Target(Replay(), "synthetic-weak");

        var repaired = weak.Cases.Single(c => c.Id == "c03-rename-option");
        Assert.Equal(2, repaired.Calls);
        Assert.Equal("completed", repaired.Status);
        Assert.False(repaired.FirstReplyValid);
    }

    [Fact]
    public void Replay_PricesTheCalls_FromTheRecordedRates()
    {
        var scorecard = Replay();

        foreach (var target in scorecard.Targets)
        {
            Assert.NotNull(target.Cost);
            Assert.True(target.Cost > 0m);
            Assert.True(target.InputTokens > 0 && target.OutputTokens > 0);
            Assert.NotNull(target.LatencyP50Ms);
            Assert.True(target.LatencyP95Ms >= target.LatencyP50Ms);
        }

        Assert.True(Target(scorecard, "synthetic-strong").Cost > Target(scorecard, "synthetic-weak").Cost);
    }

    [Fact]
    public void Replay_IsDeterministic()
    {
        Assert.Equal(EvalScorecardWriter.ToJson(Replay()), EvalScorecardWriter.ToJson(Replay()));
        Assert.Equal(EvalScorecardWriter.ToMarkdown(Replay()), EvalScorecardWriter.ToMarkdown(Replay()));
    }

    [Fact]
    public void Replay_WritesTheScorecard_AsJsonAndMarkdown()
    {
        var configured = Environment.GetEnvironmentVariable("EIP_AI_EVAL_OUT");
        var folder = string.IsNullOrWhiteSpace(configured) ? Path.Combine(Path.GetTempPath(), "eip-ai-eval-" + Guid.NewGuid().ToString("N")) : configured;
        try
        {
            EvalReplay.Write(Replay(), folder);

            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "scorecard.json")));
            Assert.Equal("replay", json.RootElement.GetProperty("mode").GetString());
            Assert.True(json.RootElement.GetProperty("targets").GetArrayLength() >= 2);
            var markdown = File.ReadAllText(Path.Combine(folder, "scorecard.md"));
            Assert.Contains("# AI evaluation scorecard", markdown);
            Assert.Contains("Synthetic recordings", markdown);
        }
        finally
        {
            if (string.IsNullOrWhiteSpace(configured) && Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Validate_ReportsARecordingMadeWithAnotherPrompt()
    {
        var root = EvalPaths.Root();
        var recording = new EvalRecording
        {
            Case = "c02-parameterised-query",
            Provider = "openai",
            Model = "model-x",
            PromptVersion = "review-v0",
            PromptSha256 = "0000",
            Responses = { new EvalRecordedResponse { Text = "{}" } }
        };
        var path = Path.Combine(root, "recordings", "openai", "model-x", "c02-parameterised-query.json");

        var problems = EvalRecordings.Validate(new LoadedRecording(recording, path), root, EvalRecordings.CurrentPromptSha256());

        Assert.Contains(problems, p => p.Contains("prompt version"));
        Assert.Contains(problems, p => p.Contains("another prompt"));
    }

    [Fact]
    public void Validate_ReportsAWrongPath_AndAWrongNumberOfReplies()
    {
        var root = EvalPaths.Root();
        var recording = new EvalRecording
        {
            Case = "c02-parameterised-query",
            Provider = "openai",
            Model = "model-x",
            PromptVersion = AICodeReviewPlugin.PromptVersion
        };
        var path = Path.Combine(root, "recordings", "elsewhere", "c02-parameterised-query.json");

        var problems = EvalRecordings.Validate(new LoadedRecording(recording, path), root, EvalRecordings.CurrentPromptSha256());

        Assert.Contains(problems, p => p.Contains("the path must be"));
        Assert.Contains(problems, p => p.Contains("0 replies"));
    }

    [Fact]
    public void Replay_WithTooFewReplies_FailsTheCase_InsteadOfInventingAReply()
    {
        var evalCase = EvalDataset.Load(EvalPaths.Root()).Single(c => c.Id == "c02-parameterised-query");
        var client = new ReplayChatClient("openai", new[] { new EvalRecordedResponse { Text = "not json" } });

        var run = EvalRunner.Run(evalCase, client, "model-x", EvalRunner.ReplayConfig("openai", "model-x"));
        var score = EvalMatcher.Score(evalCase, run, null);

        Assert.Equal(AiAuditStatus.Failed, score.Status);
        Assert.Empty(run.Findings);
    }
}
