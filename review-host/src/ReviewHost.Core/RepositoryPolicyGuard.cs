using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Decides whether the repository policy file of a run is safe to read. A policy path inside the checkout is part of the pull request,
/// so it must pass the same checks as every other file read from the checkout: no symbolic link or reparse point in the path, a regular
/// file, and at most <see cref="MaxBytes"/> bytes. A path counts as inside the checkout when its spelling or its final target is inside it
/// (<see cref="PathContainment"/>); a path spelled outside the checkout that a link leads into it is refused, unless only the checkout directory itself is named another way; a path with a <c>..</c> component that leads into the checkout is refused too. This applies to the policy sources <c>head</c> and <c>head-fallback</c> and to an unset
/// or unrecognised source. Only the source <c>base</c> is exempt from those checks: that policy is written under the runner's temporary directory, outside
/// the checkout. A path outside the checkout, by spelling and by final target, is never checked, and neither is the EIP base policy that ships with EIP.
/// Every repository policy file that exists, whatever its source, must also stay within the anchor and alias limits of <see cref="PolicyYamlBudget"/>.
/// </summary>
public static class RepositoryPolicyGuard
{
    /// <summary>Largest repository policy file read from a pull request checkout, in bytes (256 KB).</summary>
    public const long MaxBytes = 256 * 1024;

    /// <summary>Largest policy file read for the YAML limits when no other size check applies (a <c>base</c> source or a path outside the checkout), in bytes (1 MB).</summary>
    public const long MaxUncheckedBytes = 1024 * 1024;

    /// <summary>True when the policy source says the policy file comes from the pull request head.</summary>
    public static bool IsPullRequestControlled(string? policySource) =>
        string.Equals(policySource?.Trim(), "head", StringComparison.OrdinalIgnoreCase)
        || string.Equals(policySource?.Trim(), "head-fallback", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the policy source is <c>base</c>, a policy the workflow writes outside the checkout.</summary>
    public static bool IsBaseCommitPolicy(string? policySource) =>
        string.Equals(policySource?.Trim(), "base", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <c>EIP_ADVISORY_ONLY</c> is <c>true</c> (any case). An unset or unrecognised value is a gating run, so a refused
    /// policy fails the run unless the caller says it is advisory.
    /// </summary>
    public static bool ParseAdvisoryOnly(string? value) =>
        string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a refused repository policy (<paramref name="refusalNote"/> is not null) must fail the run: a gating run does not
    /// fall back to the base policy, because that would let a pull request choose a weaker gate than its own policy sets.
    /// </summary>
    public static bool FailsRun(string? refusalNote, bool advisoryOnly) => refusalNote != null && !advisoryOnly;

    /// <summary>
    /// Returns <paramref name="repositoryPolicyPath"/> when it may be read, or an empty string, meaning no repository policy, when the
    /// path is inside the checkout, the source is not <c>base</c> and the file is unsafe, or when the file exceeds the YAML limits of
    /// <see cref="PolicyYamlBudget"/> (whatever the source). <paramref name="note"/> is then one sentence for
    /// an Info <c>EIP-Config</c> finding; otherwise it is null. In a gating run (<paramref name="advisoryOnly"/> false) the note says the
    /// run fails; in an advisory run it says the run uses the EIP base policy. A missing file is not unsafe: the caller reports it as it
    /// does for any run.
    /// </summary>
    public static string Resolve(string repoRoot, string repositoryPolicyPath, string? policySource, out string? note, bool advisoryOnly = true)
    {
        note = null;
        if (string.IsNullOrWhiteSpace(repositoryPolicyPath))
            return repositoryPolicyPath;

        var reason = IsBaseCommitPolicy(policySource) ? null : UnsafeFileReason(repoRoot, repositoryPolicyPath);
        reason ??= ComplexityReason(repositoryPolicyPath);
        if (reason == null)
            return repositoryPolicyPath;

        note = advisoryOnly
            ? $"Repository policy: the file in the pull request checkout is not read because {reason}; the run uses the EIP base policy"
            : $"Repository policy: the file in the pull request checkout is not read because {reason}; a gating run does not fall back to the EIP base policy, so the run fails";
        return "";
    }

    private const string SymbolicLinkReason = "the path is a symbolic link or under one";
    private const string ParentComponentReason = "the path has a '..' component and leads into the checkout";

    /// <summary>Why a policy path inside the checkout is unsafe to read, or null when it is outside the checkout, missing or safe.</summary>
    private static string? UnsafeFileReason(string repoRoot, string repositoryPolicyPath)
    {
        var root = Path.GetFullPath(repoRoot);
        var full = Path.GetFullPath(repositoryPolicyPath);
        // A path with a .. component is judged by both readings (.. after the link before it, and .. removed by spelling), because the .NET loaders and other
        // tools that open the path disagree on it.
        var hasParent = PathContainment.HasParentComponent(repositoryPolicyPath);
        string relative;
        if (!hasParent && PathContainment.IsLexicallyInside(full, root))
            relative = Path.GetRelativePath(root, full);
        else
        {
            // A policy outside the checkout (a path under the runner's temporary directory) is not part of the pull request, unless a link leads it there.
            if (!PathContainment.IsInside(repositoryPolicyPath, root))
                return null;
            // A .. component that leads into the checkout is refused outright: the two readings of .. can name different files, so the file the checks
            // below would see may not be the file the loaders open.
            if (hasParent)
                return ParentComponentReason;
            // The checkout reached through another name for its directory: the components inside the checkout are checked as usual.
            // Any other way in (a link outside the checkout to a file or directory inside it) is refused.
            var rest = PathContainment.RelativeToRoot(repositoryPolicyPath, root);
            if (rest == null || !PathContainment.TryRealPath(root, out var realRoot))
                return SymbolicLinkReason;
            root = realRoot;
            relative = rest;
        }

        return SafeFileReader.Check(root, relative, out _, MaxBytes) switch
        {
            SafeReadStatus.SymbolicLink => SymbolicLinkReason,
            SafeReadStatus.NotRegularFile => "it is not a regular file",
            SafeReadStatus.TooLarge => $"it is larger than {MaxBytes / 1024} KB",
            _ => null
        };
    }

    /// <summary>
    /// Why a policy file that exists is too complex to read, or null. The YAML limits of <see cref="PolicyYamlBudget"/> apply to every
    /// policy source, because the merge and the loaders walk the file as they read it. A file over <see cref="MaxUncheckedBytes"/> is refused before it is read, so a source exempt from the
    /// <see cref="MaxBytes"/> check is still bounded. A file that cannot be read here is left to the loaders.
    /// </summary>
    private static string? ComplexityReason(string repositoryPolicyPath)
    {
        try
        {
            if (!File.Exists(repositoryPolicyPath))
                return null;
            if (new FileInfo(repositoryPolicyPath).Length > MaxUncheckedBytes)
                return $"it is larger than {MaxUncheckedBytes / 1024} KB";
            return PolicyYamlBudget.IsTooComplex(File.ReadAllText(repositoryPolicyPath)) ? PolicyYamlBudget.Reason : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
