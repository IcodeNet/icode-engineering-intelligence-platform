// PR hygiene: deterministic, opt-in rules about the pull request itself (title, description, linked work item, linked issue, scope) and the docstring coverage of its changed functions.
// Reads PrTitle and PrBody (EIP_PR_TITLE, EIP_PR_BODY) and the issues the host read (LinkedIssues); every rule is off unless the prHygiene policy section turns it on.

using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class PrHygieneSkill : IReviewSkill
{
    /// <summary>The name of the skill and of its plugin, as the plugin outcomes of the run carry it.</summary>
    public const string PluginName = "PrHygiene";

    public string Name => PluginName;
    public string Version => "1.0";

    /// <summary>Rule of the title findings.</summary>
    public const string TitleRule = "PrHygiene-Title";
    /// <summary>Rule of the description findings.</summary>
    public const string DescriptionRule = "PrHygiene-Description";
    /// <summary>Rule of the linked work item finding.</summary>
    public const string WorkItemRule = "PrHygiene-WorkItem";
    /// <summary>Rule of the linked issue findings.</summary>
    public const string LinkedIssueRule = "PrHygiene-LinkedIssue";
    /// <summary>The area of the Analysis limits entries of the linked issue rule.</summary>
    public const string LinkedIssueLimitArea = "PrHygiene.LinkedIssue";
    /// <summary>Rule of the scope findings (<see cref="PrHygieneScopeIds.Rule"/>).</summary>
    public const string ScopeRule = PrHygieneScopeIds.Rule;
    /// <summary>The area of the Analysis limits entries of the scope check.</summary>
    public const string ScopeLimitArea = "PrHygiene.Scope";
    /// <summary>Rule of the docstring coverage finding.</summary>
    public const string DocstringsRule = "PrHygiene-Docstrings";

    /// <summary>The policy key of a PrHygiene rule id, for messages (<c>PrHygiene-Title</c> is <c>prHygiene.title</c>); null for any other rule.</summary>
    public static string? PolicyKeyOfRule(string rule) => rule switch
    {
        TitleRule => "prHygiene.title",
        DescriptionRule => "prHygiene.description",
        WorkItemRule => "prHygiene.linkedWorkItem",
        LinkedIssueRule => "prHygiene.linkedIssue",
        ScopeRule => "prHygiene.scope",
        DocstringsRule => "prHygiene.docstrings",
        _ => null
    };

    /// <summary>
    /// The check id (<see cref="PreMergeCheckCodes"/>) of a finding that the PrHygiene check wrote, or null for every other finding: a finding of another plugin, a
    /// secret, an <c>EIP-Policy-Lock</c> finding or a configuration note belongs to no pre-merge check, so a one-pull-request override never touches it.
    /// The docstring finding is null too: the docstrings check cannot be overridden (<see cref="PrOverrides.CheckIds"/>).
    /// </summary>
    public static string? CheckIdOfFinding(Finding finding) =>
        finding.SourcePlugin != null && finding.SourcePlugin != PluginName
            ? null
            : finding.Rule switch
            {
                TitleRule => PreMergeCheckCodes.TitleId,
                DescriptionRule => PreMergeCheckCodes.DescriptionId,
                WorkItemRule => PreMergeCheckCodes.LinkedWorkItemId,
                LinkedIssueRule => PreMergeCheckCodes.LinkedIssueId,
                ScopeRule => PreMergeCheckCodes.ScopeId,
                _ => null
            };

    // The finding ids below are also written as literals in the checks, where the rule catalogue scan of /eip explain reads them; PreMergeChecksTests checks that the two agree.
    /// <summary>Finding id: the title is shorter than <c>prHygiene.title.minLength</c>.</summary>
    public const string TitleTooShortId = "PrHygiene-TitleTooShort";
    /// <summary>Finding id: the title does not match <c>prHygiene.title.pattern</c>.</summary>
    public const string TitlePatternId = "PrHygiene-TitlePattern";
    /// <summary>Finding id: the description is empty.</summary>
    public const string DescriptionEmptyId = "PrHygiene-DescriptionEmpty";
    /// <summary>Finding id: the description is shorter than <c>prHygiene.description.minLength</c>.</summary>
    public const string DescriptionTooShortId = "PrHygiene-DescriptionTooShort";
    /// <summary>Finding id: the description lacks one of <c>prHygiene.description.requiredLines</c>.</summary>
    public const string DescriptionMissingLineId = "PrHygiene-DescriptionMissingLine";
    /// <summary>Finding id: the title and description reference no issue or work item.</summary>
    public const string NoWorkItemId = "PrHygiene-NoWorkItem";
    /// <summary>Finding id: <c>prHygiene.linkedIssue.requireClosingReference</c> is true and the pull request closes no issue.</summary>
    public const string LinkedIssueMissingId = "PrHygiene-LinkedIssueMissing";
    /// <summary>Finding id: GitHub answered 404 (not found) for the issue.</summary>
    public const string LinkedIssueNotFoundId = "PrHygiene-LinkedIssueNotFound";
    /// <summary>Finding id: the number of the closing reference is a pull request.</summary>
    public const string LinkedIssueIsPullRequestId = "PrHygiene-LinkedIssueIsPullRequest";
    /// <summary>Finding id: the issue is closed and the rule does not accept it.</summary>
    public const string LinkedIssueClosedId = "PrHygiene-LinkedIssueClosed";
    /// <summary>Finding id: GitHub answered 301 (moved permanently): the issue was transferred.</summary>
    public const string LinkedIssueMovedId = "PrHygiene-LinkedIssueMoved";
    /// <summary>Finding id: GitHub answered 410 (gone): issues are turned off in that repository.</summary>
    public const string LinkedIssueDisabledId = "PrHygiene-LinkedIssueDisabled";
    /// <summary>Finding id: the issue is in a repository outside this one and <c>prHygiene.linkedIssue.allowedRepositories</c>.</summary>
    public const string LinkedIssueRepositoryId = "PrHygiene-LinkedIssueRepository";
    /// <summary>Finding id: the issue lacks <c>prHygiene.linkedIssue.requiredLabel</c>.</summary>
    public const string LinkedIssueLabelId = "PrHygiene-LinkedIssueLabel";

    /// <summary>Finding id: a changed file matches no declared area. It cannot be dismissed (<see cref="PrHygieneScopeIds.OutOfScopeId"/>).</summary>
    public const string OutOfScopeId = PrHygieneScopeIds.OutOfScopeId;
    /// <summary>Finding id: a declared name is not an area of <c>templates.areas</c>.</summary>
    public const string ScopeUnknownAreaId = PrHygieneScopeIds.UnknownAreaId;
    /// <summary>Finding id: <c>prHygiene.scope.requireDeclared</c> is true and the pull request declares no area.</summary>
    public const string ScopeMissingId = PrHygieneScopeIds.MissingId;

    private const string Category = "Governance";

    // A Markdown task list item: a bullet, a box with a space or an x, and the text.
    private static readonly Regex Checkbox = new(@"^[-*+]\s+\[(?<mark>[ xX])\]\s+(?<text>.*)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Finding id: a required section of the pull request template has its heading in the description and no text under it.</summary>
    public const string DescriptionSectionEmptyId = "PrHygiene-DescriptionSectionEmpty";
    /// <summary>Finding id: a required section holds only the template's example text, a text of <c>template.placeholders</c>, or too little beyond the example text.</summary>
    public const string DescriptionPlaceholderId = "PrHygiene-DescriptionPlaceholder";
    /// <summary>The area of the Analysis limits entry of the template-aware description check.</summary>
    public const string DescriptionTemplateLimitArea = "PrHygiene.DescriptionTemplate";

    private readonly Func<ReviewContext, IBaseCommitReader?> _readerFactory;
    private readonly bool _templateResolved;
    private readonly EffectivePullRequestTemplate? _resolvedTemplate;
    private readonly DocstringCoverage? _docstrings;

    /// <summary>A skill that reads the repository's own pull request template at the base commit (<see cref="ReviewContext.BaseSha"/>) with git.</summary>
    public PrHygieneSkill() : this(null, false, null)
    {
    }

    /// <summary>A skill whose base commit reader comes from <paramref name="readerFactory"/> (tests); null reads the checkout with git.</summary>
    internal PrHygieneSkill(Func<ReviewContext, IBaseCommitReader?>? readerFactory) : this(readerFactory, false, null)
    {
    }

    private PrHygieneSkill(Func<ReviewContext, IBaseCommitReader?>? readerFactory, bool templateResolved, EffectivePullRequestTemplate? resolvedTemplate, DocstringCoverage? docstrings = null)
    {
        _readerFactory = readerFactory ?? (context => new GitBaseCommitReader(context.RepoRoot, context.BaseSha));
        _templateResolved = templateResolved;
        _resolvedTemplate = resolvedTemplate;
        _docstrings = docstrings;
    }

    /// <summary>
    /// A skill that judges the description by <paramref name="template"/>, the effective pull request template that the host worked out once for the run
    /// (null when the policy has no <c>templates</c> section), so the check and the Pre-merge checks row read the same template and the base commit is read
    /// once. The skill reads no file itself.
    /// </summary>
    public static PrHygieneSkill WithResolvedTemplate(EffectivePullRequestTemplate? template) => new(null, true, template);

    /// <summary>
    /// A skill like <see cref="WithResolvedTemplate"/> that also judges the docstring coverage that the host measured once for the run (<paramref name="docstrings"/>),
    /// so the check and the Pre-merge checks row count the same functions and the changed files are parsed once. Null measures it when the rule is on.
    /// </summary>
    public static PrHygieneSkill WithResolvedInputs(EffectivePullRequestTemplate? template, DocstringCoverage? docstrings) => new(null, true, template, docstrings);

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath) && !string.IsNullOrWhiteSpace(context.PrTitle);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadPrHygiene(context.PolicyPath);
        // With every rule off there is nothing to check, but a mode that cannot be read (which leaves its rule off) is still reported.
        if (!config.AnyEnabled)
            return ConfigFindings.FromWarnings(config.Warnings).ToList();

        var warnings = new List<string>(config.Warnings);
        var findings = new List<Finding>();

        // A pull request always has a title. Without one the run has no pull request text (a local run or a merge queue run), so the rules do not run.
        if (string.IsNullOrWhiteSpace(context.PrTitle))
        {
            context.Limits.Record(Name, AnalysisLimitKinds.Skip, "No pull request title (EIP_PR_TITLE is not set), so the prHygiene rules did not run.");
            return ConfigFindings.FromWarnings(warnings).ToList();
        }

        var title = context.PrTitle.Trim();
        // Invisible characters (zero-width spaces, joiners and the like) show nothing on the page, so they are removed before any text is judged.
        var body = NormaliseBody(context.PrBody);

        if (config.Title.Enabled)
            CheckTitle(config.Title, title, findings, warnings);
        if (config.Description.Enabled)
        {
            var sections = RequiredTemplateSections(config.Description, context, warnings);
            CheckDescription(config.Description, body, sections, findings);
        }
        if (config.LinkedWorkItem.Enabled)
            CheckLinkedWorkItem(config.LinkedWorkItem, title + "\n" + body, findings, warnings);
        if (config.LinkedIssue.Enabled)
            CheckLinkedIssues(config.LinkedIssue, context.LinkedIssues ?? LinkedIssueLookupRunner.Unread(context.PrTitle, context.PrBody,
                Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"), Environment.GetEnvironmentVariable("GITHUB_SERVER_URL")), findings, context.Limits);

        if (config.Scope.Enabled)
            CheckScope(config, context, body, findings);
        if (config.Docstrings.Enabled)
            CheckDocstrings(config.Docstrings, context, findings);

        var result = new List<Finding>(ConfigFindings.FromWarnings(warnings));
        result.AddRange(findings);
        return result;
    }

    private static void CheckScope(PrHygieneConfig config, ReviewContext context, string body, List<Finding> findings)
    {
        // The scope check reads the issues that the host read, for their Affected areas; without a host lookup the references count as not read.
        var issues = context.LinkedIssues ?? (config.Scope.UseLinkedIssue
            ? LinkedIssueLookupRunner.Unread(context.PrTitle, context.PrBody, Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"), Environment.GetEnvironmentVariable("GITHUB_SERVER_URL"))
            : null);
        findings.AddRange(PrScopeCheck.Evaluate(config.Scope, PolicyLoader.LoadTemplates(context.PolicyPath!), body, issues,
            context.PullRequestPaths ?? context.ChangedFiles, PolicyLoader.LoadPaths(context.PolicyPath!).Exclude, context.Limits, config.LinkedIssue.Enabled));
    }

    // The docstring check judges the coverage the host measured for the run; without one (a test or a local run) it measures the coverage itself.
    private void CheckDocstrings(PrDocstringsRule rule, ReviewContext context, List<Finding> findings)
    {
        var coverage = _docstrings ?? DocstringCoverageCheck.Measure(rule, context.RepoRoot, context.ChangedFiles, context.UnifiedDiff, context.ReadSkips, context.Limits);
        findings.AddRange(DocstringCoverageCheck.Evaluate(rule, coverage));
    }

    /// <summary>The description as every rule reads it: invisible characters removed, HTML comments removed and the ends trimmed.</summary>
    public static string NormaliseBody(string? raw) => StripHtmlComments(TextNormaliser.StripInvisibleCharacters(raw)).Trim();

    private static void CheckTitle(PrTitleRule rule, string title, List<Finding> findings, List<string> warnings)
    {
        if (rule.MinLength > 0 && title.Length < rule.MinLength)
            findings.Add(Make("PrHygiene-TitleTooShort", TitleRule, rule.Severity, rule.Mode,
                $"The pull request title has {title.Length} characters; the policy asks for at least {rule.MinLength}.",
                "Write a title that says what the change does."));

        if (rule.Pattern != null)
        {
            bool matches;
            try
            {
                matches = rule.Pattern.IsMatch(title);
            }
            catch (RegexMatchTimeoutException)
            {
                warnings.Add("prHygiene.title.pattern: the match timed out; the title is reported as not matching");
                matches = false;
            }
            if (!matches)
                findings.Add(Make("PrHygiene-TitlePattern", TitleRule, rule.Severity, rule.Mode,
                    "The pull request title does not match the title pattern of the policy (prHygiene.title.pattern).",
                    "Rename the pull request to follow the title convention of the repository."));
        }
    }

    /// <summary>
    /// The effective pull request template for <paramref name="rule"/>: null when the template check is off or the policy has no <c>templates</c> section
    /// (there is no template to judge by). Otherwise <see cref="EffectiveTemplate.Resolve"/> decides: <c>source: policy</c> reads the sections from the policy,
    /// <c>source: repo-file</c> reads the repository's file at the base commit through <paramref name="reader"/>. Used by the host to tell the Pre-merge checks row
    /// whether the template was applied.
    /// </summary>
    public static EffectivePullRequestTemplate? ResolveDescriptionTemplate(PrDescriptionRule rule, string? policyPath, IBaseCommitReader? reader)
    {
        if (!rule.Enabled || !rule.Template.Enabled)
            return null;
        var templates = PolicyLoader.LoadTemplates(policyPath ?? "");
        return templates.Defined ? EffectiveTemplate.Resolve(templates, reader) : null;
    }

    /// <summary>
    /// The required sections of the effective template, or an empty list when the template check is off or no template could be used. A reason that is not
    /// already reported elsewhere is reported here: a policy without a <c>templates</c> section is a configuration note, and a base commit that is not in the
    /// checkout is an Analysis limits entry. A missing or oversized repository file and a refused path are already notes of the host and the policy loader.
    /// </summary>
    private IReadOnlyList<TemplateSection> RequiredTemplateSections(PrDescriptionRule rule, ReviewContext context, List<string> warnings)
    {
        if (!rule.Enabled || !rule.Template.Enabled)
            return Array.Empty<TemplateSection>();
        var template = _templateResolved ? _resolvedTemplate : ResolveDescriptionTemplate(rule, context.PolicyPath, _readerFactory(context));
        if (template == null)
        {
            warnings.Add("prHygiene.description.template.enabled is true, but the policy has no templates section, so there is no pull request template to judge the description by");
            return Array.Empty<TemplateSection>();
        }
        if (template.Status == EffectiveTemplateStatus.BaseUnavailable)
            context.Limits.Record(DescriptionTemplateLimitArea, AnalysisLimitKinds.Skip,
                $"description-template: the repository's pull request template was not read ({GitBaseCommitReader.BaseUnavailableReason}): the base commit is not in the checkout, so the description was not checked against the template's sections. Fetch the base commit, for example with fetch-depth: 0 in the checkout step.");
        return template.Status == EffectiveTemplateStatus.Ready
            ? template.Sections.Where(section => section.Required).ToList()
            : Array.Empty<TemplateSection>();
    }

    private static void CheckDescription(PrDescriptionRule rule, string body, IReadOnlyList<TemplateSection> templateSections, List<Finding> findings)
    {
        if (body.Length == 0)
        {
            findings.Add(Make("PrHygiene-DescriptionEmpty", DescriptionRule, rule.Severity, rule.Mode,
                "The pull request description is empty.",
                "Describe what the change does and why, and how it was tested."));
        }
        else if (rule.MinLength > 0 && body.Length < rule.MinLength)
        {
            findings.Add(Make("PrHygiene-DescriptionTooShort", DescriptionRule, rule.Severity, rule.Mode,
                $"The pull request description has {body.Length} characters; the policy asks for at least {rule.MinLength}.",
                "Describe what the change does and why, and how it was tested."));
        }

        var lines = body.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        foreach (var required in rule.RequiredLines)
        {
            if (!lines.Any(line => LineMatches(required, line)))
                findings.Add(Make("PrHygiene-DescriptionMissingLine", DescriptionRule, rule.Severity, rule.Mode,
                    $"The pull request description lacks the line '{PolicyLoader.SanitiseForMessage(required)}' that the policy requires.",
                    "Add the line from the pull request template to the description."));
        }

        // The required sections of the pull request template add to requiredLines: a heading that requiredLines already names is not asked for twice.
        // The heading text comes from the template (the policy, or the repository's file at the base commit), never from the description.
        foreach (var section in templateSections)
        {
            var heading = TemplateHeadingLine(section);
            if (rule.RequiredLines.Any(required => string.Equals(FoldWhiteSpace(required), FoldWhiteSpace(heading), StringComparison.OrdinalIgnoreCase)))
                continue;
            if (SectionLines(body, section.Heading) == null)
                findings.Add(Make("PrHygiene-DescriptionMissingLine", DescriptionRule, rule.Severity, rule.Mode,
                    $"The pull request description lacks the line '{PolicyLoader.SanitiseForMessage(heading)}' that the pull request template requires.",
                    "Add the heading from the pull request template to the description and fill in the section."));
        }

        foreach (var section in templateSections)
        {
            if (SectionLines(body, section.Heading) is not { } sectionLines)
                continue; // the heading is missing: reported above as a missing line
            var name = PolicyLoader.SanitiseForMessage(section.Heading);
            switch (JudgeSection(section, sectionLines, rule.Template))
            {
                case SectionState.Empty:
                    findings.Add(Make("PrHygiene-DescriptionSectionEmpty", DescriptionRule, rule.Severity, rule.Mode,
                        $"The section '{name}' of the pull request template is empty.",
                        $"Write under '{TemplateHeadingLine(section)}' what applies to this change."));
                    break;
                case SectionState.Placeholder:
                    findings.Add(Make("PrHygiene-DescriptionPlaceholder", DescriptionRule, rule.Severity, rule.Mode,
                        $"The section '{name}' still holds the template's example text.",
                        $"Replace the example text under '{TemplateHeadingLine(section)}' with what applies to this change."));
                    break;
            }
        }
    }

    /// <summary>The heading line of a template section as the description must write it: a level-2 Markdown heading.</summary>
    private static string TemplateHeadingLine(TemplateSection section) => "## " + section.Heading;

    /// <summary>The state of one required section of the description.</summary>
    internal enum SectionState
    {
        /// <summary>The section holds text of its own.</summary>
        Filled,
        /// <summary>The section has no text once comments, blank lines and the template's own unticked boxes are removed.</summary>
        Empty,
        /// <summary>The section holds only the template's example text, an extra placeholder, or too little beyond the example text.</summary>
        Placeholder
    }

    /// <summary>
    /// Judges the text under one required heading. Unticked checkboxes whose text is one of the template section's own checkboxes are removed first, then blank
    /// lines; HTML comments are already removed from the description. With nothing left the section is <see cref="SectionState.Empty"/>. The remaining text, with
    /// white space folded to one space and case ignored, is a <see cref="SectionState.Placeholder"/> when it equals the template's example text or one of
    /// <see cref="PrDescriptionTemplateRule.Placeholders"/>, or when it holds the template's example text and adds fewer than
    /// <see cref="PrDescriptionTemplateRule.MinSectionLength"/> characters. A section whose template has no example text only has the empty test.
    /// </summary>
    internal static SectionState JudgeSection(TemplateSection section, IReadOnlyList<string> sectionLines, PrDescriptionTemplateRule rule)
    {
        var templateBoxes = section.Checkboxes.Select(FoldWhiteSpace).ToList();
        var kept = new List<string>();
        foreach (var line in sectionLines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            var box = MatchCheckbox(trimmed);
            if (box != null && !box.Value.Ticked && templateBoxes.Any(t => string.Equals(t, FoldWhiteSpace(box.Value.Text), StringComparison.OrdinalIgnoreCase)))
                continue;
            kept.Add(trimmed);
        }

        var text = FoldWhiteSpace(string.Join(" ", kept));
        if (text.Length == 0 || !HasLetterOrDigit(WordsBesideLinks(kept)))
            return SectionState.Empty;

        var example = section.Placeholder == null ? "" : FoldWhiteSpace(TextNormaliser.StripHtmlComments(section.Placeholder));
        if (example.Length > 0 && string.Equals(text, example, StringComparison.OrdinalIgnoreCase))
            return SectionState.Placeholder;
        foreach (var extra in rule.Placeholders)
        {
            var folded = FoldWhiteSpace(extra);
            if (folded.Length > 0 && string.Equals(text, folded, StringComparison.OrdinalIgnoreCase))
                return SectionState.Placeholder;
        }
        if (example.Length > 0)
        {
            var at = text.IndexOf(example, StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && FoldWhiteSpace(text.Remove(at, example.Length)).Length < rule.MinSectionLength)
                return SectionState.Placeholder;
        }
        return SectionState.Filled;
    }

    // Markdown link forms (see WordsBesideLinks). NonBacktracking runs in time linear in the text, whatever a pull request description holds.
    // A link definition: "[label]:" then an address (in angle brackets, with a scheme, or starting www.) and an optional title. Any other "[label]: text" line is
    // ordinary text.
    private static readonly Regex LinkDefinition = new(
        @"^ {0,3}\[[^\]\n]{1,200}\]:[ \t]*(?:<[^>\n]*>|[A-Za-z][A-Za-z0-9+.-]{1,30}://\S+|www\.\S+)(?:[ \t]+(?:""[^""\n]*""|'[^'\n]*'|\([^)\n]*\)))?[ \t]*$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    // The destination may hold one level of parentheses, as in https://en.wikipedia.org/wiki/Foo_(bar)_baz.
    private static readonly Regex InlineLink = new(@"!?\[(?<text>[^\]\n]*)\]\((?:[^()\n]|\([^()\n]*\))*\)", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private static readonly Regex ReferenceLink = new(@"!?\[(?<text>[^\]\n]*)\]\[[^\]\n]*\]", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    // An address stops at white space, a quote or an angle bracket, so an address inside an HTML attribute (src="https://...") leaves the tag whole.
    private static readonly Regex BareAddress = new(@"(?:[A-Za-z][A-Za-z0-9+.-]{1,30}://|www\.)[^\s""'<>]+", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// <summary>
    /// The words of <paramref name="lines"/> without the web addresses: a link keeps only its own text (<c>[CI run 1](https://...)</c>
    /// gives "CI run 1"), an image keeps its alternative text, and a bare address (<c>https://...</c>, <c>www....</c>), a link definition line
    /// (<c>[1]: https://...</c>, which shows nothing on the page) or a link with no text gives nothing. Invisible characters are removed first, as for the rest
    /// of the check. So a section that is only a bare address or a link with no words reads as
    /// <see cref="SectionState.Empty"/>, while a link with words of its own counts as text. An address in angle brackets (<c>&lt;https://...&gt;</c>) already
    /// reads as a tag in <see cref="HasLetterOrDigit"/>.
    /// </summary>
    internal static string WordsBesideLinks(IEnumerable<string> lines)
    {
        var words = new StringBuilder();
        foreach (var line in lines)
        {
            var visible = FoldWhiteSpace(line);
            if (LinkDefinition.IsMatch(visible))
                continue;
            var text = InlineLink.Replace(visible, m => m.Groups["text"].Value);
            text = ReferenceLink.Replace(text, m => m.Groups["text"].Value);
            text = BareAddress.Replace(text, " ");
            words.Append(text).Append(' ');
        }
        return words.ToString();
    }

    /// <summary>
    /// The lines under the level-2 heading <paramref name="heading"/> in <paramref name="body"/>, up to the next heading of level 1 or 2 (deeper headings belong to
    /// the section); null when the description has no such heading. The heading matches with white space folded and case ignored; the same words at another level
    /// (<c>### Testing</c>) do not match. Lines inside a code fence are never headings. Where the heading appears twice the first counts.
    /// </summary>
    internal static IReadOnlyList<string>? SectionLines(string body, string heading)
    {
        var wanted = FoldWhiteSpace(heading);
        List<string>? result = null;
        var inFence = false;
        foreach (var line in body.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                inFence = !inFence;
            else if (!inFence && ParseHeading(line) is { } found)
            {
                if (result != null && found.Level <= 2)
                    return result;
                if (result == null && found.Level == 2 && string.Equals(FoldWhiteSpace(found.Text), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    result = new List<string>();
                    continue;
                }
            }
            result?.Add(line);
        }
        return result;
    }

    /// <summary>A Markdown heading line: up to three spaces, one to six <c>#</c>, a space or tab, the text and an optional closing run of <c>#</c>; null for any other line.</summary>
    private static (int Level, string Text)? ParseHeading(string line)
    {
        var i = 0;
        while (i < line.Length && i < 4 && line[i] == ' ')
            i++;
        if (i > 3)
            return null;
        var start = i;
        while (i < line.Length && line[i] == '#')
            i++;
        var level = i - start;
        if (level is < 1 or > 6)
            return null;
        if (i < line.Length && line[i] != ' ' && line[i] != '\t')
            return null;
        var text = line[i..].Trim();
        var closing = text.TrimEnd('#');
        if (closing.Length < text.Length && (closing.Length == 0 || closing.EndsWith(' ') || closing.EndsWith('\t')))
            text = closing.Trim();
        return (level, text);
    }

    /// <summary>
    /// True when <paramref name="text"/> holds at least one letter or digit outside HTML tags (<c>&lt;p&gt;</c>, <c>&lt;br&gt;</c>) and character references
    /// (<c>&amp;nbsp;</c>, <c>&amp;#160;</c>). A section that holds only tags, references or punctuation (such as <c>-</c> or <c>.</c>) shows as blank or says
    /// nothing, so it counts as empty. A scan, not a regular expression; each '<' looks at most 200 characters ahead, so its time grows linearly with the length of the text.
    /// </summary>
    internal static bool HasLetterOrDigit(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '<')
            {
                // Look for the closing '>' only within the next 200 characters, so many '<' with no '>' cannot make the scan quadratic.
                var window = Math.Min(200, text.Length - i - 1);
                var close = window > 0 ? text.IndexOf('>', i + 1, window) : -1;
                if (close > i && (char.IsLetter(text[i + 1]) || text[i + 1] == '/' || text[i + 1] == '!'))
                {
                    i = close;
                    continue;
                }
            }
            else if (c == '&')
            {
                var end = i + 1;
                while (end < text.Length && end - i <= 12 && (char.IsLetterOrDigit(text[end]) || text[end] == '#'))
                    end++;
                if (end < text.Length && text[end] == ';' && end > i + 1)
                {
                    i = end;
                    continue;
                }
            }
            // char.IsLetterOrDigit(string, int) reads a surrogate pair as one character, so letters outside the Basic Multilingual Plane count too.
            if (char.IsLetterOrDigit(text, i))
                return true;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i++;
        }
        return false;
    }

    /// <summary>Removes invisible characters, folds every run of white space to one space and trims the ends. Case is left as it is; compare with <see cref="StringComparison.OrdinalIgnoreCase"/>.</summary>
    internal static string FoldWhiteSpace(string? text)
    {
        text = TextNormaliser.StripInvisibleCharacters(text);
        if (string.IsNullOrEmpty(text))
            return "";
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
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

    private static void CheckLinkedWorkItem(PrLinkedWorkItemRule rule, string text, List<Finding> findings, List<string> warnings)
    {
        if (WorkItemReferences.HasBuiltInReference(text))
            return;
        for (var i = 0; i < rule.Patterns.Count; i++)
        {
            try
            {
                if (rule.Patterns[i].IsMatch(text))
                    return;
            }
            catch (RegexMatchTimeoutException)
            {
                warnings.Add($"prHygiene.linkedWorkItem.patterns: pattern number {i + 1} timed out; it counts as no match");
            }
        }
        findings.Add(Make("PrHygiene-NoWorkItem", WorkItemRule, rule.Severity, rule.Mode,
            "The pull request title and description reference no issue or work item.",
            "Link the issue or work item, for example 'Closes #123' or 'AB#456'."));
    }

    /// <summary>
    /// The linked issue rule, from the issues the host read. A reference that was not read gives no finding: it is listed under Analysis limits with its
    /// reason code. Messages name only the reference (<c>#123</c> or <c>&lt;org&gt;/&lt;repo&gt;#123</c>), never the title, body or labels of the issue.
    /// </summary>
    internal static void CheckLinkedIssues(PrLinkedIssueRule rule, LinkedIssueLookup lookup, List<Finding> findings, AnalysisLimits limits)
    {
        if (lookup.TotalReferences == 0)
        {
            if (rule.RequireClosingReference)
                findings.Add(Make("PrHygiene-LinkedIssueMissing", LinkedIssueRule, rule.Severity, rule.Mode,
                    "The pull request closes no issue. Add a closing reference such as 'Closes #123'.",
                    "Add a line such as 'Closes #123' to the description, naming the issue the pull request delivers."));
            return;
        }

        foreach (var check in lookup.References)
        {
            var reference = check.Reference;
            switch (check.Status)
            {
                case LinkedIssueStatus.NotChecked:
                    var code = check.ReasonCode ?? LinkedIssueReasons.ApiUnavailable;
                    limits.Record(LinkedIssueLimitArea, code == LinkedIssueReasons.Timeout ? AnalysisLimitKinds.Timeout : AnalysisLimitKinds.Skip,
                        $"linked-issue: {reference} not checked ({code}): {LinkedIssueReasons.Explain(code)}. No finding was raised for it.");
                    break;
                case LinkedIssueStatus.NotFound:
                    findings.Add(Make("PrHygiene-LinkedIssueNotFound", LinkedIssueRule, rule.Severity, rule.Mode,
                        $"Linked issue {reference} does not exist or the run token cannot see it.",
                        "Check the issue number in the closing reference."));
                    break;
                case LinkedIssueStatus.Moved:
                    findings.Add(Make("PrHygiene-LinkedIssueMoved", LinkedIssueRule, rule.Severity, rule.Mode,
                        $"Linked issue {reference} has moved to another repository. Reference it at its new place.",
                        "Open the issue on GitHub, which shows its new repository, and write that reference instead."));
                    break;
                case LinkedIssueStatus.Disabled:
                    findings.Add(Make("PrHygiene-LinkedIssueDisabled", LinkedIssueRule, rule.Severity, rule.Mode,
                        $"Issues are turned off in the repository of {reference}, so it cannot be a linked issue.",
                        "Reference an issue in a repository that has issues turned on."));
                    break;
                case LinkedIssueStatus.OutsideAllowedRepositories:
                    findings.Add(Make("PrHygiene-LinkedIssueRepository", LinkedIssueRule, rule.Severity, rule.Mode,
                        $"Linked issue {reference} is in a repository the policy does not allow (prHygiene.linkedIssue.allowedRepositories).",
                        "Reference an issue in this repository, or add the repository to prHygiene.linkedIssue.allowedRepositories."));
                    break;
                case LinkedIssueStatus.Read when check.Issue is { } issue:
                    CheckIssueState(rule, reference, issue, findings);
                    break;
            }
        }

        if (lookup.ReferencesBeyondCap > 0)
            limits.Record(LinkedIssueLimitArea, AnalysisLimitKinds.Cap,
                $"linked-issue: {lookup.ReferencesBeyondCap} closing references after the first {PrHygieneLimits.MaxLinkedIssues} not checked ({LinkedIssueReasons.CapReached}): {LinkedIssueReasons.Explain(LinkedIssueReasons.CapReached)}. No finding was raised for them.",
                lookup.ReferencesBeyondCap);
    }

    private static void CheckIssueState(PrLinkedIssueRule rule, string reference, LinkedIssueFacts issue, List<Finding> findings)
    {
        if (issue.IsPullRequest)
        {
            findings.Add(Make("PrHygiene-LinkedIssueIsPullRequest", LinkedIssueRule, rule.Severity, rule.Mode,
                $"{reference} is a pull request, not an issue.",
                "Reference the issue that the pull request delivers, not another pull request."));
            return;
        }

        if (!issue.IsOpen && !(rule.AllowClosedCompleted && issue.StateReason == "completed"))
            findings.Add(Make("PrHygiene-LinkedIssueClosed", LinkedIssueRule, rule.Severity, rule.Mode,
                $"Linked issue {reference} is closed ({CloseReasonWords(issue.StateReason)}).",
                "Reopen the issue if the work is still to do, or reference the open issue that this pull request delivers."));

        if (rule.RequiredLabel is { } label && !issue.Labels.Any(l => string.Equals(l.Trim(), label, StringComparison.OrdinalIgnoreCase)))
            findings.Add(Make("PrHygiene-LinkedIssueLabel", LinkedIssueRule, rule.Severity, rule.Mode,
                $"Linked issue {reference} lacks the label '{PolicyLoader.SanitiseForMessage(label)}' that the policy requires (prHygiene.linkedIssue.requiredLabel).",
                "Add the label to the issue, then run the review again."));
    }

    /// <summary>
    /// GitHub's close reason (<c>state_reason</c>) in words: <c>completed</c> is "completed", <c>not_planned</c> is "not planned", <c>duplicate</c> is "duplicate".
    /// Anything else, null included (an issue closed before GitHub recorded reasons), is "reason unknown". Older GitHub Enterprise Server versions report a
    /// duplicate as <c>not_planned</c>, and the answer is taken as it is.
    /// </summary>
    internal static string CloseReasonWords(string? stateReason) => stateReason switch
    {
        "completed" => "completed",
        "not_planned" => "not planned",
        "duplicate" => "duplicate",
        _ => "reason unknown"
    };

    /// <summary>
    /// True when <paramref name="line"/> (trimmed) satisfies the required line: equal text, case ignored. A required checkbox matches a
    /// checkbox with the same text; a required ticked box (<c>- [x]</c>) also needs the box of the description to be ticked.
    /// </summary>
    internal static bool LineMatches(string required, string line)
    {
        var want = MatchCheckbox(required);
        if (want == null)
            return string.Equals(required.Trim(), line, StringComparison.OrdinalIgnoreCase);
        var have = MatchCheckbox(line);
        if (have == null)
            return false;
        if (!string.Equals(want.Value.Text, have.Value.Text, StringComparison.OrdinalIgnoreCase))
            return false;
        return !want.Value.Ticked || have.Value.Ticked;
    }

    private static (bool Ticked, string Text)? MatchCheckbox(string line)
    {
        try
        {
            var m = Checkbox.Match(line.Trim());
            if (!m.Success)
                return null;
            return (m.Groups["mark"].Value != " ", m.Groups["text"].Value.Trim());
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>Removes HTML comments (<c>&lt;!-- ... --&gt;</c>), which pull request templates use for guidance. An unclosed comment runs to the end of the text.</summary>
    internal static string StripHtmlComments(string text) => TextNormaliser.StripHtmlComments(text);

    /// <summary>
    /// One finding of a rule. The rule's mode decides how it gates: <see cref="PrCheckMode.Warning"/> marks it <see cref="Finding.Advisory"/>, so it never blocks;
    /// <see cref="PrCheckMode.Error"/> marks it <see cref="Finding.BlocksAtAnySeverity"/>, so it blocks a gating run whatever <c>gate.failThreshold</c> is;
    /// <see cref="PrCheckMode.BySeverity"/> (no <c>mode</c> key) leaves both false, so it gates by its severity.
    /// </summary>
    internal static Finding Make(string id, string rule, Severity severity, PrCheckMode mode, string message, string suggestion, string file = "") => new()
    {
        Id = id,
        Severity = severity,
        Rule = rule,
        Message = message,
        Suggestion = suggestion,
        File = file,
        Category = Category,
        Confidence = 1.0,
        Advisory = mode == PrCheckMode.Warning,
        BlocksAtAnySeverity = mode == PrCheckMode.Error
    };
}
