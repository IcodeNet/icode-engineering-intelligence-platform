using System.Text.Json;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Writes run-summary.json — a lightweight per-run digest for dashboard and n8n consumption.
/// </summary>
public static class RunSummaryWriter
{
    public static void Write(string outputDir, RunSummary summary)
    {
        Directory.CreateDirectory(outputDir);
        var path = Path.Combine(outputDir, "run-summary.json");
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    public static RunSummary Build(
        IReadOnlyList<Finding> findings,
        ArtifactMetadata? metadata,
        bool gatePassed,
        AiAudit? ai = null,
        BaselineSummary? baseline = null,
        OrgPolicySummary? organisation = null,
        IReadOnlyList<AnalysisLimit>? limits = null)
    {
        var activeFindingsList = findings.Where(f => !f.IsSuppressed).ToList();
        var countsBySeverity = activeFindingsList
            .GroupBy(f => f.Severity.ToString())
            .ToDictionary(g => g.Key, g => g.Count());

        var countsByRule = activeFindingsList
            .GroupBy(f => f.Rule)
            .ToDictionary(g => g.Key, g => g.Count());

        var pluginSummaries = metadata?.PluginOutcomes?.Select(o => new PluginOutcomeSummary
        {
            Name = o.Name,
            Status = o.Status,
            FindingCount = o.FindingCount,
            DurationMs = o.DurationMs
        }).ToList() ?? [];

        var prRisk = metadata?.PrRiskMetrics ?? PrRiskMetricsBuilder.Build(
            findings,
            metadata?.ChangedFileCount ?? 0,
            metadata?.DiffLineCount ?? 0);

        // Trend-friendly aggregates (risk tier/score, top rules, top files by finding count)
        var topRecurringRules = countsByRule
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv => new RuleCount(kv.Key, kv.Value))
            .ToList();
        var topFilesByFindings = activeFindingsList
            .Where(f => !string.IsNullOrEmpty(f.File))
            .GroupBy(f => f.File!)
            .OrderByDescending(g => g.Count())
            .Take(10)
            .Select(g => new FileCount(g.Key, g.Count()))
            .ToList();

        var trend = new TrendAggregates
        {
            RiskTier = prRisk.RiskTier,
            RiskScore = prRisk.RiskScore,
            TopRecurringRules = topRecurringRules,
            TopFilesByFindings = topFilesByFindings
        };

        return new RunSummary
        {
            SchemaVersion = "1.5",
            Repository = metadata?.Repository,
            PullRequestNumber = metadata?.PullRequestNumber,
            Branch = metadata?.Branch,
            BaseSha = metadata?.BaseSha,
            HeadSha = metadata?.HeadSha,
            Timestamp = metadata?.Timestamp ?? DateTime.UtcNow,
            RunId = metadata?.RunId,
            GatePassed = gatePassed,
            TotalFindings = findings.Count,
            ActiveFindings = activeFindingsList.Count,
            SuppressedFindings = findings.Count - activeFindingsList.Count,
            CountsBySeverity = countsBySeverity,
            CountsByRule = countsByRule,
            ChangedFileCount = metadata?.ChangedFileCount ?? 0,
            AnalysedFileCount = metadata?.AnalysedFileCount ?? metadata?.ChangedFileCount ?? 0,
            DiffLineCount = metadata?.DiffLineCount ?? 0,
            ExecutionDurationMs = metadata?.ExecutionDurationMs ?? 0,
            PluginOutcomes = pluginSummaries,
            PrRiskMetrics = prRisk,
            Trend = trend,
            Policy = metadata?.Stamp?.Policy,
            Eip = metadata?.Stamp?.Eip,
            Ai = ai ?? AiAuditBuilder.Disabled,
            Baseline = baseline,
            Organisation = organisation,
            Limits = limits ?? []
        };
    }
}

public sealed record RunSummary
{
    public required string SchemaVersion { get; init; }
    public string? Repository { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? Branch { get; init; }
    public string? BaseSha { get; init; }
    public string? HeadSha { get; init; }
    public DateTime Timestamp { get; init; }
    public string? RunId { get; init; }
    public bool GatePassed { get; init; }
    public int TotalFindings { get; init; }
    public int ActiveFindings { get; init; }
    public int SuppressedFindings { get; init; }
    public Dictionary<string, int> CountsBySeverity { get; init; } = new();
    public Dictionary<string, int> CountsByRule { get; init; } = new();
    /// <summary>All changed files of the pull request that the host reads (binary and oversized files left out). <c>paths.exclude</c> does not reduce it.</summary>
    public int ChangedFileCount { get; init; }
    /// <summary>The changed files the checks analysed: <see cref="ChangedFileCount"/> less the files that <c>paths.exclude</c> removed (additive). Equal to <see cref="ChangedFileCount"/> when nothing is excluded.</summary>
    public int AnalysedFileCount { get; init; }
    public int DiffLineCount { get; init; }
    public long ExecutionDurationMs { get; init; }
    public List<PluginOutcomeSummary> PluginOutcomes { get; init; } = [];
    public PrRiskMetricsSummary? PrRiskMetrics { get; init; }
    /// <summary>Trend-friendly aggregates for dashboards and weekly digest.</summary>
    public TrendAggregates? Trend { get; init; }
    /// <summary>SHA-256 of the effective policy and where the repository policy was read from (schema 1.1).</summary>
    public PolicyStamp? Policy { get; init; }
    /// <summary>EIP version and commit that produced the run (schema 1.1).</summary>
    public EipStamp? Eip { get; init; }
    /// <summary>AI usage audit (schema 1.2): deployment, prompt hash, tokens, estimated cost, redaction counts and finding counts. Always present; <c>{ Enabled: false, Status: "disabled" }</c> when <c>ai.enabled</c> is false.</summary>
    public AiAudit? Ai { get; init; }
    /// <summary>New, existing and resolved counts against the baseline; additive, null when the run did not compare.</summary>
    public BaselineSummary? Baseline { get; init; }
    /// <summary>The organisation policy layer: its source, hash, locked keys and the locked keys the repository policy set; additive, null when no organisation policy is configured.</summary>
    public OrgPolicySummary? Organisation { get; init; }
    /// <summary>Where the analysis of the run was limited (schema 1.5): a cap reached, a part skipped, a time limit hit, an input cut or files excluded. Always present; an empty array when nothing was limited.</summary>
    public IReadOnlyList<AnalysisLimit> Limits { get; init; } = [];
}

/// <summary>Per-run trend aggregates for reporting and dashboards.</summary>
public sealed record TrendAggregates
{
    public string RiskTier { get; init; } = "Low";
    public int? RiskScore { get; init; }
    public IReadOnlyList<RuleCount> TopRecurringRules { get; init; } = [];
    public IReadOnlyList<FileCount> TopFilesByFindings { get; init; } = [];
}

public sealed record RuleCount(string Rule, int Count);
public sealed record FileCount(string File, int Count);

public sealed record PluginOutcomeSummary
{
    public required string Name { get; init; }
    public required string Status { get; init; }
    public int FindingCount { get; init; }
    public long DurationMs { get; init; }
}
