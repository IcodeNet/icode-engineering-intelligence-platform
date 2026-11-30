using System.Diagnostics;
using ReviewHost.Contracts;
using static ReviewHost.Skills.Dimensions.DiffAnalysisHelpers;

namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Identifies hotspot files by checking recent git commit frequency.
/// Files changed frequently in recent history are defect-prone (CodeScene hotspot concept).
/// </summary>
public sealed class HotspotChurnAnalyzer : IDimensionAnalyzer
{
    public string Name => "HotspotChurn";

    private const int DefaultThreshold = 10;
    private const int RecentDays = 90;

    public DimensionResult Analyze(ReviewContext context)
    {
        var (maxChurn, hotspotFile) = ComputeMaxChurn(context);
        var rawScore = NormalizeToUnit(maxChurn, DefaultThreshold);
        var level = DeriveLevel(rawScore);
        var findings = new List<Finding>();

        if (maxChurn >= DefaultThreshold)
        {
            var fileRef = string.IsNullOrEmpty(hotspotFile) ? "" : $" File **`{hotspotFile}`**.";
            findings.Add(new Finding
            {
                Id = "PrRisk-HotspotChurn",
                Severity = Severity.Info,
                Rule = "PrRisk",
                Message = $"Hotspot detected: a changed file has {maxChurn} commits in the last {RecentDays} days (threshold {DefaultThreshold}).{fileRef}",
                File = hotspotFile ?? "",
                Category = "Risk",
                Suggestion = "High-churn files are defect-prone. Prioritize thorough review and consider refactoring.",
                Confidence = 0.7,
                RuleDocUrl = PrRiskRuleDocs.GetUrl("PrRisk-HotspotChurn")
            });
        }

        return new DimensionResult
        {
            Dimension = Name,
            RawScore = rawScore,
            Weight = 1.0,
            Level = level,
            Summary = string.IsNullOrEmpty(hotspotFile)
                ? $"Max file churn: {maxChurn} commits in {RecentDays} days."
                : $"Max file churn: {hotspotFile} ({maxChurn} commits in {RecentDays} days).",
            Findings = findings
        };
    }

    private static (int maxChurn, string? hotspotFile) ComputeMaxChurn(ReviewContext context)
    {
        if (context.ChangedFiles.Count == 0)
            return (0, null);

        var gitDir = Path.Combine(context.RepoRoot, ".git");
        if (!Directory.Exists(gitDir))
            return (0, null);

        var maxCommits = 0;
        string? hotspotFile = null;
        var since = DateTime.UtcNow.AddDays(-RecentDays).ToString("yyyy-MM-dd");

        foreach (var file in context.ChangedFiles.Take(20))
        {
            var count = GetCommitCount(context.RepoRoot, file, since);
            if (count > maxCommits)
            {
                maxCommits = count;
                hotspotFile = file;
            }
        }

        return (maxCommits, hotspotFile);
    }

    private static int GetCommitCount(string repoRoot, string filePath, string since)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("rev-list");
            psi.ArgumentList.Add("--count");
            psi.ArgumentList.Add($"--since={since}");
            psi.ArgumentList.Add("HEAD");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(filePath);

            using var process = Process.Start(psi);
            if (process == null) return 0;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(TimeSpan.FromSeconds(5));
            return process.ExitCode == 0 && int.TryParse(output, out var count) ? count : 0;
        }
        catch
        {
            return 0;
        }
    }
}
