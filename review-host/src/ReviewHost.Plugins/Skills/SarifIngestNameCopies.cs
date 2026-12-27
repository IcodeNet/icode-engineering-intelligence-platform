// The findings of SARIF ingest once each result is under the changed names it may be about: deduplicated and held to each source's maxFindings.

using System.Collections.Generic;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Puts each collected result under the changed names it may be about (<see cref="SarifIngestSkill.UnderChangedNames"/>), keeps one copy per name of
/// findings with the same rule, file, line and message, the most severe (never merging EIP's incomplete-read finding, which has <see cref="Finding.AlwaysGates"/>, with a
/// scanner result), and holds each source to its <c>maxFindings</c> again, since copies under several names count
/// as findings too. A copy that the cap leaves out is never dropped without a word: it is counted as a cap in Analysis limits and, as for any cap,
/// gives a note for an advisory source and the incomplete-read finding for a gating one.
/// </summary>
internal static class SarifIngestNameCopies
{
    internal static List<Finding> Reported(IReadOnlyList<Finding> collected, IReadOnlyList<string> changedFiles, IngestConfig config, AnalysisLimits? limits, List<string> notes)
    {
        var copies = collected.SelectMany(f => SarifIngestSkill.UnderChangedNames(f, changedFiles)).ToList();
        var kept = MostSevereOfEachKey(copies);
        var reported = copies.Where(kept.Contains).ToList();
        foreach (var source in config.Sources)
            reported = HeldToCap(reported, source, config.Sources, limits, notes);
        return reported;
    }

    // Of the copies that share a deduplication key, the first of the most severe. The rest of the order is kept, so each source stays most severe first.
    private static HashSet<object> MostSevereOfEachKey(List<Finding> copies) =>
        copies.GroupBy(DuplicateKey, StringComparer.Ordinal)
            .Select(group => (object)group.MaxBy(f => f.Severity)!)
            .ToHashSet(ReferenceEqualityComparer.Instance);

    private static string DuplicateKey(Finding f) => $"{f.Rule}|{f.File}|{f.Line}|{f.Message}|{f.IsSecret}|{f.AlwaysGates}";

    private static List<Finding> HeldToCap(List<Finding> findings, IngestSource source, IReadOnlyList<IngestSource> sources, AnalysisLimits? limits, List<string> notes)
    {
        var ofSource = findings.Where(f => IsResultOf(f, source, sources)).ToList();
        if (ofSource.Count <= source.MaxFindings)
            return findings;
        var left = ofSource.Skip(source.MaxFindings).ToHashSet(ReferenceEqualityComparer.Instance);
        var detail = $"{ofSource.Count} findings are in scope once each result is reported under every changed name it may be about; only the most severe {source.MaxFindings} are reported (maxFindings), and {left.Count} are not";
        limits?.Record("SarifIngest", AnalysisLimitKinds.Cap, $"Source '{source.Name}': {detail}.", left.Count);
        var kept = findings.Where(f => !left.Contains(f)).ToList();
        if (source.Advisory)
            notes.Add($"Ingest source '{source.Name}': {detail}");
        else if (!kept.Any(f => IsIncompleteRead(f, source)))
            kept.Add(SarifIngest.IncompleteSourceFinding(source, [detail]));
        return kept;
    }

    // A result of the source: its rule is <source>.<rule id>, for the source with the longest such name, and it is not the incomplete-read finding.
    private static bool IsResultOf(Finding finding, IngestSource source, IReadOnlyList<IngestSource> sources) =>
        !IsIncompleteRead(finding, source)
        && ReferenceEquals(sources.Where(s => finding.Rule.StartsWith(s.Name + ".", StringComparison.Ordinal)).MaxBy(s => s.Name.Length), source);

    // The incomplete-read finding that EIP makes for the source. It is told apart by AlwaysGates, which EIP sets only on that finding and never on a
    // scanner result, so a scanner rule that is itself named ingest-incomplete still counts as a result.
    private static bool IsIncompleteRead(Finding finding, IngestSource source) =>
        finding.AlwaysGates && finding.Rule == $"{source.Name}.ingest-incomplete";
}
