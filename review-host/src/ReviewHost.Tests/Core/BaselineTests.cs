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
}
