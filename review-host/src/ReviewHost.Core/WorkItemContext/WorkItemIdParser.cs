// Parse work item IDs from PR text for full-context fetch (Azure DevOps style: AB#123).

using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>Extracts Azure DevOps work item IDs from text (e.g. PR title/body).</summary>
public static class WorkItemIdParser
{
    // Azure DevOps: AB#123, MyProject#456. Captures the numeric id.
    private static readonly Regex AzureDevOpsId = new(@"([A-Za-z0-9_.-]+)#(\d+)", RegexOptions.Compiled);

    /// <summary>Returns distinct work item IDs found in text (ADO-style refs only).</summary>
    public static IReadOnlyList<int> ParseAzureDevOpsIds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var ids = new HashSet<int>();
        foreach (Match m in AzureDevOpsId.Matches(text))
        {
            if (m.Groups.Count >= 3 && int.TryParse(m.Groups[2].Value, out var id))
                ids.Add(id);
        }
        return ids.ToList();
    }
}
