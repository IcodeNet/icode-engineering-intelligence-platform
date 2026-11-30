// Cross-repo and architecture drift. Enforces forbiddenCrossings (fromPrefix -> toPrefix) on changed files.

using System.Collections.Generic;
using System.IO;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class CrossRepoBoundarySkill : IReviewSkill
{
    public string Name => "CrossRepoBoundary";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath) && context.ChangedFiles.Count > 0;

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadCrossRepo(context.PolicyPath);
        if (!config.Enabled || config.ForbiddenCrossings.Count == 0)
            return [];

        var findings = new List<Finding>();
        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');

        foreach (var rule in config.ForbiddenCrossings)
        {
            var fromPrefix = (rule.FromPrefix ?? rule.FromLayer ?? "").Replace('\\', '/').TrimEnd('/');
            var toPrefix = (rule.ToPrefix ?? rule.ToLayer ?? "").Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(fromPrefix) || string.IsNullOrEmpty(toPrefix))
                continue;

            foreach (var file in context.ChangedFiles)
            {
                var normalizedFile = file.Replace('\\', '/');
                if (!normalizedFile.StartsWith(fromPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var fullPath = Path.Combine(repoRoot, file);
                if (!File.Exists(fullPath))
                    continue;

                try
                {
                    var content = File.ReadAllText(fullPath);
                    if (content.Contains(toPrefix, StringComparison.Ordinal))
                    {
                        findings.Add(new Finding
                        {
                            Id = $"CrossRepo-BoundaryViolation-{fromPrefix}-{toPrefix}",
                            Severity = Severity.Minor,
                            Rule = "CrossRepo-BoundaryViolation",
                            Message = $"File under '{fromPrefix}' must not reference '{toPrefix}' (cross-repo / architecture drift).",
                            File = file,
                            Category = "Architecture",
                            Suggestion = "Respect dependency boundaries or update crossRepo policy.",
                            Confidence = 0.9
                        });
                    }
                }
                catch
                {
                    // Skip unreadable files
                }
            }
        }

        return findings;
    }
}
