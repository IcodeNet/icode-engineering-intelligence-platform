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

    [SymlinkFact]
    public void ARelativeLinkTarget_ResolvesAgainstTheRealDirectoryOfTheLink()
    {
        var policy = Write(Checkout, "policy.yml");
        var sibling = Path.Combine(Outside, "sibling.yml");
        File.CreateSymbolicLink(sibling, Path.Combine("..", "checkout", "policy.yml"));

        // The relative target of rel.yml is read from its real directory, deep/a/b; from the spelled directory, runner-temp/hop, it would lead above the test root.
        var deep = Path.Combine(_root, "deep", "a", "b");
        Directory.CreateDirectory(deep);
        File.CreateSymbolicLink(Path.Combine(deep, "rel.yml"), Path.Combine("..", "..", "..", "checkout", "policy.yml"));
        var hop = Path.Combine(Outside, "hop");
        Directory.CreateSymbolicLink(hop, deep);
        var path = Path.Combine(hop, "rel.yml");

        Assert.True(PathContainment.IsInside(sibling, Checkout));
        Assert.True(PathContainment.IsInside(path, Checkout));
        Assert.True(PathContainment.TryRealPath(policy, out var realPolicy));
        Assert.True(PathContainment.TryRealPath(path, out var real));
        Assert.Equal(realPolicy, real);
        Assert.Null(PathContainment.RelativeToRoot(path, Checkout));
    }

    [SymlinkFact]
    public void ADotDotAfterALink_AppliesToTheTargetOfTheLink_AsTheOperatingSystemDoes()
    {
        const string insideText = "gate:\n  advisoryOnly: false\n";
        var policy = Write(Checkout, ".github/policy.yml");
        File.WriteAllText(policy, insideText);
        Write(Checkout, ".github/eip/other.yml");
        // The file that the spelling names once .. is removed by spelling.
        Write(Outside, "policy.yml");
        var sub = Path.Combine(Outside, "sub");
        Directory.CreateSymbolicLink(sub, Path.Combine(Checkout, ".github", "eip"));
        var path = Path.Combine(sub, "..", "policy.yml");
        Assert.True(PathContainment.TryRealPath(policy, out var realPolicy));

        // In the relative target of a link the operating system applies .. after following sub, on Linux and macOS; Windows removes it by spelling.
        var via = Path.Combine(Outside, "via.yml");
        File.CreateSymbolicLink(via, Path.Combine("sub", "..", "policy.yml"));
        var osOpensTheCheckoutFile = File.ReadAllText(via) == insideText;
        Assert.Equal(!OperatingSystem.IsWindows(), osOpensTheCheckoutFile);
        Assert.Equal(osOpensTheCheckoutFile, PathContainment.IsInside(via, Checkout));
        Assert.Null(PathContainment.RelativeToRoot(via, Checkout));

        // The same .. in the path itself: the operating system, a shell or a script takes it into the checkout, so the path is inside.
        Assert.False(PathContainment.IsLexicallyInside(path, Checkout));
        Assert.Equal(!OperatingSystem.IsWindows(), PathContainment.IsInside(path, Checkout));
        Assert.Null(PathContainment.RelativeToRoot(path, Checkout));
        Assert.Equal(!OperatingSystem.IsWindows(), PathContainment.HasParentComponent(path));
        Assert.False(PathContainment.HasParentComponent(policy));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(PathContainment.TryRealPath(via, out var realVia));
            Assert.Equal(realPolicy, realVia);
            Assert.True(PathContainment.TryRealPath(path, out var real));
            Assert.Equal(realPolicy, real);
        }
    }

    [SymlinkFact]
    public void ADotDotAfterALink_RemovedBySpelling_IsCheckedToo()
    {
        Write(Checkout, "policy.yml");
        Write(Outside, "deep/x/keep.yml");
        // Applied after the link, deep-link/../policy.yml is deep/policy.yml, outside the checkout; removed by spelling, as the .NET file APIs remove it, it is
        // runner-temp/policy.yml, a link into the checkout.
        Write(Outside, "deep/policy.yml");
        Directory.CreateSymbolicLink(Path.Combine(Outside, "deep-link"), Path.Combine(Outside, "deep", "x"));
        File.CreateSymbolicLink(Path.Combine(Outside, "policy.yml"), Path.Combine(Checkout, "policy.yml"));

        Assert.True(PathContainment.IsInside(Path.Combine(Outside, "deep-link", "..", "policy.yml"), Checkout));
    }

    [SymlinkFact]
    public void AChainLongerThanTheLinkCap_CountsAsInside()
    {
        // The chain is built under the real directory, so a link in the temporary directory's own path (as on macOS) does not add to the count.
        Assert.True(PathContainment.TryRealPath(Outside, out var outside));
        var target = Write(outside, "real/policy.yml");
        string Chain(string name, int length)
        {
            var next = target;
            for (var i = length; i >= 1; i--)
            {
                var link = Path.Combine(outside, $"{name}-{i}.yml");
                File.CreateSymbolicLink(link, next);
                next = link;
            }
            return next;
        }
        var atCap = Chain("cap", PathContainment.MaxLinks);
        var overCap = Chain("over", PathContainment.MaxLinks + 1);

        // A chain of exactly MaxLinks links is followed to its target outside the checkout.
        Assert.True(PathContainment.TryRealPath(atCap, out var real));
        Assert.True(PathContainment.TryRealPath(target, out var realTarget));
        Assert.Equal(realTarget, real);
        Assert.False(PathContainment.IsInside(atCap, Checkout));
        // One more link is not followed, so the path counts as inside, though its target is outside.
        Assert.False(PathContainment.TryRealPath(overCap, out _));
        Assert.True(PathContainment.IsInside(overCap, Checkout));
        Assert.Null(PathContainment.RelativeToRoot(overCap, Checkout));
    }

    [SymlinkFact]
    public void AChainThatLeavesTheCheckoutAndEntersItAgain_IsInside()
    {
        var policy = Write(Checkout, "policy.yml");
        var back = Path.Combine(Outside, "back.yml");
        File.CreateSymbolicLink(back, policy);
        var hop = Path.Combine(Checkout, "hop.yml");
        File.CreateSymbolicLink(hop, back);
        var start = Path.Combine(Outside, "start.yml");
        File.CreateSymbolicLink(start, hop);

        Assert.False(PathContainment.IsLexicallyInside(start, Checkout));
        Assert.True(PathContainment.IsInside(start, Checkout));
        Assert.True(PathContainment.TryRealPath(policy, out var realPolicy));
        Assert.True(PathContainment.TryRealPath(start, out var real));
        Assert.Equal(realPolicy, real);
        Assert.Null(PathContainment.RelativeToRoot(start, Checkout));

        // A chain that enters the checkout and leaves it for good still counts as inside.
        var away = Write(Outside, "away/policy.yml");
        var exit = Path.Combine(Checkout, "exit.yml");
        File.CreateSymbolicLink(exit, away);
        var enter = Path.Combine(Outside, "enter.yml");
        File.CreateSymbolicLink(enter, exit);
        Assert.True(PathContainment.IsInside(enter, Checkout));
    }

    [SymlinkFact]
    public void RelativeToRoot_KeepsALinkInsideTheCheckout_InTheRest()
    {
        Write(Checkout, "policy.yml");
        var alias = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(alias, Checkout);
        Directory.CreateDirectory(Path.Combine(Checkout, "sub"));
        Directory.CreateSymbolicLink(Path.Combine(Checkout, "sub", "link-to-root"), Checkout);

        // The rest starts where the alias reaches the checkout, so the link inside it stays in the rest and the component checks see it.
        Assert.Equal(Path.Combine("sub", "link-to-root", "policy.yml"), PathContainment.RelativeToRoot(Path.Combine(alias, "sub", "link-to-root", "policy.yml"), Checkout));
        // A link outside the checkout to a directory inside it, then the link back to the checkout: the path passes under the checkout first, so there is no rest.
        var intoSub = Path.Combine(Outside, "into-sub");
        Directory.CreateSymbolicLink(intoSub, Path.Combine(Checkout, "sub"));
        Assert.Null(PathContainment.RelativeToRoot(Path.Combine(intoSub, "link-to-root", "policy.yml"), Checkout));
        // A .. in the rest gives no rest where the operating system applies it after following links.
        if (!OperatingSystem.IsWindows())
            Assert.Null(PathContainment.RelativeToRoot(Path.Combine(alias, "sub", "..", "policy.yml"), Checkout));
    }
}
