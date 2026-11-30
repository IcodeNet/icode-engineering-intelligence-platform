// Extracted from ArchitectureBoundaryPlugin. Enforces forbidden dependencies (path-based rules).

using System.Collections.Generic;
using System.IO;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class ArchitectureBoundarySkill : IReviewSkill
{
    public string Name => "ArchitectureBoundary";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath) && context.ChangedFiles.Count > 0;

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadArchitecture(context.PolicyPath);
        if (config.ForbiddenDependencies.Count == 0)
            return [];

        var findings = new List<Finding>();
        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');

        foreach (var rule in config.ForbiddenDependencies)
        {
            var fromPrefix = rule.FromPrefix.Replace('\\', '/').TrimEnd('/');
            var toPrefix = rule.ToPrefix.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(fromPrefix) || string.IsNullOrEmpty(toPrefix))
                continue;

            foreach (var file in context.ChangedFiles)
            {
                var normalizedFile = file.Replace('\\', '/');
                if (!normalizedFile.StartsWith(fromPrefix, System.StringComparison.OrdinalIgnoreCase))
                    continue;

                var fullPath = Path.Combine(repoRoot, file);
                if (!File.Exists(fullPath))
                    continue;

                try
                {
                    var content = File.ReadAllText(fullPath);
                    if (content.Contains(toPrefix, System.StringComparison.Ordinal))
                    {
                        findings.Add(new Finding
                        {
                            Id = $"ArchitectureBoundary-{fromPrefix}-{toPrefix}",
                            Severity = Severity.Major,
                            Rule = "ArchitectureBoundary",
                            Message = $"File under '{fromPrefix}' must not reference '{toPrefix}'.",
                            File = file,
                            Category = "Architecture",
                            Suggestion = "Remove the dependency or move the code to satisfy layering.",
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
