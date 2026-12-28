using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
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
        IReadOnlyList<AnalysisLimit>? limits = null,
        RunCost? cost = null,
        ReviewEffort? reviewEffort = null,
        PreMergeChecksSummary? preMergeChecks = null,
        MergeRiskSummary? mergeRisk = null,
        TemplatesDriftSummary? templates = null,
        OverrideEvaluation? overrides = null,
        SecuritySurfaceSummary? securitySurface = null)
    {
        var activeFindingsList = findings.Where(f => !f.IsSuppressed).ToList();
        var countsBySeverity = activeFindingsList
            .GroupBy(f => f.Severity.ToString())
            .ToDictionary(g => g.Key, g => g.Count());

        var countsByRule = activeFindingsList
            .GroupBy(f => f.Rule)
            .ToDictionary(g => g.Key, g => g.Count());

        var prRisk = metadata?.PrRiskMetrics ?? PrRiskMetricsBuilder.Build(
            findings,
            metadata?.ChangedFileCount ?? 0,
            metadata?.DiffLineCount ?? 0);

        return WithMetadata(new RunSummary
        {
            SchemaVersion = "1.17",
            GatePassed = gatePassed,
            TotalFindings = findings.Count,
            ActiveFindings = activeFindingsList.Count,
            SuppressedFindings = findings.Count - activeFindingsList.Count,
            CountsBySeverity = countsBySeverity,
            CountsByRule = countsByRule,
            PluginOutcomes = PluginSummaries(metadata),
            PrRiskMetrics = prRisk,
            Trend = Trend(prRisk, countsByRule, activeFindingsList),
            Ai = ai ?? AiAuditBuilder.Disabled,
            Baseline = baseline,
            Organisation = organisation,
            Limits = limits ?? [],
            // Without a measured cost (tests and callers outside the host) the plugin execution time stands in; it is not the host wall clock.
            Cost = cost ?? new RunCost { HostDurationMs = Math.Max(0, metadata?.ExecutionDurationMs ?? 0) },
            ReviewEffort = reviewEffort,
            PreMergeChecks = preMergeChecks ?? new PreMergeChecksSummary(),
            MergeRisk = mergeRisk,
            Templates = templates ?? TemplatesDriftSummary.NotUsed,
            Overrides = overrides?.Entries ?? [],
            SecuritySurface = securitySurface
        }, metadata);
    }

    /// <summary>The properties that come from the run metadata, with 0 or null when there is none.</summary>
    private static RunSummary WithMetadata(RunSummary summary, ArtifactMetadata? metadata) => summary with
    {
        Repository = metadata?.Repository,
        PullRequestNumber = metadata?.PullRequestNumber,
        Branch = metadata?.Branch,
        BaseSha = metadata?.BaseSha,
        HeadSha = metadata?.HeadSha,
        Timestamp = metadata?.Timestamp ?? DateTime.UtcNow,
        RunId = metadata?.RunId,
        ChangedFileCount = metadata?.ChangedFileCount ?? 0,
        AnalysedFileCount = metadata?.AnalysedFileCount ?? metadata?.ChangedFileCount ?? 0,
        DiffLineCount = metadata?.DiffLineCount ?? 0,
        ExecutionDurationMs = metadata?.ExecutionDurationMs ?? 0,
        Policy = metadata?.Stamp?.Policy,
        Eip = metadata?.Stamp?.Eip
    };

    private static List<PluginOutcomeSummary> PluginSummaries(ArtifactMetadata? metadata) => metadata?.PluginOutcomes?.Select(o => new PluginOutcomeSummary
    {
        Name = o.Name,
        Status = o.Status,
        FindingCount = o.FindingCount,
        DurationMs = o.DurationMs
    }).ToList() ?? [];

    /// <summary>Trend-friendly aggregates: the risk tier and score, the ten most frequent rules and the ten files with the most active findings.</summary>
    private static TrendAggregates Trend(PrRiskMetricsSummary prRisk, Dictionary<string, int> countsByRule, List<Finding> activeFindings) => new()
    {
        RiskTier = prRisk.RiskTier,
        RiskScore = prRisk.RiskScore,
        TopRecurringRules = countsByRule
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv => new RuleCount(kv.Key, kv.Value))
            .ToList(),
        TopFilesByFindings = activeFindings
            .Where(f => !string.IsNullOrEmpty(f.File))
            .GroupBy(f => f.File!)
            .OrderByDescending(g => g.Count())
            .Take(10)
            .Select(g => new FileCount(g.Key, g.Count()))
            .ToList()
    };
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
    /// <summary>What the run cost in time and bytes (schema 1.6): the host's wall clock, the job start and elapsed time when the workflow supplies them, and the size of the artefacts the host wrote. Always present.</summary>
    public RunCost? Cost { get; init; }
    /// <summary>The estimated review effort of the change (schema 1.7): a score from 1 to 5, the minutes a reviewer needs and the signals that raised the score. Null when <c>report.reviewEffort.enabled</c> is false or the run had no diff.</summary>
    public ReviewEffort? ReviewEffort { get; init; }
    /// <summary>The pre-merge checks of the run (schema 1.9): whether <c>report.checkRuns.enabled</c> is on and each check's id, title, mode, result and reason. Always present.</summary>
    public PreMergeChecksSummary? PreMergeChecks { get; init; }
    /// <summary>The merge risk of the run (schema 1.10): the level from Minimal to Critical, the commit SHA it covers and every reason. Null when <c>report.mergeRisk.enabled</c> is false.</summary>
    public MergeRiskSummary? MergeRisk { get; init; }
    /// <summary>The template drift of the run (schema 1.11): whether the files the <c>templates</c> policy section manages match the policy at the base commit, with each file. Always present; <c>NotUsed</c> without a <c>templates</c> section.</summary>
    public TemplatesDriftSummary? Templates { get; init; }
    /// <summary>The <c>/eip override</c> comments of the pull request that the run applied or refused (schema 1.13), oldest first, at most 50: the check, the person, the comment, the head commit, the status and the reason code. Always present; an empty array when overrides are off or no comment held a command. The reason a person wrote stays in the comment.</summary>
    public IReadOnlyList<OverrideEntry> Overrides { get; init; } = [];
    /// <summary>The security surface of the change (schema 1.14): the rating Low, Medium or High and every signal that fired, with its level, count and fixed sentence. Null when <c>report.securitySurface.enabled</c> is false.</summary>
    public SecuritySurfaceSummary? SecuritySurface { get; init; }
}

/// <summary>
/// The review effort estimate of <c>run-summary.json</c> (schema 1.7; the line split and the weighted lines since 1.16). It is deterministic: the same diff, file list and hotspot signal give the same values.
/// The weights and bands are in <c>ReviewEffortWeights</c>; <c>docs/artefact-schemas.md</c> documents the formula.
/// </summary>
public sealed record ReviewEffort
{
    /// <summary>1 (a glance) to 5 (a long, cross-module review), from <see cref="Points"/>.</summary>
    public int Score { get; init; }
    /// <summary>Estimated review time in minutes, a multiple of 5 from 5 to 240.</summary>
    public int Minutes { get; init; }
    /// <summary>The sum of the points of every signal; the score band is read from it.</summary>
    public int Points { get; init; }
    /// <summary>Lines added in the counted files.</summary>
    public int LinesAdded { get; init; }
    /// <summary>Lines removed in the counted files.</summary>
    public int LinesRemoved { get; init; }
    /// <summary>Changed lines of the counted files that are neither test lines nor moved lines, each weighing 1 (schema 1.16).</summary>
    public int SourceLines { get; init; }
    /// <summary>Changed lines of counted test files that are not moved lines, each weighing a quarter of a source line (schema 1.16).</summary>
    public int TestLines { get; init; }
    /// <summary>Changed lines that the change only moved: removed in one place and added unchanged in another, each weighing a fifth of a source line (schema 1.16).</summary>
    public int MovedLines { get; init; }
    /// <summary>The weighted lines that the minutes and the <c>Lines</c> band read: <c>SourceLines + 0.25 × TestLines + 0.2 × MovedLines</c>, at most two decimals (schema 1.16).</summary>
    public double WeightedLines { get; init; }
    /// <summary>Changed files that count: the analysed files less documentation, binary, config-only, lock and generated files.</summary>
    public int Files { get; init; }
    /// <summary>Analysed files that do not count towards the effort.</summary>
    public int SkippedFiles { get; init; }
    /// <summary>Distinct modules (the first two directory levels of a path) of the counted files.</summary>
    public int Modules { get; init; }
    /// <summary>True when a counted file is a test file.</summary>
    public bool TestsChanged { get; init; }
    /// <summary>True when the PR risk hotspot churn dimension reached its threshold and a counted file changed; false when PR risk did not run.</summary>
    public bool Hotspot { get; init; }
    /// <summary>The signals that added points, most points first.</summary>
    public IReadOnlyList<ReviewEffortDriver> Drivers { get; init; } = [];
}

/// <summary>One signal that raised the review effort: its name (<c>Lines</c>, <c>Files</c>, <c>Modules</c>, <c>Hotspot</c> or <c>NoTests</c>), its points and one sentence.</summary>
public sealed record ReviewEffortDriver(string Signal, int Points, string Detail);

/// <summary>Run cost fields of <c>run-summary.json</c> (schema 1.6). The per-plugin durations are in <c>PluginOutcomes[].DurationMs</c>.</summary>
public sealed record RunCost
{
    /// <summary>The host's own wall clock in milliseconds, from the start of the run to the end of the artefact writing (before <c>run-summary.json</c> is written).</summary>
    public long HostDurationMs { get; init; }
    /// <summary>When the workflow job started, as an ISO 8601 UTC string (<c>yyyy-MM-ddTHH:mm:ssZ</c>), read from <c>EIP_JOB_STARTED_AT</c>; null when the variable is unset or not a valid UTC timestamp that is not in the future.</summary>
    public string? JobStartedAt { get; init; }
    /// <summary>Milliseconds from <see cref="JobStartedAt"/> to the end of the host's artefact writing; null when <see cref="JobStartedAt"/> is null.</summary>
    public long? JobElapsedMsAtHostEnd { get; init; }
    /// <summary>Total size in bytes of the files in the host's output directory when the host built the summary, <c>run-summary.json</c> itself excluded. The size that a workflow uploads can differ (compression, files copied or added by other steps).</summary>
    public long ArtefactBytes { get; init; }
}

/// <summary>Builds <see cref="RunCost"/> from the host clock, the output directory and the job start time that the workflow supplies.</summary>
public static class RunCostBuilder
{
    public const string JobStartedAtVariable = "EIP_JOB_STARTED_AT";
    private const string SummaryFileName = "run-summary.json";
    private static readonly Regex Utc = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?Z$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    public static RunCost Build(long hostDurationMs, string? outputDir, string? jobStartedAt, DateTimeOffset now)
    {
        var started = ParseJobStart(jobStartedAt, now);
        return new RunCost
        {
            HostDurationMs = Math.Max(0, hostDurationMs),
            JobStartedAt = started?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            JobElapsedMsAtHostEnd = started is { } s ? Math.Max(0, (long)(now - s).TotalMilliseconds) : null,
            ArtefactBytes = SumBytes(outputDir)
        };
    }

    /// <summary>Parses an ISO 8601 UTC timestamp ending in <c>Z</c>; null for anything else or a time more than a minute ahead of <paramref name="now"/>.</summary>
    public static DateTimeOffset? ParseJobStart(string? value, DateTimeOffset now)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || !Utc.IsMatch(text))
            return null;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return null;
        parsed = new DateTimeOffset(parsed.Ticks - parsed.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        return parsed > now + ClockSkew ? null : parsed;
    }

    private static long SumBytes(string? outputDir)
    {
        if (string.IsNullOrEmpty(outputDir) || !Directory.Exists(outputDir))
            return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(outputDir, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetRelativePath(outputDir, file), SummaryFileName, StringComparison.Ordinal))
                continue;
            try { total += new FileInfo(file).Length; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return total;
    }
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
