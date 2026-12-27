using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// The security surface (<see cref="SecuritySurfaceBuilder"/>, <see cref="SecuritySurfaceMarkdown"/>): each signal, the rating rules, the lines that do not
/// count (comments, tests, docs, an author file), the dependency review taking over from the manifest rule, the report section and the policy key.
/// </summary>
public class SecuritySurfaceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-security-surface-{Guid.NewGuid():N}");

    public SecuritySurfaceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string Diff(string path, params string[] lines)
    {
        var added = lines.Count(l => !l.StartsWith('-'));
        var removed = lines.Count(l => !l.StartsWith('+'));
        var body = string.Join("\n", lines);
        return $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1,{removed} +1,{added} @@\n{body}\n";
    }

    private static SecuritySurfaceSummary Build(IReadOnlyList<string> files, string? diff = null, IReadOnlyList<Finding>? findings = null, bool dependencyReviewRan = false, string? policy = null) =>
        SecuritySurfaceBuilder.Build(new SecuritySurfaceInput(files, diff, findings ?? [], dependencyReviewRan, policy));

    private static Finding F(string rule, string id, string message = "A synthetic message.", bool suppressed = false) => new()
    {
        Id = id, Severity = Severity.Major, Rule = rule, Message = message, File = "x", Category = "Security", IsSuppressed = suppressed
    };

    [Fact]
    public void NoSignal_IsLow_WithNoSignals()
    {
        var surface = Build(["src/acme-orders-web/pricing.ts"], Diff("src/acme-orders-web/pricing.ts", "+export const total = 1;"));
        Assert.Equal("Low", surface.Level);
        Assert.Empty(surface.Signals);
    }

    [Theory]
    [InlineData("src/auth/LoginController.cs", true)]
    [InlineData("src/acme-orders-web/OAuthCallback.ts", true)]
    [InlineData("src/acme-orders-web/crypto/hash.py", true)]
    [InlineData("config/secrets.yml", true)]
    [InlineData("src/acme-orders-web/UserPermissions.cs", true)]
    [InlineData("src/acme-orders-web/jwtIssuer.ts", true)]
    [InlineData("src/acme-orders-web/Authorization.cs", true)]
    [InlineData("AUTHORS", false)]
    [InlineData("src/acme-orders-web/authorName.ts", false)]
    [InlineData("docs/auth.md", false)]
    [InlineData("src/acme-orders-web/tokenizer.ts", false)]
    [InlineData("src/acme-orders-web/pricing.ts", false)]
    public void SensitivePath_MatchesWholeWordsAboutAuthCryptoSecretsOrPermissions(string path, bool expected) =>
        Assert.Equal(expected, SecuritySurfaceBuilder.IsSensitivePath(path));

    [Fact]
    public void SensitivePaths_AreOneMediumSignalWithTheirCount()
    {
        var surface = Build(["src/auth/LoginController.cs", "src/acme-orders-web/crypto/hash.py", "README.md"]);
        var signal = Assert.Single(surface.Signals);
        Assert.Equal(SecuritySurfaceCodes.SensitivePaths, signal.Code);
        Assert.Equal("Medium", signal.Level);
        Assert.Equal(2, signal.Count);
        Assert.Equal("2 changed files have a path about auth, crypto, secrets or permissions.", signal.Text);
        Assert.Equal("Medium", surface.Level);
    }

    [Fact]
    public void WorkflowPermissionsThatGrantWrite_AreHigh()
    {
        const string wf = ".github/workflows/release.yml";
        var surface = Build([wf], Diff(wf, "+permissions:", "+  contents: write", "-  contents: read", " jobs:"));
        var signal = Assert.Single(surface.Signals);
        Assert.Equal(SecuritySurfaceCodes.WorkflowAccess, signal.Code);
        Assert.Equal("High", signal.Level);
        Assert.Equal(3, signal.Count);
        Assert.Equal("3 workflow lines add or remove permissions: or secrets:, and 1 added line grants write access or passes every secret.", signal.Text);
        Assert.Equal("High", surface.Level);
    }

    [Fact]
    public void WorkflowSecretsInherit_IsHigh_AndAReadOnlyChangeIsMedium()
    {
        const string wf = ".github/workflows/ci.yml";
        Assert.Equal("High", Build([wf], Diff(wf, "+    secrets: inherit")).Level);
        var readOnly = Build([wf], Diff(wf, "+  pull-requests: read", "+      token: ${{ secrets.ACME_TOKEN }}", "+# permissions: write-all"));
        var signal = Assert.Single(readOnly.Signals);
        Assert.Equal("Medium", signal.Level);
        Assert.Equal(2, signal.Count);
    }

    [Fact]
    public void PermissionLinesOutsideWorkflows_DoNotCount()
    {
        var surface = Build(["deploy/values.yml"], Diff("deploy/values.yml", "+permissions: write"));
        Assert.Empty(surface.Signals);
    }

    [Fact]
    public void AddedNetworkCallsAndProcessStarts_CountInSourceButNotInTestsCommentsOrDocs()
    {
        var diff = Diff("src/acme-orders-web/client.ts", "+const r = await fetch(url);", "+// fetch(old)", "+import { execSync } from 'child_process';", " const x = fetch(y);")
            + Diff("src/acme-orders-web/client.test.ts", "+await fetch(url);")
            + Diff("docs/client.md", "+Call fetch(url) here.")
            + Diff("tools/run.py", "+subprocess.run(['ls'])", "+requests.get(url)");
        var surface = Build(["src/acme-orders-web/client.ts", "src/acme-orders-web/client.test.ts", "docs/client.md", "tools/run.py"], diff);
        var signal = Assert.Single(surface.Signals);
        Assert.Equal(SecuritySurfaceCodes.NetworkOrProcess, signal.Code);
        Assert.Equal(4, signal.Count);
        Assert.Equal("2 added source lines make a network call, and 2 added source lines start a process.", signal.Text);
    }

    [Fact]
    public void ManifestWithAddedLines_IsANewDependency_WhenTheDependencyReviewDidNotRun()
    {
        var diff = Diff("package.json", "+    \"left-pad\": \"1.3.0\",");
        var signal = Assert.Single(Build(["package.json"], diff).Signals);
        Assert.Equal(SecuritySurfaceCodes.NewDependency, signal.Code);
        Assert.Equal("1 dependency manifest or lockfile has added lines, so the change may add a dependency.", signal.Text);
        Assert.Empty(Build(["package.json"], Diff("package.json", "-    \"left-pad\": \"1.3.0\",")).Signals);
    }

    [Fact]
    public void DependencyReviewFindings_DecideTheNewDependencySignal_WhenItRan()
    {
        var diff = Diff("package-lock.json", "+  \"version\": \"2.0.0\",");
        var added = F(DependencyReviewSkill.RuleName, DependencyReviewSkill.ChangesId, "Dependency changes in the npm lockfile 'package-lock.json': 1 added. Added: left-pad 1.3.0.");
        var changedOnly = F(DependencyReviewSkill.RuleName, DependencyReviewSkill.ChangesId, "Dependency changes in the npm lockfile 'package-lock.json': 1 changed. Changed: left-pad 1.2.0 to 1.3.0.");
        var signal = Assert.Single(Build(["package-lock.json"], diff, [added, changedOnly], dependencyReviewRan: true).Signals);
        Assert.Equal(1, signal.Count);
        Assert.Equal("1 lockfile adds packages, as the dependency review lists.", signal.Text);
        Assert.Empty(Build(["package-lock.json"], diff, [changedOnly], dependencyReviewRan: true).Signals);
    }

    [Theory]
    [InlineData(".github/CODEOWNERS", null, true)]
    [InlineData("CODEOWNERS", null, true)]
    [InlineData(".github/eip/policy.yml", null, true)]
    [InlineData("config/eip-policy.yml", "config/eip-policy.yml", true)]
    [InlineData("config/eip-policy.yml", null, false)]
    [InlineData("src/CODEOWNERS.ts", null, false)]
    public void OwnershipOrPolicyFiles_AreCodeownersThePolicyAndEipFiles(string path, string? policy, bool expected) =>
        Assert.Equal(expected, SecuritySurfaceBuilder.IsOwnershipOrPolicyFile(path, policy));

    [Fact]
    public void OwnershipOrPolicyChange_IsHigh()
    {
        var surface = Build([".github/CODEOWNERS"]);
        Assert.Equal("High", surface.Level);
        Assert.Equal("1 CODEOWNERS or policy file changes, so who reviews or what EIP checks may change.", Assert.Single(surface.Signals).Text);
    }

    [Fact]
    public void ActiveUnpinnedActionFindings_AreCounted_AndSuppressedOnesAreNot()
    {
        var findings = new[]
        {
            F(ActionPinningSkill.RuleName, ActionPinningSkill.UnpinnedId),
            F(ActionPinningSkill.RuleName, ActionPinningSkill.UnpinnedId, suppressed: true),
            F(ActionPinningSkill.RuleName, ActionPinningSkill.UnreadableId)
        };
        var signal = Assert.Single(Build(["README.md"], null, findings).Signals);
        Assert.Equal(SecuritySurfaceCodes.UnpinnedActions, signal.Code);
        Assert.Equal("1 action reference is not pinned to a full commit SHA.", signal.Text);
    }

    [Fact]
    public void ThreeMediumSignals_AreHigh_AndHighSignalsComeFirst()
    {
        var diff = Diff("src/auth/client.ts", "+await fetch(url);") + Diff("package.json", "+  \"acme-lib\": \"1.0.0\",");
        var three = Build(["src/auth/client.ts", "package.json"], diff, [F(ActionPinningSkill.RuleName, ActionPinningSkill.UnpinnedId)]);
        Assert.Equal("High", three.Level);
        Assert.Equal(4, three.Signals.Count);

        var withHigh = Build(["src/auth/client.ts", "CODEOWNERS"]);
        Assert.Equal(new[] { SecuritySurfaceCodes.OwnershipOrPolicy, SecuritySurfaceCodes.SensitivePaths }, withHigh.Signals.Select(s => s.Code).ToArray());
    }

    [Fact]
    public void Section_FoldsTheSignals_UnderASummaryWithTheRatingAndCount()
    {
        var lines = new List<string>();
        SecuritySurfaceMarkdown.AppendSection(lines, Build(["src/auth/client.ts", "CODEOWNERS"]));
        Assert.Equal(SecuritySurfaceMarkdown.StartMarker, lines[0]);
        Assert.Equal("<summary><strong>Security surface: High (check the security impact closely), 2 signals</strong></summary>", lines[2]);
        Assert.Contains("- **High:** 1 CODEOWNERS or policy file changes, so who reviews or what EIP checks may change.", lines);
        Assert.Contains("- **Medium:** 1 changed file has a path about auth, crypto, secrets or permissions.", lines);
        Assert.Equal(SecuritySurfaceMarkdown.EndMarker, lines[^2]);

        var low = new List<string>();
        SecuritySurfaceMarkdown.AppendSection(low, Build(["src/acme-orders-web/pricing.ts"]));
        Assert.Contains("<summary><strong>Security surface: Low (no security signal found), 0 signals</strong></summary>", low);

        var none = new List<string>();
        SecuritySurfaceMarkdown.AppendSection(none, null);
        Assert.Empty(none);
    }

    [Fact]
    public void Report_CarriesTheSection_AfterTheMergeRiskLine()
    {
        var surface = Build([".github/CODEOWNERS"]);
        var risk = new MergeRiskSummary { Level = "Low", Reasons = [] };
        ArtifactWriter.Write(_dir, [], mergeRisk: risk, securitySurface: surface);
        var report = File.ReadAllText(Path.Combine(_dir, "report.md"));
        var riskAt = report.IndexOf(MergeRiskMarkdown.EndMarker, StringComparison.Ordinal);
        var surfaceAt = report.IndexOf(SecuritySurfaceMarkdown.StartMarker, StringComparison.Ordinal);
        Assert.True(riskAt >= 0 && surfaceAt > riskAt);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("report:\n  securitySurface:\n    enabled: false\n", false)]
    [InlineData("report:\n  securitySurface:\n    enabled: true\n", true)]
    public void PolicyKey_IsOnByDefault(string? yaml, bool expected)
    {
        var path = Path.Combine(_dir, "policy.yml");
        File.WriteAllText(path, yaml ?? "schemaVersion: \"1.0\"\n");
        Assert.Equal(expected, PolicyLoader.LoadReportSecuritySurface(path).Enabled);
    }
}
