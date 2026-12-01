using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PathPrefixTests
{
    [Theory]
    [InlineData("src/ui", "src/ui/a.ts", true)]
    [InlineData("src/ui", "src/ui", true)]
    [InlineData("src/ui", "src/ui-legacy/a.ts", false)]
    [InlineData("src/ui", "src/u", false)]
    [InlineData("src/ui/", "src/ui/a.ts", true)]
    [InlineData("src/ui\\", "src/ui/a.ts", true)]
    [InlineData("src\\ui", "src\\ui\\a.ts", true)]
    [InlineData("SRC/UI", "src/ui/a.ts", true)]
    [InlineData("", "src/ui/a.ts", false)]
    [InlineData("/", "src/ui/a.ts", false)]
    public void Matches_UsesPathSegmentBoundary(string prefix, string path, bool expected) =>
        Assert.Equal(expected, PathPrefix.Matches(path, prefix));
}
