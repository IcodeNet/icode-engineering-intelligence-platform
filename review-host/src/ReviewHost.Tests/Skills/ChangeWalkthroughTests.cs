using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>The walkthrough section of report.md: grouping, agreement with the review effort estimate, the "What changed" text, caps and escaping.</summary>
public class ChangeWalkthroughTests
{
    private static string FileDiff(string path, int added, int removed, string mode = "")
    {
        var lines = new List<string> { $"diff --git a/{path} b/{path}" };
        if (mode == "new")
            lines.AddRange(new[] { "new file mode 100644", "--- /dev/null", $"+++ b/{path}", $"@@ -0,0 +1,{added} @@" });
        else if (mode == "deleted")
            lines.AddRange(new[] { "deleted file mode 100644", $"--- a/{path}", "+++ /dev/null", $"@@ -1,{removed} +0,0 @@" });
        else
            lines.AddRange(new[] { $"--- a/{path}", $"+++ b/{path}", $"@@ -1,{removed + 1} +1,{added + 1} @@", " context" });
        lines.AddRange(Enumerable.Range(0, removed).Select(i => $"-old {i}"));
        lines.AddRange(Enumerable.Range(0, added).Select(i => $"+new {i}"));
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

    [Fact]
    public void FilesLinesAndModules_AgreeWithTheReviewEffortEstimate()
    {
        var files = new[]
        {
            "src/orders/pricing.ts", "src/orders/checkout.ts", "src/orders/checkout.test.ts", "src/billing/invoice.ts",
            ".github/workflows/ci.yml", "README.md", "docs/guide.md", "config/app.json", "src/orders/Api.g.cs", "Makefile"
        };
        var diff = FileDiff("src/orders/pricing.ts", 60, 0, "new") + FileDiff("src/orders/checkout.ts", 40, 25) + FileDiff("src/orders/checkout.test.ts", 20, 5)
            + FileDiff("src/billing/invoice.ts", 12, 3) + FileDiff(".github/workflows/ci.yml", 4, 1) + FileDiff("README.md", 3, 1)
            + FileDiff("docs/guide.md", 10, 0) + FileDiff("config/app.json", 2, 2) + FileDiff("src/orders/Api.g.cs", 300, 0)
            + FileDiff("Makefile", 1, 1) + FileDiff("src/legacy/oldExport.ts", 0, 30, "deleted");

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff)!;
        var effort = ReviewEffortEstimator.Estimate(files, diff, null)!;
        var modules = walkthrough.Areas.Where(a => !a.IsDocsAndConfig && a.Files.Count > 0).ToList();

        Assert.Equal(effort.Modules, modules.Count);
        Assert.Equal(effort.Files, modules.Sum(a => a.Files.Count));
        Assert.Equal(effort.LinesAdded, modules.Sum(a => a.Added));
        Assert.Equal(effort.LinesRemoved, modules.Sum(a => a.Removed));

        var docs = Assert.Single(walkthrough.Areas, a => a.IsDocsAndConfig);
        Assert.Equal(new[] { "README.md", "config/app.json", "docs/guide.md", "src/orders/Api.g.cs" }, docs.Files.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal("1 config, 2 docs, 1 generated; largest `src/orders/Api.g.cs` (+300 / −0)", WalkthroughMarkdown.WhatChanged(docs));
    }

    [Fact]
    public void TheTable_ListsAreasByChangedLines_WithWhatChanged()
    {
        var files = new[] { "src/orders/pricing.ts", "src/orders/checkout.ts", "src/orders/checkout.test.ts", "src/billing/invoice.ts", "Makefile" };
        var diff = FileDiff("src/orders/pricing.ts", 60, 0, "new") + FileDiff("src/orders/checkout.ts", 40, 25) + FileDiff("src/orders/checkout.test.ts", 20, 5)
            + FileDiff("src/billing/invoice.ts", 12, 3) + FileDiff("Makefile", 1, 1) + FileDiff("src/legacy/oldExport.ts", 0, 30, "deleted");

        var section = Section(ChangeWalkthroughBuilder.Build(files, diff));

        Assert.Equal(new[]
        {
            WalkthroughMarkdown.StartMarker,
            "### Walkthrough",
            "",
            "The change touches 4 areas.",
            "",
            "- `src/orders`: 3 files change, with 120 lines added and 30 removed. They are 2 source files and 1 test file. It adds `pricing.ts`. The largest change is in `checkout.ts` (+40 / −25).",
            "- `src/legacy`: it deletes `oldExport.ts`, 30 lines in all.",
            "- `src/billing`: 1 file changes, with 12 lines added and 3 removed. It is a source file. No test file changes in this area.",
            "- Repository root: 1 file changes, with 1 line added and 1 removed. It is a source file. No test file changes in this area.",
            "",
            "| Area | Files | Lines | What changed |",
            "| --- | --- | --- | --- |",
            "| `src/orders` | 3 | +120 / −30 | 2 source, 1 test; adds `pricing.ts`; largest `checkout.ts` (+40 / −25) |",
            "| `src/legacy` | 0 | +0 / −0 | deletes `oldExport.ts` (−30) |",
            "| `src/billing` | 1 | +12 / −3 | 1 source |",
            "| Repository root | 1 | +1 / −1 | 1 source |",
            WalkthroughMarkdown.EndMarker,
            ""
        }, section);
    }

    [Fact]
    public void TheProse_DescribesEachShownArea_FromDataOnly()
    {
        var tests = new WalkthroughArea("tests/orders", false,
            new[] { new WalkthroughFile("tests/orders/a.test.ts", WalkthroughFileKind.Test, 4, 0, false), new WalkthroughFile("tests/orders/b.test.ts", WalkthroughFileKind.Test, 1, 0, false) },
            Array.Empty<WalkthroughFile>());
        var renamed = new WalkthroughArea("src/orders", false,
            new[] { new WalkthroughFile("src/orders/a.ts", WalkthroughFileKind.Source, 0, 0, false) }, Array.Empty<WalkthroughFile>());
        var docs = new WalkthroughArea(WalkthroughMarkdown.DocsAndConfigName, true,
            new[] { new WalkthroughFile("README.md", WalkthroughFileKind.Docs, 1, 0, false) }, Array.Empty<WalkthroughFile>(),
            new[] { new ReviewSkippedFile("assets/logo.png", ReviewSkipReason.Binary) });

        Assert.Equal("2 files change, with 5 lines added and none removed. All are test files. The largest change is in `a.test.ts` (+4 / −0).", WalkthroughMarkdown.AreaProse(tests));
        Assert.Equal("1 file changes, with no line added or removed. It is a source file. No test file changes in this area.", WalkthroughMarkdown.AreaProse(renamed));
        Assert.Equal("1 file changes, with 1 line added and none removed. It is a documentation file. No check reads `assets/logo.png` (binary).", WalkthroughMarkdown.AreaProse(docs));
    }

    [Fact]
    public void TheProse_KeepsAPipeInAPath_AsText_WhileTheTableEscapesIt()
    {
        var area = new WalkthroughArea("src/a|b", false,
            new[] { new WalkthroughFile("src/a|b/x|y.ts", WalkthroughFileKind.Source, 2, 0, true) }, Array.Empty<WalkthroughFile>());

        var section = Section(new ChangeWalkthrough(new[] { area }));

        Assert.Contains("- `src/a|b`: 1 file changes, with 2 lines added and none removed. It is a source file. It adds `x|y.ts`.", section);
        Assert.Contains(section, l => l.StartsWith("| `src/a\\|b` |", StringComparison.Ordinal));
    }

    [Fact]
    public void TheProse_CountsEveryArea_ButDescribesOnlyTheShownRows()
    {
        var files = Enumerable.Range(1, 12).Select(i => $"src/m{i:00}/feature.ts").ToList();
        var diff = string.Concat(files.Select((f, i) => FileDiff(f, 40 - i, 0)));

        var section = Section(ChangeWalkthroughBuilder.Build(files, diff));

        Assert.Contains("The change touches 12 areas. No test file changes.", section);
        Assert.DoesNotContain(section, l => l.Contains("No test file changes in this area.", StringComparison.Ordinal));
        Assert.Equal(WalkthroughMarkdown.MaxRows, section.Count(l => l.StartsWith("- `src/m", StringComparison.Ordinal)));
        Assert.Contains("- …and 2 more areas are not listed.", section);
        Assert.Contains("1 file changes, with 40 lines added and none removed.", string.Join("\n", section));
    }

    [Fact]
    public void TheProse_SaysNone_ForASideWithNoLine_AndOneHiddenAreaInTheSingular()
    {
        var removedOnly = new WalkthroughArea("src/orders", false,
            new[] { new WalkthroughFile("src/orders/a.ts", WalkthroughFileKind.Source, 0, 3, false) }, Array.Empty<WalkthroughFile>());
        Assert.StartsWith("1 file changes, with none added and 3 lines removed.", WalkthroughMarkdown.AreaProse(removedOnly));

        var files = Enumerable.Range(1, 11).Select(i => $"src/m{i:00}/feature.ts").ToList();
        var section = Section(ChangeWalkthroughBuilder.Build(files, string.Concat(files.Select((f, i) => FileDiff(f, 40 - i, 1)))));
        Assert.Contains("- …and 1 more area is not listed.", section);
        Assert.DoesNotContain(section, l => l.Contains("none", StringComparison.Ordinal));
    }

    [Fact]
    public void NoDiff_OrNoFile_GivesNoSection()
    {
        Assert.Null(ChangeWalkthroughBuilder.Build(new[] { "src/a.ts" }, null));
        Assert.Null(ChangeWalkthroughBuilder.Build(Array.Empty<string>(), ""));
        Assert.Empty(Section(null));
        Assert.Empty(Section(new ChangeWalkthrough(Array.Empty<WalkthroughArea>())));
    }

    [Theory]
    [InlineData(11, "…and 1 more area.")]
    [InlineData(14, "…and 4 more areas.")]
    public void OverTenAreas_ShowsTen_AndCountsTheRest(int areas, string note)
    {
        var files = Enumerable.Range(1, areas).Select(i => $"src/m{i:00}/feature.ts").ToList();
        var diff = string.Concat(files.Select((f, i) => FileDiff(f, 40 - i, 0)));

        var section = Section(ChangeWalkthroughBuilder.Build(files, diff));

        Assert.Equal(WalkthroughMarkdown.MaxRows, section.Count(l => l.StartsWith("| `src/m", StringComparison.Ordinal)));
        Assert.Contains("| `src/m01` | 1 | +40 / −0 | 1 source |", section);
        Assert.DoesNotContain(section, l => l.Contains("`src/m11`", StringComparison.Ordinal));
        Assert.Equal(note, section[^3]);
    }

    [Fact]
    public void TheCombinedRow_IsNotCounted_InTheCap_AndAlwaysShows()
    {
        var files = Enumerable.Range(1, 12).Select(i => $"src/m{i:00}/feature.ts").Append("docs/guide.md").ToList();
        var diff = string.Concat(files.Select((f, i) => FileDiff(f, 40 - i, 0)));

        var section = Section(ChangeWalkthroughBuilder.Build(files, diff));

        Assert.Equal(WalkthroughMarkdown.MaxRows, section.Count(l => l.StartsWith("| `src/m", StringComparison.Ordinal)));
        var rows = section.Where(l => l.StartsWith("| ", StringComparison.Ordinal) && !l.StartsWith("| Area", StringComparison.Ordinal) && !l.StartsWith("| ---", StringComparison.Ordinal)).ToList();
        Assert.Equal(WalkthroughMarkdown.MaxRows + 1, rows.Count);
        Assert.StartsWith($"| {WalkthroughMarkdown.DocsAndConfigName} |", rows[^1], StringComparison.Ordinal);
        Assert.Equal("…and 2 more areas.", section[^3]);
    }

    [Fact]
    public void ExactlyTenAreas_HasNoMoreLine()
    {
        var files = Enumerable.Range(1, 10).Select(i => $"src/m{i:00}/feature.ts").ToList();
        var section = Section(ChangeWalkthroughBuilder.Build(files, string.Concat(files.Select(f => FileDiff(f, 1, 0)))));
        Assert.DoesNotContain(section, l => l.Contains("more area", StringComparison.Ordinal));
    }

    [Fact]
    public void ManyAddedFiles_NameThree_AndCountTheRest()
    {
        var files = Enumerable.Range(1, 5).Select(i => $"src/orders/f{i}.ts").ToList();
        var diff = string.Concat(files.Select(f => FileDiff(f, 2, 0, "new")));

        var row = Assert.Single(Rows(ChangeWalkthroughBuilder.Build(files, diff)));

        Assert.Equal("| `src/orders` | 5 | +10 / −0 | 5 source; adds `f1.ts`, `f2.ts`, `f3.ts` and 2 more; largest `f1.ts` (+2 / −0) |", row);
    }

    [Fact]
    public void TwoAddedFiles_AreJoinedWithAnd()
    {
        var files = new[] { "src/orders/a.ts", "src/orders/b.ts" };
        var diff = FileDiff("src/orders/a.ts", 3, 0, "new") + FileDiff("src/orders/b.ts", 1, 0, "new");
        Assert.Contains("adds `a.ts` and `b.ts`", Assert.Single(Rows(ChangeWalkthroughBuilder.Build(files, diff))));
    }

    [Fact]
    public void Ties_BreakByFilesThenName_AndTheCombinedRowComesLast()
    {
        var files = new[] { "src/b/x.ts", "src/a/x.ts", "README.md" };
        var diff = FileDiff("src/b/x.ts", 5, 0) + FileDiff("src/a/x.ts", 5, 0) + FileDiff("README.md", 5, 0);
        var rows = Rows(ChangeWalkthroughBuilder.Build(files, diff));
        Assert.StartsWith("| `src/a`", rows[0]);
        Assert.StartsWith("| `src/b`", rows[1]);
        Assert.StartsWith("| Docs and config", rows[2]);
    }

    [Fact]
    public void AddedAndDeleted_ReadOnlyTheFileHeaders()
    {
        // A removed line "-- x" shows as "--- x" in a hunk and must not be read as a header; an empty new or deleted file has only its mode line.
        var diff = string.Join('\n', new[]
        {
            "diff --git a/src/a.sql b/src/a.sql", "--- a/src/a.sql", "+++ b/src/a.sql", "@@ -1,2 +1,1 @@", "--- /dev/null", " keep",
            "+++ /dev/null",
            "diff --git a/src/empty.ts b/src/empty.ts", "new file mode 100644", "index 0000000..e69de29",
            "diff --git a/src/gone.ts b/src/gone.ts", "deleted file mode 100644", "index e69de29..0000000",
            "diff --git a/src/my file.ts b/src/my file.ts", "new file mode 100644", "--- /dev/null", "+++ b/src/my file.ts", "@@ -0,0 +1 @@", "+x",
        }) + "\n";

        var (added, deleted) = ChangeWalkthroughBuilder.AddedAndDeleted(diff);

        Assert.Equal(new[] { "src/empty.ts", "src/my file.ts" }, added.OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(new[] { "src/gone.ts" }, deleted);
    }

    [Fact]
    public void BinaryAndOversizeFiles_TheFilterSkips_AreNamedInTheCombinedRow_WithoutLines()
    {
        var files = new[] { "src/orders/pricing.ts", "README.md" };
        var diff = FileDiff("src/orders/pricing.ts", 5, 1) + FileDiff("README.md", 2, 0)
            + "diff --git a/assets/logo.png b/assets/logo.png\nnew file mode 100644\nindex 0000000..1111111\nBinary files /dev/null and b/assets/logo.png differ\n"
            + FileDiff("src/orders/seed.ts", 900, 0, "new")
            + FileDiff("src/legacy/old.ts", 0, 4, "deleted");
        var skipped = new[]
        {
            new ReviewSkippedFile("assets/logo.png", ReviewSkipReason.Binary),
            new ReviewSkippedFile("src/orders/seed.ts", ReviewSkipReason.OverSizeLimit),
            new ReviewSkippedFile("src/legacy/old.ts", ReviewSkipReason.Missing),
        };

        var walkthrough = ChangeWalkthroughBuilder.Build(files, diff, skipped)!;
        var effort = ReviewEffortEstimator.Estimate(files, diff, null)!;
        var docs = Assert.Single(walkthrough.Areas, a => a.IsDocsAndConfig);

        Assert.Equal(new[] { ("assets/logo.png", ReviewSkipReason.Binary), ("src/orders/seed.ts", ReviewSkipReason.OverSizeLimit) },
            docs.SkippedFiles.Select(f => (f.Path, f.Reason)).OrderBy(x => x.Path, StringComparer.Ordinal));
        Assert.Equal(new[] { "README.md" }, docs.Files.Select(f => f.Path));
        Assert.Equal((2, 0), (docs.Added, docs.Removed));
        var modules = walkthrough.Areas.Where(a => !a.IsDocsAndConfig).ToList();
        Assert.Equal(effort.LinesAdded, modules.Sum(a => a.Added));
        Assert.Equal(effort.Files, modules.Sum(a => a.Files.Count));
        Assert.Contains("| Docs and config | 1 | +2 / −0 | 1 doc; skips `assets/logo.png` (binary) and `src/orders/seed.ts` (over the size limit) |", Rows(walkthrough));
        Assert.Contains("| `src/legacy` | 0 | +0 / −0 | deletes `old.ts` (−4) |", Rows(walkthrough));
    }

    [Fact]
    public void OnlySkippedFiles_StillGiveTheCombinedRow_AndManyAreCounted()
    {
        var skipped = Enumerable.Range(1, 5).Select(i => new ReviewSkippedFile($"img/p{i}.png", ReviewSkipReason.Binary)).ToList();
        var row = Assert.Single(Rows(ChangeWalkthroughBuilder.Build(Array.Empty<string>(), "", skipped)));
        Assert.Equal("| Docs and config | 0 | +0 / −0 | skips `img/p1.png` (binary), `img/p2.png` (binary), `img/p3.png` (binary) and 2 more |", row);
    }

    [Fact]
    public void MissingOrUnreadablePaths_AndDiffFilesOutsideTheList_AreNotNamed()
    {
        // A submodule, a symbolic link to a directory and an unreadable file are skipped for another reason than binary or size; a file that is only in
        // the diff is never taken for a skipped one.
        var diff = FileDiff("src/app/café.ts", 3, 0, "new") + "diff --git a/vendor/lib b/vendor/lib\nnew file mode 160000\nindex 0000000..1111111\n--- /dev/null\n+++ b/vendor/lib\n@@ -0,0 +1 @@\n+Subproject commit 1111111\n";
        var skipped = new[]
        {
            new ReviewSkippedFile("vendor/lib", ReviewSkipReason.Missing),
            new ReviewSkippedFile("src/shared", ReviewSkipReason.Missing),
            new ReviewSkippedFile("src/locked.ts", ReviewSkipReason.Unreadable),
        };

        var walkthrough = ChangeWalkthroughBuilder.Build(Array.Empty<string>(), diff, skipped);

        Assert.Null(walkthrough);
        Assert.True(DiffService.IsBinaryPath("assets/Logo.PNG"));
        Assert.False(DiffService.IsBinaryPath("data/seed.sql"));
    }

    [Fact]
    public void DeletionOnlyRows_SortByTheLinesTheyDelete_SoTheCapKeepsALargeDeletion()
    {
        var files = Enumerable.Range(1, 11).Select(i => $"src/m{i:00}/feature.ts").ToList();
        var diff = string.Concat(files.Select((f, i) => FileDiff(f, 40 - i, 0))) + FileDiff("src/legacy/big.ts", 0, 500, "deleted");

        var rows = Rows(ChangeWalkthroughBuilder.Build(files, diff));

        Assert.Equal("| `src/legacy` | 0 | +0 / −0 | deletes `big.ts` (−500) |", rows[0]);
        Assert.Equal(WalkthroughMarkdown.MaxRows, rows.Count);
    }

    [Fact]
    public void TheCombinedRow_IsAlwaysLast_EvenWithTheMostLines()
    {
        var files = new[] { "src/a/x.ts", "docs/guide.md" };
        var diff = FileDiff("src/a/x.ts", 1, 0) + FileDiff("docs/guide.md", 300, 0) + FileDiff("src/b/old.ts", 0, 2, "deleted");
        var rows = Rows(ChangeWalkthroughBuilder.Build(files, diff));
        Assert.StartsWith("| `src/b`", rows[0]);
        Assert.StartsWith("| `src/a`", rows[1]);
        Assert.StartsWith("| Docs and config | 1 | +300 / −0", rows[2]);
    }

    [Theory]
    [InlineData("\"a/src/tab\\there.ts\"", "a/src/tab\there.ts")]
    [InlineData("\"a/src/caf\\303\\251.ts\"", "a/src/café.ts")]
    [InlineData("\"a/src/say \\\"hi\\\".ts\"", "a/src/say \"hi\".ts")]
    [InlineData("\"a/src/back\\\\slash.ts\"", "a/src/back\\slash.ts")]
    [InlineData("a/src/plain.ts", "a/src/plain.ts")]
    [InlineData("\"", "\"")]
    public void GitQuotedPath_ReadsCQuotedPaths(string quoted, string expected)
    {
        Assert.Equal(expected, GitQuotedPath.Unquote(quoted));
    }

    [Fact]
    public void CQuotedHeaders_AreUnquoted_ThenEscapedForTheTable()
    {
        var diff = string.Join('\n', new[]
        {
            "diff --git \"a/src/orders/new\\tfile.ts\" \"b/src/orders/new\\tfile.ts\"", "new file mode 100644", "index 0000000..e69de29",
            "diff --git \"a/src/legacy/caf\\303\\251 `x`.ts\" \"b/src/legacy/caf\\303\\251 `x`.ts\"", "deleted file mode 100644",
            "--- \"a/src/legacy/caf\\303\\251 `x`.ts\"", "+++ /dev/null", "@@ -1,2 +0,0 @@", "-a", "-b",
        }) + "\n";

        var (added, deleted) = ChangeWalkthroughBuilder.AddedAndDeleted(diff);
        Assert.Equal(new[] { "src/orders/new\tfile.ts" }, added);
        Assert.Equal(new[] { "src/legacy/café `x`.ts" }, deleted);

        var rows = Rows(ChangeWalkthroughBuilder.Build(new[] { "src/orders/new\tfile.ts" }, diff));
        Assert.Contains("| `src/legacy` | 0 | +0 / −0 | deletes `café x.ts` (−2) |", rows);
        Assert.Contains(rows, r => r.Contains("adds `new file.ts`", StringComparison.Ordinal));
    }

    [Fact]
    public void FileKinds_FollowTheEstimateAndTheClassifier()
    {
        Assert.Equal(WalkthroughFileKind.Test, ChangeWalkthroughBuilder.KindOf("tests/orders/checkout_test.py", true));
        Assert.Equal(WalkthroughFileKind.Config, ChangeWalkthroughBuilder.KindOf("package.json", true));
        Assert.Equal(WalkthroughFileKind.Source, ChangeWalkthroughBuilder.KindOf("src/orders/Checkout.csproj", true));
        Assert.Equal(WalkthroughFileKind.Docs, ChangeWalkthroughBuilder.KindOf("docs/a.yml", false));
        Assert.Equal(WalkthroughFileKind.Generated, ChangeWalkthroughBuilder.KindOf("src/a.min.js", false));
        Assert.Equal(WalkthroughFileKind.Binary, ChangeWalkthroughBuilder.KindOf("assets/logo.png", false));
    }

    [Theory]
    [InlineData("src/a`b.ts", "`src/ab.ts`")]
    [InlineData("src/a|b.ts", "`src/a\\|b.ts`")]
    [InlineData("src/‮gnp.ts", "`src/gnp.ts`")]
    [InlineData("src/a\nb\r\n\tc.ts", "`src/a b c.ts`")]
    [InlineData("src/<img src=x>@acme-co/[x](https://example.test).ts", "`src/<img src=x>@acme-co/[x](https://example.test).ts`")]
    [InlineData("``", "—")]
    [InlineData("​", "—")]
    public void PathSpan_IsOneSafeCodeSpan(string path, string expected)
    {
        Assert.Equal(expected, WalkthroughMarkdown.PathSpan(path));
    }

    [Fact]
    public void PathSpan_CutsLongPathsTo200Characters()
    {
        var span = WalkthroughMarkdown.PathSpan("src/" + new string('a', 400) + ".ts");
        Assert.Equal(WalkthroughMarkdown.PathMax + 2, span.Length);
        Assert.EndsWith("…`", span);

        // A surrogate pair at the cut is not split.
        var emoji = WalkthroughMarkdown.PathSpan(new string('a', 198) + "\U0001F600\U0001F600");
        Assert.DoesNotContain(emoji, c => char.IsSurrogate(c));
    }

    [Fact]
    public void HostilePaths_CannotBreakTheTable_OrTheSection()
    {
        var hostile = new[]
        {
            "src/x|y/a`b|c.ts",
            "src/orders/" + WalkthroughMarkdown.EndMarker + ".ts",
            "src/‮orders/evil.ts",
            "src/orders/" + new string('z', 500) + ".ts",
        };
        var diff = string.Concat(hostile.Select(p => FileDiff(p, 1, 0, "new")));

        var section = Section(ChangeWalkthroughBuilder.Build(hostile, diff));
        var rows = section.Where(l => l.StartsWith("| ", StringComparison.Ordinal)).Skip(2).ToList();

        Assert.Equal(1, section.Count(l => l == WalkthroughMarkdown.EndMarker));
        Assert.Equal(WalkthroughMarkdown.EndMarker, section[^2]);
        Assert.Equal(3, rows.Count);
        foreach (var row in rows)
        {
            // Every cell boundary is an unescaped pipe outside a code span: exactly five per row.
            var unescaped = row.Where((c, i) => c == '|' && (i == 0 || row[i - 1] != '\\')).Count();
            Assert.Equal(5, unescaped);
            Assert.DoesNotContain('‮', row);
            Assert.DoesNotContain('\n', row);
        }
        Assert.Contains(rows, r => r.StartsWith("| `src/x\\|y` |", StringComparison.Ordinal));
        Assert.All(section, l => Assert.True(l.Length < 1200, l));
    }

    [Fact]
    public void ReportMd_CarriesTheSectionAfterTheHeader_BeforeTheFindings()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-walk-{Guid.NewGuid():N}");
        try
        {
            var files = new[] { "src/orders/pricing.ts" };
            var walkthrough = ChangeWalkthroughBuilder.Build(files, FileDiff("src/orders/pricing.ts", 3, 0, "new"));
            var finding = new Finding { Id = "X", Rule = "Custom-x", Message = "m", Severity = Severity.Minor, Category = "Custom", File = "src/orders/pricing.ts" };
            ArtifactWriter.Write(dir, new[] { finding }, new ArtifactMetadata { Repository = "acme-co/acme-orders-web" }, walkthrough: walkthrough);
            var report = File.ReadAllText(Path.Combine(dir, "report.md")).Replace("\r\n", "\n").Split('\n').ToList();

            var start = report.IndexOf(WalkthroughMarkdown.StartMarker);
            Assert.True(start > report.IndexOf("**Repository:** acme-co/acme-orders-web"));
            Assert.True(report.IndexOf(WalkthroughMarkdown.EndMarker) < report.FindIndex(l => l.StartsWith("<summary><strong>Findings", StringComparison.Ordinal)));
            Assert.Contains("| `src/orders` | 1 | +3 / −0 | 1 source; adds `pricing.ts` |", report);

            ArtifactWriter.Write(dir, new[] { finding });
            Assert.DoesNotContain("eip-walkthrough", File.ReadAllText(Path.Combine(dir, "report.md")));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}

/// <summary>The <c>report.walkthrough.enabled</c> policy switch.</summary>
public class WalkthroughPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-walkthrough-{Guid.NewGuid():N}");

    public WalkthroughPolicyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void IsOnByDefault_AndOffOnlyWhenSetToFalse()
    {
        Assert.True(PolicyLoader.LoadReportWalkthrough(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportWalkthrough(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportWalkthrough(Write("report:\n  reviewEffort:\n    enabled: false\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportWalkthrough(Write("report:\n  walkthrough: {}\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportWalkthrough(Write("report:\n  walkthrough:\n    enabled: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportWalkthrough(Write("report:\n  walkthrough:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportWalkthrough(Write("report:\n  walkthrough:\n    enabled: off\n")).Enabled);
    }

    [Fact]
    public void AnUnrecognisedValue_StaysOn_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  walkthrough:\n    enabled: maybe\n");
        Assert.True(PolicyLoader.LoadReportWalkthrough(path).Enabled);
        Assert.Equal("report.walkthrough.enabled: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(PolicyDiagnostics.StructureWarnings(Write("report:\n  walkthrough:\n    enabled: false\n")));
    }

    // The file list is literal (git diff --name-only -z): a file named "a.ts", quotes included, and a file named a.ts are two files.
    [Fact]
    public void AFileNamedWithQuotes_AndTheUnquotedName_AreBothListed()
    {
        var diff = string.Join('\n',
            "diff --git \"a/\\\"a.ts\\\"\" \"b/\\\"a.ts\\\"\"", "new file mode 100644", "--- /dev/null", "+++ \"b/\\\"a.ts\\\"\"", "@@ -0,0 +1 @@", "+x",
            "diff --git a/a.ts b/a.ts", "new file mode 100644", "--- /dev/null", "+++ b/a.ts", "@@ -0,0 +1,2 @@", "+y", "+z") + "\n";

        var walkthrough = ChangeWalkthroughBuilder.Build(new[] { "\"a.ts\"", "a.ts" }, diff);

        var files = walkthrough!.Areas.SelectMany(a => a.Files).ToDictionary(f => f.Path, f => f.Added);
        Assert.Equal(1, files["\"a.ts\""]);
        Assert.Equal(2, files["a.ts"]);
    }
}
