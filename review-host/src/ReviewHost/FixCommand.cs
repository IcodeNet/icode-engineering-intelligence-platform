using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Plugins.Autofix;

namespace ReviewHost;

/// <summary>
/// Runs <c>ReviewHost --fix</c> (<c>docs/design/ai-autofix.md</c>, step 3a): reads the review run's <c>findings.json</c> and the base commit's policy, runs
/// <see cref="FixRunner"/> on the head checkout and writes <c>fix-proposals.json</c> and <c>fix-summary.json</c>. It has no permission of its own: it pushes nothing,
/// posts nothing and runs nothing from the checkout, and the model key comes from the environment.
/// </summary>
public static class FixCommand
{
    public const int ExitOk = 0;
    public const int ExitRefused = 1;
    public const int ExitUsage = 2;

    /// <param name="clientFactory">Builds the AI client; null uses <see cref="AiClientFactory.Create(AiProviderConfig)"/>. Tests pass a fake.</param>
    public static int Run(
        IReadOnlyList<string> args,
        TextWriter output,
        TextWriter error,
        string currentDirectory,
        Func<string, string?> getVariable,
        Func<AiProviderConfig, IAiChatClient>? clientFactory = null)
    {
        var parsed = FixCommandLine.Parse(args);
        if (parsed.Error != null)
        {
            error.WriteLine($"ReviewHost: {parsed.Error}");
            error.WriteLine(FixCommandLine.Usage);
            return ExitUsage;
        }

        var checkout = Path.GetFullPath(Path.Combine(currentDirectory, parsed.Checkout ?? getVariable("GITHUB_WORKSPACE") ?? currentDirectory));
        var outputDir = Path.GetFullPath(Path.Combine(currentDirectory, parsed.Output ?? getVariable("EIP_OUTPUT") ?? Path.Combine(checkout, ".eip", "out")));
        var limits = new FixLimits();
        var requested = parsed.All ? null : parsed.FindingIds;

        int Refuse(string reason, string message, FixRunContext runContext)
        {
            var refusedIds = requested ?? Array.Empty<string>();
            var refusedFindings = refusedIds.Select(id => new FixFindingResult { FindingId = id, Status = FixFindingResult.Rejected, Reason = FixReasons.NotCalled, Detail = reason }).ToList();
            var refused = new FixRunResult(FixRunResult.Refused, reason, refusedFindings, new FixAiRecord { Status = AiAuditStatus.Skipped });
            FixArtefactWriter.Write(outputDir, refused, runContext, limits);
            error.WriteLine($"EIP fix refused: {message}");
            return ExitRefused;
        }

        var file = FixFindingsFile.Read(Path.GetFullPath(Path.Combine(currentDirectory, parsed.FindingsPath!)));
        var context = new FixRunContext { Repository = file.Repository, PullRequest = file.PullRequest, HeadSha = file.HeadSha, ReviewRunId = file.RunId, RequestedBy = parsed.RequestedBy };
        if (file.Error != null)
            return Refuse(FixRunReasons.FindingsUnreadable, file.Error, context);
        if (parsed.HeadSha != null && !string.Equals(parsed.HeadSha, file.HeadSha, StringComparison.Ordinal))
            return Refuse(FixRunReasons.HeadMoved, "the head SHA is not the head SHA of the findings.json run", context);

        // The policy is composed as a run composes it, and only a policy read from the base commit counts: a pull request cannot switch AI or its settings on for itself.
        var policySource = getVariable("EIP_POLICY_SOURCE");
        if (!string.Equals(policySource?.Trim(), "base", StringComparison.Ordinal))
            return Refuse(FixRunReasons.PolicyNotBase, "EIP_POLICY_SOURCE must be base", context);
        var composition = PolicyComposer.Compose(new PolicyCompositionRequest
        {
            RepoRoot = checkout,
            PolicyPath = getVariable("EIP_POLICY_PATH") ?? "policy/policy.yml",
            PolicySource = policySource,
            AdvisoryRun = false,
            BasePolicyPath = getVariable("EIP_BASE_POLICY_PATH"),
            OverlaySetting = getVariable("EIP_POLICY_OVERLAY"),
            OrgPolicyPath = getVariable("EIP_ORG_POLICY_PATH"),
            OrgPolicySource = getVariable("EIP_ORG_POLICY_SOURCE")
        });
        if (composition.PolicyRefusalFailsRun || composition.OrgPolicyFailsRun)
            return Refuse(FixRunReasons.PolicyNotBase, "a policy layer was refused", context);

        var policy = composition.EffectivePolicyPath;
        var runner = clientFactory != null ? new FixRunner(clientFactory, getVariable) : new FixRunner(AiClientFactory.Create, getVariable);
        var result = runner.Run(new FixRunRequest
        {
            CheckoutRoot = checkout,
            Findings = file.Findings,
            FindingIds = requested,
            Ai = PolicyLoader.LoadAIConfig(policy),
            SecretPatterns = PolicyLoader.LoadSecretScan(policy).Patterns,
            Limits = limits
        });
        FixArtefactWriter.Write(outputDir, result, context, limits);
        output.WriteLine(FixArtefactWriter.ConsoleLine(result) + $" Wrote {FixArtefactWriter.ProposalsFile} and {FixArtefactWriter.SummaryFile} to {outputDir}.");
        return result.Status == FixRunResult.Refused ? ExitRefused : ExitOk;
    }
}
