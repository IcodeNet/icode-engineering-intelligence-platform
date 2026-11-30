using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class PluginRunnerTests
{
    private static ReviewContext EmptyContext() => new()
    {
        RepoRoot = Directory.GetCurrentDirectory()
    };

    private sealed class GoodPlugin : IReviewPlugin
    {
        public string Name => "Good";
        public IReadOnlyList<Finding> Run(ReviewContext context) => new[]
        {
            new Finding
            {
                Id = "Good-1", Severity = Severity.Info, Rule = "Good",
                Message = "ok", File = "a.cs", Category = "Test"
            }
        };
    }

    private sealed class ThrowingPlugin : IReviewPlugin
    {
        public string Name => "Thrower";
        public IReadOnlyList<Finding> Run(ReviewContext context) =>
            throw new InvalidOperationException("boom");
    }

    private sealed class SlowPlugin : IReviewPlugin
    {
        public string Name => "Slow";
        public IReadOnlyList<Finding> Run(ReviewContext context)
        {
            // Simulates a slow plugin by busy-waiting with short sleeps
            // so the task scheduler can observe cancellation between iterations.
            var end = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < end)
                Thread.Sleep(50);
            return Array.Empty<Finding>();
        }
    }

    [Fact]
    public void EmptyPluginList_ReturnsEmpty()
    {
        var result = PluginRunner.Run(Array.Empty<IReviewPlugin>(), EmptyContext(), TimeSpan.FromSeconds(5));
        Assert.Empty(result);
    }

    [Fact]
    public void GoodPlugin_ReturnsFindings()
    {
        var plugins = new IReviewPlugin[] { new GoodPlugin() };
        var result = PluginRunner.Run(plugins, EmptyContext(), TimeSpan.FromSeconds(5));
        Assert.Single(result);
        Assert.Equal("Good-1", result[0].Id);
    }

    [Fact]
    public void ThrowingPlugin_ProducesPluginFailureFinding()
    {
        var plugins = new IReviewPlugin[] { new ThrowingPlugin() };
        var result = PluginRunner.Run(plugins, EmptyContext(), TimeSpan.FromSeconds(5));
        Assert.Single(result);
        Assert.Equal(PluginRunner.PluginFailureRule, result[0].Rule);
        Assert.Equal(Severity.Major, result[0].Severity);
        Assert.Contains("boom", result[0].Message);
    }

    [Fact]
    public void ThrowingPlugin_DoesNotCrash_OtherPluginStillRuns()
    {
        var plugins = new IReviewPlugin[] { new ThrowingPlugin(), new GoodPlugin() };
        var result = PluginRunner.Run(plugins, EmptyContext(), TimeSpan.FromSeconds(5));
        Assert.Equal(2, result.Count);
        Assert.Contains(result, f => f.Rule == PluginRunner.PluginFailureRule);
        Assert.Contains(result, f => f.Id == "Good-1");
    }

    [Fact]
    public void NullPluginList_ReturnsEmpty()
    {
        var result = PluginRunner.Run(null!, EmptyContext(), TimeSpan.FromSeconds(5));
        Assert.Empty(result);
    }
}
