using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>The collector of analysis limits, the places that feed it from the host, and how report.md and run-summary.json carry it.</summary>
public class AnalysisLimitsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-limits-{Guid.NewGuid():N}");

    public AnalysisLimitsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Write(string relative, string content)
    {
        var full = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    // --- The collector ---

    [Fact]
    public void ANewCollector_IsEmpty()
    {
        var limits = new AnalysisLimits();

        Assert.True(limits.IsEmpty);
        Assert.Equal(0, limits.Count);
        Assert.Empty(limits.Snapshot());
    }

    [Fact]
    public void Record_KeepsAreaKindDetailAndCount()
    {
        var limits = new AnalysisLimits();

        limits.Record("PrRisk.BlastRadius", AnalysisLimitKinds.Cap, "The scan stopped at 20000 source files.", 20000);

        Assert.False(limits.IsEmpty);
        Assert.Equal(1, limits.Count);
        Assert.Equal(new AnalysisLimit("PrRisk.BlastRadius", "cap", "The scan stopped at 20000 source files.", 20000), Assert.Single(limits.Snapshot()));
    }

    [Fact]
    public void TheKinds_AreTheFiveDocumentedValues()
    {
        Assert.Equal(new[] { "cap", "skip", "timeout", "truncated", "excluded" }, AnalysisLimitKinds.All.ToArray());
    }

    [Fact]
    public void AnIdenticalEntry_IsRecordedOnce_AndADifferentCountIsAnotherEntry()
    {
        var limits = new AnalysisLimits();

        limits.Record("Diff", AnalysisLimitKinds.Skip, "One file is too large.", 1);
        limits.Record("Diff", AnalysisLimitKinds.Skip, "One file is too large.", 1);
        limits.Record("Diff", AnalysisLimitKinds.Skip, "One file is too large.", 2);

        Assert.Equal(2, limits.Snapshot().Count);
    }

    [Fact]
    public void Snapshot_IsOrderedByAreaKindDetailAndCount_WhateverTheRecordingOrder()
    {
        var entries = new (string Area, string Kind, string Detail, int? Count)[]
        {
            ("SarifIngest", "cap", "b", null),
            ("AI", "truncated", "a", 3),
            ("SarifIngest", "cap", "a", null),
            ("SarifIngest", "skip", "a", 2),
            ("SarifIngest", "cap", "a", 1)
        };
        var forward = new AnalysisLimits();
        foreach (var e in entries)
            forward.Record(e.Area, e.Kind, e.Detail, e.Count);
        var backward = new AnalysisLimits();
        foreach (var e in Enumerable.Reverse(entries))
            backward.Record(e.Area, e.Kind, e.Detail, e.Count);

        Assert.Equal(forward.Snapshot().ToArray(), backward.Snapshot().ToArray());
        Assert.Equal(
            new[] { "AI|truncated|a|3", "SarifIngest|cap|a|-", "SarifIngest|cap|a|1", "SarifIngest|cap|b|-", "SarifIngest|skip|a|2" },
            forward.Snapshot().Select(e => $"{e.Area}|{e.Kind}|{e.Detail}|{e.Count?.ToString() ?? "-"}").ToArray());
    }

    [Fact]
    public void Record_FlattensControlCharacters_ToOneLine()
    {
        var limits = new AnalysisLimits();

        limits.Record("Area\r\nTwo", AnalysisLimitKinds.Skip, "line one\r\nline two\t\u0007x\u001b[31m");

        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal("Area Two", entry.Area);
        Assert.Equal("line one line two x [31m", entry.Detail);
    }

    [Fact]
    public void Record_CutsALongAreaAndALongDetail_AndNeverSplitsASurrogatePair()
    {
        var limits = new AnalysisLimits();

        limits.Record(new string('a', 200), AnalysisLimitKinds.Cap, new string('x', 1000));
        // A cut at 397 characters would fall between the two halves of this pair, so the cut moves one character back.
        limits.Record("Emoji", AnalysisLimitKinds.Cap, new string('y', 396) + "\U0001F600" + new string('z', 50));

        var snapshot = limits.Snapshot();
        var plain = snapshot.Single(e => e.Area.StartsWith('a'));
        Assert.Equal(AnalysisLimits.MaxAreaLength, plain.Area.Length);
        Assert.Equal(AnalysisLimits.MaxDetailLength, plain.Detail.Length);
        Assert.EndsWith("...", plain.Detail);
        var emoji = snapshot.Single(e => e.Area == "Emoji");
        Assert.True(emoji.Detail.Length <= AnalysisLimits.MaxDetailLength);
        Assert.EndsWith("...", emoji.Detail);
        Assert.DoesNotContain(emoji.Detail, c => char.IsSurrogate(c));
        // The text round-trips through JSON, which fails on half a pair.
        Assert.NotEmpty(JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public void Record_ReplacesAnEmptyAreaOrDetailWithAFixedText()
    {
        var limits = new AnalysisLimits();

        limits.Record("  ", AnalysisLimitKinds.Cap, "");

        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal("Host", entry.Area);
        Assert.Equal("The analysis was limited.", entry.Detail);
    }

    [Theory]
    [InlineData("TIMEOUT", "timeout")]
    [InlineData("Excluded", "excluded")]
    [InlineData("something-else", "cap")]
    [InlineData("", "cap")]
    public void Record_NormalisesTheKind_AndTakesAnUnknownOneAsACap(string kind, string expected)
    {
        var limits = new AnalysisLimits();

        limits.Record("Area", kind, "Detail.");

        Assert.Equal(expected, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void ANegativeCount_IsRecordedAsNoCount_AndZeroIsKept()
    {
        var limits = new AnalysisLimits();

        limits.Record("Area", AnalysisLimitKinds.Cap, "Negative.", -4);
        limits.Record("Area", AnalysisLimitKinds.Cap, "Zero.", 0);

        var snapshot = limits.Snapshot();
        Assert.Null(snapshot.Single(e => e.Detail == "Negative.").Count);
        Assert.Equal(0, snapshot.Single(e => e.Detail == "Zero.").Count);
    }

    [Fact]
    public void MoreThanTheMaximum_ListsExactlyTheMaximum_TheLastBeingOneEntryThatCountsTheRest()
    {
        var limits = new AnalysisLimits();

        for (var i = 0; i < AnalysisLimits.MaxEntries + 7; i++)
            limits.Record("Area", AnalysisLimitKinds.Skip, $"Detail {i:000}");

        Assert.Equal(AnalysisLimits.MaxEntries + 7, limits.Count);
        var snapshot = limits.Snapshot();
        Assert.Equal(AnalysisLimits.MaxEntries, snapshot.Count);
        var last = snapshot[^1];
        Assert.Equal("Limits", last.Area);
        Assert.Equal(AnalysisLimitKinds.Cap, last.Kind);
        Assert.Equal(8, last.Count);
        Assert.Contains("8 further limit(s) are not listed", last.Detail);
        // The survivors are the first ones in the fixed order.
        for (var i = 0; i < AnalysisLimits.MaxEntries - 1; i++)
            Assert.Equal($"Detail {i:000}", snapshot[i].Detail);
    }

    [Fact]
    public void BeyondTheStorageCeiling_NewEntriesAreCountedButNotStored()
    {
        var limits = new AnalysisLimits();
        for (var i = 0; i < AnalysisLimits.MaxStoredEntries + 25; i++)
            limits.Record("Area", AnalysisLimitKinds.Skip, $"Detail {i:00000}");

        // An entry that is already stored is not counted again.
        limits.Record("Area", AnalysisLimitKinds.Skip, "Detail 00000");

        Assert.Equal(AnalysisLimits.MaxStoredEntries + 25, limits.Count);
        var snapshot = limits.Snapshot();
        Assert.Equal(AnalysisLimits.MaxEntries, snapshot.Count);
        var last = snapshot[^1];
        Assert.Equal("Limits", last.Area);
        Assert.Equal(AnalysisLimits.MaxStoredEntries + 25 - (AnalysisLimits.MaxEntries - 1), last.Count);
        Assert.Equal("Detail 00000", snapshot[0].Detail);
    }

    [Fact]
    public void WhichEntriesSurviveTheMaximum_DoesNotDependOnTheRecordingOrder()
    {
        var details = Enumerable.Range(0, AnalysisLimits.MaxEntries + 20).Select(i => $"Detail {i:000}").ToArray();
        var forward = new AnalysisLimits();
        foreach (var d in details)
            forward.Record("Area", AnalysisLimitKinds.Skip, d);
        var backward = new AnalysisLimits();
        foreach (var d in details.Reverse())
            backward.Record("Area", AnalysisLimitKinds.Skip, d);

        Assert.Equal(forward.Snapshot().ToArray(), backward.Snapshot().ToArray());
    }

    [Fact]
    public void ARepeatedEntryBeyondTheMaximum_IsNotCountedAgain()
    {
        var limits = new AnalysisLimits();
        for (var i = 0; i < AnalysisLimits.MaxEntries + 3; i++)
            limits.Record("Area", AnalysisLimitKinds.Skip, $"Detail {i:000}");

        for (var repeat = 0; repeat < 5; repeat++)
            limits.Record("Area", AnalysisLimitKinds.Skip, $"Detail {AnalysisLimits.MaxEntries + 2:000}");

        Assert.Equal(AnalysisLimits.MaxEntries + 3, limits.Count);
        var snapshot = limits.Snapshot();
        Assert.Equal(AnalysisLimits.MaxEntries, snapshot.Count);
        Assert.Equal(4, snapshot[^1].Count);
    }

    [Fact]
    public void ExactlyTheMaximum_HasNoOverflowEntry()
    {
        var limits = new AnalysisLimits();
        for (var i = 0; i < AnalysisLimits.MaxEntries; i++)
            limits.Record("Area", AnalysisLimitKinds.Skip, $"Detail {i:000}");

        var snapshot = limits.Snapshot();

        Assert.Equal(AnalysisLimits.MaxEntries, snapshot.Count);
        Assert.DoesNotContain(snapshot, e => e.Area == "Limits");
    }

    [Fact]
    public void Record_RemovesBidirectionalAndZeroWidthCharacters()
    {
        var limits = new AnalysisLimits();
        var hidden = "\u200B\u200C\u200D\u200E\u200F\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069\uFEFF";

        limits.Record("Ar" + hidden + "ea", AnalysisLimitKinds.Skip, "safe" + hidden + "text \u202Egnp.exe");

        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal("Area", entry.Area);
        Assert.Equal("safetext gnp.exe", entry.Detail);
    }

    [Fact]
    public void ParallelPlugins_RecordWithoutLosingOrDuplicatingAnEntry()
    {
        var limits = new AnalysisLimits();

        Parallel.For(0, 400, i => limits.Record("Area", AnalysisLimitKinds.Skip, $"Detail {i % 40:00}", i % 40));

        Assert.Equal(40, limits.Snapshot().Count);
        Assert.Equal(40, limits.Count);
    }

    [Fact]
    public void EveryContextHasItsOwnCollector_AndACopyOfAContextSharesIt()
    {
        var first = new ReviewContext { RepoRoot = "." };
        var second = new ReviewContext { RepoRoot = "." };

        Assert.NotSame(first.Limits, second.Limits);

        var narrowed = first with { ChangedFiles = new[] { "src/a.cs" } };
        narrowed.Limits.Record("Paths", AnalysisLimitKinds.Excluded, "Excluded.", 1);

        Assert.Same(first.Limits, narrowed.Limits);
        Assert.Single(first.Limits.Snapshot());
        Assert.True(second.Limits.IsEmpty);
    }

    // --- The places that feed it ---

    [Fact]
    public void SafeReadSkips_AddTheirCountsAsSkippedFiles()
    {
        var skips = new SafeReadSkips();
        skips.Record(SafeReadStatus.TooLarge, "src/a.ts");
        skips.Record(SafeReadStatus.TooLarge, "src/b.ts");
        skips.Record(SafeReadStatus.SymbolicLink, "src/link.ts");
        skips.Record(SafeReadStatus.Missing, "src/deleted.ts");
        var limits = new AnalysisLimits();

        skips.AddTo(limits);

        var snapshot = limits.Snapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.All(snapshot, e =>
        {
            Assert.Equal("SafeFileReader", e.Area);
            Assert.Equal("skip", e.Kind);
        });
        var large = Assert.Single(snapshot, e => e.Detail.Contains("larger than 2 MB", StringComparison.Ordinal));
        Assert.Equal(2, large.Count);
        var links = Assert.Single(snapshot, e => e.Detail.Contains("symbolic link", StringComparison.Ordinal));
        Assert.Equal(1, links.Count);
    }

    [Fact]
    public void SafeReadSkips_WhenNothingWasSkipped_AddNothing_AndAddingTwiceAddsNothingNew()
    {
        var limits = new AnalysisLimits();
        new SafeReadSkips().AddTo(limits);
        Assert.True(limits.IsEmpty);

        var skips = new SafeReadSkips();
        skips.Record(SafeReadStatus.TooLarge, "src/a.ts");
        skips.AddTo(limits);
        skips.AddTo(limits);

        Assert.Single(limits.Snapshot());
    }

    [Fact]
    public void AnOversizeFile_ReadThroughTheSafeReader_IsRecordedAsASkippedFile()
    {
        Write("src/big.ts", new string('x', (int)SafeFileReader.MaxFileBytes + 10));
        var skips = new SafeReadSkips();
        var limits = new AnalysisLimits();

        var read = SafeFileReader.ReadText(_root, "src/big.ts");
        skips.Record(read.Status, "src/big.ts");
        skips.AddTo(limits);

        Assert.Equal(SafeReadStatus.TooLarge, read.Status);
        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal("SafeFileReader", entry.Area);
        Assert.Equal("skip", entry.Kind);
        Assert.Equal(1, entry.Count);
    }

    [Fact]
    public void FilterForReview_RecordsTheFilesOverTheSizeLimit_ButNotBinaryOrDeletedFiles()
    {
        Write("src/small.ts", "export const a = 1;\n");
        Write("src/huge.ts", new string('x', (int)DiffService.DefaultMaxFileBytes + 10));
        Write("assets/logo.png", "not really a png");
        var limits = new AnalysisLimits();

        var kept = DiffService.FilterForReview(_root, new[] { "src/small.ts", "src/huge.ts", "assets/logo.png", "src/deleted.ts" }, limits);

        Assert.Equal(new[] { "src/small.ts" }, kept.ToArray());
        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal("Diff", entry.Area);
        Assert.Equal("skip", entry.Kind);
        Assert.Equal(1, entry.Count);
        Assert.Contains("EIP_MAX_FILE_BYTES", entry.Detail);
    }

    [Fact]
    public void FilterForReview_WithoutACollector_StillFilters()
    {
        Write("src/small.ts", "export const a = 1;\n");
        Write("src/huge.ts", new string('x', (int)DiffService.DefaultMaxFileBytes + 10));

        Assert.Equal(new[] { "src/small.ts" }, DiffService.FilterForReview(_root, new[] { "src/small.ts", "src/huge.ts" }).ToArray());
    }

    [Fact]
    public void PathExclusion_RecordsHowManyChangedFilesItRemoved()
    {
        var context = new ReviewContext
        {
            RepoRoot = _root,
            ChangedFiles = new[] { "src/orders.cs", "package-lock.json", "web/dist/app.js" }
        };

        var narrowed = PathExclusion.Apply(context, PathExclusion.DefaultExclude);

        Assert.Equal(new[] { "src/orders.cs" }, narrowed.ChangedFiles.ToArray());
        var entry = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("Paths", entry.Area);
        Assert.Equal("excluded", entry.Kind);
        Assert.Equal(2, entry.Count);
        Assert.Contains("removed 2 of 3 changed file(s)", entry.Detail);
    }

    [Fact]
    public void PathExclusion_WhenNothingMatches_RecordsNothing()
    {
        var context = new ReviewContext { RepoRoot = _root, ChangedFiles = new[] { "src/orders.cs" } };

        PathExclusion.Apply(context, PathExclusion.DefaultExclude);
        PathExclusion.Apply(context, Array.Empty<string>());

        Assert.True(context.Limits.IsEmpty);
    }

    // --- report.md ---

    private string WriteReport(IReadOnlyList<AnalysisLimit>? limits, IReadOnlyList<Finding>? findings = null)
    {
        var dir = Path.Combine(_root, "out-" + Guid.NewGuid().ToString("N"));
        ArtifactWriter.Write(dir, findings ?? Array.Empty<Finding>(), limits: limits);
        return File.ReadAllText(Path.Combine(dir, "report.md"));
    }

    [Fact]
    public void Report_WithLimits_HasAnAnalysisLimitsSection_BeforeTheFindings()
    {
        var limits = new[]
        {
            new AnalysisLimit("PrRisk.BlastRadius", "cap", "The importer scan stopped at its limit of 20000 source files.", 20000),
            new AnalysisLimit("PrRisk.HotspotChurn", "timeout", "The git log took too long.")
        };
        var findings = new[]
        {
            new Finding { Id = "T-1", Severity = Severity.Minor, Rule = "TestRule", Message = "Problem", File = "src/app.ts", Category = "Test" }
        };

        var report = WriteReport(limits, findings);

        Assert.Contains("## Analysis limits", report);
        Assert.Contains("limited in 2 place(s)", report);
        Assert.Contains("- **PrRisk.BlastRadius** (cap): The importer scan stopped at its limit of 20000 source files.", report);
        Assert.Contains("- **PrRisk.HotspotChurn** (timeout): The git log took too long.", report);
        Assert.True(report.IndexOf("## Analysis limits", StringComparison.Ordinal) < report.IndexOf("Findings (", StringComparison.Ordinal));
    }

    [Fact]
    public void Report_EscapesEveryTextOfALimit()
    {
        var limits = new[]
        {
            new AnalysisLimit("Area_*", "skip", "Source '<b>x</b>' @team [link](http://e.test) | `code` ![img](http://e.test/i.png) <!-- hidden -->", 3)
        };

        var report = WriteReport(limits);

        Assert.Contains("- **Area\\_\\*** (skip): Source '&lt;b&gt;x&lt;/b&gt;' \u2060&#64;team \\[link\\]\\(http\\://e.test\\) \\| \\`code\\` \\!\\[img\\]\\(http\\://e.test/i.png\\) &lt;\\!-- hidden --&gt;", report);
        Assert.DoesNotContain("<b>", report);
        Assert.DoesNotContain("<!--", report);
        Assert.DoesNotContain("@team", report);
        Assert.DoesNotContain("[link](", report);
    }

    [Fact]
    public void Report_FlattensANewlineInALimit_SoItCannotStartAnotherListItemOrHeading()
    {
        var limits = new[] { new AnalysisLimit("Area", "skip", "first\n# Heading\n- injected item") };

        var report = WriteReport(limits);

        Assert.Contains("- **Area** (skip): first \\# Heading - injected item", report);
        Assert.DoesNotContain("\n# Heading", report);
        Assert.DoesNotContain("\n- injected item", report);
    }

    [Fact]
    public void Report_WithoutLimits_HasNoSection()
    {
        Assert.DoesNotContain("Analysis limits", WriteReport(null));
        Assert.DoesNotContain("Analysis limits", WriteReport(Array.Empty<AnalysisLimit>()));
    }

    // --- run-summary.json ---

    [Fact]
    public void RunSummary_CarriesTheLimits_InTheWrittenFile()
    {
        var limits = new[]
        {
            new AnalysisLimit("PrRisk.BlastRadius", "cap", "Stopped at 20000 files.", 20000),
            new AnalysisLimit("PrRisk.HotspotChurn", "truncated", "The checkout is shallow.")
        };
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true, limits: limits);
        var dir = Path.Combine(_root, "summary");

        RunSummaryWriter.Write(dir, summary);

        Assert.Equal("1.12", summary.SchemaVersion);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "run-summary.json")));
        var written = doc.RootElement.GetProperty("Limits");
        Assert.Equal(2, written.GetArrayLength());
        Assert.Equal("PrRisk.BlastRadius", written[0].GetProperty("Area").GetString());
        Assert.Equal("cap", written[0].GetProperty("Kind").GetString());
        Assert.Equal("Stopped at 20000 files.", written[0].GetProperty("Detail").GetString());
        Assert.Equal(20000, written[0].GetProperty("Count").GetInt32());
        Assert.Equal(JsonValueKind.Null, written[1].GetProperty("Count").ValueKind);
    }

    [Fact]
    public void RunSummary_WithoutLimits_WritesAnEmptyArray()
    {
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true);
        var dir = Path.Combine(_root, "summary-empty");

        RunSummaryWriter.Write(dir, summary);

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "run-summary.json")));
        var written = doc.RootElement.GetProperty("Limits");
        Assert.Equal(JsonValueKind.Array, written.ValueKind);
        Assert.Equal(0, written.GetArrayLength());
    }
}
