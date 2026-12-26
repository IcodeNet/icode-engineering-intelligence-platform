// Reads SARIF 2.1.0 files that scanners the team already runs wrote to an ingest directory, and reports them as findings.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Runs the <c>ingest</c> policy section. Each source names a file or glob in the directory given by <c>EIP_INGEST_DIR</c>, which
/// must lie outside the checkout. Results become findings with the rule <c>&lt;source&gt;.&lt;scanner rule id&gt;</c>, a severity from the
/// source's level map and the advisory and suppression settings of the source. Refused files, missing files and bad policy
/// entries become Info <c>EIP-Config</c> findings, never exceptions. Without an <c>ingest</c> section the skill returns nothing.
/// </summary>
public sealed class SarifIngestSkill : IReviewSkill
{
    private readonly Func<string?> _ingestDir;

    /// <summary>Reads the ingest directory from <c>EIP_INGEST_DIR</c>.</summary>
    public SarifIngestSkill() : this(null)
    {
    }

    /// <param name="ingestDir">The ingest directory; null reads <c>EIP_INGEST_DIR</c>. Tests pass a fixed path.</param>
    public SarifIngestSkill(Func<string?>? ingestDir)
    {
        _ingestDir = ingestDir ?? (() => Environment.GetEnvironmentVariable("EIP_INGEST_DIR"));
    }

    public string Name => "SarifIngest";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = IngestPolicy.Load(context.PolicyPath);
        if (config.Sources.Count == 0 && config.Warnings.Count == 0)
            return [];

        var result = SarifIngest.Collect(config, _ingestDir(), context.RepoRoot, ScopeFiles(context.AllChangedFiles), context.FullUnifiedDiff, context.Limits);
        var findings = new List<Finding>(ConfigFindings.FromWarnings(result.Notes));
        findings.AddRange(result.Findings);
        return findings;
    }

    /// <summary>
    /// The changed files that SARIF ingest compares results with. Ingest reads a backslash in a SARIF location as a folder separator (Windows scanners
    /// write one), so a changed file with a backslash in its name (git writes <c>/</c> between folders only) is left out: it would otherwise put the
    /// unchanged file with slashes in its place, such as <c>src/x.js</c> for <c>src\x.js</c>, in scope.
    /// </summary>
    internal static IReadOnlyList<string> ScopeFiles(IReadOnlyList<string> changedFiles) =>
        changedFiles.Any(f => f.Contains('\\')) ? changedFiles.Where(f => !f.Contains('\\')).ToList() : changedFiles;
}
