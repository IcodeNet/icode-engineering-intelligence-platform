// Parse work item IDs from PR text for full-context fetch (Azure DevOps style: AB#123).

using System.Globalization;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>Extracts Azure DevOps work item IDs from text (e.g. PR title/body).</summary>
public static class WorkItemIdParser
{
    // Azure DevOps: AB#123, MyProject#456. Captures the numeric id, in the ASCII digits 0 to 9 only (in .NET, \d also matches other scripts' digits);
    // (?!\p{Nd}) skips an id that goes on in other digits, such as AB#1٢, rather than reading its ASCII start.
    private static readonly Regex AzureDevOpsId = new(@"([A-Za-z0-9_.-]+)#([0-9]+(?!\p{Nd}))", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Returns distinct work item IDs found in text (ADO-style refs only). An ID too large for an int is skipped.</summary>
    public static IReadOnlyList<int> ParseAzureDevOpsIds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var ids = new HashSet<int>();
        foreach (Match m in AzureDevOpsId.Matches(text))
        {
            if (m.Groups.Count >= 3 && int.TryParse(m.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                ids.Add(id);
        }
        return ids.ToList();
    }
}
