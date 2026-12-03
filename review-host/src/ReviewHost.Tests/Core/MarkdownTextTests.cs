using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class MarkdownTextTests : IDisposable
{
    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), $"eip-md-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
    }

    [Theory]
    [InlineData("Remove the hard-coded value from config.", "Remove the hard-coded value from config.")]
    [InlineData("Line one\r\nline two", "Line one line two")]
    [InlineData("a `b` c", "a \\`b\\` c")]
    [InlineData("a | b", "a \\| b")]
    [InlineData("[x](https://example.test)", "\\[x\\]\\(https\\://example.test\\)")]
    [InlineData("![](https://example.test/p.png)", "\\!\\[\\]\\(https\\://example.test/p.png\\)")]
    [InlineData("</details>", "&lt;/details&gt;")]
    [InlineData("<!-- REVIEW_HOST_REPORT -->", "&lt;\\!-- REVIEW\\_HOST\\_REPORT --&gt;")]
    [InlineData("<img src=x>", "&lt;img src=x&gt;")]
    [InlineData("Tom & Jerry", "Tom &amp; Jerry")]
    [InlineData("ping @acme-co/reviewers and @alice", "ping \u2060&#64;acme-co/reviewers and \u2060&#64;alice")]
    [InlineData("https://example.test/a", "https\\://example.test/a")]
    [InlineData("someone@example.com", "someone\u2060&#64;example.com")]
    [InlineData("www.example.com", "www\\.example.com")]
    [InlineData("see WWW.example.com and (www.example.com)", "see WWW\\.example.com and \\(www\\.example.com\\)")]
    [InlineData("awww.example.com stays", "awww.example.com stays")]
    [InlineData("mailto:a@example.com", "mailto\\:a\u2060&#64;example.com")]
    [InlineData("fixes #12 and GH-5", "fixes \\#\u206012 and GH\\-5")]
    [InlineData("**bold** _it_ # h + x", "\\*\\*bold\\*\\* \\_it\\_ \\# h \\+ x")]
    public void Escape_MakesDangerousTokensInert(string input, string expected) =>
        Assert.Equal(expected, MarkdownText.Escape(input));

    [Fact]
    public void Escape_TextWithoutLinkShapesOnlyGainsEscapes()
    {
        const string text = "Remove the hard-coded value from config.cs, line 12; see section 3.1 (done).";
        Assert.Equal("Remove the hard-coded value from config.cs, line 12; see section 3.1 \\(done\\).", MarkdownText.Escape(text));
    }

    [Fact]
    public void Escape_NullIsEmpty() => Assert.Equal("", MarkdownText.Escape(null));

    [Theory]
    [InlineData("src/app.ts", "`src/app.ts`")]
    [InlineData("a`b", "``a`b``")]
    [InlineData("`a`", "`` `a` ``")]
    [InlineData("a\nb", "`a b`")]
    public void CodeSpan_FencesBackticks(string input, string expected) =>
        Assert.Equal(expected, MarkdownText.CodeSpan(input));

    [Theory]
    [InlineData("https://docs.example.test/rules/x", "https://docs.example.test/rules/x")]
    [InlineData("https://docs.example.test/a)b", "https://docs.example.test/a%29b")]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("not a url", null)]
    public void SafeUrl_AllowsOnlyHttpUrls(string input, string? expected) =>
        Assert.Equal(expected, MarkdownText.SafeUrl(input));

    private string Report(Finding finding, ArtifactMetadata? metadata = null)
    {
        ArtifactWriter.Write(_outputDir, new[] { finding }, metadata);
        return File.ReadAllText(Path.Combine(_outputDir, "report.md"));
    }

    [Fact]
    public void Report_NormalFindingIsUnchanged()
    {
        var report = Report(new Finding
        {
            Id = "T-1", Severity = Severity.Major, Rule = "TestExpectation", Category = "Quality",
            Message = "Source changed without a matching test change.", File = "src/app.ts",
            Suggestion = "Add a test for the change."
        });
        Assert.Contains("- **Major** | TestExpectation | `src/app.ts`", report);
        Assert.Contains("  Source changed without a matching test change.", report);
        Assert.Contains("  Suggestion: Add a test for the change.", report);
    }

    [Fact]
    public void Report_FindingRowCarriesItsFindingId()
    {
        var report = Report(new Finding
        {
            Id = "T-2", Severity = Severity.Minor, Rule = "TestExpectation", Category = "Quality",
            Message = "Source changed without a matching test change.", File = "src/app.ts",
            FingerprintV2 = "0123456789abcdef0123456789abcdef"
        });
        Assert.Contains("  Finding id: `0123456789abcdef0123456789abcdef`", report);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-fingerprint`")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    public void Report_FindingIdIsLeftOutWhenItIsNotAFingerprint(string? fingerprint)
    {
        var report = Report(new Finding
        {
            Id = "T-3", Severity = Severity.Minor, Rule = "TestExpectation", Category = "Quality",
            Message = "Source changed without a matching test change.", File = "src/app.ts",
            FingerprintV2 = fingerprint
        });
        Assert.DoesNotContain("Finding id:", report);
    }

    internal const string AutolinkMessage =
        "contact someone@example.com, see https://example.com or www.example.com for details";

    internal static readonly string[] AutolinkFileNames =
    [
        "docs/someone@example.com.md",
        "docs/https://example.com.md",
        "docs/www.example.com.md"
    ];

    internal static IReadOnlyList<Finding> AutolinkFindings() =>
        AutolinkFileNames.Select((file, i) => new Finding
        {
            Id = $"T-{i + 1}", Severity = Severity.Minor, Rule = "R", Category = "C",
            Message = AutolinkMessage, Suggestion = AutolinkMessage, File = file
        }).ToList();

    [Fact]
    public void Report_FindingMessageAndSuggestionDoNotAutolink()
    {
        var report = Report(AutolinkFindings()[0]);
        Assert.Contains("  contact someone\u2060&#64;example.com, see https\\://example.com or www\\.example.com for details", report);
        Assert.Contains("  Suggestion: contact someone\u2060&#64;example.com, see https\\://example.com or www\\.example.com for details", report);
        Assert.DoesNotContain("https://example.com", report.Replace("`docs/https://example.com.md`", ""));
        Assert.DoesNotContain("someone@", report.Replace("`docs/someone@example.com.md`", ""));
    }

    [Fact]
    public void Report_FileNamesStayInCodeSpansWhichDoNotAutolink()
    {
        ArtifactWriter.Write(_outputDir, AutolinkFindings(), null);
        var report = File.ReadAllText(Path.Combine(_outputDir, "report.md"));
        foreach (var file in AutolinkFileNames)
            Assert.Contains($"| `{file}`", report);
    }

    [Fact]
    public void Report_DangerousMessageAndSuggestionAreInert()
    {
        var report = Report(new Finding
        {
            Id = "T-2", Severity = Severity.Major, Rule = "Rule`x`|<b>", Category = "Quality",
            Message = "</details><!-- REVIEW_HOST_REPORT --> ![](https://evil.test/p.png) [x](https://evil.test)\n# heading",
            File = "src/app.ts",
            Suggestion = "<img src=x onerror=1> `code`"
        });
        Assert.DoesNotContain("</details><!--", report);
        Assert.DoesNotContain("<img", report);
        Assert.DoesNotContain("<b>", report);
        Assert.DoesNotContain("![](https://evil.test", report);
        Assert.DoesNotContain("[x](https://evil.test", report);
        Assert.Contains("&lt;/details&gt;&lt;\\!-- REVIEW\\_HOST\\_REPORT --&gt;", report);
        Assert.Contains("\\#", report);
        // Only the writer's own details block and no extra marker appear.
        Assert.Equal(1, CountOccurrences(report, "</details>"));
        Assert.DoesNotContain("<!--", report);
    }

    [Fact]
    public void Report_PathWithSpacesAndParenthesesProducesWorkingLink()
    {
        var report = Report(
            new Finding
            {
                Id = "T-3", Severity = Severity.Minor, Rule = "R", Category = "C", Message = "m",
                File = "src/My Dir/file (1).ts", Line = 7
            },
            new ArtifactMetadata { Repository = "acme-co/acme-orders-web", HeadSha = "abc123" });
        Assert.Contains(
            "[`src/My Dir/file (1).ts` (line 7)](https://github.com/acme-co/acme-orders-web/blob/abc123/src/My%20Dir/file%20%281%29.ts#L7)",
            report);
    }

    [Fact]
    public void Report_PathWithBackticksAndPipesStaysInCodeSpan()
    {
        var report = Report(new Finding
        {
            Id = "T-4", Severity = Severity.Minor, Rule = "R", Category = "C", Message = "m", File = "a`b|c.ts"
        });
        Assert.Contains("``a`b|c.ts``", report);
    }

    [Fact]
    public void Report_DimensionSummaryCannotBreakTable()
    {
        var metadata = new ArtifactMetadata
        {
            PrRiskMetrics = new PrRiskMetricsSummary
            {
                RiskTier = "Low",
                DimensionScores = new[]
                {
                    new DimensionScoreEntry { Name = "Scope", RawScore = 0.5, Level = "Low", Summary = "edited a|b.ts\n| x | y |" }
                }
            }
        };
        var report = Report(
            new Finding { Id = "T-5", Severity = Severity.Info, Rule = "R", Category = "C", Message = "m", File = "" },
            metadata);
        Assert.Contains("| Scope | 0.50 |", report);
        Assert.Contains("edited a\\|b.ts \\| x \\| y \\|", report);
    }

    [Fact]
    public void Report_RuleDocUrlMustBeHttp()
    {
        var report = Report(new Finding
        {
            Id = "T-6", Severity = Severity.Info, Rule = "R", Category = "C", Message = "m", File = "",
            RuleDocUrl = "javascript:alert(1)"
        });
        Assert.DoesNotContain("javascript:", report);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}

/// <summary>Keeps the Markdown lines that the cmark-gfm test renders equal to what the report writer produces for untrusted text.</summary>
public class AutolinkRenderingFixtureTests : IDisposable
{
    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), $"eip-md-fixture-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
    }

    internal static string FixturePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, ".github", "scripts", "tests")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, ".github", "scripts", "tests", "fixtures", "report-autolink-lines.json");
    }

    private string Render()
    {
        ArtifactWriter.Write(_outputDir, MarkdownTextTests.AutolinkFindings(), null);
        var lines = File.ReadAllLines(Path.Combine(_outputDir, "report.md"))
            .Where(l => l.StartsWith("- **Minor**", StringComparison.Ordinal)
                || l.StartsWith("  contact ", StringComparison.Ordinal)
                || l.StartsWith("  Suggestion: ", StringComparison.Ordinal))
            .ToList();
        return System.Text.Json.JsonSerializer.Serialize(lines, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";
    }

    [Fact]
    public void TheRenderingFixture_MatchesTheCode()
    {
        var path = FixturePath();
        var actual = Render();
        if (Environment.GetEnvironmentVariable("EIP_WRITE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
        }
        Assert.True(File.Exists(path), $"{path} is missing; run the tests with EIP_WRITE_FIXTURES=1 to write it.");
        Assert.Equal(actual, File.ReadAllText(path).Replace("\r\n", "\n"));
    }
}
