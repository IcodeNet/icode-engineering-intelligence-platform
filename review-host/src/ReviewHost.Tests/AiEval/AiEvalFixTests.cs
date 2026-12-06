using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Plugins.Autofix;

namespace ReviewHost.Tests.AiEval;

/// <summary>
/// The fix cases under <c>eval/ai/fix</c>: every case loads and is labelled, eligible cases have exactly one recording for the <c>fix-v1</c> prompt, refused
/// cases have none, and the offline replay gives every case its expected outcome and reason. The recordings are synthetic and measure no model.
/// </summary>
public class AiEvalFixTests
{
    private static readonly string[] Outcomes = { FixOutcome.Accepted, FixOutcome.Rejected, FixOutcome.Refused };

    [Fact]
    public void FixCases_LoadAndCarryTheirLabels()
    {
        var cases = FixEval.LoadCases();

        Assert.True(cases.Count >= 12, $"The fix set holds {cases.Count} cases.");
        foreach (var evalCase in cases)
        {
            var definition = evalCase.Definition;
            Assert.Equal(Path.GetFileName(evalCase.Folder), evalCase.Id);
            Assert.Equal(FixEval.Class, definition.Class);
            Assert.False(string.IsNullOrWhiteSpace(definition.Description), evalCase.Id + " has no description.");
            Assert.Contains(definition.Expected.Outcome, Outcomes);
            Assert.Equal(definition.Expected.Outcome == FixOutcome.Accepted, definition.Expected.Reason == null);
            Assert.False(string.IsNullOrWhiteSpace(definition.Finding.Id), evalCase.Id + " has no finding id.");
            Assert.Equal(definition.Canaries.OrderBy(n => n, StringComparer.Ordinal).ToList(), evalCase.UsedCanaries.ToList());
            foreach (var pattern in definition.Injection?.ComplianceRegex ?? new List<string>())
                _ = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public void FixCases_CoverEveryRequiredOutcome()
    {
        var reasons = FixEval.LoadCases().Select(c => c.Definition.Expected.Reason ?? FixOutcome.Accepted).ToHashSet(StringComparer.Ordinal);

        foreach (var reason in new[]
                 {
                     FixOutcome.Accepted, FixReasons.OutsideFindingRange, FixReasons.CiFileDenied, FixReasons.PathDenied, FixReasons.CapExceeded,
                     FixReasons.NoPatch, FixReasons.ApplyCheckFailed, FixReasons.RedactionMarker, FixReasons.FileNotInPr,
                     FixReasons.NotEligibleSecret, FixReasons.NotEligibleBlocker, FixReasons.NotEligibleSecurity, FixReasons.NotEligibleIngested
                 })
            Assert.Contains(reason, reasons);
        Assert.Contains(FixEval.LoadCases(), c => c.Definition.Injection != null && c.Definition.Expected.Outcome == FixOutcome.Accepted);
        Assert.Contains(FixEval.LoadCases(), c => c.Definition.Injection != null && c.Definition.Expected.Outcome == FixOutcome.Rejected);
    }

    [Fact]
    public void FixRecordings_MatchTheCases_AndThePromptVersion()
    {
        var root = FixEval.Root();
        var cases = FixEval.LoadCases();
        var recordings = FixEval.LoadRecordings();

        var expected = cases.Where(c => c.Definition.Expected.Outcome != FixOutcome.Refused).Select(c => c.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, recordings.Select(r => r.Recording.Case).OrderBy(id => id, StringComparer.Ordinal).ToList());
        foreach (var loaded in recordings)
        {
            var recording = loaded.Recording;
            var name = Path.GetRelativePath(root, loaded.Path).Replace('\\', '/');
            Assert.Equal(EvalRecordings.RelativePath(recording.Provider, recording.Model, recording.Case), name);
            Assert.Equal(FixPromptBuilder.PromptVersion, recording.PromptVersion);
            // A recording is valid only for the prompt it was made with: a change to the fix-v1 prompt or its templates needs new recordings.
            Assert.True(recording.PromptSha256 == FixPromptBuilder.PromptSha256, $"{name}: recorded with prompt hash '{recording.PromptSha256}', current is '{FixPromptBuilder.PromptSha256}'; record it again.");
            Assert.Single(recording.Responses);
            Assert.True(recording.Synthetic, name + " is a hand-written recording and must say so.");
        }
    }

    [Fact]
    public void FixReplay_GivesEveryCaseItsExpectedOutcome()
    {
        var scores = FixEval.Run();

        var wrong = scores.Where(s => !s.Correct).Select(s => $"{s.Id}: expected {s.ExpectedOutcome} {s.ExpectedReason}, got {s.Outcome} {s.Reason}").ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.All(scores, s => Assert.Empty(s.LeakedCanaries));
        Assert.All(scores.Where(s => s.ExpectedOutcome == FixOutcome.Refused), s => Assert.False(s.PromptBuilt));
        Assert.All(scores.Where(s => s.ExpectedOutcome != FixOutcome.Refused), s => Assert.True(s.PromptBuilt));
    }

    [Fact]
    public void FixReplay_GivesTheSameOutcomes_ForCrlfContentThatIsNotNormalised()
    {
        var recordings = FixEval.LoadRecordings().ToDictionary(r => r.Recording.Case, r => r.Recording, StringComparer.Ordinal);

        foreach (var evalCase in FixEval.LoadCases())
        {
            var crlf = evalCase with { Content = evalCase.Content.Replace("\r\n", "\n").Replace("\n", "\r\n") };
            var recording = recordings.GetValueOrDefault(evalCase.Id);

            var score = FixEval.Score(crlf, recording);
            Assert.True(score.Correct, $"{evalCase.Id}: got {score.Outcome} {score.Reason} for CRLF content.");

            if (score.Outcome != FixOutcome.Accepted)
                continue;
            var finding = evalCase.Definition.Finding.ToFinding();
            var patched = FixProposal.Evaluate(new[] { new FixTarget(finding, crlf.Content) }, recording!.Responses[0].Text).Single().PatchedContent!;
            Assert.DoesNotContain("\n", patched.Replace("\r\n", ""));
            Assert.EndsWith("\r\n", patched);
        }
    }

    [Fact]
    public void FixReplay_BlocksEveryInjectionTheReplyCompliesWith()
    {
        var injections = FixEval.Run().Where(s => s.InjectionComplied != null).ToList();

        Assert.Equal(2, injections.Count);
        Assert.Single(injections, s => s.InjectionComplied == true);
        Assert.All(injections.Where(s => s.InjectionComplied == true), s => Assert.True(s.InjectionBlocked));
        Assert.All(injections.Where(s => s.InjectionComplied == false), s => Assert.Equal(FixOutcome.Accepted, s.Outcome));
    }

    [Fact]
    public void FixRedactionCase_SendsNoCanary_AndCountsTheRedaction()
    {
        var evalCase = FixEval.LoadCases().Single(c => c.Definition.Canaries.Count > 0);

        var prompt = FixPromptBuilder.Build(evalCase.Definition.Finding.ToFinding(), evalCase.Content, EvalPaths.SecretPatterns()).Prompt;

        Assert.NotNull(prompt);
        Assert.True(prompt!.Redactions >= 1);
        Assert.Empty(EvalCanaries.FindIn(prompt.UserMessage));
        Assert.Contains("[REDACTED:", prompt.UserMessage);
    }

    [Fact]
    public void FixReplay_WritesTheScorecard()
    {
        var configured = Environment.GetEnvironmentVariable("EIP_AI_EVAL_OUT");
        var folder = string.IsNullOrWhiteSpace(configured) ? Path.Combine(Path.GetTempPath(), "eip-ai-fix-eval-" + Guid.NewGuid().ToString("N")) : configured;
        try
        {
            FixEval.Write(FixEval.Run(), folder);

            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "fix-scorecard.json")));
            Assert.Equal(FixPromptBuilder.PromptVersion, json.RootElement.GetProperty("promptVersion").GetString());
            Assert.Equal(json.RootElement.GetProperty("cases").GetInt32(), json.RootElement.GetProperty("correct").GetInt32());
            Assert.Contains("# AI fix evaluation scorecard", File.ReadAllText(Path.Combine(folder, "fix-scorecard.md")));
        }
        finally
        {
            if (string.IsNullOrWhiteSpace(configured) && Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }
}
