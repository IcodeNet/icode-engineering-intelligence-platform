using System.Runtime.Versioning;
using ReviewHost.Contracts;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class BlastRadiusAnalyzerTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var d in _tempDirs) try { Directory.Delete(d, recursive: true); } catch { }
    }

    private string CreateWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-blast-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _tempDirs.Add(root);
        return root;
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Summary(string root) =>
        new BlastRadiusAnalyzer().Analyze(new ReviewContext
        {
            RepoRoot = root,
            ChangedFiles = new[] { "src/acme-orders-web.ts" }
        }).Summary;

    private static void WriteImporter(string root, string relative) =>
        WriteFile(root, relative, "import { x } from './acme-orders-web';\n");

    [Fact]
    public void CountsImportersInWorkspace()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [Theory]
    [InlineData(".eip-repo")]
    [InlineData(".eip-out")]
    [InlineData("node_modules")]
    [InlineData(".git")]
    [InlineData("bin")]
    [InlineData("obj")]
    public void SkipsExcludedDirectories(string dirName)
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(root, $"{dirName}/nested/a.ts");
        WriteImporter(root, $"{dirName}/b.ts");

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [SymlinkFact]
    public void DoesNotFollowSymlinkedDirectory()
    {
        var root = CreateWorkspace();
        var external = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(external, "lib/a.ts");
        WriteImporter(external, "lib/b.ts");

        Directory.CreateSymbolicLink(Path.Combine(root, "linked-eip"), external);

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [SymlinkFact]
    public void DoesNotFollowEipRepoSymlink()
    {
        var root = CreateWorkspace();
        var external = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(external, "review-host/a.ts");

        Directory.CreateSymbolicLink(Path.Combine(root, ".eip-repo"), external);

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [Fact]
    public void OmitsSkippedNoteWhenAllDirectoriesAreReadable()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");

        Assert.DoesNotContain("could not be read", Summary(root));
    }

    [UnreadableDirectoryFact]
    [UnsupportedOSPlatform("windows")]
    public void ReportsDirectoriesSkippedBecauseTheyCannotBeRead()
    {
        var root = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(root, "locked/a.ts");
        var locked = Path.Combine(root, "locked");

        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.Equal(
                "~1 downstream importer(s) of changed modules. 1 directory could not be read and was skipped.",
                Summary(root));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
