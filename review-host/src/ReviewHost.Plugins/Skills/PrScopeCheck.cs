// The deterministic out-of-scope check (prHygiene.scope): compares the changed paths with the areas that the pull request declares.
// No AI and no guess: a declared name equals an area of templates.areas (case ignored) or it is reported as unknown. The description and the issue text are
// untrusted, so no regular expression reads them, every list is capped, invisible characters are removed first and the whole comparison has a time limit.

using System.Diagnostics;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>Whether the scope check could decide for a run.</summary>
public enum PrScopeState
{
    /// <summary>The pull request declares at least one name, so the check ran.</summary>
    Declared,
    /// <summary>The policy defines no areas (<c>templates.areas</c> is empty or the policy has no <c>templates</c> section), so the check does not run.</summary>
    NoAreas,
    /// <summary>The pull request declares no area, so there is nothing to compare with; the check reports it only when <c>requireDeclared</c> is true.</summary>
    NoneDeclared
}

/// <summary>The areas a pull request declares, split by whether the policy knows them.</summary>
/// <param name="State">Whether the check can decide.</param>
/// <param name="KnownAreas">The declared names that are areas of the policy, as the policy writes them, in the order of the policy.</param>
/// <param name="UnknownNames">The declared names that are not areas of the policy, as written, without repeats.</param>
/// <param name="NamesTruncated">True when more than <see cref="PrHygieneLimits.MaxDeclaredNames"/> names were written and the rest were ignored.</param>
public sealed record PrScopeDeclaration(PrScopeState State, IReadOnlyList<TemplateArea> KnownAreas, IReadOnlyList<string> UnknownNames, bool NamesTruncated);

/// <summary>The steps of <c>prHygiene.scope</c>: reading the declared areas, then comparing the changed files with them.</summary>
public static class PrScopeCheck
{
    /// <summary>The "Why" of the Pre-merge checks row when the policy defines no areas.</summary>
    public const string NoAreasWhy = "The policy defines no areas.";
    /// <summary>The "Why" of the row when the pull request declares no scope and <c>requireDeclared</c> is false.</summary>
    public const string NoneDeclaredWhy = "The pull request declares no scope.";
    /// <summary>The "Why" of a passing row.</summary>
    public const string PassWhy = "Every changed file is inside the declared scope.";

    // An area name of the policy has letters, digits and hyphens (TemplatesPolicyLoader). Only a name of that form is shown in a message, so a name taken from
    // the pull request cannot carry Markdown, a link, a mention or HTML into the comment.
    internal static bool IsPlainName(string name)
    {
        if (name.Length is 0 or > TemplatesLimits.MaxAreaNameLength || !char.IsAsciiLetterOrDigit(name[0]))
            return false;
        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                return false;
        }
        return true;
    }

    /// <summary>
    /// The areas the pull request declares. <paramref name="body"/> is the description after <see cref="PrHygieneSkill.NormaliseBody"/>. Names come from the
    /// section under the level-2 heading <see cref="PrScopeRule.Heading"/> when <see cref="PrScopeRule.UseDescription"/> is true, and from the "Affected areas"
    /// text of each linked issue that the host read when <see cref="PrScopeRule.UseLinkedIssue"/> is true.
    /// </summary>
    public static PrScopeDeclaration Declare(PrScopeRule rule, TemplatesConfig templates, string body, LinkedIssueLookup? issues)
    {
        if (!templates.Defined || templates.Areas.Count == 0)
            return new PrScopeDeclaration(PrScopeState.NoAreas, [], [], false);

        // The workflow already passes at most 8,192 characters of the description; a longer text from a local run is cut here too.
        if (body.Length > PrHygieneLimits.MaxDescriptionChars)
            body = body[..PrHygieneLimits.MaxDescriptionChars];
        var written = new List<string>();
        var truncated = false;
        if (rule.UseDescription && PrHygieneSkill.SectionLines(body, rule.Heading) is { } lines)
        {
            written.AddRange(ScopeAreaNames.Parse(lines, out var cut));
            truncated |= cut;
        }
        if (rule.UseLinkedIssue && issues != null)
        {
            foreach (var check in issues.References)
            {
                if (check.Status == LinkedIssueStatus.Read && check.Issue is { IsPullRequest: false, AffectedAreas: { } section })
                {
                    written.AddRange(ScopeAreaNames.ParseSection(section, out var cut));
                    truncated |= cut;
                }
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (var name in written)
        {
            if (!seen.Add(name))
                continue;
            if (names.Count >= PrHygieneLimits.MaxDeclaredNames)
            {
                truncated = true;
                break;
            }
            names.Add(name);
        }

        var known = templates.Areas.Where(area => names.Any(n => string.Equals(n, area.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        var unknown = names.Where(n => !templates.Areas.Any(a => string.Equals(a.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        return new PrScopeDeclaration(names.Count == 0 ? PrScopeState.NoneDeclared : PrScopeState.Declared, known, unknown, truncated);
    }

    /// <summary>
    /// The findings of the scope check. <paramref name="paths"/> are the changed paths (see <see cref="ReviewContext.PullRequestPaths"/>); the ones that
    /// <paramref name="excludeGlobs"/> (<c>paths.exclude</c>) matches are not checked. <paramref name="issues"/> is what the host read from the linked issues.
    /// Limits are recorded in <paramref name="limits"/>. With <paramref name="linkedIssueRuleOn"/> the linked issue rule already lists the issues that could
    /// not be read, so this check does not list them a second time.
    /// </summary>
    public static IReadOnlyList<Finding> Evaluate(
        PrScopeRule rule,
        TemplatesConfig templates,
        string body,
        LinkedIssueLookup? issues,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> excludeGlobs,
        AnalysisLimits limits,
        bool linkedIssueRuleOn)
    {
        var declaration = Declare(rule, templates, body, issues);
        if (declaration.State == PrScopeState.NoAreas)
            return [];

        if (rule.UseLinkedIssue && !linkedIssueRuleOn && issues != null)
            RecordUnreadIssues(issues, limits);
        if (declaration.NamesTruncated)
            limits.Record(PrHygieneSkill.ScopeLimitArea, AnalysisLimitKinds.Cap,
                $"scope: more than {PrHygieneLimits.MaxDeclaredNames} area names declared; the names after the first {PrHygieneLimits.MaxDeclaredNames} were ignored.");

        var heading = PolicyLoader.SanitiseForMessage(rule.Heading);
        var findings = new List<Finding>();
        if (declaration.State == PrScopeState.NoneDeclared)
        {
            if (rule.RequireDeclared)
                findings.Add(NoInline(PrHygieneSkill.Make(PrHygieneSkill.ScopeMissingId, PrHygieneSkill.ScopeRule, rule.Severity, rule.Mode,
                    $"The pull request declares no scope. List the affected areas under '{heading}'.",
                    $"Add a '## {heading}' section to the description and list the areas the change touches, one per line.")));
            return findings;
        }

        foreach (var name in declaration.UnknownNames.Take(PrHygieneLimits.MaxUnknownAreaFindings))
        {
            var message = IsPlainName(name)
                ? $"The pull request's scope names '{name}', which is not an area of the policy (templates.areas)."
                : "The pull request's scope names an entry that is not a plain area name (letters, digits and hyphens), so it is not an area of the policy (templates.areas).";
            findings.Add(NoInline(PrHygieneSkill.Make(PrHygieneSkill.ScopeUnknownAreaId, PrHygieneSkill.ScopeRule, rule.Severity, rule.Mode, message,
                "Use an area name from templates.areas in the EIP policy, or add the area to the policy.")));
        }
        if (declaration.UnknownNames.Count > PrHygieneLimits.MaxUnknownAreaFindings)
            limits.Record(PrHygieneSkill.ScopeLimitArea, AnalysisLimitKinds.Cap,
                $"scope: {declaration.UnknownNames.Count - PrHygieneLimits.MaxUnknownAreaFindings} more unknown area names after the first {PrHygieneLimits.MaxUnknownAreaFindings} were not reported one by one.",
                declaration.UnknownNames.Count - PrHygieneLimits.MaxUnknownAreaFindings);

        // Without a known declared area there is nothing to compare the files with: the unknown names are the finding.
        if (declaration.KnownAreas.Count == 0)
            return findings;

        findings.AddRange(OutOfScopeFindings(rule, declaration, heading, paths, excludeGlobs, limits));
        return findings;
    }

    // A marker in a changed file (eip-ignore or eip-ignore-file) is written by the pull request's author, and once merged it would silence the check for that file in
    // every later pull request, so no scope finding honours one. Only a policy suppression, which is read from the base commit, applies.
    private static Finding NoInline(Finding finding) => finding with { NoInlineSuppression = true };

    private static List<Finding> OutOfScopeFindings(PrScopeRule rule, PrScopeDeclaration declaration, string heading, IReadOnlyList<string> paths, IReadOnlyList<string> excludeGlobs, AnalysisLimits limits)
    {
        // Each glob is compiled once, with the glob time limit of custom rules (100 ms a match); a glob that cannot be compiled matches nothing.
        var inScope = new List<Regex>();
        foreach (var glob in declaration.KnownAreas.SelectMany(a => a.Globs).Concat(rule.AlwaysInScope))
        {
            try
            {
                inScope.Add(CustomRuleGlob.ToRegex(glob));
            }
            catch (ArgumentException)
            {
                // The policy loader limits the globs, so this is not expected; the glob matches nothing.
            }
        }

        var candidates = paths.Where(p => !string.IsNullOrWhiteSpace(p) && !PathExclusion.IsExcluded(excludeGlobs, p)).Distinct(StringComparer.Ordinal).ToList();
        var considered = candidates.Take(PrHygieneLimits.MaxScopeFilesChecked).ToList();
        if (candidates.Count > considered.Count)
            limits.Record(PrHygieneSkill.ScopeLimitArea, AnalysisLimitKinds.Cap,
                $"scope: {candidates.Count - considered.Count} changed files after the first {PrHygieneLimits.MaxScopeFilesChecked} were not compared with the areas.", candidates.Count - considered.Count);

        var clock = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(PrHygieneLimits.ScopeTimeLimitSeconds);
        var outside = new List<string>();
        for (var i = 0; i < considered.Count; i++)
        {
            if (clock.Elapsed > limit)
            {
                limits.Record(PrHygieneSkill.ScopeLimitArea, AnalysisLimitKinds.Timeout,
                    $"scope: the {PrHygieneLimits.ScopeTimeLimitSeconds}-second limit ran out, so {considered.Count - i} changed files were not compared with the areas.", considered.Count - i);
                break;
            }
            if (!IsInScope(inScope, considered[i]))
                outside.Add(considered[i]);
        }

        var message = ScopeMessage(declaration.KnownAreas, heading);
        var findings = outside.Take(rule.MaxFiles).Select(path =>
            NoInline(PrHygieneSkill.Make(PrHygieneSkill.OutOfScopeId, PrHygieneSkill.ScopeRule, rule.Severity, rule.Mode, message,
                "Add the area of this file to the scope of the pull request, or move the change to another pull request.", path))).ToList();
        if (outside.Count > rule.MaxFiles)
            limits.Record(PrHygieneSkill.ScopeLimitArea, AnalysisLimitKinds.Cap,
                $"scope: {outside.Count - rule.MaxFiles} more out-of-scope files after the first {rule.MaxFiles} (prHygiene.scope.maxFiles) were not reported one by one.", outside.Count - rule.MaxFiles);
        return findings;
    }

    internal static bool IsInScope(List<Regex> globs, string path)
    {
        // The path as git writes it: a backslash is part of a name, so src\x.js is not in the scope of src/**. Being in scope hides a file from the
        // check, so a name with more than one reading is in scope only when every reading matches (GitQuotedPath.Readings, as
        // CustomRuleGlob.MatchesEveryReading).
        var readings = GitQuotedPath.Readings(path);
        foreach (var glob in globs)
        {
            try
            {
                if (readings.All(glob.IsMatch))
                    return true;
            }
            catch (RegexMatchTimeoutException)
            {
                // A glob that runs out of time matches nothing.
            }
        }
        return false;
    }

    /// <summary>The message of an out-of-scope finding. The area names come from the policy (<c>templates.areas</c>), never from the pull request; at most 10 are listed.</summary>
    internal static string ScopeMessage(IReadOnlyList<TemplateArea> known, string heading)
    {
        const int listed = 10;
        var names = string.Join(", ", known.Take(listed).Select(a => a.Name));
        if (known.Count > listed)
            names += $" and {known.Count - listed} more";
        return $"This file is outside the declared scope ({names}). Add its area to the {heading} section, or move the change to another pull request.";
    }

    private static void RecordUnreadIssues(LinkedIssueLookup issues, AnalysisLimits limits)
    {
        var unread = issues.References.Where(r => r.Status != LinkedIssueStatus.Read).ToList();
        var count = unread.Count + issues.ReferencesBeyondCap;
        if (count == 0)
            return;
        var codes = unread.Where(r => r.ReasonCode != null).Select(r => r.ReasonCode!).Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
        var because = codes.Count > 0 ? $" ({string.Join(", ", codes)})" : "";
        limits.Record(PrHygieneSkill.ScopeLimitArea, AnalysisLimitKinds.Skip,
            $"scope: {count} linked {(count == 1 ? "issue" : "issues")} not read{because}, so {(count == 1 ? "its areas were" : "their areas were")} not counted; only the other declared areas count.", count);
    }
}
