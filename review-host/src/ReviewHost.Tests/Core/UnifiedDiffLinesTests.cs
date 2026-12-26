using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class UnifiedDiffLinesTests
{
    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    [Fact]
    public void ModifiedFile_ReportsNewFileLineNumbers_AcrossContextAndDeletedLines()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -10,6 +10,6 @@ function f() {",
            " keep10",
            "-old11",
            "+new11",
            " keep12",
            "-old13",
            "-old14",
            "+new13",
            "+new14",
            " keep15");

        var lines = UnifiedDiffLines.ParseAddedLines(diff).ByFile["src/a.ts"];

        Assert.Equal(new[] { (11, "new11"), (13, "new13"), (14, "new14") }, lines.Select(l => (l.Number, l.Text)).ToArray());
    }

    [Fact]
    public void MultipleHunksAndFiles_EachStartFromTheirOwnHeader()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,3 @@",
            " one",
            "+inserted2",
            " two",
            "@@ -40,2 +41,3 @@",
            " ctx41",
            " ctx42",
            "+inserted43",
            "diff --git a/b.ts b/b.ts",
            "--- /dev/null",
            "+++ b/b.ts",
            "@@ -0,0 +1,2 @@",
            "+first",
            "+second");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(new[] { "src/a.ts", "b.ts" }, added.Order.ToArray());
        Assert.Equal(new[] { 2, 43 }, added.ByFile["src/a.ts"].Select(l => l.Number).ToArray());
        Assert.Equal(new[] { 1, 2 }, added.ByFile["b.ts"].Select(l => l.Number).ToArray());
    }

    [Fact]
    public void CrLfDiff_DropsTheCarriageReturnAndKeepsTheNumbers()
    {
        var diff = "diff --git a/a.ts b/a.ts\r\n--- a/a.ts\r\n+++ b/a.ts\r\n@@ -1,2 +1,3 @@\r\n ctx\r\n+added2\r\n+added3\r\n";

        var lines = UnifiedDiffLines.ParseAddedLines(diff).ByFile["a.ts"];

        Assert.Equal(new[] { (2, "added2"), (3, "added3") }, lines.Select(l => (l.Number, l.Text)).ToArray());
    }

    [Fact]
    public void NoNewlineMarker_IsNotALine()
    {
        var diff = Diff(
            "--- a/a.ts",
            "+++ b/a.ts",
            "@@ -1,2 +1,2 @@",
            " ctx",
            "-old",
            "\\ No newline at end of file",
            "+new",
            "\\ No newline at end of file",
            "diff --git a/b.ts b/b.ts",
            "--- a/b.ts",
            "+++ b/b.ts",
            "@@ -5,1 +5,2 @@",
            " c5",
            "+n6");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(new[] { (2, "new") }, added.ByFile["a.ts"].Select(l => (l.Number, l.Text)).ToArray());
        Assert.Equal(new[] { (6, "n6") }, added.ByFile["b.ts"].Select(l => (l.Number, l.Text)).ToArray());
    }

    [Fact]
    public void AddedLineThatLooksLikeAFileHeader_IsContent()
    {
        var diff = Diff("--- a/n.txt", "+++ b/n.txt", "@@ -0,0 +1,2 @@", "+++ b/other.txt", "+second");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(new[] { "n.txt" }, added.Order.ToArray());
        Assert.Equal(new[] { 1, 2 }, added.ByFile["n.txt"].Select(l => l.Number).ToArray());
    }

    [Fact]
    public void DeletedFile_AndEmptyDiff_HaveNoAddedLines()
    {
        Assert.Empty(UnifiedDiffLines.ParseAddedLines(null).Order);
        Assert.Empty(UnifiedDiffLines.ParseAddedLines("").Order);
        Assert.Empty(UnifiedDiffLines.ParseAddedLines(Diff("--- a/x.ts", "+++ /dev/null", "@@ -1,1 +0,0 @@", "-gone")).Order);
    }

    [Fact]
    public void AddedLinesOutsideAHunk_MarkTheFileUnparsed()
    {
        var added = UnifiedDiffLines.ParseAddedLines("+++ b/a.ts\n+orphan\n");

        Assert.Empty(added.Order);
        Assert.Contains("a.ts", added.UnparsedFiles);
    }

    [Fact]
    public void WellFormedDiff_HasNoUnparsedFiles()
    {
        var diff = Diff("diff --git a/a.ts b/a.ts", "--- a/a.ts", "+++ b/a.ts", "@@ -1,1 +1,2 @@", " c", "+n",
            "diff --git a/b.ts b/b.ts", "--- a/b.ts", "+++ b/b.ts", "@@ -1,1 +1,1 @@", "-x", "+y");

        Assert.Empty(UnifiedDiffLines.ParseAddedLines(diff).UnparsedFiles);
    }

    [Fact]
    public void CombinedDiff_MarksTheFileUnparsed()
    {
        var diff = Diff("diff --cc a.ts", "--- a/a.ts", "+++ b/a.ts", "@@@ -1,2 -1,2 +1,3 @@@", "  c", "++merged", "  d");

        Assert.Contains("a.ts", UnifiedDiffLines.ParseAddedLines(diff).UnparsedFiles);
    }

    [Fact]
    public void HunkCountTooLarge_DoesNotSwallowTheNextFile_AndMarksTheFirstUnparsed()
    {
        var diff = Diff("diff --git a/a.ts b/a.ts", "--- a/a.ts", "+++ b/a.ts", "@@ -1,1 +1,5 @@", " c", "+n2",
            "diff --git a/b.ts b/b.ts", "--- a/b.ts", "+++ b/b.ts", "@@ -1,1 +1,2 @@", " c", "+secret3");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Contains("a.ts", added.UnparsedFiles);
        Assert.DoesNotContain("b.ts", added.UnparsedFiles);
        Assert.Equal(new[] { (2, "n2") }, added.ByFile["a.ts"].Select(l => (l.Number, l.Text)).ToArray());
        Assert.Equal(new[] { (2, "secret3") }, added.ByFile["b.ts"].Select(l => (l.Number, l.Text)).ToArray());
    }

    [Fact]
    public void TruncatedDiff_MarksTheFileUnparsed()
    {
        var diff = Diff("--- a/a.ts", "+++ b/a.ts", "@@ -1,1 +1,9 @@", " c", "+n2");

        Assert.Contains("a.ts", UnifiedDiffLines.ParseAddedLines(diff).UnparsedFiles);
    }

    [Fact]
    public void Hunks_AreTheNewFileRangesIncludingContext_AndFilesListsEveryChangedFile()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -10,3 +10,4 @@ function f() {",
            " keep10",
            "+new11",
            " keep12",
            " keep13",
            "@@ -40,2 +41,2 @@ function g() {",
            "-old41",
            "+new41",
            " keep42",
            "diff --git a/src/gone.ts b/src/gone.ts",
            "--- a/src/gone.ts",
            "+++ /dev/null",
            "@@ -1,1 +0,0 @@",
            "-removed",
            "diff --git a/src/b.ts b/src/b.ts",
            "--- /dev/null",
            "+++ b/src/b.ts",
            "@@ -0,0 +1,2 @@",
            "+one",
            "+two");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(new[] { new LineRange(10, 13), new LineRange(41, 42) }, added.Hunks["src/a.ts"].ToArray());
        Assert.Equal(new[] { new LineRange(1, 2) }, added.Hunks["src/b.ts"].ToArray());
        Assert.DoesNotContain("src/gone.ts", added.Hunks.Keys);
        Assert.Equal(2, added.Files.Count);
        Assert.Contains("src/a.ts", added.Files);
        Assert.Contains("src/b.ts", added.Files);
        Assert.Empty(added.UnparsedFiles);
    }

    [Fact]
    public void NoNewlineMarkerAfterTheLastAddedLine_RecordsTheLastLineOfTheNewFile()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,3 @@",
            " one",
            " two",
            "+three",
            "\\ No newline at end of file");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(3, added.NoFinalNewline["src/a.ts"]);
        Assert.Equal(new[] { (3, "three") }, added.ByFile["src/a.ts"].Select(l => (l.Number, l.Text)).ToArray());
        Assert.Empty(added.UnparsedFiles);
    }

    [Fact]
    public void NoNewlineMarkerOnTheOldSideOnly_IsNotRecordedForTheNewFile()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,2 @@",
            " one",
            "-two",
            "\\ No newline at end of file",
            "+two changed");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Empty(added.NoFinalNewline);
        Assert.Equal(new[] { (2, "two changed") }, added.ByFile["src/a.ts"].Select(l => (l.Number, l.Text)).ToArray());
    }

    [Fact]
    public void NoNewlineMarkerOnBothSides_RecordsTheNewFileLastLine()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,3 @@",
            " one",
            "-two",
            "\\ No newline at end of file",
            "+two changed",
            "+three",
            "\\ No newline at end of file");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(3, added.NoFinalNewline["src/a.ts"]);
    }

    [Fact]
    public void NoNewlineMarkerAfterAContextLine_RecordsThatLine_AndOtherFilesAreNotAffected()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,3 @@",
            "+zero",
            " one",
            " two",
            "\\ No newline at end of file",
            "diff --git a/src/b.ts b/src/b.ts",
            "--- a/src/b.ts",
            "+++ b/src/b.ts",
            "@@ -1,1 +1,2 @@",
            " one",
            "+two");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(3, added.NoFinalNewline["src/a.ts"]);
        Assert.DoesNotContain("src/b.ts", added.NoFinalNewline.Keys);
    }

    [Fact]
    public void NoNewlineMarkerOnTheOldSideBeforeASecondHunk_IsNotRecorded_AndTheSecondHunkKeepsItsLineNumbers()
    {
        // Git writes the marker only at the end of a file, so a marker before another hunk of the same file does not occur in its output.
        // The parser still ties a marker to the line before it and does not let it touch the lines of the next hunk.
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,1 @@",
            " one",
            "-two",
            "\\ No newline at end of file",
            "@@ -10,1 +10,2 @@",
            " ten",
            "+eleven");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Empty(added.NoFinalNewline);
        Assert.Equal(new[] { (11, "eleven") }, added.ByFile["src/a.ts"].Select(l => (l.Number, l.Text)).ToArray());
        Assert.Empty(added.UnparsedFiles);
    }

    [Fact]
    public void NoNewlineMarkerOnTheNewSideBeforeASecondHunk_IsRecordedForThePrecedingLine_NotForTheSecondHunk()
    {
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,1 +1,2 @@",
            " one",
            "+two",
            "\\ No newline at end of file",
            "@@ -10,1 +11,2 @@",
            " ten",
            "+eleven");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(2, added.NoFinalNewline["src/a.ts"]);
        Assert.Equal(new[] { (2, "two"), (12, "eleven") }, added.ByFile["src/a.ts"].Select(l => (l.Number, l.Text)).ToArray());
        Assert.Empty(added.UnparsedFiles);
    }

    [Fact]
    public void FileThatEndsWithANewline_HasNoNoFinalNewlineEntry()
    {
        var diff = Diff("--- a/a.ts", "+++ b/a.ts", "@@ -1,1 +1,2 @@", " one", "+two");

        Assert.Empty(UnifiedDiffLines.ParseAddedLines(diff).NoFinalNewline);
    }

    [Fact]
    public void Hunks_AreCaseInsensitiveByFile()
    {
        var diff = Diff("--- a/Src/A.ts", "+++ b/Src/A.ts", "@@ -1,1 +1,2 @@", " c", "+n");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.True(added.Files.TryGetValue("src/a.ts", out var actual));
        Assert.Equal("Src/A.ts", actual);
        Assert.Equal(new[] { new LineRange(1, 2) }, added.Hunks["src/a.ts"].ToArray());
    }

    // --- RemoveFiles ---

    [Fact]
    public void RemoveFiles_MatchesCQuotedHeaders_ByTheirUnquotedPath()
    {
        var diff = Diff(
            "diff --git \"a/dist/caf\\303\\251\\tx.js\" \"b/dist/caf\\303\\251\\tx.js\"", "--- \"a/dist/caf\\303\\251\\tx.js\"", "+++ \"b/dist/caf\\303\\251\\tx.js\"",
            "@@ -1 +1 @@", "-a", "+b",
            "diff --git \"a/dist/only\\tmode.js\" \"b/dist/only\\tmode.js\"", "old mode 100644", "new mode 100755",
            "diff --git a/src/keep.ts b/src/keep.ts", "--- a/src/keep.ts", "+++ b/src/keep.ts", "@@ -1 +1 @@", "-a", "+b");
        var seen = new List<string>();

        var result = UnifiedDiffLines.RemoveFiles(diff, p => { seen.Add(p); return p.StartsWith("dist/", StringComparison.Ordinal); });

        Assert.Contains("dist/café\tx.js", seen);
        Assert.Contains("dist/only\tmode.js", seen);
        Assert.Equal(Diff("diff --git a/src/keep.ts b/src/keep.ts", "--- a/src/keep.ts", "+++ b/src/keep.ts", "@@ -1 +1 @@", "-a", "+b"), result);
    }

    private static string[] GitDiffOfTwoFiles() =>
    [
        "diff --git a/src/a.ts b/src/a.ts",
        "--- a/src/a.ts",
        "+++ b/src/a.ts",
        "@@ -1,1 +1,2 @@",
        " keep",
        "+added a",
        "diff --git a/dist/b.js b/dist/b.js",
        "--- a/dist/b.js",
        "+++ b/dist/b.js",
        "@@ -1,1 +1,2 @@",
        " keep",
        "+added b"
    ];

    [Fact]
    public void RemoveFiles_DropsTheSectionsThatMatch_AndKeepsTheOthersIntact()
    {
        var diff = Diff(GitDiffOfTwoFiles());

        var result = UnifiedDiffLines.RemoveFiles(diff, p => p.StartsWith("dist/", StringComparison.Ordinal));

        Assert.Equal(Diff(GitDiffOfTwoFiles().Take(6).ToArray()), result);
        Assert.Equal(new[] { "src/a.ts" }, UnifiedDiffLines.ParseAddedLines(result).Order.ToArray());
    }

    [Fact]
    public void RemoveFiles_CanDropTheFirstSection_AndKeepsTheLineBreakAtTheEnd()
    {
        var diff = Diff(GitDiffOfTwoFiles());

        var result = UnifiedDiffLines.RemoveFiles(diff, p => p == "src/a.ts");

        Assert.Equal(Diff(GitDiffOfTwoFiles().Skip(6).ToArray()), result);
    }

    [Fact]
    public void RemoveFiles_WhenNothingMatches_ReturnsTheSameString()
    {
        var diff = Diff(GitDiffOfTwoFiles());

        Assert.Same(diff, UnifiedDiffLines.RemoveFiles(diff, _ => false));
    }

    [Fact]
    public void RemoveFiles_WhenEverySectionMatches_ReturnsNull()
    {
        Assert.Null(UnifiedDiffLines.RemoveFiles(Diff(GitDiffOfTwoFiles()), _ => true));
    }

    [Fact]
    public void RemoveFiles_EmptyOrNullInput_IsReturnedAsIs()
    {
        Assert.Null(UnifiedDiffLines.RemoveFiles(null, _ => true));
        Assert.Equal("", UnifiedDiffLines.RemoveFiles("", _ => true));
    }

    [Fact]
    public void RemoveFiles_ReadsDiffsWithoutDiffGitLines()
    {
        var diff = Diff(
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,1 +1,2 @@",
            " keep",
            "+added a",
            "--- a/dist/b.js",
            "+++ b/dist/b.js",
            "@@ -1,1 +1,2 @@",
            " keep",
            "+added b",
            "--- a/src/c.ts",
            "+++ b/src/c.ts",
            "@@ -1,1 +1,2 @@",
            " keep",
            "+added c");

        var result = UnifiedDiffLines.RemoveFiles(diff, p => p.StartsWith("dist/", StringComparison.Ordinal));

        Assert.Equal(new[] { "src/a.ts", "src/c.ts" }, UnifiedDiffLines.ParseAddedLines(result).Order.ToArray());
        Assert.DoesNotContain("added b", result);
    }

    [Fact]
    public void RemoveFiles_ReadsDiffsThatHaveOnlyPlusHeaders()
    {
        var diff = "+++ b/src/a.ts\n+if (a) { return 1; }\n+++ b/dist/b.js\n+var x = 1;\n";

        var result = UnifiedDiffLines.RemoveFiles(diff, p => p.StartsWith("dist/", StringComparison.Ordinal));

        Assert.Equal("+++ b/src/a.ts\n+if (a) { return 1; }\n", result);
    }

    [Fact]
    public void RemoveFiles_AContentLineThatLooksLikeAHeaderDoesNotStartASection()
    {
        // The removed line "-- x" shows as "--- x" and the added line "++ y" as "+++ y": both sit inside the hunk, which the counts say.
        var diff = Diff(
            "diff --git a/src/a.ts b/src/a.ts",
            "--- a/src/a.ts",
            "+++ b/src/a.ts",
            "@@ -1,2 +1,2 @@",
            "--- x",
            "+++ y",
            " keep",
            "diff --git a/dist/b.js b/dist/b.js",
            "--- a/dist/b.js",
            "+++ b/dist/b.js",
            "@@ -1,1 +1,2 @@",
            " keep",
            "+added b");

        var result = UnifiedDiffLines.RemoveFiles(diff, p => p.StartsWith("dist/", StringComparison.Ordinal));

        Assert.Contains("+++ y", result);
        Assert.DoesNotContain("added b", result);
    }

    [Fact]
    public void RemoveFiles_UsesTheNewPathOfARenameAndTheDiffGitPathOfAModeChange()
    {
        var diff = Diff(
            "diff --git a/src/old.ts b/dist/new.ts",
            "similarity index 100%",
            "rename from src/old.ts",
            "rename to dist/new.ts",
            "diff --git a/dist/tool.sh b/dist/tool.sh",
            "old mode 100644",
            "new mode 100755",
            "diff --git a/src/keep.ts b/src/keep.ts",
            "--- a/src/keep.ts",
            "+++ b/src/keep.ts",
            "@@ -1,1 +1,2 @@",
            " keep",
            "+added");

        var result = UnifiedDiffLines.RemoveFiles(diff, p => p.StartsWith("dist/", StringComparison.Ordinal));

        Assert.Equal(Diff(
            "diff --git a/src/keep.ts b/src/keep.ts",
            "--- a/src/keep.ts",
            "+++ b/src/keep.ts",
            "@@ -1,1 +1,2 @@",
            " keep",
            "+added"), result);
    }

    [Fact]
    public void RemoveFiles_KeepsTextBeforeTheFirstSection()
    {
        var diff = Diff("From: someone", "") + Diff(GitDiffOfTwoFiles());

        var result = UnifiedDiffLines.RemoveFiles(diff, p => p.StartsWith("dist/", StringComparison.Ordinal));

        Assert.StartsWith("From: someone\n\ndiff --git a/src/a.ts", result);
        Assert.DoesNotContain("dist/b.js", result);
    }

    // A path read with backslashes as / (a SARIF location) gets the added lines of the file of that name and of every changed name that reads
    // as it with backslashes as /, so a line added only in src\config.js is not missed when src/config.js changed too.
    [Fact]
    public void UnderNameOrSlashForm_CombinesTheNameWithEveryBackslashTwin()
    {
        var added = new AddedLines();
        added.ByFile["src/config.js"] = [new ScanLine(1, "a")];
        added.ByFile["src\\config.js"] = [new ScanLine(3, "b")];
        added.ByFile["src\\a\\b.js"] = [new ScanLine(5, "c")];
        added.ByFile["src/a\\b.js"] = [new ScanLine(7, "d")];
        added.ByFile["src/other.js"] = [new ScanLine(9, "e")];

        Assert.Equal(new[] { 1, 3 }, added.UnderNameOrSlashForm("src/config.js")!.Select(l => l.Number).Order().ToArray());
        Assert.Equal(new[] { 5, 7 }, added.UnderNameOrSlashForm("src/a/b.js")!.Select(l => l.Number).Order().ToArray());
        Assert.Equal(new[] { 9 }, added.UnderNameOrSlashForm("src/other.js")!.Select(l => l.Number).ToArray());
        Assert.Null(added.UnderNameOrSlashForm("src/missing.js"));
    }
}
