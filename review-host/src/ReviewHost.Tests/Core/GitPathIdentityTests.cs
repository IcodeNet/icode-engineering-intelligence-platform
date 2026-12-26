using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// A path read from git output keeps its identity: a backslash is part of a name (git separates folders with <c>/</c> only), so <c>src\x.js</c>
/// and <c>src/x.js</c> are two files; globs match the path as written; and the header and hunk rules of <see cref="UnifiedDiffLines"/> hold for copies
/// and combined diffs.
/// </summary>
public class GitPathIdentityTests
{
    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    [Fact]
    public void ABackslashName_AndTheSlashName_StaySeparateFiles()
    {
        var diff = Diff(
            "diff --git \"a/src\\\\x.js\" \"b/src\\\\x.js\"", "new file mode 100644", "--- /dev/null", "+++ \"b/src\\\\x.js\"", "@@ -0,0 +1 @@", "+backslash",
            "diff --git a/src/x.js b/src/x.js", "--- a/src/x.js", "+++ b/src/x.js", "@@ -1 +1,2 @@", " keep", "+slash");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(new[] { "src\\x.js", "src/x.js" }, added.Order);
        Assert.Equal(new[] { (1, "backslash") }, added.ByFile["src\\x.js"].Select(l => (l.Number, l.Text)));
        Assert.Equal(new[] { (2, "slash") }, added.ByFile["src/x.js"].Select(l => (l.Number, l.Text)));
        Assert.Equal(new[] { new LineRange(1, 1) }, added.Hunks["src\\x.js"]);
    }

    [Fact]
    public void PathExclusion_DoesNotTakeABackslashForAFolder()
    {
        string[] vendor = ["vendor/**"];
        Assert.False(PathExclusion.IsExcluded(vendor, "vendor\\evil.js"));
        Assert.True(PathExclusion.IsExcluded(vendor, "vendor/evil.js"));
        Assert.True(PathExclusion.IsExcluded(PathExclusion.DefaultExclude, "src/vendor/a.js"));
        Assert.False(PathExclusion.IsExcluded(PathExclusion.DefaultExclude, "src\\vendor\\a.js"));

        var diff = Diff(
            "diff --git \"a/vendor\\\\evil.js\" \"b/vendor\\\\evil.js\"", "new file mode 100644", "--- /dev/null", "+++ \"b/vendor\\\\evil.js\"", "@@ -0,0 +1 @@", "+x");
        Assert.Same(diff, UnifiedDiffLines.RemoveFiles(diff, p => PathExclusion.IsExcluded(vendor, p)));
    }

    [Theory]
    // ** matches a line feed in a name, and no glob matches a name only because of a line feed at its end.
    [InlineData("dist/**", "dist/acme\n/mcp.json", true)]
    [InlineData("**/mcp.json", "dist/acme\n/mcp.json", true)]
    [InlineData("dist/*", "dist/acme\nx", true)]
    [InlineData("*.js", "acme.js\n", false)]
    [InlineData("**/*.js", "src/acme.js\n", false)]
    [InlineData("src/**", "src/acme.js", true)]
    public void Globs_MatchTheWholePath_LineFeedsIncluded(string glob, string path, bool matches)
    {
        Assert.Equal(matches, CustomRuleGlob.Matches(glob, path));
        Assert.Equal(matches, CustomRuleGlob.MatchesGitPath(glob, path));
        Assert.Equal(matches, CustomRuleGlob.MatchesCaseSensitive(glob, path));
        Assert.Equal(matches, CustomRuleGlob.ToRegex(glob).IsMatch(path));
    }

    [Fact]
    public void RemoveFiles_TakesTheCopyTarget_OverTheSplitOfTheDiffGitLine()
    {
        // A 100% copy of x to "q b/z": the diff --git line alone splits at the last " b/" and reads "z".
        var diff = Diff(
            "diff --git a/x b/q b/z", "similarity index 100%", "copy from x", "copy to q b/z",
            "diff --git a/src/keep.ts b/src/keep.ts", "--- a/src/keep.ts", "+++ b/src/keep.ts", "@@ -1 +1 @@", "-a", "+b");
        var seen = new List<string>();

        var result = UnifiedDiffLines.RemoveFiles(diff, p => { seen.Add(p); return p == "q b/z"; });

        Assert.Contains("q b/z", seen);
        Assert.DoesNotContain("z", seen);
        Assert.Equal(Diff("diff --git a/src/keep.ts b/src/keep.ts", "--- a/src/keep.ts", "+++ b/src/keep.ts", "@@ -1 +1 @@", "-a", "+b"), result);
    }

    [Theory]
    [InlineData("diff --cc src/b.ts")]
    [InlineData("diff --combined src/b.ts")]
    public void ACombinedDiffHeader_EndsAHunkWhoseCountsAreNotSpent(string header)
    {
        // The hunk of a.ts promises three new lines but holds two; the combined section after it is not read as part of it.
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts", "--- a/src/a.ts", "+++ b/src/a.ts", "@@ -1,1 +1,3 @@", " keep", "+added",
            header, "--- a/src/b.ts", "+++ b/src/b.ts", "@@@ -1,1 -1,1 +1,2 @@@", "  keep", "++merged");

        var added = UnifiedDiffLines.ParseAddedLines(diff);
        Assert.Equal(new[] { (2, "added") }, added.ByFile["src/a.ts"].Select(l => (l.Number, l.Text)));
        Assert.Contains("src/a.ts", added.UnparsedFiles);
        Assert.Contains("src/b.ts", added.UnparsedFiles);

        var kept = UnifiedDiffLines.RemoveFiles(diff, p => p == "src/b.ts");
        Assert.Equal(Diff("diff --git a/src/a.ts b/src/a.ts", "--- a/src/a.ts", "+++ b/src/a.ts", "@@ -1,1 +1,3 @@", " keep", "+added"), kept);
    }
}
