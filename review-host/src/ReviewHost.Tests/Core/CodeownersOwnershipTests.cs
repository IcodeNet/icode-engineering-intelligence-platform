using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// <see cref="CodeownersOwnership"/> against the examples of GitHub's CODEOWNERS documentation, and the ways it must not grant ownership that GitHub would not.
/// </summary>
public class CodeownersOwnershipTests
{
    // The example file of GitHub's documentation, shortened to the lines that matter here.
    private const string Example = """
        # In this example, @octocat owns any file in the /apps directory in the root of your repository except for the /apps/github subdirectory.
        * @global-owner1 @global-owner2
        *.js @js-owner #This is an inline comment.
        *.go docs@example.com
        **/logs @octocat
        /build/logs/ @doctocat
        docs/* docs@example.com
        apps/ @octocat
        /apps/github
        """;

    private static string Owners(string codeowners, params string[] files)
    {
        var owners = CodeownersOwnership.OwnersOf(codeowners, files);
        return string.Join(",", owners.Logins.OrderBy(l => l, StringComparer.Ordinal).Concat(owners.Teams.OrderBy(t => t, StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("README.md", "global-owner1,global-owner2")]
    [InlineData("src/app.js", "js-owner")]
    [InlineData("a/b/c/deep.js", "js-owner")]
    [InlineData("build/logs/today.txt", "doctocat")]
    [InlineData("docs/getting-started.md", "")]
    [InlineData("docs/build-app/troubleshooting.md", "global-owner1,global-owner2")]
    [InlineData("apps/server.cs", "octocat")]
    [InlineData("src/apps/server.cs", "octocat")]
    [InlineData("apps/github/readme.md", "")]
    [InlineData("service/logs/out.txt", "octocat")]
    [InlineData("service/logs", "octocat")]
    public void FollowsTheExamplesOfGitHubsDocumentation(string file, string expected) =>
        Assert.Equal(expected, Owners(Example, file));

    [Fact]
    public void TheLastMatchingRuleWins_AndARuleWithNoOwnerClearsOwnership()
    {
        Assert.Equal("", Owners("* @everyone\n/docs/\n", "docs/a.md"));
        Assert.Equal("", Owners("/docs/ @a\n/docs/secret.md\n", "docs/secret.md"));
        Assert.Equal("a", Owners("/docs/ @a\n/docs/secret.md\n", "docs/other.md"));
    }

    [Fact]
    public void ANameWithoutASlashMatchesAtAnyDepth_AndADirectoryNameMatchesItsWholeSubtree()
    {
        Assert.Equal("js", Owners("*.js @js\n", "a/b/c.js"));
        Assert.Equal("o", Owners("docs @o\n", "a/docs/b/c.md"));
        Assert.Equal("o", Owners("docs/ @o\n", "a/docs/b/c.md"));
        Assert.Equal("o", Owners("/docs @o\n", "docs/b/c.md"));
        Assert.Equal("", Owners("/docs @o\n", "a/docs/b/c.md"));
        Assert.Equal("o", Owners("src/Orders @o\n", "src/Orders/Cart.cs"));
        Assert.Equal("", Owners("src/Orders @o\n", "other/src/Orders/Cart.cs"));
    }

    [Fact]
    public void AStarStaysInOneFolder_AndADoubleStarCrossesFolders()
    {
        Assert.Equal("o", Owners("/docs/* @o\n", "docs/a.md"));
        Assert.Equal("", Owners("/docs/* @o\n", "docs/x/a.md"));
        Assert.Equal("o", Owners("/docs/** @o\n", "docs/x/y/a.md"));
        Assert.Equal("", Owners("/docs/** @o\n", "docs"));
        Assert.Equal("o", Owners("/a/**/z.md @o\n", "a/z.md"));
        Assert.Equal("o", Owners("/a/**/z.md @o\n", "a/b/c/z.md"));
        Assert.Equal("o", Owners("**/z.md @o\n", "q/z.md"));
    }

    [Fact]
    public void AWildcardNameAlsoMatchesAFolderOfThatNameAndItsContents_ButABareStarDoesNot()
    {
        Assert.Equal("x", Owners("/src/gen* @x\n", "src/generated/a.cs"));
        Assert.Equal("x", Owners("/src/gen* @x\n", "src/gen.cs"));
        Assert.Equal("", Owners("/src/gen* @x\n", "src/other/a.cs"));
        Assert.Equal("x", Owners("docs/* @x\n", "docs/a.md"));
        Assert.Equal("", Owners("docs/* @x\n", "docs/sub/a.md"));
        Assert.Equal("x", Owners("* @x\n", "any/depth/a.md"));
    }

    [Fact]
    public void ThePathMustEndWhereThePatternEnds_EvenWithATrailingNewlineInThePath()
    {
        Assert.Equal("", Owners("/docs @x\n", "docs\n"));
        Assert.Equal("", Owners("*.cs @x\n", "a.cs\n"));
    }

    [Fact]
    public void MatchingIsCaseSensitive()
    {
        Assert.Equal("", Owners("/Docs/ @o\n", "docs/a.md"));
        Assert.Equal("", Owners("*.JS @o\n", "a.js"));
    }

    [Fact]
    public void AnOwnerAfterAnInlineCommentDoesNotCount()
    {
        Assert.Equal("a", Owners("*.cs @a # @b\n", "x.cs"));
        Assert.Equal("a", Owners("*.cs @a #@b\n", "x.cs"));
        Assert.Equal("", Owners("# * @a\n", "x.cs"));
    }

    [Fact]
    public void TeamsAreReturnedWithoutTheAt_AndEmailsOwnNoLogin()
    {
        var owners = CodeownersOwnership.OwnersOf("src/ @acme-co/orders-team @Carl docs@example.com\n", ["src/a.cs"]);
        Assert.Equal(new[] { "acme-co/orders-team" }, owners.Teams.ToArray());
        Assert.Equal(new[] { "Carl" }, owners.Logins.ToArray());
    }

    [Theory]
    [InlineData("!src/ @a\n")]
    [InlineData("src/[ab].cs @a\n")]
    [InlineData("src/\\*.cs @a\n")]
    [InlineData("src/ @a not-an-owner\n")]
    [InlineData("src/ @a @bad_name!\n")]
    [InlineData("src/ @acme/..\n")]
    [InlineData("a/b**c @a\n")]
    public void AnUnsupportedPatternOrOwnerMakesTheWholeFileCountAsNoOwners(string text) =>
        Assert.Equal("", Owners("* @everyone\n" + text, "src/a.cs"));

    [Fact]
    public void NoTextNoFilesOrAnOversizedFileGiveNoOwners()
    {
        Assert.Empty(CodeownersOwnership.OwnersOf(null, ["a"]).Logins);
        Assert.Empty(CodeownersOwnership.OwnersOf("* @a\n", []).Logins);
        Assert.Empty(CodeownersOwnership.OwnersOf(new string('#', 4 * 1024 * 1024), ["a"]).Logins);
    }

    [Fact]
    public void OwnersOfAllChangedFilesAreCombined()
    {
        Assert.Equal("a,b", Owners("/x/ @a\n/y/ @b\n", "x/1", "y/2", "z/3"));
    }

    // Git allows a backslash in a file name, so x\docs\y is one file in the root, not a file in a folder docs. For the files of a change, a changed name
    // with a backslash gives no owner for any changed file, as a name that is not valid UTF-8 does, because reading it either way could grant the wrong owner.
    [Fact]
    public void ANameWithABackslash_GetsNoOwner_AndNeitherDoTheOtherFiles()
    {
        const string codeowners = "* @all\ndocs/ @docs-owner\n";
        static string OfChange(string text, params string[] files)
        {
            var owners = CodeownersOwnership.OwnersOfChange(text, files);
            return string.Join(",", owners.Logins.OrderBy(l => l, StringComparer.Ordinal).Concat(owners.Teams));
        }

        Assert.Equal("", OfChange(codeowners, "x\\docs\\y"));
        Assert.Equal("", OfChange(codeowners, "README.md", "x\\docs\\y"));
        Assert.Equal("", OfChange(codeowners, "README.md", "\"src/bad\\377.js\""));
        Assert.Equal("docs-owner", OfChange(codeowners, "docs/a.md"));
        Assert.Equal("all", OfChange(codeowners, "x/y"));
    }
}
