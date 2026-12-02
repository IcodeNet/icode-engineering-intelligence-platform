using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

/// <summary>A git runner for tests: returns a prepared result and records every call, so no repository or process is needed.</summary>
internal sealed class FakeGitRunner : IGitRunner
{
    private readonly Func<IReadOnlyList<string>, GitRunResult> _respond;

    public FakeGitRunner(GitRunResult result) : this(_ => result)
    {
    }

    public FakeGitRunner(Func<IReadOnlyList<string>, GitRunResult> respond) => _respond = respond;

    public List<IReadOnlyList<string>> Calls { get; } = new();

    public List<TimeSpan> Timeouts { get; } = new();

    public GitRunResult Run(string workingDirectory, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        Calls.Add(arguments);
        Timeouts.Add(timeout);
        return _respond(arguments);
    }
}

/// <summary>
/// A <see cref="FactAttribute"/> that reports the test as skipped when real git and a POSIX shell are not available.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RealGitOnUnixFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Supported = new(Probe);

    public RealGitOnUnixFactAttribute()
    {
        if (!Supported.Value)
        {
            Skip = "git and a POSIX shell are not available in this environment.";
        }
    }

    private static bool Probe()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var result = new ProcessGitRunner().Run(Path.GetTempPath(), new[] { "--version" }, TimeSpan.FromSeconds(10));
            return result.ExitCode == 0 && result.StandardOutput.StartsWith("git version", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
