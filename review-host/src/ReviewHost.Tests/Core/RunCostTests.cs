using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>The Cost block of run-summary.json (schema 1.6): host duration, job start and elapsed time, and the size of the artefacts.</summary>
public class RunCostTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 10, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-cost-{Guid.NewGuid():N}");

    public RunCostTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void Put(string relative, int bytes)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    [Fact]
    public void Build_WithoutACost_StillWritesTheBlock_WithTheExecutionDuration()
    {
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), new ArtifactMetadata { ExecutionDurationMs = 1500 }, gatePassed: true);

        Assert.Equal("1.10", summary.SchemaVersion);
        Assert.NotNull(summary.Cost);
        Assert.Equal(1500, summary.Cost!.HostDurationMs);
        Assert.Equal(0, summary.Cost.ArtefactBytes);
        Assert.Null(summary.Cost.JobStartedAt);
        Assert.Null(summary.Cost.JobElapsedMsAtHostEnd);
    }

    [Fact]
    public void Cost_IsWrittenToTheFile_WithNonNegativeNumbers()
    {
        Put("findings.json", 10);
        var cost = RunCostBuilder.Build(2500, _dir, "2030-01-01T09:59:00Z", Now);
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true, cost: cost);

        RunSummaryWriter.Write(_dir, summary);

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "run-summary.json")));
        var written = doc.RootElement.GetProperty("Cost");
        Assert.Equal(2500, written.GetProperty("HostDurationMs").GetInt64());
        Assert.Equal("2030-01-01T09:59:00Z", written.GetProperty("JobStartedAt").GetString());
        Assert.Equal(60000, written.GetProperty("JobElapsedMsAtHostEnd").GetInt64());
        Assert.Equal(10, written.GetProperty("ArtefactBytes").GetInt64());
        Assert.True(written.GetProperty("HostDurationMs").GetInt64() >= 0);
        Assert.True(written.GetProperty("ArtefactBytes").GetInt64() >= 0);
    }

    [Fact]
    public void Cost_WithoutAJobStart_WritesNulls()
    {
        var summary = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true, cost: RunCostBuilder.Build(5, _dir, null, Now));

        RunSummaryWriter.Write(_dir, summary);

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "run-summary.json")));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("Cost").GetProperty("JobStartedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("Cost").GetProperty("JobElapsedMsAtHostEnd").ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a date")]
    [InlineData("2030-01-01")]
    [InlineData("2030-01-01 09:59:00Z")]
    [InlineData("2030-01-01T09:59:00")]
    [InlineData("2030-01-01T09:59:00+02:00")]
    [InlineData("2030-13-01T09:59:00Z")]
    [InlineData("2030-01-01T25:00:00Z")]
    [InlineData("1893492000")]
    [InlineData("2030-01-01T10:30:00Z")]
    public void AJobStartThatIsNotAValidUtcTimeInThePast_GivesNull(string value)
    {
        var cost = RunCostBuilder.Build(100, _dir, value, Now);

        Assert.Null(cost.JobStartedAt);
        Assert.Null(cost.JobElapsedMsAtHostEnd);
        Assert.Equal(100, cost.HostDurationMs);
    }

    [Fact]
    public void AJobStartWithAFraction_IsKept_WithoutIt()
    {
        var cost = RunCostBuilder.Build(100, _dir, " 2030-01-01T09:00:00.750Z ", Now);

        Assert.Equal("2030-01-01T09:00:00Z", cost.JobStartedAt);
        Assert.Equal(3_600_000, cost.JobElapsedMsAtHostEnd);
    }

    [Fact]
    public void AJobStartAFewSecondsAhead_IsClockSkew_AndElapsesZero()
    {
        var cost = RunCostBuilder.Build(100, _dir, "2030-01-01T10:00:20Z", Now);

        Assert.Equal("2030-01-01T10:00:20Z", cost.JobStartedAt);
        Assert.Equal(0, cost.JobElapsedMsAtHostEnd);
    }

    [Fact]
    public void ArtefactBytes_IsTheSumOfTheFiles_WithoutTheRunSummary()
    {
        Put("findings.json", 100);
        Put("report.md", 250);
        Put("results.sarif", 7);
        Put("sub/baseline.json", 43);
        Put("run-summary.json", 9999);

        var cost = RunCostBuilder.Build(1, _dir, null, Now);

        Assert.Equal(100 + 250 + 7 + 43, cost.ArtefactBytes);
    }

    [Fact]
    public void ArtefactBytes_IsZero_ForAMissingOrEmptyDirectory()
    {
        Assert.Equal(0, RunCostBuilder.Build(1, _dir, null, Now).ArtefactBytes);
        Assert.Equal(0, RunCostBuilder.Build(1, Path.Combine(_dir, "missing"), null, Now).ArtefactBytes);
        Assert.Equal(0, RunCostBuilder.Build(1, null, null, Now).ArtefactBytes);
    }

    [Fact]
    public void AHostDurationBelowZero_IsWrittenAsZero()
    {
        Assert.Equal(0, RunCostBuilder.Build(-5, _dir, null, Now).HostDurationMs);
    }

    [Fact]
    public void TheArtefactWriter_AndTheCostSum_AgreeOnARealRun()
    {
        ArtifactWriter.Write(_dir, Array.Empty<Finding>());
        var expected = Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

        Assert.True(expected > 0);
        Assert.Equal(expected, RunCostBuilder.Build(1, _dir, null, Now).ArtefactBytes);
    }
}
