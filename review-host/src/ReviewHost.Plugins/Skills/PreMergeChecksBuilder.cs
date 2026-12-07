// Pre-merge checks: one row per enabled prHygiene rule for the "Pre-merge checks" block of report.md. Display-only: the rule findings decide the gate.

using System.Collections.Generic;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Builds the rows of the "Pre-merge checks" block from the <c>prHygiene</c> policy section, the findings of the run, the PrHygiene plugin outcome and the gate.
/// A rule that is off has no row; with no rule on there is no block. Each row's reason is a fixed sentence chosen by finding id and the rule settings, so no
/// text of the pull request (title or description) and no finding message reaches the block. Fail and warning use <see cref="GateLogic.Blocks"/>, the test of the gate.
/// </summary>
public static class PreMergeChecksBuilder
{
    /// <summary>Check name of <c>prHygiene.title</c>.</summary>
    public const string TitleCheck = "PR title";
    /// <summary>Check name of <c>prHygiene.description</c>.</summary>
    public const string DescriptionCheck = "PR description";
    /// <summary>Check name of <c>prHygiene.linkedWorkItem</c>.</summary>
    public const string WorkItemCheck = "Linked work item";

    private const string WorkItemPassWhy = "The title or description references an issue or work item.";

    /// <summary>
    /// The rows, or null when no <c>prHygiene</c> rule is on. <paramref name="findings"/> are every finding of the run, suppressed ones included.
    /// <paramref name="prTitle"/> only tells whether the run had pull request text; it is never shown. <paramref name="pluginStatus"/> is the PrHygiene plugin
    /// outcome (<c>success</c>, <c>failure</c> or <c>timeout</c>), or null when the plugin did not run (for example <c>plugins.enabled</c> turns it off).
    /// </summary>
    public static PreMergeCheckList? Build(
        PrHygieneConfig config,
        IReadOnlyList<Finding> findings,
        string? prTitle,
        string? pluginStatus,
        GateConfig gate,
        IReadOnlySet<string>? advisoryOnlyPluginNames = null)
    {
        if (!config.AnyEnabled)
            return null;

        var notRun = NotRunReason(prTitle, pluginStatus);
        var checks = new List<PreMergeCheck>();
        if (config.Title.Enabled)
            checks.Add(Check(TitleCheck, PrHygieneSkill.TitleRule, TitlePassWhy(config.Title), notRun, findings, gate, advisoryOnlyPluginNames));
        if (config.Description.Enabled)
            checks.Add(Check(DescriptionCheck, PrHygieneSkill.DescriptionRule, DescriptionPassWhy(config.Description), notRun, findings, gate, advisoryOnlyPluginNames));
        if (config.LinkedWorkItem.Enabled)
            checks.Add(Check(WorkItemCheck, PrHygieneSkill.WorkItemRule, WorkItemPassWhy, notRun, findings, gate, advisoryOnlyPluginNames));
        return new PreMergeCheckList(checks);
    }

    /// <summary>
    /// The <c>PreMergeChecks</c> object of <c>run-summary.json</c>: every pre-merge check, off ones included, in the order title, description, linked work item,
    /// with the same result and reason as the row of the "Pre-merge checks" block, and <paramref name="checkRunsEnabled"/> (<c>report.checkRuns.enabled</c>).
    /// It does not depend on <c>report.preMergeChecks.enabled</c>. The arguments are those of <see cref="Build"/>.
    /// </summary>
    public static PreMergeChecksSummary BuildSummary(
        PrHygieneConfig config,
        IReadOnlyList<Finding> findings,
        string? prTitle,
        string? pluginStatus,
        GateConfig gate,
        bool checkRunsEnabled,
        IReadOnlySet<string>? advisoryOnlyPluginNames = null)
    {
        var notRun = NotRunReason(prTitle, pluginStatus);
        PreMergeCheckEntry Entry(string id, string title, bool enabled, PrCheckMode mode, string rule, string passWhy)
        {
            if (!enabled)
                return new PreMergeCheckEntry(id, title, PreMergeCheckCodes.ModeOff, PreMergeCheckCodes.ResultOff, PreMergeCheckCodes.OffReason);
            var row = Check(title, rule, passWhy, notRun, findings, gate, advisoryOnlyPluginNames);
            return new PreMergeCheckEntry(id, title, PreMergeCheckCodes.Mode(mode), PreMergeCheckCodes.Result(row.Result), row.Why);
        }

        return new PreMergeChecksSummary
        {
            CheckRunsEnabled = checkRunsEnabled,
            Checks =
            [
                Entry(PreMergeCheckCodes.TitleId, TitleCheck, config.Title.Enabled, config.Title.Mode, PrHygieneSkill.TitleRule, TitlePassWhy(config.Title)),
                Entry(PreMergeCheckCodes.DescriptionId, DescriptionCheck, config.Description.Enabled, config.Description.Mode, PrHygieneSkill.DescriptionRule, DescriptionPassWhy(config.Description)),
                Entry(PreMergeCheckCodes.LinkedWorkItemId, WorkItemCheck, config.LinkedWorkItem.Enabled, config.LinkedWorkItem.Mode, PrHygieneSkill.WorkItemRule, WorkItemPassWhy),
            ]
        };
    }

    /// <summary>Why every rule did not run, or null when the rules ran.</summary>
    internal static string? NotRunReason(string? prTitle, string? pluginStatus)
    {
        if (pluginStatus == null)
            return "The PrHygiene check did not run, so the rule was not evaluated.";
        if (pluginStatus == "timeout")
            return "The PrHygiene check timed out, so the rule was not evaluated.";
        if (pluginStatus != "success")
            return "The PrHygiene check failed, so the rule was not evaluated.";
        if (string.IsNullOrWhiteSpace(prTitle))
            return "No pull request title was available, so the rule did not run.";
        return null;
    }

    private static PreMergeCheck Check(string name, string rule, string passWhy, string? notRun, IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisory)
    {
        if (notRun != null)
            return new PreMergeCheck(name, PreMergeCheckResult.NotRun, notRun);

        var own = findings.Where(f => f.Rule == rule && (f.SourcePlugin == null || f.SourcePlugin == PrHygieneSkill.PluginName)).ToList();
        if (own.Count == 0)
            return new PreMergeCheck(name, PreMergeCheckResult.Pass, passWhy);

        var active = own.Where(f => !f.IsSuppressed).ToList();
        if (active.Any(f => GateLogic.Blocks(f, gate, advisory)))
            return new PreMergeCheck(name, PreMergeCheckResult.Fail, Reasons(active) + ", so it blocks the merge.");
        if (active.Count > 0)
            return new PreMergeCheck(name, PreMergeCheckResult.Warning, Reasons(active) + ", but it does not block the merge.");
        return new PreMergeCheck(name, PreMergeCheckResult.Warning, Reasons(own) + ", but the finding is suppressed.");
    }

    /// <summary>The fixed reasons of the findings, joined with "and": one per finding id, the missing required lines counted.</summary>
    internal static string Reasons(IReadOnlyList<Finding> findings)
    {
        var reasons = new List<string>();
        foreach (var id in findings.Select(f => f.Id).Distinct())
        {
            var count = findings.Count(f => f.Id == id);
            reasons.Add(id switch
            {
                PrHygieneSkill.TitleTooShortId => "the title is shorter than the policy minimum",
                PrHygieneSkill.TitlePatternId => "the title does not match the policy title pattern",
                PrHygieneSkill.DescriptionEmptyId => "the description is empty",
                PrHygieneSkill.DescriptionTooShortId => "the description is shorter than the policy minimum",
                PrHygieneSkill.DescriptionMissingLineId => count == 1 ? "the description lacks 1 required line" : $"the description lacks {count} required lines",
                PrHygieneSkill.NoWorkItemId => "no issue or work item is referenced",
                _ => "the rule reported a problem",
            });
        }
        var text = string.Join(" and ", reasons.Distinct());
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string TitlePassWhy(PrTitleRule rule) => (rule.MinLength > 0, rule.Pattern != null) switch
    {
        (true, true) => "The title meets the policy minimum length and matches the title pattern.",
        (true, false) => "The title meets the policy minimum length.",
        (false, true) => "The title matches the policy title pattern.",
        _ => "The rule sets no minimum length or pattern, so nothing failed.",
    };

    private static string DescriptionPassWhy(PrDescriptionRule rule) => (rule.MinLength > 0, rule.RequiredLines.Count > 0) switch
    {
        (true, true) => "The description meets the policy minimum length and holds every required line.",
        (true, false) => "The description meets the policy minimum length.",
        (false, true) => "The description is not empty and holds every required line.",
        _ => "The description is not empty.",
    };
}
