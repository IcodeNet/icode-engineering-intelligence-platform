using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The "Since last review" block: the lookup result is validated (hostile values are dropped or refuse the file), findings are grouped by their version 2
/// fingerprint without AI or EIP-Config findings, the block matches its golden text, untrusted text stays inside code spans, the block keeps its size budget,
/// each status that compares nothing gives one line, and the policy key is on by default. The block never changes a finding or the gate.
/// </summary>
public class SinceLastReviewTests : IDisposable
{
    private const string PreviousHead = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Head = "cccccccccccccccccccccccccccccccccccccccc";
    private const string CommitSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly string Fp1 = new('1', 32);
    private static readonly string Fp2 = new('2', 32);
    private static readonly string Fp3 = new('3', 32);
    private static readonly string Fp4 = new('4', 32);
    private const string RunUrl = "https://github.com/acme-co/acme-orders-web/actions/runs/";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-since-{Guid.NewGuid():N}");

    public SinceLastReviewTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private static Finding F(string fp, Severity severity, string rule, string file, string? plugin = null, bool suppressed = false, string? source = null) => new()
    {
        Id = rule,
        Severity = severity,
        Rule = rule,
        Message = "message",
        File = file,
        Category = "Test",
        FingerprintV2 = fp,
        SourcePlugin = plugin,
        IsSuppressed = suppressed,
        SuppressionSource = source
    };

    private static PreviousReview Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return PreviousReviewFile.Parse(doc.RootElement);
    }

    private static string Found(string extra = "", string findings = "[]") =>
        "{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"found\",\"previousRunId\":4242,\"previousHeadSha\":\"" + PreviousHead
        + "\",\"compareStatus\":\"ahead\",\"commitsTotal\":1,\"commits\":[{\"sha\":\"" + CommitSha + "\",\"subject\":\"Fix the price rounding\",\"merge\":false}],"
        + "\"files\":[\"src/orders/pricing.ts\",\"README.md\"],\"findings\":" + findings + extra + "}";

    private static PreviousReview Golden() => Parse(Found(findings:
        "[{\"fingerprint\":\"" + Fp1 + "\",\"rule\":\"CustomRules\",\"file\":\"src/orders/pricing.ts\",\"severity\":\"Major\"},"
        + "{\"fingerprint\":\"" + Fp2 + "\",\"rule\":\"ArchitectureBoundary\",\"file\":\"src/orders/api.ts\",\"severity\":\"Major\"}]"));

    private static IReadOnlyList<Finding> GoldenCurrent() =>
    [
        F(Fp1, Severity.Major, "CustomRules", "src/orders/pricing.ts"),
        F(Fp3, Severity.Minor, "TestExpectation", "src/orders/pricing.ts"),
        F(Fp2, Severity.Major, "ArchitectureBoundary", "src/orders/api.ts", suppressed: true, source: "policy"),
        F(Fp4, Severity.Minor, "AICodeReview", "src/orders/pricing.ts", plugin: AIPluginNames.AICodeReview),
        F(new string('5', 32), Severity.Info, GateLogic.ConfigurationRule, "")
    ];

    private static List<string> Section(SinceLastReview? block)
    {
        var lines = new List<string>();
        SinceLastReviewMarkdown.AppendSection(lines, block, RunUrl);
        return lines;
    }

    [Fact]
    public void TheBlock_MatchesItsGoldenText()
    {
        var block = SinceLastReviewBuilder.Build(Golden(), GoldenCurrent(), ["src/orders/pricing.ts", "src/orders/api.ts"], Head, null);
        var expected = new[]
        {
            "<!-- eip-since-last-review:start -->",
            "<details>",
            "<summary><strong>Since last review (commit aaaaaaa → ccccccc): 1 new, 1 fixed, 1 still open</strong></summary>",
            "",
            "EIP last reviewed this pull request at commit [`aaaaaaa`](https://github.com/acme-co/acme-orders-web/commit/" + PreviousHead + ") (run [`4242`](https://github.com/acme-co/acme-orders-web/actions/runs/4242)); this run reviews commit [`ccccccc`](https://github.com/acme-co/acme-orders-web/commit/" + Head + "). "
                + "Findings are matched by their finding id: the version 2 fingerprint, which stays the same when lines move. This block is for information only: the full review below decides the merge check. "
                + "AI findings and EIP configuration notes (`EIP-Config`) are left out, because the wording of an AI finding, and so its id, changes between runs.",
            "",
            "Commits since (1) · Files changed since (1) · New (1) · Fixed (1) · Still open (1)",
            "",
            "**Commits since (1)**",
            "",
            "- [`bbbbbbb`](https://github.com/acme-co/acme-orders-web/commit/" + CommitSha + ") `Fix the price rounding`",
            "",
            "**Files changed since (1)**",
            "",
            "- `src/orders/pricing.ts`",
            "",
            "**New since last review (1)**",
            "",
            "| Severity | Rule | File | Finding id |",
            "|----------|------|------|------------|",
            $"| Minor | TestExpectation | `src/orders/pricing.ts` | `{Fp3}` |",
            "",
            "**Fixed since last review (1)**",
            "",
            "| Severity | Rule | File | Finding id | In this run |",
            "|----------|------|------|------------|-------------|",
            $"| Major | ArchitectureBoundary | `src/orders/api.ts` | `{Fp2}` | suppressed |",
            "",
            "**Still open (1)**",
            "",
            "| Severity | Rule | File | Finding id |",
            "|----------|------|------|------------|",
            $"| Major | CustomRules | `src/orders/pricing.ts` | `{Fp1}` |",
            "",
            "</details>",
            "<!-- eip-since-last-review:end -->",
            ""
        };
        Assert.Equal(expected, Section(block));
    }

    [Fact]
    public void Groups_LeaveOutAiAndConfigFindings_AndNameTheStateOfAFixedFinding()
    {
        var previous = Parse(Found(findings:
            "[{\"fingerprint\":\"" + Fp1 + "\",\"rule\":\"A\",\"file\":\"a.ts\",\"severity\":\"Minor\"},"
            + "{\"fingerprint\":\"" + Fp2 + "\",\"rule\":\"B\",\"file\":\"b.ts\",\"severity\":\"Minor\"},"
            + "{\"fingerprint\":\"" + Fp3 + "\",\"rule\":\"C\",\"file\":\"c.ts\",\"severity\":\"Minor\"}]"));
        var current = new List<Finding>
        {
            F(Fp1, Severity.Minor, "A", "a.ts", suppressed: true, source: BaselineDecisions.SuppressionSource),
            F(Fp4, Severity.Minor, "AICodeReview", "a.ts", plugin: AIPluginNames.AICodeReview),
        };
        var block = SinceLastReviewBuilder.Build(previous, current, [], Head, null);
        Assert.Empty(block.New);
        Assert.Empty(block.StillOpen);
        Assert.Equal(new[] { "dismissed", "fixed or no longer detected", "fixed or no longer detected" }, block.Fixed.Select(r => r.InThisRun));
        Assert.Equal("compared", block.Status);
    }

    [Fact]
    public void TheBlock_NeverChangesTheCurrentFindings()
    {
        var current = GoldenCurrent();
        var before = current.Select(f => f with { }).ToList();
        SinceLastReviewBuilder.Build(Golden(), current, [], Head, null);
        Assert.Equal(before, current);
    }

    [Fact]
    public void HostileValues_AreDroppedOrCut()
    {
        var hostileFindings = "[{\"fingerprint\":\"" + new string('a', 32).ToUpperInvariant() + "\",\"rule\":\"A\"},"
            + "{\"fingerprint\":\"" + Fp2 + "\",\"rule\":\"[x](https://example.test)\",\"file\":\"" + new string('a', 5000) + "\",\"severity\":\"Critical\"},"
            + "{\"fingerprint\":\"" + Fp2 + "\",\"rule\":\"Dup\"},"
            + "{\"fingerprint\":12,\"rule\":\"N\"}, \"text\", null]";
        var previous = Parse(Found(",\"previousPolicySha256\":\"not-a-hash\"", hostileFindings).Replace("\"commitsTotal\":1", "\"commitsTotal\":-4", StringComparison.Ordinal));
        var only = Assert.Single(previous.Findings);
        Assert.Equal(Fp2, only.Fingerprint);
        Assert.Null(only.Rule);
        Assert.Null(only.Severity);
        Assert.Equal(PreviousReviewFile.MaxText, only.File!.Length);
        Assert.Null(previous.PolicySha256);
        Assert.Equal(1, previous.CommitsTotal);
    }

    [Theory]
    [InlineData("{\"kind\":\"other\",\"schemaVersion\":\"1.0\",\"status\":\"found\"}")]
    [InlineData("{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"2.0\",\"status\":\"found\"}")]
    [InlineData("{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"merged\"}")]
    [InlineData("{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"found\",\"previousRunId\":1,\"previousHeadSha\":\"abc\",\"compareStatus\":\"ahead\"}")]
    [InlineData("{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"found\",\"previousRunId\":-1,\"previousHeadSha\":\"" + PreviousHead + "\",\"compareStatus\":\"ahead\"}")]
    [InlineData("{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"found\",\"previousRunId\":1,\"previousHeadSha\":\"" + PreviousHead + "\",\"compareStatus\":\"diverged\"}")]
    [InlineData("[]")]
    public void AFileOutsideItsContract_IsRefused(string json)
    {
        var previous = Parse(json);
        Assert.Equal("refused", previous.Status);
        Assert.Equal("unreadable", previous.Reason);
    }

    [Fact]
    public void Load_IsNullWithoutAPath_AndRefusesWhatItCannotTrust()
    {
        Assert.Null(PreviousReviewFile.Load(null, _dir));
        Assert.Null(PreviousReviewFile.Load(" ", _dir));
        var outside = Path.Combine(_dir, "outside");
        var checkout = Path.Combine(_dir, "checkout");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(checkout);

        var missing = PreviousReviewFile.Load(Path.Combine(outside, "missing.json"), checkout)!;
        Assert.Equal(("unavailable", "no-lookup"), (missing.Status, missing.Reason));

        var inside = Path.Combine(checkout, "previous-review.json");
        File.WriteAllText(inside, Found());
        Assert.Equal(("refused", "inside-checkout"), (PreviousReviewFile.Load(inside, checkout)!.Status, PreviousReviewFile.Load(inside, checkout)!.Reason));

        var broken = Path.Combine(outside, "broken.json");
        File.WriteAllText(broken, "{\"kind\":");
        Assert.Equal("refused", PreviousReviewFile.Load(broken, checkout)!.Status);

        var deep = Path.Combine(outside, "deep.json");
        File.WriteAllText(deep, new string('[', 64) + new string(']', 64));
        Assert.Equal("refused", PreviousReviewFile.Load(deep, checkout)!.Status);

        var good = Path.Combine(outside, "good.json");
        File.WriteAllText(good, Found());
        Assert.Equal("found", PreviousReviewFile.Load(good, checkout)!.Status);
    }

    [Fact]
    public void UntrustedText_StaysInCodeSpans_AndIsRedacted()
    {
        var subject = "Close </details> @acme-co/admins [x](https://example.test) ``` ‮gnp.exe\u0007 token=SECRET123";
        var file = "src/a|b.ts\n<!-- eip-since-last-review:end -->";
        var json = "{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"found\",\"previousRunId\":7,\"previousHeadSha\":\"" + PreviousHead
            + "\",\"compareStatus\":\"ahead\",\"commits\":[{\"sha\":\"" + CommitSha + "\",\"subject\":" + JsonSerializer.Serialize(subject) + "}],"
            + "\"files\":[" + JsonSerializer.Serialize(file) + "],\"findings\":[{\"fingerprint\":\"" + Fp2 + "\",\"rule\":\"A\",\"file\":" + JsonSerializer.Serialize(file) + ",\"severity\":\"Minor\"}]}";
        var block = SinceLastReviewBuilder.Build(Parse(json), [], [file], Head, null, text => text.Replace("SECRET123", "[REDACTED]", StringComparison.Ordinal));
        var lines = Section(block);
        var text = string.Join("\n", lines);

        Assert.DoesNotContain("SECRET123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("‮", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", text, StringComparison.Ordinal);
        Assert.Single(lines, l => l == SinceLastReviewMarkdown.EndMarker);
        Assert.Single(lines, l => l == "</details>");
        var commitLine = Assert.Single(lines, l => l.StartsWith("- [`bbbbbbb`](", StringComparison.Ordinal));
        Assert.Matches("^- \\[`bbbbbbb`\\]\\(https://github\\.com/acme-co/acme-orders-web/commit/b{40}\\) `[^`]+`$", commitLine);
        Assert.True(commitLine.Length <= 120 + SinceLastReviewMarkdown.SubjectMax, commitLine);
        var fixedRow = Assert.Single(lines, l => l.Contains(Fp2, StringComparison.Ordinal));
        Assert.Contains("a\\|b.ts", fixedRow, StringComparison.Ordinal);
        Assert.Equal(6, fixedRow.Count(c => c == '|') - 1);
    }

    [Fact]
    public void CommitIds_AreNotLinked_WithoutARunUrl()
    {
        var lines = new List<string>();
        SinceLastReviewMarkdown.AppendSection(lines, SinceLastReviewBuilder.Build(Golden(), GoldenCurrent(), [], Head, null), null);
        Assert.Contains("- `bbbbbbb` `Fix the price rounding`", lines);
        Assert.DoesNotContain(lines, l => l.Contains("/commit/", StringComparison.Ordinal));
    }

    [Fact]
    public void TheBlock_StaysWithinItsSizeBudget()
    {
        var commits = string.Join(",", Enumerable.Range(0, 250).Select(i => "{\"sha\":\"" + i.ToString("x40") + "\",\"subject\":\"" + new string('s', 900) + "\"}"));
        var files = Enumerable.Range(0, 400).Select(i => $"src/{new string('f', 180)}/{i}.ts").ToList();
        var findings = string.Join(",", Enumerable.Range(0, 500).Select(i => "{\"fingerprint\":\"" + i.ToString("x32") + "\",\"rule\":\"R\",\"file\":\"" + files[i % files.Count] + "\",\"severity\":\"Minor\"}"));
        var json = "{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"found\",\"previousRunId\":7,\"previousHeadSha\":\"" + PreviousHead
            + "\",\"compareStatus\":\"ahead\",\"commitsTotal\":900,\"commits\":[" + commits + "],\"files\":" + JsonSerializer.Serialize(files) + ",\"findings\":[" + findings + "]}";
        var current = Enumerable.Range(1000, 300).Select(i => F(i.ToString("x32"), Severity.Major, "R", files[i % files.Count])).ToList();
        var block = SinceLastReviewBuilder.Build(Parse(json), current, files, Head, null);
        var lines = Section(block);
        var body = lines.Skip(1).TakeWhile(l => l != SinceLastReviewMarkdown.EndMarker);

        Assert.True(body.Sum(l => l.Length + 1) <= SinceLastReviewMarkdown.MaxChars);
        Assert.Contains(lines, l => l.StartsWith("<summary><strong>Since last review (commit aaaaaaa → ccccccc): 300 new, 500 fixed, 0 still open", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("- … and ", StringComparison.Ordinal));
    }

    [Fact]
    public void Signals_AddOneNoteEach()
    {
        var policy = new string('a', 64);
        var json = Found(",\"workflowMismatch\":true,\"trustedPathsChanged\":true,\"previousPolicySha256\":\"" + policy + "\"")
            .Replace("\"merge\":false", "\"merge\":true", StringComparison.Ordinal)
            .Replace("\"compareStatus\":\"ahead\"", "\"compareStatus\":\"identical\"", StringComparison.Ordinal);
        var block = SinceLastReviewBuilder.Build(Parse(json), [], ["src/orders/pricing.ts"], Head, new string('b', 64));
        Assert.Equal("no-new-commits", block.Status);
        var notes = Section(block).Where(l => l.StartsWith("> ", StringComparison.Ordinal)).ToList();
        Assert.Equal(5, notes.Count);
        Assert.Contains(notes, n => n.Contains("No new commits since the last review", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("was not the same on the earlier run's commits", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("`.github/workflows/`, `.github/eip/` or the policy file", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("The effective policy changed", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("include a merge", StringComparison.Ordinal));
        Assert.Equal(new[] { "src/orders/pricing.ts" }, block.Files);
    }

    [Theory]
    [InlineData("fork", null, "**Since last review is not built for fork pull requests.**")]
    [InlineData("not-default-base", null, "**Since last review is built only for pull requests into the default branch.**")]
    [InlineData("rewritten", null, "**Since last review: full review only.** The last reviewed commit `aaaaaaa` is not in the history of this branch")]
    [InlineData("no-previous-run", null, "**Since last review: nothing to compare with.**")]
    [InlineData("unavailable", "api-failed", "Reason `api-failed`: the GitHub API did not answer")]
    [InlineData("refused", "head-mismatch", "**Since last review: the earlier run was not used.** Reason `head-mismatch`: the earlier `findings.json` names another head commit")]
    [InlineData("refused", "made-up-code", "Reason `made-up-code`, which this version of EIP does not describe.")]
    public void AStatusThatComparesNothing_GivesOneLine(string status, string? reason, string expected)
    {
        var json = "{\"kind\":\"eip-previous-review\",\"schemaVersion\":\"1.0\",\"status\":\"" + status + "\",\"previousHeadSha\":\"" + PreviousHead + "\""
            + (reason == null ? "" : ",\"reason\":\"" + reason + "\"") + ",\"findings\":[{\"fingerprint\":\"" + Fp1 + "\"}]}";
        var lines = Section(SinceLastReviewBuilder.Build(Parse(json), GoldenCurrent(), [], Head, null));
        Assert.Equal(4, lines.Count);
        Assert.Equal(SinceLastReviewMarkdown.StartMarker, lines[0]);
        Assert.Contains(expected, lines[1], StringComparison.Ordinal);
        Assert.Equal(SinceLastReviewMarkdown.EndMarker, lines[2]);
        Assert.DoesNotContain("<details>", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void EveryReasonCode_HasAPlainEnglishText()
    {
        foreach (var (code, text) in SinceLastReviewMarkdown.Reasons)
        {
            Assert.Matches("^[a-z][a-z0-9-]+$", code);
            Assert.True(text.Length > 30, code);
        }
    }

    [Fact]
    public void TheReport_CarriesTheBlockAfterTheHeader_OnlyWhenGiven()
    {
        var withBlock = Path.Combine(_dir, "with");
        var without = Path.Combine(_dir, "without");
        var block = SinceLastReviewBuilder.Build(Golden(), GoldenCurrent(), ["src/orders/pricing.ts"], Head, null);
        ArtifactWriter.Write(withBlock, GoldenCurrent(), sinceLastReview: block, runUrlPrefix: RunUrl);
        ArtifactWriter.Write(without, GoldenCurrent());

        var report = File.ReadAllLines(Path.Combine(withBlock, "report.md"));
        var start = Array.IndexOf(report, SinceLastReviewMarkdown.StartMarker);
        Assert.True(start > 0);
        Assert.True(start < Array.FindIndex(report, l => l.StartsWith("<summary><strong>Findings (", StringComparison.Ordinal)));
        Assert.Single(report, l => l == SinceLastReviewMarkdown.EndMarker);
        Assert.DoesNotContain(File.ReadAllLines(Path.Combine(without, "report.md")), l => l.Contains("eip-since-last-review", StringComparison.Ordinal));
    }
}

public class SinceLastReviewPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-since-policy-{Guid.NewGuid():N}");

    public SinceLastReviewPolicyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void IsOnByDefault_AndOffOnlyWhenSetToFalse()
    {
        Assert.True(PolicyLoader.LoadReportSinceLastReview(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportSinceLastReview(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportSinceLastReview(Write("report:\n  sinceLastReview: {}\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportSinceLastReview(Write("report:\n  sinceLastReview:\n    enabled: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportSinceLastReview(Write("report:\n  sinceLastReview:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportSinceLastReview(Write("report:\n  sinceLastReview:\n    enabled: off\n")).Enabled);
    }

    [Fact]
    public void AnUnrecognisedValue_StaysOn_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  sinceLastReview:\n    enabled: maybe\n");
        Assert.True(PolicyLoader.LoadReportSinceLastReview(path).Enabled);
        Assert.Equal("report.sinceLastReview.enabled: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(ReviewHost.PolicyDiagnostics.StructureWarnings(Write("report:\n  sinceLastReview:\n    enabled: false\n")));
    }
}
