using System.Globalization;
using System.Text;
using ReviewHost.Core;

namespace ReviewHost;

/// <summary>
/// <c>ReviewHost --explain-policy</c>: composes the policy layers with <see cref="PolicyComposer"/>, the code that a review run uses, validates the effective policy with the same
/// checks, and prints it with the layer that set each key, the locked keys, the configuration notes and the AI review settings. It reads files and the <c>EIP_*</c> settings only: no network
/// call, and no environment value other than those settings is printed. Values that look like credentials are hidden (<see cref="PolicySecretMasker"/>).
/// </summary>
public static class PolicyExplainer
{
    private const string TempPrefix = "eip-effective-policy-";

    /// <summary>
    /// Prints the explanation and returns <see cref="PolicyCommands.ExitOk"/>, or <see cref="PolicyCommands.ExitRefused"/> when a policy layer is refused, an explicit file is missing,
    /// or a locked key is set while the organisation policy says <c>lockViolation: block</c> in a gating run.
    /// </summary>
    public static int Run(PolicyCommandArguments arguments, TextWriter output, TextWriter error, string currentDirectory, Func<string, string?> getVariable)
    {
        var cwd = Path.GetFullPath(currentDirectory);
        var repoRoot = NonBlank(getVariable("GITHUB_WORKSPACE")) ?? cwd;

        string policySetting;
        if (arguments.PolicyPath != null)
        {
            policySetting = Path.GetFullPath(arguments.PolicyPath, cwd);
            if (!File.Exists(policySetting))
            {
                error.WriteLine($"ReviewHost: the policy file was not found: {TextNormaliser.StripUnsafeCharacters(arguments.PolicyPath)}");
                return PolicyCommands.ExitRefused;
            }
        }
        else
        {
            policySetting = NonBlank(getVariable("EIP_POLICY_PATH")) ?? PolicyStarter.DefaultOutput;
        }

        var orgSetting = arguments.OrgPolicyPath != null ? Path.GetFullPath(arguments.OrgPolicyPath, cwd) : getVariable("EIP_ORG_POLICY_PATH");

        // The base policy of a run is EIP_BASE_POLICY_PATH, else policy/policy.yml two directories above the working directory.
        var baseSetting = NonBlank(getVariable("EIP_BASE_POLICY_PATH"));

        var policySource = NonBlank(getVariable("EIP_POLICY_SOURCE"));
        var advisoryRun = RepositoryPolicyGuard.ParseAdvisoryOnly(getVariable("EIP_ADVISORY_ONLY"));
        PolicyComposition? composition = null;
        try
        {
            composition = PolicyComposer.Compose(new PolicyCompositionRequest
            {
                RepoRoot = repoRoot,
                PolicyPath = policySetting,
                PolicySource = policySource,
                AdvisoryRun = advisoryRun,
                BasePolicyPath = baseSetting,
                OverlaySetting = getVariable("EIP_POLICY_OVERLAY"),
                OrgPolicyPath = orgSetting,
                OrgPolicySource = getVariable("EIP_ORG_POLICY_SOURCE"),
                Log = _ => { } // the merge progress lines belong to a review run; the explanation does not print them
            });
            output.Write(Describe(composition, policySource, advisoryRun, out var exitCode));
            return exitCode;
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or InvalidCastException or PolicyYamlTooComplexException)
        {
            error.WriteLine("ReviewHost: a policy file could not be read as a YAML map; fix the file and run the command again");
            return PolicyCommands.ExitRefused;
        }
        finally
        {
            if (composition != null)
                DeleteMergedFile(composition);
        }
    }

    private static string Describe(PolicyComposition composition, string? policySource, bool advisoryRun, out int exitCode)
    {
        var effectivePath = composition.EffectivePolicyPath;
        string? unread = null;
        var effective = OrgPolicyLayer.ReadLayer(effectivePath, "effective", ref unread);
        var layers = new PolicyLayers(
            OrgPolicyLayer.ReadLayer(composition.BasePolicyPath, "base", ref unread),
            composition.OrgPolicy?.Policy,
            OrgPolicyLayer.ReadLayer(composition.FullRepoPolicyPath, "repository", ref unread),
            composition.OrgPolicy != null ? OrgPolicyLayer.EffectiveLocks(composition.OrgPolicy.Locked) : Array.Empty<string>());

        var gate = PolicyLoader.LoadGate(effectivePath);
        var orgBlocksRun = composition.OrgPolicy != null
            && OrgPolicyLayer.BlocksRun(composition.OrgPolicy.Mode, composition.OrgLockViolations.Count, advisoryRun, gate.AdvisoryOnly);
        var refused = composition.RepositoryPolicyNote != null || composition.OrgPolicyNote != null;
        exitCode = refused || orgBlocksRun ? PolicyCommands.ExitRefused : PolicyCommands.ExitOk;

        var sb = new StringBuilder();
        sb.Append("EIP policy explanation (EIP Review Host ").Append(EipVersion.Informational).Append(")\n\n");

        // Layers.
        sb.Append("Layers, lowest first\n");
        sb.Append("  base         ").Append(LayerLine(composition.BasePolicyPath, File.Exists(composition.BasePolicyPath) ? "read" : "not found; set EIP_BASE_POLICY_PATH to review-host/policy/policy.yml of an EIP checkout")).Append('\n');
        sb.Append("  organisation ").Append(OrganisationLine(composition)).Append('\n');
        var repoStatus = composition.RepositoryPolicyNote != null ? "refused" : File.Exists(composition.FullRepoPolicyPath) ? "read" : "not found";
        sb.Append("  repository   ").Append(LayerLine(composition.FullRepoPolicyPath, repoStatus)).Append('\n');
        sb.Append("  merge        ").Append(MergeRule(composition)).Append('\n');
        sb.Append("  policy source ").Append(SourceName(policySource)).Append("; the workflow run is ").Append(advisoryRun ? "advisory" : "gating").Append("\n\n");

        // Effective policy with the layer of each key.
        sb.Append("Effective policy (the comment after a value names the layer that set it; \"(locked)\" marks a key that the organisation policy locks)\n");
        sb.Append(effective.Count == 0 ? "  (empty: no layer sets a key, so the built-in defaults of each check apply)\n" : PolicyYamlText.Render(effective, layers));
        sb.Append('\n');

        // Locks.
        sb.Append("Locks\n");
        if (composition.OrgPolicy == null)
        {
            sb.Append("  none: no organisation policy is applied\n");
        }
        else
        {
            var org = composition.OrgPolicy;
            sb.Append("  presets: ").Append(org.Presets.Count == 0 ? "none" : string.Join(", ", org.Presets)).Append('\n');
            sb.Append("  lockViolation: ").Append(org.Mode == OrgLockViolationMode.Block ? "block" : "warn").Append('\n');
            sb.Append("  locked keys: ").Append(org.Locked.Count == 0 ? "none" : string.Join(", ", org.Locked.Select(key => PolicySecretMasker.Clean("", key)))).Append('\n');
            sb.Append("  repository values ignored because the key is locked: ")
                .Append(composition.OrgLockViolations.Count == 0 ? "none" : string.Join(", ", composition.OrgLockViolations.Select(key => PolicySecretMasker.Clean("", key))))
                .Append('\n');
        }
        sb.Append('\n');

        // Keys no layer sets.
        var unset = PolicyOrigins.UnsetKeys(effective);
        sb.Append("Keys that no layer sets (the built-in default of the check applies)\n");
        sb.Append(unset.Count == 0 ? "  none\n" : "  " + string.Join(", ", unset) + "\n");
        sb.Append('\n');

        // Gate.
        sb.Append("Gate\n");
        sb.Append("  failThreshold: ").Append(gate.FailThreshold).Append("; advisoryOnly: ").Append(Bool(gate.AdvisoryOnly))
            .Append("; newFindingsOnly: ").Append(Bool(gate.NewFindingsOnly))
            .Append("; pluginTimeoutSeconds: ").Append(gate.PluginTimeoutSeconds.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("  inline eip-ignore markers: ").Append(PolicyLoader.LoadInlineSuppressionsEnabled(effectivePath) ? "honoured" : "ignored").Append('\n');
        sb.Append(gate.AdvisoryOnly
            ? "  The policy is advisory: no finding fails the job.\n"
            : $"  The policy gates: the job fails when the worst active finding is {gate.FailThreshold} or above (the workflow input advisory-only must be false too).\n");
        var errorModeRules = PolicyLoader.LoadPrHygiene(effectivePath).ErrorModeRuleKeys;
        if (!gate.AdvisoryOnly && errorModeRules.Count > 0)
            sb.Append("  Pull request rules in error mode also fail the job at any severity, whatever failThreshold is: ").Append(string.Join(", ", errorModeRules)).Append('\n');
        sb.Append('\n');

        // Test expectation.
        AppendTestExpectation(sb, PolicyLoader.LoadTestExpectation(effectivePath));
        sb.Append('\n');

        // AI review.
        AppendAi(sb, PolicyLoader.LoadAIConfig(effectivePath));
        sb.Append('\n');

        // Notes: what a run reports as Info EIP-Config findings.
        var notes = new List<string>(composition.Warnings);
        notes.AddRange(PolicyDiagnostics.StructureWarnings(effectivePath));
        if (File.Exists(effectivePath))
        {
            notes.AddRange(PolicyLoader.LoadPaths(effectivePath).Warnings);
            notes.AddRange(PolicyLoader.LoadSecretScan(effectivePath).Warnings);
        }
        notes.AddRange(PolicyDiagnostics.FeatureWarnings(effectivePath));
        if (composition.OrgPolicy != null)
        {
            foreach (var key in composition.OrgLockViolations)
                notes.Add(OrgPolicyLayer.ViolationMessage(key) + (composition.OrgPolicy.Mode == OrgLockViolationMode.Block ? " (lockViolation: block raises a Major finding; a gating run fails)" : ""));
        }

        sb.Append("Notes (a run reports each as an Info EIP-Config finding)\n");
        if (notes.Count == 0)
        {
            sb.Append("  none\n");
        }
        else
        {
            foreach (var note in notes.Distinct(StringComparer.Ordinal))
                sb.Append("  - ").Append(PolicySecretMasker.Hide(note)).Append('\n');
        }
        sb.Append("  Notes from custom rules, scanner ingest and the checks themselves appear in a review run.\n\n");

        if (exitCode == PolicyCommands.ExitRefused)
        {
            sb.Append(refused
                ? "Result: a policy layer is refused (see the notes). A gating run fails on it; an advisory run continues without that layer. Exit code 1.\n"
                : "Result: the repository policy sets a locked key and the organisation policy says lockViolation: block, so a gating run fails. Exit code 1.\n");
        }
        else
        {
            sb.Append("Result: the policy is read without a refusal. Exit code 0.\n");
        }
        return sb.ToString();
    }

    private static void AppendTestExpectation(StringBuilder sb, TestExpectationConfig config)
    {
        sb.Append("Test expectation\n");
        var stacks = config.ResolvedStacks;
        if (!config.Enabled)
        {
            sb.Append("  enabled: false (a change to source files is not checked for a test change)\n");
            sb.Append("  hint: set testExpectation.enabled: true and testExpectation.stacks to one or more of ").Append(TestExpectationStacks.NameList)
                .Append(", for example stacks: [dotnet]; or run ReviewHost --init-policy --stack <name>\n");
            return;
        }

        sb.Append("  enabled: true; stacks: ").Append(stacks.Count == 0 ? "none" : string.Join(", ", stacks.Select(stack => stack.Name))).Append('\n');
        if (stacks.Count == 0 && (config.WatchPathPrefixes.Count == 0 || config.TestPathPrefixes.Count == 0))
            sb.Append("  no check runs: without a stack, both watchPathPrefixes and testPathPrefixes need an entry\n");
    }

    private static void AppendAi(StringBuilder sb, AIConfig ai)
    {
        sb.Append("AI review\n");
        sb.Append("  enabled: ").Append(Bool(ai.Enabled)).Append(ai.Enabled ? "" : " (no AI call is made; the settings below apply when it is turned on)").Append('\n');
        sb.Append("  provider: ").Append(PolicySecretMasker.Clean("", ai.Provider)).Append("; model: ").Append(PolicySecretMasker.Clean("", ai.Model))
            .Append("; response format: ").Append(ai.ResponseFormat)
            .Append("; timeout: ").Append(ai.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)).Append(" s; max tokens: ").Append(ai.MaxTokens.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("  endpoint: ").Append(Endpoint(ai.BaseUrl)).Append(ai.AllowPrivateNetwork ? "; private-network hosts allowed" : "").Append('\n');
        sb.Append("  governance: allowed providers: ").Append(Names(ai.AllowedProviders, "no restriction"))
            .Append("; allowed models: ").Append(Names(ai.AllowedModels, "no restriction"))
            .Append("; allowed hosts: ").Append(Names(ai.AllowedHosts, "no restriction")).Append('\n');
        sb.Append("  cost cap per run: ").Append(ai.MaxCostPerRun.HasValue ? $"{ai.MaxCostPerRun.Value.ToString(CultureInfo.InvariantCulture)} {ai.CostCurrency}" : "none")
            .Append("; rates set: ").Append(Bool(ai.CostPerMillionInputTokens.HasValue && ai.CostPerMillionOutputTokens.HasValue))
            .Append("; minimum confidence: ").Append(ai.MinConfidence.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (ai.Fallback.Count == 0)
        {
            sb.Append("  fallback: none\n");
        }
        else
        {
            for (var i = 0; i < ai.Fallback.Count; i++)
            {
                var entry = ai.Fallback[i];
                sb.Append("  fallback ").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(": ").Append(PolicySecretMasker.Clean("", entry.Provider)).Append(" / ")
                    .Append(PolicySecretMasker.Clean("", entry.Model)).Append("; endpoint: ").Append(Endpoint(entry.BaseUrl)).Append('\n');
            }
        }
        if (ai.GovernanceInvalid.Count == 0)
            sb.Append("  governance keys: readable\n");
        else
            sb.Append("  governance keys that cannot be read: ").Append(string.Join(", ", ai.GovernanceInvalid)).Append(" (governance-invalid: the AI review is skipped for the run; fix the value, an empty list [] restricts nothing)\n");
        sb.Append("  Credentials are read from environment variables when the AI review runs; their values are never printed here.\n");
    }

    /// <summary>The scheme, host and port of a base URL, never its user information, path or query. A value that is not a URL is not echoed.</summary>
    private static string Endpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return "the default of the provider";
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return "set, not a readable URL";
        return PolicySecretMasker.Clean("", $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture))}");
    }

    private static string Names(IReadOnlyList<string> values, string empty) =>
        values.Count == 0 ? empty : string.Join(", ", values.Select(value => PolicySecretMasker.Clean("", value)));

    private static string Bool(bool value) => value ? "true" : "false";

    private static string LayerLine(string path, string status) =>
        string.IsNullOrEmpty(path) ? $"({status})" : $"{TextNormaliser.StripUnsafeCharacters(path)} ({status})";

    private static string OrganisationLine(PolicyComposition composition)
    {
        if (!composition.OrgPolicyConfigured)
            return "not configured";
        var source = composition.OrgPolicySource == null ? "" : $", source {PolicySecretMasker.Clean("", composition.OrgPolicySource)}";
        if (composition.OrgPolicy == null)
            return $"refused{source}";
        return $"read (sha256 {composition.OrgPolicy.Sha256}{source})";
    }

    private static string MergeRule(PolicyComposition composition)
    {
        if (composition.OrgPolicy != null)
            return "key by key: maps merge, a list or a scalar of a higher layer replaces the lower one, and the keys that the organisation policy locks cannot be set by the repository";
        return composition.OverlayEnabled
            ? "per section: a section of the repository policy replaces the whole base section; a section it leaves out comes from the base"
            : "overlay off: the repository policy is read alone when it exists, else the base policy";
    }

    private static string SourceName(string? policySource)
    {
        if (policySource == null)
            return "not set (the policy file is treated as part of the pull request)";
        if (RepositoryPolicyGuard.IsBaseCommitPolicy(policySource))
            return "base";
        if (RepositoryPolicyGuard.IsPullRequestControlled(policySource))
            return policySource.Trim().ToLowerInvariant();
        return "not recognised (treated as head)";
    }

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>Deletes the temporary file that a merge wrote, and never the base or repository policy.</summary>
    internal static void DeleteMergedFile(PolicyComposition composition)
    {
        var path = composition.EffectivePolicyPath;
        if (string.IsNullOrEmpty(path) || path == composition.BasePolicyPath || path == composition.FullRepoPolicyPath)
            return;
        try
        {
            if (Path.GetFileName(path).StartsWith(TempPrefix, StringComparison.Ordinal))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temporary file that stays behind is harmless.
        }
    }
}
