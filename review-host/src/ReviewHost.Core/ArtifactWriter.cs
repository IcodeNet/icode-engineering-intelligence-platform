using System.Text.Json;
using System.Text.Json.Nodes;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Writes findings.json, report.md, results.sarif, and optional routing.json (PRD §8.3).
/// </summary>
public static class ArtifactWriter
{
    public const string SchemaVersion = "1.8";

    /// <summary>The form of a finding id in report.md: a v2 fingerprint, 32 lower-case hexadecimal characters.</summary>
    private static readonly System.Text.RegularExpressions.Regex FindingIdPattern =
        new(@"^[0-9a-f]{32}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static void Write(
        string outputDir,
        IReadOnlyList<Finding> findings,
        ArtifactMetadata? metadata = null,
        RoutingResult? routing = null,
        IReadOnlySet<string>? advisoryOnlyPluginNames = null,
        IReadOnlyList<AnalysisLimit>? limits = null,
        Severity minAnnotationSeverity = AnnotationBudget.DefaultMinSeverity,
        ChangeWalkthrough? walkthrough = null,
        CallViewDiagram? callView = null,
        RelatedPullRequestList? relatedPullRequests = null,
        ReviewDetails? reviewDetails = null,
        AgentPromptOptions? agentPrompt = null,
        SinceLastReview? sinceLastReview = null,
        string? runUrlPrefix = null,
        MergeRiskSummary? mergeRisk = null,
        string? commitUrlPrefix = null,
        SecuritySurfaceSummary? securitySurface = null,
        ChangeTypeSummary? changeType = null)
    {
        Directory.CreateDirectory(outputDir);

        var findingsPath = Path.Combine(outputDir, "findings.json");
        var reportPath = Path.Combine(outputDir, "report.md");
        var sarifPath = Path.Combine(outputDir, "results.sarif");

        // The annotation budget: results.sarif (Code Scanning) carries the findings at or above minAnnotationSeverity that name a file;
        // findings.json and report.md carry every finding, and report.md says how many were held back.
        var annotations = AnnotationBudget.Select(findings, minAnnotationSeverity);

        WriteFindingsJson(findingsPath, findings, metadata, advisoryOnlyPluginNames);
        WriteReportMd(reportPath, findings, metadata, limits, annotations, walkthrough, callView, relatedPullRequests, reviewDetails, agentPrompt, sinceLastReview, runUrlPrefix, mergeRisk, commitUrlPrefix, securitySurface, changeType);
        SarifWriter.Write(sarifPath, annotations.Annotated, EipVersion.Current, annotations);
        if (routing != null)
            WriteRoutingJson(Path.Combine(outputDir, "routing.json"), routing);
    }

    /// <summary>
    /// Writes routing.json (PRD §8.3, §15.1.4).
    /// </summary>
    public static void WriteRoutingJson(string path, RoutingResult routing)
    {
        var payload = new
        {
            schemaVersion = SchemaVersion,
            suggestedReviewers = routing.SuggestedReviewers.Select(r => new
            {
                login = r.Login,
                team = r.Team
            }).Where(x => x.login != null || x.team != null).ToList()
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    private static void WriteFindingsJson(string path, IReadOnlyList<Finding> findings, ArtifactMetadata? metadata, IReadOnlySet<string>? advisoryOnlyPluginNames)
    {
        var payload = new
        {
            schemaVersion = SchemaVersion,
            runId = metadata?.RunId,
            repository = metadata?.Repository,
            pullRequest = metadata?.PullRequestNumber,
            timestamp = metadata?.Timestamp ?? DateTime.UtcNow,
            // Enhanced metadata
            baseSha = metadata?.BaseSha,
            headSha = metadata?.HeadSha,
            branch = metadata?.Branch,
            changedFileCount = metadata?.ChangedFileCount,
            diffLineCount = metadata?.DiffLineCount,
            executionDurationMs = metadata?.ExecutionDurationMs,
            changedFiles = metadata?.ChangedFiles,
            pluginOutcomes = metadata?.PluginOutcomes?.Select(o => new
            {
                o.Name, o.Status, o.FindingCount, o.DurationMs
            }).ToList(),
            prRiskMetrics = metadata?.PrRiskMetrics,
            // Audit stamp (present since schema 1.2, so in every current schema): which policy and which EIP build produced this run.
            policy = (metadata?.Stamp is { } stamp) ? new { sha256 = stamp.Policy.Sha256, repoSha256 = stamp.Policy.RepoSha256, source = stamp.Policy.Source } : null,
            eip = (metadata?.Stamp is { } eipStamp) ? new { version = eipStamp.Eip.Version, commit = eipStamp.Eip.Commit } : null,
            // The fixed category and the fix effort are classified once per finding.
            findings = (from f in findings
                        let c = FindingTaxonomy.Classify(f)
                        select new
            {
                f.Id,
                severity = f.Severity.ToString(),
                f.Rule,
                f.Message,
                f.File,
                f.Category,
                // Schema 1.8: the fixed category and the fix effort (FindingTaxonomy), next to the free-text Category.
                standardCategory = c.Category,
                fixEffort = c.FixEffort,
                f.Line,
                f.Suggestion,
                f.Confidence,
                f.Fingerprint,
                // Schema 1.4: line-independent fingerprint and lifecycle status (new | existing).
                fingerprintV2 = f.FingerprintV2,
                status = f.Status ?? FindingStatus.New,
                f.RuleDocUrl,
                f.IsSuppressed,
                f.SuppressionReason,
                f.SuppressionSource,
                // Schema 1.3: the plugin that produced the finding (null for host and configuration findings),
                // and whether the finding can never affect the gate (same rule as GateLogic).
                sourcePlugin = f.SourcePlugin,
                advisoryOnly = !GateLogic.IsGating(f, advisoryOnlyPluginNames)
            }).ToList()
        };

        var options = new JsonSerializerOptions { WriteIndented = true };
        // Optional properties of schema 1.4 that appear only when they apply: a finding's machine-applicable fix, and the policy's
        // review.suggestions.enabled for the workflow step that posts suggestions.
        var root = JsonSerializer.SerializeToNode(payload, options)!.AsObject();
        if (metadata?.SuggestionsEnabled == true)
            root["suggestions"] = new JsonObject { ["enabled"] = true };
        var findingNodes = root["findings"]!.AsArray();
        for (var i = 0; i < findings.Count; i++)
        {
            // Schema 1.5: the login of the reviewer whose recorded dismissal suppresses the finding (SuppressionSource "decision").
            if (findings[i].DecidedBy is { } decidedBy)
                findingNodes[i]!.AsObject()["decidedBy"] = decidedBy;
            // Schema 1.6: true when the finding is an ingested secret-scanner result; written only when true.
            if (findings[i].IsSecret)
                findingNodes[i]!.AsObject()["secret"] = true;
            // Schema 1.7: true when the finding blocks a gating run at any severity (a PrHygiene rule in error mode); written only when true.
            if (findings[i].BlocksAtAnySeverity)
                findingNodes[i]!.AsObject()["blocksAtAnySeverity"] = true;
            if (findings[i].Fix is not { } fix)
                continue;
            findingNodes[i]!.AsObject()["fix"] = new JsonObject
            {
                ["startLine"] = fix.StartLine,
                ["endLine"] = fix.EndLine,
                ["replacementText"] = fix.ReplacementText,
                ["description"] = fix.Description
            };
        }
        File.WriteAllText(path, root.ToJsonString(options));
    }

    private static void WriteReportMd(string path, IReadOnlyList<Finding> findings, ArtifactMetadata? metadata, IReadOnlyList<AnalysisLimit>? limits, AnnotationSelection annotations, ChangeWalkthrough? walkthrough, CallViewDiagram? callView, RelatedPullRequestList? relatedPullRequests, ReviewDetails? reviewDetails, AgentPromptOptions? agentPrompt, SinceLastReview? sinceLastReview, string? runUrlPrefix, MergeRiskSummary? mergeRisk, string? commitUrlPrefix, SecuritySurfaceSummary? securitySurface, ChangeTypeSummary? changeType)
    {
        var suppressedCount = findings.Count(f => f.IsSuppressed);
        var activeCount = findings.Count - suppressedCount;
        var lines = new List<string>
        {
            "# EIP Review Report",
            "",
            $"**Schema version:** {SchemaVersion}",
            $"**Findings count:** {findings.Count}",
        };
        if (suppressedCount > 0)
            lines.Add($"**Suppressed findings:** {suppressedCount}");
        var dismissedCount = findings.Count(IsDismissed);
        if (dismissedCount > 0)
            lines.Add($"**Dismissed findings:** {dismissedCount} (recorded decisions; they do not gate)");
        lines.Add("");

        if (metadata?.RunId != null)
            lines.Add($"**Run ID:** {MarkdownText.Escape(metadata.RunId)}");
        if (metadata?.Repository != null)
            lines.Add($"**Repository:** {MarkdownText.Escape(metadata.Repository)}");
        if (metadata?.PullRequestNumber != null)
            lines.Add($"**PR:** #{metadata.PullRequestNumber}");
        lines.Add("");

        // The merge risk line (report.mergeRisk.enabled), right after the header and above the pre-merge checks, between markers so that the comment can show it after its header.
        MergeRiskMarkdown.AppendSection(lines, mergeRisk, commitUrlPrefix);

        // The security surface rating (report.securitySurface.enabled), folded, right after the merge risk line: fixed text and counts only.
        SecuritySurfaceMarkdown.AppendSection(lines, securitySurface);

        // The change type line (report.changeType.enabled), folded: the kind of change and, for a bug fix, the severity of the issue fixed. Right after the
        // security surface block.
        ChangeTypeMarkdown.AppendSection(lines, changeType);

        // What changed since the last reviewed commit (report.sinceLastReview.enabled), between markers so that the comment can show it after the header and run link.
        SinceLastReviewMarkdown.AppendSection(lines, sinceLastReview, runUrlPrefix);

        // The enabled prHygiene rules as a table (report.preMergeChecks.enabled), right after the header. Display-only: the rule findings decide the gate.
        PreMergeChecksMarkdown.AppendSection(lines, metadata?.PreMergeChecks);

        // The walkthrough of the changed files by area (report.walkthrough.enabled), between markers so that the comment can show it after the findings table.
        WalkthroughMarkdown.AppendSection(lines, walkthrough);

        AppendDimensions(lines, metadata?.PrRiskMetrics);

        // The call view of the changed code (report.sequenceDiagram.enabled): display-only, drawn from the parsed source.
        CallViewMermaid.AppendSection(lines, callView);
        // The related merged pull requests (report.relatedPullRequests.enabled): display-only, read from the git history of the base branch.
        RelatedPullRequestsMarkdown.AppendSection(lines, relatedPullRequests);
        AppendAnalysisLimits(lines, limits);
        AppendAnnotationNote(lines, annotations);

        AppendFindings(lines, findings, metadata, activeCount);

        // The findings as one code block to paste into an AI coding agent (report.agentPrompt): just before the review details.
        AgentPromptMarkdown.AppendSection(lines, findings, agentPrompt);

        // What the run reviewed (report.reviewDetails): the last block of report.md, so the comment ends with it too.
        ReviewDetailsMarkdown.AppendSection(lines, reviewDetails);

        File.WriteAllText(path, string.Join(Environment.NewLine, lines));
    }

    /// <summary>The collapsed "Dimensions" block of the PR risk: the tier, the score and one row per dimension. Nothing when PR risk did not run.</summary>
    private static void AppendDimensions(List<string> lines, PrRiskMetricsSummary? risk)
    {
        if (risk == null)
            return;
        lines.Add("<details>");
        lines.Add("<summary><strong>Dimensions</strong></summary>");
        lines.Add("");
        lines.Add($"**Risk tier:** {MarkdownText.Escape(risk.RiskTier)}");
        if (risk.RiskScore.HasValue)
            lines.Add($"**Risk score:** {risk.RiskScore}/100");
        lines.Add("");
        if (risk.DimensionScores.Count > 0)
        {
            lines.Add("| Dimension | Score | Level | Summary |");
            lines.Add("|-----------|-------|-------|---------|");
            foreach (var d in risk.DimensionScores)
            {
                var levelCell = FormatDimensionLevel(d.Level);
                lines.Add($"| {MarkdownText.EscapeTableCell(d.Name)} | {d.RawScore:F2} | {levelCell} | {MarkdownText.EscapeTableCell(d.Summary)} |");
            }
            lines.Add("");
        }
        lines.Add("</details>");
        lines.Add("");
    }

    /// <summary>The collapsed findings list, every finding with its severity, rule, place, message, suggestion, dismissal, id and docs; or "No findings.".</summary>
    private static void AppendFindings(List<string> lines, IReadOnlyList<Finding> findings, ArtifactMetadata? metadata, int activeCount)
    {
        if (findings.Count == 0)
        {
            lines.Add("No findings.");
            return;
        }
        lines.Add("<details>");
        lines.Add($"<summary><strong>Findings ({activeCount})</strong></summary>");
        lines.Add("");
        var blobBase = BuildGitHubBlobBaseUrl(metadata);
        foreach (var f in findings.OrderByDescending(x => x.Severity).ThenBy(x => x.File))
            AppendFinding(lines, f, blobBase);
        lines.Add("</details>");
    }

    /// <summary>One finding of the findings list: the severity, rule and place, the message, the category and fix effort, then its optional detail lines and a blank line.</summary>
    private static void AppendFinding(List<string> lines, Finding f, string? blobBase)
    {
        var fileRef = FormatFindingFileRef(f, blobBase);
        lines.Add($"- **{f.Severity}** | {MarkdownText.Escape(f.Rule)}{fileRef}");
        lines.Add($"  {MarkdownText.Escape(f.Message)}");
        lines.Add(ClassLine(f));
        AppendFindingDetails(lines, f);
        lines.Add("");
    }

    /// <summary>The category line of one finding: its fixed category and its fix effort (<see cref="FindingTaxonomy"/>), both from fixed lists, so nothing is escaped.</summary>
    internal static string ClassLine(Finding f)
    {
        var c = FindingTaxonomy.Classify(f);
        return $"  Category: {c.Category} · Fix effort: {c.FixEffort}";
    }

    /// <summary>The optional lines of one finding: the suggestion, a recorded dismissal, the stable finding id and the rule documentation link.</summary>
    private static void AppendFindingDetails(List<string> lines, Finding f)
    {
        if (!string.IsNullOrEmpty(f.Suggestion))
            lines.Add($"  Suggestion: {MarkdownText.Escape(f.Suggestion)}");
        // A recorded dismissal: who decided and why. The finding is suppressed, so the findings table of the comment leaves it out.
        if (IsDismissed(f))
            lines.Add($"  Dismissed by {MarkdownText.CodeSpan(f.DecidedBy ?? "")}: {MarkdownText.Escape(f.SuppressionReason)}");
        // The stable finding id (the v2 fingerprint) that a reviewer quotes in `/eip dismiss <id> <reason>` or `/eip accept <id>`.
        if (f.FingerprintV2 != null && FindingIdPattern.IsMatch(f.FingerprintV2))
            lines.Add($"  Finding id: `{f.FingerprintV2}`");
        var docUrl = MarkdownText.SafeUrl(f.RuleDocUrl);
        if (docUrl != null)
            lines.Add($"  Docs: [Rule documentation]({docUrl})");
    }

    /// <summary>True for a finding that a recorded dismissal of the baseline decisions file suppresses.</summary>
    private static bool IsDismissed(Finding f) => f.IsSuppressed && f.SuppressionSource == BaselineDecisions.SuppressionSource;

    /// <summary>
    /// The "Analysis limits" section: one bullet for each place where the analysis was limited. It is written only when there is one, so a run
    /// that was not limited has the report it always had. The comment on the pull request and the job summary carry <c>report.md</c>, so they show it too.
    /// Every text is escaped, because a detail can hold a path or a name taken from the repository, the policy or a scanner file.
    /// </summary>
    internal static void AppendAnalysisLimits(List<string> lines, IReadOnlyList<AnalysisLimit>? limits)
    {
        if (limits == null || limits.Count == 0)
            return;

        lines.Add("## Analysis limits");
        lines.Add("");
        lines.Add($"The analysis was limited in {limits.Count} place(s), so the results may be incomplete there (Troubleshooting: \"Why does my report say analysis was limited?\").");
        lines.Add("");
        foreach (var limit in limits)
        {
            lines.Add($"- **{MarkdownText.Escape(limit.Area)}** ({MarkdownText.Escape(limit.Kind)}): {MarkdownText.Escape(limit.Detail)}");
        }
        lines.Add("");
    }

    /// <summary>
    /// One line that says how many findings are in the report only, because Code Scanning annotations start at <c>report.annotations.minSeverity</c> and need a file.
    /// It is written only when at least one finding was held back, so a run with nothing held back has the report it always had.
    /// </summary>
    internal static void AppendAnnotationNote(List<string> lines, AnnotationSelection annotations)
    {
        if (annotations.HeldBack <= 0)
            return;

        var count = annotations.HeldBack;
        var subject = count == 1 ? "1 finding is" : $"{count} findings are";
        lines.Add($"{subject} in this report only (below the annotation minimum, or with no file): Code Scanning annotations cover findings of {annotations.MinSeverity} or above that name a file (`report.annotations.minSeverity`).");
        lines.Add("");
    }

    /// <summary>Build GitHub blob base URL when repo and ref are available (e.g. https://github.com/owner/repo/blob/abc123).</summary>
    private static string? BuildGitHubBlobBaseUrl(ArtifactMetadata? metadata)
    {
        if (metadata == null || string.IsNullOrWhiteSpace(metadata.Repository) || string.IsNullOrWhiteSpace(metadata.HeadSha))
            return null;
        var repo = MarkdownText.EncodePath(metadata.Repository.Trim());
        var sha = Uri.EscapeDataString(metadata.HeadSha.Trim());
        return $"https://github.com/{repo}/blob/{sha}";
    }

    /// <summary>Format file/line for report: plain text or markdown link when blob base URL is set.</summary>
    private static string FormatFindingFileRef(Finding f, string? blobBaseUrl)
    {
        if (string.IsNullOrEmpty(f.File))
            return "";
        var code = MarkdownText.CodeSpan(f.File);
        var display = f.Line.HasValue ? $"{code} (line {f.Line})" : code;
        if (string.IsNullOrEmpty(blobBaseUrl))
            return " | " + display;
        var pathEncoded = MarkdownText.EncodePath(f.File);
        var url = f.Line.HasValue
            ? $"{blobBaseUrl}/{pathEncoded}#L{f.Line}"
            : $"{blobBaseUrl}/{pathEncoded}";
        return " | [" + display + "](" + url + ")";
    }

    /// <summary>Format dimension level for report: Critical/High = red, Medium = orange, Low = green. Uses shields.io badge so color renders in GitHub PR comments (inline styles in tables are often stripped).</summary>
    private static string FormatDimensionLevel(string level)
    {
        if (string.IsNullOrEmpty(level))
            return "";
        var color = level.ToLowerInvariant() switch
        {
            "critical" => "c32600",
            "high" => "c32600",
            "medium" => "e67700",
            "low" => "2e7d32",
            _ => "6c757d"
        };
        var label = Uri.EscapeDataString(level);
        var url = $"https://img.shields.io/badge/eip-{label}-{color}?style=flat-square";
        return $"![{MarkdownText.Escape(level)}]({url})";
    }
}

/// <summary>Enhanced artifact metadata for analytics and dashboards.</summary>
public sealed record ArtifactMetadata
{
    public string? RunId { get; init; }
    public string? Repository { get; init; }
    public int? PullRequestNumber { get; init; }
    public DateTime? Timestamp { get; init; }

    // Enhanced metadata additions
    public IReadOnlyList<string>? ChangedFiles { get; init; }
    /// <summary>All changed files of the pull request that the host reads (binary and oversized files left out), <c>paths.exclude</c> not applied.</summary>
    public int? ChangedFileCount { get; init; }
    /// <summary>The changed files the checks analyse: <see cref="ChangedFileCount"/> less the files that <c>paths.exclude</c> removes. Null: every changed file is analysed.</summary>
    public int? AnalysedFileCount { get; init; }
    public int? DiffLineCount { get; init; }
    public string? BaseSha { get; init; }
    public string? HeadSha { get; init; }
    public string? Branch { get; init; }
    public long? ExecutionDurationMs { get; init; }
    public IReadOnlyList<PluginOutcome>? PluginOutcomes { get; init; }
    public PrRiskMetricsSummary? PrRiskMetrics { get; init; }
    /// <summary>Effective-policy hash and EIP build identity, written to findings.json and run-summary.json.</summary>
    public RunStamp? Stamp { get; init; }
    /// <summary>True when the effective policy sets <c>review.suggestions.enabled</c>; <c>findings.json</c> then has <c>suggestions: { enabled: true }</c>.</summary>
    public bool SuggestionsEnabled { get; init; }
    /// <summary>The rows of the "Pre-merge checks" block of <c>report.md</c> (<c>report.preMergeChecks.enabled</c>); null leaves the block out. Not written to any JSON artefact.</summary>
    public PreMergeCheckList? PreMergeChecks { get; init; }
}

public sealed record PrRiskMetricsSummary
{
    public int? RiskScore { get; init; }
    public string RiskTier { get; init; } = "Low";
    public int ActivePrRiskFindings { get; init; }
    public IReadOnlyList<string> TriggeredSignals { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, int> SignalCounts { get; init; } = new Dictionary<string, int>();
    public int ChangedFileCount { get; init; }
    public int DiffLineCount { get; init; }
    public bool HasTestImpactGap { get; init; }
    public IReadOnlyList<DimensionScoreEntry> DimensionScores { get; init; } = Array.Empty<DimensionScoreEntry>();
}

public sealed record DimensionScoreEntry
{
    public required string Name { get; init; }
    public double RawScore { get; init; }
    public string Level { get; init; } = "Low";
    public string Summary { get; init; } = "";
}
