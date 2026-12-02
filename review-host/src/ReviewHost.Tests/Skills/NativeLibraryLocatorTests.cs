using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

public class NativeLibraryLocatorTests
{
    private const string Core = "libtree-sitter.so";

    private static (NativeLibraryEnvironment Env, List<string> Probed) Make(
        string baseDirectory, string? searchDirectories, bool singleFile, params string[] existingFiles)
    {
        var probed = new List<string>();
        var files = new HashSet<string>(existingFiles, StringComparer.Ordinal);
        var env = new NativeLibraryEnvironment(baseDirectory, searchDirectories, singleFile, "linux-x64", Core,
            path => { probed.Add(path); return files.Contains(path); });
        return (env, probed);
    }

    [Fact]
    public void SingleFile_WithTheLibrariesInTheHostsSearchDirectory_SelectsThatDirectory()
    {
        var (env, _) = Make("/opt/eip/", "/opt/eip:/home/runner/.net/ReviewHost/abc123", true, "/home/runner/.net/ReviewHost/abc123/" + Core);
        Assert.Equal("/home/runner/.net/ReviewHost/abc123", NativeLibraryLocator.SelectBaseDirectory(env));
    }

    [Fact]
    public void SingleFile_WithTheLibrariesUnderRuntimesRid_SelectsTheSearchDirectory()
    {
        var (env, _) = Make("/opt/eip/", "/x/extract", true, "/x/extract/runtimes/linux-x64/native/" + Core);
        Assert.Equal("/x/extract", NativeLibraryLocator.SelectBaseDirectory(env));
    }

    [Fact]
    public void NotSingleFile_ChangesNothing_AndProbesNothing()
    {
        var (env, probed) = Make("/opt/eip/", "/x/extract", false, "/x/extract/" + Core);
        Assert.Null(NativeLibraryLocator.SelectBaseDirectory(env));
        Assert.Empty(probed);
    }

    [Fact]
    public void BaseDirectoryAlreadyHoldsTheLibraries_ChangesNothing()
    {
        var (env, _) = Make("/opt/eip/", "/x/extract", true, "/opt/eip/" + Core, "/x/extract/" + Core);
        Assert.Null(NativeLibraryLocator.SelectBaseDirectory(env));
    }

    [Fact]
    public void ALibraryInAForeignExtractionDirectory_IsNeverUsed()
    {
        // Another bundle's extraction directory and the default base exist, but the host does not list them.
        var (env, probed) = Make("/opt/eip/", "/opt/eip", true,
            "/home/runner/.net/ReviewHost/other/" + Core, "/tmp/ReviewHost/plant/" + Core, "/tmp/.net/runner/ReviewHost/x/" + Core);
        Assert.Null(NativeLibraryLocator.SelectBaseDirectory(env));
        Assert.All(probed, p => Assert.StartsWith("/opt/eip", p, StringComparison.Ordinal));
    }

    [Fact]
    public void NoSearchDirectories_NeverProbesTheTemporaryDirectoryTheHomeDirectoryOrTheWorkingDirectory()
    {
        var (env, probed) = Make("/opt/eip/", null, true);
        Assert.Null(NativeLibraryLocator.SelectBaseDirectory(env));
        Assert.DoesNotContain(probed, p => p.Contains("/tmp", StringComparison.Ordinal) || p.Contains(".net", StringComparison.Ordinal));
        Assert.All(probed, p => Assert.StartsWith("/opt/eip", p, StringComparison.Ordinal));
    }

    [Fact]
    public void RelativeSearchEntries_AreIgnored()
    {
        var (env, probed) = Make("/opt/eip/", "relative/dir:.:..", true, "relative/dir/" + Core);
        Assert.Null(NativeLibraryLocator.SelectBaseDirectory(env));
        Assert.DoesNotContain(probed, p => p.StartsWith("relative", StringComparison.Ordinal));
    }

    [Fact]
    public void ARuntimeIdentifierOtherThanLinuxX64_IsUsed()
    {
        var files = new HashSet<string> { "/x/extract/runtimes/linux-arm64/native/" + Core };
        var env = new NativeLibraryEnvironment("/opt/eip/", "/x/extract", true, "linux-arm64", Core, files.Contains);
        Assert.Equal("/x/extract", NativeLibraryLocator.SelectBaseDirectory(env));
    }
}
