using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Golden;

/// <summary>
/// Runs the skills named by a golden case against its synthetic PR and evaluates the gate.
/// Shared by the golden tests and the BootstrapGolden tool (linked source; no test-framework dependency).
/// </summary>
public static class GoldenCaseEngine
{
    /// <summary>Skills run when a case does not name any (keeps older PrRisk-only cases working).</summary>
    public static readonly string[] DefaultSkills = ["PrRisk"];

    /// <summary>Known skill/plugin names a case may request.</summary>
    public static readonly string[] KnownSkills =
    [
        "PrRisk", "ArchitectureBoundary", "SecretScan", "TestExpectation",
        "CrossRepoBoundary", "WorkItemLinkage", "ReasoningStub", "CustomRules", "AICodeReview", "PrHygiene", "ActionPinning", "DependencyReview",
        "AiInventory", "Portability",
    ];

    /// <summary>The time a case's related pull requests are listed at; <see cref="GoldenHistoryCommit.DaysAgo"/> counts back from it, so output does not depend on the day.</summary>
    public static readonly DateTimeOffset ReferenceNow = new(2030, 6, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Runs the case. Temp files and directories created are added to <paramref name="tempPaths"/> for clean-up.
    /// </summary>
    public static GoldenRunOutput Run(GoldenCaseInput input, List<string> tempPaths)
    {
        var policyPath = Path.Combine(Path.GetTempPath(), $"eip-golden-{Guid.NewGuid():N}.yml");
        File.WriteAllText(policyPath, input.PolicyYaml);
        tempPaths.Add(policyPath);

        var repoRoot = input.RepoRoot;
        if (input.Files.Count > 0)
        {
            repoRoot = Path.Combine(Path.GetTempPath(), $"eip-golden-repo-{Guid.NewGuid():N}");
            Directory.CreateDirectory(repoRoot);
            tempPaths.Add(repoRoot);
            foreach (var (relativePath, content) in input.Files)
            {
                var fullPath = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllText(fullPath, content);
            }
        }

        var ctx = new ReviewContext
        {
            RepoRoot = repoRoot,
            ChangedFiles = input.ChangedFiles,
            UnifiedDiff = input.UnifiedDiff,
            PolicyPath = policyPath,
            PrTitle = input.PrTitle,
            PrBody = input.PrBody,
            LinkedIssues = LinkedIssues(input),
        };
        // As in the host: paths.exclude removes files from the file list and the diff before any check runs.
        ctx = PathExclusion.Apply(ctx, PolicyLoader.LoadPaths(policyPath).Exclude);

        var skills = input.Skills.Length > 0 ? input.Skills : DefaultSkills;
        var findings = new List<Finding>();
        foreach (var name in skills)
        {
            foreach (var f in Evaluate(name, ctx))
                findings.Add(f.SourcePlugin == null ? f with { SourcePlugin = name } : f);
        }

        // As in the host, a fix never repeats a line that the secret scan flagged.
        findings = FixGuard.RemoveFixesOnSecretLines(findings).ToList();

        // Suppressions apply as in the host: inline eip-ignore markers (when enabled) and policy suppressions.
        // Suppressed findings leave the active list and are counted.
        var applied = SuppressionEngine.Apply(
            findings,
            repoRoot,
            input.ChangedFiles,
            PolicyLoader.LoadSuppressions(policyPath),
            allowInline: PolicyLoader.LoadInlineSuppressionsEnabled(policyPath));
        if (input.Decisions is { } decisions)
            applied = ApplyDecisions(applied, decisions, input.PolicySource, repoRoot, tempPaths);
        var active = applied.Where(f => !f.IsSuppressed).ToList();

        var gate = PolicyLoader.LoadGate(policyPath);
        var advisoryOnly = PolicyLoader.LoadAdvisoryOnlyPluginNames(policyPath);
        var gatePassed = GateLogic.Passes(applied, gate, advisoryOnly);

        return new GoldenRunOutput(active, gatePassed, applied.Count - active.Count, Walkthrough(ctx, policyPath, Skipped(input)), CallView(ctx, policyPath),
            RelatedPullRequests(input, ctx, policyPath, tempPaths), ReviewDetails(input, ctx, policyPath, gate),
            AgentPrompt(applied, policyPath))
        {
            PreMergeChecks = PreMergeChecks(input, ctx, applied, policyPath, gate, advisoryOnly, skills.Contains("PrHygiene")),
            SecuritySurface = SecuritySurface(ctx, applied, policyPath, skills.Contains("DependencyReview")),
            ChangeType = ChangeType(input, ctx, policyPath)
        };
    }

    /// <summary>
    /// The change type line as <c>report.md</c> carries it (report.changeType.enabled), from the case's title, branch, description, recorded issues and
    /// every changed file (paths.exclude not applied), with AI review off, followed by the related issues section when the description or branch names
    /// one, or empty when the policy turns it off. Compared with <c>expected_change_type.md</c> when a case has that file.
    /// </summary>
    public static string ChangeType(GoldenCaseInput input, ReviewContext ctx, string policyPath)
    {
        if (!PolicyLoader.LoadReportChangeType(policyPath).Enabled)
            return "";
        var change = ReviewHost.Skills.ChangeTypeBuilder.Build(input.PrTitle, ctx.LinkedIssues, ctx.AllChangedFiles, aiOn: false, input.Branch, input.PrBody) with
        {
            RelatedIssues = RelatedIssuesMarkdown.Build(input.PrTitle, input.PrBody, input.Branch, input.Repository, null, aiOn: false)
        };
        var lines = new List<string>();
        ChangeTypeMarkdown.AppendSection(lines, change);
        return string.Join("\n", lines).TrimEnd() + "\n";
    }

    /// <summary>The recorded issues of a case as the host's lookup holds them, or null when the case records none.</summary>
    internal static LinkedIssueLookup? LinkedIssues(GoldenCaseInput input) => input.LinkedIssues.Length == 0
        ? null
        : new LinkedIssueLookup
        {
            References = input.LinkedIssues
                .Select(i => new LinkedIssueCheck(i.Reference, true, LinkedIssueStatus.Read,
                    new LinkedIssueFacts(true, null, false, i.Labels, ScopeAreaNames.ExtractIssueSection(i.Body))))
                .ToList()
        };

    /// <summary>
    /// The "Pre-merge checks" block as <c>report.md</c> carries it (report.preMergeChecks.enabled), built from every finding of the run (suppressed ones included),
    /// or empty when the policy turns it off or no prHygiene rule is on. The PrHygiene plugin counts as run with <c>success</c> when the case names it.
    /// Compared with <c>expected_pre_merge_checks.md</c> when a case has that file. The docstring coverage is measured from the case files and diff, as the host does.
    /// </summary>
    public static string PreMergeChecks(GoldenCaseInput input, ReviewContext ctx, IReadOnlyList<Finding> findings, string policyPath, GateConfig gate, IReadOnlySet<string>? advisoryOnly, bool hygieneRan)
    {
        if (!PolicyLoader.LoadReportPreMergeChecks(policyPath).Enabled)
            return "";
        var config = PolicyLoader.LoadPrHygiene(policyPath);
        PrScopeState? scopeState = config.Scope.Enabled
            ? PrScopeCheck.Declare(config.Scope, PolicyLoader.LoadTemplates(policyPath), PrHygieneSkill.NormaliseBody(input.PrBody), LinkedIssues(input)).State
            : null;
        var docstrings = config.Docstrings.Enabled
            ? DocstringCoverageCheck.Measure(config.Docstrings, ctx.RepoRoot, ctx.ChangedFiles, ctx.UnifiedDiff, null, null)
            : null;
        var checks = PreMergeChecksBuilder.Build(config, findings, input.PrTitle, hygieneRan ? "success" : null, gate, advisoryOnly, LinkedIssues(input), false, scopeState, docstrings: docstrings);
        var lines = new List<string>();
        PreMergeChecksMarkdown.AppendSection(lines, checks);
        return string.Join("\n", lines).TrimEnd() + (lines.Count > 0 ? "\n" : "");
    }

    /// <summary>The base commit of the review details of a case: a fixed synthetic commit id, so output does not depend on the run.</summary>
    public const string ReviewDetailsBaseSha = "1111111111111111111111111111111111111111";

    /// <summary>The head commit of the review details of a case.</summary>
    public const string ReviewDetailsHeadSha = "2222222222222222222222222222222222222222";

    /// <summary>
    /// The "Review details" block as <c>report.md</c> carries it (report.reviewDetails.enabled), or empty when the policy turns it off. The commits, the
    /// EIP version (<see cref="EipVersion.DevVersion"/>) and the run id are fixed; the files, the skip reasons, the AI provider and model and the gate come from the
    /// case and its policy, and every path is redacted with the policy's secret patterns as in the host. Compared with <c>expected_review_details.md</c> when a case has that file.
    /// </summary>
    public static string ReviewDetails(GoldenCaseInput input, ReviewContext ctx, string policyPath, GateConfig gate)
    {
        if (!PolicyLoader.LoadReportReviewDetails(policyPath).Enabled)
            return "";
        var patterns = PolicyLoader.LoadSecretScan(policyPath).Patterns;
        var ai = PolicyLoader.LoadAIConfig(policyPath);
        var excludeGlobs = PolicyLoader.LoadPaths(policyPath).Exclude;
        var excluded = ctx.AllChangedFiles.Except(ctx.ChangedFiles, StringComparer.Ordinal).ToList();
        var details = ReviewHost.Skills.Dimensions.ReviewDetailsBuilder.Build(
            ReviewDetailsBaseSha,
            ReviewDetailsHeadSha,
            ctx.ChangedFiles,
            Skipped(input),
            excluded,
            ctx.FullUnifiedDiff,
            new ReviewRunConfiguration
            {
                EipVersion = EipVersion.DevVersion,
                PolicySource = input.PolicySource,
                RepositoryPolicyRead = true,
                AiEnabled = ai.Enabled,
                AiProvider = ai.Provider,
                AiModel = ai.Model,
                Gate = gate,
                RunId = "1001"
            },
            excludeGlobs,
            path => SecretRedactionService.Redact(path, patterns));
        var lines = new List<string>();
        ReviewDetailsMarkdown.AppendSection(lines, details);
        return string.Join("\n", lines).TrimEnd() + (lines.Count > 0 ? "\n" : "");
    }

    /// <summary>
    /// The security surface section as <c>report.md</c> carries it (report.securitySurface.enabled), from the whole change (paths.exclude not applied) and every
    /// finding of the run, or empty when the policy turns it off. Compared with <c>expected_security_surface.md</c> when a case has that file.
    /// </summary>
    public static string SecuritySurface(ReviewContext ctx, IReadOnlyList<Finding> findings, string policyPath, bool dependencyReviewRan)
    {
        if (!PolicyLoader.LoadReportSecuritySurface(policyPath).Enabled)
            return "";
        var surface = ReviewHost.Skills.SecuritySurfaceBuilder.Build(new ReviewHost.Skills.SecuritySurfaceInput(ctx.AllChangedFiles, ctx.FullUnifiedDiff, findings, dependencyReviewRan, RepoRoot: ctx.RepoRoot));
        var lines = new List<string>();
        SecuritySurfaceMarkdown.AppendSection(lines, surface);
        return string.Join("\n", lines).TrimEnd() + "\n";
    }

    /// <summary>
    /// The "Prompt for AI agents" block as <c>report.md</c> carries it (report.agentPrompt.enabled), built from every finding of the run (suppressed ones included,
    /// which the block leaves out), or empty when the policy turns it off or no finding is listed. Every text is redacted with the policy's secret patterns as in the
    /// host. Compared with <c>expected_agent_prompt.md</c> when a case has that file.
    /// </summary>
    public static string AgentPrompt(IReadOnlyList<Finding> findings, string policyPath)
    {
        if (!PolicyLoader.LoadReportAgentPrompt(policyPath).Enabled)
            return "";
        var patterns = PolicyLoader.LoadSecretScan(policyPath).Patterns;
        var lines = new List<string>();
        AgentPromptMarkdown.AppendSection(lines, findings, new AgentPromptOptions(text => SecretRedactionService.Redact(text, patterns)));
        return string.Join("\n", lines).TrimEnd() + (lines.Count > 0 ? "\n" : "");
    }

    /// <summary>
    /// As in the host: the fingerprints are computed, the decisions file is read from outside the repository root, its notes are added as
    /// Info <c>EIP-Config</c> findings and its dismissals suppress the matching findings.
    /// </summary>
    private static IReadOnlyList<Finding> ApplyDecisions(IReadOnlyList<Finding> findings, System.Text.Json.JsonElement decisions, string policySource, string repoRoot, List<string> tempPaths)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-golden-decisions-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, decisions.GetRawText());
        tempPaths.Add(path);
        var result = BaselineDecisions.Load(path, policySource, Path.GetFullPath(repoRoot), ReferenceNow.UtcDateTime.Date);
        var withNotes = findings.Concat(ConfigFindings.FromWarnings(result.Notes)).ToList();
        var fingerprinted = FingerprintHelper.PopulateFingerprintsV2(FingerprintHelper.PopulateFingerprints(withNotes).ToList()).ToList();
        var applied = BaselineDecisions.Apply(fingerprinted, result.Dismissals, out var refused);
        return BaselineDecisions.RefusedNote(refused) is { } note
            ? applied.Concat(ConfigFindings.FromWarnings(new[] { note })).ToList()
            : applied;
    }

    // The case's skipped paths with their reasons; an unknown reason name fails the case.
    private static IReadOnlyList<ReviewSkippedFile> Skipped(GoldenCaseInput input) =>
        input.SkippedFiles.Select(f => new ReviewSkippedFile(f.Path, Enum.Parse<ReviewSkipReason>(f.Reason))).ToList();

    /// <summary>
    /// The walkthrough section as <c>report.md</c> carries it (report.walkthrough.enabled), markers included, or empty when there is none.
    /// Compared with <c>expected_walkthrough.md</c> when a case has that file.
    /// </summary>
    public static string Walkthrough(ReviewContext ctx, string policyPath, IReadOnlyList<ReviewSkippedFile>? skipped = null)
    {
        if (!PolicyLoader.LoadReportWalkthrough(policyPath).Enabled)
            return "";
        var lines = new List<string>();
        WalkthroughMarkdown.AppendSection(lines, ReviewHost.Skills.Dimensions.ChangeWalkthroughBuilder.Build(ctx.ChangedFiles, ctx.UnifiedDiff, skipped));
        return string.Join("\n", lines).TrimEnd() + (lines.Count > 0 ? "\n" : "");
    }

    /// <summary>
    /// The call view as <c>report.md</c> carries it (report.sequenceDiagram.enabled), followed by its analysis limit lines, if any, as the
    /// "Analysis limits" section lists them. Empty when there is neither. Compared with <c>expected_call_view.md</c> when a case has that file.
    /// </summary>
    public static string CallView(ReviewContext ctx, string policyPath)
    {
        if (!PolicyLoader.LoadReportSequenceDiagram(policyPath).Enabled)
            return "";
        var limits = new AnalysisLimits();
        using var builder = new ReviewHost.Skills.CallGraph.ChangeCallViewBuilder();
        var diagram = builder.Build(ctx.RepoRoot, ctx.ChangedFiles, ctx.UnifiedDiff, limits);
        var lines = new List<string>();
        CallViewMermaid.AppendSection(lines, diagram);
        foreach (var limit in limits.Snapshot())
            lines.Add($"- **{MarkdownText.Escape(limit.Area)}** ({MarkdownText.Escape(limit.Kind)}): {MarkdownText.Escape(limit.Detail)}");
        return string.Join("\n", lines).TrimEnd() + (lines.Count > 0 ? "\n" : "");
    }

    /// <summary>
    /// The related pull requests section as <c>report.md</c> carries it (report.relatedPullRequests.enabled), followed by its analysis limit lines, if any.
    /// The history of the case is built into a new git repository and read at <see cref="ReferenceNow"/> with its tip as the base commit, where the
    /// removed lines of the case's diff are also blamed (the tip stands for the merge base). A case without
    /// a history reads none and gives an empty result. Compared with <c>expected_related_prs.md</c> when a case has that file.
    /// </summary>
    public static string RelatedPullRequests(GoldenCaseInput input, ReviewContext ctx, string policyPath, List<string> tempPaths)
    {
        if (!PolicyLoader.LoadReportRelatedPullRequests(policyPath).Enabled || input.GitHistory.Length == 0)
            return "";
        var repo = Path.Combine(Path.GetTempPath(), $"eip-golden-history-{Guid.NewGuid():N}");
        tempPaths.Add(repo);
        var tip = BuildHistory(repo, input.GitHistory);
        var limits = new AnalysisLimits();
        var related = new ReviewHost.Skills.Dimensions.RelatedPullRequestsFinder()
            .Find(repo, tip, ctx.ChangedFiles, input.PullRequestNumber, input.Repository, ReferenceNow, limits,
                new ReviewHost.Skills.Dimensions.ChangedLinesInput(ctx.UnifiedDiff, tip));
        var lines = new List<string>();
        RelatedPullRequestsMarkdown.AppendSection(lines, related);
        foreach (var limit in limits.Snapshot())
            lines.Add($"- **{MarkdownText.Escape(limit.Area)}** ({MarkdownText.Escape(limit.Kind)}): {MarkdownText.Escape(limit.Detail)}");
        return string.Join("\n", lines).TrimEnd() + (lines.Count > 0 ? "\n" : "");
    }

    /// <summary>
    /// Builds a git repository in <paramref name="directory"/> with one root commit and then <paramref name="commits"/>, oldest first, on the branch
    /// <c>main</c>, each dated <see cref="GoldenHistoryCommit.DaysAgo"/> days before <see cref="ReferenceNow"/>. A merge commit changes its files on a side
    /// branch and merges it with <c>--no-ff</c>. Returns the commit id of the tip.
    /// </summary>
    public static string BuildHistory(string directory, IReadOnlyList<GoldenHistoryCommit> commits)
    {
        Directory.CreateDirectory(directory);
        Git(directory, null, "init", "-q", "-b", "main");
        var rootDate = ReferenceNow.AddDays(-400);
        Git(directory, rootDate, "commit", "-q", "--allow-empty", "-m", "Initial commit");
        var serial = 0;
        foreach (var commit in commits)
        {
            var date = ReferenceNow.AddDays(-commit.DaysAgo);
            if (commit.Merge)
                Git(directory, date, "checkout", "-q", "-b", $"side-{serial}");
            WriteFiles(directory, commit, serial);
            Git(directory, date, "add", "-A");
            var message = new List<string> { "commit", "-q", "--allow-empty", "-m", commit.Merge ? $"Side change {serial}" : commit.Subject };
            if (!commit.Merge && !string.IsNullOrEmpty(commit.Body))
                message.AddRange(["-m", commit.Body]);
            Git(directory, date, [.. message]);
            if (commit.Merge)
            {
                Git(directory, date, "checkout", "-q", "main");
                var merge = new List<string> { "merge", "-q", "--no-ff", $"side-{serial}", "-m", commit.Subject };
                if (!string.IsNullOrEmpty(commit.Body))
                    merge.AddRange(["-m", commit.Body]);
                Git(directory, date, [.. merge]);
            }
            serial++;
        }
        return Git(directory, null, "rev-parse", "HEAD").Trim();
    }

    // Writes the files of one commit: the text that Contents gives for a file, or one line that names the commit.
    private static void WriteFiles(string directory, GoldenHistoryCommit commit, int serial)
    {
        foreach (var file in commit.Files)
        {
            var full = Path.Combine(directory, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, commit.Contents?.GetValueOrDefault(file) ?? $"change {serial}\n");
        }
    }

    private static string Git(string directory, DateTimeOffset? date, params string[] arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var setting in new[] { "user.name=eip-golden", "user.email=eip-golden", "commit.gpgsign=false", "core.autocrlf=false", "init.defaultBranch=main" })
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(setting);
        }
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        if (date is { } when)
        {
            var stamp = when.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture) + " +0000";
            psi.Environment["GIT_AUTHOR_DATE"] = stamp;
            psi.Environment["GIT_COMMITTER_DATE"] = stamp;
        }
        using var process = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("git could not be started");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {stderr.Result}");
        return stdout.Result;
    }

    /// <summary>Deletes temp files and directories created by <see cref="Run"/>.</summary>
    public static void Cleanup(List<string> tempPaths)
    {
        foreach (var path in tempPaths)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // best effort
            }
        }
        tempPaths.Clear();
    }

    /// <summary>
    /// The AI review as the host runs it: the configuration notes (<c>EIP-Config</c>, as <c>Program.cs</c> adds them when <c>ai.enabled</c> is true) and then the plugin. A case that the
    /// policy refuses (a provider, model or host outside its allow-list) makes no call and needs no credentials, so the result does not depend on the environment.
    /// </summary>
    private static IReadOnlyList<Finding> EvaluateAiReview(ReviewContext ctx)
    {
        var findings = new List<Finding>();
        var aiConfig = PolicyLoader.LoadAIConfig(ctx.PolicyPath ?? "");
        if (aiConfig.Enabled)
            findings.AddRange(ConfigFindings.FromWarnings(AiClientFactory.GetConfigWarnings(aiConfig)));
        findings.AddRange(new AICodeReviewPlugin().Run(ctx));
        return findings;
    }

    private static IReadOnlyList<Finding> Evaluate(string name, ReviewContext ctx) => name switch
    {
        "PrRisk" => new PrRiskSkill().Evaluate(ctx),
        "ArchitectureBoundary" => new ArchitectureBoundarySkill().Evaluate(ctx),
        "SecretScan" => new SecretScanSkill().Evaluate(ctx),
        "TestExpectation" => new TestExpectationSkill().Evaluate(ctx),
        "CrossRepoBoundary" => new CrossRepoBoundarySkill().Evaluate(ctx),
        "WorkItemLinkage" => new WorkItemLinkageSkill().Evaluate(ctx),
        "PrHygiene" => new PrHygieneSkill().Evaluate(ctx),
        "ReasoningStub" => new ReasoningStubPlugin().Run(ctx),
        "CustomRules" => new CustomRulesSkill().Evaluate(ctx),
        "AICodeReview" => EvaluateAiReview(ctx),
        _ => EvaluateOptIn(name, ctx),
    };

    // The opt-in checks, apart from the others so each switch stays within the per-function limits.
    private static IReadOnlyList<Finding> EvaluateOptIn(string name, ReviewContext ctx) => name switch
    {
        "ActionPinning" => new ActionPinningSkill().Evaluate(ctx),
        "DependencyReview" => new DependencyReviewSkill().Evaluate(ctx),
        "AiInventory" => new AiInventorySkill().Evaluate(ctx),
        "Portability" => new PortabilitySkill().Evaluate(ctx),
        _ => throw new ArgumentException($"Unknown golden skill '{name}'. Known: {string.Join(", ", KnownSkills)}."),
    };
}

/// <summary>Findings and gate result from one golden case run.</summary>
/// <remarks><see cref="Findings"/> holds the active findings; <see cref="SuppressedCount"/> counts those removed by suppressions.</remarks>
/// <remarks><see cref="Walkthrough"/> is the walkthrough section of <c>report.md</c> (see <see cref="GoldenCaseEngine.Walkthrough"/>); <see cref="CallView"/> is the
/// call view section and its analysis limit lines (see <see cref="GoldenCaseEngine.CallView"/>).</remarks>
public sealed record GoldenRunOutput(IReadOnlyList<Finding> Findings, bool GatePassed, int SuppressedCount = 0, string Walkthrough = "", string CallView = "", string RelatedPullRequests = "", string ReviewDetails = "", string AgentPrompt = "")
{
    /// <summary>The "Pre-merge checks" block of <c>report.md</c> (see <see cref="GoldenCaseEngine.PreMergeChecks"/>).</summary>
    public string PreMergeChecks { get; init; } = "";

    /// <summary>The security surface section of <c>report.md</c> (see <see cref="GoldenCaseEngine.SecuritySurface"/>).</summary>
    public string SecuritySurface { get; init; } = "";

    /// <summary>The change type line of <c>report.md</c> (see <see cref="GoldenCaseEngine.ChangeType"/>).</summary>
    public string ChangeType { get; init; } = "";
}
