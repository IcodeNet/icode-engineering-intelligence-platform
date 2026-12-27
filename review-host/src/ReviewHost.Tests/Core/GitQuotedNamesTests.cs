using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>File names that git writes C-quoted in a diff, decoded by <see cref="GitQuotedPath"/> and read by <see cref="UnifiedDiffLines"/>.</summary>
public class GitQuotedNamesTests
{
    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    // A new file of one added line, with the diff --git and +++ headers as given (git writes them so).
    private static string NewFile(string gitRest, string newHeader) => Diff(
        "diff --git " + gitRest, "new file mode 100644", "--- /dev/null", "+++ " + newHeader, "@@ -0,0 +1 @@", "+acme line");

    public static TheoryData<string, string, string> NewFiles => new()
    {
        // A trailing space is not quoted; git ends the name with a tab.
        { "a/src/acme trail  b/src/acme trail ", "b/src/acme trail \t", "src/acme trail " },
        // A name with a space: unquoted, ended by a tab.
        { "a/src/acme orders.cs b/src/acme orders.cs", "b/src/acme orders.cs\t", "src/acme orders.cs" },
        { "\"a/src/acme\\ttab.cs\" \"b/src/acme\\ttab.cs\"", "\"b/src/acme\\ttab.cs\"", "src/acme\ttab.cs" },
        { "\"a/src/acme\\\"q.cs\" \"b/src/acme\\\"q.cs\"", "\"b/src/acme\\\"q.cs\"", "src/acme\"q.cs" },
        // A backslash is decoded and stays part of the name: git separates folders with / only.
        { "\"a/src/acme\\\\b.cs\" \"b/src/acme\\\\b.cs\"", "\"b/src/acme\\\\b.cs\"", "src/acme\\b.cs" },
        { "\"a/src/caf\\303\\251.cs\" \"b/src/caf\\303\\251.cs\"", "\"b/src/caf\\303\\251.cs\"", "src/café.cs" },
        // A CRLF diff: the carriage return is not part of the name.
        { "\"a/src/caf\\303\\251.cs\" \"b/src/caf\\303\\251.cs\"\r", "\"b/src/caf\\303\\251.cs\"\r", "src/café.cs" },
    };

    [Theory]
    [MemberData(nameof(NewFiles))]
    public void ParseAddedLines_KeysAQuotedOrUnusualName_ByItsRealName(string gitRest, string newHeader, string expected)
    {
        var added = UnifiedDiffLines.ParseAddedLines(NewFile(gitRest, newHeader));

        Assert.Equal(new[] { expected }, added.Order);
        Assert.Equal(new[] { (1, "acme line") }, added.ByFile[expected].Select(l => (l.Number, l.Text)).ToArray());
        Assert.Equal(new[] { new LineRange(1, 1) }, added.Hunks[expected]);
        Assert.Contains(expected, added.Files);
        Assert.Empty(added.UnparsedFiles);
    }

    [Fact]
    public void ParseAddedLines_ReadsAQuotedRenameTarget_WithAndWithoutHunks()
    {
        var diff = Diff(
            "diff --git a/src/acme.cs \"b/src/acme\\303\\251.cs\"", "similarity index 100%", "rename from src/acme.cs", "rename to \"src/acme\\303\\251.cs\"",
            "diff --git \"a/src/caf\\303\\251.cs\" b/src/cafe.cs", "similarity index 90%", "rename from \"src/caf\\303\\251.cs\"", "rename to src/cafe.cs",
            "--- \"a/src/caf\\303\\251.cs\"", "+++ b/src/cafe.cs", "@@ -1 +1,2 @@", " keep", "+acme line",
            "diff --git a/src/acme trail  b/src/acme trail2 ", "similarity index 100%", "rename from src/acme trail ", "rename to src/acme trail2 ");

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(new[] { "src/acmeé.cs", "src/cafe.cs", "src/acme trail2 " }.Order(), added.Files.Order());
        Assert.Equal(new[] { (2, "acme line") }, added.ByFile["src/cafe.cs"].Select(l => (l.Number, l.Text)).ToArray());
    }

    [Theory]
    // Unquoted old side, quoted new side, and the reverse.
    [InlineData("a/src/acme.cs \"b/src/acme\\303\\251.cs\"", "src/acme.cs", "src/acmeé.cs")]
    [InlineData("\"a/src/acme\\303\\251.cs\" b/src/acme.cs", "src/acmeé.cs", "src/acme.cs")]
    [InlineData("\"a/src/a\\tb.cs\" \"b/src/a\\tb.cs\"", "src/a\tb.cs", "src/a\tb.cs")]
    // Spaces: the same path on both sides splits at the middle, even when the name holds " b/".
    [InlineData("a/src/x b/y.cs b/src/x b/y.cs", "src/x b/y.cs", "src/x b/y.cs")]
    [InlineData("a/src/acme orders.cs b/src/acme order.cs", "src/acme orders.cs", "src/acme order.cs")]
    // A quoted new side whose name holds ` "b/`.
    [InlineData("a/src/q.cs \"b/src/x \\\"b/y\\t.cs\"", "src/q.cs", "src/x \"b/y\t.cs")]
    public void GitHeaderPaths_ReadsEitherSideQuoted(string rest, string old, string @new)
    {
        Assert.Equal((old, @new), GitQuotedPath.GitHeaderPaths(rest));
    }

    [Theory]
    [InlineData("\"a/x.cs")]
    [InlineData("\"a/x.cs\"")]
    [InlineData("nothing here")]
    public void GitHeaderPaths_GivesNull_ForALineItCannotRead(string rest)
    {
        Assert.Null(GitQuotedPath.GitHeaderPaths(rest).New);
    }

    [Theory]
    [InlineData("\"acme\\a\\b\\t\\n\\v\\f\\r\"", "acme\a\b\t\n\v\f\r")]
    [InlineData("\"acme \\\"q\\\" \\\\ end\"", "acme \"q\" \\ end")]
    [InlineData("\"caf\\303\\251\"", "café")]
    [InlineData("\"\\346\\227\\245\\346\\234\\254.md\"", "日本.md")]
    // A character outside the Basic Multilingual Plane, written as it is (core.quotePath off) and as octal bytes.
    [InlineData("\"acme\\t😀\"", "acme\t😀")]
    [InlineData("\"\\360\\237\\230\\200\"", "😀")]
    public void Unquote_DecodesEveryEscapeGitWrites(string quoted, string expected)
    {
        Assert.Equal(expected, GitQuotedPath.Unquote(quoted));
    }

    [Theory]
    // Escapes that git does not write keep their backslash: an unknown letter, fewer than three octal digits, a digit 8, a value above \377.
    [InlineData("\"acme\\q.cs\"", "acme\\q.cs")]
    [InlineData("\"acme\\12.cs\"", "acme\\12.cs")]
    [InlineData("\"acme\\8.cs\"", "acme\\8.cs")]
    [InlineData("\"acme\\400.cs\"", "acme\\400.cs")]
    [InlineData("\"acme\\\"", "acme\\")]
    public void Unquote_KeepsAClearFallback_AndNeverThrows(string quoted, string expected)
    {
        Assert.Equal(expected, GitQuotedPath.Unquote(quoted));
        Assert.False(GitQuotedPath.IsLossy(expected));
    }

    [Theory]
    // Bytes that are not valid UTF-8 keep the name as written, quotes and escapes included: a lone continuation byte, a cut-off sequence,
    // a Latin-1 byte, an overlong form and an encoded surrogate.
    [InlineData("\"acme\\251.cs\"")]
    [InlineData("\"caf\\303.cs\"")]
    [InlineData("\"caf\\351.cs\"")]
    [InlineData("\"\\300\\257\"")]
    [InlineData("\"\\355\\240\\200\"")]
    public void Unquote_KeepsANameThatIsNotValidUtf8_AsWritten_AndMarksItLossy(string quoted)
    {
        Assert.Equal(quoted, GitQuotedPath.Unquote(quoted));
        Assert.True(GitQuotedPath.IsLossy(quoted));
    }

    [Theory]
    [InlineData("src/caf\uFFFD.cs")]
    [InlineData("src/café.cs")]
    [InlineData("\"src/café.cs\"")]
    [InlineData("\"")]
    [InlineData("")]
    public void IsLossy_IsFalse_ForANameThatIsNotAQuotedInvalidName(string path)
    {
        Assert.False(GitQuotedPath.IsLossy(path));
    }

    [Fact]
    public void ParseAddedLines_InvalidBytes_StillKeepTheLines_UnderTheNameAsWritten()
    {
        var added = UnifiedDiffLines.ParseAddedLines(NewFile("\"a/src/caf\\351.cs\" \"b/src/caf\\351.cs\"", "\"b/src/caf\\351.cs\""));

        Assert.Equal(new[] { "\"src/caf\\351.cs\"" }, added.Order);
        Assert.Equal(new[] { "\"src/caf\\351.cs\"" }, added.Files);
        Assert.Empty(added.UnparsedFiles);
    }

    [Fact]
    public void ALossyName_ReadsTheSame_InEveryHeader_WithoutItsPrefix()
    {
        const string written = "\"src/caf\\351.cs\"";

        Assert.Equal(written, GitQuotedPath.HeaderPath("\"b/src/caf\\351.cs\"", "b/"));
        Assert.Equal(written, GitQuotedPath.LinePath(written));
        Assert.Equal((written, written), GitQuotedPath.GitHeaderPaths("\"a/src/caf\\351.cs\" \"b/src/caf\\351.cs\""));
    }

    [Theory]
    [InlineData("\"b/src/caf\\303\\251.cs\"\t2026-01-01 00:00:00", "src/café.cs")]
    [InlineData("b/src/acme trail \t", "src/acme trail ")]
    [InlineData("b/src/plain.cs\r", "src/plain.cs")]
    [InlineData("b/src/plain.cs  ", "src/plain.cs")]
    [InlineData("/dev/null", null)]
    [InlineData("\"/dev/null\"", null)]
    [InlineData("", null)]
    public void HeaderPath_ReadsANewHeader(string header, string? expected)
    {
        Assert.Equal(expected, GitQuotedPath.HeaderPath(header, "b/"));
    }

    [Fact]
    public void RemoveFiles_DropsASectionWhoseQuotedNewSideIsExcluded()
    {
        var diff = Diff(
            "diff --git a/src/acme.js \"b/dist/acme\\303\\251.js\"", "similarity index 100%", "rename from src/acme.js", "rename to \"dist/acme\\303\\251.js\"",
            "diff --git a/src/keep.ts b/src/keep.ts", "--- a/src/keep.ts", "+++ b/src/keep.ts", "@@ -1 +1 @@", "-a", "+b");
        var seen = new List<string>();

        var result = UnifiedDiffLines.RemoveFiles(diff, p => { seen.Add(p); return p.StartsWith("dist/", StringComparison.Ordinal); });

        Assert.Contains("dist/acmeé.js", seen);
        Assert.Equal(Diff("diff --git a/src/keep.ts b/src/keep.ts", "--- a/src/keep.ts", "+++ b/src/keep.ts", "@@ -1 +1 @@", "-a", "+b"), result);
    }

    // A file whose name holds the byte 0xFF, which is not valid UTF-8, is keyed as git quotes it: "\377". A different file whose real name is that
    // very text, quotes and backslash included, is keyed with a "/" in front, /"\377", which no git path can be, so the two keep their own lines.
    [Fact]
    public void ALossyName_AndAFileNamedWithItsQuotedText_KeepTheirOwnKeys()
    {
        var diff = string.Join('\n',
            "diff --git \"a/\\377\" \"b/\\377\"", "new file mode 100644", "--- /dev/null", "+++ \"b/\\377\"", "@@ -0,0 +1 @@", "+lossy line",
            "diff --git \"a/\\\"\\\\377\\\"\" \"b/\\\"\\\\377\\\"\"", "new file mode 100644", "--- /dev/null", "+++ \"b/\\\"\\\\377\\\"\"", "@@ -0,0 +1 @@", "+literal line") + "\n";

        var added = UnifiedDiffLines.ParseAddedLines(diff);

        Assert.Equal(new[] { "\"\\377\"", "/\"\\377\"" }, added.Order);
        Assert.Equal(new[] { "lossy line" }, added.ByFile["\"\\377\""].Select(l => l.Text).ToArray());
        Assert.Equal(new[] { "literal line" }, added.ByFile["/\"\\377\""].Select(l => l.Text).ToArray());
    }

    // Every header that names the file gives the same key: +++, rename to and diff --git. The file with the byte keeps its key as written.
    [Fact]
    public void AFileNamedWithAQuotedText_HasOneKey_InEveryHeader()
    {
        const string literal = "/\"\\377\"";

        Assert.Equal(literal, GitQuotedPath.HeaderPath("\"b/\\\"\\\\377\\\"\"", "b/"));
        Assert.Equal(literal, GitQuotedPath.LinePath("\"\\\"\\\\377\\\"\""));
        Assert.Equal((literal, literal), GitQuotedPath.GitHeaderPaths("\"a/\\\"\\\\377\\\"\" \"b/\\\"\\\\377\\\"\""));
        Assert.Equal("\"\\377\"", GitQuotedPath.HeaderPath("\"b/\\377\"", "b/"));
        Assert.Equal("src/caf\u00e9.cs", GitQuotedPath.HeaderPath("\"b/src/caf\\303\\251.cs\"", "b/"));
    }

    // The key of a file named with a quoted text is shown, and sorted by name, as that real name: DisplayForm drops the leading slash. A lossy name
    // shows as its text form, and any other name as itself.
    [Fact]
    public void DisplayForm_OfAMarkedKey_IsTheRealName_WithoutTheSlash()
    {
        Assert.Equal("\"\\377\"", GitQuotedPath.DisplayForm("/\"\\377\""));
        Assert.Equal("\"src/caf\\351.js\"", GitQuotedPath.DisplayForm("/\"src/caf\\351.js\""));
        Assert.Equal("\uFFFD", GitQuotedPath.DisplayForm("\"\\377\""));
        Assert.Equal("/src/a.cs", GitQuotedPath.DisplayForm("/src/a.cs"));
    }
}
