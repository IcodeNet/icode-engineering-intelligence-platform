using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// A secret split by a format character (category Cf) still reads as the secret but matches no pattern. Every path normalises (strips Cf), then redacts, then escapes:
/// these tests split a fake key with each of U+200B, U+2060, U+00AD and U+202E and follow it to the AI prompt, the findings of a model, report.md, results.sarif and findings.json.
/// </summary>
public class FormatCharacterRedactionTests : IDisposable
{
    // Built at run time so that no complete key sits in the source.
    private static readonly string FakeKey = "AKIA" + new string('Q', 16);

    private static readonly IReadOnlyList<SecretPattern> Patterns = [new SecretPattern("aws-key", "AKIA[0-9A-Z]{16}")];

    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), $"eip-cf-test-{Guid.NewGuid():N}");
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    public static TheoryData<int> FormatCharacters => new() { 0x200B, 0x2060, 0x00AD, 0x202E };

    /// <summary>The key with the format character after every second character, so the split falls inside the prefix and inside the body.</summary>
    private static string Split(int codePoint)
    {
        var sep = char.ConvertFromUtf32(codePoint);
        return string.Join(sep, Enumerable.Range(0, FakeKey.Length / 2 + 1).Select(i => FakeKey.Substring(i * 2, Math.Min(2, FakeKey.Length - i * 2))).Where(s => s.Length > 0));
    }

    private sealed class StubChatClient(string reply = "{\"findings\": []}", TimeSpan? delay = null) : IAiChatClient
    {
        public string Provider => "stub-provider";
        public string? LastUserMessage { get; private set; }

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens)
        {
            LastUserMessage = userMessage;
            if (delay is { } wait)
                Thread.Sleep(wait);
            return new AiChatResponse(reply, new AiUsage(10, 10));
        }
    }

    [Fact]
    public void TheSplitHelper_ReallyHidesTheKeyFromThePattern()
    {
        foreach (var cp in new[] { 0x200B, 0x2060, 0x00AD, 0x202E })
        {
            var split = Split(cp);
            Assert.DoesNotContain(FakeKey, split, StringComparison.Ordinal);
            Assert.DoesNotMatch("AKIA[0-9A-Z]{16}", split);
            Assert.Contains(FakeKey, TextNormaliser.StripInvisibleCharacters(split), StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void SecretRedactionService_RedactsASplitSecret(int codePoint)
    {
        var result = SecretRedactionService.RedactCounted($"key: {Split(codePoint)} end", Patterns);

        Assert.Equal("key: [REDACTED:aws-key] end", result.Text);
        Assert.Equal(1, result.Count);
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void AiPrompt_TheDiff_RedactsASplitSecret(int codePoint)
    {
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = $"+++ b/src/a.cs\n+var k = \"{Split(codePoint)}\";\n" };
        var stub = new StubChatClient();

        new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "gpt-test", Patterns, stub);

        Assert.NotNull(stub.LastUserMessage);
        Assert.Contains("[REDACTED:aws-key]", stub.LastUserMessage);
        AssertNoSecret(stub.LastUserMessage!);
        Assert.Equal(1, context.AiAudit.Call!.Redactions.Diff);
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void AiPrompt_TitleBodyAndWorkItems_RedactASplitSecret(int codePoint)
    {
        var split = Split(codePoint);
        var context = new ReviewContext
        {
            RepoRoot = ".",
            PrTitle = $"Rotate {split}",
            PrBody = $"Old value {split}.",
            LinkedWorkItemSummary = new LinkedWorkItemSummary
            {
                Primary = [new WorkItemRef(1, $"Leak {split}", "Bug", "Active", null)]
            }
        };
        var tally = new AiRedactionTally();

        var intent = AICodeReviewPlugin.BuildPrIntentSection(context, Patterns, tally);

        AssertNoSecret(intent);
        Assert.Equal(3, Occurrences(intent, "[REDACTED:aws-key]"));
        var counts = tally.ToCounts();
        Assert.Equal(1, counts.PrTitle);
        Assert.Equal(1, counts.PrBody);
        Assert.Equal(1, counts.WorkItems);
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void AiPrompt_PathNotesAndFileNames_RedactASplitSecret(int codePoint)
    {
        var split = Split(codePoint);
        var config = new AIConfig { Enabled = true, PathNotes = [new AiPathNote("src/**", $"Never commit {split}.")] };
        var context = new ReviewContext { RepoRoot = ".", PolicySource = "base", ChangedFiles = [$"src/{split}.cs"] };

        var section = AICodeReviewPlugin.BuildPathNotesSection(config, context, Patterns);

        Assert.Equal(1, section.Notes);
        AssertNoSecret(section.Block);
        Assert.Contains("[REDACTED:aws-key]", section.Block);
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void ModelFindings_AreRedactedBeforeReportMdSarifAndFindingsJson(int codePoint)
    {
        var split = Split(codePoint);
        var reply = JsonSerializer.Serialize(new
        {
            findings = new[]
            {
                new { rule = "AI-Security", severity = "Major", message = $"The key {split} is committed.", file = "src/a.cs", line = 2, suggestion = $"Revoke {split}.", category = "Security", confidence = 0.9 }
            }
        });
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = "+++ b/src/a.cs\n@@ -0,0 +1,2 @@\n+var a = 1;\n+var b = 2;\n" };

        var findings = new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "gpt-test", Patterns, new StubChatClient(reply));

        var finding = Assert.Single(findings);
        Assert.Equal("The key [REDACTED:aws-key] is committed.", finding.Message);
        Assert.Equal("Revoke [REDACTED:aws-key].", finding.Suggestion);

        ArtifactWriter.Write(_outputDir, findings);
        foreach (var name in new[] { "report.md", "results.sarif", "findings.json" })
        {
            var text = File.ReadAllText(Path.Combine(_outputDir, name));
            AssertNoSecret(text);
            Assert.Contains("[REDACTED:aws-key]", name == "findings.json" ? text : text.Replace("\\[REDACTED:aws-key\\]", "[REDACTED:aws-key]"));
        }
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void WriterOutput_OfAFindingTheModelEchoed_HoldsNoSplitSecretEvenWithoutTheCleanPath(int codePoint)
    {
        // The redaction step is a helper of the plugin: a finding that passes through it reaches every writer clean.
        var raw = new Finding { Id = "AICodeReview-0", Severity = Severity.Major, Rule = "AI-Security", Message = $"Key {Split(codePoint)}", File = "src/a.cs", Category = "Security", Line = 1 };

        var cleaned = AICodeReviewPlugin.RedactFindingText([raw], Patterns).Findings;

        ArtifactWriter.Write(_outputDir, cleaned);
        AssertNoSecret(File.ReadAllText(Path.Combine(_outputDir, "results.sarif")));
        AssertNoSecret(File.ReadAllText(Path.Combine(_outputDir, "report.md")));
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void SecretScan_FindsASplitSecretInTheDiff(int codePoint)
    {
        var policy = Path.Combine(Path.GetTempPath(), $"eip-cf-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(policy, "secretScan:\n  enabled: true\n  severity: Blocker\n  patterns:\n    - id: AwsKey\n      regex: \"AKIA[0-9A-Z]{16}\"\n");
        _tempFiles.Add(policy);
        var diff = $"+++ b/src/config.ts\n@@ -0,0 +1,1 @@\n+const key = \"{Split(codePoint)}\";\n";
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = policy, UnifiedDiff = diff, ChangedFiles = ["src/config.ts"] };

        var findings = new SecretScanSkill().Evaluate(ctx);

        var finding = Assert.Single(findings);
        Assert.Equal("SecretScan-AwsKey", finding.Id);
        Assert.Equal(1, finding.Line);
        AssertNoSecret(finding.Message);
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void RelatedPullRequestTitle_DropsTheFormatCharacter(int codePoint)
    {
        var text = RelatedPullRequestsMarkdown.TitleText($"fix {Split(codePoint)}");

        Assert.DoesNotContain(char.ConvertFromUtf32(codePoint), text, StringComparison.Ordinal);
    }

    [Fact]
    public void StripInvisibleCharacters_KeepsOrdinaryTextAndSupplementaryLetters_AndDropsTagCharacters()
    {
        Assert.Equal("plain text\r\nline 2 \U0001D54F", TextNormaliser.StripInvisibleCharacters("plain text\r\nline 2 \U0001D54F"));
        Assert.Equal("ab", TextNormaliser.StripInvisibleCharacters("a\U000E0041b\uFEFF"));
        Assert.Equal("a\uD800b", TextNormaliser.StripInvisibleCharacters("a\uD800b"));
        Assert.Equal("", TextNormaliser.StripInvisibleCharacters(null));
        Assert.All(new[] { '\u061C', '\u200E', '\u200F', '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069' },
            c => Assert.Equal("xy", TextNormaliser.StripInvisibleCharacters($"x{c}y")));
    }

    private static string Reply(object finding) => JsonSerializer.Serialize(new { findings = new[] { finding } });

    private static readonly string TwoLineDiff = "+++ b/src/a.cs\n@@ -0,0 +1,2 @@\n+var a = 1;\n+var b = 2;\n";

    private static IReadOnlyList<Finding> ReviewWith(string reply, TimeSpan? delay = null, TimeSpan? redactionBudget = null, IReadOnlyList<SecretPattern>? patterns = null, ReviewContext? context = null)
    {
        context ??= new ReviewContext { RepoRoot = ".", UnifiedDiff = TwoLineDiff };
        return new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "gpt-test", patterns ?? Patterns, new StubChatClient(reply, delay), redactionBudget);
    }

    private static object ModelFinding(string message, string rule = "AI-Security", string category = "Security", string? suggestion = "Fix it") =>
        new { rule, severity = "Major", message, file = "src/a.cs", line = 2, suggestion, category, confidence = 0.9 };

    [Fact]
    public void ASlowModelReply_DoesNotUseUpTheOutputRedactionBudget()
    {
        // The reply takes longer than the whole redaction budget. The budget of the output starts after the reply, so the finding is redacted, not replaced by the timeout marker.
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = TwoLineDiff };

        var findings = ReviewWith(Reply(ModelFinding($"Key {FakeKey} here")), delay: TimeSpan.FromMilliseconds(700), redactionBudget: TimeSpan.FromMilliseconds(400), context: context);

        var finding = Assert.Single(findings);
        Assert.Equal("Key [REDACTED:aws-key] here", finding.Message);
        Assert.Equal(0, context.AiAudit.Call!.Redactions.Timeouts);
    }

    [Fact]
    public void AnOutputRedactionTimeout_AfterASlowModelReply_ReachesTheAiAudit()
    {
        // The reply takes longer than the whole redaction budget, so the input redaction is long done; the output budget starts after the reply and the hostile message uses it up.
        var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = TwoLineDiff };
        var stub = new StubChatClient(Reply(ModelFinding(new string('a', 60) + "!")), TimeSpan.FromMilliseconds(500));
        IReadOnlyList<SecretPattern> slow = [new SecretPattern("slow", "^(a|aa)+$")];

        var findings = new AICodeReviewPlugin().Review(context, new AIConfig { Enabled = true }, "gpt-test", slow, stub, TimeSpan.FromMilliseconds(300));

        Assert.DoesNotContain(SecretRedactionService.TimeoutMarker, stub.LastUserMessage);
        var finding = Assert.Single(findings);
        Assert.Equal(SecretRedactionService.TimeoutMarker, finding.Message);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Completed, call.Status);
        Assert.True(call.Redactions.Timeouts >= 1);
        Assert.Equal(0, call.Redactions.Diff);
    }

    [Fact]
    public void OutputRedactionTimeouts_AreCountedInTheAuditAndReplaceTheTextWhole()
    {
        var (findings, timeouts) = AICodeReviewPlugin.RedactFindingText(
            [new Finding { Id = "AICodeReview-0", Severity = Severity.Major, Rule = "AI-Security", Message = $"Key {FakeKey}", File = "src/a.cs", Category = "Security", Suggestion = "Fix" }],
            Patterns, new RedactionBudget(TimeSpan.Zero));

        Assert.Equal(SecretRedactionService.TimeoutMarker, findings[0].Message);
        Assert.True(timeouts >= 1);
        var tally = new AiRedactionTally();
        tally.AddTimeouts(timeouts);
        Assert.Equal(timeouts, tally.ToCounts().Timeouts);
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void ARuleOrACategoryThatHoldsTheKey_FallsBackToTheDefaults_AndReachesNoArtefact(int codePoint)
    {
        var findings = ReviewWith(Reply(ModelFinding("Plain message", rule: FakeKey, category: Split(codePoint))));

        var finding = Assert.Single(findings);
        Assert.Equal(AiFindingValidator.DefaultRule, finding.Rule);
        Assert.Equal(AiFindingValidator.DefaultCategory, finding.Category);
        ArtifactWriter.Write(_outputDir, findings);
        foreach (var name in new[] { "report.md", "results.sarif", "findings.json" })
            AssertNoSecret(File.ReadAllText(Path.Combine(_outputDir, name)));
    }

    [Fact]
    public void AKeyThatStraddlesTheLengthCap_IsRedactedBeforeTheCut()
    {
        var message = new string('x', MessageCapMinusSix()) + FakeKey + " tail";

        var finding = Assert.Single(ReviewWith(Reply(ModelFinding(message))));

        Assert.DoesNotContain("AKIA", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("QQQQ", finding.Message, StringComparison.Ordinal);
    }

    private static int MessageCapMinusSix() => AiFindingValidator.MaxMessageLength - 3 - 6;

    [Fact]
    public void ASecretThatStraddlesTheMessageAndTheSuggestion_IsRedactedAndTheSuggestionIsDropped()
    {
        IReadOnlyList<SecretPattern> spanning = [new SecretPattern("spanning", "AKIA[A-Z]{6}\\s[A-Z]{10}")];

        var finding = Assert.Single(ReviewWith(Reply(ModelFinding("Key AKIAQQQQQQ", suggestion: "QQQQQQQQQQ is committed")), patterns: spanning));

        Assert.Null(finding.Suggestion);
        Assert.Contains("[REDACTED:spanning]", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("QQQQ", finding.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x034F)]
    [InlineData(0x115F)]
    [InlineData(0x1160)]
    [InlineData(0x17B4)]
    [InlineData(0x17B5)]
    [InlineData(0x180B)]
    [InlineData(0x180D)]
    [InlineData(0x2800)]
    [InlineData(0x3164)]
    [InlineData(0xFE00)]
    [InlineData(0xFE0F)]
    [InlineData(0xFFA0)]
    [InlineData(0xFFFC)]
    [InlineData(0xE0100)]
    [InlineData(0xE01EF)]
    [InlineData(0x0001)]
    [InlineData(0x001B)]
    [InlineData(0x007F)]
    [InlineData(0x0080)]
    [InlineData(0x0086)]
    [InlineData(0x009B)]
    [InlineData(0x009F)]
    public void InvisibleCharactersOutsideCf_AreStripped_AndRedactionAndTheSecretScanSeeTheKey(int codePoint)
    {
        var sep = char.ConvertFromUtf32(codePoint);
        Assert.Equal("xy", TextNormaliser.StripInvisibleCharacters("x" + sep + "y"));
        var split = string.Join(sep, FakeKey.Select(c => c.ToString()));
        Assert.Equal("[REDACTED:aws-key]", SecretRedactionService.Redact(split, Patterns));
        Assert.Single(ScanDiff(split));
    }

    [Fact]
    public void EveryC1ControlCharacter_IsStripped()
    {
        for (var c = '\u0080'; c <= '\u009F'; c++)
        {
            if (c == '\u0085')
                continue; // NEL is a line break and is kept.
            Assert.Equal("xy", TextNormaliser.StripInvisibleCharacters($"x{c}y"));
        }
        Assert.Equal("\u007E\u00A0\u00A1", TextNormaliser.StripInvisibleCharacters("\u007E\u00A0\u00A1"));
    }

    [Fact]
    public void TabLineFeedAndCarriageReturn_AreKept()
    {
        Assert.Equal("a\tb\nc\r\nd", TextNormaliser.StripInvisibleCharacters("a\tb\nc\r\nd"));
    }

    [Fact]
    public void NextLine_IsKeptAsALineBreak_SoItStillSeparatesTokens()
    {
        Assert.Equal("a\u0085b", TextNormaliser.StripInvisibleCharacters("a\u0085b"));
    }

    // Built at run time so that no complete key sits in the source.
    private static readonly string SkKey = "sk-" + string.Concat(Enumerable.Range(0, 24).Select(i => (char)('a' + i % 26)));

    private static readonly IReadOnlyList<SecretPattern> SkPatterns = [new SecretPattern("sk-key", "(?<![A-Za-z0-9_-])sk-[A-Za-z0-9_-]{20,}")];

    [Fact]
    public void AnSkKeyAfterNextLine_IsStillRedacted_AndDetectedByTheSecretScan()
    {
        var text = "x\u0085" + SkKey;

        Assert.Equal("x\u0085[REDACTED:sk-key]", SecretRedactionService.Redact(text, SkPatterns));
        Assert.Single(ScanDiff(text, "SkKey", "(?<![A-Za-z0-9_-])sk-[A-Za-z0-9_-]{20,}"));
        Assert.DoesNotContain(SkKey, PolicySecretMasker.Hide(text), StringComparison.Ordinal);
    }

    [Fact]
    public void AnIpAddressAfterNextLine_IsStillRedacted()
    {
        Assert.Equal("abc\u0085[REDACTED:ipv4]", SecretRedactionService.Redact("abc\u00851.2.3.4", []));
    }

    [Fact]
    public void ABearerTokenAfterNextLine_IsStillMasked()
    {
        var token = string.Concat(Enumerable.Range(0, 12).Select(i => (char)('k' + i % 10)));

        var hidden = PolicySecretMasker.Hide("bearer\u0085" + token);

        Assert.DoesNotContain(token, hidden, StringComparison.Ordinal);
        Assert.Contains(PolicySecretMasker.Mask, hidden, StringComparison.Ordinal);
    }

    private IReadOnlyList<Finding> ScanDiff(string line, string id = "AwsKey", string regex = "AKIA[0-9A-Z]{16}")
    {
        var ctx = new ReviewContext { RepoRoot = "/tmp", PolicyPath = SecretPolicy(id, regex), UnifiedDiff = $"+++ b/src/config.ts\n@@ -0,0 +1,1 @@\n+const key = \"{line}\";\n", ChangedFiles = ["src/config.ts"] };
        return new SecretScanSkill().Evaluate(ctx);
    }

    private string SecretPolicy(string id = "AwsKey", string regex = "AKIA[0-9A-Z]{16}")
    {
        var policy = Path.Combine(Path.GetTempPath(), $"eip-cf-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(policy, $"secretScan:\n  enabled: true\n  severity: Blocker\n  patterns:\n    - id: {id}\n      regex: '{regex}'\n");
        _tempFiles.Add(policy);
        return policy;
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void SecretScan_FullFileFallback_FindsASplitSecret(int codePoint)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-cf-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.ts"), $"first\nconst key = \"{Split(codePoint)}\";\n");
            var ctx = new ReviewContext { RepoRoot = dir, PolicyPath = SecretPolicy(), ChangedFiles = ["a.ts"] };

            var finding = Assert.Single(new SecretScanSkill().Evaluate(ctx));

            Assert.Equal("a.ts", finding.File);
            Assert.Equal(2, finding.Line);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [MemberData(nameof(FormatCharacters))]
    public void SecretScan_UnparsedDiffFile_FindsASplitSecretInTheWholeFile(int codePoint)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-cf-unparsed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.ts"), $"c\nkey {Split(codePoint)}\n");
            var diff = string.Join("\n", "diff --cc a.ts", "--- a/a.ts", "+++ b/a.ts", "@@@ -1,2 -1,2 +1,3 @@@", "  c", "++key " + Split(codePoint), "  d", "");
            var ctx = new ReviewContext { RepoRoot = dir, PolicyPath = SecretPolicy(), UnifiedDiff = diff, ChangedFiles = ["a.ts"] };

            var finding = Assert.Single(new SecretScanSkill().Evaluate(ctx));

            Assert.Equal(2, finding.Line);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void MarkdownEscape_StillAddsTheWordJoinerAfterRedaction()
    {
        var redacted = SecretRedactionService.Redact("mail dev@acme-co.example now", Patterns);

        Assert.DoesNotContain("dev@acme-co.example", MarkdownText.Escape(redacted));
        Assert.Contains("[REDACTED:email]", MarkdownText.Escape(redacted).Replace("\\", ""));
        Assert.Contains(MarkdownText.WordJoiner, MarkdownText.Escape("a@b"));
    }

    private static void AssertNoSecret(string text)
    {
        var stripped = TextNormaliser.StripInvisibleCharacters(text);
        Assert.DoesNotContain(FakeKey, stripped, StringComparison.Ordinal);
        foreach (var cp in new[] { 0x200B, 0x2060, 0x00AD, 0x202E })
            Assert.DoesNotContain(Split(cp), text, StringComparison.Ordinal);
    }

    private static int Occurrences(string text, string needle)
    {
        var n = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }
}
