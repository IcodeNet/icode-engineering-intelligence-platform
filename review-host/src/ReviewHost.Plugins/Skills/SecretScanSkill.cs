// Extracted from SecretScanPlugin. Regex-based secret detection.

using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

public sealed class SecretScanSkill : IReviewSkill
{
    public string Name => "SecretScan";
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) =>
        !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadSecretScan(context.PolicyPath);
        if (!config.Enabled || config.Patterns.Count == 0)
            return [];

        var findings = new List<Finding>();
        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');

        if (!string.IsNullOrEmpty(context.UnifiedDiff))
        {
            ScanDiff(context.UnifiedDiff, config, findings);
        }
        else
        {
            foreach (var file in context.ChangedFiles)
            {
                var read = SafeFileReader.ReadText(repoRoot, file);
                context.ReadSkips.Record(read.Status, file);
                if (read.Status == SafeReadStatus.Ok)
                    ScanContent(read.Text, file, config, findings);
            }
        }

        return findings;
    }

    private static void ScanDiff(string diff, SecretScanConfig config, List<Finding> findings)
    {
        string? currentFile = null;
        var lineNum = 0;
        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("+++ b/"))
            {
                currentFile = line["+++ b/".Length..].Trim();
                lineNum = 0;
            }
            else if (line.StartsWith("+") && !line.StartsWith("+++"))
            {
                lineNum++;
                var content = line[1..];
                foreach (var pattern in config.Patterns)
                {
                    try
                    {
                        if (Regex.IsMatch(content, pattern.Regex))
                        {
                            findings.Add(CreateFinding(config.Severity, pattern.Id, currentFile ?? "", lineNum));
                        }
                    }
                    catch (RegexMatchTimeoutException) { }
                }
            }
        }
    }

    private static void ScanContent(string content, string file, SecretScanConfig config, List<Finding> findings)
    {
        var lineNum = 0;
        foreach (var line in content.Split('\n'))
        {
            lineNum++;
            foreach (var pattern in config.Patterns)
            {
                try
                {
                    if (Regex.IsMatch(line, pattern.Regex))
                    {
                        findings.Add(CreateFinding(config.Severity, pattern.Id, file, lineNum));
                    }
                }
                catch (RegexMatchTimeoutException) { }
            }
        }
    }

    private static Finding CreateFinding(Severity severity, string patternId, string file, int line)
    {
        return new Finding
        {
            Id = $"SecretScan-{patternId}",
            Severity = severity,
            Rule = "SecretScan",
            Message = $"Potential secret detected (pattern: {patternId}).",
            File = file,
            Line = line,
            Category = "Security",
            Suggestion = "Remove the secret and use a secure alternative (e.g. env var, secret store).",
            Confidence = 0.95
        };
    }
}
