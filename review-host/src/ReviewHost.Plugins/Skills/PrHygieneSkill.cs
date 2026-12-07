// PR hygiene: deterministic, opt-in rules about the pull request itself (title, description, linked work item).
// Reads PrTitle and PrBody (EIP_PR_TITLE, EIP_PR_BODY); every rule is off unless the prHygiene policy section turns it on.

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

    /// <summary>The policy key of a PrHygiene rule id, for messages (<c>PrHygiene-Title</c> is <c>prHygiene.title</c>); null for any other rule.</summary>
    public static string? PolicyKeyOfRule(string rule) => rule switch
    {
        TitleRule => "prHygiene.title",
        DescriptionRule => "prHygiene.description",
        WorkItemRule => "prHygiene.linkedWorkItem",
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

    private const string Category = "Governance";

    // A Markdown task list item: a bullet, a box with a space or an x, and the text.
    private static readonly Regex Checkbox = new(@"^[-*+]\s+\[(?<mark>[ xX])\]\s+(?<text>.*)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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
        var body = StripHtmlComments(context.PrBody ?? "").Trim();

        if (config.Title.Enabled)
            CheckTitle(config.Title, title, findings, warnings);
        if (config.Description.Enabled)
            CheckDescription(config.Description, body, findings);
        if (config.LinkedWorkItem.Enabled)
            CheckLinkedWorkItem(config.LinkedWorkItem, title + "\n" + body, findings, warnings);

        var result = new List<Finding>(ConfigFindings.FromWarnings(warnings));
        result.AddRange(findings);
        return result;
    }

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

    private static void CheckDescription(PrDescriptionRule rule, string body, List<Finding> findings)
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

        if (rule.RequiredLines.Count == 0)
            return;
        var lines = body.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        foreach (var required in rule.RequiredLines)
        {
            if (!lines.Any(line => LineMatches(required, line)))
                findings.Add(Make("PrHygiene-DescriptionMissingLine", DescriptionRule, rule.Severity, rule.Mode,
                    $"The pull request description lacks the line '{PolicyLoader.SanitiseForMessage(required)}' that the policy requires.",
                    "Add the line from the pull request template to the description."));
        }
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
    internal static string StripHtmlComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var start = text.IndexOf("<!--", i, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(text, i, text.Length - i);
                break;
            }
            sb.Append(text, i, start - i);
            var end = text.IndexOf("-->", start + 4, StringComparison.Ordinal);
            if (end < 0)
                break;
            i = end + 3;
        }
        return sb.ToString().Replace("\r\n", "\n");
    }

    /// <summary>
    /// One finding of a rule. The rule's mode decides how it gates: <see cref="PrCheckMode.Warning"/> marks it <see cref="Finding.Advisory"/>, so it never blocks;
    /// <see cref="PrCheckMode.Error"/> marks it <see cref="Finding.BlocksAtAnySeverity"/>, so it blocks a gating run whatever <c>gate.failThreshold</c> is;
    /// <see cref="PrCheckMode.BySeverity"/> (no <c>mode</c> key) leaves both false, so it gates by its severity.
    /// </summary>
    internal static Finding Make(string id, string rule, Severity severity, PrCheckMode mode, string message, string suggestion) => new()
    {
        Id = id,
        Severity = severity,
        Rule = rule,
        Message = message,
        Suggestion = suggestion,
        File = "",
        Category = Category,
        Confidence = 1.0,
        Advisory = mode == PrCheckMode.Warning,
        BlocksAtAnySeverity = mode == PrCheckMode.Error
    };
}
