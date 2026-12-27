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

        var result = SarifIngest.Collect(config, _ingestDir(), context.RepoRoot, SarifIngest.WithNamesAsText(context.AllChangedFiles), context.FullUnifiedDiff, context.Limits);
        var notes = new List<string>(result.Notes);
        var reported = SarifIngestNameCopies.Reported(result.Findings, context.AllChangedFiles, config, context.Limits, notes);
        var findings = new List<Finding>(ConfigFindings.FromWarnings(notes));
        findings.AddRange(reported);
        return findings;
    }

    /// <summary>
    /// A result under the changed name it is about (<see cref="UnderChangedName"/>), or under each of them when the location cannot tell them apart. EIP writes
    /// a name that is not valid UTF-8 and holds a literal <c>%XX</c>, such as <c>"src/a%41\377.js"</c>, as <c>src/a%2541%FF.js</c>, and a file literally named
    /// <c>src/a%41%FF.js</c> as <c>src/a%2541%25FF.js</c>: both decode to <c>src/a%41%FF.js</c>. The result is then reported under every such changed name, and
    /// no <c>eip-ignore</c> marker applies to it, so a marker in one of the files cannot hide a result that may be about the other.
    /// </summary>
    internal static IEnumerable<Finding> UnderChangedNames(Finding finding, IReadOnlyList<string> changedFiles)
    {
        var names = SarifIngest.NamesReadBackAs(changedFiles, finding.File);
        return names.Count > 1 && names.Any(GitQuotedPath.IsLossy)
            ? names.Select(name => finding with { File = name, NoInlineSuppression = true })
            : new[] { UnderChangedName(finding, changedFiles) };
    }

    /// <summary>
    /// A result under the name of the changed file it is about. Ingest reads a backslash in a SARIF location as <c>/</c> (Windows scanners write
    /// one), and counts a changed file with a backslash in its name under that slash form too, combining the added lines of every file the location
    /// can stand for, so a result on a changed line of <c>src\config.js</c> is kept. Its file is then the changed name, <c>src\config.js</c>,
    /// unless a changed file has the slash form itself or several names match.
    /// </summary>
    internal static Finding UnderChangedName(Finding finding, IReadOnlyList<string> changedFiles)
    {
        if (string.IsNullOrEmpty(finding.File) || changedFiles.Contains(finding.File, StringComparer.OrdinalIgnoreCase))
            return finding;
        if (LossyNameShownAs(changedFiles, finding.File) is { } lossy)
            return finding with { File = lossy };
        // The real name of a changed file keyed with a "/" in front (GitQuotedPath.KeyOfValidName) is reported under that key.
        if (GitQuotedPath.SlashFormOf(changedFiles, "/" + finding.File) is { } marked && GitQuotedPath.IsLookalike(marked))
            return finding with { File = marked };
        // The location EIP writes for a changed name that is not valid UTF-8 and also holds a literal %XX (src/a%2541%FF.js) is reported under that name.
        if (SarifIngest.LossyKeyReadBackAs(changedFiles, finding.File) is { } written)
            return finding with { File = written };
        // A location that percent-encodes the raw bytes of a changed name that is not valid UTF-8 (src/bad%FF.js) is reported under that name.
        if (SarifIngest.PercentEncodedLossyKey(finding.File) is { } key && changedFiles.Contains(key, StringComparer.OrdinalIgnoreCase))
            return finding with { File = key };
        return GitQuotedPath.SlashFormOf(changedFiles, finding.File) is { } name ? finding with { File = name } : finding;
    }

    /// <summary>
    /// The one changed name that is not valid UTF-8 and reads as <paramref name="path"/> as text (<see cref="GitQuotedPath.DisplayForm"/>), or null
    /// when there is none or more than one. A scanner writes such a name with U+FFFD, the replacement character, in place of the bad bytes.
    /// </summary>
    private static string? LossyNameShownAs(IReadOnlyList<string> changedFiles, string path)
    {
        var matches = changedFiles.Where(f => GitQuotedPath.IsLossy(f) && string.Equals(GitQuotedPath.DisplayForm(f), path, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }
}
