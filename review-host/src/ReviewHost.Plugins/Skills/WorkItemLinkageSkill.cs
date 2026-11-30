// Work-item linkage (PR ↔ task/work item references). Uses PrTitle/PrBody when set (EIP_PR_TITLE, EIP_PR_BODY).

using System.Collections.Generic;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class WorkItemLinkageSkill : IReviewSkill
{
    public string Name => "WorkItemLinkage";
    public string Version => "1.0";

    // GitHub: #123; Azure DevOps: AB#123, org/project#123 style
    private static readonly Regex GitHubRef = new(@"#\d+", RegexOptions.Compiled);
    private static readonly Regex AzureDevOpsRef = new(@"[A-Za-z0-9_-]+#\d+", RegexOptions.Compiled);

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath) && HasPrText(context);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadBusinessContext(context.PolicyPath);
        if (!config.Enabled || !config.WorkItemLinkCheckEnabled)
            return [];

        var text = CombinePrText(context);
        if (string.IsNullOrWhiteSpace(text))
            return []; // No PR title/body in context (e.g. local run); skip check

        var hasRef = HasWorkItemRef(text);
        if (!config.WorkItemRequireRef || hasRef)
            return [];

        return [
            new Finding
            {
                Id = "WorkItemLinkage-NoRef",
                Severity = Severity.Info,
                Rule = "WorkItemLinkage",
                Message = "No work item reference found in PR title or description. Consider linking an issue or work item (e.g. #123 or AB#456).",
                File = "",
                Category = "BusinessContext",
                Confidence = 0.8
            }
        ];
    }

    private static bool HasPrText(ReviewContext context) =>
        !string.IsNullOrWhiteSpace(context.PrTitle) || !string.IsNullOrWhiteSpace(context.PrBody);

    private static string CombinePrText(ReviewContext context)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(context.PrTitle)) parts.Add(context.PrTitle!);
        if (!string.IsNullOrWhiteSpace(context.PrBody)) parts.Add(context.PrBody!);
        return parts.Count == 0 ? "" : string.Join("\n", parts);
    }

    private static bool HasWorkItemRef(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (GitHubRef.IsMatch(text)) return true;
        if (AzureDevOpsRef.IsMatch(text)) return true;
        return false;
    }
}
