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

    [Theory]
    // Only the ASCII digits 0 to 9 make an ID: Arabic-Indic digits (U+0661, U+0662) and fullwidth digits (U+FF11, U+FF12) do not.
    [InlineData("Fixes AB#\u0661\u0662")]
    [InlineData("Fixes AB#\uFF11\uFF12")]
    // An ID that goes on in other digits is skipped, not read as its ASCII start: AB#1 followed by the Arabic-Indic two (U+0662).
    [InlineData("Fixes AB#1\u0662")]
    [InlineData("Fixes AB#12\u0662")]
    // An ID too large for an int is skipped, not an error.
    [InlineData("Fixes AB#99999999999")]
    public void ParseAzureDevOpsIds_NonAsciiOrTooLargeId_Ignored(string text)
    {
        Assert.Empty(WorkItemIdParser.ParseAzureDevOpsIds(text));
    }

    [Fact]
    public void ParseAzureDevOpsIds_MixedDigitIdBesideANormalOne_KeepsTheNormalOne()
    {
        var ids = WorkItemIdParser.ParseAzureDevOpsIds("AB#1\u0662 and AB#1");
        Assert.Equal([1], ids);
        Assert.Empty(WorkItemIdParser.ParseAzureDevOpsIds("AB#1\u0662"));
    }

    [Fact]
    public void ParseAzureDevOpsIds_TooLargeIdBesideANormalOne_KeepsTheNormalOne()
    {
        var ids = WorkItemIdParser.ParseAzureDevOpsIds("AB#99999999999 and AB#5");
        Assert.Equal([5], ids);
    }
}
