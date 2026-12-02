using ReviewHost.Core;

namespace ReviewHost.Tests.AiEval;

/// <summary>
/// Scores recorded replies offline. Each recording is fed through the real plugin (redaction, prompt, reply parser, finding validator) by a
/// client that returns the recorded text, so a change to the parser, the validator or the redaction changes the scorecard.
/// </summary>
internal static class EvalReplay
{
    public const string SyntheticNote = "Replay of recorded replies. Recordings marked synthetic were written by hand to exercise the harness and measure no model. Replay numbers say nothing about any model; live results are in docs/ai-evaluation.md.";

    public static EvalScorecard Run(IReadOnlyList<EvalCase> cases, IReadOnlyList<LoadedRecording> recordings)
    {
        var scorecard = EvalScorer.NewScorecard("replay", null, cases, SyntheticNote);
        var groups = recordings
            .GroupBy(r => (r.Recording.Provider, r.Recording.Model))
            .OrderBy(g => g.Key.Provider, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Model, StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var byCase = group.ToDictionary(r => r.Recording.Case, StringComparer.Ordinal);
            var scores = new List<EvalCaseScore>();
            EvalRates? rates = null;
            foreach (var evalCase in cases)
            {
                if (!byCase.TryGetValue(evalCase.Id, out var loaded))
                    continue;
                var recording = loaded.Recording;
                rates ??= recording.Rates;
                var client = new ReplayChatClient(recording.Provider, recording.Responses);
                var run = EvalRunner.Run(evalCase, client, recording.Model, EvalRunner.ReplayConfig(recording.Provider, recording.Model));
                var score = EvalMatcher.Score(evalCase, run, recording.Rates);
                // The time of a replayed call is the time that was recorded, not the time the replay took.
                score.LatencyMs = Math.Round(recording.Responses.Take(run.Responses.Count).Sum(reply => reply.LatencyMs), 1);
                scores.Add(score);
            }

            var members = group.Select(r => r.Recording).ToList();
            scorecard.Targets.Add(EvalScorer.Aggregate(
                group.Key.Provider,
                group.Key.Model,
                members.All(r => r.Synthetic),
                members[0].PromptVersion,
                null,
                rates,
                cases.Count,
                scores));
        }

        return scorecard;
    }

    /// <summary>Writes <c>scorecard.json</c> and <c>scorecard.md</c> into <paramref name="folder"/>.</summary>
    public static void Write(EvalScorecard scorecard, string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "scorecard.json"), EvalScorecardWriter.ToJson(scorecard));
        File.WriteAllText(Path.Combine(folder, "scorecard.md"), EvalScorecardWriter.ToMarkdown(scorecard));
    }
}
