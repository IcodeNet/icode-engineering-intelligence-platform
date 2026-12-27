using System.Globalization;
using System.Text;

namespace ReviewHost.Core;

/// <summary>The result of one pre-merge check as the "Pre-merge checks" block shows it.</summary>
public enum PreMergeCheckResult
{
    /// <summary>The rule ran and found nothing.</summary>
    Pass,
    /// <summary>The rule found a problem and at least one of its findings blocks the merge (it counts towards the gate).</summary>
    Fail,
    /// <summary>The rule found a problem, but none of its findings blocks the merge (below the gate threshold, advisory, or suppressed).</summary>
    Warning,
    /// <summary>The rule is on but did not run (no pull request text, or the PrHygiene check did not run, failed or timed out).</summary>
    NotRun
}

/// <summary>
/// One row of the "Pre-merge checks" block: the check, its result and one short sentence that says why. <paramref name="Overridden"/> is true when the result is
/// <see cref="PreMergeCheckResult.Pass"/> because a person overrode the check for this commit (<c>/eip override</c>); the row then reads "pass (overridden)".
/// </summary>
public sealed record PreMergeCheck(string Name, PreMergeCheckResult Result, string Why, bool Overridden = false);

/// <summary>The rows of the "Pre-merge checks" block, one per enabled <c>prHygiene</c> rule, in the order title, description, linked work item, linked issue, scope, docstrings.</summary>
public sealed record PreMergeCheckList(IReadOnlyList<PreMergeCheck> Checks);

/// <summary>
/// The fixed codes of <see cref="PreMergeChecksSummary"/> in <c>run-summary.json</c> (since schema 1.9; <see cref="ScopeId"/> since 1.12, <see cref="DocstringsId"/> since 1.15): check ids, modes and results. A reader treats a code it does not
/// know as unknown, so later checks and results can be added in a minor version.
/// </summary>
public static class PreMergeCheckCodes
{
    /// <summary>Check id of <c>prHygiene.title</c>.</summary>
    public const string TitleId = "title";
    /// <summary>Check id of <c>prHygiene.description</c>.</summary>
    public const string DescriptionId = "description";
    /// <summary>Check id of <c>prHygiene.linkedWorkItem</c>.</summary>
    public const string LinkedWorkItemId = "linked-work-item";
    /// <summary>Check id of <c>prHygiene.linkedIssue</c>.</summary>
    public const string LinkedIssueId = "linked-issue";
    /// <summary>Check id of <c>prHygiene.scope</c>.</summary>
    public const string ScopeId = "scope";
    /// <summary>Check id of <c>prHygiene.docstrings</c> (since schema 1.15).</summary>
    public const string DocstringsId = "docstrings";

    /// <summary>Mode of a check that does not run: <c>mode: off</c>, or no <c>mode</c> and <c>enabled</c> not true.</summary>
    public const string ModeOff = "off";
    /// <summary>Mode of a check in <c>mode: warning</c>: its findings never block a merge.</summary>
    public const string ModeWarning = "warning";
    /// <summary>Mode of a check in <c>mode: error</c>: its findings block a gating run at any severity.</summary>
    public const string ModeError = "error";
    /// <summary>Mode of a check turned on with <c>enabled: true</c> and no <c>mode</c>: its findings gate by severity against <c>gate.failThreshold</c>.</summary>
    public const string ModeSeverity = "severity";

    public const string ResultPass = "pass";
    public const string ResultFail = "fail";
    public const string ResultWarning = "warning";
    public const string ResultNotRun = "not-run";
    /// <summary>Result of a check whose mode is <see cref="ModeOff"/>.</summary>
    public const string ResultOff = "off";

    /// <summary>The fixed reason of a check that is off.</summary>
    public const string OffReason = "The check is off in the policy, so it did not run.";

    /// <summary>The mode code of a check that runs.</summary>
    public static string Mode(PrCheckMode mode) => mode switch
    {
        PrCheckMode.Warning => ModeWarning,
        PrCheckMode.Error => ModeError,
        _ => ModeSeverity,
    };

    /// <summary>The result code of a row of the "Pre-merge checks" block.</summary>
    public static string Result(PreMergeCheckResult result) => result switch
    {
        PreMergeCheckResult.Pass => ResultPass,
        PreMergeCheckResult.Fail => ResultFail,
        PreMergeCheckResult.Warning => ResultWarning,
        _ => ResultNotRun,
    };
}

/// <summary>
/// One pre-merge check in <c>run-summary.json</c>: its check id, its title as the "Pre-merge checks" table shows it, its mode, its result and the fixed
/// sentence that says why. No text of the pull request reaches it.
/// </summary>
public sealed record PreMergeCheckEntry(string Id, string Title, string Mode, string Result, string Reason);

/// <summary>
/// The <c>PreMergeChecks</c> object of <c>run-summary.json</c> (schema 1.9). <see cref="CheckRunsEnabled"/> is <c>report.checkRuns.enabled</c> of the effective
/// policy, written out because the summary records only hashes of the policy. <see cref="Checks"/> lists every pre-merge check, off ones included, in the order
/// title, description, linked work item, linked issue, scope, docstrings. It is written whatever <c>report.preMergeChecks.enabled</c> says, because that key only controls the table in <c>report.md</c>.
/// </summary>
public sealed record PreMergeChecksSummary
{
    public bool CheckRunsEnabled { get; init; }
    public IReadOnlyList<PreMergeCheckEntry> Checks { get; init; } = [];
}

/// <summary>
/// Writes the "Pre-merge checks" block of <c>report.md</c> (<c>report.preMergeChecks.enabled</c>): a collapsed table near the top of the report with the
/// columns Check, Result and Why. The rule findings still decide the gate; the block only presents them. Its summary uses the
/// <c>&lt;summary&gt;&lt;strong&gt;…&lt;/strong&gt;&lt;/summary&gt;</c> form that the fork comment publisher keeps. Every cell is folded to one line, cut to
/// <see cref="MaxCellLength"/> characters and escaped with <see cref="MarkdownText.EscapeTableCell"/>, so no cell can end its row or form a link, a mention or HTML.
/// The block never shows the pull request title or description.
/// </summary>
public static class PreMergeChecksMarkdown
{
    /// <summary>The longest cell, in characters before escaping; a longer text is cut and ends with an ellipsis.</summary>
    public const int MaxCellLength = 200;

    /// <summary>Appends the block when <paramref name="checks"/> has at least one row, with a blank line before it. Appends nothing otherwise.</summary>
    public static void AppendSection(List<string> lines, PreMergeCheckList? checks)
    {
        if (checks == null || checks.Checks.Count == 0)
            return;

        if (lines.Count > 0 && lines[^1].Length > 0)
            lines.Add("");
        lines.Add("<details>");
        lines.Add($"<summary><strong>{Summary(checks)}</strong></summary>");
        lines.Add("");
        lines.Add("| Check | Result | Why |");
        lines.Add("|-------|--------|-----|");
        foreach (var check in checks.Checks)
            lines.Add($"| {Cell(check.Name)} | {ResultText(check)} | {Cell(check.Why)} |");
        lines.Add("");
        lines.Add("</details>");
        lines.Add("");
    }

    /// <summary>The words of a row's result: pass, fail, warning or not run, and "pass (overridden)" for a check that a person overrode.</summary>
    public static string ResultText(PreMergeCheck check) => check.Overridden ? "pass (overridden)" : ResultText(check.Result);

    /// <summary>The words of a result: pass, fail, warning or not run.</summary>
    public static string ResultText(PreMergeCheckResult result) => result switch
    {
        PreMergeCheckResult.Pass => "pass",
        PreMergeCheckResult.Fail => "fail",
        PreMergeCheckResult.Warning => "warning",
        _ => "not run",
    };

    /// <summary>The summary line: "Pre-merge checks" and the counts by result, failures first, for example <c>Pre-merge checks (1 failed, 2 passed)</c>.</summary>
    public static string Summary(PreMergeCheckList checks)
    {
        int Count(PreMergeCheckResult r) => checks.Checks.Count(c => c.Result == r);
        var parts = new List<string>();
        void Add(int n, string one, string many)
        {
            if (n > 0)
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{n} {(n == 1 ? one : many)}"));
        }
        Add(Count(PreMergeCheckResult.Fail), "failed", "failed");
        Add(Count(PreMergeCheckResult.Warning), "warning", "warnings");
        Add(Count(PreMergeCheckResult.NotRun), "not run", "not run");
        Add(Count(PreMergeCheckResult.Pass), "passed", "passed");
        return $"Pre-merge checks ({string.Join(", ", parts)})";
    }

    /// <summary>A table cell: invisible characters go, control characters and white space fold to one space, the text is cut and then escaped.</summary>
    internal static string Cell(string? text)
    {
        var flat = Fold(TextNormaliser.StripInvisibleCharacters(text ?? ""));
        if (flat.Length > MaxCellLength)
            flat = flat[..(MaxCellLength - 1)].TrimEnd() + "…";
        return MarkdownText.EscapeTableCell(flat);
    }

    private static string Fold(string text)
    {
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
                sb.Append(' ');
            pendingSpace = false;
            sb.Append(c);
        }
        return sb.ToString();
    }
}
