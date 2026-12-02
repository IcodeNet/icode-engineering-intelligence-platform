// Load policy, populate context, run plugins in parallel, write artefacts, apply gate.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

// `--version` prints the build version and exits before anything reads the environment.
if (args.Length == 1 && (args[0] == "--version" || args[0] == "-v"))
{
    Console.WriteLine($"EIP Review Host {EipVersion.Informational}");
    return 0;
}

var executionTimer = Stopwatch.StartNew();

var repoRoot = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
var policyPath = Environment.GetEnvironmentVariable("EIP_POLICY_PATH") ?? "policy/policy.yml";
var outputDir = Environment.GetEnvironmentVariable("EIP_OUTPUT") ?? Path.Combine(repoRoot, ".eip", "out");
var baseSha = Environment.GetEnvironmentVariable("EIP_BASE_SHA") ?? Environment.GetEnvironmentVariable("GITHUB_BASE_SHA");
var headSha = Environment.GetEnvironmentVariable("EIP_HEAD_SHA") ?? Environment.GetEnvironmentVariable("GITHUB_HEAD_SHA");

// Configuration warnings: missing optional settings; emit as Info findings + console; never cause step failure.
var configWarnings = new List<string>();

// Resolve repo policy path: repo root (Actions) or review-host root (local run from src/ReviewHost).
var fullRepoPolicyPath = Path.IsPathRooted(policyPath)
    ? policyPath
    : Path.Combine(repoRoot, policyPath);

// A policy path inside the checkout (any source but base) is part of the pull request: refuse a symbolic link, a non-regular file or an oversize file
// (one Info note, no repository policy). A base-commit policy lives under the runner's temporary directory and is not checked.
// A gating run (EIP_ADVISORY_ONLY not true) fails on a refused policy instead of falling back to the base policy; see the exit below.
var policySource = Environment.GetEnvironmentVariable("EIP_POLICY_SOURCE");
var advisoryRun = RepositoryPolicyGuard.ParseAdvisoryOnly(Environment.GetEnvironmentVariable("EIP_ADVISORY_ONLY"));
fullRepoPolicyPath = RepositoryPolicyGuard.Resolve(repoRoot, fullRepoPolicyPath, policySource, out var repositoryPolicyNote, advisoryRun);
var policyRefusalFailsRun = RepositoryPolicyGuard.FailsRun(repositoryPolicyNote, advisoryRun);
if (repositoryPolicyNote != null)
    configWarnings.Add(repositoryPolicyNote);

if (repositoryPolicyNote == null && !File.Exists(fullRepoPolicyPath) && policyPath.TrimStart('/').Replace('\\', '/').StartsWith("policy/", StringComparison.Ordinal))
{
    var reviewHostRoot = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", ".."));
    fullRepoPolicyPath = Path.Combine(reviewHostRoot, "policy", Path.GetFileName(policyPath) ?? "policy.yml");
}

// Resolve base policy path (EIP default). Overlay = base + repo; repo sections override base.
var basePolicyPath = Environment.GetEnvironmentVariable("EIP_BASE_POLICY_PATH");
if (string.IsNullOrWhiteSpace(basePolicyPath))
{
    var reviewHostRoot = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", ".."));
    basePolicyPath = Path.Combine(reviewHostRoot, "policy", "policy.yml");
}
var overlaySetting = Environment.GetEnvironmentVariable("EIP_POLICY_OVERLAY");
var overlayEnabled = PolicyLoader.ParseOverlayEnabled(overlaySetting);
if (PolicyLoader.GetOverlayWarning(overlaySetting) is { } overlayWarning)
    configWarnings.Add(overlayWarning);

// Optional organisation layer: EIP_ORG_POLICY_PATH names a file the workflow fetched from a pinned repository commit outside the checkout.
// Layers: EIP base, organisation, repository. A refused file fails a gating run and is a note in an advisory run; see OrgPolicyLayer.
var orgPolicyPathSetting = Environment.GetEnvironmentVariable("EIP_ORG_POLICY_PATH");
var orgPolicyConfigured = !string.IsNullOrWhiteSpace(orgPolicyPathSetting);
var orgPolicySource = OrgPolicyLayer.CleanSource(Environment.GetEnvironmentVariable("EIP_ORG_POLICY_SOURCE"));
OrgPolicyDocument? orgPolicy = null;
string? orgPolicyNote = null;
if (orgPolicyConfigured)
{
    var orgRefusal = OrgPolicyLayer.Load(repoRoot, orgPolicyPathSetting!.Trim(), out orgPolicy);
    if (orgRefusal != null)
        orgPolicyNote = OrgPolicyLayer.RefusalNote(orgRefusal, advisoryRun);
}
var orgPolicyFailsRun = OrgPolicyLayer.RefusalFailsRun(orgPolicyNote, advisoryRun);
if (orgPolicyNote != null)
    configWarnings.Add(orgPolicyNote);

IReadOnlyList<string> orgLockViolations = Array.Empty<string>();
string effectivePolicyPath;
if (orgPolicy != null)
{
    if (!overlayEnabled)
        configWarnings.Add("EIP_POLICY_OVERLAY is false, which an organisation policy overrides: the base, organisation and repository layers are merged");
    configWarnings.AddRange(OrgPolicyLayer.GetLockWarnings(orgPolicy.Locked));
    effectivePolicyPath = OrgPolicyLayer.Compose(basePolicyPath, orgPolicy, fullRepoPolicyPath, out orgLockViolations, out var policyLayerRefusal);
    // A layer that expands past the node or depth limit is left out: a gating run fails, an advisory run continues without it.
    if (policyLayerRefusal != null)
    {
        var layerNote = OrgPolicyLayer.LayerRefusalNote(policyLayerRefusal, advisoryRun);
        configWarnings.Add(layerNote);
        orgPolicyNote ??= layerNote;
        orgPolicyFailsRun = orgPolicyFailsRun || !advisoryRun;
    }
}
else
{
    effectivePolicyPath = PolicyLoader.GetEffectivePolicyPath(basePolicyPath, fullRepoPolicyPath, overlayEnabled);
}

if (string.IsNullOrEmpty(effectivePolicyPath) || !File.Exists(effectivePolicyPath))
    configWarnings.Add("Policy file missing or not found; using default gate and plugin config.");
if (string.IsNullOrWhiteSpace(baseSha) || string.IsNullOrWhiteSpace(headSha))
    configWarnings.Add("EIP_BASE_SHA or EIP_HEAD_SHA not set; diff and changed files unavailable.");

configWarnings.AddRange(PolicyLoader.GetBooleanWarnings(effectivePolicyPath));
// Unknown sections and keys and wrong types in the effective (merged) policy; reported once, never thrown.
configWarnings.AddRange(PolicyValidator.Validate(effectivePolicyPath));
var gate = PolicyLoader.LoadGate(effectivePolicyPath);

// Lock violations: an Info note by default; with lockViolation: block a Major finding, and a gating run fails (see the exit below).
var orgBlocksRun = orgPolicy != null && OrgPolicyLayer.BlocksRun(orgPolicy.Mode, orgLockViolations.Count, advisoryRun, gate.AdvisoryOnly);
var orgViolationFindings = new List<Finding>();
if (orgPolicy != null && orgLockViolations.Count > 0)
{
    if (orgPolicy.Mode == OrgLockViolationMode.Block)
        orgViolationFindings.AddRange(OrgPolicyLayer.ViolationFindings(orgLockViolations));
    else
        configWarnings.AddRange(orgLockViolations.Select(OrgPolicyLayer.ViolationMessage));
}

// Populate context with changed files and unified diff when base/head refs available.
IReadOnlyList<string> changedFiles = Array.Empty<string>();
string? unifiedDiff = null;
// Where the analysis is limited (a cap, a skip, a time limit, a cut input, excluded files); every check records into it through the context.
var analysisLimits = new AnalysisLimits();
if (!string.IsNullOrWhiteSpace(baseSha) && !string.IsNullOrWhiteSpace(headSha))
{
    var raw = DiffService.GetChangedFiles(repoRoot, baseSha.Trim(), headSha.Trim());
    changedFiles = DiffService.FilterForReview(repoRoot, raw, analysisLimits);  // skip binaries and files over EIP_MAX_FILE_BYTES
    unifiedDiff = DiffService.GetUnifiedDiff(repoRoot, baseSha.Trim(), headSha.Trim());
}
var prTitle = Environment.GetEnvironmentVariable("EIP_PR_TITLE");
var prBody = Environment.GetEnvironmentVariable("EIP_PR_BODY");
var context = new ReviewContext { RepoRoot = repoRoot, ChangedFiles = changedFiles, UnifiedDiff = unifiedDiff, PolicyPath = effectivePolicyPath, PrTitle = prTitle, PrBody = prBody, Limits = analysisLimits };

// paths.exclude: generated, vendored and lock files are removed from the file list and the diff before any check runs.
// SecretScan and SARIF ingest still read the whole change (ReviewContext.AllChangedFiles); secretScan.excludePaths removes a path from the secret scan.
var pathsConfig = PolicyLoader.LoadPaths(effectivePolicyPath);
configWarnings.AddRange(pathsConfig.Warnings);
configWarnings.AddRange(PolicyLoader.LoadSecretScan(effectivePolicyPath).Warnings);
context = PathExclusion.Apply(context, pathsConfig.Exclude);
var excludedFileCount = context.AllChangedFiles.Count - context.ChangedFiles.Count;

// Full work-item context (host + Azure DevOps API or MCP). When fetchFullContext and org/project/credential set, enrich context. Credentials from env (PAT) or az CLI only; never from policy.
var businessContext = PolicyLoader.LoadBusinessContext(effectivePolicyPath);
if (businessContext.Enabled && businessContext.FetchFullContext)
{
    var org = businessContext.AzureDevOpsOrg?.Trim() ?? Environment.GetEnvironmentVariable("EIP_AZURE_DEVOPS_ORG")?.Trim();
    var project = businessContext.AzureDevOpsProject?.Trim() ?? Environment.GetEnvironmentVariable("EIP_AZURE_DEVOPS_PROJECT")?.Trim();
    var credential = AzureDevOpsCredentialResolver.GetCredential(); // PAT from env or az account get-access-token; never log
    var prText = string.Join("\n", new[] { prTitle, prBody }.Where(s => !string.IsNullOrWhiteSpace(s)));
    var workItemIds = WorkItemIdParser.ParseAzureDevOpsIds(prText);
    // Notes name what is missing and never a value; the credential is not part of any message.
    var workItemNotes = WorkItemContextSetup.SkipNotes(workItemIds.Count > 0, org, project, credential != null);
    if (workItemIds.Count > 0 && workItemNotes.Count == 0 && credential != null)
    {
        IWorkItemContextProvider provider = new AzureDevOpsApiWorkItemProvider();
        var summary = provider.GetContextAsync(workItemIds, org!, project!, credential).GetAwaiter().GetResult();
        if (summary != null)
        {
            context = context with { LinkedWorkItemSummary = summary };
            Console.WriteLine($"Work item context loaded: {summary.Primary.Count} primary ({string.Join(", ", summary.Primary.Select(p => $"#{p.Id}"))}).");
        }
        else
            Console.WriteLine("Work item context: fetch returned no data (check credential and org/project).");
    }
    foreach (var note in workItemNotes)
    {
        Console.WriteLine($"Work item context skipped: {note}");
        configWarnings.Add(note);
    }
}

// Optional config warnings (no step failure; report still generated).
if (!string.IsNullOrEmpty(effectivePolicyPath) && File.Exists(effectivePolicyPath))
{
    var incidentFeedback = PolicyLoader.LoadIncidentFeedback(effectivePolicyPath);
    if (incidentFeedback.Enabled && string.IsNullOrWhiteSpace(incidentFeedback.IncidentDataPath))
        configWarnings.Add("incidentFeedback enabled but incidentDataPath is empty; incident correlation will produce no findings.");
    configWarnings.AddRange(PolicyLoader.GetAIConfigWarnings(effectivePolicyPath));
    var aiConfig = PolicyLoader.LoadAIConfig(effectivePolicyPath);
    if (aiConfig.Enabled)
        configWarnings.AddRange(ReviewHost.Plugins.AiClientFactory.GetConfigWarnings(aiConfig));
}

// V1 plugins. filter by policy plugins.enabled (missing = enabled). AICodeReviewPlugin replaces ReasoningStub.
var prRiskPlugin = new ReviewHost.Plugins.PrRiskPlugin();
var allPlugins = new IReviewPlugin[]
{
    new ReviewHost.Plugins.ArchitectureBoundaryPlugin(),
    new ReviewHost.Plugins.SecretScanPlugin(),
    new ReviewHost.Plugins.CustomRulesPlugin(),
    new ReviewHost.Plugins.SarifIngestPlugin(),
    new ReviewHost.Plugins.TestExpectationPlugin(),
    prRiskPlugin,
    new ReviewHost.Plugins.CrossRepoBoundaryPlugin(),
    new ReviewHost.Plugins.WorkItemLinkagePlugin(),
    new ReviewHost.Plugins.IncidentCorrelationPlugin(),
    new ReviewHost.Plugins.AICodeReviewPlugin(),
    new ReasoningStubPlugin()
};
var pluginConfig = PolicyLoader.LoadPluginConfig(effectivePolicyPath);
foreach (var ignoredAi in PolicyLoader.LoadIgnoredAIAdvisoryOverrides(effectivePolicyPath))
    configWarnings.Add($"plugins.{ignoredAi}.advisoryOnly: false is ignored; AI findings never gate a merge.");
var plugins = allPlugins.Where(p => !pluginConfig.TryGetValue(p.Name, out var enabled) || enabled).ToList();
var pluginTimeout = gate.PluginTimeoutSeconds > 0
    ? TimeSpan.FromSeconds(gate.PluginTimeoutSeconds)
    : TimeSpan.FromSeconds(30);
// One deadline of ai.timeoutSeconds covers every AI call of the run, the ai.fallback chain and the repair call included, and each call is cancelled at it.
// The plugin may run that long plus a margin, so the runner never reports a timeout for a call that is still within its own limit.
var aiTimeoutConfig = PolicyLoader.LoadAIConfig(effectivePolicyPath);
if (aiTimeoutConfig.Enabled)
    pluginTimeout = TimeSpan.FromSeconds(Math.Max(pluginTimeout.TotalSeconds, aiTimeoutConfig.TimeoutSeconds + 5));
// Use RunWithOutcomes for per-plugin metadata
var (rawFindings, pluginOutcomes) = PluginRunner.RunWithOutcomes(plugins, context, pluginTimeout);

// AI audit: count the AI findings, drop those below ai.minConfidence (the host decides, not the plugin) and build the run-summary Ai block.
// ai.enabled false gives the { Enabled: false } block; the plugin records tokens, prompt hash and redaction counts on context.AiAudit.
var aiAuditConfig = PolicyLoader.LoadAIConfig(effectivePolicyPath);
var aiFindingsReturned = rawFindings.Count(AiAuditBuilder.IsAiFinding);
var findings = AiAuditBuilder.DropBelowMinConfidence(rawFindings, aiAuditConfig.MinConfidence, out var aiFindingsBelowMin).ToList() as IReadOnlyList<Finding>;
// A fix repeats the text of its source line, so no finding gets a fix on a line that the secret scan flagged.
findings = FixGuard.RemoveFixesOnSecretLines(findings!);
var aiPluginFailed = pluginOutcomes.Any(o => o.Name == AIPluginNames.AICodeReview && o.Status != "success");
var aiAudit = AiAuditBuilder.Build(aiAuditConfig, context.AiAudit.Call, aiFindingsReturned, aiFindingsBelowMin, aiPluginFailed);

// When work item context was truncated, add advisory findings so the user is warned.
if (context.LinkedWorkItemSummary is { TruncationWarnings: var warnings } && warnings.Count > 0)
{
    var truncationFindings = warnings.Select(w => new Finding
    {
        Id = "WorkItemContext-Truncated",
        Severity = Severity.Info,
        Rule = "WorkItemContext",
        Message = w,
        File = "",
        Category = "BusinessContext",
        Confidence = 1.0
    }).ToList();
    findings = findings!.Concat(truncationFindings).ToList();
}

// Optional baseline: a previous findings.json or baseline.json named by EIP_BASELINE_PATH. Without one every finding is new.
IReadOnlySet<string>? baselineFingerprints = null;
var baselinePath = Environment.GetEnvironmentVariable("EIP_BASELINE_PATH");
if (!string.IsNullOrWhiteSpace(baselinePath))
{
    baselineFingerprints = BaselineStore.Load(baselinePath.Trim(), out var baselineError, repoRoot);
    if (baselineFingerprints == null)
        configWarnings.Add($"EIP_BASELINE_PATH: the baseline {baselineError}; every finding is treated as new.");
}

// Configuration warnings as Info findings (no step failure; appear in report).
if (configWarnings.Count > 0)
{
    var configFindings = ConfigFindings.FromWarnings(configWarnings).ToList();
    findings = findings!.Concat(configFindings).ToList();
}

if (orgViolationFindings.Count > 0)
    findings = findings!.Concat(orgViolationFindings).ToList();

// Apply suppressions (inline eip-ignore + policy-level) before gate and artifact write
var policySuppressions = PolicyLoader.LoadSuppressions(effectivePolicyPath);
var allowInlineSuppressions = PolicyLoader.LoadInlineSuppressionsEnabled(effectivePolicyPath);
findings = SuppressionEngine.Apply(findings, repoRoot, changedFiles, policySuppressions, allowInline: allowInlineSuppressions, readSkips: context.ReadSkips).ToList();

// One combined Info note for every changed file that a plugin or the suppression scan skipped as unsafe to read (symbolic link, over 2 MB).
if (context.ReadSkips.ToNote("Safe file reads") is { } readSkipNote)
    findings = findings.Concat(ConfigFindings.FromWarnings(new[] { readSkipNote + "; checks that read file content do not see them" })).ToList();
context.ReadSkips.AddTo(context.Limits);

// Compute fingerprints for findings that don't already have one
findings = FingerprintHelper.PopulateFingerprints(findings).ToList();
findings = FingerprintHelper.PopulateFingerprintsV2(findings).ToList();
var (statusFindings, baselineSummary) = BaselineStore.Apply(findings, baselineFingerprints);
findings = statusFindings;

executionTimer.Stop();

// Enhanced metadata for analytics and dashboards
var diffLineCount = unifiedDiff != null ? unifiedDiff.Split('\n').Length : 0;
var metadata = new ArtifactMetadata
{
    RunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
    Repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"),
    PullRequestNumber = int.TryParse(Environment.GetEnvironmentVariable("GITHUB_EVENT_PULL_REQUEST_NUMBER"), out var pr) ? pr : null,
    Timestamp = DateTime.UtcNow,
    ChangedFiles = changedFiles,
    ChangedFileCount = changedFiles.Count,
    AnalysedFileCount = context.ChangedFiles.Count,
    DiffLineCount = diffLineCount,
    BaseSha = baseSha?.Trim(),
    HeadSha = headSha?.Trim(),
    Branch = Environment.GetEnvironmentVariable("GITHUB_HEAD_REF"),
    ExecutionDurationMs = executionTimer.ElapsedMilliseconds,
    PluginOutcomes = pluginOutcomes,
    // review.suggestions.enabled of the effective policy; the workflow step that posts suggestions reads it from findings.json.
    SuggestionsEnabled = PolicyLoader.LoadReviewSuggestions(effectivePolicyPath).Enabled,
    // Audit stamp: effective-policy hash, policy source and EIP build (the workflow sets EIP_POLICY_SOURCE, EIP_COMMIT and EIP_REF).
    Stamp = RunStampBuilder.Build(
        effectivePolicyPath,
        policySource,
        Environment.GetEnvironmentVariable("EIP_COMMIT"),
        Environment.GetEnvironmentVariable("EIP_REF"),
        System.Reflection.Assembly.GetExecutingAssembly(),
        fullRepoPolicyPath)
};
metadata = metadata with
{
    PrRiskMetrics = PrRiskMetricsBuilder.Build(
        findings,
        metadata.ChangedFileCount ?? 0,
        metadata.DiffLineCount ?? 0,
        prRiskPlugin.LastAggregatedResult)
};

// optional routing.json from CODEOWNERS + changed files
var routing = CodeownersParser.GetSuggestedReviewers(repoRoot, context.AllChangedFiles);
var advisoryOnlyPlugins = PolicyLoader.LoadAdvisoryOnlyPluginNames(effectivePolicyPath);
// Every check has finished: the limits of the run go to report.md and run-summary.json.
var analysisLimitList = context.Limits.Snapshot();
ArtifactWriter.Write(outputDir, findings, metadata, routing, advisoryOnlyPlugins, analysisLimitList);
BaselineStore.Write(outputDir, findings, metadata);

// A refused repository policy fails a gating run. EIP-Config findings never gate and a policy suppression could hide a new rule,
// so the host decides here, after the artefacts are written, and records the failure in run-summary.json.
var passed = GateLogic.Passes(findings, gate, advisoryOnlyPlugins) && !policyRefusalFailsRun && !orgPolicyFailsRun && !orgBlocksRun;

// Write run summary
OrgPolicySummary? orgSummary = !orgPolicyConfigured
    ? null
    : orgPolicy == null
        ? new OrgPolicySummary { Applied = false, Source = orgPolicySource }
        : new OrgPolicySummary
        {
            Applied = true,
            Source = orgPolicySource,
            Sha256 = orgPolicy.Sha256,
            LockViolation = orgPolicy.Mode == OrgLockViolationMode.Block ? "block" : "warn",
            LockPresets = orgPolicy.Presets,
            Locked = orgPolicy.Locked,
            LockViolations = orgLockViolations
        };
var runSummary = RunSummaryWriter.Build(findings, metadata, passed, aiAudit, baselineSummary, orgSummary, analysisLimitList);
RunSummaryWriter.Write(outputDir, runSummary);

// Persist to Azure Blob Storage: only when the policy enables persistence and a connection string is present
var persistenceConfig = PolicyLoader.LoadPersistenceConfig(effectivePolicyPath);
var storageConnectionString = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING");
var connectionStringPresent = !string.IsNullOrWhiteSpace(storageConnectionString);
if (persistenceConfig.Enabled && !connectionStringPresent)
    configWarnings.Add("Persistence enabled in policy but AZURE_STORAGE_CONNECTION_STRING not set; upload skipped.");
else if (!persistenceConfig.Enabled && connectionStringPresent)
    Console.WriteLine("Blob persistence: skipped (persistence.enabled is not true in the policy; AZURE_STORAGE_CONNECTION_STRING is ignored).");
if (BlobPersistenceService.ShouldPersist(persistenceConfig, connectionStringPresent))
{
    BlobPersistenceService.UploadAsync(
        storageConnectionString!,
        persistenceConfig.ContainerName,
        outputDir,
        metadata?.Repository,
        metadata?.RunId).GetAwaiter().GetResult();
}

if (policyRefusalFailsRun)
{
    Console.Error.WriteLine($"EIP gate failed: {repositoryPolicyNote}");
    return 1;
}

if (orgPolicyFailsRun)
{
    Console.Error.WriteLine($"EIP gate failed: {orgPolicyNote}");
    return 1;
}

if (orgBlocksRun)
{
    Console.Error.WriteLine($"EIP gate failed: the repository policy sets {orgLockViolations.Count} key(s) that the organisation policy locks (lockViolation: block): {string.Join(", ", orgLockViolations)}");
    return 1;
}

if (!passed)
{
    Console.Error.WriteLine($"EIP gate failed: worst severity >= {gate.FailThreshold}");
    return 1;
}

if (configWarnings.Count > 0)
{
    Console.WriteLine("EIP configuration warnings (optional settings missing; report still generated):");
    foreach (var w in configWarnings)
        Console.WriteLine($"  - {w}");
}

var suppressedCount = findings.Count(f => f.IsSuppressed);
var suppressedNote = suppressedCount > 0 ? $"; {suppressedCount} suppressed" : "";
var analysedNote = $", {context.ChangedFiles.Count} analysed" + (excludedFileCount > 0 ? $" ({excludedFileCount} excluded by paths.exclude)" : "");
var routingNote = routing.SuggestedReviewers.Count > 0 ? $"; routing.json ({routing.SuggestedReviewers.Count} suggested reviewer(s))" : "";
Console.WriteLine($"EIP Review Host ({EipVersion.Informational}): wrote findings.json, report.md, results.sarif, run-summary.json, routing.json to {outputDir}; {changedFiles.Count} changed file(s){analysedNote}; {findings.Count} finding(s){suppressedNote}; gate passed{routingNote}.");
return 0;
