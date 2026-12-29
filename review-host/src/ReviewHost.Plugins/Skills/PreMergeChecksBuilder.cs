// Pre-merge checks: one row per enabled prHygiene rule for the "Pre-merge checks" block of report.md. Display-only: the rule findings decide the gate.

using System;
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
    /// <summary>Check name of <c>prHygiene.linkedIssue</c>.</summary>
    public const string LinkedIssueStateCheck = "Linked issue state";
    /// <summary>Check name of <c>prHygiene.scope</c>.</summary>
    public const string ScopeCheck = "Changes in scope";
    /// <summary>Check name of <c>prHygiene.docstrings</c>.</summary>
    public const string DocstringsCheck = "Docstring coverage";
    /// <summary>The "Why" of the linked issue row when no finding was raised but at least one linked issue could not be read.</summary>
    public const string LinkedIssueUndecidedWhy = "The issue could not be read, so the check did not decide.";

    private const string WorkItemPassWhy = "The title or description references an issue or work item.";

    /// <summary>
    /// The rows, or null when no <c>prHygiene</c> rule is on. <paramref name="findings"/> are every finding of the run, suppressed ones included.
    /// <paramref name="prTitle"/> only tells whether the run had pull request text; it is never shown. <paramref name="pluginStatus"/> is the PrHygiene plugin
    /// outcome (<c>success</c>, <c>failure</c> or <c>timeout</c>), or null when the plugin did not run (for example <c>plugins.enabled</c> turns it off).
    /// <paramref name="linkedIssues"/> is what the host read for the linked issue rule; when the rule raised no finding and an issue was not read, its row is not run.
    /// <paramref name="descriptionTemplateChecked"/> is true when <c>prHygiene.description.template</c> is on and the effective pull request template was found with at least one required section, so the
    /// description row of a passing check says that the required sections were filled in; without a template the row keeps its other reasons.
    /// <paramref name="scopeState"/> is whether the scope check could decide (<see cref="PrScopeCheck.Declare"/>); null counts as <see cref="PrScopeState.Declared"/>.
    /// <paramref name="docstrings"/> is the docstring coverage the host measured (<see cref="DocstringCoverageCheck.Measure"/>); null makes the docstrings row not run.
    /// </summary>
    public static PreMergeCheckList? Build(
        PrHygieneConfig config,
        IReadOnlyList<Finding> findings,
        string? prTitle,
        string? pluginStatus,
        GateConfig gate,
        IReadOnlySet<string>? advisoryOnlyPluginNames = null,
        LinkedIssueLookup? linkedIssues = null,
        bool descriptionTemplateChecked = false,
        PrScopeState? scopeState = null,
        OverrideEvaluation? overrides = null,
        DocstringCoverage? docstrings = null)
    {
        if (!config.AnyEnabled)
            return null;

        var notRun = NotRunReason(prTitle, pluginStatus);
        var checks = new List<PreMergeCheck>();
        if (config.Title.Enabled)
            checks.Add(WithOverride(Check(TitleCheck, PrHygieneSkill.TitleRule, TitlePassWhy(config.Title), notRun, findings, gate, advisoryOnlyPluginNames), PreMergeCheckCodes.TitleId, PrHygieneSkill.TitleRule, findings, overrides));
        if (config.Description.Enabled)
            checks.Add(WithOverride(Check(DescriptionCheck, PrHygieneSkill.DescriptionRule, DescriptionPassWhy(config.Description, descriptionTemplateChecked), notRun, findings, gate, advisoryOnlyPluginNames), PreMergeCheckCodes.DescriptionId, PrHygieneSkill.DescriptionRule, findings, overrides));
        if (config.LinkedWorkItem.Enabled)
            checks.Add(WithOverride(Check(WorkItemCheck, PrHygieneSkill.WorkItemRule, WorkItemPassWhy, notRun, findings, gate, advisoryOnlyPluginNames), PreMergeCheckCodes.LinkedWorkItemId, PrHygieneSkill.WorkItemRule, findings, overrides));
        if (config.LinkedIssue.Enabled)
            checks.Add(WithOverride(LinkedIssueRow(notRun, findings, gate, advisoryOnlyPluginNames, linkedIssues), PreMergeCheckCodes.LinkedIssueId, PrHygieneSkill.LinkedIssueRule, findings, overrides));
        if (config.Scope.Enabled)
            checks.Add(WithOverride(ScopeRow(config.Scope, notRun, findings, gate, advisoryOnlyPluginNames, scopeState), PreMergeCheckCodes.ScopeId, PrHygieneSkill.ScopeRule, findings, overrides));
        if (config.Docstrings.Enabled)
            checks.Add(WithOverride(DocstringsRow(config.Docstrings, notRun, findings, gate, advisoryOnlyPluginNames, docstrings), PreMergeCheckCodes.DocstringsId, PrHygieneSkill.DocstringsRule, findings, overrides));
        return new PreMergeCheckList(checks);
    }

    /// <summary>
    /// The row of the docstring check. A coverage that was not measured is <see cref="PreMergeCheckResult.NotRun"/>, and no changed function is a pass, each with a
    /// fixed sentence; otherwise the row follows the finding like every other row, and its sentence gives the counts and the policy minimum. A one-pull-request override is applied to it by <see cref="WithOverride"/>, as to every other row.
    /// When the file cap left changed files unread (<see cref="DocstringCoverage.Capped"/>), a row that would pass is not run with
    /// <see cref="DocstringCoverageCheck.CappedWhy"/>, as the linked issue row is when an issue was not read: the check did not see the whole change, so it must
    /// not say pass, and merge risk counts it as a check that did not run. A warning or a failure from the files it read stands.
    /// </summary>
    private static PreMergeCheck DocstringsRow(PrDocstringsRule rule, string? notRun, IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisory, DocstringCoverage? coverage)
    {
        if (notRun != null)
            return new PreMergeCheck(DocstringsCheck, PreMergeCheckResult.NotRun, notRun);
        if (coverage is not { State: not DocstringCoverageState.NotMeasured })
            return new PreMergeCheck(DocstringsCheck, PreMergeCheckResult.NotRun, DocstringCoverageCheck.NotMeasuredWhy);
        var row = coverage.State == DocstringCoverageState.NoFunctions
            ? new PreMergeCheck(DocstringsCheck, PreMergeCheckResult.Pass, DocstringCoverageCheck.NoFunctionsWhy)
            : Check(DocstringsCheck, PrHygieneSkill.DocstringsRule, DocstringCoverageCheck.PassWhy(coverage, rule.MinCoverage), null, findings, gate, advisory,
                _ => DocstringCoverageCheck.BelowWhy(coverage, rule.MinCoverage));
        return coverage.Capped && row.Result == PreMergeCheckResult.Pass
            ? new PreMergeCheck(DocstringsCheck, PreMergeCheckResult.NotRun, DocstringCoverageCheck.CappedWhy)
            : row;
    }

    /// <summary>
    /// The row of the scope check. When the check could not decide it is <see cref="PreMergeCheckResult.NotRun"/> with a fixed sentence: the policy defines no areas,
    /// or the pull request declares no scope and <c>requireDeclared</c> is false. Otherwise it follows the findings like every other row.
    /// </summary>
    private static PreMergeCheck ScopeRow(PrScopeRule rule, string? notRun, IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisory, PrScopeState? state)
    {
        var row = Check(ScopeCheck, PrHygieneSkill.ScopeRule, PrScopeCheck.PassWhy, notRun, findings, gate, advisory);
        if (row.Result != PreMergeCheckResult.Pass)
            return row;
        return state switch
        {
            PrScopeState.NoAreas => new PreMergeCheck(ScopeCheck, PreMergeCheckResult.NotRun, PrScopeCheck.NoAreasWhy),
            PrScopeState.NoneDeclared when !rule.RequireDeclared => new PreMergeCheck(ScopeCheck, PreMergeCheckResult.NotRun, PrScopeCheck.NoneDeclaredWhy),
            _ => row
        };
    }

    /// <summary>
    /// The row of the linked issue check. With no finding, a linked issue that was not read (or no lookup by the host at all) makes the row
    /// <see cref="PreMergeCheckResult.NotRun"/> with <see cref="LinkedIssueUndecidedWhy"/>: the check did not decide, so the row must not say pass.
    /// </summary>
    private static PreMergeCheck LinkedIssueRow(string? notRun, IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisory, LinkedIssueLookup? linkedIssues)
    {
        var row = Check(LinkedIssueStateCheck, PrHygieneSkill.LinkedIssueRule, LinkedIssuePassWhy(linkedIssues), notRun, findings, gate, advisory);
        if (row.Result == PreMergeCheckResult.Pass && (linkedIssues == null || linkedIssues.AnyUndecided))
            return new PreMergeCheck(LinkedIssueStateCheck, PreMergeCheckResult.NotRun, LinkedIssueUndecidedWhy);
        return row;
    }

    private static string LinkedIssuePassWhy(LinkedIssueLookup? lookup) =>
        lookup is { TotalReferences: 0 }
            ? "The pull request closes no issue, and the policy does not require a closing reference."
            : "Every linked issue was read and meets the policy.";

    /// <summary>
    /// The <c>PreMergeChecks</c> object of <c>run-summary.json</c>: every pre-merge check, off ones included, in the order title, description, linked work item,
    /// linked issue, scope, docstrings, with the same result and reason as the row of the "Pre-merge checks" block, and <paramref name="checkRunsEnabled"/> (<c>report.checkRuns.enabled</c>).
    /// It does not depend on <c>report.preMergeChecks.enabled</c>. The arguments are those of <see cref="Build"/>.
    /// </summary>
    public static PreMergeChecksSummary BuildSummary(
        PrHygieneConfig config,
        IReadOnlyList<Finding> findings,
        string? prTitle,
        string? pluginStatus,
        GateConfig gate,
        bool checkRunsEnabled,
        IReadOnlySet<string>? advisoryOnlyPluginNames = null,
        LinkedIssueLookup? linkedIssues = null,
        bool descriptionTemplateChecked = false,
        PrScopeState? scopeState = null,
        OverrideEvaluation? overrides = null,
        DocstringCoverage? docstrings = null)
    {
        var notRun = NotRunReason(prTitle, pluginStatus);
        PreMergeCheckEntry Entry(string id, string title, bool enabled, PrCheckMode mode, string rule, string passWhy)
        {
            if (!enabled)
                return new PreMergeCheckEntry(id, title, PreMergeCheckCodes.ModeOff, PreMergeCheckCodes.ResultOff, PreMergeCheckCodes.OffReason);
            var row = WithOverride(Check(title, rule, passWhy, notRun, findings, gate, advisoryOnlyPluginNames), id, rule, findings, overrides);
            return new PreMergeCheckEntry(id, title, PreMergeCheckCodes.Mode(mode), PreMergeCheckCodes.Result(row.Result), row.Why);
        }

        PreMergeCheckEntry LinkedIssueEntry()
        {
            if (!config.LinkedIssue.Enabled)
                return new PreMergeCheckEntry(PreMergeCheckCodes.LinkedIssueId, LinkedIssueStateCheck, PreMergeCheckCodes.ModeOff, PreMergeCheckCodes.ResultOff, PreMergeCheckCodes.OffReason);
            var row = WithOverride(LinkedIssueRow(notRun, findings, gate, advisoryOnlyPluginNames, linkedIssues), PreMergeCheckCodes.LinkedIssueId, PrHygieneSkill.LinkedIssueRule, findings, overrides);
            return new PreMergeCheckEntry(PreMergeCheckCodes.LinkedIssueId, LinkedIssueStateCheck, PreMergeCheckCodes.Mode(config.LinkedIssue.Mode), PreMergeCheckCodes.Result(row.Result), row.Why);
        }

        PreMergeCheckEntry ScopeEntry()
        {
            if (!config.Scope.Enabled)
                return new PreMergeCheckEntry(PreMergeCheckCodes.ScopeId, ScopeCheck, PreMergeCheckCodes.ModeOff, PreMergeCheckCodes.ResultOff, PreMergeCheckCodes.OffReason);
            var row = WithOverride(ScopeRow(config.Scope, notRun, findings, gate, advisoryOnlyPluginNames, scopeState), PreMergeCheckCodes.ScopeId, PrHygieneSkill.ScopeRule, findings, overrides);
            return new PreMergeCheckEntry(PreMergeCheckCodes.ScopeId, ScopeCheck, PreMergeCheckCodes.Mode(config.Scope.Mode), PreMergeCheckCodes.Result(row.Result), row.Why);
        }

        PreMergeCheckEntry DocstringsEntry()
        {
            if (!config.Docstrings.Enabled)
                return new PreMergeCheckEntry(PreMergeCheckCodes.DocstringsId, DocstringsCheck, PreMergeCheckCodes.ModeOff, PreMergeCheckCodes.ResultOff, PreMergeCheckCodes.OffReason);
            var row = WithOverride(DocstringsRow(config.Docstrings, notRun, findings, gate, advisoryOnlyPluginNames, docstrings), PreMergeCheckCodes.DocstringsId, PrHygieneSkill.DocstringsRule, findings, overrides);
            return new PreMergeCheckEntry(PreMergeCheckCodes.DocstringsId, DocstringsCheck, PreMergeCheckCodes.Mode(config.Docstrings.Mode), PreMergeCheckCodes.Result(row.Result), row.Why);
        }

        return new PreMergeChecksSummary
        {
            CheckRunsEnabled = checkRunsEnabled,
            Checks =
            [
                Entry(PreMergeCheckCodes.TitleId, TitleCheck, config.Title.Enabled, config.Title.Mode, PrHygieneSkill.TitleRule, TitlePassWhy(config.Title)),
                Entry(PreMergeCheckCodes.DescriptionId, DescriptionCheck, config.Description.Enabled, config.Description.Mode, PrHygieneSkill.DescriptionRule, DescriptionPassWhy(config.Description, descriptionTemplateChecked)),
                Entry(PreMergeCheckCodes.LinkedWorkItemId, WorkItemCheck, config.LinkedWorkItem.Enabled, config.LinkedWorkItem.Mode, PrHygieneSkill.WorkItemRule, WorkItemPassWhy),
                LinkedIssueEntry(),
                ScopeEntry(),
                DocstringsEntry(),
            ]
        };
    }

    /// <summary>
    /// The row of an overridden check: "pass (overridden)" with the fixed sentence "Overridden by &lt;login&gt; on commit &lt;short SHA&gt;: see the comment.". It applies only to a row that
    /// would otherwise say warning because every finding of the check is suppressed by the override (<c>SuppressionSource</c> <c>override</c>); a check with no finding, or with a
    /// finding that is active or suppressed by something else, keeps its own row. The login is a validated GitHub login, so no other text of a comment reaches the row.
    /// </summary>
    internal static PreMergeCheck WithOverride(PreMergeCheck row, string checkId, string rule, IReadOnlyList<Finding> findings, OverrideEvaluation? overrides)
    {
        if (overrides == null || row.Result != PreMergeCheckResult.Warning || !overrides.AppliedByCheck.TryGetValue(checkId, out var entry))
            return row;
        var own = findings.Where(f => f.Rule == rule && (f.SourcePlugin == null || f.SourcePlugin == PrHygieneSkill.PluginName)).ToList();
        if (own.Count == 0 || !own.All(f => f.IsSuppressed && f.SuppressionSource == PrOverrides.SuppressionSourceName))
            return row;
        return new PreMergeCheck(row.Name, PreMergeCheckResult.Pass, PrOverrides.OverriddenWhy(entry), Overridden: true);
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

    /// <summary>
    /// The row of a check from its findings. <paramref name="reasons"/> words the findings (<see cref="Reasons"/> by default); the words that say whether the
    /// problem blocks the merge are added after them.
    /// </summary>
    private static PreMergeCheck Check(string name, string rule, string passWhy, string? notRun, IReadOnlyList<Finding> findings, GateConfig gate, IReadOnlySet<string>? advisory,
        Func<IReadOnlyList<Finding>, string>? reasons = null)
    {
        reasons ??= Reasons;
        if (notRun != null)
            return new PreMergeCheck(name, PreMergeCheckResult.NotRun, notRun);

        var own = findings.Where(f => f.Rule == rule && (f.SourcePlugin == null || f.SourcePlugin == PrHygieneSkill.PluginName)).ToList();
        if (own.Count == 0)
            return new PreMergeCheck(name, PreMergeCheckResult.Pass, passWhy);

        var active = own.Where(f => !f.IsSuppressed).ToList();
        if (active.Any(f => GateLogic.Blocks(f, gate, advisory)))
            return new PreMergeCheck(name, PreMergeCheckResult.Fail, reasons(active) + ", so it blocks the merge.");
        if (active.Count > 0)
            return new PreMergeCheck(name, PreMergeCheckResult.Warning, reasons(active) + ", but it does not block the merge.");
        return new PreMergeCheck(name, PreMergeCheckResult.Warning, reasons(own) + ", but the finding is suppressed.");
    }

    /// <summary>The fixed reasons of the findings, joined with "and": one per finding id, the missing required lines counted.</summary>
    internal static string Reasons(IReadOnlyList<Finding> findings)
    {
        var reasons = new List<string>();
        foreach (var id in findings.Select(f => f.Id).Distinct())
        {
            var count = findings.Count(f => f.Id == id);
            reasons.Add(Reason(id, count));
        }
        var text = string.Join(" and ", reasons.Distinct());
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>The fixed reason of one finding id; <paramref name="count"/> is the number of findings with that id.</summary>
    private static string Reason(string id, int count) =>
        TitleAndDescriptionReason(id, count) ?? LinkedIssueReason(id, count) ?? LinkedIssueRepositoryReason(id, count) ?? ScopeReason(id, count)
        ?? "the rule reported a problem";

    /// <summary>The reason of a title or description finding id, or null for any other id.</summary>
    private static string? TitleAndDescriptionReason(string id, int count) => id switch
    {
        PrHygieneSkill.TitleTooShortId => "the title is shorter than the policy minimum",
        PrHygieneSkill.TitlePatternId => "the title does not match the policy title pattern",
        PrHygieneSkill.DescriptionEmptyId => "the description is empty",
        PrHygieneSkill.DescriptionTooShortId => "the description is shorter than the policy minimum",
        PrHygieneSkill.DescriptionMissingLineId => count == 1 ? "the description lacks 1 required line" : $"the description lacks {count} required lines",
        PrHygieneSkill.DescriptionSectionEmptyId => count == 1 ? "1 required section of the pull request template is empty" : $"{count} required sections of the pull request template are empty",
        PrHygieneSkill.DescriptionPlaceholderId => count == 1 ? "1 required section of the pull request template still holds only its example text" : $"{count} required sections of the pull request template still hold only their example text",
        _ => null,
    };

    /// <summary>The reason of a work item or linked issue finding id about the reference or the issue itself, or null for any other id.</summary>
    private static string? LinkedIssueReason(string id, int count) => id switch
    {
        PrHygieneSkill.NoWorkItemId => "no issue or work item is referenced",
        PrHygieneSkill.LinkedIssueMissingId => "the pull request closes no issue",
        PrHygieneSkill.LinkedIssueNotFoundId => count == 1 ? "1 linked issue does not exist or cannot be seen" : $"{count} linked issues do not exist or cannot be seen",
        PrHygieneSkill.LinkedIssueIsPullRequestId => count == 1 ? "1 closing reference names a pull request" : $"{count} closing references name pull requests",
        PrHygieneSkill.LinkedIssueClosedId => count == 1 ? "1 linked issue is closed" : $"{count} linked issues are closed",
        _ => null,
    };

    /// <summary>The reason of a linked issue finding id about the issue's repository or label, or null for any other id.</summary>
    private static string? LinkedIssueRepositoryReason(string id, int count) => id switch
    {
        PrHygieneSkill.LinkedIssueMovedId => count == 1 ? "1 linked issue has moved to another repository" : $"{count} linked issues have moved to another repository",
        PrHygieneSkill.LinkedIssueDisabledId => count == 1 ? "1 linked issue is in a repository with issues turned off" : $"{count} linked issues are in repositories with issues turned off",
        PrHygieneSkill.LinkedIssueRepositoryId => count == 1 ? "1 linked issue is in a repository the policy does not allow" : $"{count} linked issues are in repositories the policy does not allow",
        PrHygieneSkill.LinkedIssueLabelId => count == 1 ? "1 linked issue lacks the required label" : $"{count} linked issues lack the required label",
        _ => null,
    };

    /// <summary>The reason of a scope finding id, or null for any other id.</summary>
    private static string? ScopeReason(string id, int count) => id switch
    {
        PrHygieneSkill.OutOfScopeId => count == 1 ? "1 changed file is outside the declared scope" : $"{count} changed files are outside the declared scope",
        PrHygieneSkill.ScopeUnknownAreaId => count == 1 ? "the scope names 1 area that the policy does not define" : $"the scope names {count} areas that the policy does not define",
        PrHygieneSkill.ScopeMissingId => "the pull request declares no scope",
        _ => null,
    };

    private static string TitlePassWhy(PrTitleRule rule) => (rule.MinLength > 0, rule.Pattern != null) switch
    {
        (true, true) => "The title meets the policy minimum length and matches the title pattern.",
        (true, false) => "The title meets the policy minimum length.",
        (false, true) => "The title matches the policy title pattern.",
        _ => "The rule sets no minimum length or pattern, so nothing failed.",
    };

    /// <summary>
    /// The "Why" of a passing description row, from what the rule checks: "is not empty" (always), the minimum length, the required lines and, when the effective
    /// template was found (<paramref name="templateChecked"/>), the required sections of the pull request template.
    /// </summary>
    private static string DescriptionPassWhy(PrDescriptionRule rule, bool templateChecked)
    {
        var parts = new List<string>();
        if (rule.MinLength > 0)
            parts.Add("meets the policy minimum length");
        else
            parts.Add("is not empty");
        if (rule.RequiredLines.Count > 0)
            parts.Add("holds every required line");
        if (templateChecked)
            parts.Add("fills in every required section of the pull request template beyond its example text");
        if (parts.Count == 1 && rule.MinLength <= 0)
            return "The description is not empty.";
        var joined = parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
        return $"The description {joined}.";
    }
}
