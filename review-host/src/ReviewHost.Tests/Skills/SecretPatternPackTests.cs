using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The named secret patterns of the default policy (<c>review-host/policy/policy.yml</c>). Every sample is built at run time from a prefix and a repeated
/// character, so no file of the repository holds a value that looks like a credential. Every value is invented.
/// </summary>
public class SecretPatternPackTests : IDisposable
{
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var path in _tempPaths)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); } catch { }
        }
    }

    private static string BasePolicy => Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");

    private sealed record Sample(Severity Severity, string[] Positives, string[] Negatives);

    private static string Repeat(char c, int count) => new string(c, count);

    private static readonly Dictionary<string, Sample> Pack = new()
    {
        ["aws-access-key"] = new(Severity.Blocker,
            ["AKIA" + Repeat('Q', 16), "ASIA" + Repeat('Z', 16)],
            ["AKIA" + Repeat('Q', 15), "AKIB" + Repeat('Q', 16)]),
        ["github-pat"] = new(Severity.Blocker,
            ["ghp_" + Repeat('a', 36), "ghp_" + Repeat('B', 40)],
            ["ghp_" + Repeat('a', 35), "ghp_" + "short"]),
        ["github-token"] = new(Severity.Blocker,
            ["gho_" + Repeat('a', 36), "ghu_" + Repeat('a', 36), "ghs_" + Repeat('a', 36), "ghr_" + Repeat('a', 36)],
            ["gho_" + Repeat('a', 35), "ghx_" + Repeat('a', 36)]),
        ["github-fine-grained-pat"] = new(Severity.Blocker,
            ["github_pat_" + Repeat('a', 22) + "_" + Repeat('b', 59)],
            ["github_pat_" + Repeat('a', 20), "github_pet_" + Repeat('a', 80)]),
        ["slack-token"] = new(Severity.Blocker,
            ["xoxb-" + Repeat('1', 12) + "-" + Repeat('a', 10), "xoxp-" + Repeat('2', 16),
             "xapp-1-" + Repeat('A', 11) + "-" + Repeat('2', 13) + "-" + Repeat('a', 20),
             "xoxe-1-" + Repeat('A', 40), "xoxe.xoxb-1-" + Repeat('A', 40), "xoxe.xoxp-1-" + Repeat('A', 40)],
            ["xoxz-" + Repeat('1', 20), "xoxb-" + "123", "xapp-" + Repeat('a', 20), "xapp-1-" + "short", "xoxe-" + "123", "xoxe.xoxz-1-" + Repeat('A', 40)]),
        ["stripe-secret-key"] = new(Severity.Blocker,
            ["sk_live_" + Repeat('a', 24), "rk_live_" + Repeat('B', 30)],
            ["sk_test_" + Repeat('a', 24), "sk_live_" + Repeat('a', 23)]),
        ["google-api-key"] = new(Severity.Blocker,
            ["AIza" + Repeat('a', 35)],
            ["AIza" + Repeat('a', 34), "AIzb" + Repeat('a', 35)]),
        ["private-key"] = new(Severity.Blocker,
            ["-----BEGIN " + "RSA PRIVATE KEY-----", "-----BEGIN " + "PRIVATE KEY-----", "-----BEGIN " + "OPENSSH PRIVATE KEY-----", "-----BEGIN " + "PGP PRIVATE KEY BLOCK-----"],
            ["-----BEGIN " + "PUBLIC KEY-----", "-----BEGIN " + "CERTIFICATE-----"]),
        ["jwt"] = new(Severity.Minor,
            ["eyJ" + Repeat('a', 20) + "." + "eyJ" + Repeat('b', 20) + "." + Repeat('c', 20),
             "Bearer eyJ" + Repeat('a', 2000) + "." + "eyJ" + Repeat('b', 3000) + "." + Repeat('c', 500)],
            ["eyJ" + Repeat('a', 20) + "." + "eyJ" + Repeat('b', 20), "eyJ" + Repeat('a', 20) + "." + Repeat('b', 20) + "." + Repeat('c', 20),
             "x" + "eyJ" + Repeat('a', 20) + "." + "eyJ" + Repeat('b', 20) + "." + Repeat('c', 20),
             "eyJ" + Repeat('a', 9) + "." + "eyJ" + Repeat('b', 20) + "." + Repeat('c', 20)]),
        ["npm-token"] = new(Severity.Blocker,
            ["npm_" + Repeat('a', 36)],
            ["npm_" + Repeat('a', 35), "npm_config_" + Repeat('a', 40)]),
        ["azure-storage-account-key"] = new(Severity.Blocker,
            ["AccountKey=" + Repeat('Q', 86) + "=="],
            ["AccountKey=" + Repeat('Q', 85) + "==", "AccountKey=" + Repeat('Q', 86)]),
        ["openai-api-key"] = new(Severity.Blocker,
            ["sk-" + Repeat('a', 48), "sk-proj-" + Repeat('a', 60), "sk-svcacct-" + Repeat('a', 60), "sk-admin-" + Repeat('a', 60)],
            ["sk-" + Repeat('a', 20), "risk-" + Repeat('a', 48), "sk-proj-" + Repeat('a', 10), "sk-svcacct-" + Repeat('a', 10), "sk-admin-" + Repeat('a', 10),
             "sk-other-" + Repeat('a', 60), "risk-admin-" + Repeat('a', 60)]),
        ["anthropic-api-key"] = new(Severity.Blocker,
            ["sk-ant-api03-" + Repeat('a', 60)],
            ["sk-ant-" + Repeat('a', 10), "risk-ant-" + Repeat('a', 60)]),
    };

    public static IEnumerable<object[]> PatternIds() => Pack.Keys.Select(id => new object[] { id });

    private static string DiffWith(string text) =>
        "diff --git a/src/settings.ts b/src/settings.ts\n--- /dev/null\n+++ b/src/settings.ts\n@@ -0,0 +1,1 @@\n+const value = \"" + text + "\";\n";

    private static IReadOnlyList<Finding> Scan(string text, string? policyPath = null)
    {
        var context = new ReviewContext
        {
            RepoRoot = "/tmp",
            PolicyPath = policyPath ?? BasePolicy,
            UnifiedDiff = DiffWith(text),
            ChangedFiles = new[] { "src/settings.ts" }
        };
        return new SecretScanSkill().Evaluate(context);
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-secret-pack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempPaths.Add(dir);
        return dir;
    }

    private string TempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-secret-pack-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    [Fact]
    public void DefaultPolicy_HoldsExactlyTheNamedPatterns_EachWithADescriptionAndASeverity()
    {
        var patterns = PolicyLoader.LoadSecretScan(BasePolicy).Patterns;

        Assert.Equal(Pack.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(), patterns.Select(p => p.Id).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.Equal(patterns.Count, patterns.Select(p => p.Id).Distinct().Count());
        foreach (var pattern in patterns)
        {
            Assert.False(string.IsNullOrWhiteSpace(pattern.Description), pattern.Id);
            Assert.Equal<Severity?>(Pack[pattern.Id].Severity, pattern.Severity);
        }
        Assert.Empty(PolicyValidator.Validate(BasePolicy));
        Assert.Empty(PolicyLoader.LoadSecretScan(BasePolicy).Warnings);
    }

    [Theory]
    [MemberData(nameof(PatternIds))]
    public void ASample_IsFound_AtItsPatternSeverity_AndByNoOtherPattern(string id)
    {
        var sample = Pack[id];

        foreach (var positive in sample.Positives)
        {
            var finding = Assert.Single(Scan(positive));

            Assert.Equal($"SecretScan-{id}", finding.Id);
            Assert.Equal(sample.Severity, finding.Severity);
            Assert.Equal("src/settings.ts", finding.File);
            Assert.Equal(1, finding.Line);
            Assert.Equal($"Potential secret detected (pattern: {id}).", finding.Message);
            Assert.Null(finding.Fix);
        }
    }

    [Theory]
    [MemberData(nameof(PatternIds))]
    public void ANearMiss_IsNotFoundByAnyPattern(string id)
    {
        foreach (var negative in Pack[id].Negatives)
            Assert.Empty(Scan(negative));
    }

    [Theory]
    [MemberData(nameof(PatternIds))]
    public void ASecret_NeverReachesFindingsJson_ReportMd_OrSarif(string id)
    {
        foreach (var positive in Pack[id].Positives)
        {
            var findings = FingerprintHelper.PopulateFingerprints(Scan(positive));
            Assert.Single(findings);
            var dir = TempDir();

            ArtifactWriter.Write(dir, findings);

            foreach (var name in new[] { "findings.json", "report.md", "results.sarif" })
            {
                var text = File.ReadAllText(Path.Combine(dir, name));
                // findings.json carries the id, results.sarif the message (its ruleId is the rule, SecretScan), and report.md the escaped message.
                Assert.Contains(name switch { "findings.json" => $"SecretScan-{id}", "results.sarif" => $"(pattern: {id})", _ => "Potential secret detected" }, text);
                Assert.DoesNotContain(positive, text);
                Assert.DoesNotContain(positive[^12..], text);
            }
        }
    }

    [Theory]
    [MemberData(nameof(PatternIds))]
    public void ASecret_IsReplacedByItsPatternId_BeforeAnyAiCall(string id)
    {
        var patterns = PolicyLoader.LoadSecretScan(BasePolicy).Patterns;

        foreach (var positive in Pack[id].Positives)
        {
            var redacted = SecretRedactionService.Redact("note: " + positive + " end", patterns);

            Assert.Contains($"[REDACTED:{id}]", redacted);
            Assert.DoesNotContain(positive, redacted);
            Assert.DoesNotContain(positive[^12..], redacted);
        }
    }

    [Fact]
    public void ASecretOnAnExistingLine_IsFoundByTheFallbackFileRead_AtTheLineInTheFile()
    {
        var dir = TempDir();
        var key = "AKIA" + Repeat('Q', 16);
        File.WriteAllText(Path.Combine(dir, "settings.ts"), "const a = 1;\nconst key = \"" + key + "\";\n");
        var context = new ReviewContext { RepoRoot = dir, PolicyPath = BasePolicy, ChangedFiles = ["settings.ts"] };

        var finding = Assert.Single(new SecretScanSkill().Evaluate(context));

        Assert.Equal("SecretScan-aws-access-key", finding.Id);
        Assert.Equal(2, finding.Line);
    }

    [Fact]
    public void APatternSeverity_OverridesTheSectionSeverity_AndAPatternWithoutOneKeepsIt()
    {
        var policy = TempPolicy("""
            secretScan:
              enabled: true
              severity: Major
              patterns:
                - id: acme-test-token
                  description: "Invented test token."
                  severity: minor
                  regex: "acme_test_[A-Za-z0-9]{24}"
                - id: acme-live-key
                  regex: "acme_live_[A-Za-z0-9]{24}"
            """);

        var test = Assert.Single(Scan("acme_test_" + Repeat('a', 24), policy));
        var live = Assert.Single(Scan("acme_live_" + Repeat('a', 24), policy));

        Assert.Equal("SecretScan-acme-test-token", test.Id);
        Assert.Equal(Severity.Minor, test.Severity);
        Assert.Equal("SecretScan-acme-live-key", live.Id);
        Assert.Equal(Severity.Major, live.Severity);
    }

    [Fact]
    public void ALoadedPattern_CarriesItsSeverityAndDescription_AndABadSeverityIsAWarning()
    {
        var policy = TempPolicy("""
            secretScan:
              severity: Blocker
              patterns:
                - id: first
                  description: "What the first pattern matches."
                  severity: Info
                  regex: "first_[a-z]{8}"
                - id: second
                  severity: loud
                  regex: "second_[a-z]{8}"
                - id: third
                  regex: "third_[a-z]{8}"
            """);

        var config = PolicyLoader.LoadSecretScan(policy);

        Assert.Equal<Severity?>(Severity.Info, config.Patterns[0].Severity);
        Assert.Equal("What the first pattern matches.", config.Patterns[0].Description);
        Assert.Null(config.Patterns[1].Severity);
        Assert.Null(config.Patterns[2].Severity);
        Assert.Null(config.Patterns[2].Description);
        var warning = Assert.Single(config.Warnings);
        Assert.Contains("secretScan.patterns[1].severity", warning);
        Assert.Contains("'loud'", warning);
        Assert.Empty(PolicyValidator.Validate(policy));
    }

    [Fact]
    public void ALongLineOfNearMisses_IsScannedQuickly_WithNoPatternTimingOut()
    {
        var line = string.Concat(Enumerable.Repeat("eyJ" + Repeat('a', 4000) + ".", 20)) + Repeat('x', 2000);
        var context = ContextFor(line);
        var started = DateTime.UtcNow;

        var findings = new SecretScanSkill().Evaluate(context);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.All(findings, f => Assert.StartsWith("SecretScan-", f.Id));
        Assert.True(context.Limits.IsEmpty);
    }

    [Theory]
    [InlineData("eyJ")]
    [InlineData("eyJeyJ.")]
    [InlineData("eyJaaaaaaaaaaaa.eyJ")]
    public void ADegenerateMegabyteLine_ThatRepeatsTheJwtPrefix_IsScannedInLinearTime_WithNoPatternTimingOut(string unit)
    {
        var line = string.Concat(Enumerable.Repeat(unit, 1_000_000 / unit.Length));
        var context = ContextFor(line);
        var started = DateTime.UtcNow;

        new SecretScanSkill().Evaluate(context);

        // The scan allows one second per pattern and line; a pattern that backtracked quadratically would run past it and be recorded as a timeout.
        Assert.True(context.Limits.IsEmpty, string.Join("; ", context.Limits.Snapshot().Select(l => l.Detail)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    private static ReviewContext ContextFor(string text) => new()
    {
        RepoRoot = "/tmp",
        PolicyPath = BasePolicy,
        UnifiedDiff = DiffWith(text),
        ChangedFiles = new[] { "src/settings.ts" }
    };
}
