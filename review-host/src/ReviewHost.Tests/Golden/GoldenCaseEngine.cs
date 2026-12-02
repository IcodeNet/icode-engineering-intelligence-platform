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
        "CrossRepoBoundary", "WorkItemLinkage", "ReasoningStub", "CustomRules", "AICodeReview", "PrHygiene",
    ];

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
        var active = applied.Where(f => !f.IsSuppressed).ToList();

        var gate = PolicyLoader.LoadGate(policyPath);
        var advisoryOnly = PolicyLoader.LoadAdvisoryOnlyPluginNames(policyPath);
        var gatePassed = GateLogic.Passes(applied, gate, advisoryOnly);

        return new GoldenRunOutput(active, gatePassed, applied.Count - active.Count, Walkthrough(ctx, policyPath), CallView(ctx, policyPath));
    }

    /// <summary>
    /// The walkthrough section as <c>report.md</c> carries it (report.walkthrough.enabled), markers included, or empty when there is none.
    /// Compared with <c>expected_walkthrough.md</c> when a case has that file.
    /// </summary>
    public static string Walkthrough(ReviewContext ctx, string policyPath)
    {
        if (!PolicyLoader.LoadReportWalkthrough(policyPath).Enabled)
            return "";
        var lines = new List<string>();
        WalkthroughMarkdown.AppendSection(lines, ReviewHost.Skills.Dimensions.ChangeWalkthroughBuilder.Build(ctx.ChangedFiles, ctx.UnifiedDiff));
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
        _ => throw new ArgumentException($"Unknown golden skill '{name}'. Known: {string.Join(", ", KnownSkills)}."),
    };
}

/// <summary>Findings and gate result from one golden case run.</summary>
/// <remarks><see cref="Findings"/> holds the active findings; <see cref="SuppressedCount"/> counts those removed by suppressions.</remarks>
/// <remarks><see cref="Walkthrough"/> is the walkthrough section of <c>report.md</c> (see <see cref="GoldenCaseEngine.Walkthrough"/>); <see cref="CallView"/> is the
/// call view section and its analysis limit lines (see <see cref="GoldenCaseEngine.CallView"/>).</remarks>
public sealed record GoldenRunOutput(IReadOnlyList<Finding> Findings, bool GatePassed, int SuppressedCount = 0, string Walkthrough = "", string CallView = "");
