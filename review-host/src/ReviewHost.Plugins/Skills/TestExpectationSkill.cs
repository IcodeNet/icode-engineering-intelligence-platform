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
        if (!config.Enabled || config.WatchPathPrefixes.Count == 0 || config.TestPathPrefixes.Count == 0)
            return [];

        var changed = context.ChangedFiles;
        var hasWatchChange = false;
        foreach (var file in changed)
        {
            var n = file.Replace('\\', '/');
            foreach (var prefix in config.WatchPathPrefixes)
            {
                var p = prefix.Replace('\\', '/').TrimEnd('/');
                if (!string.IsNullOrEmpty(p) && n.StartsWith(p, System.StringComparison.OrdinalIgnoreCase))
                {
                    hasWatchChange = true;
                    break;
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
            foreach (var prefix in config.TestPathPrefixes)
            {
                var p = prefix.Replace('\\', '/').TrimEnd('/');
                if (string.IsNullOrEmpty(p) || !n.StartsWith(p, System.StringComparison.OrdinalIgnoreCase))
                    continue;
                var fileName = System.IO.Path.GetFileName(n);
                if (config.TestFileNameRegexes.Count == 0)
                {
                    hasTestChange = true;
                    break;
                }
                foreach (var regex in config.TestFileNameRegexes)
                {
                    try
                    {
                        if (Regex.IsMatch(fileName, regex))
                        {
                            hasTestChange = true;
                            break;
                        }
                    }
                    catch (RegexMatchTimeoutException) { }
                }
                if (hasTestChange) break;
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
}
