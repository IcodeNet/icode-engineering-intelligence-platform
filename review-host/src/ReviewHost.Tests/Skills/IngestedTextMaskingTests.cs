using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// Text carried from scanner SARIF into findings is stripped of invisible characters, masked and only then cut, so a credential that a secret scanner
/// echoes in a message or a snippet reaches no artefact. Secret tags are matched on their letters and digits, lower-case, and every tag is read.
/// </summary>
public class IngestedTextMaskingTests : IDisposable
{
    // Built at run time: no credential-shaped value is committed.
    private static readonly string FakeKey = "AKIA" + new string('Q', 16);

    private readonly IngestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private static string Sarif(string tool, string message, string? snippet = null, string? tagsJson = null, string ruleId = "generic-api-key", string? help = null)
    {
        var rule = new Dictionary<string, object?> { ["id"] = ruleId, ["shortDescription"] = new { text = "Description " + message } };
        if (help != null)
            rule["help"] = new { text = help };
        if (tagsJson != null)
            rule["properties"] = JsonDocument.Parse("{\"tags\":" + tagsJson + "}").RootElement.Clone();
        var region = new Dictionary<string, object?> { ["startLine"] = 3 };
        if (snippet != null)
            region["snippet"] = new { text = snippet };
        var doc = new
        {
            version = "2.1.0",
            runs = new[]
            {
                new
                {
                    tool = new { driver = new { name = tool, rules = new[] { rule } } },
                    results = new[]
                    {
                        new
                        {
                            ruleId,
                            level = "error",
                            message = new { text = message },
                            locations = new[] { new { physicalLocation = new { artifactLocation = new { uri = "src/web/config.ts" }, region } } }
                        }
                    }
                }
            }
        };
        return JsonSerializer.Serialize(doc);
    }

    private IReadOnlyList<Finding> Ingest(string sarif, string source = "scan")
    {
        _ws.WriteIngest("scan.sarif", sarif);
        var policy = _ws.WritePolicy($"ingest:\n  - name: {source}\n    path: scan.sarif\n");
        var context = new ReviewContext { RepoRoot = _ws.Repo, PolicyPath = policy, ChangedFiles = ["src/web/config.ts"] };
        return new SarifIngestSkill(() => _ws.Ingest).Evaluate(context).Where(f => f.Rule != GateLogic.ConfigurationRule).ToList();
    }

    [Fact]
    public void AGitleaksStyleResult_WithAKeyInTheMessageAndSnippet_PutsTheKeyInNoArtefact()
    {
        var sarif = Sarif("gitleaks", $"generic-api-key has detected secret for the key {FakeKey} in the file", snippet: $"const key = \"{FakeKey}\";",
            help: $"Rotate {FakeKey}");
        var findings = Ingest(sarif);

        var finding = Assert.Single(findings);
        Assert.True(finding.IsSecret);
        Assert.DoesNotContain(FakeKey, finding.Message);
        Assert.Contains(PolicySecretMasker.Mask, finding.Message);

        var dir = Path.Combine(_ws.Root, "out");
        var routing = new RoutingResult { SuggestedReviewers = [new SuggestedReviewer { Login = "acme-reviewer" }] };
        ArtifactWriter.Write(dir, findings.Select(f => f with { Severity = Severity.Major }).ToList(), routing: routing);

        foreach (var name in new[] { "findings.json", "report.md", "results.sarif", "routing.json" })
        {
            var text = File.ReadAllText(Path.Combine(dir, name));
            Assert.DoesNotContain(FakeKey, text);
            Assert.DoesNotContain("QQQQQQQQ", text);
        }
        Assert.DoesNotContain("const key", File.ReadAllText(Path.Combine(dir, "findings.json")));
    }

    [Fact]
    public void AnOrdinaryScannersMessage_IsMaskedToo()
    {
        var finding = Assert.Single(Ingest(Sarif("semgrep", $"Hard-coded credential {FakeKey} found"), "deps"));
        Assert.False(finding.IsSecret);
        Assert.DoesNotContain(FakeKey, finding.Message);
    }

    [Fact]
    public void ARuleDescriptionUsedAsTheMessage_IsMasked()
    {
        var sarif = Sarif("gitleaks", "").Replace("\"message\":{\"text\":\"\"}", "\"message\":{}");
        var finding = Assert.Single(Ingest(sarif.Replace("Description ", $"Leaks {FakeKey} ")));
        Assert.DoesNotContain(FakeKey, finding.Message);
    }

    [Fact]
    public void AKeyThatStraddlesTheCap_IsMaskedBeforeTheCut()
    {
        var max = IngestLimits.MaxMessageLength;
        for (var offset = 1; offset < FakeKey.Length; offset++)
        {
            var text = string.Concat(Enumerable.Repeat("word ", max)).Substring(0, max - offset) + " " + FakeKey + " tail";
            // The key starts one character after a space and the cap falls `offset` characters into it.
            var cleaned = SarifIngest.Clean(text, max);
            Assert.DoesNotContain("AKIA", cleaned);
            Assert.DoesNotContain("QQQQ", cleaned);
            Assert.True(cleaned.Length <= max + 3);
        }

        var finding = Assert.Single(Ingest(Sarif("gitleaks", string.Concat(Enumerable.Repeat("word ", max / 5 - 3)) + FakeKey + " tail")));
        Assert.DoesNotContain("AKIA", finding.Message);
        Assert.DoesNotContain("QQQQ", finding.Message);
    }

    [Fact]
    public void ALongTextWithNoWhitespace_BecomesTheMask()
    {
        var cleaned = SarifIngest.Clean(new string('a', IngestLimits.MaxMessageLength * 10 + 1), IngestLimits.MaxMessageLength);
        Assert.Equal(PolicySecretMasker.Mask + "...", cleaned);
    }

    [Fact]
    public void InvisibleCharactersInsideAKey_AreStrippedBeforeMasking()
    {
        var split = FakeKey[..8] + "​" + FakeKey[8..];
        Assert.DoesNotContain("AKIA", SarifIngest.Clean($"found {split} here", IngestLimits.MaxMessageLength));
    }

    [Theory]
    [InlineData("sec​ret")]
    [InlineData("SeCrEt")]
    [InlineData("a-sec.ret-scan")]
    [InlineData("s­ecrets")]
    public void ASecretTag_IsRecognisedWhateverSeparatesItsLetters(string tag)
    {
        var tags = JsonSerializer.Serialize(new[] { "security", tag });
        Assert.True(Assert.Single(Ingest(Sarif("scan", "Possible credential", tagsJson: tags), "deps")).IsSecret);
    }

    [Fact]
    public void ASecretTagAfterManyOtherTags_IsStillRecognised()
    {
        var tags = Enumerable.Range(0, 64).Select(i => "junk" + i).Append("secret").ToList();
        Assert.Equal(65, tags.Count);
        Assert.True(Assert.Single(Ingest(Sarif("scan", "Possible credential", tagsJson: JsonSerializer.Serialize(tags)), "deps")).IsSecret);

        var many = Enumerable.Range(0, 5000).Select(i => "junk" + i).Append("sec​ret").ToList();
        Assert.True(Assert.Single(Ingest(Sarif("scan", "Possible credential", tagsJson: JsonSerializer.Serialize(many)), "deps")).IsSecret);
    }

    [Fact]
    public void TagsWithoutTheWord_DoNotMarkAFinding()
    {
        var tags = JsonSerializer.Serialize(new[] { "security", "sec", "ret", "style" });
        Assert.False(Assert.Single(Ingest(Sarif("scan", "Possible credential", tagsJson: tags), "deps")).IsSecret);
    }
}
