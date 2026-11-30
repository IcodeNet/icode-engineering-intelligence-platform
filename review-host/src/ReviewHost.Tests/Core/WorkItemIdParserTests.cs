// Tests for WorkItemIdParser (Azure DevOps refs in PR text).

using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class WorkItemIdParserTests
{
    [Fact]
    public void ParseAzureDevOpsIds_EmptyOrNull_ReturnsEmpty()
    {
        Assert.Empty(WorkItemIdParser.ParseAzureDevOpsIds(null));
        Assert.Empty(WorkItemIdParser.ParseAzureDevOpsIds(""));
        Assert.Empty(WorkItemIdParser.ParseAzureDevOpsIds("   "));
    }

    [Fact]
    public void ParseAzureDevOpsIds_OneRef_ReturnsId()
    {
        var ids = WorkItemIdParser.ParseAzureDevOpsIds("Fixes AB#123");
        Assert.Single(ids);
        Assert.Equal(123, ids[0]);
    }

    [Fact]
    public void ParseAzureDevOpsIds_MultipleRefs_ReturnsDistinctIds()
    {
        var ids = WorkItemIdParser.ParseAzureDevOpsIds("AB#1 and Proj#2 and AB#1 again");
        Assert.Equal(2, ids.Count);
        Assert.Contains(1, ids);
        Assert.Contains(2, ids);
    }

    [Fact]
    public void ParseAzureDevOpsIds_PlainHash_Ignored()
    {
        // Plain #456 without prefix is GitHub-style; we only parse prefix#id for ADO
        var ids = WorkItemIdParser.ParseAzureDevOpsIds("See #456");
        Assert.Empty(ids);
    }

    [Fact]
    public void ParseAzureDevOpsIds_ProjectStyleRef_Parsed()
    {
        var ids = WorkItemIdParser.ParseAzureDevOpsIds("org/project#789");
        Assert.Single(ids);
        Assert.Equal(789, ids[0]);
    }
}
