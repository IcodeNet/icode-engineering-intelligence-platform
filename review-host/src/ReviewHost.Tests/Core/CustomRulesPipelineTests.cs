using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Core;

/// <summary>Custom rule findings flow through the plugin runner, suppression, fingerprints, the gate and SARIF like any other plugin's.</summary>
public class CustomRulesPipelineTests : IDisposable
{
    private const string FileName = "src/orders.ts";
    private const string Content = "const a = 1;\nconsole.log(a);\nconst b = 2;\n";
    private const string Policy = """
        gate:
          failThreshold: Major
          advisoryOnly: false
        customRules:
          rules:
            - id: no-console-log
              pattern: 'console\.log\('
              severity: Major
              message: 'No console.log.'
              suggestion: 'Use the logger.'
        """;

    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try
            {
                if (Directory.Exists(p))
                    Directory.Delete(p, true);
                else
                    File.Delete(p);
            }
            catch { }
        }
    }

    private string Temp(string name, string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-pipeline-{Guid.NewGuid():N}-{name}");
        File.WriteAllText(path, content);
        _tempPaths.Add(path);
        return path;
    }

    private (ReviewContext Context, string PolicyPath) Context(string fileContent = Content, string policy = Policy)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-pipeline-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        _tempPaths.Add(root);
        File.WriteAllText(Path.Combine(root, FileName), fileContent);
        var policyPath = Temp("policy.yml", policy);
        var lineCount = fileContent.Split('\n').Length - 1;
        var diff = $"diff --git a/{FileName} b/{FileName}\nnew file mode 100644\n--- /dev/null\n+++ b/{FileName}\n@@ -0,0 +1,{lineCount} @@\n"
            + string.Concat(fileContent.TrimEnd('\n').Split('\n').Select(l => "+" + l + "\n"));
        return (new ReviewContext { RepoRoot = root, PolicyPath = policyPath, UnifiedDiff = diff, ChangedFiles = [FileName] }, policyPath);
    }

    private static IReadOnlyList<Finding> RunPlugin(ReviewContext ctx) =>
        PluginRunner.RunWithOutcomes([new CustomRulesPlugin()], ctx, TimeSpan.FromSeconds(30)).Findings;

    [Fact]
    public void PluginRunner_SetsTheSourcePlugin_AndReportsSuccess()
    {
        var (ctx, _) = Context();
        var (findings, outcomes) = PluginRunner.RunWithOutcomes([new CustomRulesPlugin()], ctx, TimeSpan.FromSeconds(30));

        var f = Assert.Single(findings);
        Assert.Equal("CustomRules", f.SourcePlugin);
        Assert.Equal("Custom-no-console-log", f.Rule);
        Assert.Equal(2, f.Line);
        var outcome = Assert.Single(outcomes);
        Assert.Equal("CustomRules", outcome.Name);
        Assert.Equal("success", outcome.Status);
    }

    [Fact]
    public void InlineMarker_SuppressesTheFinding_WhenInlineSuppressionsAreEnabled()
    {
        var (ctx, _) = Context("const a = 1;\n// eip-ignore:Custom-no-console-log\nconsole.log(a);\n");
        var findings = RunPlugin(ctx);
        Assert.Equal(3, Assert.Single(findings).Line);

        var applied = SuppressionEngine.Apply(findings, ctx.RepoRoot, ctx.ChangedFiles, [], allowInline: true);

        var f = Assert.Single(applied);
        Assert.True(f.IsSuppressed);
        Assert.Equal("inline", f.SuppressionSource);
    }

    [Fact]
    public void InlineMarker_IsIgnored_WhenInlineSuppressionsAreDisabled()
    {
        var (ctx, _) = Context("const a = 1;\n// eip-ignore:Custom-no-console-log\nconsole.log(a);\n");
        var findings = RunPlugin(ctx);

        var applied = SuppressionEngine.Apply(findings, ctx.RepoRoot, ctx.ChangedFiles, [], allowInline: false);

        Assert.False(applied.Single(f => f.Rule == "Custom-no-console-log").IsSuppressed);
        Assert.Contains(applied, f => f.Rule == GateLogic.ConfigurationRule);
    }

    [Fact]
    public void PolicySuppression_ByCustomRuleName_Applies()
    {
        var (ctx, _) = Context();
        var suppression = new PolicySuppression { Rule = "Custom-no-console-log", FileGlob = "src/**", Reason = "Legacy logging" };

        var applied = SuppressionEngine.Apply(RunPlugin(ctx), ctx.RepoRoot, ctx.ChangedFiles, [suppression]);

        var f = Assert.Single(applied);
        Assert.True(f.IsSuppressed);
        Assert.Equal("policy", f.SuppressionSource);
        Assert.Equal("Legacy logging", f.SuppressionReason);
    }

    [Fact]
    public void Fingerprints_AreStable_AndDifferByLine()
    {
        var (ctx, _) = Context();
        var first = FingerprintHelper.PopulateFingerprints(RunPlugin(ctx)).Single();
        var second = FingerprintHelper.PopulateFingerprints(RunPlugin(ctx)).Single();
        Assert.Matches("^[0-9a-f]{32}$", first.Fingerprint!);
        Assert.Equal(first.Fingerprint, second.Fingerprint);

        var (movedCtx, _) = Context("const a = 1;\nconst b = 2;\nconsole.log(a);\n");
        var moved = FingerprintHelper.PopulateFingerprints(RunPlugin(movedCtx)).Single();
        Assert.NotEqual(first.Fingerprint, moved.Fingerprint);
    }

    [Fact]
    public void Gate_FailsOnAnActiveCustomFinding_ButNotOnASuppressedOrConfigurationOne()
    {
        var (ctx, policyPath) = Context();
        var gate = PolicyLoader.LoadGate(policyPath);
        var advisory = PolicyLoader.LoadAdvisoryOnlyPluginNames(policyPath);
        var findings = RunPlugin(ctx);
        Assert.False(GateLogic.Passes(findings, gate, advisory));

        var suppressed = findings.Select(f => f with { IsSuppressed = true }).ToList();
        Assert.True(GateLogic.Passes(suppressed, gate, advisory));

        var (badCtx, badPolicy) = Context(policy: "gate:\n  failThreshold: Info\n  advisoryOnly: false\ncustomRules:\n  rules:\n    - id: broken\n      pattern: '(unclosed'\n      severity: Blocker\n");
        var configOnly = RunPlugin(badCtx);
        var config = Assert.Single(configOnly);
        Assert.Equal(GateLogic.ConfigurationRule, config.Rule);
        Assert.True(GateLogic.Passes(configOnly, PolicyLoader.LoadGate(badPolicy), PolicyLoader.LoadAdvisoryOnlyPluginNames(badPolicy)));
    }

    [Fact]
    public void AdvisoryOnlyPlugin_ExcludesCustomFindingsFromTheGate()
    {
        var policy = Policy + "\nplugins:\n  CustomRules:\n    advisoryOnly: true\n";
        var (ctx, policyPath) = Context(policy: policy);

        var passed = GateLogic.Passes(
            RunPlugin(ctx),
            PolicyLoader.LoadGate(policyPath),
            PolicyLoader.LoadAdvisoryOnlyPluginNames(policyPath));

        Assert.True(passed);
    }

    [Fact]
    public void PluginsEntry_CanSwitchTheRulesOff()
    {
        var (_, policyPath) = Context();
        var off = Temp("off.yml", Policy + "\nplugins:\n  CustomRules:\n    enabled: false\n");
        Assert.True(PolicyLoader.LoadPluginConfig(policyPath).GetValueOrDefault("CustomRules", true));
        Assert.False(PolicyLoader.LoadPluginConfig(off)["CustomRules"]);
    }

    [Fact]
    public void Sarif_CarriesTheCustomRuleId_Line_Suggestion_AndFingerprint()
    {
        var (ctx, _) = Context();
        var findings = FingerprintHelper.PopulateFingerprints(RunPlugin(ctx));
        var sarifPath = Temp("results.sarif", "");

        SarifWriter.Write(sarifPath, findings, "1.0.0");

        using var doc = JsonDocument.Parse(File.ReadAllText(sarifPath));
        var run = doc.RootElement.GetProperty("runs")[0];
        var rule = run.GetProperty("tool").GetProperty("driver").GetProperty("rules")[0];
        Assert.Equal("Custom-no-console-log", rule.GetProperty("id").GetString());
        var result = run.GetProperty("results")[0];
        Assert.Equal("Custom-no-console-log", result.GetProperty("ruleId").GetString());
        Assert.Equal("error", result.GetProperty("level").GetString());
        var location = result.GetProperty("locations")[0].GetProperty("physicalLocation");
        Assert.Equal(FileName, location.GetProperty("artifactLocation").GetProperty("uri").GetString());
        Assert.Equal(2, location.GetProperty("region").GetProperty("startLine").GetInt32());
        Assert.Contains("Use the logger.", result.GetProperty("message").GetProperty("text").GetString());
        Assert.Equal(findings[0].Fingerprint, result.GetProperty("partialFingerprints").GetProperty("eip/v1").GetString());
    }
}
