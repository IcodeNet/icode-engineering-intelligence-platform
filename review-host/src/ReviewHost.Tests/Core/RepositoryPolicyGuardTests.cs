using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Tests.Skills;

namespace ReviewHost.Tests.Core;

public class RepositoryPolicyGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-policy-guard-{Guid.NewGuid():N}");
    private readonly string _outside = Path.Combine(Path.GetTempPath(), $"eip-policy-guard-outside-{Guid.NewGuid():N}");

    public RepositoryPolicyGuardTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
        try { Directory.Delete(_outside, true); } catch { }
    }

    private string Write(string dir, string relative, string content)
    {
        var full = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    private const string Policy = "gate:\n  advisoryOnly: true\n";

    [Theory]
    [InlineData("head")]
    [InlineData("head-fallback")]
    [InlineData(" HEAD ")]
    public void HeadSources_ArePullRequestControlled(string source) =>
        Assert.True(RepositoryPolicyGuard.IsPullRequestControlled(source));

    [Theory]
    [InlineData("base")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherSources_AreNot(string? source) =>
        Assert.False(RepositoryPolicyGuard.IsPullRequestControlled(source));

    [Theory]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData("yes", false)]
    [InlineData(null, false)]
    public void ParseAdvisoryOnly_OnlyTrueIsAdvisory(string? value, bool expected) =>
        Assert.Equal(expected, RepositoryPolicyGuard.ParseAdvisoryOnly(value));

    [Fact]
    public void FailsRun_OnlyForARefusedPolicyInAGatingRun()
    {
        Assert.True(RepositoryPolicyGuard.FailsRun("refused", advisoryOnly: false));
        Assert.False(RepositoryPolicyGuard.FailsRun("refused", advisoryOnly: true));
        Assert.False(RepositoryPolicyGuard.FailsRun(null, advisoryOnly: false));
    }

    [Fact]
    public void RefusedPolicy_Advisory_FallsBackWithANote()
    {
        Directory.CreateDirectory(Path.Combine(_root, "policy.yml"));

        var resolved = RepositoryPolicyGuard.Resolve(_root, Path.Combine(_root, "policy.yml"), "head", out var note, advisoryOnly: true);

        Assert.Equal("", resolved);
        Assert.Contains("the run uses the EIP base policy", note);
        Assert.False(RepositoryPolicyGuard.FailsRun(note, advisoryOnly: true));
    }

    [Fact]
    public void RefusedPolicy_Gating_NotesTheFailureAndFailsTheRun()
    {
        Directory.CreateDirectory(Path.Combine(_root, "policy.yml"));

        var resolved = RepositoryPolicyGuard.Resolve(_root, Path.Combine(_root, "policy.yml"), "head", out var note, advisoryOnly: false);

        Assert.Equal("", resolved);
        Assert.Contains("does not fall back", note);
        Assert.DoesNotContain("the run uses the EIP base policy", note);
        Assert.True(RepositoryPolicyGuard.FailsRun(note, advisoryOnly: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("something-else")]
    public void UnsetOrUnrecognisedSource_InCheckout_IsGuarded(string? source)
    {
        Directory.CreateDirectory(Path.Combine(_root, "policy.yml"));

        var resolved = RepositoryPolicyGuard.Resolve(_root, Path.Combine(_root, "policy.yml"), source, out var note);

        Assert.Equal("", resolved);
        Assert.Contains("not a regular file", note);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("something-else")]
    public void UnsetOrUnrecognisedSource_OutsideTheCheckout_IsNotChecked(string? source)
    {
        var path = Write(_outside, "eip-policy.yml", new string('#', (int)RepositoryPolicyGuard.MaxBytes + 1));

        Assert.Equal(path, RepositoryPolicyGuard.Resolve(_root, path, source, out var note));
        Assert.Null(note);
    }

    [Fact]
    public void HeadMode_RegularFile_IsKept()
    {
        var path = Write(_root, ".github/eip/policy.yml", Policy);

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, "head", out var note);

        Assert.Equal(path, resolved);
        Assert.Null(note);
    }

    [Fact]
    public void HeadMode_MissingFile_IsKept_SoTheUsualMissingPolicyHandlingApplies()
    {
        var path = Path.Combine(_root, ".github", "eip", "policy.yml");

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, "head-fallback", out var note);

        Assert.Equal(path, resolved);
        Assert.Null(note);
    }

    [SymlinkFact]
    public void HeadMode_SymlinkedPolicy_IsRefusedWithANote()
    {
        var target = Write(_outside, "secret.yml", Policy);
        var link = Path.Combine(_root, "policy.yml");
        File.CreateSymbolicLink(link, target);

        var resolved = RepositoryPolicyGuard.Resolve(_root, link, "head", out var note);

        Assert.Equal("", resolved);
        Assert.NotNull(note);
        Assert.Contains("symbolic link", note);
        Assert.Contains("EIP base policy", note);
    }

    [SymlinkFact]
    public void HeadMode_PolicyUnderASymlinkedDirectory_IsRefused()
    {
        Write(_outside, "eip/policy.yml", Policy);
        Directory.CreateSymbolicLink(Path.Combine(_root, ".github"), _outside);

        var resolved = RepositoryPolicyGuard.Resolve(_root, Path.Combine(_root, ".github", "eip", "policy.yml"), "head-fallback", out var note);

        Assert.Equal("", resolved);
        Assert.Contains("symbolic link", note);
    }

    [SymlinkFact]
    public void UnsetSource_ALinkOutsideTheCheckoutToThePolicyInside_IsRefused()
    {
        var target = Write(_root, ".github/eip/policy.yml", Policy);
        var link = Path.Combine(_outside, "policy.yml");
        File.CreateSymbolicLink(link, target);

        var resolved = RepositoryPolicyGuard.Resolve(_root, link, null, out var note);

        Assert.Equal("", resolved);
        Assert.Contains("symbolic link", note);
    }

    [SymlinkFact]
    public void HeadMode_ADirectoryLinkOutsideTheCheckoutIntoIt_IsRefused()
    {
        Write(_root, ".github/eip/policy.yml", Policy);
        var linkDir = Path.Combine(_outside, "eip");
        Directory.CreateSymbolicLink(linkDir, Path.Combine(_root, ".github", "eip"));

        var resolved = RepositoryPolicyGuard.Resolve(_root, Path.Combine(linkDir, "policy.yml"), "head", out var note, advisoryOnly: false);

        Assert.Equal("", resolved);
        Assert.Contains("symbolic link", note);
        Assert.True(RepositoryPolicyGuard.FailsRun(note, advisoryOnly: false));
    }

    [SymlinkFact]
    public void HeadMode_TheCheckoutNamedThroughAnAlias_IsReadAndStillChecked()
    {
        var path = Write(_root, ".github/eip/policy.yml", Policy);
        var alias = Path.Combine(_outside, "alias");
        Directory.CreateSymbolicLink(alias, _root);
        var throughAlias = Path.Combine(alias, ".github", "eip", "policy.yml");

        // An ordinary file in the checkout, named through the alias or named by its real path with the alias as the root, is read.
        Assert.Equal(throughAlias, RepositoryPolicyGuard.Resolve(_root, throughAlias, "head", out var aliasNote));
        Assert.Null(aliasNote);
        Assert.Equal(path, RepositoryPolicyGuard.Resolve(alias, path, "head", out var rootAliasNote));
        Assert.Null(rootAliasNote);

        // A link inside the checkout is still refused when the checkout is named through the alias.
        var secret = Write(_outside, "secret.yml", Policy);
        var link = Path.Combine(_root, "linked.yml");
        File.CreateSymbolicLink(link, secret);
        Assert.Equal("", RepositoryPolicyGuard.Resolve(_root, Path.Combine(alias, "linked.yml"), "head", out var linkNote));
        Assert.Contains("symbolic link", linkNote);
    }

    [SymlinkFact]
    public void UnsetSource_ADotDotAfterALinkIntoTheCheckout_IsRefused()
    {
        Write(_root, ".github/eip/other.yml", Policy);
        Write(_root, ".github/policy.yml", Policy);
        Write(_outside, "policy.yml", Policy);
        var sub = Path.Combine(_outside, "sub");
        Directory.CreateSymbolicLink(sub, Path.Combine(_root, ".github", "eip"));
        // By spelling the path is _outside/policy.yml; Linux and macOS open _root/.github/policy.yml, Windows opens the spelled file.
        var path = Path.Combine(sub, "..", "policy.yml");

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, null, out var note, advisoryOnly: false);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(path, resolved);
            return;
        }
        Assert.Equal("", resolved);
        Assert.Contains("'..'", note);
        Assert.True(RepositoryPolicyGuard.FailsRun(note, advisoryOnly: false));
    }

    [SymlinkFact]
    public void HeadMode_ADotDotAfterALinkInsideTheCheckout_IsRefused()
    {
        Write(_outside, "a/policy.yml", Policy);
        Write(_root, "policy.yml", Policy);
        Directory.CreateSymbolicLink(Path.Combine(_root, "sub"), Path.Combine(_outside, "a", "b"));
        Directory.CreateDirectory(Path.Combine(_outside, "a", "b"));
        // By spelling the path is _root/policy.yml, an ordinary file; Linux and macOS open _outside/a/policy.yml through the link.
        var path = Path.Combine(_root, "sub", "..", "policy.yml");

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, "head", out var note);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(path, resolved);
            return;
        }
        Assert.Equal("", resolved);
        Assert.Contains("'..'", note);
    }

    [SymlinkFact]
    public void HeadMode_ADotDotBeforeAnAliasOfTheCheckout_IsRefused()
    {
        Write(_root, "policy.yml", Policy);
        Directory.CreateDirectory(Path.Combine(_outside, "d"));
        var alias = Path.Combine(_outside, "alias");
        Directory.CreateSymbolicLink(alias, _root);
        // Both readings of .. reach the checkout through the alias, but the path is refused without checking the rest, because the readings can differ.
        var path = Path.Combine(_outside, "d", "..", "alias", "policy.yml");

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, "head", out var note, advisoryOnly: false);

        if (OperatingSystem.IsWindows())
        {
            // Windows and the .NET file APIs remove .. by spelling, so the path is the alias path and its components are checked as usual.
            Assert.Equal(path, resolved);
            return;
        }
        Assert.Equal("", resolved);
        Assert.Contains("'..'", note);
        Assert.True(RepositoryPolicyGuard.FailsRun(note, advisoryOnly: false));
    }

    [SymlinkFact]
    public void HeadMode_ALinkToTheCheckoutInsideIt_ReachedThroughAnAlias_IsRefused()
    {
        Write(_root, "policy.yml", Policy);
        var alias = Path.Combine(_outside, "alias");
        Directory.CreateSymbolicLink(alias, _root);
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "sub", "link-to-root"), _root);

        var resolved = RepositoryPolicyGuard.Resolve(_root, Path.Combine(alias, "sub", "link-to-root", "policy.yml"), "head", out var note);

        Assert.Equal("", resolved);
        Assert.Contains("symbolic link", note);
    }

    [SymlinkFact]
    public void HeadMode_ALinkBetweenTwoPlacesOutsideTheCheckout_IsNotChecked()
    {
        var target = Write(_outside, "real/policy.yml", Policy);
        var link = Path.Combine(_outside, "policy.yml");
        File.CreateSymbolicLink(link, target);

        Assert.Equal(link, RepositoryPolicyGuard.Resolve(_root, link, "head", out var note));
        Assert.Null(note);
    }

    [SymlinkFact]
    public void BaseMode_SymlinkedPolicy_IsNotChecked()
    {
        var target = Write(_outside, "policy.yml", Policy);
        var link = Path.Combine(_root, "policy.yml");
        File.CreateSymbolicLink(link, target);

        var resolved = RepositoryPolicyGuard.Resolve(_root, link, "base", out var note);

        Assert.Equal(link, resolved);
        Assert.Null(note);
    }

    [Fact]
    public void HeadMode_OversizePolicy_IsRefusedWithANote()
    {
        var path = Write(_root, "policy.yml", Policy + "# " + new string('x', (int)RepositoryPolicyGuard.MaxBytes));

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, "head", out var note);

        Assert.Equal("", resolved);
        Assert.NotNull(note);
        Assert.Contains("larger than 256 KB", note);
    }

    [Fact]
    public void HeadMode_PolicyAtTheLimit_IsKept()
    {
        var path = Write(_root, "policy.yml", new string('#', (int)RepositoryPolicyGuard.MaxBytes));

        Assert.Equal(path, RepositoryPolicyGuard.Resolve(_root, path, "head", out var note));
        Assert.Null(note);
    }

    [Fact]
    public void BaseMode_OversizePolicy_IsNotChecked()
    {
        var path = Write(_root, "policy.yml", new string('#', (int)RepositoryPolicyGuard.MaxBytes + 1));

        Assert.Equal(path, RepositoryPolicyGuard.Resolve(_root, path, "base", out var note));
        Assert.Null(note);
    }

    [Fact]
    public void HeadMode_PolicyOutsideTheCheckout_IsNotChecked()
    {
        // The base-commit policy is written under the runner's temporary directory, not the checkout.
        var path = Write(_outside, "eip-policy.yml", new string('#', (int)RepositoryPolicyGuard.MaxBytes + 1));

        Assert.Equal(path, RepositoryPolicyGuard.Resolve(_root, path, "head", out var note));
        Assert.Null(note);
    }

    [Theory]
    [InlineData("base")]
    [InlineData("head")]
    public void OutsideTheCheckout_AFileOverTheUncheckedCap_IsRefusedBeforeItIsRead(string source)
    {
        var path = Write(_outside, "big/policy.yml", new string('#', (int)RepositoryPolicyGuard.MaxUncheckedBytes + 1));

        var resolved = RepositoryPolicyGuard.Resolve(_root, path, source, out var note);

        Assert.Equal("", resolved);
        Assert.Contains("larger than 1024 KB", note);
    }

    [Fact]
    public void OutsideTheCheckout_AFileBetweenTheTwoCaps_IsStillRead()
    {
        var path = Write(_outside, "mid/policy.yml", Policy + new string('#', (int)RepositoryPolicyGuard.MaxBytes + 10));

        Assert.Equal(path, RepositoryPolicyGuard.Resolve(_root, path, "base", out var note));
        Assert.Null(note);
    }

    [Fact]
    public void HeadMode_Directory_IsRefused()
    {
        Directory.CreateDirectory(Path.Combine(_root, "policy.yml"));

        var resolved = RepositoryPolicyGuard.Resolve(_root, Path.Combine(_root, "policy.yml"), "head", out var note);

        Assert.Equal("", resolved);
        Assert.Contains("not a regular file", note);
    }

    [SymlinkFact]
    public void RefusedPolicy_GivesTheBasePolicyAndNoRepositoryHash()
    {
        var basePolicy = Write(_outside, "base/policy.yml", "gate:\n  failThreshold: Major\n");
        var target = Write(_outside, "secret.yml", "gate:\n  failThreshold: Blocker\n");
        var link = Path.Combine(_root, "policy.yml");
        File.CreateSymbolicLink(link, target);

        var repoPolicy = RepositoryPolicyGuard.Resolve(_root, link, "head", out _);
        var effective = PolicyLoader.GetEffectivePolicyPath(basePolicy, repoPolicy);
        var stamp = RunStampBuilder.Build(effective, "head", null, null, null, repoPolicy);

        Assert.Equal(basePolicy, effective);
        Assert.NotNull(stamp.Policy.Sha256);
        Assert.Null(stamp.Policy.RepoSha256);
    }
}
