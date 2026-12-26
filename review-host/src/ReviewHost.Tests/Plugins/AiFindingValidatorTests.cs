using ReviewHost.Contracts;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>The reply parser and the finding validator: pure functions over text, no client and no network.</summary>
public class AiFindingValidatorTests
{
    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    // src/a.cs: hunk of new-file lines 10 to 13 (line 11 added). src/b.cs: lines 1 to 2 (line 2 added).
    private static readonly string TwoFileDiff = Diff(
        "diff --git a/src/a.cs b/src/a.cs",
        "--- a/src/a.cs",
        "+++ b/src/a.cs",
        "@@ -10,3 +10,4 @@ class A",
        " keep10",
        "+new11",
        " keep12",
        " keep13",
        "diff --git a/src/b.cs b/src/b.cs",
        "--- a/src/b.cs",
        "+++ b/src/b.cs",
        "@@ -1,1 +1,2 @@",
        " keep1",
        "+new2");

    private static Finding F(
        string file,
        int? line = 11,
        Severity severity = Severity.Major,
        string rule = "AI-Security",
        string message = "m",
        string? suggestion = "s",
        string category = "Security",
        double? confidence = 0.9) => new()
    {
        Id = "provisional",
        Severity = severity,
        Rule = rule,
        Message = message,
        File = file,
        Category = category,
        Line = line,
        Suggestion = suggestion,
        Confidence = confidence
    };

    private static AiValidationResult Validate(string? diff, params Finding[] findings) =>
        new AiFindingValidator(diff).Validate(findings);

    [Fact]
    public void Validate_APureRename_KeepsAFileLevelFinding_AndDropsALineFinding()
    {
        var diff = Diff("diff --git a/src/old.cs b/src/new.cs", "similarity index 100%", "rename from src/old.cs", "rename to src/new.cs");

        var result = Validate(diff, F("src/new.cs", line: null), F("src/new.cs", line: 3));

        Assert.Single(result.Findings);
        Assert.Equal(1, result.Counts.LineNotInDiff);
    }

    [Fact]
    public void Validate_APathWithAnAPrefix_IsResolved()
    {
        var result = Validate(TwoFileDiff, F("a/src/a.cs", line: 11));

        Assert.Single(result.Findings);
        Assert.Equal(0, result.Counts.FileNotInDiff);
    }

    // ----- File and line against the diff -----

    [Fact]
    public void AFindingForAFileOutsideTheDiff_IsDropped_AndCounted()
    {
        var result = Validate(TwoFileDiff, F("src/a.cs"), F("src/other.cs"), F("docs/readme.md", line: null));

        var kept = Assert.Single(result.Findings);
        Assert.Equal("src/a.cs", kept.File);
        Assert.Equal(2, result.Counts.FileNotInDiff);
        Assert.Equal(0, result.Counts.LineNotInDiff);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, true)]
    [InlineData(13, true)]
    [InlineData(9, false)]
    [InlineData(14, false)]
    [InlineData(500, false)]
    public void ALineMustBeInsideAChangedHunkOfItsFile(int line, bool kept)
    {
        var result = Validate(TwoFileDiff, F("src/a.cs", line));

        Assert.Equal(kept ? 1 : 0, result.Findings.Count);
        Assert.Equal(kept ? 0 : 1, result.Counts.LineNotInDiff);
    }

    [Fact]
    public void TheLineIsCheckedAgainstItsOwnFile_NotAnyFileOfTheDiff()
    {
        // Line 11 is inside src/a.cs but outside src/b.cs (lines 1 to 2).
        var result = Validate(TwoFileDiff, F("src/b.cs", 11), F("src/b.cs", 2));

        var kept = Assert.Single(result.Findings);
        Assert.Equal(2, kept.Line);
        Assert.Equal(1, result.Counts.LineNotInDiff);
    }

    [Fact]
    public void AFileLevelFinding_WithoutALine_IsKept()
    {
        var result = Validate(TwoFileDiff, F("src/b.cs", line: null));

        Assert.Null(Assert.Single(result.Findings).Line);
    }

    [Fact]
    public void AFileThatTheDiffDeletes_HasNoNewLines_SoItsFindingsAreDropped()
    {
        var diff = Diff("diff --git a/src/gone.cs b/src/gone.cs", "--- a/src/gone.cs", "+++ /dev/null", "@@ -1,1 +0,0 @@", "-removed");

        var result = Validate(diff, F("src/gone.cs", line: null));

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.Counts.FileNotInDiff);
    }

    [Fact]
    public void AFileWithoutHunks_KeepsAFileLevelFinding_AndDropsOneWithALine()
    {
        var diff = Diff("diff --git a/src/old.cs b/src/new.cs", "--- a/src/old.cs", "+++ b/src/new.cs");

        var result = Validate(diff, F("src/new.cs", line: null), F("src/new.cs", line: 1));

        Assert.Single(result.Findings);
        Assert.Equal(1, result.Counts.LineNotInDiff);
    }

    [Fact]
    public void ADiffTheParserCannotFollow_SkipsTheLineCheckForThatFile()
    {
        // An added line outside any hunk: the parser marks the file unparsed, so a line number cannot be judged.
        var diff = Diff("+++ b/src/c.cs", "+var x = 1;");

        var result = Validate(diff, F("src/c.cs", line: 99));

        Assert.Single(result.Findings);
        Assert.Equal(0, result.Counts.LineNotInDiff);
    }

    [Theory]
    [InlineData("./src/a.cs")]
    [InlineData("b/src/a.cs")]
    [InlineData("SRC\\A.CS")]
    [InlineData("  src/a.cs  ")]
    public void TheFileIsMatchedAsTheDiffNamesIt_AndTheFindingGetsThatName(string written)
    {
        var result = Validate(TwoFileDiff, F(written));

        Assert.Equal("src/a.cs", Assert.Single(result.Findings).File);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ADiffWithoutFiles_DropsEverything(string? diff)
    {
        var result = Validate(diff, F("src/a.cs"));

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.Counts.FileNotInDiff);
    }

    [Fact]
    public void TheIdsAreRenumberedOverTheKeptFindings()
    {
        var result = Validate(TwoFileDiff, F("src/other.cs"), F("src/a.cs"), F("src/b.cs", 2));

        Assert.Equal(new[] { "AICodeReview-0", "AICodeReview-1" }, result.Findings.Select(f => f.Id).ToArray());
    }

    [Fact]
    public void TheMalformedCountOfTheParser_IsCarriedIntoTheResult()
    {
        var result = new AiFindingValidator(TwoFileDiff).Validate([F("src/a.cs")], malformed: 2);

        Assert.Equal(2, result.Counts.Malformed);
        Assert.Single(result.Findings);
    }

    // ----- Severity, texts, rule, confidence -----

    [Fact]
    public void SeverityIsCappedAtMajor_AndTheCapIsCounted()
    {
        var result = Validate(
            TwoFileDiff,
            F("src/a.cs", severity: Severity.Blocker),
            F("src/a.cs", severity: Severity.Major),
            F("src/a.cs", severity: Severity.Minor),
            F("src/a.cs", severity: Severity.Info));

        Assert.Equal(new[] { Severity.Major, Severity.Major, Severity.Minor, Severity.Info }, result.Findings.Select(f => f.Severity).ToArray());
        Assert.Equal(1, result.Counts.SeverityCapped);
        Assert.Equal(Severity.Major, AiFindingValidator.MaxSeverity);
    }

    [Fact]
    public void LongTexts_AreCutToTheirLimits_AndCountedOncePerFinding()
    {
        var result = Validate(
            TwoFileDiff,
            F("src/a.cs", message: new string('m', 5000), suggestion: new string('s', 5000), category: new string('c', 200)),
            F("src/a.cs", message: new string('m', AiFindingValidator.MaxMessageLength)));

        var cut = result.Findings[0];
        Assert.Equal(AiFindingValidator.MaxMessageLength, cut.Message.Length);
        Assert.EndsWith("...", cut.Message);
        Assert.Equal(AiFindingValidator.MaxSuggestionLength, cut.Suggestion!.Length);
        Assert.Equal(AiFindingValidator.MaxCategoryLength, cut.Category.Length);
        Assert.Equal(AiFindingValidator.MaxMessageLength, result.Findings[1].Message.Length);
        Assert.DoesNotContain("...", result.Findings[1].Message);
        Assert.Equal(1, result.Counts.TextShortened);
    }

    [Fact]
    public void ACutNeverSplitsASurrogatePair()
    {
        // The cut falls after 997 characters; a high surrogate sits at index 996.
        var message = new string('m', 996) + "\U0001F600" + new string('m', 100);

        var result = Validate(TwoFileDiff, F("src/a.cs", message: message));

        var text = Assert.Single(result.Findings).Message;
        Assert.True(text.Length <= AiFindingValidator.MaxMessageLength);
        Assert.False(char.IsHighSurrogate(text[^4]));
        Assert.EndsWith("...", text);
    }

    [Fact]
    public void AnEmptySuggestionBecomesNull_AndAnEmptyCategoryTheDefault()
    {
        var result = Validate(TwoFileDiff, F("src/a.cs", suggestion: "  ", category: ""));

        var kept = Assert.Single(result.Findings);
        Assert.Null(kept.Suggestion);
        Assert.Equal(AiFindingValidator.DefaultCategory, kept.Category);
    }

    [Theory]
    [InlineData("AI-Security", "AI-Security")]
    [InlineData("SEC.001:x_y", "SEC.001:x_y")]
    [InlineData("", "AI-General")]
    [InlineData("has space", "AI-General")]
    [InlineData("<script>", "AI-General")]
    [InlineData("-leading", "AI-General")]
    public void TheRuleMustMatchThePattern_ElseItIsTheDefault(string rule, string expected)
    {
        var result = Validate(TwoFileDiff, F("src/a.cs", rule: rule));

        Assert.Equal(expected, Assert.Single(result.Findings).Rule);
    }

    [Fact]
    public void ARuleLongerThanTheLimit_IsTheDefault()
    {
        var result = Validate(TwoFileDiff, F("src/a.cs", rule: new string('r', AiFindingValidator.MaxRuleLength + 1)));

        Assert.Equal(AiFindingValidator.DefaultRule, Assert.Single(result.Findings).Rule);
    }

    [Fact]
    public void ConfidenceIsLimitedToZeroToOne_AndAMissingOneStaysNull()
    {
        var result = Validate(TwoFileDiff, F("src/a.cs", confidence: 85), F("src/a.cs", confidence: -2), F("src/a.cs", confidence: 0.5), F("src/a.cs", confidence: null));

        Assert.Equal(new double?[] { 1.0, 0.0, 0.5, null }, result.Findings.Select(f => f.Confidence).ToArray());
    }

    // ----- Reply parser -----

    private const string TwoFindings = """
        {"findings": [
          {"rule": "AI-Security", "severity": "Major", "message": "m1", "file": "src/a.cs", "line": 11, "suggestion": "s1", "category": "Security", "confidence": 0.9},
          {"rule": "AI-Style", "severity": "minor", "message": "m2", "file": "src/b.cs", "line": null, "suggestion": null, "category": "Style", "confidence": 0.4}
        ]}
        """;

    [Fact]
    public void Parse_AValidObject_ReadsEveryField()
    {
        var parsed = AiReplyParser.Parse(TwoFindings);

        Assert.True(parsed.IsValid);
        Assert.Equal(0, parsed.Malformed);
        Assert.Equal(2, parsed.Findings.Count);
        var first = parsed.Findings[0];
        Assert.Equal("AICodeReview-0", first.Id);
        Assert.Equal("AI-Security", first.Rule);
        Assert.Equal(Severity.Major, first.Severity);
        Assert.Equal("m1", first.Message);
        Assert.Equal("src/a.cs", first.File);
        Assert.Equal(11, first.Line);
        Assert.Equal("s1", first.Suggestion);
        Assert.Equal("Security", first.Category);
        Assert.Equal(0.9, first.Confidence);
        var second = parsed.Findings[1];
        Assert.Equal("AICodeReview-1", second.Id);
        Assert.Equal(Severity.Minor, second.Severity);
        Assert.Null(second.Line);
        Assert.Null(second.Suggestion);
    }

    [Fact]
    public void Parse_ACodeFence_ATextAroundTheObject_AndABareArray_AreAllRead()
    {
        var fenced = AiReplyParser.Parse("```json\n" + TwoFindings + "\n```");
        var prose = AiReplyParser.Parse("Here are the findings: " + TwoFindings + " I hope that helps.");
        var array = AiReplyParser.Parse("""[{"file": "src/a.cs", "message": "m"}]""");

        Assert.Equal(2, fenced.Findings.Count);
        Assert.Equal(2, prose.Findings.Count);
        Assert.True(array.IsValid);
        Assert.Single(array.Findings);
    }

    [Fact]
    public void Parse_AnObjectWithoutFindings_IsValidAndEmpty()
    {
        var none = AiReplyParser.Parse("""{"other": true}""");
        var empty = AiReplyParser.Parse("""{"findings": []}""");

        Assert.True(none.IsValid);
        Assert.Empty(none.Findings);
        Assert.True(empty.IsValid);
        Assert.Empty(empty.Findings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json at all")]
    [InlineData("""{"findings": [{"file": "src/a.cs", "message": "cut o""")]
    [InlineData("""{"findings": "none"}""")]
    [InlineData("\"just a string\"")]
    [InlineData("42")]
    public void Parse_ATextThatIsNotTheExpectedJson_IsInvalid(string? text)
    {
        var parsed = AiReplyParser.Parse(text);

        Assert.False(parsed.IsValid);
        Assert.Empty(parsed.Findings);
    }

    [Fact]
    public void Parse_AnEntryThatCannotBeRead_IsCounted_AndDoesNotDiscardTheOthers()
    {
        var parsed = AiReplyParser.Parse("""
            {"findings": [
              {"file": "src/a.cs", "message": "ok"},
              {"message": "no file"},
              {"file": "src/a.cs"},
              {"file": "  ", "message": "blank file"},
              "text",
              {"file": 7, "message": "file is a number"},
              {"file": "src/b.cs", "message": "also ok"}
            ]}
            """);

        Assert.True(parsed.IsValid);
        Assert.Equal(new[] { "ok", "also ok" }, parsed.Findings.Select(f => f.Message).ToArray());
        Assert.Equal(5, parsed.Malformed);
        Assert.Equal(new[] { "AICodeReview-0", "AICodeReview-1" }, parsed.Findings.Select(f => f.Id).ToArray());
    }

    [Fact]
    public void Parse_UnknownPropertiesAreIgnored_AndAnUnknownSeverityIsInfo()
    {
        var parsed = AiReplyParser.Parse("""
            {"findings": [
              {"file": "src/a.cs", "message": "m", "severity": "Critical", "extra": {"nested": [1, 2]}, "isSuppressed": true, "sourcePlugin": "SecretScan", "advisory": false}
            ], "notes": "ignored"}
            """);

        var finding = Assert.Single(parsed.Findings);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.False(finding.IsSuppressed);
        Assert.Null(finding.SourcePlugin);
        Assert.False(finding.AlwaysGates);
    }

    [Theory]
    [InlineData("\"12\"")]
    [InlineData("-3")]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("true")]
    [InlineData("99999999999")]
    public void Parse_ALineThatIsNotAPositiveWholeNumber_IsNull(string line)
    {
        var parsed = AiReplyParser.Parse("{\"findings\": [{\"file\": \"src/a.cs\", \"message\": \"m\", \"line\": " + line + "}]}");

        Assert.Null(Assert.Single(parsed.Findings).Line);
    }

    [Fact]
    public void Parse_ANonNumericConfidence_IsNull()
    {
        var parsed = AiReplyParser.Parse("""{"findings": [{"file": "src/a.cs", "message": "m", "confidence": "high"}, {"file": "src/a.cs", "message": "n", "confidence": 1e999}]}""");

        Assert.All(parsed.Findings, f => Assert.Null(f.Confidence));
        Assert.Equal(2, parsed.Findings.Count);
    }

    [Fact]
    public void Validate_KeepsAFinding_OnARealNameWithATrailingSpaceOrABackslash()
    {
        var diff = Diff(
            "diff --git a/src/acme.cs  b/src/acme.cs ", "new file mode 100644", "--- /dev/null", "+++ b/src/acme.cs \t", "@@ -0,0 +1 @@", "+x",
            "diff --git \"a/src\\\\b.cs\" \"b/src\\\\b.cs\"", "new file mode 100644", "--- /dev/null", "+++ \"b/src\\\\b.cs\"", "@@ -0,0 +1 @@", "+y",
            "diff --git a/src/c.cs b/src/c.cs", "new file mode 100644", "--- /dev/null", "+++ b/src/c.cs", "@@ -0,0 +1 @@", "+z");

        var result = Validate(diff, F("src/acme.cs ", line: 1), F("src\\b.cs", line: 1), F(" ./src\\c.cs ", line: 1));

        Assert.Equal(new[] { "src/acme.cs ", "src\\b.cs", "src/c.cs" }, result.Findings.Select(f => f.File));
        Assert.Equal(0, result.Counts.FileNotInDiff);
    }
}
