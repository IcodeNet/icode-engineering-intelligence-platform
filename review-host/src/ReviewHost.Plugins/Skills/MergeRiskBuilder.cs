// Merge risk: one level from Minimal to Critical for the reviewed commit, with fixed reasons. Display and outputs only: it never changes a finding or the gate.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Works out the merge risk of a run from its findings, the gate, the PR risk tier and the pre-merge checks. The level is the highest that any rule gives:
/// <list type="bullet">
/// <item><b>Critical:</b> an active secret finding (<see cref="SecretFindings.IsSecret"/>), an active <c>Blocker</c> finding, or an active
/// <c>EIP-Policy-Lock</c> finding (present only when the organisation policy sets <c>lockViolation: block</c>).</item>
/// <item><b>High:</b> PR risk tier <c>High</c>, an active finding that blocks the gate (<see cref="GateLogic.Blocks"/>), or a pre-merge check that failed.</item>
/// <item><b>Moderate:</b> PR risk tier <c>Medium</c>, an active <c>Major</c> finding that does not block, or a pre-merge check that gave a warning or is on but did not run.</item>
/// <item><b>Low:</b> active <c>Minor</c> findings.</item>
/// <item><b>Minimal:</b> none of the above.</item>
/// </list>
/// Not counted: suppressed and dismissed findings, AI findings (advisory only), <c>EIP-Config</c> findings, and the PrHygiene findings, which count through
/// their pre-merge check instead. Each other finding counts once, under the first of these that applies: secret, Blocker, policy lock, blocks the gate,
/// Major, Minor. The PR risk tier counts only when PR risk was measured (the check is on and finished). Reasons are sorted by level, highest first, then
/// in the order above; every reason is a fixed sentence with counts.
/// </summary>
public static class MergeRiskBuilder
{
    private sealed record Ranked(MergeRiskLevel Level, int Order, MergeRiskReason Reason);

    /// <summary>
    /// Builds the merge risk. <paramref name="findings"/> are every finding of the run, suppressed ones included. <paramref name="prRisk"/> is the PR risk
    /// summary of the run and <paramref name="prRiskMeasured"/> says whether it counts (false when the PR risk check is off, failed or timed out).
    /// <paramref name="preMergeChecks"/> is the <c>PreMergeChecks</c> object of <c>run-summary.json</c>. <paramref name="headSha"/> is the commit the level
    /// covers; a value that is not a 40-character lower-case SHA gives a null <see cref="MergeRiskSummary.Sha"/>.
    /// </summary>
    public static MergeRiskSummary Build(
        IReadOnlyList<Finding> findings,
        GateConfig gate,
        IReadOnlySet<string>? advisoryOnlyPluginNames,
        PrRiskMetricsSummary? prRisk,
        bool prRiskMeasured,
        PreMergeChecksSummary? preMergeChecks,
        string? headSha,
        MergeRiskRunState? runState = null,
        OverrideEvaluation? overrides = null)
    {
        var reasons = new List<Ranked>();
        var state = runState ?? new MergeRiskRunState(!GateLogic.Passes(findings, gate, advisoryOnlyPluginNames));
        AddRunReasons(reasons, state);
        AddFindingReasons(reasons, findings, gate, advisoryOnlyPluginNames);
        if (prRiskMeasured && prRisk != null)
            AddTierReason(reasons, prRisk);
        AddCheckReasons(reasons, preMergeChecks?.Checks ?? [], findings);
        var overriddenAny = AddOverrideReasons(reasons, preMergeChecks?.Checks ?? [], overrides);
        // A failed gate always gives at least High, so merge-risk and gate-passed never disagree.
        if (state.GateFails && reasons.All(r => r.Level < MergeRiskLevel.High))
            Add(reasons, MergeRiskLevel.High, 2, MergeRiskCodes.GateFailed, "The merge gate fails.");

        var level = reasons.Count == 0 ? MergeRiskLevel.Minimal : reasons.Max(r => r.Level);
        if (level == MergeRiskLevel.Minimal && !overriddenAny)
            Add(reasons, MergeRiskLevel.Minimal, 1, MergeRiskCodes.NothingFound, "No active finding above Info, and every pre-merge check passed or is off.");

        var ordered = reasons
            .OrderByDescending(r => r.Level)
            .ThenBy(r => r.Order)
            .Select(r => r.Reason)
            .ToList();
        if (!prRiskMeasured)
            ordered.Add(new MergeRiskReason(MergeRiskCodes.RiskNotMeasured, "PR risk was not measured, because the PR risk check is off or did not finish."));

        return new MergeRiskSummary
        {
            Level = level.ToString(),
            Sha = MergeRiskMarkdown.IsFullSha(headSha?.Trim()) ? headSha!.Trim() : null,
            Reasons = ordered
        };
    }

    private static void Add(List<Ranked> reasons, MergeRiskLevel level, int order, string code, string text) =>
        reasons.Add(new Ranked(level, order, new MergeRiskReason(code, text)));

    /// <summary>The run reason: the gate fails for a policy reason that is not a finding. Each reason that applies is named in the one sentence.</summary>
    private static void AddRunReasons(List<Ranked> reasons, MergeRiskRunState state)
    {
        var why = new List<string>();
        if (state.RepositoryPolicyRefused)
            why.Add("the repository policy file was refused");
        if (state.OrganisationPolicyFailed)
            why.Add("the organisation policy could not be used");
        if (state.LockViolationBlocks)
            why.Add("the repository policy changes a setting that the organisation policy locks, and the organisation policy sets lockViolation: block");
        if (state.GitFailed)
            why.Add("git could not read the change, so no check saw the pull request");
        if (why.Count > 0)
            Add(reasons, MergeRiskLevel.Critical, -1, MergeRiskCodes.GateFailedPolicy, $"The merge gate fails because {string.Join(", and ", why)}.");
    }

    /// <summary>The finding reasons: each counted finding goes to the first bucket that applies, and each bucket with findings adds one reason.</summary>
    private static void AddFindingReasons(List<Ranked> reasons, IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisoryOnlyPluginNames)
    {
        var counts = new Dictionary<string, int>(System.StringComparer.Ordinal);
        foreach (var f in findings.Where(Counts))
        {
            if (Bucket(f, gate, advisoryOnlyPluginNames) is { } code)
                counts[code] = counts.GetValueOrDefault(code) + 1;
        }

        void AddCount(MergeRiskLevel level, int order, string code, string one, string many, string end)
        {
            if (counts.TryGetValue(code, out var n))
                Add(reasons, level, order, code, Count(n, one, many) + end);
        }

        AddCount(MergeRiskLevel.Critical, 0, MergeRiskCodes.SecretFindings, "active secret finding", "active secret findings", ".");
        AddCount(MergeRiskLevel.Critical, 1, MergeRiskCodes.BlockerFindings, "active Blocker finding", "active Blocker findings", ".");
        AddCount(MergeRiskLevel.Critical, 2, MergeRiskCodes.PolicyLockFindings, "active EIP-Policy-Lock finding", "active EIP-Policy-Lock findings",
            ": the repository policy changes a setting that the organisation policy locks.");
        AddCount(MergeRiskLevel.High, 1, MergeRiskCodes.BlockingFindings, "active finding blocks", "active findings block", " the merge gate.");
        AddCount(MergeRiskLevel.Moderate, 1, MergeRiskCodes.MajorFindings, "active Major finding does", "active Major findings do", " not block the merge gate.");
        AddCount(MergeRiskLevel.Low, 0, MergeRiskCodes.MinorFindings, "active Minor finding", "active Minor findings", ".");
    }

    /// <summary>The reason code a counted finding goes to, the first that applies, or null for an Info finding that does not block.</summary>
    private static string? Bucket(Finding f, GateConfig gate, IReadOnlySet<string>? advisoryOnlyPluginNames)
    {
        if (SecretFindings.IsSecret(f))
            return MergeRiskCodes.SecretFindings;
        if (f.Severity == Severity.Blocker)
            return MergeRiskCodes.BlockerFindings;
        if (f.Rule == OrgPolicyLayer.LockViolationRule)
            return MergeRiskCodes.PolicyLockFindings;
        if (GateLogic.Blocks(f, gate, advisoryOnlyPluginNames))
            return MergeRiskCodes.BlockingFindings;
        return f.Severity switch
        {
            Severity.Major => MergeRiskCodes.MajorFindings,
            Severity.Minor => MergeRiskCodes.MinorFindings,
            _ => null,
        };
    }

    /// <summary>The tier reason: High gives High, Medium gives Moderate, and Low is a Minimal reason that only explains.</summary>
    private static void AddTierReason(List<Ranked> reasons, PrRiskMetricsSummary prRisk)
    {
        var (level, code) = prRisk.RiskTier switch
        {
            "High" => (MergeRiskLevel.High, MergeRiskCodes.RiskTierHigh),
            "Medium" => (MergeRiskLevel.Moderate, MergeRiskCodes.RiskTierMedium),
            "Low" => (MergeRiskLevel.Minimal, MergeRiskCodes.RiskTierLow),
            _ => (MergeRiskLevel.Minimal, (string?)null),
        };
        if (code != null)
            Add(reasons, level, 0, code, TierText(prRisk));
    }

    /// <summary>
    /// The pre-merge check reasons, in the order of the checks. Order 10 and up keeps them after the findings of the same level. A warning whose findings
    /// are all suppressed counts as a pass, because suppressed findings do not count.
    /// </summary>
    private static void AddCheckReasons(List<Ranked> reasons, IReadOnlyList<PreMergeCheckEntry> checks, IReadOnlyList<Finding> findings)
    {
        for (var i = 0; i < checks.Count; i++)
        {
            var name = CheckName(checks[i]);
            var result = checks[i].Result == PreMergeCheckCodes.ResultWarning && !HasActiveFinding(findings, checks[i].Id)
                ? PreMergeCheckCodes.ResultPass
                : checks[i].Result;
            switch (result)
            {
                case PreMergeCheckCodes.ResultFail:
                    Add(reasons, MergeRiskLevel.High, 10 + i, MergeRiskCodes.CheckFailed, $"The {name} check failed, so it blocks the merge.");
                    break;
                case PreMergeCheckCodes.ResultWarning:
                    Add(reasons, MergeRiskLevel.Moderate, 10 + i, MergeRiskCodes.CheckWarning, $"The {name} check gave a warning.");
                    break;
                case PreMergeCheckCodes.ResultNotRun:
                    Add(reasons, MergeRiskLevel.Moderate, 20 + i, MergeRiskCodes.CheckNotRun, $"The {name} check did not run, so it decided nothing.");
                    break;
            }
        }
    }

    /// <summary>
    /// One Moderate reason (so an override never lets the auto-merge recipe, which merges at Minimal or Low, merge unattended) for each check that a person overrode for this commit (<c>/eip override</c>) and that gave a pass because of it: "The scope check was overridden by &lt;login&gt;.".
    /// An override does not raise the level, because its findings are suppressed and do not count, but the line must say that the check passed by a person's decision. Returns
    /// whether any reason was added, so that the "nothing found" reason, which says every check passed, is not added next to it.
    /// </summary>
    private static bool AddOverrideReasons(List<Ranked> reasons, IReadOnlyList<PreMergeCheckEntry> checks, OverrideEvaluation? overrides)
    {
        if (overrides == null)
            return false;
        var applied = overrides.AppliedByCheck;
        var any = false;
        for (var i = 0; i < checks.Count; i++)
        {
            if (checks[i].Result != PreMergeCheckCodes.ResultPass || !applied.TryGetValue(checks[i].Id, out var entry)
                || checks[i].Reason != PrOverrides.OverriddenWhy(entry))
                continue;
            Add(reasons, MergeRiskLevel.Moderate, 30 + i, MergeRiskCodes.CheckOverridden, $"The {CheckName(checks[i])} check was overridden by {entry.By}.");
            any = true;
        }
        return any;
    }

    /// <summary>True when the check has at least one finding that is not suppressed; a check id this version does not know is treated as having one.</summary>
    private static bool HasActiveFinding(IReadOnlyList<Finding> findings, string checkId)
    {
        var rule = checkId switch
        {
            PreMergeCheckCodes.TitleId => PrHygieneSkill.TitleRule,
            PreMergeCheckCodes.DescriptionId => PrHygieneSkill.DescriptionRule,
            PreMergeCheckCodes.LinkedWorkItemId => PrHygieneSkill.WorkItemRule,
            PreMergeCheckCodes.LinkedIssueId => PrHygieneSkill.LinkedIssueRule,
            PreMergeCheckCodes.ScopeId => PrHygieneSkill.ScopeRule,
            PreMergeCheckCodes.DocstringsId => PrHygieneSkill.DocstringsRule,
            _ => null,
        };
        return rule == null || findings.Any(f => !f.IsSuppressed && f.Rule == rule && (f.SourcePlugin == null || f.SourcePlugin == PrHygieneSkill.PluginName));
    }

    /// <summary>
    /// True when a finding counts towards the merge risk: it is active, it is not an AI finding, not an <c>EIP-Config</c> note and not a PrHygiene finding
    /// (which counts through its pre-merge check).
    /// </summary>
    internal static bool Counts(Finding f) =>
        !f.IsSuppressed
        && !AIPluginNames.IsAIPlugin(f.SourcePlugin)
        && f.Rule != GateLogic.ConfigurationRule
        && f.SourcePlugin != PrHygieneSkill.PluginName;

    /// <summary>
    /// The tier sentence, naming where the tier comes from: the risk score from 0 to 100 (High from 85, Medium from 60) or, without a score, the count of
    /// active PR risk findings (High from 4, Medium from 2).
    /// </summary>
    internal static string TierText(PrRiskMetricsSummary prRisk) => prRisk.RiskScore is { } score
        ? string.Create(CultureInfo.InvariantCulture, $"PR risk tier is {prRisk.RiskTier} (score {score} of 100).")
        : string.Create(CultureInfo.InvariantCulture, $"PR risk tier is {prRisk.RiskTier} ({Count(prRisk.ActivePrRiskFindings, "PR risk finding", "PR risk findings")}; no score).");

    /// <summary>The check's name in a sentence: "PR title", "PR description", "linked work item".</summary>
    private static string CheckName(PreMergeCheckEntry check)
    {
        var title = check.Title;
        if (string.IsNullOrEmpty(title))
            return check.Id;
        return title.StartsWith("PR ", System.StringComparison.Ordinal) ? title : char.ToLowerInvariant(title[0]) + title[1..];
    }

    private static string Count(int n, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{n} {(n == 1 ? one : many)}");
}
