using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class BaselineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-baseline-test-{Guid.NewGuid():N}");

    public BaselineTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static Finding Make(string id, string file, int line, string rule = "SecretScan", bool suppressed = false) => new()
    {
        Id = id, Severity = Severity.Major, Rule = rule, Message = $"Finding {id} text.", File = file, Category = "Test", Line = line,
        IsSuppressed = suppressed, SourcePlugin = "SecretScan"
    };

    private static IReadOnlyList<Finding> Prepare(params Finding[] findings) => FingerprintHelper.PopulateFingerprintsV2(findings);

    [Fact]
    public void BaselineFile_RoundTrips_SoEveryFindingIsExisting()
    {
        var findings = Prepare(Make("a", "a.ts", 3), Make("b", "b.ts", 9));
        BaselineStore.Write(_dir, findings, null);

        var loaded = BaselineStore.Load(Path.Combine(_dir, BaselineStore.FileName), out var error);
        Assert.Null(error);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Count);

        var (applied, summary) = BaselineStore.Apply(findings, loaded);
        Assert.All(applied, f => Assert.Equal(FindingStatus.Existing, f.Status));
        Assert.True(summary.Provided);
        Assert.Equal(0, summary.NewFindings);
        Assert.Equal(2, summary.ExistingFindings);
        Assert.Equal(0, summary.ResolvedCount);
    }

    [Fact]
    public void FindingsJson_CanBeUsedAsTheBaseline()
    {
        var findings = Prepare(Make("a", "a.ts", 3), Make("s", "s.ts", 4, suppressed: true));
        ArtifactWriter.Write(_dir, findings);

        var loaded = BaselineStore.Load(Path.Combine(_dir, "findings.json"), out var error);
        Assert.Null(error);
        Assert.Equal(new[] { findings[0].FingerprintV2! }, loaded!.ToArray());
    }

    [Fact]
    public void Apply_ClassifiesNewExistingAndResolved()
    {
        var before = Prepare(Make("a", "a.ts", 3), Make("b", "b.ts", 9));
        var baseline = new HashSet<string>(before.Select(f => f.FingerprintV2!));

        // a moves to another line (still existing), b is fixed, c is new.
        var now = Prepare(Make("a", "a.ts", 30), Make("c", "c.ts", 1));
        var (applied, summary) = BaselineStore.Apply(now, baseline);

        Assert.Equal(FindingStatus.Existing, applied[0].Status);
        Assert.Equal(FindingStatus.New, applied[1].Status);
        Assert.Equal(1, summary.NewFindings);
        Assert.Equal(1, summary.ExistingFindings);
        Assert.Equal(1, summary.ResolvedCount);
        Assert.Equal(new[] { before[1].FingerprintV2! }, summary.ResolvedFingerprints);
    }

    [Fact]
    public void Apply_WithoutABaseline_EveryFindingIsNew()
    {
        var (applied, summary) = BaselineStore.Apply(Prepare(Make("a", "a.ts", 3)), null);
        Assert.Equal(FindingStatus.New, applied[0].Status);
        Assert.False(summary.Provided);
        Assert.Equal(1, summary.NewFindings);
        Assert.Equal(0, summary.ResolvedCount);
    }

    [Fact]
    public void Apply_ListsAtMostTheCapOfResolvedFingerprints_ButCountsAll()
    {
        var baseline = new HashSet<string>(Enumerable.Range(0, BaselineStore.MaxResolvedListed + 25).Select(i => i.ToString("x32")));
        var (_, summary) = BaselineStore.Apply(Array.Empty<Finding>(), baseline);
        Assert.Equal(BaselineStore.MaxResolvedListed + 25, summary.ResolvedCount);
        Assert.Equal(BaselineStore.MaxResolvedListed, summary.ResolvedFingerprints.Count);
    }

    [Fact]
    public void Apply_SuppressedFindingsDoNotCountAsNewOrExisting()
    {
        var findings = Prepare(Make("a", "a.ts", 3, suppressed: true));
        var (_, summary) = BaselineStore.Apply(findings, new HashSet<string>());
        Assert.Equal(0, summary.NewFindings);
        Assert.Equal(0, summary.ExistingFindings);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1, 2]")]
    [InlineData("{ \"other\": 1 }")]
    public void Load_RefusesAnUnusableFile(string content)
    {
        var path = Path.Combine(_dir, "bad.json");
        File.WriteAllText(path, content);
        Assert.Null(BaselineStore.Load(path, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData("\"1.0\"")]
    [InlineData("\"1.9\"")]
    [InlineData("\"1.10\"")]
    public void Load_AcceptsMajorVersionOne(string version)
    {
        var path = Path.Combine(_dir, "versioned.json");
        File.WriteAllText(path, "{\"schemaVersion\":" + version + ",\"fingerprints\":[\"x\"]}");
        var loaded = BaselineStore.Load(path, out var error);
        Assert.Null(error);
        Assert.Equal(new[] { "x" }, loaded!.ToArray());
    }

    [Theory]
    [InlineData("\"2.0\"")]
    [InlineData("\"0.9\"")]
    [InlineData("\"1\"")]
    [InlineData("\"1.\"")]
    [InlineData("\"1.0.1\"")]
    [InlineData("\"1.0\\n\"")]
    [InlineData("1.0")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("[\"1.0\"]")]
    public void Load_RefusesAnUnsupportedSchemaVersion_AndEveryFindingIsNew(string version)
    {
        var path = Path.Combine(_dir, "versioned.json");
        File.WriteAllText(path, "{\"schemaVersion\":" + version + ",\"fingerprints\":[\"x\"]}");
        Assert.Null(BaselineStore.Load(path, out var error));
        Assert.Contains("schemaVersion", error);
        AssertEveryFindingIsNew();
    }

    [Fact]
    public void Load_RefusesAFileWithoutASchemaVersion_AndEveryFindingIsNew()
    {
        var path = Path.Combine(_dir, "unversioned.json");
        File.WriteAllText(path, "{\"fingerprints\":[\"x\"]}");
        Assert.Null(BaselineStore.Load(path, out var error));
        Assert.Contains("schemaVersion", error);
        AssertEveryFindingIsNew();

        File.WriteAllText(path, "{\"findings\":[]}");
        Assert.Null(BaselineStore.Load(path, out error));
        Assert.Contains("schemaVersion", error);
    }

    // A refused baseline reaches Apply as null, which is the no-baseline behaviour: every finding is new and nothing is suppressed.
    private static void AssertEveryFindingIsNew()
    {
        var findings = Prepare(Make("a", "a.ts", 3), Make("b", "b.ts", 9));
        var (applied, summary) = BaselineStore.Apply(findings, null);
        Assert.All(applied, f => Assert.Equal(FindingStatus.New, f.Status));
        Assert.Equal(findings.Count, applied.Count);
        Assert.False(summary.Provided);
        Assert.Equal(2, summary.NewFindings);
        Assert.Equal(0, summary.ExistingFindings);
        Assert.Equal(0, summary.ResolvedCount);
    }

    [Fact]
    public void Load_ReportsAMissingFile()
    {
        Assert.Null(BaselineStore.Load(Path.Combine(_dir, "none.json"), out var error));
        Assert.Equal("file not found", error);
    }

    [Fact]
    public void RunSummary_CarriesTheBaselineSummary()
    {
        var findings = Prepare(Make("a", "a.ts", 3));
        var (applied, summary) = BaselineStore.Apply(findings, new HashSet<string> { "resolved-one" });
        var run = RunSummaryWriter.Build(applied, null, gatePassed: true, baseline: summary);
        Assert.NotNull(run.Baseline);
        Assert.Equal(1, run.Baseline!.ResolvedCount);
        Assert.Equal(new[] { "resolved-one" }, run.Baseline.ResolvedFingerprints);
        Assert.Null(RunSummaryWriter.Build(applied, null, gatePassed: true).Baseline);
    }

    [Fact]
    public void FindingsJson_CarriesFingerprintV2AndStatus()
    {
        var findings = Prepare(Make("a", "a.ts", 3));
        var (applied, _) = BaselineStore.Apply(findings, new HashSet<string> { findings[0].FingerprintV2! });
        ArtifactWriter.Write(_dir, applied);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "findings.json")));
        var f = doc.RootElement.GetProperty("findings")[0];
        Assert.Equal(findings[0].FingerprintV2, f.GetProperty("fingerprintV2").GetString());
        Assert.Equal("existing", f.GetProperty("status").GetString());
    }

    [Fact]
    public void Sarif_CarriesEipV2PartialFingerprint()
    {
        var findings = FingerprintHelper.PopulateFingerprints(Prepare(Make("a", "a.ts", 3)));
        SarifWriter.Write(Path.Combine(_dir, "results.sarif"), findings, "1.0.0");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "results.sarif")));
        var partial = doc.RootElement.GetProperty("runs")[0].GetProperty("results")[0].GetProperty("partialFingerprints");
        Assert.Equal(findings[0].Fingerprint, partial.GetProperty("eip/v1").GetString());
        Assert.Equal(findings[0].FingerprintV2, partial.GetProperty("eip/v2").GetString());
    }

    [Fact]
    public void Load_RefusesAFileOverFiveMegabytes()
    {
        var path = Path.Combine(_dir, "big.json");
        File.WriteAllText(path, "{\"fingerprints\":[\"" + new string('a', 5 * 1024 * 1024 + 10) + "\"]}");
        Assert.Null(BaselineStore.Load(path, out var error));
        Assert.Equal("file is larger than 5 MB", error);
    }

    [Fact]
    public void Load_RefusesDeepNesting_WithoutThrowing()
    {
        var path = Path.Combine(_dir, "deep.json");
        File.WriteAllText(path, "{\"findings\":" + new string('[', 5000) + new string(']', 5000) + "}");
        Assert.Null(BaselineStore.Load(path, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Load_RefusesASymlinkedBaseline_AndASymlinkedDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var real = Path.Combine(_dir, "real.json");
        File.WriteAllText(real, "{\"schemaVersion\":\"1.0\",\"fingerprints\":[\"x\"]}");
        var link = Path.Combine(_dir, "link.json");
        File.CreateSymbolicLink(link, real);
        Assert.Null(BaselineStore.Load(link, out var error));
        Assert.Equal("path contains a symbolic link", error);

        var dirLink = Path.Combine(_dir, "dirlink");
        Directory.CreateSymbolicLink(dirLink, _dir);
        Assert.Null(BaselineStore.Load(Path.Combine(dirLink, "real.json"), out error));
        Assert.Equal("path contains a symbolic link", error);
        Assert.NotNull(BaselineStore.Load(real, out _));
    }

    [Fact]
    public void Load_RefusesAPathInsideTheCheckout_ButAllowsOneOutside()
    {
        var checkout = Path.Combine(_dir, "checkout");
        Directory.CreateDirectory(checkout);
        var inside = Path.Combine(checkout, "baseline.json");
        File.WriteAllText(inside, "{\"schemaVersion\":\"1.0\",\"fingerprints\":[\"x\"]}");
        Assert.Null(BaselineStore.Load(inside, out var error, checkout));
        Assert.Contains("inside the checkout", error);

        var outside = Path.Combine(_dir, "outside.json");
        File.WriteAllText(outside, "{\"schemaVersion\":\"1.0\",\"fingerprints\":[\"x\"]}");
        Assert.NotNull(BaselineStore.Load(outside, out _, checkout));
    }

    [Fact]
    public void AiAndConfigurationFindings_AreLeftOutOfTheBaselineAndTheResolvedCounts()
    {
        var code = Make("a", "a.ts", 3);
        var ai = Make("ai", "a.ts", 4) with { SourcePlugin = AIPluginNames.AICodeReview };
        var cfg = Make("cfg", "", 1, rule: GateLogic.ConfigurationRule) with { SourcePlugin = null };
        var findings = Prepare(code, ai, cfg);
        BaselineStore.Write(_dir, findings, null);
        var loaded = BaselineStore.Load(Path.Combine(_dir, BaselineStore.FileName), out _)!;
        Assert.Equal(new[] { findings[0].FingerprintV2! }, loaded.ToArray());

        // A findings.json baseline written with AI and configuration findings omits them as well.
        ArtifactWriter.Write(_dir, findings);
        var fromFindings = BaselineStore.Load(Path.Combine(_dir, "findings.json"), out _)!;
        Assert.Equal(new[] { findings[0].FingerprintV2! }, fromFindings.ToArray());

        // The counts cover only the baselined finding.
        var (_, summary) = BaselineStore.Apply(findings, loaded);
        Assert.Equal(1, summary.ExistingFindings);
        Assert.Equal(0, summary.NewFindings);
        Assert.Equal(0, summary.ResolvedCount);
    }
}
