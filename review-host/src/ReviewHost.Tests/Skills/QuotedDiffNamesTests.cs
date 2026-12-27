using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

/// <summary>The diff readers outside <c>UnifiedDiffLines</c> that read a path from a header decode git's C-quoting the same way.</summary>
public class QuotedDiffNamesTests
{
    private const string Name = "src/acme/Caf\u00e9.cs";

    // A new file of two added lines whose name git writes C-quoted (é as the octal UTF-8 bytes \303\251).
    private static readonly string Diff = string.Join('\n',
        "diff --git \"a/src/acme/Caf\\303\\251.cs\" \"b/src/acme/Caf\\303\\251.cs\"", "new file mode 100644", "--- /dev/null",
        "+++ \"b/src/acme/Caf\\303\\251.cs\"", "@@ -0,0 +1,2 @@", "+class Cafe {", "+}") + "\n";

    [Fact]
    public void DependencyReview_ReadsAQuotedNewLockfile()
    {
        var diff = Diff.Replace("Caf\\303\\251.cs", "caf\\303\\251/package-lock.json", StringComparison.Ordinal);
        Assert.Equal(new[] { "src/acme/caf\u00e9/package-lock.json" }, DependencyReviewSkill.NewFilesInDiff(diff));
    }

    [Fact]
    public void AiInventory_CreatedFiles_ReadsQuotedNewFilesAndRenameTargets()
    {
        var diff = string.Join('\n',
            "diff --git \"a/.cursor/caf\\303\\251/mcp.json\" \"b/.cursor/caf\\303\\251/mcp.json\"", "new file mode 100644",
            "diff --git a/tools/mcp.json \"b/.vscode/\\303\\251/mcp.json\"", "similarity index 90%", "rename from tools/mcp.json",
            "rename to \".vscode/\\303\\251/mcp.json\"") + "\n";
        Assert.Equal(new[] { ".cursor/caf\u00e9/mcp.json", ".vscode/\u00e9/mcp.json" }, AiInventorySkill.CreatedFiles(diff));
    }

    // A name that is not valid UTF-8 (the byte 0xFF) is keyed as git quotes it; the AI use inventory classifies it as it reads as text.
    [Fact]
    public void AiInventory_ClassifiesANameThatIsNotValidUtf8_AsItReadsAsText()
    {
        Assert.Equal(ReviewHost.Skills.AiInventory.SourceKind.Python, ReviewHost.Skills.AiInventory.AiInventoryPatterns.KindOf("\"src/bad\\377.py\""));
        Assert.True(ReviewHost.Skills.AiInventory.AiInventoryPatterns.IsMcpConfigFile("\"bad\\377/mcp.json\""));
        Assert.False(ReviewHost.Skills.AiInventory.AiInventoryPatterns.ReadsModelNames("\"bad\\377/package-lock.json\""));
        Assert.Equal("x\uFFFD/.cursor", AiInventorySkill.AssistantLocation("\"x\\377/.cursor/mcp.json\""));
    }

    // A new file whose name git writes in quotes, with one added line that branches and opens a brace. Each reader keys it by the decoded name.
    private static string Scored(string quoted) => string.Join('\n',
        $"diff --git \"a/{quoted}\" \"b/{quoted}\"", "new file mode 100644", "--- /dev/null", $"+++ \"b/{quoted}\"", "@@ -0,0 +1,2 @@",
        "+if (a && b) {", "+}") + "\n";

    public static TheoryData<string, string> QuotedNames => new()
    {
        // é as the octal UTF-8 bytes \303\251: decoded.
        { "src/acme/Caf\\303\\251.cs", Name },
        // The byte 0xFF, which is not valid UTF-8 (the usual way of writing text as bytes): kept as git wrote it, quotes and escapes included.
        { "src/acme/bad\\377.cs", "\"src/acme/bad\\377.cs\"" },
    };

    [Theory]
    [MemberData(nameof(QuotedNames))]
    public void AstMetricsHunks_KeyAQuotedName_AsTheDiffReaderDoes(string quoted, string key)
    {
        Assert.Equal(new[] { key }, ReviewHost.Skills.AstMetrics.DiffHunkParser.Parse(Scored(quoted)).Keys);
    }

    [Theory]
    [MemberData(nameof(QuotedNames))]
    public void CognitiveComplexity_KeysAQuotedName_AsTheDiffReaderDoes(string quoted, string key)
    {
        var (_, perFile, _) = ReviewHost.Skills.Dimensions.CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(Scored(quoted));
        Assert.Equal(key, Assert.Single(perFile).File);
    }

    [Theory]
    [MemberData(nameof(QuotedNames))]
    public void NestingDepth_KeysAQuotedName_AsTheDiffReaderDoes(string quoted, string key)
    {
        var (_, perFile) = ReviewHost.Skills.Dimensions.NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(Scored(quoted));
        Assert.Equal(key, Assert.Single(perFile).File);
    }

    [Theory]
    [MemberData(nameof(QuotedNames))]
    public void ComponentComplexity_KeysAQuotedName_AsTheDiffReaderDoes(string quoted, string key)
    {
        var (_, _, _, contributions) = ReviewHost.Skills.Dimensions.ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(Scored(quoted));
        Assert.Equal(key, Assert.Single(contributions).File);
    }

    [Theory]
    [MemberData(nameof(QuotedNames))]
    public void CallViewChangedLines_KeyAQuotedName_AsTheDiffReaderDoes(string quoted, string key)
    {
        var lines = ReviewHost.Skills.CallGraph.ChangeCallViewBuilder.ChangedLines(Scored(quoted));
        Assert.Equal(new[] { 1, 2 }, lines[key].Order());
        Assert.Single(lines);
    }

    // A name with a space at the end, which git ends with a tab, keeps its space in every reader, as in the changed-file list.
    [Fact]
    public void ATrailingSpace_StaysPartOfTheName_InEveryReader()
    {
        const string name = "src/acme trail ";
        var diff = string.Join('\n', $"diff --git a/{name} b/{name}", "new file mode 100644", "--- /dev/null", $"+++ b/{name}\t", "@@ -0,0 +1,2 @@",
            "+if (a && b) {", "+}") + "\n";

        Assert.Equal(new[] { name }, ReviewHost.Skills.AstMetrics.DiffHunkParser.Parse(diff).Keys);
        Assert.Equal(name, Assert.Single(ReviewHost.Skills.Dimensions.CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(diff).PerFile).File);
        Assert.Equal(name, Assert.Single(ReviewHost.Skills.Dimensions.NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(diff).PerFile).File);
        Assert.Equal(name, Assert.Single(ReviewHost.Skills.Dimensions.ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(diff).Contributions).File);
        Assert.Equal(new[] { name }, ReviewHost.Skills.CallGraph.ChangeCallViewBuilder.ChangedLines(diff).Keys);
    }

    // One new file of two added lines that branch and open a brace, its name as git writes it in a header (quoted or not).
    private static string Section(string gitName) => string.Join('\n',
        $"diff --git a/{gitName} b/{gitName}", "new file mode 100644", "--- /dev/null", $"+++ b/{gitName}", "@@ -0,0 +1,2 @@", "+if (a && b) {", "+}");

    private static string Quoted(string name) => $"\"{name}\"";

    // Files whose names differ only in letter case are different files on Linux: é and É as octal bytes, and A and a.
    [Fact]
    public void NamesThatDifferOnlyInCase_KeepTheirOwnEntries()
    {
        var diff = string.Join('\n',
            Section("src/A.cs"), Section("src/a.cs"),
            $"diff --git {Quoted("a/src/\\303\\251.cs")} {Quoted("b/src/\\303\\251.cs")}", "new file mode 100644", "--- /dev/null",
            $"+++ {Quoted("b/src/\\303\\251.cs")}", "@@ -0,0 +1,2 @@", "+if (a && b) {", "+}",
            $"diff --git {Quoted("a/src/\\303\\211.cs")} {Quoted("b/src/\\303\\211.cs")}", "new file mode 100644", "--- /dev/null",
            $"+++ {Quoted("b/src/\\303\\211.cs")}", "@@ -0,0 +1,2 @@", "+if (a && b) {", "+}") + "\n";
        var names = new[] { "src/A.cs", "src/a.cs", "src/\u00e9.cs", "src/\u00c9.cs" }.Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(names, ReviewHost.Skills.AstMetrics.DiffHunkParser.Parse(diff).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(names, ReviewHost.Skills.Dimensions.CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(diff).PerFile.Select(f => f.File).Order(StringComparer.Ordinal));
        Assert.Equal(names, ReviewHost.Skills.Dimensions.NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(diff).PerFile.Select(f => f.File).Order(StringComparer.Ordinal));
    }

    // A folder named dev/null is an ordinary folder; only the header +++ /dev/null names no file.
    [Fact]
    public void ADevNullFolder_KeepsItsRanges()
    {
        var diff = Section("src/dev/null.cs") + "\n";

        Assert.Equal(new[] { new ReviewHost.Skills.AstMetrics.DiffHunkParser.ChangedRange(1, 2) }, ReviewHost.Skills.AstMetrics.DiffHunkParser.Parse(diff)["src/dev/null.cs"]);
    }

    // An added line whose text starts with "++ " is written "+++ " in the diff. Inside a hunk it is code, so it neither changes the file nor
    // resets the nesting; the next section's header still names the next file.
    [Fact]
    public void AnAddedLineThatLooksLikeAHeader_IsContent()
    {
        var diff = string.Join('\n',
            "diff --git a/src/x.cs b/src/x.cs", "new file mode 100644", "--- /dev/null", "+++ b/src/x.cs", "@@ -0,0 +1,4 @@",
            "+if (a) {", "+++ b/src/other.cs if (b) {", "+}", "+}",
            "@@ -10,1 +12,1 @@", "-old", "+if (c && d) { }",
            Section("src/y.cs")) + "\n";

        Assert.Equal(new[] { "src/x.cs", "src/y.cs" }, ReviewHost.Skills.AstMetrics.DiffHunkParser.Parse(diff).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { new ReviewHost.Skills.AstMetrics.DiffHunkParser.ChangedRange(1, 4), new ReviewHost.Skills.AstMetrics.DiffHunkParser.ChangedRange(12, 12) },
            ReviewHost.Skills.AstMetrics.DiffHunkParser.Parse(diff)["src/x.cs"]);
        var cognitive = ReviewHost.Skills.Dimensions.CognitiveComplexityAnalyzer.ComputeCognitiveComplexityWithLocations(diff).PerFile.ToDictionary(f => f.File);
        // src/x.cs: if (1), the header-like line's if at nesting 1 (2), and if with && at nesting 0 (2); src/y.cs: if with && (2).
        Assert.Equal(5, cognitive["src/x.cs"].Score);
        Assert.Equal(new[] { "src/x.cs", "src/y.cs" }, cognitive.Keys.Order(StringComparer.Ordinal));
        var nesting = ReviewHost.Skills.Dimensions.NestingDepthAnalyzer.ComputeMaxNestingDepthWithLocations(diff).PerFile.ToDictionary(f => f.File);
        Assert.Equal((2, 2), (nesting["src/x.cs"].MaxDepth, nesting["src/x.cs"].Line));
        var signals = ReviewHost.Skills.Dimensions.ComponentComplexityAnalyzer.AnalyzeDiffComplexitySignalsWithLocations(diff).Contributions;
        Assert.Equal(new[] { "src/x.cs", "src/y.cs" }, signals.Select(c => c.File).Distinct().Order(StringComparer.Ordinal));
    }

    // The PR risk dimensions that group by folder read a backslash as "/" and keep a space at either end, which is part of a name git writes.
    [Theory]
    [InlineData("src/acme trail ", "src/acme trail ")]
    [InlineData(" src/lead.cs", " src/lead.cs")]
    [InlineData("src\\x.js", "src/x.js")]
    public void DiffAnalysisHelpers_NormalizePath_KeepsSpaces(string path, string expected)
    {
        Assert.Equal(expected, ReviewHost.Skills.Dimensions.DiffAnalysisHelpers.NormalizePath(path));
    }
}
