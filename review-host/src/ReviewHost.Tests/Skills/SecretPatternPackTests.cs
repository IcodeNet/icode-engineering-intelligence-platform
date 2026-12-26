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
        ["gitlab-pat"] = new(Severity.Blocker,
            ["glpat-" + Repeat('a', 20), "glpat-" + Repeat('B', 30) + "-" + Repeat('c', 29),
             "glpat-" + Repeat('D', 27) + "." + "01" + "." + "0r" + Repeat('7', 7)],
            ["glpat-" + Repeat('a', 19), "glpet-" + Repeat('a', 20), "glpat-" + Repeat('a', 19) + "." + "01" + "." + "0r" + Repeat('7', 7)]),
        ["slack-webhook-url"] = new(Severity.Blocker,
            ["https://hooks.slack" + ".com/services/T" + Repeat('1', 8) + "/B" + Repeat('2', 10) + "/" + Repeat('a', 24)],
            ["https://hooks.slack" + ".com/services/T" + Repeat('1', 8) + "/B" + Repeat('2', 10) + "/" + Repeat('a', 23),
             "https://hooks.example" + ".com/services/T" + Repeat('1', 8) + "/B" + Repeat('2', 10) + "/" + Repeat('a', 24),
             "https://hooks.slack" + ".com/services/X" + Repeat('1', 8) + "/B" + Repeat('2', 10) + "/" + Repeat('a', 24)]),
        ["pypi-token"] = new(Severity.Blocker,
            ["pypi-" + "AgEIcHlwaS5vcmc" + Repeat('a', 150)],
            ["pypi-" + "AgEIcHlwaS5vcmc" + Repeat('a', 109), "pypi-" + "AgEIcHlwaS5leGFtcGxl" + Repeat('a', 150)]),
        ["huggingface-token"] = new(Severity.Blocker,
            ["hf_" + Repeat('a', 34)],
            ["hf_" + Repeat('a', 33), "hf_" + Repeat('a', 35), "x" + "hf_" + Repeat('a', 34), "hf_" + "hub_download"]),
        ["dotenvx-private-key"] = new(Severity.Blocker,
            ["DOTENV_PRIVATE_KEY=" + Repeat('a', 64), "DOTENV_PRIVATE_KEY_PRODUCTION=" + "DOTENV-PRIVATE-KEY-3-SECP256K1-" + Repeat('c', 64),
             "DOTENV_PRIVATE_KEY: " + Repeat('1', 64)],
            ["DOTENV_PRIVATE_KEY=" + Repeat('a', 63), "DOTENV_PUBLIC_KEY=" + Repeat('a', 66), "DOTENV_PRIVATE_KEY=" + Repeat('g', 64)]),
        ["dotenv-vault-key"] = new(Severity.Blocker,
            ["dotenv://:key_" + Repeat('a', 64) + "@"],
            ["dotenv://:key_" + Repeat('a', 63) + "@", "dotenv://:key_" + "1234@"]),
        ["sendgrid-api-key"] = new(Severity.Blocker,
            ["SG." + Repeat('a', 22) + "." + Repeat('b', 43)],
            ["SG." + Repeat('a', 21) + "." + Repeat('b', 43), "SG." + Repeat('a', 22) + "." + Repeat('b', 42)]),
        ["digitalocean-token"] = new(Severity.Blocker,
            ["dop_v1_" + Repeat('a', 64), "doo_v1_" + Repeat('1', 64), "dor_v1_" + Repeat('f', 64)],
            ["dop_v1_" + Repeat('a', 63), "dox_v1_" + Repeat('a', 64), "dop_v1_" + Repeat('A', 64)]),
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
    public void AGitLabRoutableToken_IsRedactedWithItsDottedSuffix_AndTextAfterADotThatIsNotASuffixIsKept()
    {
        var patterns = PolicyLoader.LoadSecretScan(BasePolicy).Patterns;
        var body = "glpat-" + Repeat('D', 27);
        var checksum = "0r" + Repeat('7', 7);

        // The routable shape: the payload, a dot, the 2-character version, a dot, then the payload length and the checksum.
        var routable = SecretRedactionService.Redact("token " + body + "." + "01" + "." + checksum + " end", patterns);
        Assert.Equal("token [REDACTED:gitlab-pat] end", routable);
        Assert.DoesNotContain(checksum, routable);

        // A dot followed by something that is not a suffix (upper case, or too short) is not part of the token, so the text after it stays.
        Assert.Equal("see [REDACTED:gitlab-pat].Notes here", SecretRedactionService.Redact("see " + body + ".Notes here", patterns));
        Assert.Equal("see [REDACTED:gitlab-pat].01.abc here", SecretRedactionService.Redact("see " + body + "." + "01" + "." + "abc here", patterns));

        // An ordinary word after the dot stays, whether it has one dot or two before it, and a suffix that runs on into more letters is not a suffix.
        Assert.Equal("set [REDACTED:gitlab-pat].configured now", SecretRedactionService.Redact("set " + body + ".configured now", patterns));
        Assert.Equal("set [REDACTED:gitlab-pat].important.", SecretRedactionService.Redact("set " + body + ".important.", patterns));
        Assert.Equal("set [REDACTED:gitlab-pat].01." + checksum + "xyz", SecretRedactionService.Redact("set " + body + ".01." + checksum + "xyz", patterns));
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
