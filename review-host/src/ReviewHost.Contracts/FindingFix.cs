namespace ReviewHost.Contracts;

/// <summary>
/// A machine-applicable fix for one finding: replace the lines <see cref="StartLine"/> to <see cref="EndLine"/> (1-based, both
/// included, in the new file at the pull request head) of the finding's file with <see cref="ReplacementText"/>.
/// The lines are always added lines of the pull request diff, so the fix can be shown as a suggestion on the pull request.
/// </summary>
public sealed record FindingFix
{
    /// <summary>First line replaced, 1-based in the new file.</summary>
    public required int StartLine { get; init; }

    /// <summary>Last line replaced, 1-based and not before <see cref="StartLine"/>.</summary>
    public required int EndLine { get; init; }

    /// <summary>
    /// The text that takes the place of the lines, without a trailing line break; lines inside it are separated by <c>\n</c>.
    /// An empty text removes the lines.
    /// </summary>
    public required string ReplacementText { get; init; }

    /// <summary>
    /// Set only when the last replaced line is the last line of the file and the file has no final line break: the length of that line in
    /// UTF-16 code units, without a line break. It is not written to <c>findings.json</c>; the SARIF writer uses it to end the deleted region at the
    /// end of that line instead of at the start of a line that does not exist.
    /// </summary>
    public int? FinalLineLength { get; init; }

    /// <summary>Short sentence that says what the fix does; null when there is nothing to add to the finding message.</summary>
    public string? Description { get; init; }
}
