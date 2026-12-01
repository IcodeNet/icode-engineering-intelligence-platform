using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Decides whether the repository policy file of a run is safe to read. When the policy comes from the pull request head
/// (policy source <c>head</c> or <c>head-fallback</c>) the file is part of the pull request checkout, so it must pass the same checks
/// as every other file read from the checkout: no symbolic link or reparse point in the path, a regular file, and at most
/// <see cref="MaxBytes"/> bytes. A policy from the base commit is written under the runner's temporary directory, outside the
/// checkout, and the EIP base policy ships with EIP; neither is checked.
/// </summary>
public static class RepositoryPolicyGuard
{
    /// <summary>Largest repository policy file read from a pull request checkout, in bytes (256 KB).</summary>
    public const long MaxBytes = 256 * 1024;

    /// <summary>True when the policy source says the policy file comes from the pull request head.</summary>
    public static bool IsPullRequestControlled(string? policySource) =>
        string.Equals(policySource?.Trim(), "head", StringComparison.OrdinalIgnoreCase)
        || string.Equals(policySource?.Trim(), "head-fallback", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <paramref name="repositoryPolicyPath"/> when it may be read, or an empty string, meaning no repository policy, when the
    /// policy comes from the pull request head and the file is unsafe. <paramref name="note"/> is then one sentence for an Info
    /// <c>EIP-Config</c> finding; otherwise it is null. A missing file is not unsafe: the caller reports it as it does for any run.
    /// </summary>
    public static string Resolve(string repoRoot, string repositoryPolicyPath, string? policySource, out string? note)
    {
        note = null;
        if (!IsPullRequestControlled(policySource) || string.IsNullOrWhiteSpace(repositoryPolicyPath))
            return repositoryPolicyPath;

        var root = Path.GetFullPath(repoRoot);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(repositoryPolicyPath));
        // A policy outside the checkout (a path under the runner's temporary directory) is not part of the pull request.
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return repositoryPolicyPath;

        var reason = SafeFileReader.Check(root, relative, out _, MaxBytes) switch
        {
            SafeReadStatus.SymbolicLink => "the path is a symbolic link or under one",
            SafeReadStatus.NotRegularFile => "it is not a regular file",
            SafeReadStatus.TooLarge => $"it is larger than {MaxBytes / 1024} KB",
            _ => null
        };
        if (reason == null)
            return repositoryPolicyPath;

        note = $"Repository policy: the file from the pull request head is not read because {reason}; the run uses the EIP base policy";
        return "";
    }
}
