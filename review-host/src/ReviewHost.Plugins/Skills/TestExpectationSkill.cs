// Extracted from TestExpectationPlugin. When certain paths change, require at least one test file change.

using System.Collections.Generic;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class TestExpectationSkill : IReviewSkill
{
    public string Name => "TestExpectation";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath) && context.ChangedFiles.Count > 0;

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadTestExpectation(context.PolicyPath);
        var stacks = config.ResolvedStacks;
        var hasStacks = stacks.Count > 0;
        if (!config.Enabled)
            return [];
        if (!hasStacks && (config.WatchPathPrefixes.Count == 0 || config.TestPathPrefixes.Count == 0))
            return [];

        var changed = context.ChangedFiles;
        var hasWatchChange = false;
        foreach (var file in changed)
        {
            var n = file.Replace('\\', '/');
            if (hasStacks)
            {
                if (TestExpectationStacks.IsSource(stacks, n) && UnderAny(n, config.WatchPathPrefixes))
                    hasWatchChange = true;
            }
            else
            {
                foreach (var prefix in config.WatchPathPrefixes)
                {
                    if (PathPrefix.Matches(n, prefix))
                    {
                        hasWatchChange = true;
                        break;
                    }
                }
            }
            if (hasWatchChange) break;
        }

        if (!hasWatchChange)
            return [];

        var hasTestChange = false;
        foreach (var file in changed)
        {
            var n = file.Replace('\\', '/');
            if (hasStacks)
            {
                if (UnderAny(n, config.TestPathPrefixes)
                    && (TestExpectationStacks.IsTest(stacks, n) || MatchesAny(System.IO.Path.GetFileName(n), config.TestFileNameRegexes)))
                    hasTestChange = true;
            }
            else
            {
                foreach (var prefix in config.TestPathPrefixes)
                {
                    if (!PathPrefix.Matches(n, prefix))
                        continue;
                    var fileName = System.IO.Path.GetFileName(n);
                    if (MatchesAny(fileName, config.EffectiveTestFileNameRegexes) || MatchesAny(n, config.EffectiveTestFilePathRegexes))
                    {
                        hasTestChange = true;
                        break;
                    }
                }
            }
            if (hasTestChange) break;
        }

        if (hasTestChange)
            return [];

        return new List<Finding>
        {
            new Finding
            {
                Id = "TestExpectation-MissingTest",
                Severity = Severity.Minor,
                Rule = "TestExpectation",
                Message = "Changes under watched paths should include a matching test file change.",
                File = "",
                Category = "TestDiscipline",
                Suggestion = "Add or update a test file under the configured test path(s) that matches the test file pattern.",
                Confidence = 0.9
            }
        };
    }

    /// <summary>True when <paramref name="prefixes"/> is empty (the whole repository) or <paramref name="path"/> lies under one of them.</summary>
    private static bool UnderAny(string path, IReadOnlyList<string> prefixes)
    {
        if (prefixes.Count == 0)
            return true;
        foreach (var prefix in prefixes)
        {
            if (PathPrefix.Matches(path, prefix))
                return true;
        }

        return false;
    }

    private static bool MatchesAny(string text, IReadOnlyList<string> patterns)
    {
        foreach (var regex in patterns)
        {
            try
            {
                if (Regex.IsMatch(text, regex))
                    return true;
            }
            catch (RegexMatchTimeoutException) { }
        }

        return false;
    }
}
