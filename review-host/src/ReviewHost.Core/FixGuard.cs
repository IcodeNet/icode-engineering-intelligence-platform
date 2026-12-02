using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Keeps a fix from repeating a secret. A fix holds the text of its source line, and <c>findings.json</c>, <c>results.sarif</c> and
/// pull request suggestions would copy that line. A line that <c>SecretScan</c> flags may hold a secret, so no finding gets a fix on it.
/// A <c>SecretScan</c> finding without a line number takes the fixes of its whole file.
/// </summary>
public static class FixGuard
{
    /// <summary>True for a finding of the secret scan.</summary>
    public static bool IsSecretFinding(Finding finding) =>
        string.Equals(finding.Rule, GateLogic.SecretScanPluginName, StringComparison.Ordinal)
        || string.Equals(finding.SourcePlugin, GateLogic.SecretScanPluginName, StringComparison.Ordinal);

    /// <summary>Returns the findings with <see cref="Finding.Fix"/> removed where it touches a line (or a file) that the secret scan flagged. Suppressed secret findings count too.</summary>
    public static IReadOnlyList<Finding> RemoveFixesOnSecretLines(IReadOnlyList<Finding> findings)
    {
        if (!findings.Any(f => f.Fix != null))
            return findings;

        var secretFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var secretLines = new HashSet<(string File, int Line)>();
        foreach (var f in findings.Where(IsSecretFinding))
        {
            var file = Normalise(f.File);
            if (f.Line is { } line && line > 0)
                secretLines.Add((file.ToLowerInvariant(), line));
            else
                secretFiles.Add(file);
        }
        if (secretFiles.Count == 0 && secretLines.Count == 0)
            return findings;

        return findings.Select(f =>
        {
            if (f.Fix is not { } fix)
                return f;
            var file = Normalise(f.File);
            var touches = secretFiles.Contains(file)
                || Enumerable.Range(fix.StartLine, Math.Max(1, fix.EndLine - fix.StartLine + 1)).Any(l => secretLines.Contains((file.ToLowerInvariant(), l)));
            return touches ? f with { Fix = null } : f;
        }).ToList();
    }

    private static string Normalise(string path) => path.Trim().Replace('\\', '/');
}
