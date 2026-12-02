using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>One named stack of <c>testExpectation.stacks</c>: the regex that recognises a source file and the regex that recognises a test file, both matched against the whole repository-relative path.</summary>
public sealed record TestExpectationStack(string Name, string SourceRegex, string TestRegex);

/// <summary>
/// The stacks that <c>testExpectation.stacks</c> and <c>ReviewHost --init-policy --stack</c> accept. Every regex is anchored, has no nested quantifier and is matched against a path with
/// <c>/</c> separators, case-sensitively, under a one-second limit. A source file is a file that matches a source regex and no test regex. The dotnet source regex leaves out generated
/// <c>*.Designer.*</c>, <c>*.g.*</c> and <c>*.g.i.*</c> files and the node source regex leaves out declaration files (<c>*.d.ts</c>, <c>*.d.mts</c>, <c>*.d.cts</c>); configuration
/// (<c>*.config.js</c>) and Storybook (<c>*.stories.tsx</c>) files count as source, and <c>paths.exclude</c> removes any file that should not.
/// </summary>
public static class TestExpectationStacks
{
    private const string NodeExtensions = "js|jsx|mjs|cjs|ts|tsx|mts|cts";

    /// <summary>The stacks, in the order that the documentation lists them.</summary>
    public static IReadOnlyList<TestExpectationStack> All { get; } =
    [
        new("dotnet", @"(?<!\.Designer|\.g|\.g\.i)\.(cs|fs|vb)$", @"(^|/)([Tt]ests?|[^/]*Tests?)/.+\.(cs|fs|vb)$|(?<!(^|/)I)(Tests?|Specs?)\.(cs|fs|vb)$"),
        new("node", @"(?<!\.d)\.(ts|mts|cts)$|\.(js|jsx|mjs|cjs|tsx)$", @"\.(test|spec|cy)\.(" + NodeExtensions + @")$|(^|/)(__tests__|tests?)/.+\.(" + NodeExtensions + ")$"),
        new("python", @"\.py$", @"(^|/)tests?/.+\.py$|(^|/)test_[^/]+\.py$|_tests?\.py$"),
        new("java", @"\.(java|kt|kts|scala)$", @"(^|/)src/test/.+\.(java|kt|kts|scala)$|(?<!(^|/)I)(Tests?|TestCase|Spec)\.(java|kt|kts|scala)$|[a-z0-9]IT\.(java|kt|kts|scala)$|(^|/)Test[A-Z0-9_][^/]*\.(java|kt|kts|scala)$"),
        new("go", @"\.go$", @"_test\.go$")
    ];

    /// <summary>The stack names, comma separated, for messages.</summary>
    public static string NameList => string.Join(", ", All.Select(stack => stack.Name));

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The stack called <paramref name="name"/> (case-insensitive, <c>js</c>, <c>ts</c>, <c>javascript</c> and <c>typescript</c> name <c>node</c>), or null.</summary>
    public static TestExpectationStack? Find(string? name)
    {
        var key = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (key is "js" or "ts" or "javascript" or "typescript")
            key = "node";
        return All.FirstOrDefault(stack => stack.Name == key);
    }

    /// <summary>
    /// The stacks that <paramref name="names"/> select, each once, in the order of <see cref="All"/>. A name that no stack has is added to <paramref name="unknown"/> and otherwise ignored.
    /// </summary>
    public static IReadOnlyList<TestExpectationStack> Resolve(IEnumerable<string> names, out IReadOnlyList<string> unknown)
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var rejected = new List<string>();
        foreach (var name in names)
        {
            var stack = Find(name);
            if (stack != null)
                selected.Add(stack.Name);
            else
                rejected.Add(name);
        }
        unknown = rejected;
        return All.Where(stack => selected.Contains(stack.Name)).ToList();
    }

    /// <summary>True when <paramref name="path"/> is a test file of any of <paramref name="stacks"/>.</summary>
    public static bool IsTest(IReadOnlyList<TestExpectationStack> stacks, string path) =>
        stacks.Any(stack => Matches(path, stack.TestRegex));

    /// <summary>True when <paramref name="path"/> is a source file of any of <paramref name="stacks"/> and a test file of none of them.</summary>
    public static bool IsSource(IReadOnlyList<TestExpectationStack> stacks, string path) =>
        stacks.Any(stack => Matches(path, stack.SourceRegex)) && !IsTest(stacks, path);

    private static bool Matches(string path, string pattern)
    {
        try
        {
            return Regex.IsMatch(path, pattern, RegexOptions.CultureInvariant, MatchTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
