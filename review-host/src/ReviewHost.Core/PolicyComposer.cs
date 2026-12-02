namespace ReviewHost.Core;

/// <summary>What <see cref="PolicyComposer.Compose"/> reads: the paths and settings that a run takes from its environment.</summary>
public sealed record PolicyCompositionRequest
{
    /// <summary>The checkout of the pull request (<c>GITHUB_WORKSPACE</c>, or the working directory).</summary>
    public required string RepoRoot { get; init; }

    /// <summary>The repository policy path as the run is given it (<c>EIP_POLICY_PATH</c>): absolute, or relative to <see cref="RepoRoot"/>.</summary>
    public required string PolicyPath { get; init; }

    /// <summary>Where the repository policy came from (<c>EIP_POLICY_SOURCE</c>): <c>base</c>, <c>head</c> or <c>head-fallback</c>. Null or unrecognised is treated like <c>head</c>.</summary>
    public string? PolicySource { get; init; }

    /// <summary>True for an advisory run (<c>EIP_ADVISORY_ONLY</c> is <c>true</c>): a refused layer is a note and the run continues. A gating run fails on it.</summary>
    public bool AdvisoryRun { get; init; }

    /// <summary>The EIP base policy file (<c>EIP_BASE_POLICY_PATH</c>). Blank selects <see cref="PolicyComposer.DefaultBasePolicyPath"/>.</summary>
    public string? BasePolicyPath { get; init; }

    /// <summary><c>EIP_POLICY_OVERLAY</c>: <c>false</c>, <c>no</c>, <c>off</c> or <c>0</c> turns the overlay off.</summary>
    public string? OverlaySetting { get; init; }

    /// <summary>The organisation policy file (<c>EIP_ORG_POLICY_PATH</c>). Blank means no organisation layer.</summary>
    public string? OrgPolicyPath { get; init; }

    /// <summary>Where the workflow fetched the organisation policy from (<c>EIP_ORG_POLICY_SOURCE</c>), as stated; it is cleaned before use.</summary>
    public string? OrgPolicySource { get; init; }

    /// <summary>Receives the progress lines of the merge. The console when null.</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>The layers and the effective policy file of one composition, with the notes that the composition raised.</summary>
public sealed record PolicyComposition
{
    /// <summary>The repository policy file after the safety checks, or an empty string when it is not read (refused, or no path).</summary>
    public required string FullRepoPolicyPath { get; init; }

    /// <summary>One sentence when the repository policy file was refused, else null (see <see cref="RepositoryPolicyGuard.Resolve"/>).</summary>
    public string? RepositoryPolicyNote { get; init; }

    /// <summary>True when the refusal of the repository policy fails the run (a gating run).</summary>
    public bool PolicyRefusalFailsRun { get; init; }

    /// <summary>The EIP base policy file that was used.</summary>
    public required string BasePolicyPath { get; init; }

    /// <summary>False when <c>EIP_POLICY_OVERLAY</c> turned the overlay off (an organisation policy overrides that).</summary>
    public bool OverlayEnabled { get; init; }

    /// <summary>True when an organisation policy path was given, also when the file was refused.</summary>
    public bool OrgPolicyConfigured { get; init; }

    /// <summary>The cleaned source text of the organisation policy, or null.</summary>
    public string? OrgPolicySource { get; init; }

    /// <summary>The organisation layer when it was read, else null.</summary>
    public OrgPolicyDocument? OrgPolicy { get; init; }

    /// <summary>One sentence when the organisation policy, or a layer merged with it, was refused, else null.</summary>
    public string? OrgPolicyNote { get; init; }

    /// <summary>True when the refusal of the organisation layer fails the run (a gating run).</summary>
    public bool OrgPolicyFailsRun { get; init; }

    /// <summary>The locked keys that the repository policy set; their repository values were ignored.</summary>
    public IReadOnlyList<string> OrgLockViolations { get; init; } = Array.Empty<string>();

    /// <summary>The effective policy file: a temporary file for a merge, else the repository or the base file, else an empty string.</summary>
    public required string EffectivePolicyPath { get; init; }

    /// <summary>The configuration notes of the composition, in the order a run reports them.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Builds the effective policy of a run from the EIP base policy, the optional organisation policy and the repository policy. The Review Host run and
/// <c>ReviewHost --explain-policy</c> both call it, so the effective policy that is explained is the one that a run reads.
/// </summary>
public static class PolicyComposer
{
    /// <summary>The base policy path of a run that is given none: <c>policy/policy.yml</c> two directories above the working directory (a run from <c>src/ReviewHost</c>).</summary>
    public static string DefaultBasePolicyPath() =>
        Path.Combine(Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..")), "policy", "policy.yml");

    /// <summary>
    /// Resolves the repository policy (see <see cref="RepositoryPolicyGuard"/>), reads the organisation layer when one is configured, and returns the effective policy file.
    /// A refused layer is a note in <see cref="PolicyComposition.Warnings"/>; the caller decides from the failure flags whether the run stops. It never throws for a bad policy file.
    /// </summary>
    public static PolicyComposition Compose(PolicyCompositionRequest request)
    {
        var warnings = new List<string>();
        var repoRoot = request.RepoRoot;
        var policyPath = request.PolicyPath;
        var advisoryRun = request.AdvisoryRun;

        // Resolve repo policy path: repo root (Actions) or review-host root (local run from src/ReviewHost).
        var fullRepoPolicyPath = Path.IsPathRooted(policyPath)
            ? policyPath
            : Path.Combine(repoRoot, policyPath);

        // A policy path inside the checkout (any source but base) is part of the pull request: refuse a symbolic link, a non-regular file or an oversize file
        // (one Info note, no repository policy). A base-commit policy lives under the runner's temporary directory and is not checked.
        // A gating run fails on a refused policy instead of falling back to the base policy.
        fullRepoPolicyPath = RepositoryPolicyGuard.Resolve(repoRoot, fullRepoPolicyPath, request.PolicySource, out var repositoryPolicyNote, advisoryRun);
        var policyRefusalFailsRun = RepositoryPolicyGuard.FailsRun(repositoryPolicyNote, advisoryRun);
        if (repositoryPolicyNote != null)
            warnings.Add(repositoryPolicyNote);

        if (repositoryPolicyNote == null && !File.Exists(fullRepoPolicyPath) && policyPath.TrimStart('/').Replace('\\', '/').StartsWith("policy/", StringComparison.Ordinal))
        {
            var reviewHostRoot = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", ".."));
            fullRepoPolicyPath = Path.Combine(reviewHostRoot, "policy", Path.GetFileName(policyPath) ?? "policy.yml");
        }

        // Resolve base policy path (EIP default). Overlay = base + repo; repo sections override base.
        var basePolicyPath = string.IsNullOrWhiteSpace(request.BasePolicyPath) ? DefaultBasePolicyPath() : request.BasePolicyPath!;
        var overlayEnabled = PolicyLoader.ParseOverlayEnabled(request.OverlaySetting);
        if (PolicyLoader.GetOverlayWarning(request.OverlaySetting) is { } overlayWarning)
            warnings.Add(overlayWarning);

        // Optional organisation layer: a file the workflow fetched from a pinned repository commit outside the checkout.
        // Layers: EIP base, organisation, repository. A refused file fails a gating run and is a note in an advisory run; see OrgPolicyLayer.
        var orgPolicyConfigured = !string.IsNullOrWhiteSpace(request.OrgPolicyPath);
        var orgPolicySource = OrgPolicyLayer.CleanSource(request.OrgPolicySource);
        OrgPolicyDocument? orgPolicy = null;
        string? orgPolicyNote = null;
        if (orgPolicyConfigured)
        {
            var orgRefusal = OrgPolicyLayer.Load(repoRoot, request.OrgPolicyPath!.Trim(), out orgPolicy);
            if (orgRefusal != null)
                orgPolicyNote = OrgPolicyLayer.RefusalNote(orgRefusal, advisoryRun);
        }
        var orgPolicyFailsRun = OrgPolicyLayer.RefusalFailsRun(orgPolicyNote, advisoryRun);
        if (orgPolicyNote != null)
            warnings.Add(orgPolicyNote);

        IReadOnlyList<string> orgLockViolations = Array.Empty<string>();
        string effectivePolicyPath;
        if (orgPolicy != null)
        {
            if (!overlayEnabled)
                warnings.Add("EIP_POLICY_OVERLAY is false, which an organisation policy overrides: the base, organisation and repository layers are merged");
            warnings.AddRange(OrgPolicyLayer.GetLockWarnings(orgPolicy.Locked));
            effectivePolicyPath = OrgPolicyLayer.Compose(basePolicyPath, orgPolicy, fullRepoPolicyPath, out orgLockViolations, out var policyLayerRefusal, request.Log);
            // A layer that expands past the node or depth limit is left out: a gating run fails, an advisory run continues without it.
            if (policyLayerRefusal != null)
            {
                var layerNote = OrgPolicyLayer.LayerRefusalNote(policyLayerRefusal, advisoryRun);
                warnings.Add(layerNote);
                orgPolicyNote ??= layerNote;
                orgPolicyFailsRun = orgPolicyFailsRun || !advisoryRun;
            }
        }
        else
        {
            effectivePolicyPath = PolicyLoader.GetEffectivePolicyPath(basePolicyPath, fullRepoPolicyPath, overlayEnabled, request.Log);
        }

        if (string.IsNullOrEmpty(effectivePolicyPath) || !File.Exists(effectivePolicyPath))
            warnings.Add("Policy file missing or not found; using default gate and plugin config.");

        return new PolicyComposition
        {
            FullRepoPolicyPath = fullRepoPolicyPath,
            RepositoryPolicyNote = repositoryPolicyNote,
            PolicyRefusalFailsRun = policyRefusalFailsRun,
            BasePolicyPath = basePolicyPath,
            OverlayEnabled = overlayEnabled,
            OrgPolicyConfigured = orgPolicyConfigured,
            OrgPolicySource = orgPolicySource,
            OrgPolicy = orgPolicy,
            OrgPolicyNote = orgPolicyNote,
            OrgPolicyFailsRun = orgPolicyFailsRun,
            OrgLockViolations = orgLockViolations,
            EffectivePolicyPath = effectivePolicyPath,
            Warnings = warnings
        };
    }
}
