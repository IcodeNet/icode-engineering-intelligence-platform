// Work-item full context (title, description, parent, related, comments). Host fetches via Azure DevOps API or MCP.

using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Provides full work item context for IDs parsed from the PR. Implementations: Azure DevOps REST (CI), MCP (when available).</summary>
public interface IWorkItemContextProvider
{
    /// <summary>Fetch aggregated context for the given work item IDs (e.g. from PR title/body). Returns null if disabled, no IDs, or fetch fails. Credential from AzureDevOpsCredentialResolver (env PAT or az CLI); never pass secrets from policy.</summary>
    Task<LinkedWorkItemSummary?> GetContextAsync(IReadOnlyList<int> workItemIds, string org, string project, AzureDevOpsCredential? credential, CancellationToken cancellationToken = default);
}
