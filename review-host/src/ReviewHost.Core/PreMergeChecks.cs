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

/// <summary>One row of the "Pre-merge checks" block: the check, its result and one short sentence that says why.</summary>
public sealed record PreMergeCheck(string Name, PreMergeCheckResult Result, string Why);

/// <summary>The rows of the "Pre-merge checks" block, one per enabled <c>prHygiene</c> rule, in the order title, description, linked work item, linked issue.</summary>
public sealed record PreMergeCheckList(IReadOnlyList<PreMergeCheck> Checks);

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
            lines.Add($"| {Cell(check.Name)} | {ResultText(check.Result)} | {Cell(check.Why)} |");
        lines.Add("");
        lines.Add("</details>");
        lines.Add("");
    }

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
