namespace ReviewHost.Core;

/// <summary>How SARIF ingest matches a scanner location to a changed file whose name is not valid UTF-8 (<see cref="GitQuotedPath.IsLossy"/>).</summary>
public static partial class SarifIngest
{
    // In a line set, every line counts: the location is the text form of a changed name that is not valid UTF-8.
    private const int AnyLine = int.MinValue;

    /// <summary>
    /// The added line numbers that a location stands for. A scanner writes a changed name that is not valid UTF-8 with U+FFFD in place of the bad bytes,
    /// the form it reads as text (<see cref="GitQuotedPath.DisplayForm"/>), while the diff keys it as git wrote it, so the location cannot be matched to
    /// its lines: every line counts then, so that the result is kept rather than dropped without a word.
    /// </summary>
    private static HashSet<int> LineSet(string file, AddedLines added)
    {
        if (added.Files.Any(f => GitQuotedPath.IsLossy(f) && string.Equals(GitQuotedPath.DisplayForm(f), file, StringComparison.OrdinalIgnoreCase)))
            return [AnyLine];
        return added.UnderNameOrSlashForm(file) is { } lines ? new HashSet<int>(lines.Select(l => l.Number)) : [];
    }

    /// <summary>
    /// <paramref name="changedFiles"/> with, after each name that is not valid UTF-8, the form it reads as text (<see cref="GitQuotedPath.DisplayForm"/>),
    /// so a scanner location that writes such a name with U+FFFD counts as a changed file.
    /// </summary>
    public static IReadOnlyList<string> WithNamesAsText(IReadOnlyList<string> changedFiles) =>
        changedFiles.Any(GitQuotedPath.IsLossy)
            ? changedFiles.SelectMany(f => GitQuotedPath.IsLossy(f) ? new[] { f, GitQuotedPath.DisplayForm(f) } : new[] { f }).ToList()
            : changedFiles;
}
