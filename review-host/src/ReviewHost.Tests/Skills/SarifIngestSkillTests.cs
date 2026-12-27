using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class SarifIngestSkillTests : IDisposable
{
    private readonly IngestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private IReadOnlyList<Finding> Run(string policyYaml, string[] changed, string? diff = null, Func<string?>? dir = null)
    {
        var context = new ReviewContext
        {
            RepoRoot = _ws.Repo,
            PolicyPath = _ws.WritePolicy(policyYaml),
            ChangedFiles = changed,
            UnifiedDiff = diff
        };
        return new SarifIngestSkill(dir ?? (() => _ws.Ingest)).Evaluate(context);
    }

    private IReadOnlyList<AnalysisLimit> RunForLimits(string policyYaml, string[] changed) => RunWithLimits(policyYaml, changed).Limits;

    private (IReadOnlyList<Finding> Findings, IReadOnlyList<AnalysisLimit> Limits) RunWithLimits(string policyYaml, string[] changed)
    {
        var context = new ReviewContext
        {
            RepoRoot = _ws.Repo,
            PolicyPath = _ws.WritePolicy(policyYaml),
            ChangedFiles = changed
        };
        var findings = new SarifIngestSkill(() => _ws.Ingest).Evaluate(context);
        return (findings, context.Limits.Snapshot());
    }

    private static List<Finding> Ingested(IReadOnlyList<Finding> findings) =>
        findings.Where(f => f.Rule != GateLogic.ConfigurationRule).ToList();

    private static List<string> Notes(IReadOnlyList<Finding> findings) =>
        findings.Where(f => f.Rule == GateLogic.ConfigurationRule).Select(f => f.Message).ToList();

    private static string Sarif(string results, string? rules = null) =>
        "{\"version\":\"2.1.0\",\"runs\":[{\"tool\":{\"driver\":{\"name\":\"t\"" + (rules == null ? "" : ",\"rules\":" + rules) + "}},\"results\":[" + results + "]}]}";

    private static string Result(string rule, string? level, string uri, int line, string message = "m") =>
        "{\"ruleId\":\"" + rule + "\"" + (level == null ? "" : ",\"level\":\"" + level + "\"")
        + ",\"message\":{\"text\":\"" + message + "\"},\"locations\":[{\"physicalLocation\":{\"artifactLocation\":{\"uri\":\""
        + uri + "\"},\"region\":{\"startLine\":" + line + "}}}]}";

    private const string DepsPolicy = """
        ingest:
          - name: deps
            path: dependency-scan.sarif
            severityMap:
              error: Blocker
              warning: Major
        """;

    [Fact]
    public void NoIngestSection_ReturnsNothing_EvenWhenADirectoryIsSet()
    {
        _ws.CopyFixture("dependency-scan.sarif");
        Assert.Empty(Run("gate:\n  advisoryOnly: true\n", ["src/web/package-lock.json"]));
    }

    [Fact]
    public void FixtureSarif_NormalisesIntoFindings()
    {
        _ws.CopyFixture("dependency-scan.sarif");
        var findings = Run(DepsPolicy, ["src/web/package-lock.json"]);

        Assert.Empty(Notes(findings));
        Assert.Equal(2, findings.Count);

        var first = findings[0];
        Assert.Equal("deps.DEP-0001", first.Rule);
        Assert.Equal("SarifIngest-deps.DEP-0001", first.Id);
        Assert.Equal(Severity.Blocker, first.Severity);
        Assert.Equal("src/web/package-lock.json", first.File);
        Assert.Equal(42, first.Line);
        Assert.Equal("Ingest", first.Category);
        Assert.Equal("acme-widgets 1.2.0 has a known vulnerability; upgrade to 1.2.4.", first.Message);

        // No ruleId and no level: the rule is found by ruleIndex and the level defaults to warning.
        var second = findings[1];
        Assert.Equal("deps.DEP-0002", second.Rule);
        Assert.Equal(Severity.Major, second.Severity);
        Assert.Equal(90, second.Line);
    }

    [Fact]
    public void ResultsMarkedSuppressedByTheScanner_AreNotIngested()
    {
        _ws.CopyFixture("dependency-scan.sarif");
        var findings = Run(DepsPolicy + "\n    scope: all\n", ["src/web/package-lock.json"]);
        Assert.DoesNotContain(findings, f => f.Rule == "deps.DEP-0004");
        Assert.Contains(findings, f => f.Rule == "deps.DEP-0003");
    }

    [Fact]
    public void FilesAndEncodedPaths_AreNormalisedAndEscapesAreCounted()
    {
        _ws.CopyFixture("iac-scan.sarif");
        var findings = Run("""
            ingest:
              - name: iac
                path: iac-scan.sarif
                scope: all
            """, ["infra/modules/storage account/main.tf"]);

        var ingested = Assert.Single(Ingested(findings));
        Assert.Equal("iac.IAC_STORAGE_001", ingested.Rule);
        Assert.Equal("infra/modules/storage account/main.tf", ingested.File);
        Assert.Equal(12, ingested.Line);
        Assert.Equal(Severity.Minor, ingested.Severity);
        var note = Assert.Single(Notes(findings));
        Assert.Contains("1 result(s) were skipped", note);
    }

    [Theory]
    [InlineData("error", "Blocker")]
    [InlineData("warning", "Major")]
    [InlineData("note", "Minor")]
    [InlineData("none", "Info")]
    public void SeverityMap_MapsEachLevel(string level, string expected)
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", level, "src/a.cs", 3)));
        var findings = Run("""
            ingest:
              - name: scan
                path: a.sarif
                scope: all
                severityMap:
                  error: Blocker
                  warning: Major
                  note: Minor
                  none: Info
            """, ["src/a.cs"]);
        var finding = Assert.Single(findings);
        Assert.Equal(Enum.Parse<Severity>(expected), finding.Severity);
    }

    [Fact]
    public void DefaultSeverityMap_AndRuleDefaultLevel()
    {
        var results = Result("E1", "error", "a.cs", 1) + "," + Result("W1", "warning", "b.cs", 1) + "," + Result("N1", "note", "c.cs", 1)
            + "," + Result("D1", null, "d.cs", 1);
        var rules = "[{\"id\":\"D1\",\"defaultConfiguration\":{\"level\":\"error\"}}]";
        _ws.WriteIngest("a.sarif", Sarif(results, rules));
        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", []);

        Assert.Equal(Severity.Major, findings.Single(f => f.Rule == "scan.E1").Severity);
        Assert.Equal(Severity.Minor, findings.Single(f => f.Rule == "scan.W1").Severity);
        Assert.Equal(Severity.Info, findings.Single(f => f.Rule == "scan.N1").Severity);
        Assert.Equal(Severity.Major, findings.Single(f => f.Rule == "scan.D1").Severity);
    }

    [Fact]
    public void Source_IsAdvisoryByDefault_AndNeverGates()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        var findings = Run("""
            ingest:
              - name: secrets
                path: secrets-scan.sarif
                severityMap:
                  error: Blocker
            """, ["src/web/config.ts"]);
        var finding = Assert.Single(findings);
        Assert.True(finding.Advisory);
        Assert.Equal(Severity.Blocker, finding.Severity);

        var gate = new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false };
        Assert.True(GateLogic.Passes(findings, gate));
        Assert.False(GateLogic.IsGating(finding));
    }

    [Fact]
    public void NonAdvisorySource_Gates_AndFindingsJsonSaysSo()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        _ws.CopyFixture("dependency-scan.sarif");
        var findings = Run("""
            ingest:
              - name: secrets
                path: secrets-scan.sarif
                advisory: false
                severityMap:
                  error: Blocker
              - name: deps
                path: dependency-scan.sarif
            """, ["src/web/config.ts", "src/web/package-lock.json"]);

        var gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false };
        Assert.False(GateLogic.Passes(findings, gate));
        Assert.True(GateLogic.Passes(findings.Where(f => f.Rule.StartsWith("deps.", StringComparison.Ordinal)).ToList(), gate));

        var outputDir = Path.Combine(_ws.Root, "out");
        ArtifactWriter.Write(outputDir, findings);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(outputDir, "findings.json")));
        var byRule = json.RootElement.GetProperty("findings").EnumerateArray()
            .ToDictionary(e => e.GetProperty("Rule").GetString()!, e => e.GetProperty("advisoryOnly").GetBoolean());
        Assert.False(byRule["secrets.generic-api-key"]);
        Assert.True(byRule["deps.DEP-0001"]);
    }

    [Fact]
    public void NonAdvisorySource_PolicySuppression_RemovesItFromTheGate()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        var findings = Run("""
            ingest:
              - name: secrets
                path: secrets-scan.sarif
                advisory: false
                allowInlineSuppression: false
                severityMap:
                  error: Blocker
            """, ["src/web/config.ts"]);
        var applied = SuppressionEngine.Apply(
            findings, _ws.Repo, ["src/web/config.ts"],
            [new PolicySuppression { Rule = "secrets.generic-api-key", FileGlob = "src/**", Reason = "Test fixture key" }]);
        var finding = Assert.Single(applied);
        Assert.True(finding.IsSuppressed);
        Assert.Equal("policy", finding.SuppressionSource);
        Assert.True(GateLogic.Passes(applied, new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false }));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void InlineMarker_SuppressesOnlyWhenTheSourceAllowsIt(bool allow, bool expectedSuppressed)
    {
        var lines = Enumerable.Range(1, 41).Select(_ => "line").Append("# eip-ignore:deps.DEP-0001");
        _ws.WriteRepo("src/web/package-lock.json", string.Join("\n", lines) + "\n");
        _ws.CopyFixture("dependency-scan.sarif");
        var findings = Run(DepsPolicy + "\n    allowInlineSuppression: " + (allow ? "true" : "false") + "\n", ["src/web/package-lock.json"]);

        var applied = SuppressionEngine.Apply(findings, _ws.Repo, ["src/web/package-lock.json"], new List<PolicySuppression>());
        var target = applied.Single(f => f.Rule == "deps.DEP-0001");
        Assert.Equal(expectedSuppressed, target.IsSuppressed);
        Assert.False(applied.Single(f => f.Rule == "deps.DEP-0002").IsSuppressed);
    }

    [Fact]
    public void ScopeChanged_DropsResultsInUnchangedFiles_ScopeAllKeepsThem()
    {
        _ws.CopyFixture("dependency-scan.sarif");
        var changedOnly = Run(DepsPolicy, ["src/web/package-lock.json"]);
        Assert.DoesNotContain(changedOnly, f => f.Rule == "deps.DEP-0003");

        var all = Run(DepsPolicy + "\n    scope: all\n", ["src/web/package-lock.json"]);
        Assert.Contains(all, f => f.Rule == "deps.DEP-0003");
        Assert.Equal("docs/unchanged.md", all.Single(f => f.Rule == "deps.DEP-0003").File);
    }

    [Fact]
    public void ScopeLines_KeepsOnlyResultsOnAddedLines()
    {
        _ws.CopyFixture("dependency-scan.sarif");
        var diff = string.Join("\n", new[]
        {
            "diff --git a/src/web/package-lock.json b/src/web/package-lock.json",
            "--- a/src/web/package-lock.json",
            "+++ b/src/web/package-lock.json",
            "@@ -40,2 +40,3 @@",
            " context one",
            " context two",
            "+added line"
        });
        var findings = Run(DepsPolicy + "\n    scope: lines\n", ["src/web/package-lock.json"], diff);
        var kept = Assert.Single(findings);
        Assert.Equal("deps.DEP-0001", kept.Rule);
        Assert.Equal(42, kept.Line);
    }

    [Fact]
    public void MaxFindings_KeepsTheMostSevere_AndSaysSo()
    {
        var results = string.Join(",", new[]
        {
            Result("A", "note", "a.cs", 1), Result("B", "error", "b.cs", 1), Result("C", "warning", "c.cs", 1), Result("D", "error", "d.cs", 1)
        });
        _ws.WriteIngest("a.sarif", Sarif(results));
        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n    maxFindings: 2\n", []);

        Assert.Equal(new[] { "scan.B", "scan.D" }, Ingested(findings).Select(f => f.Rule).ToArray());
        Assert.Contains("maxFindings", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void MaxFindings_IsRecordedAsALimit_WithTheNumberOfResultsLeftOut()
    {
        var results = string.Join(",", new[]
        {
            Result("A", "note", "a.cs", 1), Result("B", "error", "b.cs", 1), Result("C", "warning", "c.cs", 1), Result("D", "error", "d.cs", 1)
        });
        _ws.WriteIngest("a.sarif", Sarif(results));

        var limits = RunForLimits("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n    maxFindings: 2\n", []);

        var limit = Assert.Single(limits);
        Assert.Equal("SarifIngest", limit.Area);
        Assert.Equal("cap", limit.Kind);
        Assert.Equal(2, limit.Count);
        Assert.Contains("Source 'scan'", limit.Detail);
        Assert.Contains("only the most severe 2 are reported (maxFindings)", limit.Detail);
    }

    [Fact]
    public void AResultsFileUnderTheCaps_RecordsNoLimit()
    {
        _ws.CopyFixture("dependency-scan.sarif");

        Assert.Empty(RunForLimits(DepsPolicy, ["src/web/package-lock.json"]));
    }

    [Fact]
    public void ResultsWithALocationOutsideTheRepository_AreRecordedAsSkippedResults()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("A", "error", "../outside.cs", 1) + "," + Result("B", "error", "src/b.cs", 1)));

        var limits = RunForLimits("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", []);

        var limit = Assert.Single(limits);
        Assert.Equal("skip", limit.Kind);
        Assert.Equal(1, limit.Count);
        Assert.Contains("1 result(s) were skipped", limit.Detail);
    }

    [Fact]
    public void MessageText_IsCleanedAndCut()
    {
        var message = new string('a', 600) + "\\u202e evil";
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "error", "a.cs", 1, message)));
        var finding = Assert.Single(Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", []));
        Assert.True(finding.Message.Length <= IngestLimits.MaxMessageLength + 3);
        Assert.EndsWith("...", finding.Message);
        Assert.DoesNotContain('‮', finding.Message);
    }

    [Fact]
    public void PathEscapes_AreRefusedAndCounted()
    {
        var results = string.Join(",", new[]
        {
            Result("R1", "error", "../secret.cs", 1),
            Result("R2", "error", "%2e%2e/secret.cs", 1),
            Result("R3", "error", "/etc/passwd", 1),
            Result("R4", "error", "https://example.test/a.cs", 1),
            Result("R5", "error", "src/ok.cs", 4)
        });
        _ws.WriteIngest("a.sarif", Sarif(results));
        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", ["src/ok.cs"]);

        var kept = Assert.Single(Ingested(findings));
        Assert.Equal("scan.R5", kept.Rule);
        Assert.Contains("4 result(s) were skipped", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void IngestDirectoryInsideTheCheckout_IsRefused()
    {
        var inside = Path.Combine(_ws.Repo, "scan");
        Directory.CreateDirectory(inside);
        File.WriteAllText(Path.Combine(inside, "a.sarif"), Sarif(Result("R1", "error", "src/a.cs", 1)));
        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", ["src/a.cs"], dir: () => inside);

        Assert.Empty(Ingested(findings));
        Assert.Contains("inside the checkout", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void IngestDirectoryThatContainsTheCheckout_IsRefused()
    {
        var findings = Run("ingest:\n  - name: scan\n    path: repo/**\n", ["src/a.cs"], dir: () => _ws.Root);
        Assert.Empty(Ingested(findings));
        Assert.Contains("contains the checkout", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void MissingIngestDirectorySetting_IsOneInfoNote()
    {
        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n", ["src/a.cs"], dir: () => null);
        var note = Assert.Single(findings);
        Assert.Equal(GateLogic.ConfigurationRule, note.Rule);
        Assert.Equal(Severity.Info, note.Severity);
        Assert.Contains("EIP_INGEST_DIR is not set", note.Message);
    }

    [Fact]
    public void MissingFile_IsANote()
    {
        var findings = Run("ingest:\n  - name: scan\n    path: nothing-here.sarif\n", ["src/a.cs"]);
        Assert.Contains("no file in the ingest directory matches", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void OversizeFile_IsRefused()
    {
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "big.sarif"), new byte[IngestLimits.MaxFileBytes + 1]);
        var findings = Run("ingest:\n  - name: scan\n    path: big.sarif\n", ["src/a.cs"]);
        Assert.Empty(Ingested(findings));
        Assert.Contains("larger than 10 MB", Assert.Single(Notes(findings)));
    }

    [FifoFact]
    public async Task NamedPipeInPlaceOfASarifFile_IsRefusedWithoutWaiting()
    {
        Fifo.Create(Path.Combine(_ws.Ingest, "pipe.sarif"));

        var findings = await Fifo.RunQuickly(() => Run("ingest:\n  - name: scan\n    path: pipe.sarif\n    scope: all\n", ["src/a.cs"]));

        Assert.Empty(Ingested(findings));
        Assert.Contains("it is not a regular file", Assert.Single(Notes(findings)));
    }

    [FifoFact]
    public async Task NamedPipePutInPlaceOfASarifFileAfterTheCheck_IsRefusedByTheOpen_WithoutWaiting()
    {
        // The race: the check saw a regular SARIF file, then the path became a named pipe before the read. The read must not wait on it.
        File.WriteAllText(Path.Combine(_ws.Ingest, "scan.sarif"), Sarif(Result("R1", "error", "src/a.cs", 1)));
        Assert.Equal(SafeReadStatus.Ok, SafeFileReader.Check(_ws.Ingest, "scan.sarif", out var full, IngestLimits.MaxFileBytes));
        File.Delete(full);
        Fifo.Create(full);

        var (bytes, status) = await Fifo.RunQuickly(() => (SarifIngest.ReadBytes(full, out var s), s));

        Assert.Null(bytes);
        Assert.Equal(SafeReadStatus.NotRegularFile, status);
    }

    [FifoFact]
    public async Task SarifFileSwappedForANamedPipeAfterTheCheck_IsAnEipConfigNote_ForAnAdvisorySource()
    {
        File.WriteAllText(Path.Combine(_ws.Ingest, "scan.sarif"), Sarif(Result("R1", "error", "src/a.cs", 1)));
        SafeFileReader.BeforeOpenForTests.Value = Fifo.SwapBeforeOpen("scan.sarif");
        try
        {
            var findings = await Fifo.RunQuickly(() => Run("ingest:\n  - name: scan\n    path: scan.sarif\n    scope: all\n", ["src/a.cs"]));

            Assert.Empty(Ingested(findings));
            Assert.Contains("'scan.sarif' was not read (it cannot be read", Assert.Single(Notes(findings)));
        }
        finally
        {
            SafeFileReader.BeforeOpenForTests.Value = null;
        }
    }

    [FifoFact]
    public async Task SarifFileSwappedForANamedPipeAfterTheCheck_IsAnIncompleteFinding_ForAGatingSource()
    {
        File.WriteAllText(Path.Combine(_ws.Ingest, "scan.sarif"), Sarif(Result("R1", "error", "src/a.cs", 1)));
        SafeFileReader.BeforeOpenForTests.Value = Fifo.SwapBeforeOpen("scan.sarif");
        try
        {
            var findings = await Fifo.RunQuickly(() => Run("ingest:\n  - name: scan\n    path: scan.sarif\n    scope: all\n    advisory: false\n", ["src/a.cs"]));

            var incomplete = Assert.Single(findings);
            Assert.Equal("scan.ingest-incomplete", incomplete.Rule);
            Assert.Contains("'scan.sarif' was not read (it cannot be read", incomplete.Message, StringComparison.Ordinal);
            Assert.False(incomplete.Advisory);
        }
        finally
        {
            SafeFileReader.BeforeOpenForTests.Value = null;
        }
    }

    [SymlinkFact]
    public void SymbolicLinkFile_IsRefused()
    {
        var target = Path.Combine(_ws.Root, "real.sarif");
        File.WriteAllText(target, Sarif(Result("R1", "error", "src/a.cs", 1)));
        File.CreateSymbolicLink(Path.Combine(_ws.Ingest, "link.sarif"), target);
        var findings = Run("ingest:\n  - name: scan\n    path: link.sarif\n    scope: all\n", ["src/a.cs"]);

        Assert.Empty(Ingested(findings));
        Assert.Contains("symbolic link", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void MalformedSarif_IsAnInfoNote_NotACrash()
    {
        _ws.WriteIngest("bad.sarif", "{ this is not json");
        _ws.WriteIngest("empty.sarif", "{\"version\":\"2.1.0\"}");
        var findings = Run("""
            ingest:
              - name: bad
                path: bad.sarif
              - name: empty
                path: empty.sarif
            """, ["src/a.cs"]);

        Assert.Empty(Ingested(findings));
        Assert.All(findings, f =>
        {
            Assert.Equal(GateLogic.ConfigurationRule, f.Rule);
            Assert.Equal(Severity.Info, f.Severity);
        });
        Assert.Contains(findings, f => f.Message.Contains("not valid JSON"));
        Assert.Contains(findings, f => f.Message.Contains("not SARIF"));
        Assert.True(GateLogic.Passes(findings, new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false }));
    }

    [Fact]
    public void BadPolicyEntries_AreNotes_AndOtherSourcesStillRun()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        var findings = Run("""
            ingest:
              - name: 1bad
                path: x.sarif
              - name: secrets
                path: secrets-scan.sarif
                scope: all
            """, []);
        Assert.Single(Ingested(findings));
        Assert.Contains("not valid", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void Plugin_SetsSourcePlugin_AndKeepsTheAdvisoryFlag()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        var context = new ReviewContext
        {
            RepoRoot = _ws.Repo,
            PolicyPath = _ws.WritePolicy("ingest:\n  - name: secrets\n    path: secrets-scan.sarif\n    scope: all\n"),
            ChangedFiles = ["src/web/config.ts"]
        };
        var (findings, outcomes) = PluginRunner.RunWithOutcomes([new SarifIngestPlugin(() => _ws.Ingest)], context, null);

        var finding = Assert.Single(findings);
        Assert.Equal("SarifIngest", finding.SourcePlugin);
        Assert.True(finding.Advisory);
        Assert.Equal("success", Assert.Single(outcomes).Status);
    }

    [Fact]
    public void BaselineAndFingerprints_TreatIngestedFindingsLikeOthers()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        var findings = Run("ingest:\n  - name: secrets\n    path: secrets-scan.sarif\n    scope: all\n", []);
        var fingerprinted = FingerprintHelper.PopulateFingerprintsV2(FingerprintHelper.PopulateFingerprints(findings));
        var fingerprint = Assert.Single(fingerprinted).FingerprintV2!;

        var (statused, summary) = BaselineStore.Apply(fingerprinted, new HashSet<string> { fingerprint });
        Assert.Equal(FindingStatus.Existing, Assert.Single(statused).Status);
        Assert.Equal(1, summary.ExistingFindings);
    }

    private static string Policy(string path, bool advisory) =>
        "ingest:\n  - name: scan\n    path: " + path + "\n    advisory: " + (advisory ? "true" : "false")
        + "\n    scope: all\n    severityMap:\n      error: Blocker\n";

    /// <summary>An advisory source reports what it could not read as an Info note and cannot fail the gate; a gating source reports a non-advisory finding that does.</summary>
    private static void AssertIncomplete(IReadOnlyList<Finding> findings, bool advisory)
    {
        var incomplete = findings.Where(f => f.Rule == "scan.ingest-incomplete").ToList();
        var gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false };
        if (advisory)
        {
            Assert.Empty(incomplete);
            Assert.Contains(findings, f => f.Rule == GateLogic.ConfigurationRule && f.Severity == Severity.Info);
            Assert.True(GateLogic.Passes(findings, gate));
        }
        else
        {
            var finding = Assert.Single(incomplete);
            Assert.False(finding.Advisory);
            Assert.True(finding.NoInlineSuppression);
            Assert.True(finding.Severity >= Severity.Major);
            Assert.Equal("", finding.File);
            Assert.False(GateLogic.Passes(findings, gate));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingFile_GatingSourceFailsClosed(bool advisory)
    {
        AssertIncomplete(Run(Policy("nothing-here.sarif", advisory), ["src/a.cs"]), advisory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MalformedFile_GatingSourceFailsClosed(bool advisory)
    {
        _ws.WriteIngest("bad.sarif", "{ this is not json");
        AssertIncomplete(Run(Policy("bad.sarif", advisory), ["src/a.cs"]), advisory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OversizeFile_GatingSourceFailsClosed(bool advisory)
    {
        File.WriteAllBytes(Path.Combine(_ws.Ingest, "big.sarif"), new byte[IngestLimits.MaxFileBytes + 1]);
        AssertIncomplete(Run(Policy("big.sarif", advisory), ["src/a.cs"]), advisory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnsetIngestDirectory_GatingSourceFailsClosed(bool advisory)
    {
        AssertIncomplete(Run(Policy("a.sarif", advisory), ["src/a.cs"], dir: () => null), advisory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocationOutsideTheRepository_GatingSourceFailsClosed(bool advisory)
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "error", "/somewhere/else/a.cs", 1)));
        AssertIncomplete(Run(Policy("a.sarif", advisory), ["src/a.cs"]), advisory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TooManyResultsInAFile_KeepsTheMostSevere_AndFailsClosed(bool advisory)
    {
        var last = IngestLimits.MaxResultsPerFile + 4;
        var results = string.Join(",", Enumerable.Range(0, last + 1)
            .Select(i => Result("R" + i, i == last ? "error" : "note", "f" + i + ".cs", 1)));
        _ws.WriteIngest("a.sarif", Sarif(results));
        var findings = Run(Policy("a.sarif", advisory), []);

        // The one Blocker is the last result in the file, behind more results than the limit.
        Assert.Contains(findings, f => f.Rule == "scan.R" + last && f.Severity == Severity.Blocker);
        AssertIncomplete(findings, advisory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TooManyResultsInScope_KeepsTheMostSevere_AndFailsClosed(bool advisory)
    {
        var half = IngestLimits.MaxCandidatesPerSource / 2 + 1000;
        _ws.WriteIngest("a1.sarif", Sarif(string.Join(",", Enumerable.Range(0, half).Select(i => Result("A" + i, "note", "a" + i + ".cs", 1)))));
        var second = Enumerable.Range(0, half - 1000).Select(i => Result("B" + i, "note", "b" + i + ".cs", 1)).Append(Result("E", "error", "e.cs", 1));
        _ws.WriteIngest("a2.sarif", Sarif(string.Join(",", second)));
        var findings = Run(Policy("a*.sarif", advisory), []);

        Assert.Contains(findings, f => f.Rule == "scan.E" && f.Severity == Severity.Blocker);
        AssertIncomplete(findings, advisory);
    }

    [Fact]
    public void TooManyResultsInAFile_IsRecordedAsATruncatedInput()
    {
        var results = string.Join(",", Enumerable.Range(0, IngestLimits.MaxResultsPerFile + 5)
            .Select(i => Result("R" + i, "note", "f" + i + ".cs", 1)));
        _ws.WriteIngest("a.sarif", Sarif(results));

        var limits = RunForLimits(Policy("a.sarif", true), []);

        var truncated = Assert.Single(limits, l => l.Kind == "truncated");
        Assert.Equal("SarifIngest", truncated.Area);
        Assert.Contains("'a.sarif' holds more than 20000 results", truncated.Detail);
    }

    [Fact]
    public void ACompleteGatingSource_HasNoIncompleteFinding()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        var findings = Run(Policy("secrets-scan.sarif", false), ["src/web/config.ts"]);
        Assert.DoesNotContain(findings, f => f.Rule.EndsWith(".ingest-incomplete", StringComparison.Ordinal));
        Assert.Single(findings);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void InlineMarker_DefaultFollowsTheAdvisorySetting(bool advisory, bool expectedSuppressed)
    {
        var lines = Enumerable.Range(1, 6).Select(_ => "line").Append("# eip-ignore:secrets.generic-api-key");
        _ws.WriteRepo("src/web/config.ts", string.Join("\n", lines) + "\n");
        _ws.CopyFixture("secrets-scan.sarif");
        var findings = Run(
            "ingest:\n  - name: secrets\n    path: secrets-scan.sarif\n    advisory: " + (advisory ? "true" : "false") + "\n",
            ["src/web/config.ts"]);

        var applied = SuppressionEngine.Apply(findings, _ws.Repo, ["src/web/config.ts"], new List<PolicySuppression>());
        Assert.Equal(expectedSuppressed, Assert.Single(applied).IsSuppressed);
    }

    [Fact]
    public void IncompleteFinding_CannotBeSuppressedByAMarker_ButCanByPolicy()
    {
        var findings = Run(Policy("nothing-here.sarif", false), ["src/a.cs"]);
        var incomplete = findings.Single(f => f.Rule == "scan.ingest-incomplete");
        var applied = SuppressionEngine.Apply(
            [incomplete], _ws.Repo, [], [new PolicySuppression { Rule = "scan.ingest-incomplete", Reason = "Scanner retired" }]);
        Assert.True(Assert.Single(applied).IsSuppressed);
    }

    [Fact]
    public void PathMatching_IsCaseSensitive()
    {
        _ws.CopyFixture("secrets-scan.sarif");
        var findings = Run("ingest:\n  - name: secrets\n    path: SECRETS-SCAN.sarif\n", ["src/web/config.ts"]);
        Assert.Contains("no file in the ingest directory matches", Assert.Single(findings).Message);
    }

    [SymlinkFact]
    public void IngestDirectoryReachedThroughALinkedParent_IsRefusedWhenItIsInsideTheCheckout()
    {
        var inside = Path.Combine(_ws.Repo, "scan");
        Directory.CreateDirectory(inside);
        var link = Path.Combine(_ws.Root, "linked-repo");
        Directory.CreateSymbolicLink(link, _ws.Repo);
        var findings = Run(Policy("a.sarif", true), ["src/a.cs"], dir: () => Path.Combine(link, "scan"));
        Assert.Contains("inside the checkout", Assert.Single(findings).Message);
    }

    [Fact]
    public void MaxFindingsOverflow_GatingSource_FailsClosed_UnderABaselineAndNewFindingsOnly()
    {
        var results = string.Join(",", new[] { Result("A", "error", "a.cs", 1), Result("B", "error", "b.cs", 1), Result("C", "error", "z.cs", 1) });
        _ws.WriteIngest("a.sarif", Sarif(results));
        var policy = "ingest:\n  - name: scan\n    path: a.sarif\n    advisory: false\n    scope: all\n    maxFindings: 2\n";
        var findings = FingerprintHelper.PopulateFingerprintsV2(FingerprintHelper.PopulateFingerprints(Run(policy, [])));

        // The two reported Major findings are already in the baseline; the new Major beyond the cap is not reported at all.
        Assert.DoesNotContain(findings, f => f.Rule == "scan.C");
        var baseline = findings.Where(f => f.Rule == "scan.A" || f.Rule == "scan.B").Select(f => f.FingerprintV2!).ToHashSet();
        var (statused, _) = BaselineStore.Apply(findings, baseline);
        Assert.All(statused.Where(f => f.Rule == "scan.A" || f.Rule == "scan.B"), f => Assert.Equal(FindingStatus.Existing, f.Status));

        var gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false, NewFindingsOnly = true };
        Assert.Contains(statused, f => f.Rule == "scan.ingest-incomplete");
        Assert.False(GateLogic.Passes(statused, gate));
    }

    [Fact]
    public void MaxFindingsOverflow_AdvisorySource_IsAnInfoNote()
    {
        var results = string.Join(",", new[] { Result("A", "error", "a.cs", 1), Result("B", "error", "b.cs", 1), Result("C", "error", "z.cs", 1) });
        _ws.WriteIngest("a.sarif", Sarif(results));
        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n    maxFindings: 2\n", []);
        Assert.Equal(2, Ingested(findings).Count);
        Assert.Contains("maxFindings", Assert.Single(Notes(findings)));
    }

    [Fact]
    public void IncompleteFinding_GatesUnderNewFindingsOnly_EvenWhenItIsInTheBaseline()
    {
        var findings = FingerprintHelper.PopulateFingerprintsV2(
            FingerprintHelper.PopulateFingerprints(Run(Policy("nothing-here.sarif", false), ["src/a.cs"])));
        var incomplete = findings.Single(f => f.Rule == "scan.ingest-incomplete");
        Assert.True(incomplete.AlwaysGates);

        var (statused, _) = BaselineStore.Apply(findings, new HashSet<string> { incomplete.FingerprintV2! });
        Assert.Equal(FindingStatus.Existing, statused.Single(f => f.Rule == "scan.ingest-incomplete").Status);
        var gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false, NewFindingsOnly = true };
        Assert.False(GateLogic.Passes(statused, gate));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATruncatedDirectoryListing_GatingSourceFailsClosed(bool advisory)
    {
        _ws.WriteIngest("a.sarif", Sarif(""));
        for (var i = 0; i < IngestLimits.MaxEntriesListed + 100; i++)
            File.WriteAllText(Path.Combine(_ws.Ingest, $"x{i}.txt"), "");
        AssertIncomplete(Run(Policy("a.sarif", advisory), []), advisory);
    }

    // A secret in a new file with a backslash in its name (git writes / between folders only). The scanner writes the name with its backslash,
    // or percent-encoded; ingest reads a backslash in a location as /, so the result is matched to the changed file src\config.js, never dropped,
    // and reported under that name, with the default changed-file scope and with line scope.
    [Theory]
    [InlineData("changed", "src\\\\config.js")]
    [InlineData("lines", "src\\\\config.js")]
    [InlineData("changed", "src%5Cconfig.js")]
    [InlineData("lines", "src%5Cconfig.js")]
    public void ASecretOnABackslashName_IsReportedUnderThatName(string scope, string uri)
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", uri, 2)));
        var diff = string.Join('\n', "diff --git \"a/src\\\\config.js\" \"b/src\\\\config.js\"", "new file mode 100644", "--- /dev/null",
            "+++ \"b/src\\\\config.js\"", "@@ -0,0 +1,2 @@", "+const a = 1;", "+const key = process.env.KEY;") + "\n";

        var findings = Run($"ingest:\n  - name: secrets\n    path: secrets.sarif\n    secrets: true\n    scope: {scope}\n", ["src\\config.js"], diff);

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal("src\\config.js", finding.File);
        Assert.Equal(2, finding.Line);
        Assert.True(finding.IsSecret);
    }

    // Two new files whose names differ only by a backslash: src\config.js adds three lines (the secret is on line 3), src/config.js adds one.
    private static readonly string TwinsDiff = string.Join('\n',
        "diff --git \"a/src\\\\config.js\" \"b/src\\\\config.js\"", "new file mode 100644", "--- /dev/null", "+++ \"b/src\\\\config.js\"",
        "@@ -0,0 +1,3 @@", "+const a = 1;", "+const b = 2;", "+const key = process.env.KEY;",
        "diff --git a/src/config.js b/src/config.js", "new file mode 100644", "--- /dev/null", "+++ b/src/config.js",
        "@@ -0,0 +1 @@", "+const c = 3;") + "\n";

    // With line scope, a result is kept only on an added line. Ingest reads a location's backslash as /, so a result on line 3 of src\config.js
    // arrives as src/config.js, line 3. The added lines of src/config.js and of src\config.js are combined, so the result is kept, however the
    // scanner wrote the name: with a backslash, percent-encoded (%5C) or with a slash.
    [Theory]
    [InlineData("src\\\\config.js")]
    [InlineData("src%5Cconfig.js")]
    [InlineData("src/config.js")]
    public void ASecretOnALineAddedOnlyInTheBackslashTwin_IsReported_WithLineScope(string uri)
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", uri, 3)));

        var findings = Run("ingest:\n  - name: secrets\n    path: secrets.sarif\n    secrets: true\n    scope: lines\n",
            ["src\\config.js", "src/config.js"], TwinsDiff);

        var finding = Assert.Single(Ingested(findings));
        Assert.Contains(finding.File, new[] { "src\\config.js", "src/config.js" });
        Assert.Equal(3, finding.Line);
        Assert.True(finding.IsSecret);
    }

    // Two backslash twins of src/a/b.js whose diffs cannot be followed (each hunk header counts five new lines but the diff ends after one), so
    // their added lines may be missing. Either file may hold the result, so with line scope it is kept, on any line.
    [Fact]
    public void AResultOnTwoUnparsedBackslashTwins_IsKept_WithLineScope()
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", "src/a/b.js", 4)));
        var diff = string.Join('\n',
            "diff --git \"a/src\\\\a/b.js\" \"b/src\\\\a/b.js\"", "new file mode 100644", "--- /dev/null", "+++ \"b/src\\\\a/b.js\"",
            "@@ -0,0 +1,5 @@", "+const a = 1;",
            "diff --git \"a/src/a\\\\b.js\" \"b/src/a\\\\b.js\"", "new file mode 100644", "--- /dev/null", "+++ \"b/src/a\\\\b.js\"",
            "@@ -0,0 +1,5 @@", "+const b = 2;") + "\n";

        var findings = Run("ingest:\n  - name: secrets\n    path: secrets.sarif\n    secrets: true\n    scope: lines\n",
            ["src\\a/b.js", "src/a\\b.js"], diff);

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal(4, finding.Line);
    }

    // Control: when only src/config.js changed, line scope keeps a result on its added line 1 and drops one on line 3, as before.
    [Theory]
    [InlineData(1, true)]
    [InlineData(3, false)]
    public void WithoutABackslashTwin_LineScope_KeepsOnlyTheFilesOwnAddedLines(int line, bool kept)
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", "src/config.js", line)));
        var diff = string.Join('\n', "diff --git a/src/config.js b/src/config.js", "new file mode 100644", "--- /dev/null", "+++ b/src/config.js",
            "@@ -0,0 +1 @@", "+const c = 3;") + "\n";

        var findings = Ingested(Run("ingest:\n  - name: secrets\n    path: secrets.sarif\n    secrets: true\n    scope: lines\n",
            ["src/config.js"], diff));

        Assert.Equal(kept ? 1 : 0, findings.Count);
    }

    // When the slash path itself changed, a result on it stays on it.
    [Fact]
    public void AResultOnTheSlashPath_StaysThere_WhenThatFileChanged()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("r1", "error", "src/x.js", 3)));

        var finding = Assert.Single(Ingested(Run("ingest:\n  - name: scan\n    path: a.sarif\n", ["src\\x.js", "src/x.js"])));

        Assert.Equal("src/x.js", finding.File);
    }

    // A changed name that is not valid UTF-8, as the host keys it, and as a scanner writes it: with U+FFFD, the replacement character, in place of the bad byte.
    private const string LossyKey = "\"src/bad\\377.js\"";

    [Theory]
    [InlineData("changed", "src/bad\uFFFD.js")]
    [InlineData("lines", "src/bad\uFFFD.js")]
    [InlineData("lines", "src/bad%EF%BF%BD.js")]
    public void AResultOnANameThatIsNotValidUtf8_WrittenAsText_IsKept_UnderTheChangedName(string scope, string uri)
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", uri, 2)));
        var diff = string.Join('\n', $"diff --git \"a/src/bad\\377.js\" \"b/src/bad\\377.js\"", "new file mode 100644", "--- /dev/null",
            "+++ \"b/src/bad\\377.js\"", "@@ -0,0 +1,2 @@", "+const a = 1;", "+const key = process.env.KEY;") + "\n";

        var findings = Run($"ingest:\n  - name: secrets\n    path: secrets.sarif\n    secrets: true\n    scope: {scope}\n", [LossyKey], diff);

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal(LossyKey, finding.File);
        Assert.Equal(2, finding.Line);
    }

    // A new file of two added lines, its name as git writes it in a diff header (quoted or not), and the policy of one secrets source.
    private static string NewFileDiff(string headerName) => string.Join('\n', $"diff --git a/{headerName} b/{headerName}", "new file mode 100644", "--- /dev/null",
        $"+++ b/{headerName}", "@@ -0,0 +1,2 @@", "+const a = 1;", "+const key = process.env.KEY;") + "\n";

    private static string QuotedNewFileDiff(string escaped) => string.Join('\n', $"diff --git \"a/{escaped}\" \"b/{escaped}\"", "new file mode 100644", "--- /dev/null",
        $"+++ \"b/{escaped}\"", "@@ -0,0 +1,2 @@", "+const a = 1;", "+const key = process.env.KEY;") + "\n";

    private static string SecretsPolicy(string scope) => $"ingest:\n  - name: secrets\n    path: secrets.sarif\n    secrets: true\n    scope: {scope}\n";

    // A location that percent-encodes the raw byte of a changed name that is not valid UTF-8 (the byte 0xFF as %FF), alone or after a valid
    // encoded letter (é as %C3%A9), is kept and reported under the name as the diff keys it.
    [Theory]
    [InlineData("changed", "src/bad%FF.js", "src/bad\\377.js")]
    [InlineData("lines", "src/bad%FF.js", "src/bad\\377.js")]
    [InlineData("lines", "src/bad%ff.js", "src/bad\\377.js")]
    [InlineData("lines", "src/caf%C3%A9%FF.js", "src/caf\\303\\251\\377.js")]
    public void AResultThatPercentEncodesARawByte_IsKept_UnderTheChangedName(string scope, string uri, string escaped)
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", uri, 2)));
        var key = $"\"{escaped}\"";

        var findings = Run(SecretsPolicy(scope), [key], QuotedNewFileDiff(escaped));

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal((key, (int?)2), (finding.File, finding.Line));
    }

    // Names that decode cleanly read as before: é as %C3%A9 is src/café.js, and %25 is a literal percent sign, so src/100%25FF.txt is the file
    // src/100%FF.txt. Once decoded, that text also looks like a raw byte, so a changed file of that exact name always wins over the raw-byte reading.
    [Theory]
    [InlineData("src/caf%C3%A9.js", "src/caf\u00e9.js")]
    [InlineData("src/100%25FF.txt", "src/100%FF.txt")]
    public void AValidPercentEncodedName_IsReadAsBefore(string uri, string name)
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", uri, 2)));

        var findings = Run(SecretsPolicy("lines"), [name], NewFileDiff(name));

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal((name, (int?)2), (finding.File, finding.Line));
    }

    // A raw byte that stands for no changed file brings nothing in: the result is out of scope, as any location that names no changed file.
    [Fact]
    public void APercentEncodedRawByte_OfAFileThatDidNotChange_IsOutOfScope()
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", "src/bad%FF.js", 2)));

        var findings = Run(SecretsPolicy("changed"), ["src/acme.js"], NewFileDiff("src/acme.js"));

        Assert.Empty(Ingested(findings));
    }

    [Theory]
    [InlineData("src/bad%FF.js", "\"src/bad\\377.js\"")]
    [InlineData("src/caf\u00e9%FF.js", "\"src/caf\\303\\251\\377.js\"")]
    [InlineData("src/%FF%FE/x.js", "\"src/\\377\\376/x.js\"")]
    [InlineData("src/bad\uFFFD.js", null)]
    [InlineData("src/100%FF%41.txt", "\"src/100\\377A.txt\"")]
    [InlineData("src/caf\u00e9.js", null)]
    [InlineData("src/100%41.txt", null)]
    [InlineData("src/100%.txt", null)]
    [InlineData("src/100%F.txt", null)]
    public void PercentEncodedLossyKey_RebuildsOnlyBytesThatAreNotValidUtf8(string file, string? key)
    {
        Assert.Equal(key, SarifIngest.PercentEncodedLossyKey(file));
    }

    // A scanner writes the real name of a file named with the quoted text "\377" (here percent-encoded). The location reads that name, and the
    // result is reported under the file's key /"\377", not under the file whose name holds the byte 0xFF.
    [Fact]
    public void AResultOnAFileNamedWithAQuotedText_IsReportedUnderItsOwnKey()
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", "%22%5C377%22", 2)));
        const string literal = "\\\"\\\\377\\\"";

        var findings = Run(SecretsPolicy("lines"), ["/\"\\377\"", "\"\\377\""], QuotedNewFileDiff(literal) + QuotedNewFileDiff("\\377"));

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal(("/\"\\377\"", (int?)2), (finding.File, finding.Line));
    }

    // The location %22%5C377%22, as EIP writes the file named with the quoted text "\377", decodes to "/377", which is also the slash form of the
    // file with the byte 0xFF. With line scope, a result on a line that only the marked file adds is kept, under the marked key.
    [Fact]
    public void AResultOnALineOnlyTheMarkedFileAdds_IsKept_WhenTheLossyTwinIsChanged()
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", "%22%5C377%22", 3)));
        const string literal = "\\\"\\\\377\\\"";
        var markedDiff = string.Join('\n', $"diff --git \"a/{literal}\" \"b/{literal}\"", "new file mode 100644", "--- /dev/null",
            $"+++ \"b/{literal}\"", "@@ -0,0 +1,3 @@", "+const a = 1;", "+const b = 2;", "+const key = process.env.KEY;") + "\n";

        var findings = Run(SecretsPolicy("lines"), ["/\"\\377\"", "\"\\377\""], markedDiff + QuotedNewFileDiff("\\377"));

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal(("/\"\\377\"", (int?)3), (finding.File, finding.Line));
    }

    // What EIP writes as a SARIF location (SarifWriter.ArtifactUri, the same URI for a result and its fix) reads back as the same changed file:
    // a space, a percent sign, # and ?, a backslash, a letter outside ASCII, a name that is not valid UTF-8, a key with a / in front, and a file
    // literally named like that key's URI each come back under their own key.
    [Theory]
    [InlineData("src/app.ts")]
    [InlineData("src/a b.cs")]
    [InlineData("src/100%.txt")]
    [InlineData("src/100%25FF.txt")]
    [InlineData("src/a#b?.cs")]
    [InlineData("src\\a.cs")]
    [InlineData("src/caf\u00e9.cs")]
    [InlineData("\"src/bad\\377.js\"")]
    [InlineData("\"src/caf\\303\\251 \\377.js\"")]
    [InlineData("/\"\\377\"")]
    [InlineData("%22%5C377%22")]
    [InlineData("\"src/a%41\\377.js\"")]
    public void ALocationThatEipWrites_ReadsBackAsTheSameKey(string key)
    {
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", SarifWriter.ArtifactUri(key), 2)));

        var findings = Run(SecretsPolicy("changed"), [key]);

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal(key, finding.File);
    }

    // A name that is not valid UTF-8 and also holds a literal %41 is written src/a%2541%FF.js. Decoding gives src/a%41%FF.js, which read byte by
    // byte would be a different name, src/aA<0xFF>.js; the location is matched to the name EIP wrote it for, on its own lines too.
    [Fact]
    public void ALocationThatEipWritesForALossyNameWithALiteralPercent_IsKeptOnItsLine()
    {
        const string escaped = "src/a%41\\377.js";
        var key = $"\"{escaped}\"";
        Assert.Equal("src/a%2541%FF.js", SarifWriter.ArtifactUri(key));
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", SarifWriter.ArtifactUri(key), 2)));

        var findings = Run(SecretsPolicy("lines"), [key], QuotedNewFileDiff(escaped));

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal((key, (int?)2), (finding.File, finding.Line));
    }

    // The lossy "src/a%41\377.js" (written src/a%2541%FF.js) and a file literally named src/a%41%FF.js (written src/a%2541%25FF.js) both read back
    // as src/a%41%FF.js, so a result cannot tell them apart. It is reported under both names, in changed and in line scope, and never only under
    // the literal file.
    [Theory]
    [InlineData("changed")]
    [InlineData("lines")]
    public void ALocationThatTwoChangedNamesReadBackAs_IsReportedUnderBoth(string scope)
    {
        const string lossy = "\"src/a%41\\377.js\"";
        const string literal = "src/a%41%FF.js";
        _ws.WriteIngest("secrets.sarif", Sarif(Result("aws-access-key", "error", SarifWriter.ArtifactUri(lossy), 2)));
        var literalDiff = string.Join('\n', $"diff --git a/{literal} b/{literal}", "new file mode 100644", "--- /dev/null", $"+++ b/{literal}",
            "@@ -0,0 +1,2 @@", "+const a = 1;", "+const key = process.env.KEY;") + "\n";

        var findings = Run(SecretsPolicy(scope), [lossy, literal], QuotedNewFileDiff("src/a%41\\377.js") + literalDiff);

        Assert.Equal(new[] { lossy, literal }, Ingested(findings).Select(f => f.File).OrderBy(f => f, StringComparer.Ordinal).ToArray());
        Assert.All(Ingested(findings), f => Assert.Equal(2, f.Line));
    }

    // An eip-ignore marker in the literal file does not hide the result, which may be about the lossy file: neither copy takes file markers.
    [Fact]
    public void AMarkerInTheLiteralFile_DoesNotCoverTheLossyFilesResult()
    {
        const string lossy = "\"src/a%41\\377.js\"";
        const string literal = "src/a%41%FF.js";
        _ws.WriteRepo(literal, "line\n// eip-ignore:scan.R1\n");
        _ws.WriteIngest("scan.sarif", Sarif(Result("R1", "error", SarifWriter.ArtifactUri(lossy), 2)));
        const string policy = "ingest:\n  - name: scan\n    path: scan.sarif\n    allowInlineSuppression: true\n";

        var findings = Run(policy, [lossy, literal]);
        var applied = SuppressionEngine.Apply(findings, _ws.Repo, [lossy, literal], new List<PolicySuppression>());

        var underLossy = Assert.Single(applied, f => f.File == lossy);
        Assert.False(underLossy.IsSuppressed);
        Assert.All(applied.Where(f => f.Rule == "scan.R1"), f => Assert.False(f.IsSuppressed));
    }

    // The lossy name and two literal files that differ only in letter case all read back as one location. One result on each literal file
    // expands to every name; the copies are deduplicated, so each name has one finding, not two.
    [Fact]
    public void CopiesUnderSeveralNames_AreDeduplicated_OnePerName()
    {
        const string lossy = "\"src/a%41\\377.js\"";
        string[] changed = [lossy, "src/a%41%FF.js", "SRC/a%41%FF.js"];
        _ws.WriteIngest("scan.sarif", Sarif(Result("R1", "error", SarifWriter.ArtifactUri(changed[1]), 2) + "," + Result("R1", "error", SarifWriter.ArtifactUri(changed[2]), 2)));

        var findings = Run("ingest:\n  - name: scan\n    path: scan.sarif\n", changed);

        Assert.Equal(new[] { lossy, "SRC/a%41%FF.js", "src/a%41%FF.js" }, Ingested(findings).Select(f => f.File).OrderBy(f => f, StringComparer.Ordinal).ToArray());
    }

    // Copies under several names count toward maxFindings. With maxFindings 1, one result on the lossy and the literal name is reported once,
    // and the copy left out is not dropped without a word: a gating source gives its incomplete-read finding, an advisory source a note.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopiesOverMaxFindings_AreCapped_AndTheCapIsReported(bool advisory)
    {
        const string lossy = "\"src/a%41\\377.js\"";
        _ws.WriteIngest("scan.sarif", Sarif(Result("R1", "error", SarifWriter.ArtifactUri(lossy), 2)));
        var policy = $"ingest:\n  - name: scan\n    path: scan.sarif\n    maxFindings: 1\n    advisory: {(advisory ? "true" : "false")}\n";

        var (findings, limits) = RunWithLimits(policy, [lossy, "src/a%41%FF.js"]);

        Assert.Single(findings, f => f.Rule == "scan.R1");
        var limit = Assert.Single(limits);
        Assert.Equal(("SarifIngest", "cap", (int?)1), (limit.Area, limit.Kind, limit.Count));
        Assert.Equal("Source 'scan': 2 findings are in scope once each result is reported under every changed name it may be about; only the most severe 1 are reported (maxFindings), and 1 are not.", limit.Detail);
        if (advisory)
            Assert.Contains(Notes(findings), n => n.Contains("maxFindings", StringComparison.Ordinal) && n.Contains("every changed name", StringComparison.Ordinal));
        else
            Assert.Contains(findings, f => f.Rule == "scan.ingest-incomplete" && f.Message.Contains("maxFindings", StringComparison.Ordinal));
    }

    // A scanner rule literally named ingest-incomplete gives the rule scan.ingest-incomplete, the same as EIP's incomplete-read finding. Its copies
    // still count toward maxFindings, so one is reported, and EIP's own incomplete-read finding (which always gates) says the cap left one out.
    [Fact]
    public void AScannerRuleNamedIngestIncomplete_CountsTowardTheCap()
    {
        const string lossy = "\"src/a%41\\377.js\"";
        _ws.WriteIngest("scan.sarif", Sarif(Result("ingest-incomplete", "error", SarifWriter.ArtifactUri(lossy), 2)));

        var findings = Run("ingest:\n  - name: scan\n    path: scan.sarif\n    maxFindings: 1\n    advisory: false\n", [lossy, "src/a%41%FF.js"]);

        Assert.Single(findings, f => f.Rule == "scan.ingest-incomplete" && !f.AlwaysGates);
        Assert.Single(findings, f => f.Rule == "scan.ingest-incomplete" && f.AlwaysGates && f.Message.Contains("maxFindings", StringComparison.Ordinal));
    }

    // A scanner result with no location, the rule id ingest-incomplete and the same message as EIP's incomplete-read finding must not take that
    // finding's place when copies are deduplicated: with the scanner result in the baseline and newFindingsOnly, the gate still fails.
    [Fact]
    public void AScannerResultThatCopiesTheIncompleteReadFinding_DoesNotReplaceIt()
    {
        const string message = "Scanner results for source 'scan' were not fully read, so the gate cannot rely on them: 2 results are in scope; only the most severe 1 are reported (maxFindings)";
        var crafted = "{\"ruleId\":\"ingest-incomplete\",\"level\":\"error\",\"message\":{\"text\":\"" + message + "\"}}";
        _ws.WriteIngest("a.sarif", Sarif(crafted + "," + Result("B", "error", "z.cs", 1)));
        var policy = "ingest:\n  - name: scan\n    path: a.sarif\n    advisory: false\n    scope: all\n    maxFindings: 1\n";
        var findings = FingerprintHelper.PopulateFingerprintsV2(FingerprintHelper.PopulateFingerprints(Run(policy, [])));

        Assert.Single(findings, f => f.Rule == "scan.ingest-incomplete" && !f.AlwaysGates && f.Message == message);
        var incomplete = Assert.Single(findings, f => f.Rule == "scan.ingest-incomplete" && f.AlwaysGates);
        Assert.Equal(message, incomplete.Message);
        var baseline = findings.Where(f => f.Rule == "scan.ingest-incomplete").Select(f => f.FingerprintV2!).ToHashSet();
        var (statused, _) = BaselineStore.Apply(findings, baseline);
        var gate = new GateConfig { FailThreshold = Severity.Major, AdvisoryOnly = false, NewFindingsOnly = true };
        Assert.False(GateLogic.Passes(statused, gate));
    }

    // One source reports the same rule on the same line twice, at different SARIF levels: warning (Minor) first, then error (Major). The copies are
    // merged into one finding, and the one kept is the most severe, whatever the order the scanner wrote them in.
    [Theory]
    [InlineData("warning", "error")]
    [InlineData("error", "warning")]
    public void DuplicateResultsAtDifferentLevels_KeepTheMostSevere(string first, string second)
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", first, "src/a.cs", 3) + "," + Result("R1", second, "src/a.cs", 3)));

        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", []);

        var finding = Assert.Single(Ingested(findings));
        Assert.Equal(Severity.Major, finding.Severity);
    }

    // A file name or a message may hold a "|". Results that differ in where it falls are different results: "src/a" line 1 with the message "2|m"
    // and "src/a|1" line 2 with the message "m" are both reported.
    [Fact]
    public void ResultsThatDifferOnlyAroundAPipe_AreBothReported()
    {
        _ws.WriteIngest("a.sarif", Sarif(Result("R1", "error", "src/a", 1, "2|m") + "," + Result("R1", "error", "src/a|1", 2, "m")));

        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", []);

        Assert.Equal(new[] { ("src/a", (int?)1, "2|m"), ("src/a|1", (int?)2, "m") }, Ingested(findings).Select(f => (f.File, f.Line, f.Message)).OrderBy(t => t.File, StringComparer.Ordinal).ToArray());
    }

    // A secret copy and a plain copy of one result are different findings, so both are reported, whatever their levels.
    [Fact]
    public void ASecretAndAPlainCopyOfOneResult_AreBothReported()
    {
        var secret = Result("R1", "warning", "src/a.cs", 3).TrimEnd('}') + ",\"properties\":{\"tags\":[\"secret\"]}}";
        _ws.WriteIngest("a.sarif", Sarif(secret + "," + Result("R1", "error", "src/a.cs", 3)));

        var findings = Run("ingest:\n  - name: scan\n    path: a.sarif\n    scope: all\n", []);

        Assert.Equal(new[] { (false, Severity.Major), (true, Severity.Minor) }, Ingested(findings).Select(f => (f.IsSecret, f.Severity)).OrderBy(t => t.IsSecret).ToArray());
    }

    private static readonly IngestConfig ScanConfig = new() { Sources = [new IngestSource { Name = "scan", Pattern = "a.sarif" }] };

    private static Finding Copy(Severity severity, string rule = "scan.R1", string file = "src/a.cs", int? line = 3, string message = "m") =>
        new() { Id = $"SarifIngest-{rule}", Rule = rule, Severity = severity, Message = message, File = file, Line = line, Category = "Ingest" };

    // Copies that meet only when one result is reported under several changed file names are merged too, and the most severe one is kept.
    [Fact]
    public void DuplicateCopiesUnderChangedNames_KeepTheMostSevere()
    {
        var reported = SarifIngestNameCopies.Reported([Copy(Severity.Minor), Copy(Severity.Major)], ["src/a.cs"], ScanConfig, null, []);

        Assert.Equal(Severity.Major, Assert.Single(reported).Severity);
    }

    // Of copies at the same severity, the first is kept.
    [Fact]
    public void DuplicateCopiesAtTheSameSeverity_KeepTheFirst()
    {
        var first = Copy(Severity.Major) with { Suggestion = "first" };
        var second = Copy(Severity.Major) with { Suggestion = "second" };

        var reported = SarifIngestNameCopies.Reported([first, second], ["src/a.cs"], ScanConfig, null, []);

        Assert.Equal("first", Assert.Single(reported).Suggestion);
    }

    // A more severe later copy takes the place of its key's first copy, not the place where it comes: with two keys, the Major second copy of the
    // first key is reported first, ahead of the second key.
    [Fact]
    public void AMoreSevereLaterCopy_TakesThePlaceOfItsKeysFirstCopy()
    {
        Finding[] collected = [Copy(Severity.Minor, message: "a"), Copy(Severity.Minor, message: "b"), Copy(Severity.Major, message: "a")];

        var reported = SarifIngestNameCopies.Reported(collected, ["src/a.cs"], ScanConfig, null, []);

        Assert.Equal(new[] { ("a", Severity.Major), ("b", Severity.Minor) }, reported.Select(f => (f.Message, f.Severity)).ToArray());
    }

    // A copy with no line and a copy on line 0 have different keys, so both are reported: the key holds the line as it is, with no line kept apart from every number.
    [Fact]
    public void ACopyWithNoLine_AndACopyOnLineZero_AreBothReported()
    {
        var reported = SarifIngestNameCopies.Reported([Copy(Severity.Minor, line: null), Copy(Severity.Major, line: 0)], ["src/a.cs"], ScanConfig, null, []);

        Assert.Equal(new[] { ((int?)null, Severity.Minor), (0, Severity.Major) }, reported.Select(f => (f.Line, f.Severity)).ToArray());
    }

    // The key holds every part on its own, so a "|" in a file name or message cannot make two copies look the same.
    [Fact]
    public void CopiesThatDifferOnlyAroundAPipe_AreBothReported()
    {
        var reported = SarifIngestNameCopies.Reported(
            [Copy(Severity.Major, file: "src/a", line: 1, message: "2|m"), Copy(Severity.Major, file: "src/a|1", line: 2, message: "m")], ["src/a", "src/a|1"], ScanConfig, null, []);

        Assert.Equal(2, reported.Count);
    }

    // A secret copy and a plain copy of one result are both reported.
    [Fact]
    public void ASecretAndAPlainCopy_AreBothReported()
    {
        var reported = SarifIngestNameCopies.Reported([Copy(Severity.Minor) with { IsSecret = true }, Copy(Severity.Major)], ["src/a.cs"], ScanConfig, null, []);

        Assert.Equal(new[] { (true, Severity.Minor), (false, Severity.Major) }, reported.Select(f => (f.IsSecret, f.Severity)).ToArray());
    }

    // Merging keeps the order the findings come in: each source's results most severe first, then its incomplete-read finding, source by source.
    // A Major result of a later source does not move ahead of a Minor result or the incomplete-read finding of an earlier one.
    [Fact]
    public void MergingCopies_KeepsTheOrderOfTheOtherFindings()
    {
        var config = new IngestConfig { Sources = [new IngestSource { Name = "scan", Pattern = "a.sarif" }, new IngestSource { Name = "lint", Pattern = "b.sarif" }] };
        var incomplete = SarifIngest.IncompleteSourceFinding(config.Sources[0], ["a problem"]);
        Finding[] collected = [Copy(Severity.Major, message: "a"), Copy(Severity.Minor, message: "b"), incomplete, Copy(Severity.Major, "lint.R2", message: "c"), Copy(Severity.Minor, "lint.R2", message: "d")];

        var reported = SarifIngestNameCopies.Reported(collected, ["src/a.cs"], config, null, []);

        Assert.Equal(new[] { "scan.R1 a", "scan.R1 b", "scan.ingest-incomplete", "lint.R2 c", "lint.R2 d" }, reported.Select(f => f.AlwaysGates ? f.Rule : $"{f.Rule} {f.Message}").ToArray());
    }
}
