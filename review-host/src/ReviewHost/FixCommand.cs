using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Plugins.Autofix;

namespace ReviewHost;

/// <summary>
/// Runs <c>ReviewHost --fix</c> (<c>docs/design/ai-autofix.md</c>, steps 3a and 3d): reads the review run's <c>findings.json</c> and the trusted policy (labelled
/// <c>base</c>: never the pull request's copy), refuses the run unless <c>ai.autofix.enabled</c> is true and the secret patterns are not empty, runs
/// <see cref="FixRunner"/> with the limits of <c>ai.autofix</c> on the head checkout and writes <c>fix-proposals.json</c> and <c>fix-summary.json</c>. It has no permission of its own: it pushes nothing,
/// posts nothing and runs nothing from the checkout, and the model key comes from the environment. The checkout is untrusted: neither the policy nor the output
/// folder may lie inside it, also not through a symbolic link.
/// </summary>
public static class FixCommand
{
    public const int ExitOk = 0;
    public const int ExitRefused = 1;
    public const int ExitUsage = 2;

    private static readonly Regex Sha = new("^[0-9a-f]{40}([0-9a-f]{24})?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex RefName = new("^refs/[A-Za-z0-9._/-]{1,200}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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
        var outputSetting = parsed.Output ?? getVariable("EIP_OUTPUT");
        if (parsed.Error == null && string.IsNullOrWhiteSpace(outputSetting))
            parsed = parsed with { Error = "--output (or EIP_OUTPUT) is required: a folder outside the checkout" };
        if (parsed.Error != null)
        {
            error.WriteLine($"ReviewHost: {parsed.Error}");
            error.WriteLine(FixCommandLine.Usage);
            return ExitUsage;
        }

        try
        {
            return RunChecked(parsed, outputSetting!, output, error, currentDirectory, getVariable, clientFactory);
        }
        catch (Exception ex)
        {
            // Only the type: a message can echo a path, a policy value or an endpoint.
            error.WriteLine($"EIP fix failed ({ex.GetType().Name}).");
            return ExitRefused;
        }
    }

    private static int RunChecked(
        FixCommandArguments parsed,
        string outputSetting,
        TextWriter output,
        TextWriter error,
        string currentDirectory,
        Func<string, string?> getVariable,
        Func<AiProviderConfig, IAiChatClient>? clientFactory)
    {
        var checkout = Path.GetFullPath(Path.Combine(currentDirectory, parsed.Checkout ?? getVariable("GITHUB_WORKSPACE") ?? currentDirectory));
        var outputDir = Path.GetFullPath(Path.Combine(currentDirectory, outputSetting));
        if (OutputProblem(outputDir, checkout) is { } outputProblem)
        {
            error.WriteLine($"EIP fix refused: the output folder {outputProblem}; nothing is written.");
            return ExitRefused;
        }
        FixArtefactWriter.DeleteStale(outputDir);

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
        if (!string.Equals(parsed.HeadSha, file.HeadSha, StringComparison.Ordinal))
            return Refuse(FixRunReasons.HeadMoved, "the head SHA is not the head SHA of the findings.json run", context);
        if (CheckoutHead(checkout, out var checkoutHead) && !string.Equals(checkoutHead, parsed.HeadSha, StringComparison.Ordinal))
            return Refuse(FixRunReasons.HeadMoved, checkoutHead == null ? "the HEAD of the checkout cannot be read" : "the checkout is not at the head SHA", context);

        // Only a policy read from the base commit counts, so a pull request cannot switch AI on or point it at its own host. The label alone proves nothing:
        // the repository policy and the EIP base policy must be absolute paths outside the checkout, also after following symbolic links.
        var policySource = getVariable("EIP_POLICY_SOURCE");
        if (!string.Equals(policySource?.Trim(), "base", StringComparison.Ordinal))
            return Refuse(FixRunReasons.PolicyNotBase, "EIP_POLICY_SOURCE must be base", context);
        var repoPolicy = getVariable("EIP_POLICY_PATH");
        if (PolicyProblem(repoPolicy, checkout) is { } repoProblem)
            return Refuse(FixRunReasons.PolicyNotBase, $"EIP_POLICY_PATH {repoProblem}", context);
        var basePolicy = getVariable("EIP_BASE_POLICY_PATH");
        if (string.IsNullOrWhiteSpace(basePolicy))
            basePolicy = PolicyComposer.DefaultBasePolicyPath();
        if (PolicyProblem(basePolicy, checkout) is { } baseProblem)
            return Refuse(FixRunReasons.PolicyNotBase, $"the EIP base policy {baseProblem}", context);

        var composition = PolicyComposer.Compose(new PolicyCompositionRequest
        {
            RepoRoot = checkout,
            PolicyPath = repoPolicy!,
            PolicySource = policySource,
            AdvisoryRun = false,
            BasePolicyPath = basePolicy,
            OverlaySetting = getVariable("EIP_POLICY_OVERLAY"),
            OrgPolicyPath = getVariable("EIP_ORG_POLICY_PATH"),
            OrgPolicySource = getVariable("EIP_ORG_POLICY_SOURCE")
        });
        if (composition.PolicyRefusalFailsRun || composition.OrgPolicyFailsRun)
            return Refuse(FixRunReasons.PolicyNotBase, "a policy layer was refused", context);

        var policy = composition.EffectivePolicyPath;
        var ai = PolicyLoader.LoadAIConfig(policy);
        var autofix = PolicyLoader.LoadAutofix(policy);
        var secretPatterns = PolicyLoader.LoadSecretScan(policy).Patterns;
        limits = LimitsFrom(autofix);
        // With AI off the runner refuses the run itself (ai-disabled), so the reply says that AI is off, as the design note asks.
        if (ai.Enabled && !autofix.Enabled)
            return Refuse(FixRunReasons.AutofixDisabled, "ai.autofix.enabled is not true in the effective policy, so the AI fix command is off", context);
        // Redaction replaces values that match the secret patterns before anything is sent. A policy layer that leaves the list empty (for example a
        // repository secretScan section without patterns) would send code unredacted, so the run stops instead.
        if (ai.Enabled && secretPatterns.Count == 0)
            return Refuse(FixRunReasons.NoSecretPatterns, "the effective policy has no secret patterns, so code near a finding could not be cleaned of secrets before it is sent", context);

        var runner = clientFactory != null ? new FixRunner(clientFactory, getVariable) : new FixRunner(AiClientFactory.Create, getVariable);
        var result = runner.Run(new FixRunRequest
        {
            CheckoutRoot = checkout,
            Findings = file.Findings,
            FindingIds = requested,
            Ai = ai,
            SecretPatterns = secretPatterns,
            Limits = limits
        });
        FixArtefactWriter.Write(outputDir, result, context, limits);
        output.WriteLine(FixArtefactWriter.ConsoleLine(result) + $" Wrote {FixArtefactWriter.ProposalsFile} and {FixArtefactWriter.SummaryFile}.");
        return result.Status == FixRunResult.Refused ? ExitRefused : ExitOk;
    }

    /// <summary>The limits of a fix run from <c>ai.autofix</c>: the policy's caps and window, already kept within their hard maximums by the loader, and its <c>ciFiles</c> list.</summary>
    public static FixLimits LimitsFrom(AutofixConfig autofix) => new()
    {
        MaxFiles = autofix.MaxFiles,
        MaxChangedLines = autofix.MaxChangedLines,
        LineWindow = autofix.LineWindow,
        CiFiles = autofix.CiFiles
    };

    /// <summary>Why a policy path is not acceptable, or null: it must be set, absolute and outside the checkout by spelling and by its final target.</summary>
    public static string? PolicyProblem(string? path, string checkout)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "is not set";
        if (!Path.IsPathRooted(path))
            return "is not an absolute path";
        var full = Path.GetFullPath(path);
        if (PathContainment.IsLexicallyInside(full, checkout) || PathContainment.IsInside(full, checkout))
            return "lies inside the checkout";
        return null;
    }

    /// <summary>
    /// Why the output folder is not acceptable, or null: it must lie outside the checkout by spelling and by final target, and no existing component of its path may be a
    /// symbolic link, so a link committed to the pull request (or planted elsewhere) cannot redirect a write.
    /// </summary>
    public static string? OutputProblem(string outputDir, string checkout)
    {
        if (PathContainment.IsLexicallyInside(outputDir, checkout) || PathContainment.IsInside(outputDir, checkout))
            return "lies inside the checkout";
        var root = Path.GetPathRoot(outputDir) ?? "";
        var current = root;
        foreach (var part in outputDir[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var info = new FileInfo(current);
            if (info.LinkTarget != null)
                return "has a symbolic link on its path";
            if (!info.Exists && !Directory.Exists(current))
                break;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return "has a symbolic link on its path";
        }
        return null;
    }

    /// <summary>
    /// Reads the commit the checkout is at from <c>.git/HEAD</c> (a detached SHA, or a branch ref resolved through its loose file or <c>packed-refs</c>) without running git.
    /// Returns false when the checkout has no <c>.git</c> folder; true with a null <paramref name="sha"/> when one exists but the HEAD cannot be read.
    /// </summary>
    public static bool CheckoutHead(string checkout, out string? sha)
    {
        sha = null;
        if (!Directory.Exists(Path.Combine(checkout, ".git")))
            return false;
        var head = SafeFileReader.ReadText(checkout, ".git/HEAD");
        if (head.Status != SafeReadStatus.Ok)
            return true;
        var text = head.Text.Trim();
        if (Sha.IsMatch(text))
        {
            sha = text;
            return true;
        }
        if (!text.StartsWith("ref: ", StringComparison.Ordinal))
            return true;
        var name = text[5..].Trim();
        if (!RefName.IsMatch(name) || name.Contains("..", StringComparison.Ordinal))
            return true;
        var loose = SafeFileReader.ReadText(checkout, ".git/" + name);
        if (loose.Status == SafeReadStatus.Ok && Sha.IsMatch(loose.Text.Trim()))
        {
            sha = loose.Text.Trim();
            return true;
        }
        var packed = SafeFileReader.ReadText(checkout, ".git/packed-refs");
        if (packed.Status != SafeReadStatus.Ok)
            return true;
        foreach (var line in packed.Text.Split('\n'))
        {
            var parts = line.Trim().Split(' ');
            if (parts.Length == 2 && parts[1] == name && Sha.IsMatch(parts[0]))
            {
                sha = parts[0];
                return true;
            }
        }
        return true;
    }
}
