using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Core;

/// <summary>The "Review details" block of report.md: structure, commits, file lists and caps, skip reasons, redaction and escaping of file names, run configuration.</summary>
public class ReviewDetailsTests
{
    private const string BaseSha = "0123456789abcdef0123456789abcdef01234567";
    private const string HeadSha = "fedcba9876543210fedcba9876543210fedcba98";

    private static ReviewRunConfiguration Config(bool ai = false) => new()
    {
        EipVersion = "1.5.0+abcdef123456",
        EipCommit = "abcdef1234567890abcdef1234567890abcdef12",
        PolicySource = "base",
        RepositoryPolicyRead = true,
        AiEnabled = ai,
        AiProvider = "anthropic",
        AiModel = "synthetic-model-1",
        Gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false },
        RunId = "424242"
    };

    private static ReviewDetails Details(IReadOnlyList<string>? reviewed = null, IReadOnlyList<ReviewDetailsSkippedFile>? skipped = null, ReviewRunConfiguration? config = null) =>
        new(BaseSha, HeadSha, reviewed ?? ["src/orders/checkout.ts"], skipped ?? [], config ?? Config());

    private static List<string> Section(ReviewDetails? details)
    {
        var lines = new List<string>();
        ReviewDetailsMarkdown.AppendSection(lines, details);
        return lines;
    }

    private static int CountOf(IEnumerable<string> lines, string value) => lines.Count(l => l == value);

    [Fact]
    public void Block_IsCollapsed_WithFourNestedCollapsedSections()
    {
        var lines = Section(Details(skipped: [new("docs/diagram.png", ReviewDetailsSkipReason.Binary)]));

        Assert.Equal("<details>", lines[0]);
        Assert.Equal("<summary><strong>Review details</strong></summary>", lines[1]);
        Assert.Equal(5, CountOf(lines, "<details>"));
        Assert.Equal(5, CountOf(lines, "</details>"));
        Assert.DoesNotContain(lines, l => l.Contains("open", StringComparison.Ordinal) && l.StartsWith("<details", StringComparison.Ordinal));
        Assert.Contains("<summary>Commits</summary>", lines);
        Assert.Contains("<summary>Files reviewed (1)</summary>", lines);
        Assert.Contains("<summary>Files skipped (1)</summary>", lines);
        Assert.Contains("<summary>Run configuration</summary>", lines);
        Assert.Equal("</details>", lines[^2]);
        Assert.Equal("", lines[^1]);
    }

    [Fact]
    public void NoDetails_AppendsNothing()
    {
        Assert.Empty(Section(null));
    }

    [Fact]
    public void Commits_AreShortShasInCodeSpans_NotLinks()
    {
        var lines = Section(Details());
        Assert.Contains("- Base: `0123456`", lines);
        Assert.Contains("- Head: `fedcba9`", lines);
        Assert.DoesNotContain(lines, l => l.Contains("](", StringComparison.Ordinal));
    }

    [Fact]
    public void Commits_ThatAreNotCommitIds_ShowADash()
    {
        var lines = Section(new ReviewDetails("main`](https://example.invalid)", null, [], [], Config()));
        Assert.Contains("- Base: —", lines);
        Assert.Contains("- Head: —", lines);
    }

    [Fact]
    public void Files_AreSortedCodeSpans_AndEmptyListsSaySo()
    {
        var lines = Section(Details(reviewed: ["src/b.ts", "src/a.ts"]));
        var a = lines.IndexOf("- `src/a.ts`");
        var b = lines.IndexOf("- `src/b.ts`");
        Assert.True(a > 0 && b > a);
        Assert.Contains("No file was skipped.", lines);
        Assert.Contains("No file was reviewed.", Section(Details(reviewed: [])));
    }

    [Fact]
    public void FilesReviewed_AreCappedAt100_ThenCounted()
    {
        var files = Enumerable.Range(0, 130).Select(i => $"src/orders/file{i:D3}.ts").ToList();
        var lines = Section(Details(reviewed: files));

        Assert.Contains("<summary>Files reviewed (130)</summary>", lines);
        Assert.Equal(100, lines.Count(l => l.StartsWith("- `src/orders/file", StringComparison.Ordinal)));
        Assert.Contains("- … and 30 more", lines);
    }

    [Fact]
    public void FileLists_StayWithinTheCharacterBudget()
    {
        var files = Enumerable.Range(0, 100).Select(i => $"src/{new string('a', 190)}{i:D3}.ts").ToList();
        var lines = Section(Details(reviewed: files));
        var listed = lines.Where(l => l.StartsWith("- `src/", StringComparison.Ordinal)).ToList();

        Assert.True(listed.Sum(l => l.Length + 1) <= ReviewDetailsMarkdown.MaxListChars);
        Assert.True(listed.Count < 100);
        Assert.Contains($"- … and {100 - listed.Count} more", lines);
    }

    [Fact]
    public void SkippedFiles_NameTheirReason()
    {
        var skipped = new List<ReviewDetailsSkippedFile>
        {
            new("src/generated/client.ts", ReviewDetailsSkipReason.Generated),
            new("vendor/lib.js", ReviewDetailsSkipReason.Vendored),
            new("docs/diagram.png", ReviewDetailsSkipReason.Binary),
            new("data/big.json", ReviewDetailsSkipReason.TooLarge),
            new("package-lock.json", ReviewDetailsSkipReason.ExcludedByPolicy),
            new("src/legacy/old.ts", ReviewDetailsSkipReason.Deleted),
        };
        var lines = Section(Details(skipped: skipped));

        Assert.Contains("<summary>Files skipped (6)</summary>", lines);
        Assert.Contains("- `src/generated/client.ts` (generated)", lines);
        Assert.Contains("- `vendor/lib.js` (vendored)", lines);
        Assert.Contains("- `docs/diagram.png` (binary)", lines);
        Assert.Contains("- `data/big.json` (too large)", lines);
        Assert.Contains("- `package-lock.json` (excluded by policy)", lines);
        Assert.Contains("- `src/legacy/old.ts` (deleted)", lines);
    }

    [Theory]
    [InlineData("src/`evil`.ts", "- `src/evil.ts`")]
    [InlineData("src/a|b.ts", "- `src/a|b.ts`")]
    [InlineData("src/<img src=x onerror=alert(1)>.ts", "- `src/<img src=x onerror=alert(1)>.ts`")]
    [InlineData("src/</details>.ts", "- `src/</details>.ts`")]
    [InlineData("src/line\nbreak.ts", "- `src/line break.ts`")]
    [InlineData("src/‮gnp.ts", "- `src/gnp.ts`")]
    [InlineData("src/zero​width.ts", "- `src/zerowidth.ts`")]
    [InlineData("src/@acme-co/team.ts", "- `src/@acme-co/team.ts`")]
    [InlineData("src/https://example.invalid/x.ts", "- `src/https://example.invalid/x.ts`")]
    public void HostileFileNames_StayInsideOneCodeSpan(string path, string expected)
    {
        var lines = Section(Details(reviewed: [path]));
        Assert.Contains(expected, lines);
        // Every line of the block is either markup that EIP writes or a list entry whose path is one code span with no backtick inside.
        foreach (var line in lines.Where(l => l.StartsWith("- `", StringComparison.Ordinal)))
            Assert.Equal(2, line.Count(c => c == '`'));
    }

    [Fact]
    public void Builder_MapsTheFilterReasons_AndClassifiesExcludedPaths()
    {
        var diff = "diff --git a/src/legacy/old.ts b/src/legacy/old.ts\ndeleted file mode 100644\n--- a/src/legacy/old.ts\n+++ /dev/null\n@@ -1,1 +0,0 @@\n-old\n";
        var filter = new List<ReviewSkippedFile>
        {
            new("docs/diagram.png", ReviewSkipReason.Binary),
            new("data/big.json", ReviewSkipReason.OverSizeLimit),
            new("src/legacy/old.ts", ReviewSkipReason.Missing),
            new("libs/submodule", ReviewSkipReason.Missing),
            new("src/locked.ts", ReviewSkipReason.Unreadable),
        };
        var excluded = new[] { "src/generated/client.ts", "src/Api.g.cs", "web/node_modules/pkg/index.js", "vendor/lib.js", "package-lock.json" };

        var details = ReviewDetailsBuilder.Build(BaseSha, HeadSha, ["src/orders/checkout.ts"], filter, excluded, diff, Config());
        var reasons = details.SkippedFiles.ToDictionary(f => f.Path, f => f.Reason);

        Assert.Equal(ReviewDetailsSkipReason.Binary, reasons["docs/diagram.png"]);
        Assert.Equal(ReviewDetailsSkipReason.TooLarge, reasons["data/big.json"]);
        Assert.Equal(ReviewDetailsSkipReason.Deleted, reasons["src/legacy/old.ts"]);
        Assert.Equal(ReviewDetailsSkipReason.NotARegularFile, reasons["libs/submodule"]);
        Assert.Equal(ReviewDetailsSkipReason.Unreadable, reasons["src/locked.ts"]);
        Assert.Equal(ReviewDetailsSkipReason.Generated, reasons["src/generated/client.ts"]);
        Assert.Equal(ReviewDetailsSkipReason.Generated, reasons["src/Api.g.cs"]);
        Assert.Equal(ReviewDetailsSkipReason.Vendored, reasons["web/node_modules/pkg/index.js"]);
        Assert.Equal(ReviewDetailsSkipReason.Vendored, reasons["vendor/lib.js"]);
        Assert.Equal(ReviewDetailsSkipReason.ExcludedByPolicy, reasons["package-lock.json"]);
        Assert.Equal(new[] { "src/orders/checkout.ts" }, details.ReviewedFiles);
    }

    [Fact]
    public void Builder_NormalisesThenRedacts_EveryPath()
    {
        var patterns = new List<SecretPattern>();
        string Redact(string p) => SecretRedactionService.Redact(p, patterns);

        // A built-in PII pattern (an e-mail address) split by a zero-width space still matches, because the path is normalised first.
        var details = ReviewDetailsBuilder.Build(BaseSha, HeadSha,
            ["docs/someone​@example.com.md"],
            [new ReviewSkippedFile("assets/someone@example.com.png", ReviewSkipReason.Binary)],
            ["vendor/someone@example.com/lib.js"],
            null, Config(), Redact);

        Assert.Equal("docs/[REDACTED:email]", Assert.Single(details.ReviewedFiles));
        Assert.All(details.SkippedFiles, f => Assert.DoesNotContain("example.com", f.Path, StringComparison.Ordinal));
        Assert.DoesNotContain(Section(details), l => l.Contains("someone", StringComparison.Ordinal));
    }

    [Fact]
    public void RunConfiguration_NamesVersionPolicyAiGateAndRunId()
    {
        var lines = ReviewDetailsMarkdown.ConfigurationLines(Config(ai: true));
        Assert.Equal(new[]
        {
            "- EIP version: `1.5.0` (`abcdef1`)",
            "- Policy: repository policy from the base branch",
            "- AI review: on (provider `anthropic`, model `synthetic-model-1`)",
            "- Gate: fails on Major or above",
            "- Run id: `424242`"
        }, lines);
    }

    [Fact]
    public void RunConfiguration_DefaultPolicy_AiOff_AdvisoryGate()
    {
        var config = Config() with
        {
            RepositoryPolicyRead = false,
            OrgPolicyApplied = true,
            EipCommit = null,
            RunId = null,
            Gate = new GateConfig { FailThreshold = Severity.Blocker, AdvisoryOnly = true, NewFindingsOnly = true }
        };
        var lines = ReviewDetailsMarkdown.ConfigurationLines(config);

        Assert.Contains("- EIP version: `1.5.0`", lines);
        Assert.Contains("- Policy: EIP default policy (no repository policy file), with the organisation policy", lines);
        Assert.Contains("- AI review: off", lines);
        Assert.Contains("- Gate: advisory only (findings of Blocker or above are reported, the check does not fail); new findings only", lines);
        Assert.Contains("- Run id: —", lines);
        Assert.DoesNotContain(lines, l => l.Contains("anthropic", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("head", "repository policy from the pull request")]
    [InlineData(null, "repository policy from the pull request")]
    [InlineData("head-fallback", "repository policy from the pull request (the base branch has no policy file)")]
    public void RunConfiguration_PolicySource(string? source, string expected)
    {
        Assert.Contains($"- Policy: {expected}", ReviewDetailsMarkdown.ConfigurationLines(Config() with { PolicySource = source }));
    }

    [Fact]
    public void ReportMd_EndsWithTheBlock_AndLeavesItOutWhenNull()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-review-details-{Guid.NewGuid():N}");
        try
        {
            var finding = new Finding { Id = "X-1", Severity = Severity.Minor, Rule = "X", Message = "m", File = "src/a.ts", Category = "c", Confidence = 1.0 };
            ArtifactWriter.Write(dir, [finding], reviewDetails: Details());
            var report = File.ReadAllText(Path.Combine(dir, "report.md"));
            var findingsAt = report.IndexOf("<summary><strong>Findings (1)</strong></summary>", StringComparison.Ordinal);
            var detailsAt = report.IndexOf("<summary><strong>Review details</strong></summary>", StringComparison.Ordinal);
            Assert.True(findingsAt > 0 && detailsAt > findingsAt, report);
            Assert.EndsWith("</details>" + Environment.NewLine, report);

            ArtifactWriter.Write(dir, [finding]);
            Assert.DoesNotContain("Review details", File.ReadAllText(Path.Combine(dir, "report.md")));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}

public class ReviewDetailsPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-review-details-policy-{Guid.NewGuid():N}");

    public ReviewDetailsPolicyTests() => Directory.CreateDirectory(_dir);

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
        Assert.True(PolicyLoader.LoadReportReviewDetails(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportReviewDetails(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportReviewDetails(Write("report:\n  walkthrough:\n    enabled: false\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportReviewDetails(Write("report:\n  reviewDetails: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportReviewDetails(Write("report:\n  reviewDetails: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportReviewDetails(Write("report:\n  reviewDetails: off\n")).Enabled);
    }

    [Fact]
    public void AnUnrecognisedValue_StaysOn_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  reviewDetails: maybe\n");
        Assert.True(PolicyLoader.LoadReportReviewDetails(path).Enabled);
        Assert.Equal("report.reviewDetails: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(ReviewHost.PolicyDiagnostics.StructureWarnings(Write("report:\n  reviewDetails: false\n")));
    }
}
