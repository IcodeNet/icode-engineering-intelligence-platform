using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary><c>ReviewHost --explain-policy</c>: the layers, the origin of each key, the locks and the notes.</summary>
public class PolicyExplainTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"eip-explain-{Guid.NewGuid():N}");
    private readonly string _cwd;
    private readonly string _outside;
    private readonly string _basePath;

    private const string BaseYaml = """
        schemaVersion: "1.0"
        gate:
          failThreshold: Blocker
          advisoryOnly: true
          pluginTimeoutSeconds: 30
        prRisk:
          enabled: true
          warnIfChangedFilesOver: 50
        ai:
          enabled: false
          provider: azure-openai
          model: gpt-4o
        """;

    private const string OrgYaml = """
        gate:
          failThreshold: Major
          advisoryOnly: false
        ai:
          allowedProviders: [azure-openai]
        locked:
          - gate.advisoryOnly
          - ai.allowedProviders
        lockViolation: warn
        """;

    private const string RepoYaml = """
        gate:
          advisoryOnly: true
          pluginTimeoutSeconds: 20
        prRisk:
          warnIfChangedFilesOver: 25
        """;

    public PolicyExplainTests()
    {
        _cwd = Path.Combine(_parent, "checkout");
        _outside = Path.Combine(_parent, "elsewhere");
        Directory.CreateDirectory(_cwd);
        Directory.CreateDirectory(_outside);
        _basePath = WriteOutside("base.yml", BaseYaml);
    }

    public void Dispose()
    {
        try { Directory.Delete(_parent, true); } catch { }
    }

    private string WriteOutside(string name, string yaml)
    {
        var path = Path.Combine(_outside, name);
        File.WriteAllText(path, yaml);
        return path;
    }

    private string WriteRepo(string yaml, string relative = ".github/eip/policy.yml")
    {
        var path = Path.Combine(_cwd, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, yaml);
        return path;
    }

    private Dictionary<string, string?> Env(params (string Name, string Value)[] extra)
    {
        var env = new Dictionary<string, string?> { ["EIP_BASE_POLICY_PATH"] = _basePath, ["EIP_POLICY_SOURCE"] = "base" };
        foreach (var (name, value) in extra)
            env[name] = value;
        return env;
    }

    private (int Exit, string Out, string Err) Explain(Dictionary<string, string?> env, params string[] extraArguments)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var args = new List<string> { "--explain-policy" };
        args.AddRange(extraArguments);
        var exit = PolicyCommands.Run(args, output, error, _cwd, name => env.TryGetValue(name, out var value) ? value : null);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public void ThreeLayers_EachKeyNamesTheLayerThatSetIt()
    {
        WriteRepo(RepoYaml);
        var org = WriteOutside("org.yml", OrgYaml);

        var (exit, output, error) = Explain(Env(), "--org-policy", org);

        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains("failThreshold: Major  # org", output);            // organisation over base
        Assert.Contains("pluginTimeoutSeconds: 20  # repo", output);       // repository over base
        Assert.Contains("warnIfChangedFilesOver: 25  # repo", output);     // repository over base, same section as a base key
        Assert.Contains("provider: azure-openai  # base", output);         // base only
        Assert.Contains("  enabled: true  # base", output);                // prRisk.enabled: a key the repository section did not repeat
        Assert.Contains("key by key", output);
        Assert.Contains("organisation read (sha256 ", output);
        Assert.Contains($"base         {_basePath} (read)", output);
    }

    [Fact]
    public void LockedKeys_ShowTheOrganisationValueTheLockAndTheIgnoredRepositoryValue()
    {
        WriteRepo(RepoYaml);
        var org = WriteOutside("org.yml", OrgYaml);

        var (exit, output, _) = Explain(Env(), "--org-policy", org);

        Assert.Equal(0, exit);
        Assert.Contains("advisoryOnly: false  # org (locked)", output);    // the repository set true, the lock keeps the organisation value
        Assert.Contains("allowedProviders:  # org (locked)", output);
        Assert.Contains("locked keys: gate.advisoryOnly, ai.allowedProviders", output);
        Assert.Contains("repository values ignored because the key is locked: gate.advisoryOnly", output);
        Assert.Contains("lockViolation: warn", output);
        Assert.Contains("which the organisation policy locks", output);    // the note that a run reports
    }

    [Fact]
    public void LockViolationBlock_InAGatingRun_ExitsNonZero()
    {
        WriteRepo(RepoYaml);
        var org = WriteOutside("org.yml", OrgYaml.Replace("lockViolation: warn", "lockViolation: block"));

        var (exit, output, _) = Explain(Env(), "--org-policy", org);

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("lockViolation: block", output);
        Assert.Contains("a gating run fails", output);
        Assert.Contains("Exit code 1", output);
    }

    [Fact]
    public void TwoLayers_ASectionOfTheRepositoryReplacesTheWholeBaseSection()
    {
        WriteRepo("gate:\n  failThreshold: Major\n  advisoryOnly: false\n");

        var (exit, output, _) = Explain(Env());

        Assert.Equal(0, exit);
        Assert.Contains("failThreshold: Major  # repo", output);
        Assert.Contains("advisoryOnly: false  # repo", output);
        Assert.Contains("warnIfChangedFilesOver: 50  # base", output);
        Assert.Contains("per section", output);
        Assert.Contains("organisation not configured", output);
        Assert.Contains("none: no organisation policy is applied", output);
        // gate.pluginTimeoutSeconds is not in the repository section, so the base value is gone and the default of the code applies.
        Assert.DoesNotContain("pluginTimeoutSeconds: 30", output.Split("Gate\n")[0]);
        Assert.Contains("gate.pluginTimeoutSeconds", output);
        Assert.Contains("The policy gates: the job fails when the worst active finding is Major or above", output);
    }

    [Fact]
    public void ErrorModeRules_AreNamedInTheGate_OnlyWhenTheGateGates()
    {
        WriteRepo("gate:\n  failThreshold: Major\n  advisoryOnly: false\nprHygiene:\n  title: { mode: error }\n  description: { mode: warning }\n");
        var (exit, output, _) = Explain(Env());
        Assert.Equal(0, exit);
        Assert.Contains("Pull request rules in error mode also fail the job at any severity, whatever failThreshold is: prHygiene.title\n", output);

        WriteRepo("gate:\n  advisoryOnly: true\nprHygiene:\n  title: { mode: error }\n");
        (exit, output, _) = Explain(Env());
        Assert.Equal(0, exit);
        Assert.DoesNotContain("Pull request rules in error mode", output);
    }

    [Fact]
    public void WithoutARepositoryPolicy_EveryKeyComesFromTheBase()
    {
        var (exit, output, _) = Explain(Env());

        Assert.Equal(0, exit);
        Assert.Contains("(not found)", output);
        Assert.Contains("failThreshold: Blocker  # base", output);
        Assert.DoesNotContain("# repo", output.Split("Locks\n")[0]);
    }

    [Fact]
    public void KeysThatNoLayerSets_AreListedAsDefaults()
    {
        var (_, output, _) = Explain(Env());

        var section = output.Split("Keys that no layer sets")[1].Split("\n\n")[0];
        Assert.Contains("gate.newFindingsOnly", section);
        Assert.Contains("secretScan.*", section);
        Assert.DoesNotContain("gate.failThreshold", section);
    }

    [Fact]
    public void GovernanceInvalid_IsNamedInTheAiSummaryAndTheNotes()
    {
        WriteRepo("""
            ai:
              enabled: true
              provider: anthropic
              model: claude-example-model
              allowedProviders: anthropic
            """);

        var (exit, output, _) = Explain(Env());

        Assert.Equal(0, exit);
        Assert.Contains("governance keys that cannot be read: ai.allowedProviders", output);
        Assert.Contains("governance-invalid", output);
        Assert.Contains("ai.allowedProviders: expected a list of names; AI review skipped.", output);
    }

    [Fact]
    public void AiSummary_ShowsProviderGovernanceFallbackAndCostCapWithoutTheEndpointPath()
    {
        WriteRepo("""
            ai:
              enabled: true
              provider: openai-compatible
              model: example-model
              baseUrl: https://gateway.acme-co.example:8443/v1/secret-path
              allowedHosts: [gateway.acme-co.example]
              allowedProviders: [openai-compatible, anthropic]
              allowedModels: ["example-*"]
              maxCostPerRun: 0.5
              costPerMillionInputTokens: 1
              costPerMillionOutputTokens: 2
              fallback:
                - provider: anthropic
                  model: claude-example-model
            """);

        var (exit, output, _) = Explain(Env());

        Assert.Equal(0, exit);
        Assert.Contains("enabled: true", output);
        Assert.Contains("provider: openai-compatible; model: example-model", output);
        Assert.Contains("endpoint: https://gateway.acme-co.example:8443", output);
        Assert.Contains("allowed providers: openai-compatible, anthropic; allowed models: example-*; allowed hosts: gateway.acme-co.example", output);
        Assert.Contains("cost cap per run: 0.5 USD; rates set: true", output);
        Assert.Contains("fallback 1: anthropic / claude-example-model", output);
        Assert.Contains("governance keys: readable", output);
    }

    [Fact]
    public void UnknownKeysAndWrongTypes_AreReportedAsNotes()
    {
        WriteRepo("secretScann:\n  enabled: true\ngate:\n  advisoryOnly: perhaps\n");

        var (exit, output, _) = Explain(Env());

        Assert.Equal(0, exit);
        Assert.Contains("Policy: unknown section 'secretScann'; ignored", output);
        Assert.Contains("advisoryOnly", output.Split("Notes (")[1]);
    }

    // --- Refused layers and files ---

    [Fact]
    public void ARefusedRepositoryPolicy_ExitsNonZeroAndSaysSo()
    {
        WriteRepo("# " + new string('x', 300 * 1024) + "\n");

        var (exit, output, _) = Explain(Env(("EIP_POLICY_SOURCE", "head")));

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("is larger than 256 KB", output);
        Assert.Contains("repository   ", output);
        Assert.Contains("(refused)", output);
        Assert.Contains("Exit code 1", output);
    }

    [Fact]
    public void ARefusedOrganisationPolicy_ExitsNonZero()
    {
        WriteRepo(RepoYaml);

        var (exit, output, _) = Explain(Env(), "--org-policy", Path.Combine(_outside, "missing.yml"));

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("Organisation policy: the file was not found", output);
        Assert.Contains("organisation refused", output);
    }

    [Fact]
    public void AnOrganisationPolicyInsideTheCheckout_IsRefusedAsARunRefusesIt()
    {
        var inside = WriteRepo(OrgYaml, "org.yml");

        var (exit, output, _) = Explain(Env(), "--org-policy", inside);

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("inside the pull request checkout", output);
    }

    [Fact]
    public void AnAdvisoryRun_StillExitsNonZeroOnARefusedLayer_AndSaysTheRunContinues()
    {
        WriteRepo(RepoYaml);

        var (exit, output, _) = Explain(Env(("EIP_ADVISORY_ONLY", "true")), "--org-policy", Path.Combine(_outside, "missing.yml"));

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Contains("the run continues without the organisation layer", output);
        Assert.Contains("the workflow run is advisory", output);
    }

    [Fact]
    public void AnExplicitPolicyThatIsMissing_ExitsNonZeroWithAMessage()
    {
        var (exit, output, error) = Explain(Env(), "--policy", "no-such-policy.yml");

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Equal("", output);
        Assert.Contains("the policy file was not found: no-such-policy.yml", error);
    }

    [Fact]
    public void AnExplicitPolicyPath_IsReadRelativeToTheCurrentDirectory()
    {
        WriteRepo("gate:\n  failThreshold: Minor\n  advisoryOnly: false\n", "custom/eip.yml");

        var (exit, output, _) = Explain(Env(), "--policy", "custom/eip.yml");

        Assert.Equal(0, exit);
        Assert.Contains("failThreshold: Minor  # repo", output);
    }

    [Fact]
    public void ThePolicyPathSetting_IsUsedWhenNoPolicyIsNamed()
    {
        WriteRepo("gate:\n  failThreshold: Minor\n  advisoryOnly: false\n", "from-env.yml");

        var (exit, output, _) = Explain(Env(("EIP_POLICY_PATH", "from-env.yml")));

        Assert.Equal(0, exit);
        Assert.Contains("failThreshold: Minor  # repo", output);
    }

    [Fact]
    public void AMalformedPolicy_ExitsNonZeroWithoutAStackTrace()
    {
        WriteRepo("gate: [unclosed\n  - : :\n");

        var (exit, output, error) = Explain(Env());

        Assert.Equal(PolicyCommands.ExitRefused, exit);
        Assert.Equal("", output);
        Assert.Contains("could not be read as a YAML map", error);
        Assert.DoesNotContain("   at ", error);
    }

    // --- The same composition as a run ---

    [Fact]
    public void Composer_GivesTheEffectivePolicyThatTheLoadersRead()
    {
        var repo = WriteRepo(RepoYaml);
        var org = WriteOutside("org.yml", OrgYaml);
        var lines = new List<string>();

        var composition = PolicyComposer.Compose(new PolicyCompositionRequest
        {
            RepoRoot = _cwd,
            PolicyPath = repo,
            PolicySource = "base",
            AdvisoryRun = false,
            BasePolicyPath = _basePath,
            OrgPolicyPath = org,
            Log = lines.Add
        });

        try
        {
            Assert.NotNull(composition.OrgPolicy);
            Assert.Equal("gate.advisoryOnly", Assert.Single(composition.OrgLockViolations));
            Assert.Contains(lines, line => line.StartsWith("Policy layers: merging base", StringComparison.Ordinal));
            var gate = PolicyLoader.LoadGate(composition.EffectivePolicyPath);
            Assert.False(gate.AdvisoryOnly);
            Assert.Equal(Severity.Major, gate.FailThreshold);
            Assert.Equal(20, gate.PluginTimeoutSeconds);
        }
        finally
        {
            File.Delete(composition.EffectivePolicyPath);
        }
    }

    [Fact]
    public void Composer_WithNoFiles_NotesTheMissingPolicy()
    {
        var composition = PolicyComposer.Compose(new PolicyCompositionRequest
        {
            RepoRoot = _cwd,
            PolicyPath = ".github/eip/policy.yml",
            PolicySource = "base",
            AdvisoryRun = true,
            BasePolicyPath = Path.Combine(_outside, "none.yml"),
            Log = _ => { }
        });

        Assert.Contains("Policy file missing or not found; using default gate and plugin config.", composition.Warnings);
        Assert.Null(composition.OrgPolicy);
        Assert.False(composition.OrgPolicyConfigured);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Composer_WithARefusedRepositoryAndOrganisationPolicy_ListsTheNotesInOrder_AndSetsTheFailureFlagsOnlyForAGatingRun(bool advisoryRun)
    {
        // An oversize repository policy (source head) and an organisation policy that is not there, with no base policy file.
        var repo = WriteRepo("# " + new string('x', 300 * 1024) + "\n");

        var composition = PolicyComposer.Compose(new PolicyCompositionRequest
        {
            RepoRoot = _cwd,
            PolicyPath = repo,
            PolicySource = "head",
            AdvisoryRun = advisoryRun,
            BasePolicyPath = Path.Combine(_outside, "none.yml"),
            OrgPolicyPath = Path.Combine(_outside, "missing.yml"),
            Log = _ => { }
        });

        Assert.Equal(3, composition.Warnings.Count);
        Assert.StartsWith("Repository policy: the file in the pull request checkout is not read because it is larger than 256 KB", composition.Warnings[0]);
        Assert.StartsWith("Organisation policy: the file was not found", composition.Warnings[1]);
        Assert.Equal("Policy file missing or not found; using default gate and plugin config.", composition.Warnings[2]);
        Assert.Equal(composition.Warnings[0], composition.RepositoryPolicyNote);
        Assert.Equal(composition.Warnings[1], composition.OrgPolicyNote);
        Assert.Equal("", composition.FullRepoPolicyPath);
        Assert.True(composition.OrgPolicyConfigured);
        Assert.Null(composition.OrgPolicy);
        // A gating run fails on a refused layer; an advisory run notes it and continues.
        Assert.Equal(!advisoryRun, composition.PolicyRefusalFailsRun);
        Assert.Equal(!advisoryRun, composition.OrgPolicyFailsRun);
        Assert.Contains(advisoryRun ? "the run uses the EIP base policy" : "the run fails", composition.Warnings[0]);
        Assert.Contains(advisoryRun ? "the run continues without the organisation layer" : "the run fails", composition.Warnings[1]);
    }

    [Fact]
    public void Origins_ForTwoLayers_FollowTheSectionAndForThreeLayersTheKey()
    {
        var layers = new PolicyLayers(
            new Dictionary<string, object> { ["gate"] = new Dictionary<string, object> { ["failThreshold"] = "Blocker" } },
            null,
            new Dictionary<string, object> { ["ai"] = new Dictionary<string, object> { ["enabled"] = "false" } },
            Array.Empty<string>());

        Assert.Equal(PolicyOrigins.BaseLayer, PolicyOrigins.Of(["gate", "failThreshold"], layers, out var locked));
        Assert.False(locked);
        Assert.Equal(PolicyOrigins.RepoLayer, PolicyOrigins.Of(["ai", "enabled"], layers, out _));

        var three = new PolicyLayers(
            layers.Base,
            new Dictionary<string, object> { ["gate"] = new Dictionary<string, object> { ["failThreshold"] = "Major", ["advisoryOnly"] = "false" } },
            new Dictionary<string, object> { ["gate"] = new Dictionary<string, object> { ["advisoryOnly"] = "true" } },
            ["Gate.AdvisoryOnly"]);

        Assert.Equal(PolicyOrigins.OrgLayer, PolicyOrigins.Of(["gate", "failThreshold"], three, out locked));
        Assert.False(locked);
        Assert.Equal(PolicyOrigins.OrgLayer, PolicyOrigins.Of(["gate", "advisoryOnly"], three, out locked));
        Assert.True(locked);
    }

    [Fact]
    public void TestExpectation_WhenOff_PrintsAHintWithTheStackNames()
    {
        WriteRepo(RepoYaml);

        var (exit, output, _) = Explain(Env());

        Assert.Equal(0, exit);
        Assert.Contains("Test expectation", output);
        Assert.Contains("enabled: false", output);
        Assert.Contains("testExpectation.stacks to one or more of dotnet, node, python, java, go", output);
        Assert.Contains("--init-policy --stack <name>", output);
    }

    [Fact]
    public void TestExpectation_WhenOn_PrintsTheStacksAndNotesAnUnknownOne()
    {
        WriteRepo(RepoYaml + "\ntestExpectation:\n  enabled: true\n  stacks: [python, dotnet, ruby]\n");

        var (exit, output, _) = Explain(Env());

        Assert.Equal(0, exit);
        Assert.Contains("enabled: true; stacks: dotnet, python", output);
        Assert.DoesNotContain("hint: set testExpectation", output);
        Assert.Contains("testExpectation.stacks: unknown stack 'ruby' is ignored", output);
    }
}
