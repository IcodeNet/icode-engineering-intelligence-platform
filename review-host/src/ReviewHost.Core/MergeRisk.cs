using System.Globalization;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>
/// The five merge risk levels, lowest first: how careful the merge of the reviewed commit should be. The level of a run is the highest that any rule gives
/// (<c>MergeRiskBuilder</c> in <c>ReviewHost.Plugins</c>).
/// </summary>
public enum MergeRiskLevel
{
    /// <summary>Nothing found: PR risk tier Low, no active finding above Info, and every pre-merge check passed or is off.</summary>
    Minimal = 0,
    /// <summary>A light review is enough: active Minor findings.</summary>
    Low = 1,
    /// <summary>A normal review is needed: PR risk tier Medium, an active Major finding that does not block, or a pre-merge check that warned or did not run.</summary>
    Moderate = 2,
    /// <summary>Merge only after a careful review: PR risk tier High, an active finding that blocks the gate, or a pre-merge check that failed.</summary>
    High = 3,
    /// <summary>Do not merge: an active secret, an active Blocker, or an active <c>EIP-Policy-Lock</c> finding.</summary>
    Critical = 4
}

/// <summary>One reason of the merge risk: a fixed code, such as <c>risk-tier-medium</c>, and its fixed sentence with counts. No pull request text reaches it.</summary>
public sealed record MergeRiskReason(string Code, string Text);

/// <summary>
/// The <c>MergeRisk</c> object of <c>run-summary.json</c> (schema 1.10): the level, the 40-character commit SHA it covers (the pull request head, or the merge
/// group head in a merge queue run; null when the run has no valid head commit) and every reason, highest level first. <c>report.md</c> and the pull request
/// comment show the level, the commit and the first <see cref="MergeRiskMarkdown.MaxReasonsShown"/> reasons. Null in <c>run-summary.json</c> when
/// <c>report.mergeRisk.enabled</c> is false.
/// </summary>
public sealed record MergeRiskSummary
{
    /// <summary><c>Critical</c>, <c>High</c>, <c>Moderate</c>, <c>Low</c> or <c>Minimal</c>.</summary>
    public required string Level { get; init; }
    public string? Sha { get; init; }
    public IReadOnlyList<MergeRiskReason> Reasons { get; init; } = [];
}

/// <summary>
/// What the run knows about its own result that is not a finding: whether the gate fails, and which of the reasons that fail a gating run apply, the
/// three policy reasons and a git failure (the same flags that <c>Program.cs</c> combines with <c>GateLogic.Passes</c> into <c>GatePassed</c>).
/// </summary>
public sealed record MergeRiskRunState(bool GateFails, bool RepositoryPolicyRefused = false, bool OrganisationPolicyFailed = false, bool LockViolationBlocks = false, bool GitFailed = false);

/// <summary>The fixed reason codes of <see cref="MergeRiskSummary.Reasons"/>. A reader treats a code it does not know as unknown, so a minor version can add codes.</summary>
public static class MergeRiskCodes
{
    /// <summary>The run fails for a policy reason that is not a finding: a refused repository policy, an organisation policy that cannot be used, or a lock violation under <c>lockViolation: block</c>.</summary>
    public const string GateFailedPolicy = "gate-failed-policy";
    /// <summary>The gate fails but no other rule gave High or Critical; a safety net so that the level never says less than the gate.</summary>
    public const string GateFailed = "gate-failed";
    public const string SecretFindings = "secret-findings";
    public const string BlockerFindings = "blocker-findings";
    public const string PolicyLockFindings = "policy-lock-findings";
    public const string RiskTierHigh = "risk-tier-high";
    public const string BlockingFindings = "blocking-findings";
    public const string CheckFailed = "check-failed";
    public const string RiskTierMedium = "risk-tier-medium";
    public const string MajorFindings = "major-findings";
    public const string CheckWarning = "check-warning";
    public const string CheckNotRun = "check-not-run";
    /// <summary>A pre-merge check passed because a person overrode it for this commit (<c>/eip override</c>). A Moderate reason: the check's findings are suppressed and do not count, and the line says so.</summary>
    public const string CheckOverridden = "check-overridden";
    public const string MinorFindings = "minor-findings";
    public const string RiskTierLow = "risk-tier-low";
    public const string NothingFound = "nothing-found";
    /// <summary>The PR risk check is off or did not finish, so the tier did not count. The line shows it as its own sentence, outside the numbered reasons.</summary>
    public const string RiskNotMeasured = "risk-not-measured";
}

/// <summary>
/// Writes the merge risk line of <c>report.md</c> (<c>report.mergeRisk.enabled</c>), between <see cref="StartMarker"/> and <see cref="EndMarker"/> so that the
/// pull request comment can show it right after its header. The line names the level with its place on the five-level scale ("level 3 of 5") and its plain meaning, the commit it covers (the short SHA, linked to
/// the full commit when the server and repository are known, otherwise followed by the full SHA) and the first <see cref="MaxReasonsShown"/> reasons.
/// Every word is fixed text, a level name, a count or a validated SHA, so nothing needs escaping.
/// </summary>
public static class MergeRiskMarkdown
{
    public const string StartMarker = "<!-- eip-merge-risk:start -->";
    public const string EndMarker = "<!-- eip-merge-risk:end -->";

    /// <summary>The reasons the line shows; the rest are in <c>run-summary.json</c> only.</summary>
    public const int MaxReasonsShown = 3;

    private static readonly Regex FullSha = new("^[0-9a-f]{40}\\z", RegexOptions.CultureInvariant);

    /// <summary>The plain meaning of each level, as the line shows it in brackets.</summary>
    public static string Meaning(string level) => level switch
    {
        nameof(MergeRiskLevel.Critical) => "do not merge",
        nameof(MergeRiskLevel.High) => "merge only after a careful review",
        nameof(MergeRiskLevel.Moderate) => "a normal review is needed",
        nameof(MergeRiskLevel.Low) => "a light review is enough",
        nameof(MergeRiskLevel.Minimal) => "nothing found",
        _ => "unknown level",
    };

    /// <summary>The number of levels on the merge risk scale, Minimal (level 1) to Critical (level 5).</summary>
    public const int LevelCount = 5;

    /// <summary>The place of a level on the scale, from 1 (Minimal) to <see cref="LevelCount"/> (Critical); null for a name that is not a level.</summary>
    public static int? LevelNumber(string level) =>
        Enum.TryParse<MergeRiskLevel>(level, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed) && parsed.ToString() == level ? (int)parsed + 1 : null;

    /// <summary>
    /// The bold head of the line: the level name and its place on the scale, such as <c>**Merge risk: Moderate (level 3 of 5)**</c>, then the plain meaning
    /// in brackets. A name that is not a level shows as <c>unknown</c>, with no place on the scale.
    /// </summary>
    public static string Headline(string level)
    {
        if (LevelNumber(level) is not { } number)
            return $"**Merge risk: unknown** ({Meaning("unknown")})";
        return string.Create(CultureInfo.InvariantCulture, $"**Merge risk: {level} (level {number} of {LevelCount})** ({Meaning(level)})");
    }

    /// <summary>True for a 40-character lower-case hexadecimal commit SHA.</summary>
    public static bool IsFullSha(string? sha) => sha != null && FullSha.IsMatch(sha);

    /// <summary>
    /// Appends the line between its markers, with a blank line after it, when <paramref name="risk"/> is set. <paramref name="commitUrlPrefix"/> ends with
    /// <c>/commit/</c> (the server and repository of the run); null writes the full SHA as text instead of a link.
    /// </summary>
    public static void AppendSection(List<string> lines, MergeRiskSummary? risk, string? commitUrlPrefix = null)
    {
        if (risk == null)
            return;
        lines.Add(StartMarker);
        lines.Add(Line(risk, commitUrlPrefix));
        lines.Add(EndMarker);
        lines.Add("");
    }

    /// <summary>The line itself, without the markers.</summary>
    public static string Line(MergeRiskSummary risk, string? commitUrlPrefix = null)
    {
        var text = Headline(risk.Level);
        if (IsFullSha(risk.Sha))
        {
            var sha = risk.Sha!;
            text += commitUrlPrefix != null
                ? $", for commit [`{sha[..7]}`]({commitUrlPrefix}{sha})"
                : $", for commit `{sha[..7]}` (full SHA `{sha}`)";
        }
        else
        {
            text += ", for an unknown commit (the run had no head commit SHA)";
        }
        text += ".";
        if (risk.Reasons.Any(r => r.Code == MergeRiskCodes.RiskNotMeasured))
            text += " PR risk was not measured.";
        var shown = risk.Reasons.Where(r => r.Code != MergeRiskCodes.RiskNotMeasured).Take(MaxReasonsShown).ToList();
        if (shown.Count > 0)
            text += " Why: " + string.Join(" ", shown.Select((r, i) => string.Create(CultureInfo.InvariantCulture, $"{i + 1}. {r.Text}")));
        return text;
    }
}
