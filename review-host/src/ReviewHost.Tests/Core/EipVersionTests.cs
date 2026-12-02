using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class EipVersionTests : IDisposable
{
    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), $"eip-version-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, true); } catch { }
    }

    [Theory]
    [InlineData("1.2.0", "1.2.0", null)]
    [InlineData("1.2.0+0123456789ab", "1.2.0", "0123456789ab")]
    [InlineData("1.2.0-rc.1+0123456789ab", "1.2.0-rc.1", "0123456789ab")]
    [InlineData("0.0.0-dev+abc123", "0.0.0-dev", "abc123")]
    [InlineData("1.2.0-dryrun", "1.2.0-dryrun", null)]
    [InlineData("  1.2.0 + abc  ", "1.2.0", "abc")]
    [InlineData("1.2.0+a+b", "1.2.0", "a+b")]
    [InlineData("1.2.0+", "1.2.0", null)]
    public void Split_SeparatesTheVersionFromTheBuildMetadata(string informational, string version, string? build)
    {
        var parts = EipVersion.Split(informational);
        Assert.Equal(version, parts.Version);
        Assert.Equal(build, parts.Build);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+abc123")]
    public void Split_ABlankOrVersionlessInput_FallsBackToTheDevVersion(string? informational)
    {
        Assert.Equal("0.0.0-dev", EipVersion.Split(informational).Version);
        Assert.Equal(EipVersion.DevVersion, EipVersion.Split(informational).Version);
    }

    [Fact]
    public void Split_VersionlessInputKeepsItsMetadata()
    {
        Assert.Equal("abc123", EipVersion.Split("+abc123").Build);
        Assert.Null(EipVersion.Split(null).Build);
    }

    [Fact]
    public void Current_IsTheInformationalVersionWithoutMetadata()
    {
        Assert.False(string.IsNullOrWhiteSpace(EipVersion.Current));
        Assert.DoesNotContain("+", EipVersion.Current);
        Assert.StartsWith(EipVersion.Current, EipVersion.Informational, StringComparison.Ordinal);
        Assert.Equal(EipVersion.Split(EipVersion.Informational).Version, EipVersion.Current);
        Assert.Equal(EipVersion.Split(EipVersion.Informational).Build, EipVersion.Build);
    }

    [Fact]
    public void Informational_IsReadFromTheCoreAssembly()
    {
        Assert.Equal(EipVersion.Read(typeof(EipVersion).Assembly), EipVersion.Informational);
    }

    [Fact]
    public void RunStamp_CarriesTheInformationalVersionOfTheBuild()
    {
        var stamp = RunStampBuilder.Build(null, null, null, null);
        Assert.Equal(EipVersion.Informational, stamp.Eip.Version);
    }

    [Fact]
    public void Sarif_ToolDriverVersion_IsEipVersionCurrent()
    {
        ArtifactWriter.Write(_outputDir, Array.Empty<Finding>());

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_outputDir, "results.sarif")));
        var driver = doc.RootElement.GetProperty("runs")[0].GetProperty("tool").GetProperty("driver");
        Assert.Equal(EipVersion.Current, driver.GetProperty("version").GetString());
    }
}
