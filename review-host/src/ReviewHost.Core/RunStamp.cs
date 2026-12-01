using System.Reflection;
using System.Security.Cryptography;

namespace ReviewHost.Core;

/// <summary>Identifies the effective policy of a run: the SHA-256 of its file bytes and where the repository policy was read from.</summary>
public sealed record PolicyStamp(string? Sha256, string? Source);

/// <summary>Identifies the EIP build that produced a run: its assembly informational version and the commit of the EIP checkout.</summary>
public sealed record EipStamp(string? Version, string? Commit);

/// <summary>The audit stamp written to <c>findings.json</c> and <c>run-summary.json</c>.</summary>
public sealed record RunStamp(PolicyStamp Policy, EipStamp Eip);

/// <summary>Builds the <see cref="RunStamp"/> for a run.</summary>
public static class RunStampBuilder
{
    /// <summary>
    /// Hashes the effective policy file (null when it is missing or unreadable), and records the policy source
    /// (<c>base</c>, <c>head</c> or <c>head-fallback</c>; null when the workflow does not say), the informational version of
    /// <paramref name="assembly"/> (<see cref="EipVersion.Current"/> when the assembly has none) and the EIP commit
    /// (<paramref name="commit"/>, else <paramref name="eipRef"/>; null when neither is set).
    /// </summary>
    public static RunStamp Build(string? effectivePolicyPath, string? policySource, string? commit, string? eipRef, Assembly? assembly = null)
    {
        var version = (assembly ?? typeof(EipVersion).Assembly).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return new RunStamp(
            new PolicyStamp(HashFile(effectivePolicyPath), NullIfBlank(policySource)),
            new EipStamp(NullIfBlank(version) ?? EipVersion.Current, NullIfBlank(commit) ?? NullIfBlank(eipRef)));
    }

    private static string? HashFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
