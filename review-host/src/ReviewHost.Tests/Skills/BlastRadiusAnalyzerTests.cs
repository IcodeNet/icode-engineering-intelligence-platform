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

    [Fact]
    public void DoesNotFollowSymlinkedDirectory()
    {
        var root = CreateWorkspace();
        var external = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(external, "lib/a.ts");
        WriteImporter(external, "lib/b.ts");

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "linked-eip"), external);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // symlink creation not permitted in this environment
        }

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }

    [Fact]
    public void DoesNotFollowEipRepoSymlink()
    {
        var root = CreateWorkspace();
        var external = CreateWorkspace();
        WriteFile(root, "src/acme-orders-web.ts", "export const x = 1;\n");
        WriteImporter(root, "src/checkout.ts");
        WriteImporter(external, "review-host/a.ts");

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, ".eip-repo"), external);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // symlink creation not permitted in this environment
        }

        Assert.Equal("~1 downstream importer(s) of changed modules.", Summary(root));
    }
}
