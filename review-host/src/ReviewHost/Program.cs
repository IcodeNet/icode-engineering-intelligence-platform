// Load policy, populate context, run plugins in parallel, write artefacts, apply gate.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ReviewHost;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

// `--version` prints the build version and exits before anything reads the environment.
if (args.Length == 1 && (args[0] == "--version" || args[0] == "-v"))
{
    Console.WriteLine($"EIP Review Host {EipVersion.Informational}");
    return 0;
}

// `--fix` proposes AI fixes for findings of a review run (fix-proposals.json, fix-summary.json) and exits; it pushes nothing and runs nothing from the checkout.
if (FixCommandLine.IsFixCommand(args))
    return FixCommand.Run(args, Console.Out, Console.Error, Directory.GetCurrentDirectory(), Environment.GetEnvironmentVariable);

// `--init-policy` writes a starter policy, `--explain-policy` prints the effective policy, `--render-templates` writes the PR template and issue forms and
// `--dry-run-pr-hygiene` tries the prHygiene rules of a file on a saved title and description; all exit before a review run starts and make no network call.
if (PolicyCommandLine.IsPolicyCommand(args))
    return PolicyCommands.Run(args, Console.Out, Console.Error, Directory.GetCurrentDirectory(), Environment.GetEnvironmentVariable);

// The tokens of the linked issue check (EIP_ISSUES_TOKEN and EIP_ISSUES_OTHER_TOKEN) are read and removed from the environment before anything else runs,
// so no child process (git for the diff, az for the Azure DevOps credential) and no plugin inherits them.
var issueTokens = GitHubIssueTokens.TakeFromEnvironment();
// The same for the tokens of the one-pull-request override (EIP_OVERRIDE_TOKEN and EIP_ORG_READ_TOKEN).
var overrideTokens = GitHubOverrideTokens.TakeFromEnvironment();

var executionTimer = Stopwatch.StartNew();
// The host's wall clock for the Cost block of run-summary.json: from here to the end of the artefact writing.
var hostClock = Stopwatch.StartNew();

var repoRoot = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") ?? Directory.GetCurrentDirectory();
var policyPath = Environment.GetEnvironmentVariable("EIP_POLICY_PATH") ?? "policy/policy.yml";
var outputDir = Environment.GetEnvironmentVariable("EIP_OUTPUT") ?? Path.Combine(repoRoot, ".eip", "out");
var baseSha = Environment.GetEnvironmentVariable("EIP_BASE_SHA") ?? Environment.GetEnvironmentVariable("GITHUB_BASE_SHA");
var headSha = Environment.GetEnvironmentVariable("EIP_HEAD_SHA") ?? Environment.GetEnvironmentVariable("GITHUB_HEAD_SHA");

// Configuration warnings: missing optional settings; emit as Info findings + console; never cause step failure.
var configWarnings = new List<string>();

// The layers of the policy: EIP base, optional organisation policy, repository policy (see PolicyComposer; `--explain-policy` composes the same way).
// A policy path inside the checkout (any source but base) is part of the pull request and must pass the file checks of RepositoryPolicyGuard.
// A gating run (EIP_ADVISORY_ONLY not true) fails on a refused policy instead of falling back to the base policy; see the exit below.
var policySource = Environment.GetEnvironmentVariable("EIP_POLICY_SOURCE");
var advisoryRun = RepositoryPolicyGuard.ParseAdvisoryOnly(Environment.GetEnvironmentVariable("EIP_ADVISORY_ONLY"));
var orgPolicySource = OrgPolicyLayer.CleanSource(Environment.GetEnvironmentVariable("EIP_ORG_POLICY_SOURCE"));
var composition = PolicyComposer.Compose(new PolicyCompositionRequest
{
    RepoRoot = repoRoot,
    PolicyPath = policyPath,
    PolicySource = policySource,
    AdvisoryRun = advisoryRun,
    BasePolicyPath = Environment.GetEnvironmentVariable("EIP_BASE_POLICY_PATH"),
    OverlaySetting = Environment.GetEnvironmentVariable("EIP_POLICY_OVERLAY"),
    OrgPolicyPath = Environment.GetEnvironmentVariable("EIP_ORG_POLICY_PATH"),
    OrgPolicySource = Environment.GetEnvironmentVariable("EIP_ORG_POLICY_SOURCE")
});
var fullRepoPolicyPath = composition.FullRepoPolicyPath;
var repositoryPolicyNote = composition.RepositoryPolicyNote;
var policyRefusalFailsRun = composition.PolicyRefusalFailsRun;
var orgPolicyConfigured = composition.OrgPolicyConfigured;
var orgPolicy = composition.OrgPolicy;
var orgPolicyNote = composition.OrgPolicyNote;
var orgPolicyFailsRun = composition.OrgPolicyFailsRun;
var orgLockViolations = composition.OrgLockViolations;
var effectivePolicyPath = composition.EffectivePolicyPath;
configWarnings.AddRange(composition.Warnings);

if (string.IsNullOrWhiteSpace(baseSha) || string.IsNullOrWhiteSpace(headSha))
    configWarnings.Add("EIP_BASE_SHA or EIP_HEAD_SHA not set; diff and changed files unavailable.");

// Boolean spellings, then unknown sections and keys and wrong types in the effective (merged) policy; reported once, never thrown.
configWarnings.AddRange(PolicyDiagnostics.StructureWarnings(effectivePolicyPath));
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
// The paths the file filter leaves out, with their reasons; the walkthrough names the binary ones and those over the size limit.
IReadOnlyList<ReviewSkippedFile> skippedFiles = Array.Empty<ReviewSkippedFile>();
string? unifiedDiff = null;
// Every path the pull request changes, before the file filter and paths.exclude (deleted, binary and oversized files included): the scope check compares all of them.
IReadOnlyList<string>? pullRequestPaths = null;
// The commit the diff starts from (the merge base when the checkout holds it), where the related pull requests section blames the edited or removed lines.
string? diffFrom = null;
// Where the analysis is limited (a cap, a skip, a time limit, a cut input, excluded files); every check records into it through the context.
var analysisLimits = new AnalysisLimits();
// A git failure (a broken .git file, a missing commit, an untrusted checkout) is recorded, and fails a gating run: an empty change is never a passing review.
var gitFailureFailsRun = false;
if (DiffService.GitTimeoutWarning(Environment.GetEnvironmentVariable("EIP_GIT_TIMEOUT_SECONDS")) is { } gitTimeoutNote)
    configWarnings.Add(gitTimeoutNote);
if (!string.IsNullOrWhiteSpace(baseSha) && !string.IsNullOrWhiteSpace(headSha))
{
    var change = DiffService.ReadChange(repoRoot, baseSha.Trim(), headSha.Trim());
    var raw = change.Files;
    pullRequestPaths = raw;
    var filtered = DiffService.Filter(repoRoot, raw, analysisLimits);  // skip binaries and files over EIP_MAX_FILE_BYTES
    changedFiles = filtered.Kept;
    skippedFiles = filtered.Skipped;
    unifiedDiff = change.Diff;
    diffFrom = change.From;
    if (change.RangeNote is { } rangeNote)
        analysisLimits.Record("Diff", AnalysisLimitKinds.Skip, rangeNote);
    if (change.Failure is { } gitFailure)
        gitFailureFailsRun = DiffService.RecordFailure(gitFailure, analysisLimits, configWarnings, gating: !advisoryRun && !gate.AdvisoryOnly);
}
var prTitle = Environment.GetEnvironmentVariable("EIP_PR_TITLE");
var prBody = Environment.GetEnvironmentVariable("EIP_PR_BODY");
var context = new ReviewContext { RepoRoot = repoRoot, ChangedFiles = changedFiles, UnifiedDiff = unifiedDiff, PolicyPath = effectivePolicyPath, PolicySource = policySource, RepositoryPolicyPath = fullRepoPolicyPath, PrTitle = prTitle, PrBody = prBody, BaseSha = baseSha?.Trim(), Limits = analysisLimits, PullRequestPaths = pullRequestPaths };

// paths.exclude: generated, vendored and lock files are removed from the file list and the diff before any check runs.
// SecretScan and SARIF ingest still read the whole change (ReviewContext.AllChangedFiles); secretScan.excludePaths removes a path from the secret scan.
var pathsConfig = PolicyLoader.LoadPaths(effectivePolicyPath);
configWarnings.AddRange(pathsConfig.Warnings);
configWarnings.AddRange(PolicyLoader.LoadSecretScan(effectivePolicyPath).Warnings);
// report.annotations.minSeverity: the annotation budget of results.sarif; a value that is not a severity name is a note and uses Minor.
var reportAnnotations = PolicyLoader.LoadReportAnnotations(effectivePolicyPath);
configWarnings.AddRange(reportAnnotations.Warnings);
context = PathExclusion.Apply(context, pathsConfig.Exclude);
// The Review details block names every path the file filter leaves out; one that paths.exclude also matches shows the policy reason.
var filterSkippedFiles = skippedFiles;
// A binary or oversize file that paths.exclude removes is not named in the walkthrough either.
skippedFiles = PathExclusion.RemoveExcluded(skippedFiles, pathsConfig.Exclude);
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

// prHygiene.linkedIssue: the host reads the issues the pull request closes before any check runs, so the GitHub token stays here and never reaches a plugin.
// The tokens were taken from the environment at the start (issueTokens). Only counts are printed, never a token or issue text.
// The scope check reads the "Affected areas" field of the same issues (prHygiene.scope.sources: linkedIssue), so the lookup also runs when only that check is on.
var hygieneConfig = PolicyLoader.LoadPrHygiene(effectivePolicyPath);
var linkedIssueRule = hygieneConfig.LinkedIssue;
var prHygienePluginOn = !(PolicyLoader.LoadPluginConfig(effectivePolicyPath).TryGetValue(ReviewHost.Skills.PrHygieneSkill.PluginName, out var prHygieneOn) && !prHygieneOn);
if ((linkedIssueRule.Enabled || hygieneConfig.Scope is { Enabled: true, UseLinkedIssue: true }) && prHygienePluginOn && !string.IsNullOrWhiteSpace(prTitle))
{
    using var issueProvider = new GitHubIssueProvider(apiBaseUrl: Environment.GetEnvironmentVariable("GITHUB_API_URL"));
    var linkedIssues = LinkedIssueLookupRunner.RunAsync(linkedIssueRule, prTitle, prBody, Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"), issueProvider, issueTokens,
        serverUrl: Environment.GetEnvironmentVariable("GITHUB_SERVER_URL"))
        .GetAwaiter().GetResult();
    context = context with { LinkedIssues = linkedIssues };
    Console.WriteLine($"Linked issues: {linkedIssues.TotalReferences} closing reference(s), {linkedIssues.References.Count(r => r.Status == LinkedIssueStatus.Read)} read, {linkedIssues.References.Count(r => r.Status == LinkedIssueStatus.NotChecked) + linkedIssues.ReferencesBeyondCap} not checked.");
}

// Optional config warnings (no step failure; report still generated).
configWarnings.AddRange(PolicyDiagnostics.FeatureWarnings(effectivePolicyPath));

// templates.pullRequest.source: repo-file makes the repository's own PR template the definition. It is read at the base commit with git cat-file blob, never from the
// pull request, so a pull request is judged by the template it started from. A missing or oversized file is a note. The template is worked out once here: the
// description check (PrHygiene) and the Pre-merge checks row both use this value, so they always agree and the base commit is read once.
var templatesConfig = PolicyLoader.LoadTemplates(effectivePolicyPath);
var resolvedPullRequestTemplate = templatesConfig.Defined ? EffectiveTemplate.Resolve(templatesConfig, new GitBaseCommitReader(repoRoot, baseSha)) : null;
if (templatesConfig.PullRequest.Source == TemplateSource.RepoFile && !string.IsNullOrWhiteSpace(baseSha) && resolvedPullRequestTemplate != null
    && TemplateNotes.ForRepoFile(resolvedPullRequestTemplate) is { } templateNote)
    configWarnings.Add(templateNote);
// Template drift, on every run: each file the templates section manages, read at the base commit, against the effective policy. A run of the default branch
// (the whole-tree baseline run, whose base is the empty tree) reads the default branch's own commit instead. Templates-Drift and Templates-Missing are Info
// and never block; a base commit that is not in the checkout gives Unknown and one base-unavailable Analysis limits entry.
var runEventName = Environment.GetEnvironmentVariable(DashboardRecordWriter.EventNameVariable);
var defaultBranchRun = TemplateDrift.IsDefaultBranchRun(runEventName, Environment.GetEnvironmentVariable("GITHUB_REF"), Environment.GetEnvironmentVariable(TemplateDrift.DefaultBranchVariable));
var templatesDrift = TemplateDrift.Check(templatesConfig, new GitBaseCommitReader(repoRoot, defaultBranchRun ? headSha : baseSha));
TemplateDrift.RecordLimits(templatesDrift, analysisLimits);
var templateFindings = TemplateDrift.Findings(templatesDrift, context.AllChangedFiles, DashboardRecordWriter.Event(runEventName) == "pull_request", defaultBranchRun);

// prHygiene.docstrings: the docstring coverage of the changed functions is measured once here, from the analysed files and the diff, so the check (PrHygiene)
// and the Pre-merge checks row count the same functions and each changed file is parsed once. Measured only when the check will run.
ReviewHost.Skills.DocstringCoverage? docstringCoverage = hygieneConfig.Docstrings.Enabled && prHygienePluginOn && !string.IsNullOrWhiteSpace(prTitle)
    ? ReviewHost.Skills.DocstringCoverageCheck.Measure(hygieneConfig.Docstrings, repoRoot, context.ChangedFiles, context.UnifiedDiff, context.ReadSkips, context.Limits)
    : null;

// V1 plugins. filter by policy plugins.enabled (missing = enabled). AICodeReviewPlugin replaces ReasoningStub.
var prRiskPlugin = new ReviewHost.Plugins.PrRiskPlugin();
var allPlugins = new IReviewPlugin[]
{
    new ReviewHost.Plugins.ArchitectureBoundaryPlugin(),
    new ReviewHost.Plugins.SecretScanPlugin(),
    new ReviewHost.Plugins.CustomRulesPlugin(),
    new ReviewHost.Plugins.ActionPinningPlugin(),
    new ReviewHost.Plugins.SarifIngestPlugin(),
    new ReviewHost.Plugins.TestExpectationPlugin(),
    new ReviewHost.Plugins.ChangedLineCoveragePlugin(),
    new ReviewHost.Plugins.DependencyReviewPlugin(),
    new ReviewHost.Plugins.AiInventoryPlugin(),
    new ReviewHost.Plugins.PortabilityPlugin(),
    prRiskPlugin,
    new ReviewHost.Plugins.CrossRepoBoundaryPlugin(),
    new ReviewHost.Plugins.WorkItemLinkagePlugin(),
    new ReviewHost.Plugins.PrHygienePlugin(resolvedPullRequestTemplate, docstringCoverage),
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
// ai.pathNotes beyond the limits: one Info EIP-Config note per run. The selection is the one the AI plugin made for the same changed files.
if (aiAuditConfig.Enabled && AiPathNotes.ConfigNote(aiAuditConfig.PathNotes, context.ChangedFiles, AiPathNotes.IsTrusted(policySource, fullRepoPolicyPath, repoRoot)) is { } pathNotesNote)
    configWarnings.Add(pathNotesNote);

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

// Optional baseline decisions: the reviewed /eip dismiss decisions, read from the base commit copy named by EIP_DECISIONS_PATH (outside the checkout).
// Under a policy that the pull request controls the file is not read. Any problem is an Info note; the dismissals apply after the fingerprints below.
var baselineDecisions = BaselineDecisions.Load(Environment.GetEnvironmentVariable(BaselineDecisions.PathVariable), policySource, repoRoot, DateTime.UtcNow.Date);
configWarnings.AddRange(baselineDecisions.Notes);

// Configuration warnings as Info findings (no step failure; appear in report).
if (configWarnings.Count > 0)
{
    var configFindings = ConfigFindings.FromWarnings(configWarnings).ToList();
    findings = findings!.Concat(configFindings).ToList();
}

if (orgViolationFindings.Count > 0)
    findings = findings!.Concat(orgViolationFindings).ToList();

if (templateFindings.Count > 0)
    findings = findings!.Concat(templateFindings).ToList();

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
// A recorded dismissal suppresses its finding (SuppressionSource "decision"), so it does not gate and report.md lists it as dismissed.
// A dismissal never applies to a secret, a Blocker or a pull-request-level finding; matches of those are counted in one Info note.
findings = BaselineDecisions.Apply(findings, baselineDecisions.Dismissals, out var refusedDismissals).ToList();
if (BaselineDecisions.RefusedNote(refusedDismissals) is { } refusedNote)
{
    configWarnings.Add(refusedNote);
    findings = FingerprintHelper.PopulateFingerprintsV2(FingerprintHelper.PopulateFingerprints(findings.Concat(ConfigFindings.FromWarnings(new[] { refusedNote })).ToList())).ToList();
}
// prHygiene.overrides: a person's /eip override comment, bound to one check and to this head commit, suppresses that check's findings (SuppressionSource "override").
// Nothing is read unless the key is on. The policy comes from the base commit, so a pull request cannot switch it on for itself. A secret, a Blocker and every finding that
// is not one of the PrHygiene check's never take an override. Any failure leaves the findings as they are, so a check in error mode keeps blocking.
var overrideEvaluation = OverrideEvaluation.None;
if (hygieneConfig.Overrides.Enabled)
{
    var overridePullRequest = 0;
    var overrideHead = headSha?.Trim();
    if (string.Equals(runEventName, "merge_group", StringComparison.Ordinal))
    {
        // A merge queue run reviews a merge commit. Only the pull request number is read from the branch name; the head commit is the pull request's own, read from GitHub.
        overrideHead = null;
        if (PrOverrides.ParseMergeQueueRef(Environment.GetEnvironmentVariable("GITHUB_REF")) is { } queuedPullRequest)
            overridePullRequest = queuedPullRequest;
        else
            analysisLimits.Record(PrOverrides.LimitArea, AnalysisLimitKinds.Skip, "Overrides were not applied: the merge queue branch name does not end in pr-<number>-<commit>.");
    }
    else if (int.TryParse(Environment.GetEnvironmentVariable("GITHUB_EVENT_PULL_REQUEST_NUMBER"), out var eventPullRequest))
    {
        overridePullRequest = eventPullRequest;
    }

    if (overridePullRequest > 0)
    {
        // CODEOWNERS is read at the base commit with git cat-file blob, never from the checkout, so the pull request cannot change who owns a file.
        string? codeownersText = null;
        var codeownersReader = new GitBaseCommitReader(repoRoot, baseSha);
        foreach (var codeownersPath in new[] { ".github/CODEOWNERS", "CODEOWNERS", "docs/CODEOWNERS" })
        {
            var read = codeownersReader.Read(codeownersPath);
            if (read.Status == BaseFileStatus.Read)
            {
                codeownersText = read.Content;
                break;
            }
            if (read.Status == BaseFileStatus.BaseUnavailable)
            {
                analysisLimits.Record(PrOverrides.LimitArea, AnalysisLimitKinds.Skip, "base-unavailable: the base commit is not in the checkout, or git did not answer within its time limit, so code owners are not read and only approvers and listed users can override.");
                break;
            }
        }

        try
        {
            using var overrideApi = new GitHubOverrideApi(overrideTokens, Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"), apiBaseUrl: Environment.GetEnvironmentVariable("GITHUB_API_URL"));
            using var overrideTimeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(PrHygieneLimits.OverrideTimeLimitSeconds));
            overrideEvaluation = PrOverrides.EvaluateAsync(
                new OverrideContext
                {
                    Config = hygieneConfig.Overrides,
                    RunningChecks = new HashSet<string>(new[]
                    {
                        (hygieneConfig.Title.Enabled, PreMergeCheckCodes.TitleId),
                        (hygieneConfig.Description.Enabled, PreMergeCheckCodes.DescriptionId),
                        (hygieneConfig.LinkedWorkItem.Enabled, PreMergeCheckCodes.LinkedWorkItemId),
                        (hygieneConfig.LinkedIssue.Enabled, PreMergeCheckCodes.LinkedIssueId),
                        (hygieneConfig.Scope.Enabled, PreMergeCheckCodes.ScopeId),
                        (hygieneConfig.Docstrings.Enabled, PreMergeCheckCodes.DocstringsId)
                    }.Where(c => c.Item1).Select(c => c.Item2)),
                    HeadSha = overrideHead,
                    PullRequestNumber = overridePullRequest,
                    Repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"),
                    ServerUrl = Environment.GetEnvironmentVariable("GITHUB_SERVER_URL"),
                    CodeownersText = codeownersText,
                    ChangedFiles = context.AllChangedFiles
                },
                overrideApi, analysisLimits, overrideTimeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            analysisLimits.Record(PrOverrides.LimitArea, AnalysisLimitKinds.Skip, "override-unavailable: the override step failed, so no override is applied.");
            overrideEvaluation = OverrideEvaluation.None;
        }
        (findings, overrideEvaluation) = PrOverrides.Apply(findings!, overrideEvaluation, ReviewHost.Skills.PrHygieneSkill.CheckIdOfFinding);
        Console.WriteLine($"Overrides: {overrideEvaluation.Entries.Count(e => e.Status == OverrideCodes.StatusApplied)} applied, {overrideEvaluation.Entries.Count(e => e.Status == OverrideCodes.StatusRefused)} refused.");
    }
}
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
var prHygieneConfig = PolicyLoader.LoadPrHygiene(effectivePolicyPath);
var prHygieneStatus = pluginOutcomes.FirstOrDefault(o => o.Name == ReviewHost.Skills.PrHygieneSkill.PluginName)?.Status;
// prHygiene.description.template: whether the description was judged by the sections of the effective pull request template (the Pre-merge checks row says so).
var descriptionTemplate = prHygieneConfig.Description is { Enabled: true, Template.Enabled: true } ? resolvedPullRequestTemplate : null;
var descriptionTemplateChecked = descriptionTemplate is { Status: EffectiveTemplateStatus.Ready } && descriptionTemplate.Sections.Any(section => section.Required);
// prHygiene.scope: whether the check could decide (the policy has areas, the pull request declares some); the Pre-merge checks row says why when it could not.
ReviewHost.Skills.PrScopeState? scopeState = prHygieneConfig.Scope.Enabled
    ? ReviewHost.Skills.PrScopeCheck.Declare(prHygieneConfig.Scope, PolicyLoader.LoadTemplates(effectivePolicyPath), ReviewHost.Skills.PrHygieneSkill.NormaliseBody(prBody), context.LinkedIssues).State
    : null;
// report.preMergeChecks.enabled (default on): one row per enabled prHygiene rule near the top of report.md, from the findings, the PrHygiene plugin outcome
// and the gate. Display-only; the pull request title and description are never shown in it.
if (PolicyLoader.LoadReportPreMergeChecks(effectivePolicyPath).Enabled)
{
    metadata = metadata with
    {
        PreMergeChecks = ReviewHost.Skills.PreMergeChecksBuilder.Build(prHygieneConfig, findings, prTitle, prHygieneStatus, gate, advisoryOnlyPlugins, context.LinkedIssues, descriptionTemplateChecked, scopeState, overrideEvaluation, docstringCoverage)
    };
}
// PreMergeChecks of run-summary.json: every pre-merge check with its mode, result and reason, and report.checkRuns.enabled (default off), on every run
// whatever report.preMergeChecks.enabled says. A follow-on workflow reads it to create one check run per check.
var preMergeChecksSummary = ReviewHost.Skills.PreMergeChecksBuilder.BuildSummary(
    prHygieneConfig, findings, prTitle, prHygieneStatus, gate, PolicyLoader.LoadReportCheckRuns(effectivePolicyPath).Enabled, advisoryOnlyPlugins, context.LinkedIssues, descriptionTemplateChecked, scopeState, overrideEvaluation, docstringCoverage);
// report.mergeRisk.enabled (default on): one level from Minimal to Critical for the head commit, with its reasons, from the findings, the gate, the PR risk
// tier and the pre-merge checks. Display and outputs only: it never changes a finding or the gate. AI findings never count. PR risk counts only when the
// check is on and finished.
var prRiskMeasured = plugins.Contains(prRiskPlugin)
    && pluginOutcomes.Any(o => o.Name == prRiskPlugin.Name && o.Status == "success")
    && PolicyLoader.LoadPrRisk(effectivePolicyPath).Enabled;
var mergeRisk = PolicyLoader.LoadReportMergeRisk(effectivePolicyPath).Enabled
    ? ReviewHost.Skills.MergeRiskBuilder.Build(findings, gate, advisoryOnlyPlugins, metadata.PrRiskMetrics, prRiskMeasured, preMergeChecksSummary, headSha,
        // The same flags as GatePassed below, so a failed gate is always High or Critical.
        new MergeRiskRunState(
            GateFails: !GateLogic.Passes(findings, gate, advisoryOnlyPlugins) || policyRefusalFailsRun || orgPolicyFailsRun || orgBlocksRun || gitFailureFailsRun,
            RepositoryPolicyRefused: policyRefusalFailsRun,
            OrganisationPolicyFailed: orgPolicyFailsRun,
            LockViolationBlocks: orgBlocksRun,
            GitFailed: gitFailureFailsRun),
        overrideEvaluation)
    : null;
// report.securitySurface.enabled (default on): one rating from Low to High for the security surface of the change, with one line per signal, from the
// changed paths, the diff (paths.exclude not applied, so an excluded file still counts) and the findings. Display and outputs only: it never changes a
// finding or the gate. Under the rating, the callers and operators line says whether people who call or run the code need to change anything, from the
// same changed files and diff, and reads at most CallerImpactBuilder.MaxFilesRead changed files from the checkout; its matches that run past their time
// limit are recorded in one Report.CallerImpact limit.
SecuritySurfaceSummary? securitySurface = null;
if (PolicyLoader.LoadReportSecuritySurface(effectivePolicyPath).Enabled)
{
    var policyRelative = string.IsNullOrEmpty(fullRepoPolicyPath) ? null : Path.GetRelativePath(repoRoot, fullRepoPolicyPath).Replace('\\', '/');
    securitySurface = ReviewHost.Skills.SecuritySurfaceBuilder.Build(new ReviewHost.Skills.SecuritySurfaceInput(
        context.AllChangedFiles,
        context.FullUnifiedDiff,
        findings,
        pluginOutcomes.Any(o => o.Name == ReviewHost.Skills.DependencyReviewSkill.RuleName && o.Status == "success"),
        policyRelative != null && !policyRelative.StartsWith("../", StringComparison.Ordinal) ? policyRelative : null,
        aiAudit.Enabled && plugins.Any(p => p.Name == AIPluginNames.AICodeReview),
        repoRoot,
        context.Limits,
        headSha));
}
// report.changeType.enabled (default on): the kind of change and, for a bug fix, the severity of the issue fixed, from the title prefix (or the branch name
// prefix, or "no behaviour change" in the description), the labels of the linked issues the host read and every changed file (paths.exclude not applied),
// and with it the related issues that the description and the branch name name without closing them. The branch name is GITHUB_HEAD_REF, which the
// workflow and the action set on pull request runs; it is untrusted text with a length cap. Display only: it never changes a finding or the gate.
// Both sections are optional, so each is built with OptionalReportSection: if one throws, a warning goes to stderr and that section is left out, and the
// artefacts are still written (the related issues are written after the change type line, so they are left out too when the change type fails).
var changeTypeAiOn = aiAudit.Enabled && plugins.Any(p => p.Name == AIPluginNames.AICodeReview);
var headBranch = Environment.GetEnvironmentVariable("GITHUB_HEAD_REF");
ChangeTypeSummary? changeType = null;
if (PolicyLoader.LoadReportChangeType(effectivePolicyPath).Enabled)
{
    changeType = OptionalReportSection.TryBuild("change type",
        () => ReviewHost.Skills.ChangeTypeBuilder.Build(prTitle, context.LinkedIssues, context.AllChangedFiles, changeTypeAiOn, headBranch, prBody), Console.Error);
    if (changeType != null)
        changeType = changeType with
        {
            RelatedIssues = OptionalReportSection.TryBuild("related issues",
                () => RelatedIssuesMarkdown.Build(prTitle, prBody, headBranch, Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"),
                    Environment.GetEnvironmentVariable("GITHUB_SERVER_URL"), changeTypeAiOn), Console.Error)
        };
}
// report.walkthrough.enabled (default on): the changed files by area for report.md, from the analysed files and the diff. Display-only.
var walkthrough = PolicyLoader.LoadReportWalkthrough(effectivePolicyPath).Enabled
    ? ReviewHost.Skills.Dimensions.ChangeWalkthroughBuilder.Build(context.ChangedFiles, context.UnifiedDiff, skippedFiles)
    : null;
// report.sequenceDiagram.enabled (default on): the call view of the changed code for report.md, drawn from the parsed source, shown only with at least
// three steps (CallViewMermaid.MinSteps). Display-only: it adds no finding and never affects the gate; a view too large to draw, or with no call that resolves, records one Report.CallView limit instead.
CallViewDiagram? callView = null;
if (PolicyLoader.LoadReportSequenceDiagram(effectivePolicyPath).Enabled)
{
    try
    {
        using var callViewBuilder = new ReviewHost.Skills.CallGraph.ChangeCallViewBuilder();
        callView = callViewBuilder.Build(repoRoot, context.ChangedFiles, context.UnifiedDiff, context.Limits);
    }
    catch (Exception)
    {
        context.Limits.Record(CallViewMermaid.LimitArea, AnalysisLimitKinds.Skip, "No call view is drawn: the changed source could not be read for it.");
    }
}
// report.relatedPullRequests.enabled (default on): the pull requests that last changed the lines this change edits or removes (git blame at the merge
// base), then merged pull requests of the last 90 days that touched the same files or modules, read from the local git history only (no API call, no
// token, no fetch). Display-only; a shallow checkout or an unreadable history records one limit.
var relatedPullRequests = PolicyLoader.LoadReportRelatedPullRequests(effectivePolicyPath).Enabled
    ? new ReviewHost.Skills.Dimensions.RelatedPullRequestsFinder().Find(repoRoot, baseSha, context.ChangedFiles, metadata.PullRequestNumber, metadata.Repository, DateTimeOffset.UtcNow, context.Limits,
        new ReviewHost.Skills.Dimensions.ChangedLinesInput(context.UnifiedDiff, diffFrom))
    : null;
// The links point at the GitHub server of the run (GITHUB_SERVER_URL, validated; https://github.com when it is missing or not a plain https server address).
if (relatedPullRequests != null)
    relatedPullRequests = relatedPullRequests with { ServerUrl = RelatedPullRequestsMarkdown.ServerUrl(Environment.GetEnvironmentVariable("GITHUB_SERVER_URL")) };
// report.reviewDetails.enabled (default on): the collapsed "Review details" block at the bottom of report.md: commits, files reviewed and skipped, run configuration.
// File names are untrusted: each is normalised and redacted with the secret patterns of the policy and the built-in PII patterns, then escaped when written.
ReviewDetails? reviewDetails = null;
if (PolicyLoader.LoadReportReviewDetails(effectivePolicyPath).Enabled)
{
    var detailPatterns = PolicyLoader.LoadSecretScan(effectivePolicyPath).Patterns;
    var detailBudget = new RedactionBudget(TimeSpan.FromSeconds(5));
    var aiOn = aiAudit.Enabled && plugins.Any(p => p.Name == AIPluginNames.AICodeReview);
    var excludedPaths = context.AllChangedFiles.Except(context.ChangedFiles, StringComparer.Ordinal).ToList();
    reviewDetails = ReviewHost.Skills.Dimensions.ReviewDetailsBuilder.Build(
        baseSha?.Trim(),
        headSha?.Trim(),
        context.ChangedFiles,
        filterSkippedFiles,
        excludedPaths,
        context.FullUnifiedDiff,
        new ReviewRunConfiguration
        {
            EipVersion = metadata.Stamp?.Eip.Version,
            EipCommit = metadata.Stamp?.Eip.Commit,
            PolicySource = policySource,
            RepositoryPolicyRead = !string.IsNullOrEmpty(fullRepoPolicyPath) && File.Exists(fullRepoPolicyPath),
            OrgPolicyApplied = orgPolicy != null,
            AiEnabled = aiOn,
            AiStatus = aiAudit.Status,
            AiReason = aiAudit.Reason,
            AiProvider = aiAudit.Provider ?? aiAuditConfig.Provider,
            AiModel = aiAudit.Model ?? aiAuditConfig.Model,
            Gate = gate,
            ErrorModeRules = PolicyLoader.LoadPrHygiene(effectivePolicyPath).ErrorModeRuleKeys,
            RunId = metadata.RunId
        },
        pathsConfig.Exclude,
        path => SecretRedactionService.RedactCounted(path, detailPatterns, SecretRedactionService.DefaultMatchTimeout, detailBudget).Text);
}
// report.agentPrompt.enabled (default on): the collapsed "Prompt for AI agents" block of report.md, just before the review details. Finding texts and paths are
// untrusted: each shown one is normalised, redacted with the secret patterns of the policy and the built-in PII patterns, and masked when written.
AgentPromptOptions? agentPrompt = null;
if (PolicyLoader.LoadReportAgentPrompt(effectivePolicyPath).Enabled)
{
    var promptPatterns = PolicyLoader.LoadSecretScan(effectivePolicyPath).Patterns;
    var promptBudget = new RedactionBudget(TimeSpan.FromSeconds(5));
    agentPrompt = new AgentPromptOptions(text => SecretRedactionService.RedactCounted(text, promptPatterns, SecretRedactionService.DefaultMatchTimeout, promptBudget).Text);
}
// report.sinceLastReview.enabled (default on): what changed since the last commit EIP reviewed on this pull request, from the result of the lookup step that
// EIP_PREVIOUS_REVIEW_PATH names (outside the checkout; the workflow sets it on pull request runs only, so a merge queue run has no block). Display only: the
// earlier findings never change a finding, its status or the gate. Commit subjects and file names are untrusted: each is normalised and redacted.
SinceLastReview? sinceLastReview = null;
if (PolicyLoader.LoadReportSinceLastReview(effectivePolicyPath).Enabled
    && PreviousReviewFile.Load(Environment.GetEnvironmentVariable(PreviousReviewFile.PathVariable), repoRoot) is { } previousReview)
{
    var sincePatterns = PolicyLoader.LoadSecretScan(effectivePolicyPath).Patterns;
    var sinceBudget = new RedactionBudget(TimeSpan.FromSeconds(5));
    var pullRequestFiles = context.AllChangedFiles.Concat(filterSkippedFiles.Select(f => f.Path)).ToList();
    sinceLastReview = SinceLastReviewBuilder.Build(previousReview, findings, pullRequestFiles, headSha, metadata.Stamp?.Policy.Sha256,
        text => SecretRedactionService.RedactCounted(text, sincePatterns, SecretRedactionService.DefaultMatchTimeout, sinceBudget).Text);
}
var runUrlPrefix = RelatedPullRequestsMarkdown.IsValidRepository(metadata.Repository)
    ? $"{RelatedPullRequestsMarkdown.ServerUrl(Environment.GetEnvironmentVariable("GITHUB_SERVER_URL"))}/{metadata.Repository}/actions/runs/"
    : null;
// The merge risk line links its short commit SHA to the full commit on the same server.
var commitUrlPrefix = RelatedPullRequestsMarkdown.IsValidRepository(metadata.Repository)
    ? $"{RelatedPullRequestsMarkdown.ServerUrl(Environment.GetEnvironmentVariable("GITHUB_SERVER_URL"))}/{metadata.Repository}/commit/"
    : null;
// Every check has finished: the limits of the run go to report.md and run-summary.json.
var analysisLimitList = context.Limits.Snapshot();
ArtifactWriter.Write(outputDir, findings, metadata, routing, advisoryOnlyPlugins, analysisLimitList, reportAnnotations.MinSeverity, walkthrough, callView, relatedPullRequests, reviewDetails, agentPrompt, sinceLastReview, runUrlPrefix, mergeRisk, commitUrlPrefix, securitySurface, changeType);
BaselineStore.Write(outputDir, findings, metadata);

// A refused repository policy fails a gating run. EIP-Config findings never gate and a policy suppression could hide a new rule,
// so the host decides here, after the artefacts are written, and records the failure in run-summary.json.
var passed = GateLogic.Passes(findings, gate, advisoryOnlyPlugins) && !policyRefusalFailsRun && !orgPolicyFailsRun && !orgBlocksRun && !gitFailureFailsRun;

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
// The workflow's first step sets EIP_JOB_STARTED_AT; run-summary.json is not written yet, so ArtefactBytes counts the other artefacts.
var runCost = RunCostBuilder.Build(
    hostClock.ElapsedMilliseconds,
    outputDir,
    Environment.GetEnvironmentVariable(RunCostBuilder.JobStartedAtVariable),
    DateTimeOffset.UtcNow);
// report.reviewEffort.enabled (default true): the review effort estimate from the analysed files, the diff and the hotspot signal of PR risk.
var reviewEffort = PolicyLoader.LoadReportReviewEffort(effectivePolicyPath).Enabled
    ? ReviewHost.Skills.Dimensions.ReviewEffortEstimator.Estimate(context.ChangedFiles, context.UnifiedDiff, metadata.PrRiskMetrics)
    : null;
var runSummary = RunSummaryWriter.Build(findings, metadata, passed, aiAudit, baselineSummary, orgSummary, analysisLimitList, runCost, reviewEffort, preMergeChecksSummary, mergeRisk, templatesDrift, overrideEvaluation, securitySurface);
RunSummaryWriter.Write(outputDir, runSummary);
// dashboard-record.json: a compact projection of run-summary.json and findings.json for an organisation-wide dashboard; dashboard.details (default true)
// adds one entry per finding. GITHUB_BASE_REF, GITHUB_RUN_ATTEMPT and GITHUB_EVENT_NAME are set by the runner on every step.
DashboardRecordWriter.Write(outputDir, DashboardRecordWriter.Build(
    runSummary,
    findings,
    advisory: advisoryRun || gate.AdvisoryOnly,
    includeDetails: PolicyLoader.LoadDashboard(effectivePolicyPath).Details,
    baseRef: Environment.GetEnvironmentVariable(DashboardRecordWriter.BaseRefVariable),
    runAttempt: Environment.GetEnvironmentVariable(DashboardRecordWriter.RunAttemptVariable),
    eventName: Environment.GetEnvironmentVariable(DashboardRecordWriter.EventNameVariable)));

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

if (gitFailureFailsRun)
{
    Console.Error.WriteLine("EIP gate failed: git could not read the change between the base and head commits, so no check saw the pull request (see the Analysis limits of report.md).");
    return 1;
}

if (orgBlocksRun)
{
    Console.Error.WriteLine($"EIP gate failed: the repository policy sets {orgLockViolations.Count} key(s) that the organisation policy locks (lockViolation: block): {string.Join(", ", orgLockViolations)}");
    return 1;
}

if (!passed)
{
    // A PrHygiene rule in error mode blocks at any severity, so the line names the rules that blocked, and the threshold only when a finding blocked by severity.
    Console.Error.WriteLine(GateLogic.FailureMessage(findings, gate, advisoryOnlyPlugins, ReviewHost.Skills.PrHygieneSkill.PolicyKeyOfRule));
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
Console.WriteLine($"EIP Review Host ({EipVersion.Informational}): wrote findings.json, report.md, results.sarif, run-summary.json, dashboard-record.json, routing.json to {outputDir}; {changedFiles.Count} changed file(s){analysedNote}; {findings.Count} finding(s){suppressedNote}; gate passed{routingNote}.");
return 0;
