using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// A result of a dedicated secret scanner read through SARIF ingest is a secret finding, like SecretScan: no recorded dismissal applies, results.sarif
/// never records a suppression, a file-level marker does not suppress it, and gate.newFindingsOnly does not exempt it.
/// </summary>
public class IngestedSecretFindingsTests : IDisposable
{
    private const string Fp = "0123456789abcdef0123456789abcdef";
    private readonly IngestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private IReadOnlyList<Finding> Run(string policyYaml, string sarif, string tool = "t", string? rules = null, string? resultProperties = null)
    {
        _ws.WriteIngest("scan.sarif",
            "{\"version\":\"2.1.0\",\"runs\":[{\"tool\":{\"driver\":{\"name\":\"" + tool + "\"" + (rules == null ? "" : ",\"rules\":" + rules) + "}},\"results\":["
            + "{\"ruleId\":\"" + sarif + "\"" + (resultProperties == null ? "" : ",\"properties\":" + resultProperties)
            + ",\"level\":\"error\",\"message\":{\"text\":\"Possible credential.\"},\"locations\":[{\"physicalLocation\":{\"artifactLocation\":{\"uri\":\"src/web/config.ts\"},\"region\":{\"startLine\":3}}}]}]}]}");
        var context = new ReviewContext { RepoRoot = _ws.Repo, PolicyPath = _ws.WritePolicy(policyYaml), ChangedFiles = ["src/web/config.ts"] };
        var findings = new SarifIngestSkill(() => _ws.Ingest).Evaluate(context).Where(f => f.Rule != GateLogic.ConfigurationRule).ToList();
        return FingerprintHelper.PopulateFingerprintsV2(FingerprintHelper.PopulateFingerprints(findings));
    }

    private static string Source(string name, string extra = "") => $"ingest:\n  - name: {name}\n    path: scan.sarif\n{extra}";

    [Theory]
    [InlineData("gitleaks")]
    [InlineData("Gitleaks-pr")]
    [InlineData("trufflehog")]
    [InlineData("detect-secrets")]
    [InlineData("github-secret-scanning")]
    [InlineData("secrets")]
    public void AKnownSecretScannerSourceName_MarksEveryFindingAsASecret(string name)
    {
        var finding = Assert.Single(Run(Source(name), "generic-api-key"));
        Assert.True(finding.IsSecret);
        Assert.True(SecretFindings.IsSecret(finding));
    }

    [Fact]
    public void ASourceMarkedSecretsTrue_MarksEveryFindingAsASecret_WhateverItIsCalled()
    {
        Assert.True(Assert.Single(Run(Source("creds", "    secrets: true\n"), "R1")).IsSecret);
    }

    [Fact]
    public void ASourceThatIsNotMarked_IsNotASecretSource()
    {
        var finding = Assert.Single(Run(Source("deps"), "DEP-0001"));
        Assert.False(finding.IsSecret);
        Assert.False(SecretFindings.IsSecret(finding));
        Assert.False(Assert.Single(Run(Source("deps", "    secrets: false\n"), "DEP-0001")).IsSecret);
    }

    [Fact]
    public void ASecretsValueThatIsNotABoolean_ReadsAsTrue_AndIsReported()
    {
        var config = IngestPolicy.Load(_ws.WritePolicy(Source("creds", "    secrets: maybe\n")));
        Assert.True(Assert.Single(config.Sources).Secrets);
        Assert.Contains(config.Warnings, w => w.Contains("secrets 'maybe' is not a boolean", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSarifToolName_MarksTheRun()
    {
        Assert.True(Assert.Single(Run(Source("scan"), "R1", tool: "gitleaks")).IsSecret);
        Assert.True(Assert.Single(Run(Source("scan"), "R1", tool: "TruffleHog")).IsSecret);
        Assert.False(Assert.Single(Run(Source("scan"), "R1", tool: "semgrep")).IsSecret);
    }

    [Fact]
    public void ARuleTagThatContainsSecret_MarksTheFinding_AResultTagToo()
    {
        var tagged = "[{\"id\":\"R1\",\"properties\":{\"tags\":[\"security\",\"External/Secrets\"]}},{\"id\":\"R2\",\"properties\":{\"tags\":[\"style\"]}}]";
        Assert.True(Assert.Single(Run(Source("scan"), "R1", rules: tagged)).IsSecret);
        Assert.False(Assert.Single(Run(Source("scan"), "R2", rules: tagged)).IsSecret);
        Assert.True(Assert.Single(Run(Source("scan"), "R3", resultProperties: "{\"tags\":[\"secret\"]}")).IsSecret);
        Assert.False(Assert.Single(Run(Source("scan"), "R3", resultProperties: "{\"tags\":[7,null,\"lint\"]}")).IsSecret);
    }

    [Fact]
    public void AnIngestedSecret_CannotBeDismissed_AndIsNotRecordedAsSuppressed()
    {
        var finding = Assert.Single(Run(Source("gitleaks", "    advisory: false\n"), "generic-api-key")) with { Severity = Severity.Major };
        Assert.True(BaselineDecisions.IsNeverDismissed(finding));

        var dismissals = new Dictionary<string, BaselineDismissal> { [finding.FingerprintV2!] = new(finding.FingerprintV2!, "dev-user", "Synthetic key in a fixture", DateTime.UtcNow.AddDays(30)) };
        var applied = BaselineDecisions.Apply([finding with { Status = FindingStatus.Existing }], dismissals, out var refused);
        Assert.False(applied[0].IsSuppressed);
        Assert.Equal(1, refused);

        var suppressed = finding with { IsSuppressed = true, SuppressionSource = "policy", SuppressionReason = "accepted" };
        Assert.False(SarifWriter.IsRecordedAsSuppressed(suppressed));
        Assert.True(SarifWriter.IsRecordedAsSuppressed(suppressed with { IsSecret = false }));
        var path = Path.Combine(_ws.Root, "results.sarif");
        SarifWriter.Write(path, [suppressed], "1.0.0");
        using var sarif = JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(sarif.RootElement.GetProperty("runs")[0].GetProperty("results")[0].TryGetProperty("suppressions", out _));
    }

    [Fact]
    public void AnIngestedSecret_IsNotSuppressedByAFileMarker_ButAPolicySuppressionStillApplies()
    {
        _ws.WriteRepo("src/web/config.ts", "// eip-ignore-file: gitleaks.generic-api-key\nconst key = 1;\n");
        var findings = Run(Source("gitleaks", "    advisory: false\n    allowInlineSuppression: true\n"), "generic-api-key");

        var marked = SuppressionEngine.Apply(findings, _ws.Repo, ["src/web/config.ts"], []);
        Assert.False(marked.Single(f => f.Rule == "gitleaks.generic-api-key").IsSuppressed);
        var note = Assert.Single(marked, f => f.Rule == GateLogic.ConfigurationRule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.Contains("ingested secret-scanner finding", note.Message);

        var byPolicy = SuppressionEngine.Apply(findings, _ws.Repo, ["src/web/config.ts"],
            [new PolicySuppression { Rule = "gitleaks.generic-api-key", FileGlob = "src/**", Reason = "Test fixture key" }]);
        Assert.True(byPolicy.Single(f => f.Rule == "gitleaks.generic-api-key").IsSuppressed);
    }

    [Fact]
    public void AnExistingIngestedSecret_StillGatesUnderNewFindingsOnly_AnOrdinaryIngestedFindingDoesNot()
    {
        var gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false, NewFindingsOnly = true };
        foreach (var (name, expectedPass) in new[] { ("gitleaks", false), ("deps", true) })
        {
            var findings = Run(Source(name, "    advisory: false\n"), "R1");
            var (statused, _) = BaselineStore.Apply(findings, findings.Select(f => f.FingerprintV2!).ToHashSet());
            Assert.Equal(FindingStatus.Existing, statused[0].Status);
            Assert.Equal(expectedPass, GateLogic.Passes(statused, gate));
        }
    }

    [Fact]
    public void AnIngestedSecret_TakesNoFixOnItsLine()
    {
        var secret = Assert.Single(Run(Source("gitleaks"), "R1"));
        var other = new Finding
        {
            Id = "C", Severity = Severity.Minor, Rule = "Custom-x", Message = "m", File = "src/web/config.ts", Category = "c", Line = 3,
            Fix = new FindingFix { StartLine = 3, EndLine = 3, ReplacementText = "x" }
        };
        Assert.Null(FixGuard.RemoveFixesOnSecretLines([secret, other])[1].Fix);
    }

    [Fact]
    public void FindingsJson_WritesSecretOnlyForASecretFinding()
    {
        var secret = Assert.Single(Run(Source("gitleaks"), "R1"));
        var ordinary = Assert.Single(Run(Source("deps"), "R2"));
        var dir = Path.Combine(_ws.Root, "out");
        ArtifactWriter.Write(dir, [secret, ordinary]);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "findings.json")));
        var findings = json.RootElement.GetProperty("findings");
        Assert.True(findings[0].GetProperty("secret").GetBoolean());
        Assert.False(findings[1].TryGetProperty("secret", out _));
    }

    [Fact]
    public void SecretScanFindings_AreSecrets_AndOtherFindingsAreNot()
    {
        var f = new Finding { Id = "A", Severity = Severity.Minor, Rule = "SecretScan", Message = "m", File = "a.cs", Category = "c" };
        Assert.True(SecretFindings.IsSecret(f));
        Assert.True(SecretFindings.IsSecret(f with { Rule = "Other", SourcePlugin = "SecretScan" }));
        Assert.False(SecretFindings.IsSecret(f with { Rule = "Other", Category = "Ingest" }));
        Assert.False(SecretFindings.IsSecretScannerName(null));
        Assert.False(SecretFindings.IsSecretScannerName("semgrep"));
    }
}
