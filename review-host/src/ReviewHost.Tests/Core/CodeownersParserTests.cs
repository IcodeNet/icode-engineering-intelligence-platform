using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class CodeownersParserTests : IDisposable
{
    private readonly string _repoRoot;

    public CodeownersParserTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), $"eip-codeowners-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_repoRoot, true); } catch { }
    }

    private void WriteCodeowners(string content, string relativePath = "CODEOWNERS")
    {
        var dir = Path.GetDirectoryName(Path.Combine(_repoRoot, relativePath));
        if (dir != null) Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(_repoRoot, relativePath), content);
    }

    [Fact]
    public void FindCodeownersFile_RootLocation()
    {
        WriteCodeowners("* @alice");
        var result = CodeownersParser.FindCodeownersFile(_repoRoot);
        Assert.NotNull(result);
        Assert.EndsWith("CODEOWNERS", result);
    }

    [Fact]
    public void FindCodeownersFile_GitHubLocation()
    {
        WriteCodeowners("* @alice", ".github/CODEOWNERS");
        var result = CodeownersParser.FindCodeownersFile(_repoRoot);
        Assert.NotNull(result);
        Assert.Contains(".github", result);
    }

    [Fact]
    public void FindCodeownersFile_None_ReturnsNull()
    {
        var result = CodeownersParser.FindCodeownersFile(_repoRoot);
        Assert.Null(result);
    }

    [Fact]
    public void GetSuggestedReviewers_NoCodeowners_ReturnsEmpty()
    {
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "src/app.ts" });
        Assert.Empty(result.SuggestedReviewers);
    }

    [Fact]
    public void GetSuggestedReviewers_NoChangedFiles_ReturnsEmpty()
    {
        WriteCodeowners("* @alice");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, Array.Empty<string>());
        Assert.Empty(result.SuggestedReviewers);
    }

    [Fact]
    public void GetSuggestedReviewers_WildcardRule_MatchesSingleSegmentFiles()
    {
        WriteCodeowners("* @alice @bob");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "file.txt" });
        Assert.Equal(2, result.SuggestedReviewers.Count);
        Assert.Contains(result.SuggestedReviewers, r => r.Login == "alice");
        Assert.Contains(result.SuggestedReviewers, r => r.Login == "bob");
    }

    [Fact]
    public void GetSuggestedReviewers_DoubleStarWildcard_MatchesDeepPaths()
    {
        WriteCodeowners("** @alice");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "src/deep/file.ts" });
        Assert.Single(result.SuggestedReviewers);
        Assert.Equal("alice", result.SuggestedReviewers[0].Login);
    }

    [Fact]
    public void GetSuggestedReviewers_LastRuleWins()
    {
        WriteCodeowners("* @alice\nsrc/* @bob");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "src/app.ts" });
        Assert.Contains(result.SuggestedReviewers, r => r.Login == "bob");
    }

    [Fact]
    public void GetSuggestedReviewers_TeamOwner_ParsedAsTeam()
    {
        WriteCodeowners("* @org/team-a");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "file.txt" });
        Assert.Single(result.SuggestedReviewers);
        Assert.Equal("@org/team-a", result.SuggestedReviewers[0].Team);
        Assert.Null(result.SuggestedReviewers[0].Login);
    }

    [Fact]
    public void GetSuggestedReviewers_IgnoresComments()
    {
        WriteCodeowners("# comment line\n* @alice");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "file.txt" });
        Assert.Single(result.SuggestedReviewers);
    }

    [Fact]
    public void GetSuggestedReviewers_DeduplicatesOwners()
    {
        WriteCodeowners("* @alice\nsrc/* @alice");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "src/app.ts" });
        Assert.Single(result.SuggestedReviewers);
    }

    [Fact]
    public void GetSuggestedReviewers_MultipleFiles_CollectsUnique()
    {
        WriteCodeowners("src/* @alice\ndocs/* @bob");
        var result = CodeownersParser.GetSuggestedReviewers(_repoRoot, new[] { "src/a.ts", "docs/readme.md" });
        Assert.Equal(2, result.SuggestedReviewers.Count);
    }
}
