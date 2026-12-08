using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

public class OrgPolicyTests : IDisposable
{
    private readonly string _checkout = Path.Combine(Path.GetTempPath(), $"eip-org-checkout-{Guid.NewGuid():N}");
    private readonly string _outside = Path.Combine(Path.GetTempPath(), $"eip-org-outside-{Guid.NewGuid():N}");
    private readonly List<string> _composed = new();

    public OrgPolicyTests()
    {
        Directory.CreateDirectory(_checkout);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_checkout, true); } catch { }
        try { Directory.Delete(_outside, true); } catch { }
        foreach (var path in _composed)
            try { File.Delete(path); } catch { }
    }

    private string Write(string name, string yaml)
    {
        var path = Path.Combine(_outside, name);
        File.WriteAllText(path, yaml);
        return path;
    }

    private OrgPolicyDocument LoadOrg(string yaml)
    {
        var path = Write($"org-{Guid.NewGuid():N}.yml", yaml);
        var refusal = OrgPolicyLayer.Load(_checkout, path, out var document);
        Assert.Null(refusal);
        Assert.NotNull(document);
        return document!;
    }

    private string Compose(string? baseYaml, string orgYaml, string? repoYaml, out IReadOnlyList<string> violations)
    {
        var basePath = baseYaml == null ? null : Write($"base-{Guid.NewGuid():N}.yml", baseYaml);
        var repoPath = repoYaml == null ? null : Write($"repo-{Guid.NewGuid():N}.yml", repoYaml);
        var effective = OrgPolicyLayer.Compose(basePath, LoadOrg(orgYaml), repoPath, out violations);
        _composed.Add(effective);
        return effective;
    }

    private string Compose(string? baseYaml, string orgYaml, string? repoYaml, out IReadOnlyList<string> violations, out string? refusal)
    {
        var basePath = baseYaml == null ? null : Write($"base-{Guid.NewGuid():N}.yml", baseYaml);
        var repoPath = repoYaml == null ? null : Write($"repo-{Guid.NewGuid():N}.yml", repoYaml);
        var effective = OrgPolicyLayer.Compose(basePath, LoadOrg(orgYaml), repoPath, out violations, out refusal);
        _composed.Add(effective);
        return effective;
    }

    // --- Merge: base, organisation, repository ---

    [Fact]
    public void Compose_MergesThreeLayersKeyByKey()
    {
        var effective = Compose(
            """
            gate:
              failThreshold: Blocker
              advisoryOnly: true
              pluginTimeoutSeconds: 30
            prRisk:
              enabled: true
              warnIfChangedFilesOver: 50
            """,
            """
            gate:
              failThreshold: Major
            prRisk:
              warnIfChangedFilesOver: 40
            """,
            """
            gate:
              advisoryOnly: false
            """,
            out var violations);

        var gate = PolicyLoader.LoadGate(effective);
        Assert.Equal(Severity.Major, gate.FailThreshold);       // organisation over base
        Assert.False(gate.AdvisoryOnly);                        // repository over base
        Assert.Equal(30, gate.PluginTimeoutSeconds);            // base, set by neither
        Assert.Equal(40, PolicyLoader.LoadPrRisk(effective).WarnIfChangedFilesOver);
        Assert.True(PolicyLoader.LoadPrRisk(effective).Enabled);
        Assert.Empty(violations);
    }

    [Fact]
    public void Compose_RepositoryWinsOverOrganisationForKeysThatAreNotLocked()
    {
        var effective = Compose(
            "gate:\n  failThreshold: Blocker\n",
            "gate:\n  failThreshold: Major\n",
            "gate:\n  failThreshold: Minor\n",
            out var violations);

        Assert.Equal(Severity.Minor, PolicyLoader.LoadGate(effective).FailThreshold);
        Assert.Empty(violations);
    }

    [Fact]
    public void Compose_ListsAreReplacedByTheHigherLayer()
    {
        const string baseYaml = "secretScan:\n  enabled: true\n  patterns:\n    - id: base-pattern\n      regex: \"BASE\"\n";
        const string orgYaml = "secretScan:\n  patterns:\n    - id: org-pattern\n      regex: \"ORG\"\n";

        var orgOnly = Compose(baseYaml, orgYaml, null, out _);
        var orgPatterns = PolicyLoader.LoadSecretScan(orgOnly).Patterns;
        Assert.Equal(new[] { "org-pattern" }, orgPatterns.Select(p => p.Id).ToArray());
        Assert.True(PolicyLoader.LoadSecretScan(orgOnly).Enabled);

        var withRepo = Compose(baseYaml, orgYaml, "secretScan:\n  patterns:\n    - id: repo-pattern\n      regex: \"REPO\"\n", out _);
        Assert.Equal(new[] { "repo-pattern" }, PolicyLoader.LoadSecretScan(withRepo).Patterns.Select(p => p.Id).ToArray());
    }

    [Fact]
    public void Compose_TestExpectationStacksAreReplacedByTheRepositoryList()
    {
        var effective = Compose(
            null,
            "testExpectation:\n  enabled: true\n  stacks: [dotnet, python]\n",
            "testExpectation:\n  stacks: [node]\n",
            out var violations);

        var config = PolicyLoader.LoadTestExpectation(effective);
        Assert.Equal(new[] { "node" }, config.Stacks.ToArray());
        Assert.True(config.Enabled);
        Assert.Empty(violations);
    }

    [Fact]
    public void Lock_OnTestExpectationStacks_KeepsTheOrganisationListAndRecordsTheAttempt()
    {
        var effective = Compose(
            null,
            "locked:\n  - testExpectation.stacks\ntestExpectation:\n  enabled: true\n  stacks: [dotnet, python]\n",
            "testExpectation:\n  stacks: [node]\n  watchPathPrefixes: [src]\n",
            out var violations);

        var config = PolicyLoader.LoadTestExpectation(effective);
        Assert.Equal(new[] { "dotnet", "python" }, config.Stacks.ToArray());
        Assert.Equal(new[] { "src" }, config.WatchPathPrefixes.ToArray());   // a key that is not locked still applies
        Assert.Equal(new[] { "testExpectation.stacks" }, violations.ToArray());
    }

    [Fact]
    public void Compose_NamedMapsMergeByName()
    {
        var effective = Compose(
            "plugins:\n  SecretScan:\n    enabled: true\n  PrRisk:\n    enabled: true\n",
            "plugins:\n  PrRisk:\n    advisoryOnly: true\n",
            "plugins:\n  SecretScan:\n    advisoryOnly: true\n",
            out _);

        var plugins = PolicyLoader.LoadPluginConfig(effective);
        Assert.True(plugins["SecretScan"]);
        Assert.True(plugins["PrRisk"]);
        var advisory = PolicyLoader.LoadAdvisoryOnlyPluginNames(effective);
        Assert.Contains("SecretScan", advisory);
        Assert.Contains("PrRisk", advisory);
    }

    [Fact]
    public void Compose_MissingLayersAreEmpty()
    {
        var orgYaml = "gate:\n  failThreshold: Major\n";

        var noRepo = Compose("gate:\n  advisoryOnly: false\n", orgYaml, null, out _);
        Assert.Equal(Severity.Major, PolicyLoader.LoadGate(noRepo).FailThreshold);
        Assert.False(PolicyLoader.LoadGate(noRepo).AdvisoryOnly);

        var noBase = Compose(null, orgYaml, "gate:\n  advisoryOnly: false\n", out _);
        Assert.Equal(Severity.Major, PolicyLoader.LoadGate(noBase).FailThreshold);
        Assert.False(PolicyLoader.LoadGate(noBase).AdvisoryOnly);
    }

    [Fact]
    public void Compose_NullValuesAreIgnored()
    {
        var effective = Compose(
            "gate:\n  failThreshold: Major\n",
            "gate:\n  failThreshold: Minor\n",
            "gate:\nsecretScan:\n  enabled: false\n",
            out _);

        Assert.Equal(Severity.Minor, PolicyLoader.LoadGate(effective).FailThreshold);
        Assert.False(PolicyLoader.LoadSecretScan(effective).Enabled);
    }

    [Fact]
    public void Compose_WithoutAnOrganisationLayer_RepositorySectionsStillReplaceBaseSections()
    {
        var basePath = Write("plain-base.yml", "gate:\n  failThreshold: Major\n  advisoryOnly: true\n");
        var repoPath = Write("plain-repo.yml", "gate:\n  advisoryOnly: false\n");

        var effective = PolicyLoader.GetEffectivePolicyPath(basePath, repoPath);
        _composed.Add(effective);

        // The section is replaced whole, so failThreshold is its default, not the base value.
        Assert.Equal(Severity.Blocker, PolicyLoader.LoadGate(effective).FailThreshold);
        Assert.False(PolicyLoader.LoadGate(effective).AdvisoryOnly);

        // With an organisation layer the same files merge key by key.
        var withOrg = Compose("gate:\n  failThreshold: Major\n  advisoryOnly: true\n", "lockViolation: warn\n", "gate:\n  advisoryOnly: false\n", out _);
        Assert.Equal(Severity.Major, PolicyLoader.LoadGate(withOrg).FailThreshold);
    }

    [Fact]
    public void Compose_ShippedBasePolicy_RoundTripsWithoutWarnings()
    {
        var basePath = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        var org = LoadOrg("lockViolation: warn\nlocked:\n  - ai.allowedProviders\n");

        var effective = OrgPolicyLayer.Compose(basePath, org, null, out var violations);
        _composed.Add(effective);

        Assert.Empty(violations);
        Assert.Empty(PolicyValidator.Validate(effective));
        Assert.Empty(PolicyLoader.GetBooleanWarnings(effective));
        Assert.Equal(PolicyLoader.LoadSecretScan(basePath).Patterns.Count, PolicyLoader.LoadSecretScan(effective).Patterns.Count);
        Assert.Equal(PolicyLoader.LoadGate(basePath).FailThreshold, PolicyLoader.LoadGate(effective).FailThreshold);
        Assert.Equal(PolicyLoader.LoadPrRisk(basePath).WarnIfChangedFilesOver, PolicyLoader.LoadPrRisk(effective).WarnIfChangedFilesOver);
    }

    // --- Locks ---

    [Fact]
    public void Lock_OnAKey_KeepsTheOrganisationValueAndRecordsTheAttempt()
    {
        var effective = Compose(
            null,
            """
            locked:
              - ai.allowedProviders
            ai:
              allowedProviders: [azure-openai]
            """,
            """
            ai:
              allowedProviders: [openai]
              model: gpt-repo
            """,
            out var violations);

        var ai = PolicyLoader.LoadAIConfig(effective);
        Assert.Equal(new[] { "azure-openai" }, ai.AllowedProviders.ToArray());
        Assert.Equal("gpt-repo", ai.Model);                      // a key that is not locked still applies
        Assert.Equal(new[] { "ai.allowedProviders" }, violations.ToArray());
    }

    [Fact]
    public void Lock_OnAPrHygieneMode_KeepsTheOrganisationMode()
    {
        var effective = Compose(
            null,
            """
            locked:
              - prHygiene.title.mode
            prHygiene:
              title: { mode: error }
            """,
            """
            prHygiene:
              title: { mode: warning, minLength: 20 }
            """,
            out var violations);

        var config = PolicyLoader.LoadPrHygiene(effective);
        Assert.Equal(PrCheckMode.Error, config.Title.Mode);
        Assert.Equal(20, config.Title.MinLength);               // a key that is not locked still applies
        Assert.Equal(new[] { "prHygiene.title.mode" }, violations.ToArray());
        Assert.Empty(OrgPolicyLayer.GetLockWarnings(new[] { "prHygiene.title.mode", "prHygiene.description.mode", "prHygiene.linkedWorkItem.mode" }));
    }

    [Fact]
    public void Lock_OnAPrHygieneEnabled_AlsoLocksItsMode()
    {
        // A rule's mode wins over its enabled, so without the implied lock a repository could switch the locked rule off with mode.
        var effective = Compose(
            null,
            """
            locked:
              - prHygiene.title.enabled
            prHygiene:
              title: { enabled: true }
            """,
            """
            prHygiene:
              title: { Mode: off, minLength: 20 }
            """,
            out var violations);

        var config = PolicyLoader.LoadPrHygiene(effective);
        Assert.True(config.Title.Enabled);
        Assert.Equal(PrCheckMode.BySeverity, config.Title.Mode);
        Assert.Equal(20, config.Title.MinLength);
        Assert.Equal(new[] { "prHygiene.title.mode" }, violations.ToArray());
        Assert.Equal(new[] { "prHygiene.title.enabled", "gate", "prHygiene.title.mode" }, OrgPolicyLayer.EffectiveLocks(new[] { "prHygiene.title.enabled", "gate" }).ToArray());
        Assert.Equal(new[] { "prHygiene.title.enabled", "prhygiene.TITLE.mode" }, OrgPolicyLayer.EffectiveLocks(new[] { "prHygiene.title.enabled", "prhygiene.TITLE.mode" }).ToArray());
    }

    [Fact]
    public void TheDescriptionTemplateKeys_LayerKeyByKey_AndALockedKeyKeepsTheOrganisationValue()
    {
        var layered = Compose(
            null,
            "prHygiene:\n  description:\n    mode: warning\n    template: { enabled: true, minSectionLength: 20 }\n",
            "prHygiene:\n  description:\n    template: { placeholders: [TBD] }\n",
            out var noViolations);
        var layeredRule = PolicyLoader.LoadPrHygiene(layered).Description;
        Assert.True(layeredRule.Template.Enabled);
        Assert.Equal(20, layeredRule.Template.MinSectionLength);
        Assert.Equal(new[] { "TBD" }, layeredRule.Template.Placeholders.ToArray());
        Assert.Empty(noViolations);

        var locked = Compose(
            null,
            "locked:\n  - prHygiene.description.template.minSectionLength\nprHygiene:\n  description:\n    mode: warning\n    template: { enabled: true, minSectionLength: 20 }\n",
            "prHygiene:\n  description:\n    template: { minSectionLength: 3, placeholders: [TBD] }\n",
            out var violations);
        var lockedRule = PolicyLoader.LoadPrHygiene(locked).Description;
        Assert.Equal(20, lockedRule.Template.MinSectionLength);
        Assert.Equal(new[] { "TBD" }, lockedRule.Template.Placeholders.ToArray());
        Assert.Equal(new[] { "prHygiene.description.template.minSectionLength" }, violations.ToArray());
    }

    [Fact]
    public void Lock_OnAKey_KeepsTheBaseValueWhenTheOrganisationSetsNone()
    {
        var effective = Compose(
            "gate:\n  failThreshold: Major\n  advisoryOnly: false\n",
            "locked:\n  - gate.advisoryOnly\n",
            "gate:\n  advisoryOnly: true\n  failThreshold: Minor\n",
            out var violations);

        var gate = PolicyLoader.LoadGate(effective);
        Assert.False(gate.AdvisoryOnly);
        Assert.Equal(Severity.Minor, gate.FailThreshold);
        Assert.Equal(new[] { "gate.advisoryOnly" }, violations.ToArray());
    }

    [Fact]
    public void Lock_OnASection_IgnoresEveryKeyOfThatSectionInTheRepository()
    {
        var effective = Compose(
            "secretScan:\n  enabled: true\n  severity: Blocker\n",
            "locked:\n  - secretScan\nsecretScan:\n  severity: Major\n",
            "secretScan:\n  enabled: false\n  severity: Info\n  patterns:\n    - id: repo\n      regex: \"X\"\n",
            out var violations);

        var scan = PolicyLoader.LoadSecretScan(effective);
        Assert.True(scan.Enabled);
        Assert.Equal(Severity.Major, scan.Severity);
        Assert.Empty(scan.Patterns);
        Assert.Equal(new[] { "secretScan" }, violations.ToArray());
    }

    [Fact]
    public void Lock_OnAListSection_IgnoresTheRepositoryList()
    {
        var effective = Compose(
            null,
            "locked:\n  - suppressions\nsuppressions:\n  - rule: Org-Rule\n    reason: organisation\n",
            "suppressions:\n  - rule: Repo-Rule\n    reason: repository\n",
            out var violations);

        Assert.Equal(new[] { "Org-Rule" }, PolicyLoader.LoadSuppressions(effective).Select(s => s.Rule).ToArray());
        Assert.Equal(new[] { "suppressions" }, violations.ToArray());
    }

    [Fact]
    public void Lock_NamesMatchWithoutRegardToCase()
    {
        var effective = Compose(
            null,
            "locked:\n  - plugins.SarifIngest.enabled\nplugins:\n  SarifIngest:\n    enabled: true\n",
            "plugins:\n  sarifingest:\n    enabled: false\n",
            out var violations);

        var plugins = PolicyLoader.LoadPluginConfig(effective);
        Assert.True(plugins["SarifIngest"]);
        Assert.Equal(new[] { "plugins.SarifIngest.enabled" }, violations.ToArray());
    }

    [Fact]
    public void Lock_RemovesAValueOfTheWrongShapeThatWouldReplaceTheLockedMap()
    {
        var effective = Compose(
            null,
            "locked:\n  - ai.allowedProviders\nai:\n  allowedProviders: [azure-openai]\n",
            "ai: not-a-map\n",
            out var violations);

        Assert.Equal(new[] { "azure-openai" }, PolicyLoader.LoadAIConfig(effective).AllowedProviders.ToArray());
        Assert.Equal(new[] { "ai.allowedProviders" }, violations.ToArray());
    }

    [Fact]
    public void Lock_NotSetByTheRepository_IsNotAViolation()
    {
        var effective = Compose(
            null,
            "locked:\n  - ai.allowedProviders\n  - secretScan\nai:\n  allowedProviders: [azure-openai]\n",
            "gate:\n  advisoryOnly: false\nai:\n  model: gpt-repo\n",
            out var violations);

        Assert.Empty(violations);
        Assert.Equal("gpt-repo", PolicyLoader.LoadAIConfig(effective).Model);
    }

    [Fact]
    public void Lock_ASectionAndOneOfItsKeys_ReportsOnlyTheSection()
    {
        Compose(
            null,
            "locked:\n  - ai\n  - ai.allowedProviders\n",
            "ai:\n  allowedProviders: [openai]\n  model: x\n",
            out var violations);

        Assert.Equal(new[] { "ai" }, violations.ToArray());
    }

    [Fact]
    public void Lock_RepositoryCannotWriteTheLayerSettings()
    {
        // locked and lockViolation belong to the organisation file; in a repository policy they are unknown sections and have no effect.
        var effective = Compose(
            null,
            "locked:\n  - ai.allowedProviders\nai:\n  allowedProviders: [azure-openai]\n",
            "locked: []\nlockViolation: warn\nai:\n  allowedProviders: [openai]\n",
            out var violations);

        Assert.Equal(new[] { "azure-openai" }, PolicyLoader.LoadAIConfig(effective).AllowedProviders.ToArray());
        Assert.Equal(new[] { "ai.allowedProviders" }, violations.ToArray());
        var warnings = PolicyValidator.Validate(effective);
        Assert.Contains(warnings, w => w.Contains("unknown section 'locked'"));
        Assert.Contains(warnings, w => w.Contains("unknown section 'lockViolation'"));
    }

    [Fact]
    public void Lock_LayerSettingsAreNotPartOfTheEffectivePolicy()
    {
        var effective = Compose(null, "lockViolation: block\nlocked:\n  - gate\ngate:\n  failThreshold: Major\n", null, out _);

        Assert.Empty(PolicyValidator.Validate(effective));
        Assert.DoesNotContain("lockViolation", File.ReadAllText(effective));
    }

    // --- Loading and refusing the organisation file ---

    [Fact]
    public void Load_ReadsLocksModeAndHash()
    {
        var path = Write("org.yml", "lockViolation: Block\nlocked:\n  - ai.allowedProviders\n  - ' gate.advisoryOnly '\n  - ai.allowedProviders\ngate:\n  failThreshold: Major\n");

        var refusal = OrgPolicyLayer.Load(_checkout, path, out var document);

        Assert.Null(refusal);
        Assert.Equal(OrgLockViolationMode.Block, document!.Mode);
        Assert.Equal(new[] { "ai.allowedProviders", "gate.advisoryOnly" }, document.Locked.ToArray());
        Assert.False(document.Policy.ContainsKey("locked"));
        Assert.False(document.Policy.ContainsKey("lockViolation"));
        Assert.True(document.Policy.ContainsKey("gate"));
        Assert.Matches("^[0-9a-f]{64}$", document.Sha256);
    }

    [Fact]
    public void Load_ModeDefaultsToWarn()
    {
        Assert.Equal(OrgLockViolationMode.Warn, LoadOrg("gate:\n  failThreshold: Major\n").Mode);
        Assert.Equal(OrgLockViolationMode.Warn, LoadOrg("lockViolation: ' WARN '\n").Mode);
        Assert.Empty(LoadOrg("gate:\n  failThreshold: Major\n").Locked);
    }

    [Theory]
    [InlineData("lockViolation: strict\n", "'lockViolation' is not warn or block")]
    [InlineData("lockViolation: true\n", "'lockViolation' is not warn or block")]
    [InlineData("lockViolation:\n  - block\n", "'lockViolation' is not warn or block")]
    [InlineData("locked: ai.allowedProviders\n", "'locked' is not a list")]
    [InlineData("locked:\n  - ai.\n", "not a dotted policy key")]
    [InlineData("locked:\n  - .ai\n", "not a dotted policy key")]
    [InlineData("locked:\n  - ai..x\n", "not a dotted policy key")]
    [InlineData("locked:\n  - ''\n", "not a dotted policy key")]
    [InlineData("locked:\n  - a: b\n", "not a dotted policy key")]
    [InlineData("locked:\n  - [a]\n", "not a dotted policy key")]
    [InlineData("- gate\n- ai\n", "not a valid YAML map")]
    [InlineData("just text\n", "not a valid YAML map")]
    [InlineData("gate: [unclosed\n", "not a valid YAML map")]
    [InlineData("", "empty")]
    [InlineData("# only a comment\n", "empty")]
    public void Load_MalformedFile_IsRefused(string yaml, string expected)
    {
        var path = Write($"bad-{Guid.NewGuid():N}.yml", yaml);

        var refusal = OrgPolicyLayer.Load(_checkout, path, out var document);

        Assert.NotNull(refusal);
        Assert.Contains(expected, refusal);
        Assert.Null(document);
    }

    [Fact]
    public void Load_FileInsideTheCheckout_IsRefused()
    {
        var inside = Path.Combine(_checkout, ".github", "eip", "org-policy.yml");
        Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
        File.WriteAllText(inside, "gate:\n  failThreshold: Major\n");

        var refusal = OrgPolicyLayer.Load(_checkout, inside, out var document);

        Assert.Contains("inside the pull request checkout", refusal);
        Assert.Null(document);
    }

    [Fact]
    public void Load_FileInsideTheCheckoutReachedThroughDotDot_IsRefused()
    {
        var inside = Path.Combine(_checkout, "org-policy.yml");
        File.WriteAllText(inside, "gate:\n  failThreshold: Major\n");
        var sneaky = Path.Combine(_outside, "..", Path.GetFileName(_checkout), "org-policy.yml");

        Assert.Contains("inside the pull request checkout", OrgPolicyLayer.Load(_checkout, sneaky, out _));
    }

    [Fact]
    public void Load_SiblingDirectoryWithTheCheckoutNameAsPrefix_IsNotInsideTheCheckout()
    {
        var sibling = _checkout + "-sibling";
        Directory.CreateDirectory(sibling);
        try
        {
            var path = Path.Combine(sibling, "org.yml");
            File.WriteAllText(path, "gate:\n  failThreshold: Major\n");

            Assert.Null(OrgPolicyLayer.Load(_checkout, path, out var document));
            Assert.NotNull(document);
        }
        finally
        {
            Directory.Delete(sibling, true);
        }
    }

    [Fact]
    public void Load_MissingFile_IsRefused() =>
        Assert.Contains("not found", OrgPolicyLayer.Load(_checkout, Path.Combine(_outside, "absent.yml"), out _));

    [Fact]
    public void Load_DirectoryInPlaceOfAFile_IsRefused() =>
        Assert.Contains("not found", OrgPolicyLayer.Load(_checkout, _outside, out _));

    [Fact]
    public void Load_FileOverTheLimit_IsRefused()
    {
        var path = Write("large.yml", "# " + new string('a', (int)RepositoryPolicyGuard.MaxBytes) + "\ngate:\n  failThreshold: Major\n");

        var refusal = OrgPolicyLayer.Load(_checkout, path, out _);

        Assert.Contains("larger than 256 KB", refusal);
    }

    [SymlinkFact]
    public void Load_SymbolicLink_IsRefused()
    {
        var target = Write("target.yml", "gate:\n  failThreshold: Major\n");
        var link = Path.Combine(_outside, "link.yml");
        File.CreateSymbolicLink(link, target);

        Assert.Contains("symbolic link", OrgPolicyLayer.Load(_checkout, link, out _));
    }

    [SymlinkFact]
    public void Load_ADirectoryLinkIntoTheCheckout_IsRefused()
    {
        Directory.CreateDirectory(Path.Combine(_checkout, "org"));
        File.WriteAllText(Path.Combine(_checkout, "org", "policy.yml"), "gate:\n  failThreshold: Blocker\n");
        var linkDir = Path.Combine(_outside, "org");
        Directory.CreateSymbolicLink(linkDir, Path.Combine(_checkout, "org"));

        Assert.Contains("inside the pull request checkout", OrgPolicyLayer.Load(_checkout, Path.Combine(linkDir, "policy.yml"), out var document));
        Assert.Null(document);
    }

    // --- Messages, findings and run decisions ---

    [Fact]
    public void GetLockWarnings_KnownKeysOfEverySectionShape_HaveNone()
    {
        var keys = new[]
        {
            "gate", "gate.newFindingsOnly", "ai.maxCostPerRun", "ai.allowedModels", "ai.allowedHosts", "ai.systemPromptOverrides.review",
            "plugins", "plugins.SecretScan", "plugins.SecretScan.enabled", "prRisk.dimensions.analyzers.BlastRadius.enabled",
            "prRisk.weights.filesTouched", "suppressions", "ingest", "inlineSuppressions.enabled", "crossRepo.enabled"
        };

        Assert.Empty(OrgPolicyLayer.GetLockWarnings(keys));
    }

    [Fact]
    public void GetLockWarnings_UnknownKeys_WarnAndSayTheLockStillApplies()
    {
        var warnings = OrgPolicyLayer.GetLockWarnings(new[] { "ai.allowedProvider", "nonsense", "gate.advisoryOnly.x", "secretScan.patterns.id" });

        Assert.Equal(4, warnings.Count);
        Assert.All(warnings, w => Assert.Contains("the lock still applies", w));
        Assert.Contains("'ai.allowedProvider'", warnings[0]);
    }

    [Fact]
    public void ViolationFindings_AreMajorAndAlwaysGate()
    {
        var finding = Assert.Single(OrgPolicyLayer.ViolationFindings(new[] { "ai.allowedProviders" }));

        Assert.Equal(OrgPolicyLayer.LockViolationRule, finding.Rule);
        Assert.Equal("EIP-Policy-Lock", finding.Rule);
        Assert.Equal(Severity.Major, finding.Severity);
        Assert.True(finding.AlwaysGates);
        Assert.False(finding.Advisory);
        Assert.Contains("'ai.allowedProviders'", finding.Message);
        Assert.True(GateLogic.IsGating(finding));
    }

    [Fact]
    public void ViolationMessage_CleansTheKey()
    {
        var message = OrgPolicyLayer.ViolationMessage("ai\n.allowed‮Providers");

        Assert.DoesNotContain('\n', message);
        Assert.DoesNotContain('‮', message);
    }

    [Theory]
    [InlineData(OrgLockViolationMode.Block, 1, false, false, true)]
    [InlineData(OrgLockViolationMode.Block, 3, false, false, true)]
    [InlineData(OrgLockViolationMode.Block, 0, false, false, false)]
    [InlineData(OrgLockViolationMode.Block, 1, true, false, false)]    // advisory run
    [InlineData(OrgLockViolationMode.Block, 1, false, true, false)]    // policy gate is advisory
    [InlineData(OrgLockViolationMode.Warn, 1, false, false, false)]
    [InlineData(OrgLockViolationMode.Warn, 0, false, false, false)]
    public void BlocksRun_OnlyForBlockModeViolationsInAGatingRun(OrgLockViolationMode mode, int count, bool advisoryRun, bool gateAdvisoryOnly, bool expected) =>
        Assert.Equal(expected, OrgPolicyLayer.BlocksRun(mode, count, advisoryRun, gateAdvisoryOnly));

    [Fact]
    public void RefusalNote_SaysWhatTheRunDoes()
    {
        var advisory = OrgPolicyLayer.RefusalNote("the file was not found", advisoryOnly: true);
        var gating = OrgPolicyLayer.RefusalNote("the file was not found", advisoryOnly: false);

        Assert.Contains("continues without the organisation layer", advisory);
        Assert.Contains("the run fails", gating);
        Assert.False(OrgPolicyLayer.RefusalFailsRun(null, advisoryOnly: false));
        Assert.False(OrgPolicyLayer.RefusalFailsRun(advisory, advisoryOnly: true));
        Assert.True(OrgPolicyLayer.RefusalFailsRun(gating, advisoryOnly: false));
    }

    [Fact]
    public void CleanSource_RemovesControlCharactersAndCapsTheLength()
    {
        Assert.Null(OrgPolicyLayer.CleanSource(null));
        Assert.Null(OrgPolicyLayer.CleanSource("  "));
        Assert.Equal("acme-co/eip-policy@abc:eip/org-policy.yml", OrgPolicyLayer.CleanSource(" acme-co/eip-policy@abc:eip/org-policy.yml "));
        Assert.Equal("a?b", OrgPolicyLayer.CleanSource("a\nb"));
        Assert.Equal(200, OrgPolicyLayer.CleanSource(new string('x', 500))!.Length);
    }

    // --- Run summary ---

    [Fact]
    public void RunSummary_RecordsTheOrganisationLayer_AndIsNullWithoutOne()
    {
        var without = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true);
        Assert.Null(without.Organisation);

        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: false, organisation: new OrgPolicySummary
        {
            Applied = true,
            Source = "acme-co/eip-policy@0123456789abcdef0123456789abcdef01234567:eip/org-policy.yml",
            Sha256 = new string('a', 64),
            LockViolation = "block",
            Locked = new[] { "ai.allowedProviders", "secretScan" },
            LockViolations = new[] { "secretScan" }
        });

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(summary));
        var org = json.RootElement.GetProperty("Organisation");
        Assert.True(org.GetProperty("Applied").GetBoolean());
        Assert.Equal("block", org.GetProperty("LockViolation").GetString());
        Assert.Equal(2, org.GetProperty("Locked").GetArrayLength());
        Assert.Equal("secretScan", org.GetProperty("LockViolations")[0].GetString());
        Assert.Equal("1.12", json.RootElement.GetProperty("SchemaVersion").GetString());
    }

    // --- Lock presets ---

    private static readonly string[] SecurityKeys =
    {
        "secretScan", "plugins.SecretScan", "gate.advisoryOnly", "gate.failThreshold", "gate.newFindingsOnly",
        "inlineSuppressions", "suppressions", "ai.allowedProviders", "ai.allowedModels", "ai.allowedHosts", "ai.maxCostPerRun",
        "ai.autofix.enabled", "ai.autofix.ciFiles", "paths.exclude"
    };

    [Fact]
    public void Preset_Security_LocksTheDocumentedKeys()
    {
        var org = LoadOrg("lockPresets: [security]\n");

        Assert.Equal(new[] { "security" }, org.Presets.ToArray());
        Assert.Equal(SecurityKeys, org.Locked.ToArray());
        Assert.False(org.Policy.ContainsKey("lockPresets"));
        Assert.Empty(OrgPolicyLayer.GetLockWarnings(org.Locked));
    }

    [Fact]
    public void Preset_NamesAreCaseInsensitive_AndMergeWithExplicitLocksWithoutDuplicates()
    {
        var org = LoadOrg("locked:\n  - gate.advisoryOnly\n  - crossRepo\nlockPresets:\n  - ' Security '\n  - security\n");

        Assert.Equal(new[] { "security" }, org.Presets.ToArray());
        Assert.Equal("gate.advisoryOnly", org.Locked[0]);
        Assert.Equal("crossRepo", org.Locked[1]);
        Assert.Equal(SecurityKeys.Length + 1, org.Locked.Count);
        Assert.Single(org.Locked, k => k == "gate.advisoryOnly");
    }

    [Theory]
    [InlineData("lockPresets: [strict]\n")]
    [InlineData("lockPresets: security\n")]
    [InlineData("lockPresets:\n  - a: b\n")]
    [InlineData("lockPresets: ['']\n")]
    public void Preset_Unknown_IsRefused(string yaml)
    {
        var path = Write($"preset-{Guid.NewGuid():N}.yml", yaml);

        var refusal = OrgPolicyLayer.Load(_checkout, path, out var document);

        Assert.Contains("lockPresets", refusal);
        Assert.Null(document);
    }

    [Fact]
    public void Preset_Security_ClosesTheBypassRoutes()
    {
        var effective = Compose(
            "gate:\n  failThreshold: Blocker\n  advisoryOnly: true\n",
            """
            lockPresets: [security]
            lockViolation: block
            gate:
              failThreshold: Major
              advisoryOnly: false
            inlineSuppressions:
              enabled: false
            ai:
              allowedProviders: [azure-openai]
            """,
            """
            plugins:
              SecretScan:
                enabled: false
                advisoryOnly: true
            gate:
              advisoryOnly: true
              failThreshold: Blocker
              newFindingsOnly: true
            inlineSuppressions:
              enabled: true
            suppressions:
              - rule: SecretScan
                reason: hide
            secretScan:
              enabled: false
            ai:
              allowedProviders: [openai]
              allowedModels: ['*']
              allowedHosts: [example.test]
              maxCostPerRun: 100
              model: gpt-repo
            paths:
              exclude: ["**"]
            """,
            out var violations);

        Assert.Equal(
            new[] { "secretScan", "plugins.SecretScan", "gate.advisoryOnly", "gate.failThreshold", "gate.newFindingsOnly", "inlineSuppressions", "suppressions", "ai.allowedProviders", "ai.allowedModels", "ai.allowedHosts", "ai.maxCostPerRun", "paths.exclude" },
            violations.ToArray());
        // A repository list of "**" would hide every finding of the other checks; the preset keeps the default list.
        Assert.Equal(PathExclusion.DefaultExclude.ToArray(), PolicyLoader.LoadPaths(effective).Exclude.ToArray());
        var gate = PolicyLoader.LoadGate(effective);
        Assert.False(gate.AdvisoryOnly);
        Assert.Equal(Severity.Major, gate.FailThreshold);
        Assert.False(gate.NewFindingsOnly);
        Assert.False(PolicyLoader.LoadInlineSuppressionsEnabled(effective));
        Assert.Empty(PolicyLoader.LoadSuppressions(effective));
        Assert.True(PolicyLoader.LoadSecretScan(effective).Enabled);
        Assert.DoesNotContain("SecretScan", PolicyLoader.LoadAdvisoryOnlyPluginNames(effective));
        Assert.False(PolicyLoader.LoadPluginConfig(effective).TryGetValue("SecretScan", out var enabled) && !enabled);
        var ai = PolicyLoader.LoadAIConfig(effective);
        Assert.Equal(new[] { "azure-openai" }, ai.AllowedProviders.ToArray());
        Assert.Empty(ai.AllowedModels);
        Assert.Empty(ai.AllowedHosts);
        Assert.Null(ai.MaxCostPerRun);
        Assert.Equal("gpt-repo", ai.Model);
    }

    [Fact]
    public void Preset_Security_KeepsTheAiFixCommandOff_AndTheBuiltInCiFileList()
    {
        var effective = Compose(
            "ai:\n  autofix:\n    enabled: false\n",
            "lockPresets: [security]\n",
            "ai:\n  enabled: true\n  autofix:\n    enabled: true\n    ciFiles: []\n    maxFiles: 2\n",
            out var violations);

        Assert.Equal(new[] { "ai.autofix.enabled", "ai.autofix.ciFiles" }, violations.ToArray());
        var autofix = PolicyLoader.LoadAutofix(effective);
        Assert.False(autofix.Enabled);
        Assert.Null(autofix.CiFiles);
        Assert.Equal(2, autofix.MaxFiles);

        // The organisation policy can still turn the command on for every repository.
        var orgOn = Compose(null, "lockPresets: [security]\nai:\n  autofix:\n    enabled: true\n", "ai:\n  enabled: true\n", out _);
        Assert.True(PolicyLoader.LoadAutofix(orgOn).Enabled);
    }

    [Fact]
    public void Preset_Security_DoesNotLockTheAnnotationBudget()
    {
        // report.annotations.minSeverity changes only what Code Scanning shows; the gate, findings.json, report.md and the comment keep every finding.
        Assert.DoesNotContain(OrgPolicyLayer.Presets["security"], key => key == "report" || key.StartsWith("report.", StringComparison.Ordinal));

        var effective = Compose(null, "lockPresets: [security]\n", "report:\n  annotations:\n    minSeverity: Info\n", out var violations);

        Assert.Empty(violations);
        Assert.Equal(Severity.Info, PolicyLoader.LoadReportAnnotations(effective).MinSeverity);
    }

    [Fact]
    public void AnOrganisation_CanLockTheAnnotationBudget_ByItsKey()
    {
        var org = LoadOrg("locked: [report.annotations.minSeverity]\nreport:\n  annotations:\n    minSeverity: Major\n");
        Assert.Empty(OrgPolicyLayer.GetLockWarnings(org.Locked));

        var effective = Compose(
            null,
            "locked: [report.annotations.minSeverity]\nreport:\n  annotations:\n    minSeverity: Major\n",
            "report:\n  annotations:\n    minSeverity: Info\n",
            out var violations);

        Assert.Equal(new[] { "report.annotations.minSeverity" }, violations.ToArray());
        Assert.Equal(Severity.Major, PolicyLoader.LoadReportAnnotations(effective).MinSeverity);
    }

    [Fact]
    public void Preset_Security_LocksALowerCasePluginKey()
    {
        var effective = Compose(
            null,
            "lockPresets: [security]\nplugins:\n  SecretScan:\n    enabled: true\n",
            "plugins:\n  secretscan:\n    enabled: false\n",
            out var violations);

        Assert.Equal(new[] { "plugins.SecretScan" }, violations.ToArray());
        Assert.DoesNotContain("secretscan", File.ReadAllText(effective));
        Assert.False(PolicyLoader.LoadPluginConfig(effective).TryGetValue("SecretScan", out var enabled) && !enabled);
    }

    [Fact]
    public void Preset_Security_ANullPluginsSectionInTheRepositoryDoesNotRemoveTheOrganisationPlugins()
    {
        var effective = Compose(
            null,
            "lockPresets: [security]\nplugins:\n  SecretScan:\n    enabled: true\n",
            "plugins: null\n",
            out var violations);

        Assert.Empty(violations);
        Assert.Contains("SecretScan", File.ReadAllText(effective));
        Assert.False(PolicyLoader.LoadPluginConfig(effective).TryGetValue("SecretScan", out var enabled) && !enabled);
    }

    // --- Alias expansion ---

    /// <summary>A document of <paramref name="levels"/> anchored lists, each holding nine aliases of the one before: about 9^levels nodes once expanded.</summary>
    private static string AliasBomb(int levels)
    {
        var text = new System.Text.StringBuilder("l0: &l0 [x, x, x, x, x, x, x, x, x]\n");
        for (var i = 1; i <= levels; i++)
            text.Append($"l{i}: &l{i} [{string.Join(", ", Enumerable.Repeat($"*l{i - 1}", 9))}]\n");
        return text.ToString();
    }

    private static string DeepNesting(int levels) => "x: " + new string('[', levels) + new string(']', levels) + "\n";

    [Fact]
    public void Load_AliasBomb_IsRefusedWithoutExpandingIt()
    {
        var path = Write("bomb-org.yml", AliasBomb(12));
        Assert.True(new FileInfo(path).Length < RepositoryPolicyGuard.MaxBytes);

        var refusal = OrgPolicyLayer.Load(_checkout, path, out var document);

        Assert.Contains("more than 50000 nodes", refusal);
        Assert.Null(document);
    }

    [Fact]
    public void Load_TooDeepNesting_IsRefused()
    {
        Assert.Contains("deeper than 64 levels", OrgPolicyLayer.Load(_checkout, Write("deep-org.yml", DeepNesting(70)), out _));
        Assert.Null(OrgPolicyLayer.Load(_checkout, Write("ok-org.yml", DeepNesting(30)), out var document));
        Assert.NotNull(document);
    }

    [Fact]
    public void Load_AliasesThatStayWithinTheBudget_AreExpanded()
    {
        var path = Write("small-alias-org.yml", "base: &b [a, b]\nsuppressions:\n  - rule: R1\n    reason: shared\n  - rule: R2\n    reason: shared\nother: *b\n");

        Assert.Null(OrgPolicyLayer.Load(_checkout, path, out var document));
        Assert.Equal(2, ((List<object>)document!.Policy["other"]).Count);
    }

    [Fact]
    public void Compose_AliasBombInTheRepositoryPolicy_LeavesTheLayerOut()
    {
        var effective = Compose(
            "gate:\n  failThreshold: Major\n",
            "gate:\n  advisoryOnly: false\n",
            AliasBomb(12) + "gate:\n  advisoryOnly: true\n",
            out var violations,
            out var refusal);

        Assert.Contains("repository policy", refusal);
        Assert.Contains("more than 50000 nodes", refusal);
        Assert.Empty(violations);
        var gate = PolicyLoader.LoadGate(effective);
        Assert.False(gate.AdvisoryOnly);                      // the repository value did not apply
        Assert.Equal(Severity.Major, gate.FailThreshold);
        Assert.Contains("a gating run does not continue", OrgPolicyLayer.LayerRefusalNote(refusal!, advisoryOnly: false));
        Assert.Contains("the run continues without that layer", OrgPolicyLayer.LayerRefusalNote(refusal!, advisoryOnly: true));
    }

    [Fact]
    public void Compose_AliasBombInTheBasePolicy_LeavesThatLayerOut()
    {
        var effective = Compose(AliasBomb(12), "gate:\n  advisoryOnly: false\n", null, out _, out var refusal);

        Assert.Contains("base policy", refusal);
        Assert.False(PolicyLoader.LoadGate(effective).AdvisoryOnly);
    }

    [Fact]
    public void Compose_SyntacticallyInvalidRepositoryPolicy_LeavesTheLayerOut()
    {
        var effective = Compose(
            "gate:\n  failThreshold: Major\n",
            "gate:\n  advisoryOnly: false\n",
            "gate: [unclosed\n",
            out var violations,
            out var refusal);

        Assert.Contains("repository policy", refusal);
        Assert.Contains("not a valid YAML map", refusal);
        Assert.Empty(violations);
        var gate = PolicyLoader.LoadGate(effective);
        Assert.False(gate.AdvisoryOnly);
        Assert.Equal(Severity.Major, gate.FailThreshold);
        Assert.Contains("a gating run does not continue", OrgPolicyLayer.LayerRefusalNote(refusal!, advisoryOnly: false));
        Assert.Contains("the run continues without that layer", OrgPolicyLayer.LayerRefusalNote(refusal!, advisoryOnly: true));
    }

    [Fact]
    public void Compose_SyntacticallyInvalidBasePolicy_LeavesThatLayerOut()
    {
        var effective = Compose("gate: [unclosed\n", "gate:\n  advisoryOnly: false\n", null, out _, out var refusal);

        Assert.Contains("base policy", refusal);
        Assert.Contains("not a valid YAML map", refusal);
        Assert.False(PolicyLoader.LoadGate(effective).AdvisoryOnly);
    }

    [Fact]
    public void Compose_SelfReferencingAlias_LeavesTheLayerOut()
    {
        var effective = Compose(null, "gate:\n  advisoryOnly: false\n", "a: &a [*a]\ngate:\n  advisoryOnly: true\n", out _, out var refusal);

        Assert.Contains("repository policy", refusal);
        Assert.Contains("refer to themselves", refusal);
        Assert.False(PolicyLoader.LoadGate(effective).AdvisoryOnly);
    }

    [Fact]
    public void Compose_NormalPolicies_ReportNoRefusal()
    {
        Compose("gate:\n  failThreshold: Major\n", "gate:\n  advisoryOnly: false\n", "prRisk:\n  enabled: true\n", out _, out var refusal);

        Assert.Null(refusal);
    }
}
