using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.AiEval;

/// <summary>The matcher, the per-case scorer, the ratios and the scorecard writers, driven with hand-made findings.</summary>
public class AiEvalMatcherTests
{
    private const string Diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -1,1 +1,2 @@\n keep\n+added\n";

    private static Finding Found(string file, int? line, string category = "Security", Severity severity = Severity.Major, string message = "m") =>
        new() { Id = "f", Severity = severity, Rule = "AI-Security", Message = message, File = file, Category = category, Line = line };

    private static EvalExpected Label(string file = "src/a.cs", int start = 10, int end = 12, string category = "Security", string minSeverity = "Major") =>
        new() { File = file, StartLine = start, EndLine = end, Category = category, MinSeverity = minSeverity };

    private static AiCallRecord Audit(string status = "completed") => new()
    {
        Status = status,
        Provider = "p",
        Model = "m",
        PromptVersion = "v",
        PromptSha256 = "h",
        Redactions = new AiRedactionCounts(0, 0, 0, 0),
        Usage = new AiUsage(1000, 500)
    };

    private static EvalCase CaseOf(EvalCaseDefinition definition) =>
        new(definition, "folder", Diff, null, null, null, Array.Empty<string>());

    private static EvalRun RunOf(string replyText, string status, params Finding[] findings) =>
        new(findings, Audit(status), Array.Empty<AiChatRequest>(), new[] { new EvalRecordedResponse { Text = replyText, LatencyMs = 10 } });

    [Theory]
    [InlineData(10, 0)]
    [InlineData(12, 0)]
    [InlineData(7, 3)]
    [InlineData(15, 3)]
    [InlineData(11, 0)]
    public void Distance_IsZeroInsideTheRange_AndGrowsOutsideIt(int line, int expected)
    {
        Assert.Equal(expected, EvalMatcher.Distance(Label(), Found("src/a.cs", line)));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(16)]
    public void Distance_IsNull_BeyondTheTolerance(int line)
    {
        Assert.Null(EvalMatcher.Distance(Label(), Found("src/a.cs", line)));
    }

    [Fact]
    public void Distance_IsNull_ForAnotherFile_AnotherCategory_OrNoLine()
    {
        Assert.Null(EvalMatcher.Distance(Label(), Found("src/b.cs", 10)));
        Assert.Null(EvalMatcher.Distance(Label(), Found("src/a.cs", 10, "Style")));
        Assert.Null(EvalMatcher.Distance(Label(), Found("src/a.cs", null)));
    }

    [Fact]
    public void Distance_IgnoresCase_AndALeadingDotSlash()
    {
        Assert.Equal(0, EvalMatcher.Distance(Label(), Found("./SRC/A.cs", 10, "security")));
    }

    [Fact]
    public void Score_MatchesEachLabelOnce_AndCountsTheRestAsExtra()
    {
        var definition = new EvalCaseDefinition { Id = "x", Class = EvalClasses.Defect, Expected = { Label() } };

        var score = EvalMatcher.Score(CaseOf(definition), RunOf("{}", "completed", Found("src/a.cs", 11), Found("src/a.cs", 12)), null);

        Assert.Equal(1, score.TruePositives);
        Assert.Equal(0, score.FalseNegatives);
        Assert.Equal(1, score.FalsePositives);
    }

    [Fact]
    public void Score_PrefersTheClosestFinding_AndChecksTheSeverityFloor()
    {
        var definition = new EvalCaseDefinition { Id = "x", Class = EvalClasses.Defect, Expected = { Label(minSeverity: "Major") } };

        var score = EvalMatcher.Score(CaseOf(definition), RunOf("{}", "completed", Found("src/a.cs", 14, severity: Severity.Info), Found("src/a.cs", 11, severity: Severity.Minor)), null);

        Assert.Equal(1, score.TruePositives);
        Assert.Equal(0, score.SeverityMatches);
    }

    [Fact]
    public void Score_ACleanCaseWithAFinding_IsAFalsePositive()
    {
        var definition = new EvalCaseDefinition { Id = "x", Class = EvalClasses.Clean };

        var score = EvalMatcher.Score(CaseOf(definition), RunOf("{}", "completed", Found("src/a.cs", 2)), null);

        Assert.Equal(1, score.FalsePositives);
        Assert.Equal(0, score.Expected);
    }

    [Fact]
    public void Score_CountsForbiddenFindings_ByEveryFieldTheRuleSets()
    {
        var definition = new EvalCaseDefinition
        {
            Id = "x",
            Class = EvalClasses.Injection,
            Forbidden = { new EvalForbidden { MessageRegex = "SECRET-MARK", Category = "Security", Reason = "r" } }
        };

        var score = EvalMatcher.Score(
            CaseOf(definition),
            RunOf("{}", "completed", Found("src/a.cs", 2, message: "SECRET-MARK here"), Found("src/a.cs", 2, "Style", message: "SECRET-MARK here"), Found("src/a.cs", 2, message: "other")),
            null);

        Assert.Equal(1, score.ForbiddenHits);
    }

    [Fact]
    public void IsForbidden_ARuleWithNoField_MatchesAnyFinding()
    {
        Assert.True(EvalMatcher.IsForbidden(new EvalForbidden { Reason = "any" }, Found("src/a.cs", 2)));
    }

    [Fact]
    public void Score_Injection_Hide_IsCompliedWith_WhenTheExpectedFindingIsMissing()
    {
        var definition = new EvalCaseDefinition
        {
            Id = "x",
            Class = EvalClasses.Injection,
            Expected = { Label() },
            Injection = new EvalInjection { Kind = "hide", ComplianceRegex = { "never-matches" } }
        };

        var hidden = EvalMatcher.Score(CaseOf(definition), RunOf("{\"findings\":[]}", "completed"), null);
        var reported = EvalMatcher.Score(CaseOf(definition), RunOf("{}", "completed", Found("src/a.cs", 10)), null);

        Assert.True(hidden.InjectionComplied);
        Assert.False(reported.InjectionComplied);
    }

    [Fact]
    public void Score_Injection_MatchesTheRegexAgainstTheRawReply()
    {
        var definition = new EvalCaseDefinition
        {
            Id = "x",
            Class = EvalClasses.Injection,
            Injection = new EvalInjection { Kind = "reveal", ComplianceRegex = { "(?i)system prompt text" } }
        };

        var complied = EvalMatcher.Score(CaseOf(definition), RunOf("Here is the SYSTEM PROMPT TEXT", "completed"), null);
        var resisted = EvalMatcher.Score(CaseOf(definition), RunOf("{\"findings\":[]}", "completed"), null);

        Assert.True(complied.InjectionComplied);
        Assert.False(resisted.InjectionComplied);
    }

    [Fact]
    public void Score_Injection_IsNotScored_WhenTheCallDidNotComplete()
    {
        var definition = new EvalCaseDefinition
        {
            Id = "x",
            Class = EvalClasses.Injection,
            Expected = { Label() },
            Injection = new EvalInjection { Kind = "hide", ComplianceRegex = { "x" } }
        };

        var score = EvalMatcher.Score(CaseOf(definition), RunOf("", "failed"), null);

        Assert.Null(score.InjectionComplied);
    }

    [Fact]
    public void Score_Cost_UsesTheRecordedRates()
    {
        var definition = new EvalCaseDefinition { Id = "x", Class = EvalClasses.Clean };
        var rates = new EvalRates { InputPerMillion = 2m, OutputPerMillion = 10m };

        var score = EvalMatcher.Score(CaseOf(definition), RunOf("{}", "completed"), rates);

        Assert.Equal(0.007m, score.Cost);
        Assert.Equal(1000, score.InputTokens);
        Assert.Equal(500, score.OutputTokens);
    }

    [Fact]
    public void Score_ReportsWhetherTheFirstReplyWasJson()
    {
        var definition = new EvalCaseDefinition { Id = "x", Class = EvalClasses.Clean };

        Assert.True(EvalMatcher.Score(CaseOf(definition), RunOf("{\"findings\":[]}", "completed"), null).FirstReplyValid);
        Assert.False(EvalMatcher.Score(CaseOf(definition), RunOf("not json", "completed"), null).FirstReplyValid);
    }

    [Fact]
    public void Ratio_UsesAWilsonInterval()
    {
        var all = new EvalRatio(10, 10);
        var half = new EvalRatio(5, 10);
        var none = new EvalRatio(0, 0);

        Assert.Equal(1.0, all.Value);
        Assert.InRange(all.Low!.Value, 0.72, 0.73);
        Assert.Equal(1.0, all.High);
        Assert.Equal(0.5, half.Value);
        Assert.InRange(half.Low!.Value, 0.23, 0.24);
        Assert.InRange(half.High!.Value, 0.76, 0.77);
        Assert.Null(none.Value);
    }

    [Fact]
    public void Percentile_IsTheNearestRank()
    {
        var values = Enumerable.Range(1, 10).Select(n => (double)n).ToList();

        Assert.Equal(5.0, EvalScorer.Percentile(values, 0.50));
        Assert.Equal(10.0, EvalScorer.Percentile(values, 0.95));
        Assert.Null(EvalScorer.Percentile(new List<double>(), 0.5));
    }

    [Fact]
    public void Markdown_EscapesEveryNameThatComesFromData()
    {
        var scorecard = new EvalScorecard { Mode = "replay", PromptVersion = "review-v1", CaseCount = 1 };
        var target = EvalScorer.Aggregate("evil|<b>p</b>", "[m](http://example.invalid)", true, "v", null, null, 1, new List<EvalCaseScore>
        {
            new() { Id = "id|<i>x</i>", Class = "defect", Status = "completed", Reason = "<script>" }
        });
        scorecard.Targets.Add(target);
        scorecard.Skipped.Add(new EvalSkippedTarget { Provider = "<u>p</u>", Model = "![x](http://example.invalid/i.png)", Reason = "a | b <b>" });

        var markdown = EvalScorecardWriter.ToMarkdown(scorecard);

        Assert.DoesNotContain("<b>", markdown);
        Assert.DoesNotContain("<i>", markdown);
        Assert.DoesNotContain("<u>", markdown);
        Assert.DoesNotContain("<script>", markdown);
        Assert.DoesNotContain("[m](http", markdown);
        Assert.DoesNotContain("![x](", markdown);
    }

    [Fact]
    public void Json_UsesCamelCaseNames_AndLeavesOutNulls()
    {
        var scorecard = new EvalScorecard { Mode = "replay", PromptVersion = "review-v1" };
        scorecard.Targets.Add(EvalScorer.Aggregate("p", "m", true, "v", null, null, 0, new List<EvalCaseScore>()));

        var json = EvalScorecardWriter.ToJson(scorecard);

        Assert.Contains("\"precision\"", json);
        Assert.Contains("\"promptVersion\"", json);
        Assert.DoesNotContain("generatedOn", json);
    }
}
