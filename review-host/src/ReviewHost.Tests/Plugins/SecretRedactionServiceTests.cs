using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

public class SecretRedactionServiceTests
{
    [Fact]
    public void Redact_AwsKey_IsRedacted()
    {
        var patterns = new List<SecretPattern>
        {
            new("aws-access-key", "AKIA[0-9A-Z]{16}")
        };

        var content = "config.key = AKIAIOSFODNN7EXAMPLE";
        var result = SecretRedactionService.Redact(content, patterns);

        Assert.Contains("[REDACTED:aws-access-key]", result);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", result);
    }

    [Fact]
    public void Redact_GithubPat_IsRedacted()
    {
        var patterns = new List<SecretPattern>
        {
            new("github-pat", "ghp_[A-Za-z0-9]{36,}")
        };

        var content = "token = ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij";
        var result = SecretRedactionService.Redact(content, patterns);

        Assert.Contains("[REDACTED:github-pat]", result);
        Assert.DoesNotContain("ghp_", result);
    }

    [Fact]
    public void Redact_Email_IsRedacted()
    {
        var content = "contact user@example.com for help";
        var result = SecretRedactionService.Redact(content, Array.Empty<SecretPattern>());

        Assert.Contains("[REDACTED:email]", result);
        Assert.DoesNotContain("user@example.com", result);
    }

    [Fact]
    public void Redact_IpAddress_IsRedacted()
    {
        var content = "server at 192.168.1.100";
        var result = SecretRedactionService.Redact(content, Array.Empty<SecretPattern>());

        Assert.Contains("[REDACTED:ipv4]", result);
        Assert.DoesNotContain("192.168.1.100", result);
    }

    [Fact]
    public void Redact_NoSecrets_ReturnsSameContent()
    {
        var content = "normal code without secrets";
        var result = SecretRedactionService.Redact(content, Array.Empty<SecretPattern>());

        Assert.Equal(content, result);
    }

    [Fact]
    public void Redact_EmptyContent_ReturnsEmpty()
    {
        Assert.Equal("", SecretRedactionService.Redact("", Array.Empty<SecretPattern>()));
    }

    [Fact]
    public void Redact_MultiplePatterns_AllRedacted()
    {
        var patterns = new List<SecretPattern>
        {
            new("aws-access-key", "AKIA[0-9A-Z]{16}"),
            new("github-pat", "ghp_[A-Za-z0-9]{36,}")
        };

        var content = "aws = AKIAIOSFODNN7EXAMPLE, gh = ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghij";
        var result = SecretRedactionService.Redact(content, patterns);

        Assert.Contains("[REDACTED:aws-access-key]", result);
        Assert.Contains("[REDACTED:github-pat]", result);
    }

    [Fact]
    public void RedactCounted_CountsEveryReplacement_AcrossPolicyAndPiiPatterns()
    {
        var patterns = new List<SecretPattern> { new("aws-access-key", "AKIA[0-9A-Z]{16}") };

        var result = SecretRedactionService.RedactCounted("a AKIA" + "IOSFODNN7EXAMPLE b AKIA" + "IOSFODNN7EXAMPL2 c dev@acme-co.example d 10.1.2.3", patterns);

        Assert.Equal(4, result.Count);
        Assert.Equal("a [REDACTED:aws-access-key] b [REDACTED:aws-access-key] c [REDACTED:email] d [REDACTED:ipv4]", result.Text);
    }

    [Fact]
    public void RedactCounted_NothingToRedact_CountsZero_AndEmptyInputIsReturned()
    {
        Assert.Equal(new RedactionResult("plain text", 0), SecretRedactionService.RedactCounted("plain text", []));
        Assert.Equal(new RedactionResult("", 0), SecretRedactionService.RedactCounted("", []));
    }

    [Fact]
    public void Redact_ReturnsTheSameTextAsRedactCounted()
    {
        var patterns = new List<SecretPattern> { new("aws-access-key", "AKIA[0-9A-Z]{16}") };
        var content = "k AKIA" + "IOSFODNN7EXAMPLE and dev@acme-co.example";

        Assert.Equal(SecretRedactionService.RedactCounted(content, patterns).Text, SecretRedactionService.Redact(content, patterns));
    }

    private const string Backtracking = "^(a|aa)+$";
    private static readonly string Hostile = new string('a', 60) + "!";

    [Fact]
    public void RedactCounted_PatternTimeout_ReplacesTheWholeInputAndCountsIt()
    {
        var patterns = new List<SecretPattern> { new("slow", Backtracking) };

        var result = SecretRedactionService.RedactCounted(Hostile, patterns, TimeSpan.FromMilliseconds(50));

        Assert.Equal(SecretRedactionService.TimeoutMarker, result.Text);
        Assert.Equal(1, result.Timeouts);
        Assert.DoesNotContain("aaaa", result.Text);
    }

    [Fact]
    public void RedactCounted_TimeoutAfterEarlierReplacements_StillSendsNoneOfTheText()
    {
        var patterns = new List<SecretPattern>
        {
            new("aws-access-key", "AKIA[0-9A-Z]{16}"),
            new("slow", "^(a|aa)+$")
        };
        var content = new string('a', 60) + "!";

        var result = SecretRedactionService.RedactCounted(content, patterns, TimeSpan.FromMilliseconds(50));

        Assert.Equal(SecretRedactionService.TimeoutMarker, result.Text);
        Assert.Equal(1, result.Timeouts);
    }

    [Fact]
    public void RedactCounted_TimeoutAfterEarlierReplacements_CountsNoReplacements()
    {
        // The first pattern replaces a key, then the second one times out and the whole text becomes the marker: nothing was kept.
        var patterns = new List<SecretPattern>
        {
            new("aws-access-key", "AKIA[0-9A-Z]{16}"),
            new("slow", "(a|aa)+$")
        };
        var content = "AKIA" + "IOSFODNN7EXAMPLE " + new string('a', 60) + "!";

        var result = SecretRedactionService.RedactCounted(content, patterns, TimeSpan.FromMilliseconds(50));

        Assert.Equal(new RedactionResult(SecretRedactionService.TimeoutMarker, 0, 1), result);
    }

    [Fact]
    public void RedactCounted_AnExhaustedBudget_ReplacesTheWholeInputWithoutMatching()
    {
        var patterns = new List<SecretPattern> { new("aws-access-key", "AKIA[0-9A-Z]{16}") };
        var budget = new RedactionBudget(TimeSpan.Zero);

        var result = SecretRedactionService.RedactCounted("plain text with no secret", patterns, SecretRedactionService.DefaultMatchTimeout, budget);

        Assert.Equal(new RedactionResult(SecretRedactionService.TimeoutMarker, 0, 1), result);
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
    }

    [Fact]
    public void RedactCounted_AnEmptyInput_NeedsNoBudget()
    {
        var result = SecretRedactionService.RedactCounted("", [], SecretRedactionService.DefaultMatchTimeout, new RedactionBudget(TimeSpan.Zero));

        Assert.Equal(new RedactionResult("", 0), result);
    }

    [Fact]
    public void RedactCounted_AnUnusedBudget_ChangesNothing()
    {
        var patterns = new List<SecretPattern> { new("aws-access-key", "AKIA[0-9A-Z]{16}") };
        var budget = new RedactionBudget(RedactionBudget.DefaultTotal);

        var result = SecretRedactionService.RedactCounted("k = AKIA" + "IOSFODNN7EXAMPLE", patterns, SecretRedactionService.DefaultMatchTimeout, budget);

        Assert.Equal(new RedactionResult("k = [REDACTED:aws-access-key]", 1), result);
        Assert.True(budget.Remaining > TimeSpan.Zero);
    }

    [Fact]
    public void RedactCounted_TheBudgetIsSharedByTheTexts_SoLaterTextsAreRedactedWholeOnceItIsUsedUp()
    {
        var patterns = new List<SecretPattern> { new("slow", Backtracking) };
        var budget = new RedactionBudget(TimeSpan.FromMilliseconds(200));
        var timer = System.Diagnostics.Stopwatch.StartNew();

        // The match timeout alone would allow 30 seconds for each text; the budget cuts the first one short and leaves nothing for the rest.
        var first = SecretRedactionService.RedactCounted(Hostile, patterns, TimeSpan.FromSeconds(30), budget);
        var second = SecretRedactionService.RedactCounted("an ordinary second text", patterns, TimeSpan.FromSeconds(30), budget);
        var third = SecretRedactionService.RedactCounted("an ordinary third text", patterns, TimeSpan.FromSeconds(30), budget);

        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), "the budget must stop the first match, not the 30 second match timeout");
        foreach (var result in new[] { first, second, third })
            Assert.Equal(new RedactionResult(SecretRedactionService.TimeoutMarker, 0, 1), result);
    }

    [Fact]
    public void RedactCounted_NoTimeout_ReportsZeroTimeouts()
    {
        var patterns = new List<SecretPattern> { new("aws-access-key", "AKIA[0-9A-Z]{16}") };

        var result = SecretRedactionService.RedactCounted("k = AKIAIOSFODNN7EXAMPLE", patterns);

        Assert.Equal(0, result.Timeouts);
        Assert.Equal(1, result.Count);
    }

    [Fact]
    public void ManyPatterns_AreEachBuiltOnce_AndRedactTheSameOnEveryCall()
    {
        // More patterns than the 15 that .NET's shared regex cache holds. Each id and prefix is unique to this test, so other tests cannot share them.
        var unique = Guid.NewGuid().ToString("N")[..8];
        var patterns = Enumerable.Range(0, 25)
            .Select(i => new SecretPattern($"cache-{i}", $"cache{unique}x{i}_[a-z]{{12}}"))
            .ToList();
        var secret = $"cache{unique}x7_" + new string('q', 12);
        var nearMiss = $"cache{unique}x7_" + new string('q', 11);

        for (var call = 0; call < 3; call++)
        {
            var result = SecretRedactionService.RedactCounted("a " + secret + " b " + nearMiss + ";", patterns);

            Assert.Equal("a [REDACTED:cache-7] b " + nearMiss + ";", result.Text);
            Assert.Equal(1, result.Count);
        }

        Assert.All(patterns, p => Assert.True(SecretRedactionService.IsBuilt(p.Regex, SecretRedactionService.DefaultMatchTimeout), p.Id));
    }

    [Fact]
    public void APatternWhoseTimeoutIsCutByTheBudget_StillRedacts_AndIsNotKeptForThatTimeout()
    {
        var unique = Guid.NewGuid().ToString("N")[..8];
        var patterns = new List<SecretPattern> { new("budget-cut", $"budget{unique}_[a-z]{{12}}") };
        var budget = new RedactionBudget(TimeSpan.FromMinutes(1));

        var result = SecretRedactionService.RedactCounted("k=budget" + unique + "_" + new string('z', 12) + " n=budget" + unique + "_short", patterns, TimeSpan.FromMinutes(5), budget);

        Assert.Equal("k=[REDACTED:budget-cut] n=budget" + unique + "_short", result.Text);
        Assert.Equal(1, result.Count);
        Assert.False(SecretRedactionService.IsBuilt(patterns[0].Regex, TimeSpan.FromMinutes(5)));
    }
}
