using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// Characterisation tests of <see cref="SarifIngest.Collect"/>. Each test pins the whole result for one good or bad SARIF input: every finding
/// with all its fields and in its order, every note in its order, and every analysis-limit entry. They hold the behaviour still while the method
/// is split into helpers, so a change to a check, a text, a cap or an order fails one of them.
/// </summary>
public sealed class SarifIngestCollectSnapshotTests : IDisposable
{
    private readonly IngestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private static string Sarif(string results, string? rules = null, string driver = "t") =>
        "{\"version\":\"2.1.0\",\"runs\":[{\"tool\":{\"driver\":{\"name\":\"" + driver + "\"" + (rules == null ? "" : ",\"rules\":" + rules) + "}},\"results\":[" + results + "]}]}";

    private static string Result(string rule, string? level, string? uri, int? line, string message = "m", string? extra = null) =>
        "{\"ruleId\":\"" + rule + "\"" + (level == null ? "" : ",\"level\":\"" + level + "\"")
        + ",\"message\":{\"text\":\"" + message + "\"}"
        + (uri == null ? "" : ",\"locations\":[{\"physicalLocation\":{\"artifactLocation\":{\"uri\":\"" + uri + "\"}"
            + (line == null ? "" : ",\"region\":{\"startLine\":" + line + "}") + "}}]")
        + (extra == null ? "" : "," + extra) + "}";

    private static string Many(int count, string prefix, string level, string file = "f") =>
        string.Join(",", Enumerable.Range(0, count).Select(i => Result(prefix + i, level, file + i + ".cs", 1)));

    private string Collect(string policy, string[] changed, string? diff = null, string? dir = "")
    {
        var config = IngestPolicy.Load(_ws.WritePolicy(policy));
        var limits = new AnalysisLimits();
        var result = SarifIngest.Collect(config, dir == "" ? _ws.Ingest : dir, _ws.Repo, changed, diff, limits);
        return Snapshot(result, limits.Snapshot());
    }

    private static string Snapshot(SarifIngestResult result, IReadOnlyList<AnalysisLimit> limits)
    {
        var sb = new StringBuilder();
        foreach (var f in result.Findings)
        {
            sb.Append("finding ").Append(f.Id).Append(" | ").Append(f.Rule).Append(" | ").Append(f.Severity).Append(" | ").Append(f.File)
                .Append(" | ").Append(f.Line?.ToString() ?? "-").Append(" | ").Append(f.Category)
                .Append(" | adv=").Append(f.Advisory ? 1 : 0).Append(" noInline=").Append(f.NoInlineSuppression ? 1 : 0)
                .Append(" secret=").Append(f.IsSecret ? 1 : 0).Append(" gates=").Append(f.AlwaysGates ? 1 : 0)
                .Append(" | ").Append(f.Message).Append(" | ").Append(f.Suggestion ?? "-").Append('\n');
        }
        foreach (var note in result.Notes)
            sb.Append("note ").Append(note).Append('\n');
        foreach (var limit in limits)
            sb.Append("limit ").Append(limit.Area).Append(" | ").Append(limit.Kind).Append(" | ").Append(limit.Count?.ToString() ?? "-").Append(" | ").Append(limit.Detail).Append('\n');
        return sb.ToString();
    }

    private static void Pin(string expected, string actual) => Assert.Equal(expected.ReplaceLineEndings("\n"), actual);

    private static string Gating(string path, string extra = "") =>
        "ingest:\n  - name: scan\n    path: " + path + "\n    advisory: false\n    scope: all\n    severityMap:\n      error: Blocker\n" + extra;

    private static string Advisory(string path, string extra = "") =>
        "ingest:\n  - name: scan\n    path: " + path + "\n    scope: all\n" + extra;

    private const string Incomplete = "Fix the scanner job or the ingest settings so every result is read.";

    [Fact]
    public void NoSources_ReturnsTheConfigWarningsOnly()
    {
        Pin("", Collect("ingest: []\n", []));
        Pin("""
            note ingest[0]: name '1bad' is not valid (start with a letter, then letters, digits, '_' or '-', at most 32 characters); source skipped

            """, Collect("ingest:\n  - name: 1bad\n    path: a.sarif\n", []));
    }

    [Fact]
    public void AnUnsetOrBlankIngestDirectory_IsOneNote_AndAnIncompleteFindingPerGatingSource()
    {
        var policy = "ingest:\n  - name: 1bad\n    path: x\n  - name: adv\n    path: a.sarif\n  - name: gate\n    path: a.sarif\n    advisory: false\n";
        const string expected = """
            finding SarifIngest-gate.ingest-incomplete | gate.ingest-incomplete | Major |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'gate' were not fully read, so the gate cannot rely on them: EIP_INGEST_DIR is not set, so no scanner results were read | Fix the scanner job or the ingest settings so every result is read.
            note ingest[0]: name '1bad' is not valid (start with a letter, then letters, digits, '_' or '-', at most 32 characters); source skipped
            note Ingest: EIP_INGEST_DIR is not set; no scanner results were read

            """;
        Pin(expected, Collect(policy, ["src/a.cs"], dir: null));
        Assert.Equal(expected.ReplaceLineEndings("\n"), Collect(policy, ["src/a.cs"], dir: "   "));
    }

    [Fact]
    public void ARefusedIngestDirectory_GivesItsReason()
    {
        var inside = Path.Combine(_ws.Repo, "scan");
        Directory.CreateDirectory(inside);
        var actual = Collect(Gating("a.sarif"), [], dir: inside)
            + Collect(Gating("a.sarif"), [], dir: _ws.Root)
            + Collect(Gating("a.sarif"), [], dir: Path.Combine(_ws.Root, "missing"));
        Pin($"""
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: EIP_INGEST_DIR is inside the checkout and is refused; scanner results must come from outside the pull request, so no scanner results were read | {Incomplete}
            note Ingest: EIP_INGEST_DIR is inside the checkout and is refused; scanner results must come from outside the pull request; no scanner results were read
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: EIP_INGEST_DIR contains the checkout and is refused; scanner results must come from outside the pull request, so no scanner results were read | {Incomplete}
            note Ingest: EIP_INGEST_DIR contains the checkout and is refused; scanner results must come from outside the pull request; no scanner results were read
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: EIP_INGEST_DIR does not exist or is not a directory, so no scanner results were read | {Incomplete}
            note Ingest: EIP_INGEST_DIR does not exist or is not a directory; no scanner results were read

            """, actual);
    }

    [Fact]
    public void AnIngestDirectoryWithSpacesAroundIt_IsTrimmed()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "error", "src/a.cs", 2)));
        Pin("""
            finding SarifIngest-scan.R1 | scan.R1 | Major | src/a.cs | 2 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, Collect(Advisory("a.sarif"), [], dir: "  " + _ws.Ingest + "  "));
    }

    [Fact]
    public void AMissingFile_IsANoteForAnAdvisorySource_AndAnIncompleteFindingForAGatingOne()
    {
        var policy = "ingest:\n  - name: adv\n    path: none*.sarif\n  - name: gate\n    path: missing.sarif\n    advisory: false\n    severityMap:\n      note: Blocker\n";
        Pin("""
            finding SarifIngest-gate.ingest-incomplete | gate.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'gate' were not fully read, so the gate cannot rely on them: no file in the ingest directory matches 'missing.sarif'; its scanner results were not read | Fix the scanner job or the ingest settings so every result is read.
            note Ingest source 'adv': no file in the ingest directory matches 'none*.sarif'; its scanner results were not read

            """, Collect(policy, ["src/a.cs"]));
    }

    [Fact]
    public void AFileTooLarge_IsASkipLimit_AndIsNotRead()
    {
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "big.sarif"), new byte[IngestLimits.MaxFileBytes + 1]);
        Pin($"""
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 'big.sarif' was not read (it is larger than 10 MB) | {Incomplete}
            limit SarifIngest | skip | - | Source 'scan': 'big.sarif' is larger than 10 MB and was not read.

            """, Collect(Gating("big.sarif"), []));
        Pin("""
            note Ingest source 'scan': 'big.sarif' was not read (it is larger than 10 MB)
            limit SarifIngest | skip | - | Source 'scan': 'big.sarif' is larger than 10 MB and was not read.

            """, Collect(Advisory("big.sarif"), []));
    }

    [Fact]
    public void AFileOfExactlyTheSizeLimit_IsRead()
    {
        var sarif = Sarif(Result("R1", "error", "src/a.cs", 2));
        var bytes = new byte[IngestLimits.MaxFileBytes];
        Array.Fill(bytes, (byte)' ');
        Encoding.UTF8.GetBytes(sarif).CopyTo(bytes, 0);
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "edge.sarif"), bytes);
        Pin("""
            finding SarifIngest-scan.R1 | scan.R1 | Blocker | src/a.cs | 2 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -

            """, Collect(Gating("edge.sarif"), []));
    }

    [SymlinkFact]
    public void ASymbolicLink_IsNotRead()
    {
        var target = Path.Combine(_ws.Root, "real.sarif");
        File.WriteAllText(target, Sarif(Result("R1", "error", "src/a.cs", 1)));
        File.CreateSymbolicLink(Path.Combine(_ws.Ingest, "link.sarif"), target);
        Pin($"""
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 'link.sarif' was not read (it is a symbolic link or under one) | {Incomplete}

            """, Collect(Gating("link.sarif"), []));
    }

    [FifoFact]
    public async Task ANamedPipe_IsNotARegularFile()
    {
        Fifo.Create(Path.Combine(_ws.Ingest, "pipe.sarif"));
        var actual = await Fifo.RunQuickly(() => Collect(Gating("pipe.sarif"), []));
        Pin($"""
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 'pipe.sarif' was not read (it is not a regular file) | {Incomplete}

            """, actual);
    }

    [FifoFact]
    public async Task AFileThatCannotBeReadAfterTheCheck_IsNotRead()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "error", "src/a.cs", 1)));
        SafeFileReader.BeforeOpenForTests.Value = Fifo.SwapBeforeOpen("a.sarif");
        try
        {
            var actual = await Fifo.RunQuickly(() => Collect(Gating("a.sarif"), []));
            Pin($"""
                finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 'a.sarif' was not read (it cannot be read or is larger than 10 MB) | {Incomplete}

                """, actual);
        }
        finally
        {
            SafeFileReader.BeforeOpenForTests.Value = null;
        }
    }

    [Fact]
    public void MalformedJson_NotSarif_AndTooDeep_AreNotRead()
    {
        _ws.WriteIngest("a1.sarif", "{ this is not json");
        _ws.WriteIngest("a2.sarif", "{\"version\":\"2.1.0\"}");
        _ws.WriteIngest("a3.sarif", "{\"runs\":{}}");
        _ws.WriteIngest("a4.sarif", "[1]");
        _ws.WriteIngest("a5.sarif", "{\"runs\":" + new string('[', 70) + new string(']', 70) + "}");
        Pin("""
            note Ingest source 'scan': 'a1.sarif' is not valid JSON or is nested too deeply; it was not read
            note Ingest source 'scan': 'a2.sarif' is not SARIF (no runs array); it was not read
            note Ingest source 'scan': 'a3.sarif' is not SARIF (no runs array); it was not read
            note Ingest source 'scan': 'a4.sarif' is not SARIF (no runs array); it was not read
            note Ingest source 'scan': 'a5.sarif' is not valid JSON or is nested too deeply; it was not read

            """, Collect(Advisory("a*.sarif"), []));
    }

    [Fact]
    public void JsonWithAByteOrderMark_CommentsAndTrailingCommas_IsRead()
    {
        var text = "/* scanner */ {\"runs\":[{\"results\":[" + Result("R1", "warning", "src/a.cs", 4) + ",],},],}";
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "a.sarif"), [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)]);
        Pin("""
            finding SarifIngest-scan.R1 | scan.R1 | Minor | src/a.cs | 4 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, Collect(Advisory("a.sarif"), []));
    }

    [Fact]
    public void RunsWithNoResults_GiveNothing_AndAGatingSourceIsComplete()
    {
        _ws.WriteIngest("a1.sarif", "{\"runs\":[]}");
        _ws.WriteIngest("a2.sarif", "{\"runs\":[{\"tool\":{\"driver\":{\"name\":\"t\"}}}]}");
        _ws.WriteIngest("a3.sarif", "{\"runs\":[{\"results\":{}}]}");
        _ws.WriteIngest("a4.sarif", "{\"runs\":[1,\"x\",null,{\"results\":[1,\"y\"]}]}");
        _ws.WriteIngest("a5.sarif", Sarif(""));
        _ws.WriteIngest("a6.sarif", Sarif(Result("P", "error", "src/a.cs", 1, extra: "\"kind\":\"pass\"") + ","
            + Result("S", "error", "src/a.cs", 1, extra: "\"suppressions\":[{\"kind\":\"external\"}]")));
        Pin("", Collect(Gating("a*.sarif"), []));
    }

    [Fact]
    public void ScopeChanged_KeepsOnlyChangedFiles_ScopeAllKeepsEveryLocation()
    {
        var results = string.Join(",", Result("A", "error", "src/a.cs", 3), Result("B", "error", "src/b.cs", 3),
            Result("C", "error", "src\\\\c.cs", 3), Result("N", "error", null, null), Result("L", "error", "SRC/A.cs", null));
        _ws.WriteIngest("a.sarif", Sarif(results));
        string[] changed = ["src/a.cs", "src\\c.cs"];
        var actual = Collect("ingest:\n  - name: scan\n    path: a.sarif\n", changed)
            + "--\n" + Collect("ingest:\n  - name: scan\n    path: a.sarif\n    scope: changed\n", changed)
            + "--\n" + Collect("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", changed);
        Pin("""
            finding SarifIngest-scan.L | scan.L | Major | SRC/A.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.A | scan.A | Major | src/a.cs | 3 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.C | scan.C | Major | src/c.cs | 3 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            --
            finding SarifIngest-scan.L | scan.L | Major | SRC/A.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.A | scan.A | Major | src/a.cs | 3 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.C | scan.C | Major | src/c.cs | 3 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            --
            finding SarifIngest-scan.N | scan.N | Major |  | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.L | scan.L | Major | SRC/A.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.A | scan.A | Major | src/a.cs | 3 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.B | scan.B | Major | src/b.cs | 3 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.C | scan.C | Major | src/c.cs | 3 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, actual);
    }

    [Fact]
    public void ScopeLines_KeepsAddedLines_ResultsWithNoLine_AndEveryResultWithoutADiff()
    {
        var results = string.Join(",", Result("ADDED", "error", "src/a.cs", 41), Result("OLD", "error", "src/a.cs", 40),
            Result("NOLINE", "error", "src/a.cs", null), Result("OTHER", "error", "src/b.cs", 41));
        _ws.WriteIngest("a.sarif", Sarif(results));
        var diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -40,1 +40,2 @@\n context\n+added\n";
        var policy = "ingest:\n  - name: scan\n    path: a.sarif\n    scope: lines\n";
        var actual = Collect(policy, ["src/a.cs"], diff) + "--\n" + Collect(policy, ["src/a.cs"]);
        Pin("""
            finding SarifIngest-scan.NOLINE | scan.NOLINE | Major | src/a.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ADDED | scan.ADDED | Major | src/a.cs | 41 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            --
            finding SarifIngest-scan.NOLINE | scan.NOLINE | Major | src/a.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.OLD | scan.OLD | Major | src/a.cs | 40 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ADDED | scan.ADDED | Major | src/a.cs | 41 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, actual);
    }

    [Fact]
    public void LocationsOutsideTheRepository_AreCountedAsASkipLimit_AndMakeTheReadIncomplete()
    {
        var results = string.Join(",", Result("R1", "error", "../x.cs", 1), Result("R2", "error", "%2e%2e/y.cs", 1),
            Result("R3", "error", "https://example.test/a.cs", 1), Result("R4", "note", "src/ok.cs", 4));
        _ws.WriteIngest("a.sarif", Sarif(results));
        var actual = Collect(Gating("a.sarif"), []) + "--\n" + Collect(Advisory("a.sarif"), []);
        Pin($"""
            finding SarifIngest-scan.R4 | scan.R4 | Info | src/ok.cs | 4 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 3 result(s) were skipped because their location is not a path inside the repository | {Incomplete}
            limit SarifIngest | skip | 3 | Source 'scan': 3 result(s) were skipped because their location is not a path inside the repository.
            --
            finding SarifIngest-scan.R4 | scan.R4 | Info | src/ok.cs | 4 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            note Ingest source 'scan': 3 result(s) were skipped because their location is not a path inside the repository
            limit SarifIngest | skip | 3 | Source 'scan': 3 result(s) were skipped because their location is not a path inside the repository.

            """, actual);
    }

    [Fact]
    public void LocationForms_AreNormalised_OnlyTheFirstLocationCounts_AndALineNeedsAFile()
    {
        var absolute = _ws.Repo.Replace('\\', '/');
        var prefix = absolute.StartsWith('/') ? "file://" : "file:///";
        var results = string.Join(",",
            Result("A", "error", "./src\\\\a.cs", 2),
            Result("B", "error", prefix + absolute + "/src/b%20c.cs", 3),
            Result("C", "error", null, null, extra: "\"locations\":[{\"physicalLocation\":{\"artifactLocation\":{\"uri\":\"src/x.cs\",\"uriBaseId\":\"SRCROOT\"}}}]"),
            Result("D", "error", "", 5),
            Result("E", "error", null, null),
            Result("F", "error", absolute, 6),
            Result("G", "error", "src/bad%FF.js", 7),
            Result("H", "error", "src\\\\..\\\\..\\\\x.cs", 8),
            Result("I", "error", "src/%252e%252e/y.cs", 0),
            "{\"ruleId\":\"J\",\"level\":\"error\",\"message\":{\"text\":\"m\"},\"locations\":[{\"physicalLocation\":{\"artifactLocation\":{\"uri\":\"first.cs\"},\"region\":{\"startLine\":9}}},"
                + "{\"physicalLocation\":{\"artifactLocation\":{\"uri\":\"../second.cs\"},\"region\":{\"startLine\":10}}}]}");
        _ws.WriteIngest("a.sarif", Sarif(results));
        Pin($"""
            finding SarifIngest-scan.D | scan.D | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.E | scan.E | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.F | scan.F | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.J | scan.J | Blocker | first.cs | 9 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.I | scan.I | Blocker | src/%2e%2e/y.cs | - | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.A | scan.A | Blocker | src/a.cs | 2 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.B | scan.B | Blocker | src/b c.cs | 3 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.G | scan.G | Blocker | src/bad%FF.js | 7 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.C | scan.C | Blocker | src/x.cs | - | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 1 result(s) were skipped because their location is not a path inside the repository | {Incomplete}
            limit SarifIngest | skip | 1 | Source 'scan': 1 result(s) were skipped because their location is not a path inside the repository.

            """, Collect(Gating("a.sarif"), []));
    }

    [Fact]
    public void EachLevel_MapsThroughTheSeverityMap_AndAnUnknownLevelReadsAsWarning()
    {
        var results = string.Join(",", Result("E", "error", "e.cs", 1), Result("W", "warning", "w.cs", 1), Result("N", "note", "n.cs", 1),
            Result("Z", "none", "z.cs", 1), Result("U", "ERROR", "u.cs", 1), Result("X", "fatal", "x.cs", 1), Result("D", null, "d.cs", 1),
            Result("R", null, "r.cs", 1));
        var rules = "[{\"id\":\"R\",\"defaultConfiguration\":{\"level\":\"note\"}}]";
        _ws.WriteIngest("a.sarif", Sarif(results, rules));
        var custom = Advisory("a.sarif", "    severityMap:\n      error: Info\n      warning: Blocker\n      note: Major\n      none: Minor\n");
        var actual = Collect(custom, []) + "--\n" + Collect(Advisory("a.sarif"), []);
        Pin("""
            finding SarifIngest-scan.D | scan.D | Blocker | d.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.W | scan.W | Blocker | w.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.X | scan.X | Blocker | x.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.N | scan.N | Major | n.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R | scan.R | Major | r.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.Z | scan.Z | Minor | z.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.E | scan.E | Info | e.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.U | scan.U | Info | u.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            --
            finding SarifIngest-scan.E | scan.E | Major | e.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.U | scan.U | Major | u.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.D | scan.D | Minor | d.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.W | scan.W | Minor | w.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.X | scan.X | Minor | x.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.N | scan.N | Info | n.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R | scan.R | Info | r.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.Z | scan.Z | Info | z.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, actual);
    }

    [Fact]
    public void SecretMarks_ComeFromTheSource_TheDriver_TheRuleTags_AndTheResultTags()
    {
        var tag = "\"properties\":{\"tags\":[\"security\",\"Secret-Leak\"]}";
        var rules = "[{\"id\":\"RULE\",\"properties\":{\"tags\":[\"secret\"]}},{\"id\":\"IDX\",\"properties\":{\"tags\":[\"secrets\"]}}]";
        var results = string.Join(",", Result("PLAIN", "error", "a.cs", 1), Result("RULE", "error", "b.cs", 1), Result("TAG", "error", "c.cs", 1, extra: tag),
            Result("", "error", "d.cs", 1, extra: "\"ruleIndex\":1"), Result("NUM", "error", "e.cs", 1, extra: "\"properties\":{\"tags\":[7,\"other\"]}"));
        _ws.WriteIngest("plain.sarif", Sarif(results, rules));
        _ws.WriteIngest("driver.sarif", Sarif(Result("X", "error", "f.cs", 1), driver: "Gitleaks"));
        _ws.WriteIngest("named.sarif", Sarif(Result("Y", "error", "g.cs", 1)));
        var policy = "ingest:\n  - name: scan\n    path: plain.sarif\n    scope: all\n  - name: drv\n    path: driver.sarif\n    scope: all\n"
            + "  - name: trufflehog\n    path: named.sarif\n    scope: all\n  - name: flagged\n    path: named.sarif\n    scope: all\n    secrets: true\n";
        Pin("""
            finding SarifIngest-scan.PLAIN | scan.PLAIN | Major | a.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.RULE | scan.RULE | Major | b.cs | 1 | Ingest | adv=1 noInline=0 secret=1 gates=0 | m | -
            finding SarifIngest-scan.TAG | scan.TAG | Major | c.cs | 1 | Ingest | adv=1 noInline=0 secret=1 gates=0 | m | -
            finding SarifIngest-scan.IDX | scan.IDX | Major | d.cs | 1 | Ingest | adv=1 noInline=0 secret=1 gates=0 | m | -
            finding SarifIngest-scan.NUM | scan.NUM | Major | e.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-drv.X | drv.X | Major | f.cs | 1 | Ingest | adv=1 noInline=0 secret=1 gates=0 | m | -
            finding SarifIngest-trufflehog.Y | trufflehog.Y | Major | g.cs | 1 | Ingest | adv=1 noInline=0 secret=1 gates=0 | m | -
            finding SarifIngest-flagged.Y | flagged.Y | Major | g.cs | 1 | Ingest | adv=1 noInline=0 secret=1 gates=0 | m | -

            """, Collect(policy, []));
    }

    [Fact]
    public void Duplicates_AreMergedAtTheMostSevere_AndTheOrderIsSeverityFileLineRule()
    {
        var secret = "\"properties\":{\"tags\":[\"secret\"]}";
        var results = string.Join(",",
            Result("R2", "warning", "b.cs", 10), Result("R1", "warning", "b.cs", 10), Result("R1", "warning", "b.cs", 2),
            Result("R1", "warning", "B.cs", 10), Result("R1", "warning", "a.cs", null), Result("R1", "warning", "a.cs", 1),
            Result("R1", "note", "b.cs", 2), Result("R1", "error", "b.cs", 2), Result("R1", "warning", "b.cs", 2),
            Result("R1", "warning", "b.cs", 2, extra: secret), Result("R1", "warning", "b.cs", 2, "other"),
            Result("R3", "note", "c.cs", 1), Result("R3", "note", "c.cs", 1));
        _ws.WriteIngest("a.sarif", Sarif(results));
        Pin("""
            finding SarifIngest-scan.R1 | scan.R1 | Major | b.cs | 2 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R1 | scan.R1 | Minor | B.cs | 10 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R1 | scan.R1 | Minor | a.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R1 | scan.R1 | Minor | a.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R1 | scan.R1 | Minor | b.cs | 2 | Ingest | adv=1 noInline=0 secret=1 gates=0 | m | -
            finding SarifIngest-scan.R1 | scan.R1 | Minor | b.cs | 2 | Ingest | adv=1 noInline=0 secret=0 gates=0 | other | -
            finding SarifIngest-scan.R1 | scan.R1 | Minor | b.cs | 10 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R2 | scan.R2 | Minor | b.cs | 10 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R3 | scan.R3 | Info | c.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, Collect(Advisory("a.sarif"), []));
    }

    // SARIF lines start at 1, so a startLine of 0 is not read as a line: that result has no line, like a result with no region, and the two are one
    // result. A result with no line is kept apart from one on line 1, the first line there is.
    [Fact]
    public void AResultOnLineZero_HasNoLine_AndIsKeptApartFromLineOne()
    {
        _ws.WriteIngest("a.sarif", Sarif(string.Join(",", Result("R1", "warning", "a.cs", null), Result("R1", "error", "a.cs", 0), Result("R1", "warning", "a.cs", 1))));
        Pin("""
            finding SarifIngest-scan.R1 | scan.R1 | Major | a.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R1 | scan.R1 | Minor | a.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, Collect(Advisory("a.sarif"), []));
    }

    [Fact]
    public void MaxFindings_AtTheCap_ReportsAll_AndOneOver_KeepsTheMostSevere()
    {
        _ws.WriteIngest("a.sarif", Sarif(string.Join(",", Result("A", "note", "a.cs", 1), Result("B", "error", "b.cs", 1), Result("C", "warning", "c.cs", 1))));
        var actual = Collect(Gating("a.sarif", "    maxFindings: 3\n"), []) + "--\n" + Collect(Gating("a.sarif", "    maxFindings: 2\n"), [])
            + "--\n" + Collect(Advisory("a.sarif", "    maxFindings: 1\n"), []);
        Pin($"""
            finding SarifIngest-scan.B | scan.B | Blocker | b.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.C | scan.C | Minor | c.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.A | scan.A | Info | a.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            --
            finding SarifIngest-scan.B | scan.B | Blocker | b.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.C | scan.C | Minor | c.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 3 results are in scope; only the most severe 2 are reported (maxFindings) | {Incomplete}
            limit SarifIngest | cap | 1 | Source 'scan': 3 results are in scope; only the most severe 2 are reported (maxFindings), and 1 are not.
            --
            finding SarifIngest-scan.B | scan.B | Major | b.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            note Ingest source 'scan': 3 results are in scope; only the most severe 1 are reported (maxFindings)
            limit SarifIngest | cap | 2 | Source 'scan': 3 results are in scope; only the most severe 1 are reported (maxFindings), and 2 are not.

            """, actual);
    }

    [Fact]
    public void ResultsPerFile_AtTheCap_AreAllRead()
    {
        _ws.WriteIngest("a.sarif", Sarif(Many(IngestLimits.MaxResultsPerFile, "R", "note")));
        Pin("""
            finding SarifIngest-scan.R0 | scan.R0 | Info | f0.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R1 | scan.R1 | Info | f1.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 20000 results are in scope; only the most severe 2 are reported (maxFindings) | Fix the scanner job or the ingest settings so every result is read.
            limit SarifIngest | cap | 19998 | Source 'scan': 20000 results are in scope; only the most severe 2 are reported (maxFindings), and 19998 are not.

            """, Collect(Gating("a.sarif", "    maxFindings: 2\n"), []));
    }

    [Fact]
    public void ResultsPerFile_OneOverTheCap_KeepTheMostSevere_AndAreATruncatedLimit()
    {
        var results = Many(IngestLimits.MaxResultsPerFile, "R", "note") + "," + Result("LAST", "error", "z.cs", 1);
        _ws.WriteIngest("a.sarif", Sarif(results));
        Pin("""
            finding SarifIngest-scan.LAST | scan.LAST | Blocker | z.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.R0 | scan.R0 | Info | f0.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 'a.sarif' holds more than 20000 results; the most severe 20000 were kept and the rest were not read; 20000 results are in scope; only the most severe 2 are reported (maxFindings) | Fix the scanner job or the ingest settings so every result is read.
            limit SarifIngest | cap | 19998 | Source 'scan': 20000 results are in scope; only the most severe 2 are reported (maxFindings), and 19998 are not.
            limit SarifIngest | truncated | - | Source 'scan': 'a.sarif' holds more than 20000 results; the most severe 20000 were kept and the rest were not read.

            """, Collect(Gating("a.sarif", "    maxFindings: 2\n"), []));
    }

    [Fact]
    public void CandidatesPerSource_AtTheCap_AreAllKept()
    {
        _ws.WriteIngest("a1.sarif", Sarif(Many(IngestLimits.MaxCandidatesPerSource - 1, "A", "note", "a")));
        _ws.WriteIngest("a2.sarif", Sarif(Result("B", "error", "b.cs", 1) + "," + Result("OUT", "error", "../out.cs", 1)));
        Pin("""
            finding SarifIngest-scan.B | scan.B | Blocker | b.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.A0 | scan.A0 | Info | a0.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 1 result(s) were skipped because their location is not a path inside the repository; 20000 results are in scope; only the most severe 2 are reported (maxFindings) | Fix the scanner job or the ingest settings so every result is read.
            limit SarifIngest | cap | 19998 | Source 'scan': 20000 results are in scope; only the most severe 2 are reported (maxFindings), and 19998 are not.
            limit SarifIngest | skip | 1 | Source 'scan': 1 result(s) were skipped because their location is not a path inside the repository.

            """, Collect(Gating("a*.sarif", "    maxFindings: 2\n"), []));
    }

    [Fact]
    public void CandidatesPerSource_OneOverTheCap_KeepTheMostSevere_AndAreACapLimit()
    {
        _ws.WriteIngest("a1.sarif", Sarif(Many(IngestLimits.MaxCandidatesPerSource - 1, "A", "note", "a") + "," + Result("OUT", "error", "../out.cs", 1)));
        _ws.WriteIngest("a2.sarif", Sarif(Result("B", "warning", "b.cs", 1) + "," + Result("C", "error", "c.cs", 1)));
        Pin("""
            finding SarifIngest-scan.C | scan.C | Blocker | c.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.B | scan.B | Minor | b.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 1 result(s) were skipped because their location is not a path inside the repository; more than 20000 results are in scope; the most severe 20000 were kept and the rest were not read; 20000 results are in scope; only the most severe 2 are reported (maxFindings) | Fix the scanner job or the ingest settings so every result is read.
            limit SarifIngest | cap | 19998 | Source 'scan': 20000 results are in scope; only the most severe 2 are reported (maxFindings), and 19998 are not.
            limit SarifIngest | cap | - | Source 'scan': more than 20000 results are in scope; the most severe 20000 were kept and the rest were not read.
            limit SarifIngest | skip | 1 | Source 'scan': 1 result(s) were skipped because their location is not a path inside the repository.

            """, Collect(Gating("a*.sarif", "    maxFindings: 2\n"), []));
    }

    [Fact]
    public void CandidatesPerSource_TwiceTheCapAndMore_AreCutAsTheyAreRead_AndTheMostSevereIsKept()
    {
        _ws.WriteIngest("a1.sarif", Sarif(Many(IngestLimits.MaxResultsPerFile, "A", "note", "a")));
        _ws.WriteIngest("a2.sarif", Sarif(Many(IngestLimits.MaxResultsPerFile, "B", "note", "b")));
        _ws.WriteIngest("a3.sarif", Sarif(Result("C", "error", "c.cs", 1)));
        Pin("""
            finding SarifIngest-scan.C | scan.C | Major | c.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-scan.A0 | scan.A0 | Info | a0.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            note Ingest source 'scan': more than 20000 results are in scope; the most severe 20000 were kept and the rest were not read
            note Ingest source 'scan': 20000 results are in scope; only the most severe 2 are reported (maxFindings)
            limit SarifIngest | cap | 19998 | Source 'scan': 20000 results are in scope; only the most severe 2 are reported (maxFindings), and 19998 are not.
            limit SarifIngest | cap | - | Source 'scan': more than 20000 results are in scope; the most severe 20000 were kept and the rest were not read.

            """, Collect(Advisory("a*.sarif", "    maxFindings: 2\n"), []));
    }

    [Fact]
    public void FilesPerRun_AtTheCap_AreAllRead_AndATooLargeFileDoesNotCount()
    {
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "a00.sarif"), new byte[IngestLimits.MaxFileBytes + 1]);
        for (var i = 1; i <= IngestLimits.MaxFiles; i++)
            _ws.WriteIngest($"a{i:D2}.sarif", Sarif(""));
        Pin("""
            finding SarifIngest-scan.ingest-incomplete | scan.ingest-incomplete | Blocker |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 'a00.sarif' was not read (it is larger than 10 MB) | Fix the scanner job or the ingest settings so every result is read.
            limit SarifIngest | skip | - | Source 'scan': 'a00.sarif' is larger than 10 MB and was not read.

            """, Collect(Gating("a*.sarif"), []));
    }

    [Fact]
    public void FilesPerRun_OneOverTheCap_AcrossSources_StopsTheRead_AndIsACapLimit()
    {
        for (var i = 0; i < 30; i++)
            _ws.WriteIngest($"a{i:D2}.sarif", Sarif(""));
        _ws.WriteIngest("b00.sarif", "{ not json");
        for (var i = 1; i <= 20; i++)
            _ws.WriteIngest($"b{i:D2}.sarif", Sarif(Result("B" + i, "error", "b.cs", i)));
        var policy = "ingest:\n  - name: first\n    path: a*.sarif\n    scope: all\n  - name: second\n    path: b*.sarif\n    scope: all\n    advisory: false\n    maxFindings: 1\n";
        Pin("""
            finding SarifIngest-second.B1 | second.B1 | Major | b.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-second.ingest-incomplete | second.ingest-incomplete | Major |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'second' were not fully read, so the gate cannot rely on them: 'b00.sarif' is not valid JSON or is nested too deeply; it was not read; more than 50 files were read in this run; 'b20.sarif' and later files were not read; 19 results are in scope; only the most severe 1 are reported (maxFindings) | Fix the scanner job or the ingest settings so every result is read.
            limit SarifIngest | cap | 18 | Source 'second': 19 results are in scope; only the most severe 1 are reported (maxFindings), and 18 are not.
            limit SarifIngest | cap | - | Source 'second': more than 50 scanner files in this run; the files after the first 50 were not read.

            """, Collect(policy, []));
    }

    [Fact]
    public void ATruncatedDirectoryListing_IsACapLimit_AndAProblemOfEverySource()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "error", "src/a.cs", 1)));
        for (var i = 0; i < IngestLimits.MaxEntriesListed + 1; i++)
            File.WriteAllText(Path.Combine(_ws.Ingest, $"x{i:D4}.txt"), "");
        var policy = "ingest:\n  - name: adv\n    path: a.sarif\n    scope: all\n  - name: gate\n    path: a.sarif\n    scope: all\n    advisory: false\n";
        Pin("""
            finding SarifIngest-adv.R1 | adv.R1 | Major | src/a.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-gate.R1 | gate.R1 | Major | src/a.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-gate.ingest-incomplete | gate.ingest-incomplete | Major |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'gate' were not fully read, so the gate cannot rely on them: the ingest directory listing is incomplete (more than 2000 entries or deeper than 5 levels), so a matching file may not have been read | Fix the scanner job or the ingest settings so every result is read.
            note Ingest: the ingest directory holds more than 2000 entries; 2000 were listed (folders included), chosen by the order the file system returned them in and then by name, so not necessarily the first 2000 by name
            note Ingest source 'adv': the ingest directory listing is incomplete (more than 2000 entries or deeper than 5 levels), so a matching file may not have been read
            limit SarifIngest | cap | - | The ingest directory listing is incomplete (more than 2000 entries or deeper than 5 levels), so a matching scanner file may not have been read.

            """, Collect(policy, []));
    }

    [Fact]
    public void ADirectoryDeeperThanTheLimit_TruncatesTheListing()
    {
        _ws.WriteIngest("a/b/c/d/e/f/deep.sarif", Sarif(Result("R1", "error", "src/a.cs", 1)));
        _ws.WriteIngest("a/top.sarif", Sarif(Result("R2", "error", "src/a.cs", 1)));
        Pin("""
            finding SarifIngest-scan.R2 | scan.R2 | Major | src/a.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            note Ingest source 'scan': the ingest directory listing is incomplete (more than 2000 entries or deeper than 5 levels), so a matching file may not have been read
            limit SarifIngest | cap | - | The ingest directory listing is incomplete (more than 2000 entries or deeper than 5 levels), so a matching scanner file may not have been read.

            """, Collect(Advisory("'**/*.sarif'"), []));
    }

    [Fact]
    public void TheIncompleteReadFinding_ListsThreeProblems_AndCountsTheRest()
    {
        _ws.WriteIngest("a1.sarif", "{ not json");
        _ws.WriteIngest("a2.sarif", "{\"runs\":3}");
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "a3.sarif"), new byte[IngestLimits.MaxFileBytes + 1]);
        _ws.WriteIngest("a4.sarif", Sarif(string.Join(",", Result("O", "error", "../o.cs", 1), Result("A", "note", "a.cs", 1), Result("B", "note", "b.cs", 1))));
        var policy = "ingest:\n  - name: gate\n    path: a*.sarif\n    advisory: false\n    scope: all\n    maxFindings: 1\n    severityMap:\n      error: Info\n      warning: Info\n      note: Info\n      none: Info\n";
        Pin("""
            finding SarifIngest-gate.A | gate.A | Info | a.cs | 1 | Ingest | adv=0 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-gate.ingest-incomplete | gate.ingest-incomplete | Major |  | - | Ingest | adv=0 noInline=1 secret=0 gates=1 | Scanner results for source 'gate' were not fully read, so the gate cannot rely on them: 'a1.sarif' is not valid JSON or is nested too deeply; it was not read; 'a2.sarif' is not SARIF (no runs array); it was not read; 'a3.sarif' was not read (it is larger than 10 MB); and 2 more | Fix the scanner job or the ingest settings so every result is read.
            limit SarifIngest | cap | 1 | Source 'gate': 2 results are in scope; only the most severe 1 are reported (maxFindings), and 1 are not.
            limit SarifIngest | skip | - | Source 'gate': 'a3.sarif' is larger than 10 MB and was not read.
            limit SarifIngest | skip | 1 | Source 'gate': 1 result(s) were skipped because their location is not a path inside the repository.

            """, Collect(policy, []));
    }

    [Fact]
    public void Sources_AreReadInPolicyOrder_EachWithItsOwnSettings()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "warning", "src/a.cs", 2) + "," + Result("R2", "error", "src/b.cs", 3)));
        var policy = "ingest:\n  - name: one\n    path: a.sarif\n    advisory: false\n    allowInlineSuppression: true\n"
            + "  - name: two\n    path: a.sarif\n    scope: all\n    allowInlineSuppression: false\n    severityMap:\n      warning: Blocker\n"
            + "  - name: three\n    path: missing.sarif\n";
        Pin("""
            finding SarifIngest-one.R1 | one.R1 | Minor | src/a.cs | 2 | Ingest | adv=0 noInline=0 secret=0 gates=0 | m | -
            finding SarifIngest-two.R1 | two.R1 | Blocker | src/a.cs | 2 | Ingest | adv=1 noInline=1 secret=0 gates=0 | m | -
            finding SarifIngest-two.R2 | two.R2 | Major | src/b.cs | 3 | Ingest | adv=1 noInline=1 secret=0 gates=0 | m | -
            note Ingest source 'three': no file in the ingest directory matches 'missing.sarif'; its scanner results were not read

            """, Collect(policy, ["src/a.cs"]));
    }

    [Fact]
    public void ALongOrHostileMessage_IsCleaned_AndAnEmptyOneFallsBackToTheRuleDescription()
    {
        var rules = "[{\"id\":\"D\",\"shortDescription\":{\"text\":\"rule text\"}}]";
        var results = string.Join(",", Result("L", "error", "a.cs", 1, new string('a', 600)), Result("H", "error", "b.cs", 1, "x\\u202ey"),
            Result("D", "error", "c.cs", 1, ""), Result("E", "error", "d.cs", 1, " "), Result("bad id!", "error", "e.cs", 0));
        _ws.WriteIngest("a.sarif", Sarif(results, rules));
        Pin("""
            finding SarifIngest-scan.L | scan.L | Major | a.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa... | -
            finding SarifIngest-scan.H | scan.H | Major | b.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | xy | -
            finding SarifIngest-scan.D | scan.D | Major | c.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | rule text | -
            finding SarifIngest-scan.E | scan.E | Major | d.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | E | -
            finding SarifIngest-scan.bad_id_ | scan.bad_id_ | Major | e.cs | - | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -

            """, Collect(Advisory("a.sarif"), []));
    }

    [Fact]
    public void WithoutALimitsCollector_TheFindingsAndNotesAreTheSame()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "error", "../x.cs", 1) + "," + Result("R2", "error", "a.cs", 1)));
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "big.sarif"), new byte[IngestLimits.MaxFileBytes + 1]);
        var config = IngestPolicy.Load(_ws.WritePolicy(Advisory("'*.sarif'", "    maxFindings: 1\n")));
        var withLimits = new AnalysisLimits();
        var expected = SarifIngest.Collect(config, _ws.Ingest, _ws.Repo, [], null, withLimits);
        var without = SarifIngest.Collect(config, _ws.Ingest, _ws.Repo, [], null);
        Assert.Equal(Snapshot(expected, []), Snapshot(without, []));
        Pin("""
            finding SarifIngest-scan.R2 | scan.R2 | Major | a.cs | 1 | Ingest | adv=1 noInline=0 secret=0 gates=0 | m | -
            note Ingest source 'scan': 'big.sarif' was not read (it is larger than 10 MB)
            note Ingest source 'scan': 1 result(s) were skipped because their location is not a path inside the repository
            limit SarifIngest | skip | - | Source 'scan': 'big.sarif' is larger than 10 MB and was not read.
            limit SarifIngest | skip | 1 | Source 'scan': 1 result(s) were skipped because their location is not a path inside the repository.

            """, Snapshot(without, withLimits.Snapshot()));
    }
}
