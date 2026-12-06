using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>Containment by spelling and by final target: the check that decides whether a policy or decisions file can come from the pull request checkout.</summary>
public class PathContainmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-containment-{Guid.NewGuid():N}");

    public PathContainmentTests()
    {
        Directory.CreateDirectory(Checkout);
        Directory.CreateDirectory(Outside);
    }

    private string Checkout => Path.Combine(_root, "checkout");
    private string Outside => Path.Combine(_root, "runner-temp");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string Write(string dir, string relative)
    {
        var full = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "gate:\n  advisoryOnly: true\n");
        return full;
    }

    [Fact]
    public void OrdinaryPaths_AreJudgedBySpelling()
    {
        var inside = Write(Checkout, ".github/eip/policy.yml");
        var outside = Write(Outside, "policy.yml");

        Assert.True(PathContainment.IsInside(inside, Checkout));
        Assert.True(PathContainment.IsInside(Checkout, Checkout));
        Assert.False(PathContainment.IsInside(outside, Checkout));
        Assert.False(PathContainment.IsInside(Path.Combine(Outside, "missing.yml"), Checkout));
        Assert.False(PathContainment.IsInside(outside, ""));
        Assert.Null(PathContainment.RelativeToRoot(outside, Checkout));
    }

    [SymlinkFact]
    public void AFileLinkOutsideTheCheckout_ToAFileInside_IsInside()
    {
        var target = Write(Checkout, "policy.yml");
        var link = Path.Combine(Outside, "policy.yml");
        File.CreateSymbolicLink(link, target);

        Assert.False(PathContainment.IsLexicallyInside(link, Checkout));
        Assert.True(PathContainment.IsInside(link, Checkout));
        Assert.Null(PathContainment.RelativeToRoot(link, Checkout));
    }

    [SymlinkFact]
    public void ADirectoryLinkOutsideTheCheckout_ToADirectoryInside_IsInside()
    {
        Write(Checkout, ".github/eip/policy.yml");
        var linkDir = Path.Combine(Outside, "eip");
        Directory.CreateSymbolicLink(linkDir, Path.Combine(Checkout, ".github", "eip"));
        var path = Path.Combine(linkDir, "policy.yml");

        Assert.True(PathContainment.IsInside(path, Checkout));
        Assert.Null(PathContainment.RelativeToRoot(path, Checkout));
    }

    [SymlinkFact]
    public void TheCheckoutUnderAnotherName_IsInside_AndGivesTheRestOfThePath()
    {
        Write(Checkout, ".github/eip/policy.yml");
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, Checkout);

        // The checkout named through the alias and the file named by its real path, and the other way round.
        Assert.True(PathContainment.IsInside(Path.Combine(Checkout, ".github", "eip", "policy.yml"), alias));
        Assert.True(PathContainment.IsInside(Path.Combine(alias, ".github", "eip", "policy.yml"), Checkout));
        Assert.Equal(Path.Combine(".github", "eip", "policy.yml"), PathContainment.RelativeToRoot(Path.Combine(alias, ".github", "eip", "policy.yml"), Checkout));
    }

    [SymlinkFact]
    public void ALinkOutsideTheCheckout_ToAnotherPlaceOutside_IsOutside()
    {
        var target = Write(Outside, "real/policy.yml");
        var link = Path.Combine(Outside, "policy.yml");
        File.CreateSymbolicLink(link, target);

        Assert.False(PathContainment.IsInside(link, Checkout));
        Assert.True(PathContainment.TryRealPath(link, out var real));
        Assert.True(PathContainment.TryRealPath(target, out var realTarget));
        Assert.Equal(realTarget, real);
    }

    [SymlinkFact]
    public void ALinkLoop_CountsAsInside()
    {
        var a = Path.Combine(Outside, "a.yml");
        var b = Path.Combine(Outside, "b.yml");
        File.CreateSymbolicLink(a, b);
        File.CreateSymbolicLink(b, a);

        Assert.False(PathContainment.TryRealPath(a, out _));
        Assert.True(PathContainment.IsInside(a, Checkout));
    }
}
