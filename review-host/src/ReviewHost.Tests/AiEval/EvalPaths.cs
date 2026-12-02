using ReviewHost.Core;

namespace ReviewHost.Tests.AiEval;

/// <summary>Where the dataset and the default policy are found.</summary>
internal static class EvalPaths
{
    public const string RootVariable = "EIP_AI_EVAL_ROOT";

    private static IReadOnlyList<SecretPattern>? _patterns;

    /// <summary>The <c>eval/ai</c> folder: <c>EIP_AI_EVAL_ROOT</c> when set, else the first one found above the test output folder.</summary>
    public static string Root()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(RootVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            return Path.GetFullPath(fromEnvironment);

        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, "eval", "ai");
            if (Directory.Exists(Path.Combine(candidate, "cases")))
                return candidate;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("eval/ai/cases was not found above the test output folder; set " + RootVariable + ".");
    }

    /// <summary>The secret patterns of the default policy, the same ones a run without a repository policy redacts with.</summary>
    public static IReadOnlyList<SecretPattern> SecretPatterns()
    {
        if (_patterns != null)
            return _patterns;
        var path = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        var patterns = PolicyLoader.LoadSecretScan(path).Patterns;
        if (patterns.Count == 0)
            throw new InvalidDataException("The default policy has no secret patterns.");
        _patterns = patterns;
        return patterns;
    }
}
