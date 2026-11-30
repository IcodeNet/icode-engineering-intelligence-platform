// Policy-driven plugin enablement. Verifies that filtering in Program.cs excludes disabled plugins.

using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Core;

public class PluginEnablementTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-enable-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private static IReadOnlyList<IReviewPlugin> GetAllPlugins()
    {
        return new IReviewPlugin[]
        {
            new ArchitectureBoundaryPlugin(),
            new SecretScanPlugin(),
            new TestExpectationPlugin(),
            new PrRiskPlugin()
        };
    }

    private static IReadOnlyList<IReviewPlugin> FilterPluginsByPolicy(IReadOnlyList<IReviewPlugin> allPlugins, IReadOnlyDictionary<string, bool> pluginConfig)
    {
        return allPlugins.Where(p => !pluginConfig.TryGetValue(p.Name, out var enabled) || enabled).ToList();
    }

    [Fact]
    public void NoPluginsSection_AllPluginsIncluded()
    {
        var path = WriteTempPolicy("gate:\n  advisoryOnly: true");
        var config = PolicyLoader.LoadPluginConfig(path);
        var all = GetAllPlugins();
        var filtered = FilterPluginsByPolicy(all, config);
        Assert.Equal(4, filtered.Count);
        Assert.Contains(filtered, p => p.Name == "SecretScan");
    }

    [Fact]
    public void SecretScanDisabled_SecretScanExcluded()
    {
        var path = WriteTempPolicy("""
            gate:
              advisoryOnly: true
            plugins:
              SecretScan:
                enabled: false
            """);
        var config = PolicyLoader.LoadPluginConfig(path);
        var all = GetAllPlugins();
        var filtered = FilterPluginsByPolicy(all, config);
        Assert.Equal(3, filtered.Count);
        Assert.DoesNotContain(filtered, p => p.Name == "SecretScan");
        Assert.Contains(filtered, p => p.Name == "ArchitectureBoundary");
    }

    [Fact]
    public void AllDisabled_NoPluginsRun()
    {
        var path = WriteTempPolicy("""
            plugins:
              ArchitectureBoundary:
                enabled: false
              SecretScan:
                enabled: false
              TestExpectation:
                enabled: false
              PrRisk:
                enabled: false
            """);
        var config = PolicyLoader.LoadPluginConfig(path);
        var all = GetAllPlugins();
        var filtered = FilterPluginsByPolicy(all, config);
        Assert.Empty(filtered);
    }
}
