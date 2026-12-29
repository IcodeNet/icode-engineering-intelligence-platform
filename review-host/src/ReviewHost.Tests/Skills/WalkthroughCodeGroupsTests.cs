using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>The code groups of the walkthrough: a source file kept with the tests that carry its name and the documents that name it.</summary>
public class WalkthroughCodeGroupsTests
{
    private static string FileDiff(string path, int added, int removed, string mode = "", params string[] texts)
    {
        var lines = new List<string> { $"diff --git a/{path} b/{path}" };
        if (mode == "new")
            lines.AddRange(new[] { "new file mode 100644", "--- /dev/null", $"+++ b/{path}", $"@@ -0,0 +1,{added} @@" });
        else if (mode == "deleted")
            lines.AddRange(new[] { "deleted file mode 100644", $"--- a/{path}", "+++ /dev/null", $"@@ -1,{removed} +0,0 @@" });
        else
            lines.AddRange(new[] { $"--- a/{path}", $"+++ b/{path}", $"@@ -1,{removed + 1} +1,{added + 1} @@", " context" });
        lines.AddRange(Enumerable.Range(0, removed).Select(i => $"-old {i}"));
        lines.AddRange(texts.Length > 0 ? texts : Enumerable.Range(0, added).Select(i => $"+new {i}"));
        return string.Join('\n', lines) + "\n";
    }

    private static string RenameDiff(string from, string to, params string[] added)
    {
        var lines = new List<string> { $"diff --git a/{from} b/{to}", "similarity index 90%", $"rename from {from}", $"rename to {to}", $"--- a/{from}", $"+++ b/{to}", $"@@ -1,1 +1,{added.Length + 1} @@", " context" };
        lines.AddRange(added);
        return string.Join('\n', lines) + "\n";
    }

    private static List<string> Section(ChangeWalkthrough? walkthrough)
    {
        var lines = new List<string>();
        WalkthroughMarkdown.AppendSection(lines, walkthrough);
        return lines;
    }

    private static List<string> Rows(ChangeWalkthrough? walkthrough) =>
        Section(walkthrough).Where(l => l.StartsWith("| ", StringComparison.Ordinal)).Skip(2).ToList();

    private static WalkthroughArea Group(ChangeWalkthrough walkthrough, string source) => Assert.Single(walkthrough.Areas, a => a.CodeFile == source);

    [Fact]
    public void ASourceWithTwoTests_IsOneRow_WithTheSourceFirst()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "tests/Ingest.Tests/SarifIngestTests.cs", "tests/Ingest.Tests/SarifIngestLocationTests.cs" };
        var diff = FileDiff(files[0], 10, 2) + FileDiff(files[1], 20, 0, "new") + FileDiff(files[2], 5, 1);

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        var group = Group(walkthrough, "src/Ingest/SarifIngest.cs");
        Assert.Equal(new[] { "src/Ingest/SarifIngest.cs", "tests/Ingest.Tests/SarifIngestLocationTests.cs", "tests/Ingest.Tests/SarifIngestTests.cs" }, group.Files.Select(f => f.Path));
        Assert.Equal(new[]
        {
            "| `src/Ingest/SarifIngest.cs` and its 2 test files | 3 | +35 / −3 | 1 source, 2 tests; adds `tests/Ingest.Tests/SarifIngestTests.cs`; largest `tests/Ingest.Tests/SarifIngestTests.cs` (+20 / −0) |"
        }, Rows(walkthrough));
        Assert.Contains("- `src/Ingest/SarifIngest.cs` and its 2 test files: 3 files change, with 35 lines added and 3 removed. They are 1 source file and 2 test files. It adds `tests/Ingest.Tests/SarifIngestTests.cs`. The largest change is in `tests/Ingest.Tests/SarifIngestTests.cs` (+20 / −0).", Section(walkthrough));
    }

    [Fact]
    public void ATestWithNoSourceMatch_StaysInItsFolderRow()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "tests/Ingest.Tests/HelpersTests.cs" };
        var diff = FileDiff(files[0], 10, 2) + FileDiff(files[1], 4, 0);

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.DoesNotContain(walkthrough.Areas, a => a.IsCodeGroup);
        Assert.Equal(new[] { "| `src/Ingest` | 1 | +10 / −2 | 1 source |", "| `tests/Ingest.Tests` | 1 | +4 / −0 | 1 test |" }, Rows(walkthrough));
    }

    [Fact]
    public void ADocumentThatNamesTheFile_JoinsIt_AndOneThatNamesNoSourceStays()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "docs/ingest.md", "README.md" };
        var diff = FileDiff(files[0], 10, 2) + FileDiff(files[1], 2, 0, "", "+The reader is `src/Ingest/SarifIngest.cs`.", "+It reads one file.")
            + FileDiff(files[2], 1, 0, "", "+See the guide.");

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        var group = Group(walkthrough, "src/Ingest/SarifIngest.cs");
        Assert.Equal(new[] { "src/Ingest/SarifIngest.cs", "docs/ingest.md" }, group.Files.Select(f => f.Path));
        Assert.Equal(new[]
        {
            "| `src/Ingest/SarifIngest.cs` and 1 document | 2 | +12 / −2 | 1 source, 1 doc; largest `src/Ingest/SarifIngest.cs` (+10 / −2) |",
            "| Docs and config | 1 | +1 / −0 | 1 doc |"
        }, Rows(walkthrough));
        Assert.Contains("No test file changes in this area.", WalkthroughMarkdown.AreaProse(group));
    }

    [Fact]
    public void ADocument_JoinsOnlyByItsAddedOrUnchangedLines_AndOnlyWhenItNamesOneSource()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "src/Ingest/SarifWriter.cs", "docs/removed.md", "docs/both.md" };
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0)
            + FileDiff(files[2], 1, 1, "", "+Nothing here.").Replace("-old 0", "-Read SarifIngest.cs first.", StringComparison.Ordinal)
            + FileDiff(files[3], 1, 0, "", "+SarifIngest.cs and SarifWriter.cs share a format.");

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.DoesNotContain(walkthrough.Areas, a => a.IsCodeGroup);
    }

    [Fact]
    public void TwoSourcesWhoseNamesOverlap_EachTakeTheTestsOfTheLongerName()
    {
        var files = new[]
        {
            "src/Ingest/SarifIngest.cs", "src/Ingest/SarifIngestOptions.cs",
            "tests/Ingest.Tests/SarifIngestParsingTests.cs", "tests/Ingest.Tests/SarifIngestOptionsTests.cs"
        };
        var diff = string.Concat(files.Select(f => FileDiff(f, 3, 0)));

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.Equal(new[] { "src/Ingest/SarifIngest.cs", "tests/Ingest.Tests/SarifIngestParsingTests.cs" }, Group(walkthrough, "src/Ingest/SarifIngest.cs").Files.Select(f => f.Path));
        Assert.Equal(new[] { "src/Ingest/SarifIngestOptions.cs", "tests/Ingest.Tests/SarifIngestOptionsTests.cs" }, Group(walkthrough, "src/Ingest/SarifIngestOptions.cs").Files.Select(f => f.Path));
        Assert.DoesNotContain(walkthrough.Areas, a => !a.IsCodeGroup && a.Files.Count > 0);
    }

    [Fact]
    public void TwoSourcesWithTheSameName_LeaveTheTestInItsFolderRow()
    {
        var files = new[] { "src/web/pricing.ts", "src/api/pricing.py", "tests/pricing.test.ts" };
        var diff = string.Concat(files.Select(f => FileDiff(f, 2, 0)));

        Assert.DoesNotContain(ChangeWalkthroughBuilder.Build(files, diff)!.Areas, a => a.IsCodeGroup);
    }

    [Theory]
    [InlineData("tests/test_pricing.py", "src/shop/pricing.py")]
    [InlineData("src/shop/pricing.test.ts", "src/shop/pricing.ts")]
    [InlineData("pkg/pricing_test.go", "pkg/pricing.go")]
    [InlineData("tests/Shop.Tests/PricingTests.cs", "src/Shop/Pricing.cs")]
    public void ATest_JoinsTheSourceWhoseNameItCarries(string test, string source)
    {
        var walkthrough = ChangeWalkthroughBuilder.Build(new[] { source, test }, FileDiff(source, 1, 0) + FileDiff(test, 1, 0))!;

        Assert.Equal(new[] { source, test }, Group(walkthrough, source).Files.Select(f => f.Path));
    }

    [Fact]
    public void ASourceNameShorterThanTheMinimum_JoinsNothing()
    {
        var files = new[] { "src/a/ab.ts", "src/a/ab.test.ts" };

        Assert.DoesNotContain(ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0))!.Areas, a => a.IsCodeGroup);
    }

    [Theory]
    [InlineData("src/Menu/Caf\u00E9.cs", "tests/Menu.Tests/Cafe\u0301Tests.cs")]
    [InlineData("src/Menu/Cafe\u0301.cs", "tests/Menu.Tests/Caf\u00E9Tests.cs")]
    public void ATestWhoseNameIsWrittenInTheOtherFormOfAnAccent_JoinsItsSource(string source, string test)
    {
        // NFC normalisation: an é saved as one character or as an e followed by a combining accent is the same name, for tests as for documents.
        var walkthrough = ChangeWalkthroughBuilder.Build(new[] { source, test }, FileDiff(source, 1, 0) + FileDiff(test, 1, 0))!;

        Assert.Equal(new[] { source, test }, Group(walkthrough, source).Files.Select(f => f.Path));
    }

    [Fact]
    public void TwoSourcesThatDifferOnlyInTheFormOfAnAccent_AreOneNameAndTakeNoTest()
    {
        var files = new[] { "src/Menu/Caf\u00E9.cs", "src/Old/Cafe\u0301.cs", "tests/Menu.Tests/Caf\u00E9Tests.cs" };

        Assert.DoesNotContain(ChangeWalkthroughBuilder.Build(files, string.Concat(files.Select(f => FileDiff(f, 1, 0))))!.Areas, a => a.IsCodeGroup);
    }

    [Fact]
    public void TheMinimumNameLength_IsCountedAfterNormalisation()
    {
        // C, a, then the combining accent U+0301 is three UTF-16 code units as saved, but the two characters Cá once normalised, like Cá saved as one.
        var files = new[] { "src/a/Ca\u0301.ts", "src/a/Ca\u0301.test.ts" };

        Assert.DoesNotContain(ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0))!.Areas, a => a.IsCodeGroup);
    }

    [Theory]
    [InlineData("src/a/Faq.cs", "tests/a/Faq\u0301Tests.cs", false)]
    [InlineData("src/a/Faq\u0301.cs", "tests/a/Faq\u0301Tests.cs", true)]
    [InlineData("src/a/Faq.cs", "tests/a/FaqTests.cs", true)]
    public void ATestName_IsNeverCutBetweenALetterAndItsCombiningMark(string source, string test, bool joins)
    {
        // q followed by the combining accent U+0301 has no single precomposed character, so it stays two UTF-16 code units after NFC normalisation;
        // the test name is cut only between whole text elements (what a reader sees as one character), so Faq + U+0301 never joins Faq.
        var walkthrough = ChangeWalkthroughBuilder.Build(new[] { source, test }, FileDiff(source, 1, 0) + FileDiff(test, 1, 0))!;

        Assert.Equal(joins, walkthrough.Areas.Any(a => a.CodeFile == source && a.Files.Any(f => f.Path == test)));
    }

    [Theory]
    [InlineData("A\U0001D49C", true)]
    [InlineData("\U0001D49C", false)]
    public void TheMinimumNameLength_IsCountedInUtf16CodeUnits(string name, bool joins)
    {
        // U+1D49C is a letter outside the first 65,536 code points, a surrogate pair: two UTF-16 code units. A followed by it is three, enough to join;
        // the letter alone is two, below the minimum of 3.
        var files = new[] { $"src/a/{name}.ts", $"src/a/{name}.test.ts" };

        Assert.Equal(joins, ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0))!.Areas.Any(a => a.CodeFile == files[0]));
    }

    [Fact]
    public void CodeGroups_CountTowardsTheRowCap()
    {
        var files = Enumerable.Range(1, WalkthroughMarkdown.MaxRows + 2)
            .SelectMany(i => new[] { $"src/m/Feature{i:D2}.cs", $"tests/m/Feature{i:D2}Tests.cs" }).ToList();
        var diff = string.Concat(files.Select(f => FileDiff(f, 2, 0)));

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;
        var section = Section(walkthrough);

        Assert.Equal(WalkthroughMarkdown.MaxRows + 2, walkthrough.Areas.Count(a => a.IsCodeGroup));
        Assert.Equal(WalkthroughMarkdown.MaxRows, Rows(walkthrough).Count);
        Assert.Contains("…and 2 more areas.", section);
        Assert.Contains("- …and 2 more areas are not listed.", section);
    }

    [Fact]
    public void ADocument_IsReadUpToTheLineCap()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "docs/long.md" };
        var filler = Enumerable.Range(0, WalkthroughCodeGroups.MaxDocumentLines).Select(i => $"+line {i}").ToList();
        var late = FileDiff(files[1], filler.Count + 1, 0, "new", filler.Append("+See SarifIngest.cs.").ToArray());
        var early = FileDiff(files[1], filler.Count, 0, "new", filler.Take(filler.Count - 1).Append("+See SarifIngest.cs.").ToArray());

        Assert.DoesNotContain(ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + late)!.Areas, a => a.IsCodeGroup);
        Assert.Contains(ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + early)!.Areas, a => a.IsCodeGroup);
    }

    private static string DocumentDiff(string path, params string[] body) =>
        string.Join('\n', new[] { $"diff --git a/{path} b/{path}", $"--- a/{path}", $"+++ b/{path}" }.Concat(body)) + "\n";

    [Fact]
    public void ADocument_CountsTheLineCapInTheNewFile_SoRemovedLinesDoNotUseItUp()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "docs/long.md" };
        var removed = Enumerable.Range(0, WalkthroughCodeGroups.MaxDocumentLines).Select(i => $"-old {i}");
        var diff = FileDiff(files[0], 1, 0)
            + DocumentDiff(files[1], new[] { $"@@ -1,{WalkthroughCodeGroups.MaxDocumentLines} +1,1 @@" }.Concat(removed).Append("+See SarifIngest.cs.").ToArray());

        Assert.Equal(new[] { "src/Ingest/SarifIngest.cs", "docs/long.md" }, Group(ChangeWalkthroughBuilder.Build(files, diff)!, files[0]).Files.Select(f => f.Path));
    }

    [Fact]
    public void ADocument_IsNotReadAfterTheLineCapOfTheNewFile_EvenInAShortHunk()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "docs/long.md" };
        var late = FileDiff(files[0], 1, 0) + DocumentDiff(files[1], "@@ -2000,1 +2000,3 @@", " line 2000", "\\ No newline at end of file", "+See SarifIngest.cs.");
        var edge = FileDiff(files[0], 1, 0) + DocumentDiff(files[1], "@@ -1999,2 +1999,2 @@", " line 1999", "-old", "+See SarifIngest.cs.");

        Assert.DoesNotContain(ChangeWalkthroughBuilder.Build(files, late)!.Areas, a => a.IsCodeGroup);
        Assert.Contains(ChangeWalkthroughBuilder.Build(files, edge)!.Areas, a => a.IsCodeGroup);
    }

    [Fact]
    public void TheLineCap_StartsAgainForEachDocument()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "docs/first.md", "docs/second.md" };
        var filler = Enumerable.Range(0, WalkthroughCodeGroups.MaxDocumentLines + 5).Select(i => $"+line {i}").ToArray();
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], filler.Length, 0, "new", filler) + FileDiff(files[2], 1, 0, "new", "+See SarifIngest.cs.");

        Assert.Equal(new[] { "src/Ingest/SarifIngest.cs", "docs/second.md" }, Group(ChangeWalkthroughBuilder.Build(files, diff)!, files[0]).Files.Select(f => f.Path));
    }

    [Theory]
    [InlineData("@@ -1,3 +14,5 @@", 14)]
    [InlineData("@@ -0,0 +1 @@ title", 1)]
    [InlineData("@@ -3 +0,0 @@", 1)]
    [InlineData("@@ broken @@", WalkthroughCodeGroups.MaxDocumentLines + 1)]
    [InlineData("@@ -1 +99999999999 @@", WalkthroughCodeGroups.MaxDocumentLines + 1)]
    public void AHunkHeader_GivesTheLineOfTheNewFileItStartsAt(string header, int start)
    {
        Assert.Equal(start, WalkthroughCodeGroups.HunkStart(header));
    }

    [Fact]
    public void ANameThatRunsPastTheLineCut_IsDropped_AndOneThatEndsAtADelimiterIsKept()
    {
        var files = new[] { "src/Orders/PriceRules.cs", "docs/cut.md", "docs/whole.md" };
        var pad = new string(' ', WalkthroughCodeGroups.MaxLineLength - "PriceRules.cs".Length);
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", $"+{pad}PriceRules.csx") + FileDiff(files[2], 1, 0, "", $"+{pad}PriceRules.cs and more");

        Assert.Equal($"{pad}PriceRules.cs", WalkthroughCodeGroups.ReadPart($"+{pad}PriceRules.cs)"));
        Assert.Equal(pad, WalkthroughCodeGroups.ReadPart($"+{pad}PriceRules.csx"));
        Assert.Equal(new[] { "src/Orders/PriceRules.cs", "docs/whole.md" }, Group(ChangeWalkthroughBuilder.Build(files, diff)!, files[0]).Files.Select(f => f.Path));
    }

    [Fact]
    public void ANameWithLettersBeyondAscii_IsReadWhole()
    {
        var accented = new[] { "src/Menu/Café.cs", "docs/menu.md" };
        var prefixed = new[] { "src/Orders/Rules.cs", "docs/rules.md" };

        var whole = ChangeWalkthroughBuilder.Build(accented, FileDiff(accented[0], 1, 0) + FileDiff(accented[1], 1, 0, "", "+See `Café.cs`."))!;
        var part = ChangeWalkthroughBuilder.Build(prefixed, FileDiff(prefixed[0], 1, 0) + FileDiff(prefixed[1], 1, 0, "", "+See éRules.cs and ÆRules.cs."))!;

        Assert.Equal(accented, Group(whole, accented[0]).Files.Select(f => f.Path));
        Assert.DoesNotContain(part.Areas, a => a.IsCodeGroup);
    }

    [Theory]
    [InlineData("+See e\u0301Rules.cs.")]
    [InlineData("+See \U0001D49CRules.cs.")]
    [InlineData("+See Rules.cs\u20DD.")]
    [InlineData("+See Rules.cs\u0903.")]
    public void ANameWithACombiningMarkOrALetterOutsideTheBasicPlane_IsReadWhole(string text)
    {
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };

        var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", text))!;

        Assert.DoesNotContain(walkthrough.Areas, a => a.IsCodeGroup);
    }

    [Fact]
    public void ANameWithALetterOutsideTheBasicPlane_JoinsItsSource()
    {
        var files = new[] { "src/Math/\U0001D49CRules.cs", "docs/math.md" };

        var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", "+See `\U0001D49CRules.cs`."))!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
    }

    [Fact]
    public void TheLineCut_DoesNotSplitALetterOutsideTheBasicPlane()
    {
        // The pad puts the first half of 𝒜 (two UTF-16 code units) last before the cut and its second half first after it.
        var spaced = new string(' ', WalkthroughCodeGroups.MaxLineLength - 1 - "Rules.cs ".Length);
        var joined = new string(' ', WalkthroughCodeGroups.MaxLineLength - 1 - "Rules.cs".Length);

        Assert.Equal($"{spaced}Rules.cs ", WalkthroughCodeGroups.ReadPart($"+{spaced}Rules.cs \U0001D49C"));
        Assert.Equal(joined, WalkthroughCodeGroups.ReadPart($"+{joined}Rules.cs\U0001D49C"));
        // A name cut at the limit that starts with 𝒜 goes whole, its first letter too.
        var before = new string(' ', WalkthroughCodeGroups.MaxLineLength - "\U0001D49CRules.cs".Length);
        Assert.Equal(before, WalkthroughCodeGroups.ReadPart($"+{before}\U0001D49CRules.csx"));
    }

    [Theory]
    [InlineData(".", true)]
    [InlineData(". More text", true)]
    [InlineData("..", true)]
    [InlineData(".)", true)]
    [InlineData(".x", false)]
    [InlineData("..x", false)]
    [InlineData(".\u0301", false)]
    public void AFullStopJustPastTheLineCut_EndsTheNameOnlyWhenNoMoreNameFollows(string rest, bool kept)
    {
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };
        var pad = new string(' ', WalkthroughCodeGroups.MaxLineLength - "Rules.cs".Length);
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", $"+{pad}Rules.cs{rest}");

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.Equal(kept, walkthrough.Areas.Any(a => a.IsCodeGroup));
        Assert.Equal(kept ? $"{pad}Rules.cs" : pad, WalkthroughCodeGroups.ReadPart($"+{pad}Rules.cs{rest}"));
    }

    [Theory]
    [InlineData("\u0301", true)]
    [InlineData("\u0903", true)]
    [InlineData("\u20DD", true)]
    [InlineData("\U0001D49C", true)]
    [InlineData("\U0001D7D9", true)]
    [InlineData("_", true)]
    [InlineData(" ", false)]
    [InlineData("`", false)]
    [InlineData("\U0001F600", false)]
    [InlineData("\u00B2", true)]
    [InlineData("\u00BD", true)]
    [InlineData("\u2163", true)]
    [InlineData("\u3007", true)]
    [InlineData("\u200D", false)]
    [InlineData("\u200B", false)]
    public void ANameCharacter_IsALetterDigitCombiningMarkOrPunctuationOfAName(string character, bool isName)
    {
        Assert.Equal(isName, WalkthroughCodeGroups.IsNameRune(System.Text.Rune.GetRuneAt(character, 0)));
    }

    [Theory]
    [InlineData("src/Menu/Caf\u00E9.cs", "+See `Cafe\u0301.cs`.")]
    [InlineData("src/Menu/Cafe\u0301.cs", "+See `Caf\u00E9.cs`.")]
    [InlineData("src/Menu/Cafe\u0301.cs", "+See `Cafe\u0301.cs`.")]
    public void ANameWrittenInEitherFormOfAnAccent_JoinsItsSource(string source, string text)
    {
        // NFC normalisation: an é saved as one character or as an e followed by a combining accent is the same name.
        var files = new[] { source, "docs/menu.md" };

        var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", text))!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
    }

    [Fact]
    public void ADecomposedName_NextToALoneSurrogate_JoinsItsSource()
    {
        // A lone surrogate (half of a character written as two UTF-16 code units) ends a name and is never normalised, so it cannot stop the run.
        var files = new[] { "src/Menu/Caf\u00E9.cs", "docs/menu.md" };
        var text = "+\uD800Cafe\u0301.cs\uDC00 and Cafe\u0301.cs\uD800";

        var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", text))!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
    }

    [Fact]
    public void Normalised_ComposesAnAccent_AndLeavesANameWithALoneSurrogateReadable()
    {
        Assert.Equal("Caf\u00E9.cs", WalkthroughCodeGroups.Normalised("Cafe\u0301.cs"));
        Assert.Equal("Caf\u00E9.cs", WalkthroughCodeGroups.Normalised("Caf\u00E9.cs"));
        Assert.EndsWith("\uD800", WalkthroughCodeGroups.Normalised("Cafe\u0301\uD800"), StringComparison.Ordinal);
    }

    [Fact]
    public void TwoSourcesThatDifferOnlyInTheFormOfAnAccent_AreOneNameAndJoinNoDocument()
    {
        var files = new[] { "src/Menu/Caf\u00E9.cs", "src/Old/Cafe\u0301.cs", "docs/menu.md" };
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0) + FileDiff(files[2], 1, 0, "", "+See `Caf\u00E9.cs`.");

        Assert.DoesNotContain(ChangeWalkthroughBuilder.Build(files, diff)!.Areas, a => a.IsCodeGroup);
    }

    [Theory]
    [InlineData(".", true)]
    [InlineData("\u0301", false)]
    public void ADecomposedNameAtTheLineCut_IsKeptOrDroppedWhole(string rest, bool kept)
    {
        // The pad ends the decomposed name Cafe + U+0301 + .cs just before the cut; a full stop past it ends a sentence, a further accent goes on the name.
        var files = new[] { "src/Menu/Caf\u00E9.cs", "docs/menu.md" };
        var pad = new string(' ', WalkthroughCodeGroups.MaxLineLength - "Cafe\u0301.cs".Length);
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", $"+{pad}Cafe\u0301.cs{rest}");

        Assert.Equal(kept, ChangeWalkthroughBuilder.Build(files, diff)!.Areas.Any(a => a.IsCodeGroup));
    }

    [Theory]
    [InlineData("+See \u00B2Rules.cs.")]
    [InlineData("+See \u2163Rules.cs.")]
    [InlineData("+See Rules.cs\u00B2 for more.")]
    [InlineData("+See Rules.cs\u2460.")]
    [InlineData("+See e\u200DRules.cs.")]
    [InlineData("+See Rules.cs\u200Dx.")]
    [InlineData("+\u0301Rules.cs")]
    [InlineData("+See \u0301Rules.cs.")]
    public void ANameWithASuperscriptARomanNumeralAJoinerOrALeadingMark_DoesNotNameTheShorterSource(string text)
    {
        // A combining mark at the start of a line or after a space begins the name, and a footnote mark such as ² or ① after a name is part of it, so
        // Rules.cs is not named: a cautious miss.
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };

        var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", text))!;

        Assert.DoesNotContain(walkthrough.Areas, a => a.IsCodeGroup);
    }

    [Theory]
    [InlineData("+See \u200DRules.cs.")]
    [InlineData("+See Rules.cs\u200D and more")]
    [InlineData("+\u200DRules.cs\u200D")]
    [InlineData("+See Rules.cs\u200D\u200Dx.")]
    [InlineData("+See Rules.cs\u200D.")]
    [InlineData("+See Rules.cs\u200D..")]
    [InlineData("+See Rules.cs.\u200D.")]
    public void AJoinerThatIsNotBetweenTwoNameCharacters_EndsTheName(string text)
    {
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };

        var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", text))!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
    }

    [Fact]
    public void ANameWithAJoinerBetweenTwoLetters_JoinsItsSource()
    {
        var files = new[] { "src/Orders/e\u200DRules.cs", "docs/rules.md" };

        var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", "+See `e\u200DRules.cs`."))!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
    }

    [Fact]
    public void AJoinerAtTheLineCut_GoesOnTheNameOnlyWhenANameCharacterFollowsIt()
    {
        var pad = new string(' ', WalkthroughCodeGroups.MaxLineLength - "Rules.cs".Length);
        var short1 = new string(' ', WalkthroughCodeGroups.MaxLineLength - "Rules.cs\u200D".Length);

        Assert.Equal(pad, WalkthroughCodeGroups.ReadPart($"+{pad}Rules.cs\u200Dx"));
        Assert.Equal($"{pad}Rules.cs", WalkthroughCodeGroups.ReadPart($"+{pad}Rules.cs\u200D "));
        Assert.Equal(short1, WalkthroughCodeGroups.ReadPart($"+{short1}Rules.cs\u200Dx"));
        Assert.Equal($"{pad}Rules.cs", WalkthroughCodeGroups.ReadPart($"+{pad}Rules.cs.\u200D "));
        Assert.Equal(pad, WalkthroughCodeGroups.ReadPart($"+{pad}Rules.cs.\u200Dx"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJoinerJustBeforeTheLineCut_ThenAFullStop_NamesTheSourceAsWithoutTheCut(bool atTheCut)
    {
        // The kept text ends in the joiner and the line goes on with a full stop and a space; the same words on a short line name Rules.cs too.
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };
        var pad = atTheCut ? new string(' ', WalkthroughCodeGroups.MaxLineLength - "Rules.cs\u200D".Length) : " ";
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", $"+{pad}Rules.cs\u200D. More text.");

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
    }

    [Theory]
    [InlineData(".", true)]
    [InlineData(".", false)]
    [InlineData("..", true)]
    [InlineData("..", false)]
    [InlineData(". ", true)]
    [InlineData(". ", false)]
    [InlineData(". More text.", true)]
    [InlineData(". More text.", false)]
    public void AJoinerJustPastTheLineCut_ThenOnlyFullStops_NamesTheSourceAsOnAShortLine(string rest, bool atTheCut)
    {
        // The kept text ends in Rules.cs and the first character past the cut is the joiner; the same words on a short line name Rules.cs too.
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };
        var pad = atTheCut ? new string(' ', WalkthroughCodeGroups.MaxLineLength - "Rules.cs".Length) : " ";
        var line = $"+{pad}Rules.cs\u200D{rest}";
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", line);

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
        if (atTheCut)
            Assert.Equal($"{pad}Rules.cs", WalkthroughCodeGroups.ReadPart(line));
    }

    [Theory]
    [InlineData("x", true)]
    [InlineData("x", false)]
    [InlineData("x.", true)]
    [InlineData("x.", false)]
    [InlineData(".x", true)]
    [InlineData(".x", false)]
    public void AJoinerJustPastTheLineCut_BeforeMoreOfAName_StillGoesOnTheName(string rest, bool atTheCut)
    {
        // A joiner between two name characters is part of the name, so Rules.cs is not named, at the cut or on a short line.
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };
        var pad = atTheCut ? new string(' ', WalkthroughCodeGroups.MaxLineLength - "Rules.cs".Length) : " ";
        var line = $"+{pad}Rules.cs\u200D{rest}";
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", line);

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.DoesNotContain(walkthrough.Areas, a => a.IsCodeGroup);
        if (atTheCut)
            Assert.Equal(pad, WalkthroughCodeGroups.ReadPart(line));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("e\u0301")]
    [InlineData("\u200D")]
    [InlineData(".")]
    [InlineData("\u00B2")]
    public void AMillionCharacterLine_IsReadInLinearTime(string unit)
    {
        var files = new[] { "src/Orders/Rules.cs", "docs/rules.md" };
        var line = "+" + string.Concat(Enumerable.Repeat(unit, 1_000_000 / unit.Length)) + " Rules.cs";
        var diff = FileDiff(files[0], 1, 0) + FileDiff(files[1], 1, 0, "", line, "+" + new string('\u200D', 1_000_000), "+See Rules.cs.");
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.Equal(files, Group(walkthrough, files[0]).Files.Select(f => f.Path));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }

    [Fact]
    public void TheEmptyPullRequest_HasNoWalkthrough()
    {
        Assert.Null(ChangeWalkthroughBuilder.Build(Array.Empty<string>(), ""));
        Assert.Null(ChangeWalkthroughBuilder.Build(Array.Empty<string>(), null));
        Assert.Null(WalkthroughCodeGroups.Apply(null, ""));
        Assert.Empty(Section(ChangeWalkthroughBuilder.Build(Array.Empty<string>(), "")));
    }

    [Fact]
    public void ARenamedTest_JoinsByItsNewName_AndARenamedDocumentByItsNewText()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "tests/Ingest.Tests/SarifIngestTests.cs", "docs/ingest.md" };
        var diff = FileDiff(files[0], 2, 0)
            + RenameDiff("tests/Ingest.Tests/OldReaderTests.cs", files[1], "+new 0")
            + RenameDiff("docs/old-reader.md", files[2], "+Read SarifIngest.cs.");

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.Equal(new[] { "src/Ingest/SarifIngest.cs", "tests/Ingest.Tests/SarifIngestTests.cs", "docs/ingest.md" }, Group(walkthrough, "src/Ingest/SarifIngest.cs").Files.Select(f => f.Path));
        Assert.Single(walkthrough.Areas);
    }

    [Fact]
    public void ADeletedSourceOrTest_JoinsNothing_AndStaysInItsFolderRow()
    {
        var files = new[] { "tests/Ingest.Tests/SarifIngestTests.cs", "src/Ingest/SarifWriter.cs" };
        var diff = FileDiff(files[0], 2, 0) + FileDiff("src/Ingest/SarifIngest.cs", 0, 7, "deleted")
            + FileDiff(files[1], 2, 0) + FileDiff("tests/Ingest.Tests/SarifWriterTests.cs", 0, 4, "deleted");

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;

        Assert.DoesNotContain(walkthrough.Areas, a => a.IsCodeGroup);
        Assert.Equal(new[] { "src/Ingest/SarifIngest.cs" }, Assert.Single(walkthrough.Areas, a => a.Name == "src/Ingest").Deleted.Select(f => f.Path));
        Assert.Equal(new[] { "tests/Ingest.Tests/SarifWriterTests.cs" }, Assert.Single(walkthrough.Areas, a => a.Name == "tests/Ingest.Tests").Deleted.Select(f => f.Path));
    }

    [Fact]
    public void TheCodeGroups_AreBuiltWithoutAi_SoTheSectionHasNoAiReadingToMarkNotChecked()
    {
        var files = new[] { "src/Ingest/SarifIngest.cs", "tests/Ingest.Tests/SarifIngestTests.cs", "docs/ingest.md" };
        var diff = FileDiff(files[0], 2, 0) + FileDiff(files[1], 2, 0) + FileDiff(files[2], 1, 0, "", "+See SarifIngest.cs.");

        var text = string.Join('\n', Section(ChangeWalkthroughBuilder.Build(files, diff)));

        Assert.Contains("`src/Ingest/SarifIngest.cs` and its test file and 1 document", text);
        Assert.DoesNotContain("AI", text, StringComparison.Ordinal);
        Assert.DoesNotContain(ChangeTypeNames.NotChecked, text, StringComparison.Ordinal);
    }
}
