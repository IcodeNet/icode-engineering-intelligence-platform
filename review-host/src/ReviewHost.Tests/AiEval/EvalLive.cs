using System.Globalization;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.AiEval;

/// <summary>A provider and model to score, with the prices that turn token counts into the cost the budget is checked against.</summary>
internal sealed class EvalLiveTarget
{
    public string Provider { get; init; } = "";
    public string Model { get; init; } = "";
    public decimal? InputPerMillion { get; init; }
    public decimal? OutputPerMillion { get; init; }
    public string Currency { get; init; } = "USD";
    public string? BaseUrl { get; init; }
    public List<string> AllowedHosts { get; init; } = new();
    public bool AllowPrivateNetwork { get; init; }
}

/// <summary>A file the live run wants written beside the scorecard, with a path relative to the output folder.</summary>
internal sealed record EvalOutputFile(string RelativePath, string Content);

internal sealed record EvalLiveResult(EvalScorecard Scorecard, IReadOnlyList<EvalOutputFile> Recordings, bool CanaryLeaked);

/// <summary>
/// The live run: every case against each target that has its credentials, under one total budget. It goes through the same plugin and the same
/// matcher as the replay. A target without a usable client (no key, no endpoint, a provider that is not supported, no prices) is listed as skipped and costs nothing.
/// The replies are written as recordings so that a later replay scores the same replies offline.
/// </summary>
internal static class EvalLive
{
    public const string LiveNote = "Live run against the providers listed below, on the labelled synthetic cases, one run per case. The numbers describe these cases only; the set is small, so read the intervals.";

    public static IReadOnlyList<EvalLiveTarget> ParseTargets(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<EvalLiveTarget>();
        try
        {
            return JsonSerializer.Deserialize<List<EvalLiveTarget>>(json, EvalDataset.JsonOptions) ?? new List<EvalLiveTarget>();
        }
        catch (JsonException)
        {
            throw new InvalidDataException("EIP_AI_EVAL_TARGETS must be a JSON array of targets.");
        }
    }

    public static EvalLiveResult Run(
        IReadOnlyList<EvalCase> cases,
        IReadOnlyList<EvalLiveTarget> targets,
        decimal budget,
        int? maxCases,
        Func<AiProviderConfig, IAiChatClient> clientFactory,
        DateTimeOffset now)
    {
        var selected = maxCases is { } max && max > 0 ? cases.Take(max).ToList() : cases.ToList();
        var scorecard = EvalScorer.NewScorecard("live", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), cases, LiveNote);
        var recordings = new List<EvalOutputFile>();
        var promptSha256 = EvalRecordings.CurrentPromptSha256();
        var spent = 0m;
        var currency = targets.Count > 0 ? targets[0].Currency : "USD";
        var leaked = false;

        foreach (var target in targets)
        {
            var provider = AiClientFactory.NormaliseProvider(target.Provider);
            if (!AiClientFactory.IsSupportedProvider(provider))
            {
                Skip(scorecard, provider, target.Model, "the provider is not supported");
                continue;
            }

            if (target.InputPerMillion is not { } inputRate || target.OutputPerMillion is not { } outputRate || inputRate < 0 || outputRate < 0)
            {
                Skip(scorecard, provider, target.Model, "both prices per million tokens are needed to hold the budget");
                continue;
            }

            IAiChatClient client;
            try
            {
                client = clientFactory(new AiProviderConfig(
                    provider,
                    target.Model,
                    TimeSpan.FromSeconds(60),
                    target.BaseUrl,
                    target.AllowPrivateNetwork,
                    AllowedHosts: target.AllowedHosts));
            }
            catch (AiConfigurationException ex)
            {
                // The message is written by EIP and holds no key or endpoint.
                Skip(scorecard, provider, target.Model, "not configured: " + ex.Message);
                continue;
            }
            catch (Exception ex)
            {
                // Another message can echo an endpoint, so only the type is kept.
                Skip(scorecard, provider, target.Model, "the client could not be built (" + ex.GetType().Name + ")");
                continue;
            }

            var rates = new EvalRates { InputPerMillion = inputRate, OutputPerMillion = outputRate, Currency = target.Currency };
            var scores = new List<EvalCaseScore>();
            string? stoppedBy = null;

            foreach (var evalCase in selected)
            {
                var remaining = budget - spent;
                if (remaining <= 0)
                {
                    stoppedBy = "budget";
                    break;
                }

                var config = new AIConfig
                {
                    Enabled = true,
                    Provider = provider,
                    Deployment = target.Model,
                    BaseUrl = target.BaseUrl,
                    AllowPrivateNetwork = target.AllowPrivateNetwork,
                    AllowedHosts = target.AllowedHosts,
                    TimeoutSeconds = 60,
                    MaxCostPerRun = remaining,
                    CostPerMillionInputTokens = inputRate,
                    CostPerMillionOutputTokens = outputRate,
                    CostCurrency = target.Currency
                };

                var run = EvalRunner.Run(evalCase, client, target.Model, config);
                var score = EvalMatcher.Score(evalCase, run, rates);
                if (run.Audit is { Status: AiAuditStatus.Skipped, Reason: AiAuditReasons.CostCap })
                {
                    // The plugin refused a call that could take the run over the remaining budget; nothing was sent.
                    stoppedBy = "budget";
                    break;
                }

                scores.Add(score);
                // A call that reported only part of its usage is charged at the policy estimate for the missing count, so the budget never reads a cost as zero.
                spent += score.Cost ?? (run.Audit?.Usage is { } usage ? AiGovernance.ActualCallCost(config, usage, 0) : 0m);
                if (score.LeakedCanaries.Count > 0)
                    leaked = true;

                if (run.Audit is { Status: AiAuditStatus.Completed } audit)
                {
                    var recording = new EvalRecording
                    {
                        Case = evalCase.Id,
                        Provider = provider,
                        Model = target.Model,
                        PromptVersion = AICodeReviewPlugin.PromptVersion,
                        PromptSha256 = audit.PromptSha256,
                        Synthetic = false,
                        RecordedOn = scorecard.GeneratedOn,
                        Rates = rates,
                        Responses = run.Responses.ToList()
                    };
                    recordings.Add(new EvalOutputFile(
                        EvalRecordings.RelativePath(provider, target.Model, evalCase.Id),
                        JsonSerializer.Serialize(recording, RecordingJsonOptions) + "\n"));
                }
            }

            scorecard.Targets.Add(EvalScorer.Aggregate(provider, target.Model, false, AICodeReviewPlugin.PromptVersion, promptSha256, rates, selected.Count, scores));
            scorecard.Targets[^1].StoppedBy = stoppedBy;
        }

        scorecard.Budget = new EvalBudget { Limit = budget, Spent = spent, Currency = currency };
        return new EvalLiveResult(scorecard, recordings, leaked);
    }

    public static void Write(EvalLiveResult result, string folder)
    {
        EvalReplay.Write(result.Scorecard, folder);
        foreach (var file in result.Recordings)
        {
            var path = Path.Combine(folder, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Content);
        }
    }

    private static readonly JsonSerializerOptions RecordingJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static void Skip(EvalScorecard scorecard, string provider, string model, string reason) =>
        scorecard.Skipped.Add(new EvalSkippedTarget { Provider = provider, Model = model, Reason = reason });
}
