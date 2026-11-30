// Tests for Azure DevOps work item context provider.

using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class AzureDevOpsApiWorkItemProviderTests
{
    [Fact]
    public async Task GetContextAsync_EmptyIds_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var cred = new AzureDevOpsCredential(useBearer: false, "test-pat");
        var result = await provider.GetContextAsync([], "org", "proj", cred);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetContextAsync_NullCredential_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var result = await provider.GetContextAsync([123], "org", "proj", null);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetContextAsync_EmptyOrg_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var cred = new AzureDevOpsCredential(useBearer: false, "test-pat");
        var result = await provider.GetContextAsync([123], "", "proj", cred);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetContextAsync_EmptyProject_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var cred = new AzureDevOpsCredential(useBearer: false, "test-pat");
        var result = await provider.GetContextAsync([123], "org", "", cred);
        Assert.Null(result);
    }
}
