// Tests for the work-item context notes: a missing credential is one Info EIP-Config note and the run continues.

using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class WorkItemContextSetupTests
{
    [Fact]
    public void SkipNotes_NoCredential_GivesOneNote_WhetherOrNotThePullRequestLinksWorkItems()
    {
        foreach (var hasIds in new[] { true, false })
        {
            var notes = WorkItemContextSetup.SkipNotes(hasIds, "acme-co", "acme-orders", hasCredential: false);
            var note = Assert.Single(notes);
            Assert.Equal(WorkItemContextSetup.NoCredentialNote, note);
        }
    }

    [Fact]
    public void SkipNotes_NoCredentialNote_NamesTheVariableAndTheSecret()
    {
        Assert.Contains("EIP_AZURE_DEVOPS_PAT", WorkItemContextSetup.NoCredentialNote);
        Assert.Contains("azure-devops-pat", WorkItemContextSetup.NoCredentialNote);
        Assert.Contains("az login", WorkItemContextSetup.NoCredentialNote);
    }

    [Fact]
    public void SkipNotes_CredentialAndOrganisationAndProject_GivesNoNote()
    {
        Assert.Empty(WorkItemContextSetup.SkipNotes(true, "acme-co", "acme-orders", hasCredential: true));
    }

    [Theory]
    [InlineData(null, "acme-orders")]
    [InlineData("acme-co", null)]
    [InlineData("", "acme-orders")]
    [InlineData("acme-co", "  ")]
    public void SkipNotes_MissingOrganisationOrProject_GivesOneNote_WhenWorkItemsAreLinked(string? org, string? project)
    {
        var note = Assert.Single(WorkItemContextSetup.SkipNotes(true, org, project, hasCredential: true));
        Assert.Equal(WorkItemContextSetup.NoOrganisationOrProjectNote, note);
    }

    [Fact]
    public void SkipNotes_MissingOrganisation_GivesNoNote_WhenNoWorkItemIsLinked()
    {
        Assert.Empty(WorkItemContextSetup.SkipNotes(false, null, null, hasCredential: true));
    }

    [Fact]
    public void SkipNotes_NothingSet_GivesTheTwoNotes_AndTheNotesAreInfoEipConfigFindingsThatNeverGate()
    {
        var notes = WorkItemContextSetup.SkipNotes(true, null, null, hasCredential: false);
        Assert.Equal(2, notes.Count);

        var findings = ConfigFindings.FromWarnings(notes).ToList();
        Assert.Equal(2, findings.Count);
        Assert.All(findings, f =>
        {
            Assert.Equal(Severity.Info, f.Severity);
            Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
        });
    }

    [Fact]
    public void SkipNotes_NeverEchoACredentialValue()
    {
        const string pat = "pat-0123456789abcdefghij";
        var previous = Environment.GetEnvironmentVariable("EIP_AZURE_DEVOPS_PAT");
        Environment.SetEnvironmentVariable("EIP_AZURE_DEVOPS_PAT", pat);
        try
        {
            var notes = WorkItemContextSetup.SkipNotes(true, null, null, hasCredential: false);
            Assert.All(notes, n => Assert.DoesNotContain(pat, n));
        }
        finally
        {
            Environment.SetEnvironmentVariable("EIP_AZURE_DEVOPS_PAT", previous);
        }
    }
}
