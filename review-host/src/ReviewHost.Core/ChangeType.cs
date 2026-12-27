namespace ReviewHost.Core;

/// <summary>
/// The change type of a pull request: the type that the signals agree on, or "not sure"; the severity of the issue it fixes, for a bug fix; the signals
/// that were read; and the AI reading, which is "not checked" when AI review is off. Built by <c>ChangeTypeBuilder</c> in <c>ReviewHost.Plugins</c>.
/// Every text is fixed: a type or severity name, never the pull request title, a label name or a file name.
/// </summary>
/// <param name="Type">A name of <see cref="ChangeTypeNames"/>, or <see cref="ChangeTypeNames.NotSure"/> when no signal gives a type or the signals disagree.</param>
/// <param name="Severity">For a bug fix, the severity of the issue fixed (<c>Critical</c>, <c>High</c>, <c>Medium</c> or <c>Low</c>), <see cref="ChangeTypeNames.NotStated"/>
/// when no linked issue label gives one, <see cref="ChangeTypeNames.NotSure"/> when the labels disagree, or <see cref="ChangeTypeNames.NotChecked"/> when the
/// run did not look up the linked issues; null for any other type.</param>
/// <param name="Signals">One fixed sentence per signal read, in the order title, branch name, description, linked issues, files.</param>
/// <param name="AiReading">The line about the AI reading.</param>
/// <param name="RelatedIssues">The related issues that the description and the branch name name (<see cref="RelatedIssuesMarkdown"/>), written right after
/// the change type line; null when there are none.</param>
public sealed record ChangeTypeSummary(string Type, string? Severity, IReadOnlyList<string> Signals, string AiReading, RelatedIssueList? RelatedIssues = null);

/// <summary>The fixed names that <see cref="ChangeTypeSummary"/> uses.</summary>
public static class ChangeTypeNames
{
    public const string BugFix = "Bug fix";
    public const string Feature = "Feature";
    public const string Performance = "Performance";
    public const string Refactor = "Refactor";
    public const string Documentation = "Documentation";
    public const string Tests = "Tests";
    public const string BuildOrCi = "Build or CI";
    public const string Chore = "Chore";
    public const string Style = "Style";
    public const string Revert = "Revert";
    public const string NotSure = "not sure";
    public const string NotStated = "not stated";

    /// <summary>The severity of a bug fix when the run did not look up the linked issues, so no label was read.</summary>
    public const string NotChecked = "not checked";

    /// <summary>The AI reading when AI review is off.</summary>
    public const string AiOff = "AI reading: not checked (AI review is off).";

    /// <summary>The AI reading when AI review is on: the AI review does not yet read the change type, so it is still not checked.</summary>
    public const string AiNotBuilt = "AI reading: not checked (the AI review does not read the change type).";
}

/// <summary>
/// Writes the change type line of <c>report.md</c> (<c>report.changeType.enabled</c>), between <see cref="StartMarker"/> and <see cref="EndMarker"/>, right
/// after the security surface block: the type, the severity of the issue fixed for a bug fix, the signals in a folded block, and the AI reading. The
/// related issues section (<see cref="RelatedIssuesMarkdown"/>) follows it when the summary has related issues.
/// </summary>
public static class ChangeTypeMarkdown
{
    public const string StartMarker = "<!-- eip-change-type:start -->";
    public const string EndMarker = "<!-- eip-change-type:end -->";

    /// <summary>The line itself: "Change type: Bug fix · severity of the issue fixed: High", in HTML, because GitHub does not render Markdown inside a summary.</summary>
    public static string Line(ChangeTypeSummary change) =>
        change.Severity == null ? $"<strong>Change type: {change.Type}</strong>" : $"<strong>Change type: {change.Type}</strong> · severity of the issue fixed: {change.Severity}";

    /// <summary>Appends the section between its markers, with a blank line after it, when <paramref name="change"/> is set.</summary>
    public static void AppendSection(List<string> lines, ChangeTypeSummary? change)
    {
        if (change == null)
            return;
        lines.Add(StartMarker);
        lines.Add("<details>");
        lines.Add($"<summary>{Line(change)}</summary>");
        lines.Add("");
        if (change.Signals.Count == 0)
            lines.Add("- No signal: the title and the branch name have no type prefix such as `fix:` or `fix/`, the description does not say \"no behaviour change\", no linked issue label names a type, and the files are not only documentation, tests or CI.");
        foreach (var signal in change.Signals)
            lines.Add($"- {signal}");
        lines.Add("");
        lines.Add(change.AiReading);
        lines.Add("");
        lines.Add("The type comes from fixed rules, not AI: the title's type prefix (a conventional-commit prefix, such as `fix:` or `feat:`), or when it has none the branch name's prefix (such as `fix/`), or when that has none the words \"no behaviour change\" in the description; then the labels of the linked issues, and the files changed. It is for information only: it never adds a finding or affects the gate.");
        lines.Add("");
        lines.Add("</details>");
        lines.Add(EndMarker);
        lines.Add("");
        RelatedIssuesMarkdown.AppendSection(lines, change.RelatedIssues);
    }
}
