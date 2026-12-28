using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary><c>PolicyLoader.LoadPrHygiene</c>, the boolean warnings of the section and <see cref="WorkItemReferences"/>.</summary>
public class PrHygienePolicyTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-prh-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    [Fact]
    public void MissingFileOrSection_EveryRuleOff_NoWarnings()
    {
        var missing = PolicyLoader.LoadPrHygiene(Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.yml"));
        var none = PolicyLoader.LoadPrHygiene(Policy("gate: { failThreshold: Info }\n"));

        foreach (var config in new[] { missing, none })
        {
            Assert.False(config.AnyEnabled);
            Assert.Empty(config.Warnings);
        }
    }

    [Fact]
    public void BasePolicy_LeavesEveryRuleOff()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        Assert.False(PolicyLoader.LoadPrHygiene(basePolicy).AnyEnabled);
    }

    [Fact]
    public void EnabledRules_TakeTheDefaults()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { enabled: true }
              description: { enabled: yes }
              linkedWorkItem: { enabled: 1 }
            """));

        Assert.True(config.Title.Enabled);
        Assert.Equal(PrHygieneLimits.DefaultTitleMinLength, config.Title.MinLength);
        Assert.Null(config.Title.Pattern);
        Assert.Equal(Severity.Minor, config.Title.Severity);
        Assert.True(config.Description.Enabled);
        Assert.Equal(PrHygieneLimits.DefaultDescriptionMinLength, config.Description.MinLength);
        Assert.Empty(config.Description.RequiredLines);
        Assert.True(config.LinkedWorkItem.Enabled);
        Assert.Empty(config.LinkedWorkItem.Patterns);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void SetValues_AreRead()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { enabled: true, minLength: 0, pattern: '^feat: ', severity: Major }
              description: { enabled: true, minLength: 5, requiredLines: ['## Summary', '- [ ] Tests added'], severity: info }
              linkedWorkItem: { enabled: true, patterns: ['ACME-[0-9]+'], severity: BLOCKER }
            """));

        Assert.Equal(0, config.Title.MinLength);
        Assert.Matches(config.Title.Pattern!, "feat: x");
        Assert.Equal(Severity.Major, config.Title.Severity);
        Assert.Equal(5, config.Description.MinLength);
        Assert.Equal(["## Summary", "- [ ] Tests added"], config.Description.RequiredLines);
        Assert.Equal(Severity.Info, config.Description.Severity);
        Assert.Single(config.LinkedWorkItem.Patterns);
        Assert.Equal(Severity.Blocker, config.LinkedWorkItem.Severity);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void UnusableValues_AreReported_AndTheDefaultsUsed()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              title: { enabled: true, minLength: -1, pattern: '(', severity: Critical }
              description: { enabled: true, minLength: lots, requiredLines: ['', '## Summary'] }
              linkedWorkItem: { enabled: true, patterns: ['[', 'ACME-[0-9]+'] }
            """));

        Assert.Equal(PrHygieneLimits.DefaultTitleMinLength, config.Title.MinLength);
        Assert.Null(config.Title.Pattern);
        Assert.Equal(Severity.Minor, config.Title.Severity);
        Assert.Equal(PrHygieneLimits.DefaultDescriptionMinLength, config.Description.MinLength);
        Assert.Equal(["## Summary"], config.Description.RequiredLines);
        Assert.Single(config.LinkedWorkItem.Patterns);
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.title.minLength:"));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.title.pattern:"));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.title.severity:"));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.description.minLength:"));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.description.requiredLines[0]:"));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.linkedWorkItem.patterns[0]:"));
        Assert.Equal(6, config.Warnings.Count);
    }

    [Fact]
    public void TooManyEntries_AreCut_AndReported()
    {
        var lines = string.Join(", ", Enumerable.Range(1, PrHygieneLimits.MaxRequiredLines + 2).Select(i => $"'## Part {i}'"));
        var patterns = string.Join(", ", Enumerable.Range(1, PrHygieneLimits.MaxPatterns + 1).Select(i => $"'ACME{i}-[0-9]+'"));
        var config = PolicyLoader.LoadPrHygiene(Policy($"""
            prHygiene:
              description: {"{"} enabled: true, requiredLines: [{lines}] {"}"}
              linkedWorkItem: {"{"} enabled: true, patterns: [{patterns}] {"}"}
            """));

        Assert.Equal(PrHygieneLimits.MaxRequiredLines, config.Description.RequiredLines.Count);
        Assert.Equal(PrHygieneLimits.MaxPatterns, config.LinkedWorkItem.Patterns.Count);
        Assert.Equal(2, config.Warnings.Count);
    }

    [Fact]
    public void ADisabledRule_IsNotRead_SoItsValuesRaiseNoWarning()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  title: { enabled: false, pattern: '(' }\n"));
        Assert.False(config.AnyEnabled);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void BooleanWarnings_NameTheNestedEnabledKeys()
    {
        var warnings = PolicyLoader.GetBooleanWarnings(Policy("prHygiene:\n  title: { enabled: maybe }\n  linkedWorkItem: { enabled: true }\n"));
        Assert.Equal(["prHygiene.title.enabled: 'maybe' is not a boolean; using false"], warnings);
    }

    [Fact]
    public void Validator_AcceptsEveryKey_AndReportsAnUnknownOne()
    {
        var known = Policy("""
            prHygiene:
              title: { enabled: true, minLength: 10, pattern: '^feat', severity: Minor }
              description: { enabled: true, minLength: 20, requiredLines: ['## Summary'], severity: Minor }
              linkedWorkItem: { enabled: true, patterns: ['ACME-[0-9]+'], severity: Minor }
            """);
        Assert.Empty(PolicyValidator.Validate(known));

        var unknown = Policy("prHygiene:\n  title: { enabeld: true }\n");
        Assert.Contains(PolicyValidator.Validate(unknown), w => w.Contains("prHygiene.title.enabeld"));
    }

    [Theory]
    [InlineData("Closes #12", true)]
    [InlineData("acme-co/acme-orders-web#12", true)]
    [InlineData("AB#4567", true)]
    [InlineData("No reference here", false)]
    [InlineData("Fixes https://github.com/acme-co/acme-orders-web/issues/12", false)]
    // Only the ASCII digits 0 to 9 make a number: Arabic-Indic digits (U+0661, U+0662) and fullwidth digits (U+FF11, U+FF12) do not.
    [InlineData("Closes #\u0661\u0662", false)]
    [InlineData("AB#\uFF11\uFF12", false)]
    // A number that goes on in other digits is not read as its ASCII start: #1 followed by the Arabic-Indic two (U+0662).
    [InlineData("#1\u0662", false)]
    [InlineData("Fixes #1\u0662", false)]
    [InlineData("AB#1\u0662", false)]
    [InlineData("#1", true)]
    [InlineData("Fixes #1", true)]
    [InlineData("AB#1", true)]
    public void NumberedReference_IsTheWorkItemLinkageCheck(string text, bool expected)
    {
        Assert.Equal(expected, WorkItemReferences.HasNumberedReference(text));
    }

    [Theory]
    [InlineData("Fixes https://github.com/acme-co/acme-orders-web/issues/12", true)]
    [InlineData("resolved: https://github.example.test/acme-co/acme-orders-web/issues/7", true)]
    [InlineData("See https://github.com/acme-co/acme-orders-web/issues/12", false)]
    [InlineData("Closes https://github.com/acme-co/acme-orders-web/pull/12", false)]
    // An issue number in Arabic-Indic digits (U+0661, U+0662) is not an issue number.
    [InlineData("Fixes https://github.com/acme-co/acme-orders-web/issues/\u0661\u0662", false)]
    [InlineData("Fixes https://github.com/acme-co/acme-orders-web/issues/1\u0662", false)]
    public void ClosingKeywordUrl_NeedsAKeywordAndAnIssueUrl(string text, bool expected)
    {
        Assert.Equal(expected, WorkItemReferences.HasClosingKeywordUrl(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankText_HasNoReference(string? text)
    {
        Assert.False(WorkItemReferences.HasBuiltInReference(text));
    }

    [Fact]
    public void Overrides_AreOffByDefault_WithNoChecksAndNoUsers()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  title: { enabled: true }\n"));
        Assert.False(config.Overrides.Enabled);
        Assert.Empty(config.Overrides.Checks);
        Assert.Empty(config.Overrides.AllowedUsers);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void Overrides_ReadTheChecksInCanonicalForm_WithoutDuplicates_AndTheAllowedUsers()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              overrides:
                enabled: true
                checks: [Scope, "SC\u200BOPE", linked_work_item, linkedIssue, TITLE]
                allowedUsers: [rita-reviewer, Ada_Admin]
            """));
        Assert.True(config.Overrides.Enabled);
        Assert.Equal(["scope", "linked-work-item", "linked-issue", "title"], config.Overrides.Checks);
        Assert.Equal(["rita-reviewer", "Ada_Admin"], config.Overrides.AllowedUsers);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void Overrides_NeverListACheckThatIsNotOneOfTheFive_AndSayWhy()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("""
            prHygiene:
              overrides:
                enabled: true
                checks: [secrets, SecretScan, EIP-Policy-Lock, "*", all, scope]
            """));
        Assert.Equal(["scope"], config.Overrides.Checks);
        Assert.Equal(5, config.Warnings.Count(w => w.Contains("is not a pre-merge check id", StringComparison.Ordinal)));
    }

    [Fact]
    public void Overrides_SkipALoginThatIsNotOne_AndCapTheList()
    {
        var logins = string.Join(", ", Enumerable.Range(0, PrHygieneLimits.MaxOverrideAllowedUsers + 3).Select(i => $"user-{i}"));
        var config = PolicyLoader.LoadPrHygiene(Policy($"prHygiene:\n  overrides:\n    enabled: true\n    allowedUsers: [\"not a login\", {logins}]\n"));
        Assert.Equal(PrHygieneLimits.MaxOverrideAllowedUsers, config.Overrides.AllowedUsers.Count);
        Assert.DoesNotContain("not a login", config.Overrides.AllowedUsers);
        Assert.Contains(config.Warnings, w => w.Contains("is not a GitHub login", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.Contains("more than", StringComparison.Ordinal));
    }

    [Fact]
    public void Overrides_WarnAboutABooleanSpelling_AndStayOffWhenItIsNotOne()
    {
        var path = Policy("prHygiene:\n  overrides:\n    enabled: maybe\n    checks: [scope]\n");
        Assert.False(PolicyLoader.LoadPrHygiene(path).Overrides.Enabled);
        Assert.Contains(PolicyLoader.GetBooleanWarnings(path), w => w.Contains("prHygiene.overrides.enabled", StringComparison.Ordinal));
    }
}
