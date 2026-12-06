using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class SarifIngestTests
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "eip-ingest-root"));

    [Theory]
    [InlineData("src/a.cs", "src/a.cs")]
    [InlineData("./src/a.cs", "src/a.cs")]
    [InlineData("src\\a.cs", "src/a.cs")]
    [InlineData("src//a.cs", "src/a.cs")]
    [InlineData("src/my%20dir/a.cs", "src/my dir/a.cs")]
    [InlineData("src/c%23/a%3F.cs", "src/c#/a?.cs")]
    public void NormalizeLocation_RelativePaths(string uri, string expected)
    {
        var kind = SarifIngest.NormalizeLocation(uri, Root, out var file);
        Assert.Equal(SarifIngest.LocationKind.Repository, kind);
        Assert.Equal(expected, file);
    }

    [Fact]
    public void NormalizeLocation_AbsolutePathUnderTheRoot_BecomesRelative()
    {
        var absolute = Root.Replace('\\', '/') + "/src/a.cs";
        Assert.Equal(SarifIngest.LocationKind.Repository, SarifIngest.NormalizeLocation(absolute, Root, out var plain));
        Assert.Equal("src/a.cs", plain);

        var prefix = absolute.StartsWith('/') ? "file://" : "file:///";
        Assert.Equal(SarifIngest.LocationKind.Repository, SarifIngest.NormalizeLocation(prefix + absolute.Replace(" ", "%20"), Root, out var fromUri));
        Assert.Equal("src/a.cs", fromUri);
    }

    [Theory]
    [InlineData("../a.cs")]
    [InlineData("src/../../a.cs")]
    [InlineData("%2e%2e/a.cs")]
    [InlineData("src/%2E%2E/%2e%2e/a.cs")]
    [InlineData("/etc/passwd")]
    [InlineData("file:///etc/passwd")]
    [InlineData("file://other-host/share/a.cs")]
    [InlineData("https://example.test/a.cs")]
    [InlineData("C:/Windows/system.ini")]
    [InlineData("C:relative.txt")]
    [InlineData("src/a\u0000.cs")]
    [InlineData("src/a.cs?token=abc")]
    [InlineData("src/a.cs#L10")]
    [InlineData("?src/a.cs")]
    [InlineData("file:///src/a.cs#frag")]
    public void NormalizeLocation_RefusesPathsThatEscape(string uri)
    {
        var kind = SarifIngest.NormalizeLocation(uri, Root, out var file);
        Assert.Equal(SarifIngest.LocationKind.Refused, kind);
        Assert.Equal("", file);
    }

    [Fact]
    public void NormalizeLocation_AnAbsolutePathUnderTheRootWithAQueryOrAFragment_IsRefused()
    {
        var absolute = Root.Replace('\\', '/') + "/src/a.cs";
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation(absolute + "?x=1", Root, out var query));
        Assert.Equal("", query);
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation(absolute + "#L1", Root, out var fragment));
        Assert.Equal("", fragment);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("./")]
    public void NormalizeLocation_NoPath_IsNone(string? uri)
    {
        Assert.Equal(SarifIngest.LocationKind.None, SarifIngest.NormalizeLocation(uri, Root, out var file));
        Assert.Equal("", file);
    }

    [Fact]
    public void NormalizeLocation_TooLongPath_IsRefused()
    {
        var uri = "src/" + new string('a', IngestLimits.MaxPathLength);
        Assert.Equal(SarifIngest.LocationKind.Refused, SarifIngest.NormalizeLocation(uri, Root, out _));
    }

    [Theory]
    [InlineData("CVE-2024-0001", "deps.CVE-2024-0001")]
    [InlineData("a/b c", "deps.a_b_c")]
    [InlineData("", "deps.unknown")]
    public void BuildRule_KeepsTheRuleIdValidForSuppression(string ruleId, string expected)
    {
        Assert.Equal(expected, SarifIngest.BuildRule("deps", ruleId));
    }

    [Fact]
    public void BuildRule_NeverExceeds64Characters()
    {
        var source = new string('s', IngestLimits.MaxNameLength);
        var rule = SarifIngest.BuildRule(source, new string('r', 200));
        Assert.Equal(64, rule.Length);
        Assert.StartsWith(source + ".", rule);
    }

    [Fact]
    public void Clean_ReplacesLoneSurrogates_AndCuts()
    {
        Assert.Equal("a\uFFFDb", SarifIngest.Clean("a\ud800b", 10));
        Assert.Equal("abc...", SarifIngest.Clean("abcdefgh", 3));
        Assert.Equal("", SarifIngest.Clean(null, 10));
    }
}
