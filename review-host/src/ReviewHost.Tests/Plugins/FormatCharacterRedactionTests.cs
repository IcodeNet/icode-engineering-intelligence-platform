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
    // Built from two parts so that no complete key sits in the source.
    private static readonly string FakeKey = "AKIA" + "IOSFODNN7EXAMPLE";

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

    private sealed class StubChatClient(string reply = "{\"findings\": []}") : IAiChatClient
    {
        public string Provider => "stub-provider";
        public string? LastUserMessage { get; private set; }

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens)
        {
            LastUserMessage = userMessage;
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
            Assert.Contains(FakeKey, TextNormaliser.StripFormatCharacters(split), StringComparison.Ordinal);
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

        var cleaned = AICodeReviewPlugin.RedactFindingText([raw], Patterns);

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
    public void StripFormatCharacters_KeepsOrdinaryTextAndSupplementaryLetters_AndDropsTagCharacters()
    {
        Assert.Equal("plain text\r\nline 2 \U0001D54F", TextNormaliser.StripFormatCharacters("plain text\r\nline 2 \U0001D54F"));
        Assert.Equal("ab", TextNormaliser.StripFormatCharacters("a\U000E0041b﻿"));
        Assert.Equal("a\uD800b", TextNormaliser.StripFormatCharacters("a\uD800b"));
        Assert.Equal("", TextNormaliser.StripFormatCharacters(null));
        Assert.All(new[] { '؜', '‎', '‏', '‪', '‫', '‬', '‭', '‮', '⁦', '⁧', '⁨', '⁩' },
            c => Assert.Equal("xy", TextNormaliser.StripFormatCharacters($"x{c}y")));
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
        var stripped = TextNormaliser.StripFormatCharacters(text);
        Assert.DoesNotContain(FakeKey, stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("IOSFODNN7", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("IO​SF", text);
    }

    private static int Occurrences(string text, string needle)
    {
        var n = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }
}
