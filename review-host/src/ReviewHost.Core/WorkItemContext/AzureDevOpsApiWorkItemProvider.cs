// Azure DevOps REST API implementation. Used in CI; same context shape allows MCP provider later.

using System.Net.Http.Headers;
using System.Text.Json;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Fetches work item context via Azure DevOps REST API (work items + relations + comments).</summary>
public sealed class AzureDevOpsApiWorkItemProvider : IWorkItemContextProvider
{
    // Generous limits for tickets with lots of info; when exceeded, TruncationWarnings are added so the user is warned.
    private const int MaxPrimary = 15;
    private const int MaxRelated = 50;
    private const int MaxCommentsTotal = 30;
    private const int MaxCommentsPerWorkItem = 20;
    private const int DescriptionSnippetLength = 6000;
    private const int CommentSnippetLength = 1200;
    private readonly HttpClient _httpClient;

    public AzureDevOpsApiWorkItemProvider(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient();
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("EIP-ReviewHost/1.0");
    }

    public async Task<LinkedWorkItemSummary?> GetContextAsync(IReadOnlyList<int> workItemIds, string org, string project, AzureDevOpsCredential? credential, CancellationToken cancellationToken = default)
    {
        if (workItemIds.Count == 0 || string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(project) || credential == null)
            return null;

        var truncationWarnings = new List<string>();
        var ids = workItemIds.Take(MaxPrimary).ToList();
        if (workItemIds.Count > MaxPrimary)
            truncationWarnings.Add($"Linked work items limited to {MaxPrimary} (PR references {workItemIds.Count}). Some work items were not loaded.");

        var primary = new List<WorkItemRef>();
        var parentIds = new HashSet<int>();
        var relatedIds = new HashSet<int>();
        var recentComments = new List<WorkItemCommentRef>();

        foreach (var id in ids)
        {
            try
            {
                var wi = await GetWorkItemAsync(org, project, id, credential, cancellationToken).ConfigureAwait(false);
                if (wi == null) continue;

                primary.Add(wi.Value.primary);
                foreach (var rel in wi.Value.relationIds)
                {
                    if (rel.linkType == "Parent" || rel.linkType == "parent")
                        parentIds.Add(rel.id);
                    else
                        relatedIds.Add(rel.id);
                }

                var comments = await GetCommentsAsync(org, project, id, credential, cancellationToken).ConfigureAwait(false);
                recentComments.AddRange(comments);
            }
            catch
            {
                // Skip this work item on error; continue with others
            }
        }

        if (primary.Count == 0)
            return null;

        var parents = new List<RelatedWorkItemRef>();
        var related = new List<RelatedWorkItemRef>();
        var relatedAllRaw = parentIds.Union(relatedIds).Where(x => !ids.Contains(x)).ToList();
        if (relatedAllRaw.Count > MaxRelated)
            truncationWarnings.Add($"Related/parent work items limited to {MaxRelated} (found {relatedAllRaw.Count}). Some relations were not loaded.");
        var relatedAll = relatedAllRaw.Take(MaxRelated).ToList();
        if (relatedAll.Count > 0)
        {
            var batch = await GetWorkItemsBatchAsync(org, project, relatedAll, credential, cancellationToken).ConfigureAwait(false);
            foreach (var b in batch)
            {
                if (parentIds.Contains(b.Id))
                    parents.Add(new RelatedWorkItemRef(b.Id, b.Title, "Parent"));
                else
                    related.Add(new RelatedWorkItemRef(b.Id, b.Title, "Related"));
            }
        }

        var commentsTaken = recentComments.OrderByDescending(c => c.Created).Take(MaxCommentsTotal).ToList();
        if (recentComments.Count > MaxCommentsTotal)
            truncationWarnings.Add($"Work item comments limited to {MaxCommentsTotal} total (fetched {recentComments.Count}). Older comments were not included.");
        if (primary.Any(p => p.DescriptionSnippet?.EndsWith("...", StringComparison.Ordinal) == true))
            truncationWarnings.Add($"Some work item descriptions were truncated to {DescriptionSnippetLength} characters.");

        return new LinkedWorkItemSummary
        {
            Primary = primary,
            Parents = parents,
            Related = related.Take(MaxRelated - parents.Count).ToList(),
            RecentComments = commentsTaken,
            TruncationWarnings = truncationWarnings
        };
    }

    private async Task<(WorkItemRef primary, List<(int id, string linkType)> relationIds)?> GetWorkItemAsync(string org, string project, int id, AzureDevOpsCredential credential, CancellationToken ct)
    {
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_apis/wit/workitems/{id}?$expand=Relations&api-version=7.2";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        credential.ApplyTo(req);

        using var res = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return null;

        var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var fields = root.TryGetProperty("fields", out var f) ? f : default;
        var title = GetString(fields, "System.Title");
        var state = GetString(fields, "System.State");
        var type = GetString(fields, "System.WorkItemType");
        var desc = GetString(fields, "System.Description");
        var snippet = string.IsNullOrEmpty(desc) ? null : (desc.Length <= DescriptionSnippetLength ? desc : desc[..DescriptionSnippetLength] + "...");

        var relationIds = new List<(int, string)>();
        if (root.TryGetProperty("relations", out var rels))
        {
            foreach (var rel in rels.EnumerateArray())
            {
                var linkType = GetString(rel, "rel") ?? "Related";
                if (rel.TryGetProperty("url", out var urlEl))
                {
                    var urlStr = urlEl.GetString();
                    if (!string.IsNullOrEmpty(urlStr) && int.TryParse(urlStr.TrimEnd('/').Split('/').Last(), out var relId))
                        relationIds.Add((relId, linkType));
                }
            }
        }

        return (new WorkItemRef(id, title, type, state, snippet), relationIds);
    }

    private async Task<List<(int Id, string? Title)>> GetWorkItemsBatchAsync(string org, string project, List<int> ids, AzureDevOpsCredential credential, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_apis/wit/workitemsbatch?api-version=7.2";
        var body = JsonSerializer.Serialize(new { ids });
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        credential.ApplyTo(req);
        req.Headers.Add("Accept", "application/json");

        using var res = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return [];

        var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var list = new List<(int, string?)>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("value", out var arr))
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
                    var fields = item.TryGetProperty("fields", out var f) ? f : default;
                    var title = GetString(fields, "System.Title");
                    list.Add((id, title));
                }
            }
        }
        catch { /* ignore */ }
        return list;
    }

    private async Task<List<WorkItemCommentRef>> GetCommentsAsync(string org, string project, int workItemId, AzureDevOpsCredential credential, CancellationToken ct)
    {
        var url = $"https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_apis/wit/workitems/{workItemId}/comments?api-version=7.2";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        credential.ApplyTo(req);

        using var res = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return [];

        var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var list = new List<WorkItemCommentRef>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("comments", out var comments))
            {
                foreach (var c in comments.EnumerateArray().Take(MaxCommentsPerWorkItem))
                {
                    var text = GetString(c, "text");
                    var snippet = string.IsNullOrEmpty(text) ? null : (text.Length <= CommentSnippetLength ? text : text[..CommentSnippetLength] + "...");
                    var created = c.TryGetProperty("createdDate", out var cd) && DateTimeOffset.TryParse(cd.GetString(), out var d) ? d : (DateTimeOffset?)null;
                    var author = c.TryGetProperty("createdBy", out var cb) && cb.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
                    list.Add(new WorkItemCommentRef(snippet, author, created));
                }
            }
        }
        catch { /* ignore */ }
        return list;
    }

    private static string? GetString(JsonElement el, string name)
    {
        if (el.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        if (!el.TryGetProperty(name, out var p)) return null;
        return p.GetString();
    }
}
