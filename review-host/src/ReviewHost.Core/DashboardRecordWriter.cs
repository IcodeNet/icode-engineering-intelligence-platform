using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Writes <c>dashboard-record.json</c>: one compact, versioned record of a run that an organisation-wide dashboard can aggregate.
/// It is a stable projection of <c>run-summary.json</c> and <c>findings.json</c> and reuses their field names in lower camel case.
/// It never carries the pull request title, description or author, and a secret finding (<see cref="SecretFindings.IsSecret"/>) has no message.
/// Every string is normalised (<see cref="TextNormaliser.StripInvisibleCharacters"/>, then <see cref="TextNormaliser.StripUnsafeCharacters"/>), so it stays on one line.
/// The schema is <c>schemas/dashboard-record.schema.json</c>.
/// </summary>
public static class DashboardRecordWriter
{
    public const string SchemaVersion = "1.2";
    public const string FileName = "dashboard-record.json";
    public const string RunAttemptVariable = "GITHUB_RUN_ATTEMPT";
    public const string BaseRefVariable = "GITHUB_BASE_REF";
    public const string EventNameVariable = "GITHUB_EVENT_NAME";

    /// <summary>The length a base ref is cut to; a Git ref name is far shorter in practice.</summary>
    private const int MaxRefLength = 255;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static void Write(string outputDir, DashboardRecord record)
    {
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(outputDir, FileName), JsonSerializer.Serialize(record, Options));
    }

    /// <summary>
    /// Builds the record from the run summary and every finding of the run (suppressed ones included). <paramref name="advisory"/> is true when the run
    /// cannot block a merge (<c>gate.advisoryOnly</c> or the advisory-only input); <paramref name="includeDetails"/> is <c>dashboard.details</c>.
    /// </summary>
    public static DashboardRecord Build(
        RunSummary summary,
        IReadOnlyList<Finding> findings,
        bool advisory,
        bool includeDetails,
        string? baseRef = null,
        string? runAttempt = null,
        string? eventName = null)
    {
        var active = findings.Where(f => !f.IsSuppressed).ToList();
        var ai = summary.Ai ?? AiAuditBuilder.Disabled;
        // New and existing follow run-summary.json Baseline (active findings less EIP-Config and AI findings); null without a baseline.
        var baseline = summary.Baseline is { Provided: true } b ? b : null;
        return new DashboardRecord
        {
            SchemaVersion = SchemaVersion,
            Repository = Clean(summary.Repository),
            PullRequest = summary.PullRequestNumber,
            HeadSha = Clean(summary.HeadSha),
            BaseRef = Cut(Clean(baseRef)),
            EipVersion = Clean(summary.Eip?.Version),
            Event = Event(eventName),
            RunId = Clean(summary.RunId),
            RunAttempt = int.TryParse(runAttempt?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) && attempt > 0 ? attempt : null,
            Timestamp = summary.Timestamp,
            PolicySource = Clean(summary.Policy?.Source),
            Gate = new DashboardGate
            {
                Result = advisory ? "advisory" : summary.GatePassed ? "pass" : "fail",
                GatePassed = summary.GatePassed
            },
            RiskTier = Clean(summary.PrRiskMetrics?.RiskTier) ?? "Low",
            RiskScore = summary.PrRiskMetrics?.RiskScore,
            Counts = new DashboardCounts
            {
                TotalFindings = findings.Count,
                ActiveFindings = active.Count,
                SuppressedFindings = findings.Count - active.Count,
                DismissedFindings = findings.Count(f => f.IsSuppressed && f.SuppressionSource == BaselineDecisions.SuppressionSource),
                BaselineProvided = baseline != null,
                NewFindings = baseline?.NewFindings,
                ExistingFindings = baseline?.ExistingFindings,
                CountsBySeverity = CountBy(active, f => f.Severity.ToString()),
                CountsByPlugin = CountBy(active, f => Clean(f.SourcePlugin) ?? HostPlugin),
                CountsByCategory = CountBy(active, f => Clean(f.Category) ?? "")
            },
            Ai = new DashboardAi
            {
                Enabled = ai.Enabled,
                Status = Clean(ai.Status) ?? AiAuditStatus.Disabled,
                Provider = Clean(ai.Provider),
                Model = Clean(ai.Model),
                InputTokens = ai.InputTokens,
                OutputTokens = ai.OutputTokens,
                EstimatedCost = ai.EstimatedCost,
                Currency = Clean(ai.Currency)
            },
            ReviewEffort = summary.ReviewEffort is { } effort ? new DashboardReviewEffort { Score = effort.Score, Minutes = effort.Minutes } : null,
            MergeRisk = summary.MergeRisk is { } risk ? new DashboardMergeRisk { Level = Clean(risk.Level) ?? "", Sha = MergeRiskMarkdown.IsFullSha(risk.Sha) ? risk.Sha : null } : null,
            Templates = summary.Templates is { } templates
                ? new DashboardTemplates
                {
                    Status = templates.Status,
                    Files = templates.Files.Select(f => new DashboardTemplateFile { Path = Clean(f.Path) ?? "", Kind = f.Kind, Source = f.Source, Status = f.Status, Reason = f.Reason }).ToList()
                }
                : null,
            Details = includeDetails ? Details(findings) : null
        };
    }

    /// <summary><c>pull_request</c> for a pull request run (<c>pull_request</c> or <c>pull_request_target</c>), <c>merge_group</c> for a merge queue run, <c>other</c> for anything else.</summary>
    public static string Event(string? eventName) => eventName?.Trim() switch
    {
        "pull_request" or "pull_request_target" => "pull_request",
        "merge_group" => "merge_group",
        _ => "other"
    };

    /// <summary>The key of <c>countsByPlugin</c> for host and configuration findings, which have no <c>sourcePlugin</c>.</summary>
    public const string HostPlugin = "Host";

    private static SortedDictionary<string, int> CountBy(IEnumerable<Finding> findings, Func<Finding, string> key)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in findings)
        {
            var k = key(f);
            counts[k] = counts.TryGetValue(k, out var n) ? n + 1 : 1;
        }
        return counts;
    }

    private static List<DashboardFinding> Details(IReadOnlyList<Finding> findings) =>
        findings
            .Select(f => new DashboardFinding
            {
                Id = Clean(f.Id) ?? "",
                Fingerprint = Clean(f.FingerprintV2 ?? f.Fingerprint),
                Rule = Clean(f.Rule) ?? "",
                Severity = f.Severity.ToString(),
                File = Clean(f.File),
                Line = f.Line,
                Status = f.Status ?? FindingStatus.New,
                Suppression = f.IsSuppressed ? Clean(f.SuppressionSource) ?? "unknown" : null,
                SourcePlugin = Clean(f.SourcePlugin),
                // The same redacted text as findings.json, on one line; a secret finding never carries its message.
                Message = SecretFindings.IsSecret(f) ? null : Clean(f.Message)
            })
            .OrderBy(d => d.File == null ? 1 : 0)
            .ThenBy(d => d.File, StringComparer.Ordinal)
            .ThenBy(d => d.Line ?? int.MaxValue)
            .ThenBy(d => d.Rule, StringComparer.Ordinal)
            .ThenBy(d => d.Fingerprint, StringComparer.Ordinal)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>Untrusted text on one line: invisible characters go, control characters become spaces, the ends are trimmed. Null or empty gives null.</summary>
    public static string? Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        var text = TextNormaliser.StripUnsafeCharacters(TextNormaliser.StripInvisibleCharacters(value)).Trim();
        return text.Length == 0 ? null : text;
    }

    private static string? Cut(string? value)
    {
        if (value == null || value.Length <= MaxRefLength)
            return value;
        var cut = char.IsHighSurrogate(value[MaxRefLength - 1]) ? MaxRefLength - 1 : MaxRefLength;
        return value[..cut];
    }
}

/// <summary>The dashboard record of one run (<c>dashboard-record.json</c>, schema 1.2).</summary>
public sealed record DashboardRecord
{
    public required string SchemaVersion { get; init; }
    public string? Repository { get; init; }
    public int? PullRequest { get; init; }
    public string? HeadSha { get; init; }
    /// <summary>The base branch of the pull request (<c>GITHUB_BASE_REF</c>); null outside a pull request.</summary>
    public string? BaseRef { get; init; }
    public string? EipVersion { get; init; }
    /// <summary>The kind of run, from <c>GITHUB_EVENT_NAME</c>: <c>pull_request</c>, <c>merge_group</c> or <c>other</c>.</summary>
    public required string Event { get; init; }
    public string? RunId { get; init; }
    /// <summary>The attempt of the workflow run (<c>GITHUB_RUN_ATTEMPT</c>); null outside CI.</summary>
    public int? RunAttempt { get; init; }
    public DateTime Timestamp { get; init; }
    public string? PolicySource { get; init; }
    public required DashboardGate Gate { get; init; }
    public string RiskTier { get; init; } = "Low";
    public int? RiskScore { get; init; }
    public required DashboardCounts Counts { get; init; }
    public required DashboardAi Ai { get; init; }
    public DashboardReviewEffort? ReviewEffort { get; init; }
    /// <summary>The merge risk level and the commit it covers (<c>run-summary.json</c> <c>MergeRisk</c>, schema 1.1); null when <c>report.mergeRisk.enabled</c> is false.</summary>
    public DashboardMergeRisk? MergeRisk { get; init; }
    /// <summary>The template drift (<c>run-summary.json</c> <c>Templates</c>, schema 1.2): the overall status and each managed file. Null only when the run summary has none.</summary>
    public DashboardTemplates? Templates { get; init; }
    /// <summary>One entry per finding, suppressed ones included; null when <c>dashboard.details</c> is false.</summary>
    public IReadOnlyList<DashboardFinding>? Details { get; init; }
}

/// <summary>The gate of the run: <c>pass</c>, <c>fail</c>, or <c>advisory</c> when the run cannot block a merge, and the gate decision itself.</summary>
public sealed record DashboardGate
{
    public required string Result { get; init; }
    public bool GatePassed { get; init; }
}

/// <summary>Finding counts. The <c>countsBy*</c> maps count active findings and are sorted by key.</summary>
public sealed record DashboardCounts
{
    public int TotalFindings { get; init; }
    public int ActiveFindings { get; init; }
    public int SuppressedFindings { get; init; }
    public int DismissedFindings { get; init; }
    /// <summary>True when the run compared with a baseline (run-summary.json <c>Baseline.Provided</c>).</summary>
    public bool BaselineProvided { get; init; }
    /// <summary>run-summary.json <c>Baseline.NewFindings</c>; null without a baseline.</summary>
    public int? NewFindings { get; init; }
    /// <summary>run-summary.json <c>Baseline.ExistingFindings</c>; null without a baseline.</summary>
    public int? ExistingFindings { get; init; }
    public SortedDictionary<string, int> CountsBySeverity { get; init; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, int> CountsByPlugin { get; init; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, int> CountsByCategory { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>The part of the AI audit (<c>run-summary.json</c> <c>Ai</c>) that a dashboard aggregates.</summary>
public sealed record DashboardAi
{
    public bool Enabled { get; init; }
    public required string Status { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public decimal? EstimatedCost { get; init; }
    public string? Currency { get; init; }
}

/// <summary>The score and minutes of the review effort estimate (<c>run-summary.json</c> <c>ReviewEffort</c>).</summary>
public sealed record DashboardReviewEffort
{
    public int Score { get; init; }
    public int Minutes { get; init; }
}

/// <summary>The level and commit of the merge risk (<c>run-summary.json</c> <c>MergeRisk</c>), without its reasons.</summary>
public sealed record DashboardMergeRisk
{
    /// <summary><c>Critical</c>, <c>High</c>, <c>Moderate</c>, <c>Low</c> or <c>Minimal</c>.</summary>
    public required string Level { get; init; }
    /// <summary>The 40-character commit SHA the level covers; null when the run had none.</summary>
    public string? Sha { get; init; }
}

/// <summary>The template drift of the run (<c>run-summary.json</c> <c>Templates</c>), in lower camel case.</summary>
public sealed record DashboardTemplates
{
    /// <summary><c>InSync</c>, <c>Drifted</c>, <c>Missing</c>, <c>NotUsed</c> or <c>Unknown</c>.</summary>
    public required string Status { get; init; }
    /// <summary>Each managed file; empty when the status is <c>NotUsed</c>.</summary>
    public IReadOnlyList<DashboardTemplateFile> Files { get; init; } = [];
}

/// <summary>One managed file of <see cref="DashboardTemplates"/>.</summary>
public sealed record DashboardTemplateFile
{
    public required string Path { get; init; }
    public required string Kind { get; init; }
    public required string Source { get; init; }
    public required string Status { get; init; }
    public string? Reason { get; init; }
}

/// <summary>One finding of <c>details</c>. <c>message</c> is null for a secret finding.</summary>
public sealed record DashboardFinding
{
    public required string Id { get; init; }
    public string? Fingerprint { get; init; }
    public required string Rule { get; init; }
    public required string Severity { get; init; }
    public string? File { get; init; }
    public int? Line { get; init; }
    public required string Status { get; init; }
    public string? Suppression { get; init; }
    public string? SourcePlugin { get; init; }
    public string? Message { get; init; }
}
