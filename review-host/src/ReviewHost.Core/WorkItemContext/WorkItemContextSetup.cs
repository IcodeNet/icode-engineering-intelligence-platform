// Configuration notes for the work-item context. The notes name what is missing and never a value.

namespace ReviewHost.Core;

/// <summary>Decides which Info <c>EIP-Config</c> notes the host adds when <c>businessContext.fetchFullContext</c> is on but the context cannot be loaded.</summary>
public static class WorkItemContextSetup
{
    /// <summary>The note for a missing credential. It names the variables and the workflow secret, never a credential value.</summary>
    public const string NoCredentialNote =
        "businessContext.fetchFullContext is on but no Azure DevOps credential was found: set EIP_AZURE_DEVOPS_PAT (the workflow secret azure-devops-pat) or run az login. Linked work items are not loaded; the other checks run.";

    /// <summary>The note for a missing organisation or project, raised only when the pull request links work items.</summary>
    public const string NoOrganisationOrProjectNote =
        "businessContext.fetchFullContext is on but the Azure DevOps organisation or project is not set: set businessContext.azureDevOpsOrg and azureDevOpsProject, or EIP_AZURE_DEVOPS_ORG and EIP_AZURE_DEVOPS_PROJECT. Linked work items are not loaded; the other checks run.";

    /// <summary>
    /// The notes for a run with <c>fetchFullContext</c> on. A missing credential gives one note whether or not the pull request links work items;
    /// a missing organisation or project gives one more note when it does. No note echoes a value.
    /// </summary>
    public static IReadOnlyList<string> SkipNotes(bool hasWorkItemIds, string? org, string? project, bool hasCredential)
    {
        var notes = new List<string>();
        if (!hasCredential)
            notes.Add(NoCredentialNote);
        if (hasWorkItemIds && (string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(project)))
            notes.Add(NoOrganisationOrProjectNote);
        return notes;
    }
}
