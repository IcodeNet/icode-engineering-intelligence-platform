using System.Net;
using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The <c>prHygiene.linkedIssue</c> rule: the policy keys and their validation, the finding of each lookup outcome and close reason, the Analysis limits entries
/// with their reason codes, the modes, the Pre-merge checks row, and the token, which appears in no finding, limit or artefact.
/// </summary>
[Collection("IssueTokenEnvironment")]
public class LinkedIssueRuleTests : IDisposable
{
    private const string Repo = "acme-co/acme-orders-web";
    private const string TokenValue = "synthetic-rule-token-for-tests";
    private readonly List<string> _tempPaths = new();

    public void Dispose()
    {
        foreach (var p in _tempPaths)
        {
            try
            {
                if (File.Exists(p))
                    File.Delete(p);
                else if (Directory.Exists(p))
                    Directory.Delete(p, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string Policy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-linked-issue-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempPaths.Add(path);
        return path;
    }

    private const string Warning = "prHygiene:\n  linkedIssue:\n    mode: warning\n";
    private static readonly GateConfig MinorGate = new() { FailThreshold = Severity.Minor, AdvisoryOnly = false };

    private static LinkedIssueCheck Read(string reference, bool open, string? reason, bool pullRequest = false, params string[] labels) =>
        new(reference, !reference.Contains('/'), LinkedIssueStatus.Read, new LinkedIssueFacts(open, reason, pullRequest, labels));

    private static LinkedIssueLookup Lookup(params LinkedIssueCheck[] checks) => new() { References = checks };

    private (List<Finding> Findings, IReadOnlyList<AnalysisLimit> Limits) Evaluate(string yaml, LinkedIssueLookup? lookup, string body = "Adds the export. Closes #12")
    {
        var limits = new AnalysisLimits();
        var context = new ReviewContext { RepoRoot = "/tmp", PolicyPath = Policy(yaml), PrTitle = "feat: add the order export", PrBody = body, LinkedIssues = lookup, Limits = limits };
        var findings = new PrHygieneSkill().Evaluate(context).Select(f => f with { SourcePlugin = PrHygieneSkill.PluginName }).ToList();
        return (findings, limits.Snapshot());
    }

    // --- Policy keys ---

    [Fact]
    public void Loader_ReadsEveryKey_WithTheDefaults()
    {
        var off = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  linkedIssue:\n    allowedRepositories: ['acme-co/acme-billing']\n"));
        Assert.False(off.LinkedIssue.Enabled);

        var config = PolicyLoader.LoadPrHygiene(Policy(Warning));
        Assert.True(config.LinkedIssue.Enabled);
        Assert.Equal(PrCheckMode.Warning, config.LinkedIssue.Mode);
        Assert.Empty(config.LinkedIssue.AllowedRepositories);
        Assert.Null(config.LinkedIssue.RequiredLabel);
        Assert.False(config.LinkedIssue.AllowClosedCompleted);
        Assert.True(config.LinkedIssue.RequireClosingReference);
        Assert.Equal(Severity.Minor, config.LinkedIssue.Severity);
        Assert.True(config.AnyEnabled);
        Assert.Empty(config.Warnings);

        var full = PolicyLoader.LoadPrHygiene(Policy(
            "prHygiene:\n  linkedIssue:\n    mode: error\n    allowedRepositories: ['acme-co/acme-billing', 'acme-co/acme.docs_site']\n    requiredLabel: ready\n" +
            "    allowClosedCompleted: true\n    requireClosingReference: false\n    severity: major\n"));
        Assert.Equal(PrCheckMode.Error, full.LinkedIssue.Mode);
        Assert.Equal(new[] { "acme-co/acme-billing", "acme-co/acme.docs_site" }, full.LinkedIssue.AllowedRepositories);
        Assert.Equal("ready", full.LinkedIssue.RequiredLabel);
        Assert.True(full.LinkedIssue.AllowClosedCompleted);
        Assert.False(full.LinkedIssue.RequireClosingReference);
        Assert.Equal(Severity.Major, full.LinkedIssue.Severity);
        Assert.Equal(new[] { "prHygiene.linkedIssue" }, full.ErrorModeRuleKeys);
        Assert.Empty(full.Warnings);
    }

    [Theory]
    [InlineData("requiredLabel: null")]
    [InlineData("requiredLabel: ~")]
    [InlineData("requiredLabel: ''")]
    public void RequiredLabel_Null_ChecksNoLabel(string line)
    {
        var config = PolicyLoader.LoadPrHygiene(Policy(Warning + "    " + line + "\n"));
        Assert.Null(config.LinkedIssue.RequiredLabel);
        Assert.Empty(config.Warnings);
    }

    [Fact]
    public void Loader_ReportsValuesItCannotUse()
    {
        var repos = string.Join(", ", Enumerable.Range(1, 21).Select(i => $"'acme-co/repo-{i}'"));
        var config = PolicyLoader.LoadPrHygiene(Policy(
            $"prHygiene:\n  linkedIssue:\n    mode: warning\n    allowedRepositories: ['not a repo', 'acme-co', {repos}]\n    requiredLabel: '{new string('r', 51)}'\n    severity: urgent\n"));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.linkedIssue.allowedRepositories[0]: 'not a repo' is not of the form <org>/<repo>", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.linkedIssue.allowedRepositories[1]: 'acme-co' is not of the form", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.linkedIssue.allowedRepositories: more than 20 repositories", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.linkedIssue.requiredLabel: longer than 50 characters", StringComparison.Ordinal));
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.linkedIssue.severity: 'urgent' is not Info, Minor, Major or Blocker", StringComparison.Ordinal));
        Assert.Equal(18, config.LinkedIssue.AllowedRepositories.Count);
        Assert.Null(config.LinkedIssue.RequiredLabel);
        Assert.Equal(Severity.Minor, config.LinkedIssue.Severity);
    }

    [Fact]
    public void BooleanKeys_ThatAreNotBooleans_AreReported_AndTakeTheirDefault()
    {
        var path = Policy("prHygiene:\n  linkedIssue:\n    enabled: sometimes\n    allowClosedCompleted: perhaps\n    requireClosingReference: maybe\n");
        var warnings = PolicyLoader.GetBooleanWarnings(path);
        Assert.Contains("prHygiene.linkedIssue.enabled: 'sometimes' is not a boolean; using false", warnings);
        Assert.Contains("prHygiene.linkedIssue.allowClosedCompleted: 'perhaps' is not a boolean; using false", warnings);
        Assert.Contains("prHygiene.linkedIssue.requireClosingReference: 'maybe' is not a boolean; using true", warnings);

        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  linkedIssue:\n    mode: warning\n    allowClosedCompleted: perhaps\n    requireClosingReference: maybe\n"));
        Assert.False(config.LinkedIssue.AllowClosedCompleted);
        Assert.True(config.LinkedIssue.RequireClosingReference);
    }

    [Fact]
    public void Validator_KnowsEveryKey_AndReportsAnUnknownOne()
    {
        Assert.Empty(PolicyValidator.Validate(Policy(
            "prHygiene:\n  linkedIssue:\n    mode: warning\n    enabled: true\n    allowedRepositories: []\n    requiredLabel: null\n    allowClosedCompleted: false\n    requireClosingReference: true\n    severity: Minor\n")));
        var warnings = PolicyValidator.Validate(Policy("prHygiene:\n  linkedIssue:\n    mode: warning\n    requiredLabels: [ready]\n"));
        Assert.Contains(warnings, w => w.Contains("prHygiene.linkedIssue.requiredLabels", StringComparison.Ordinal));
    }

    [Fact]
    public void ModeAndEnabled_Disagreeing_IsReported()
    {
        var config = PolicyLoader.LoadPrHygiene(Policy("prHygiene:\n  linkedIssue:\n    mode: error\n    enabled: false\n"));
        Assert.True(config.LinkedIssue.Enabled);
        Assert.Contains(config.Warnings, w => w.StartsWith("prHygiene.linkedIssue: mode 'error' and enabled: false disagree", StringComparison.Ordinal));
    }

    // --- Findings ---

    [Fact]
    public void NoClosingReference_IsMissing_UnlessThePolicyAllowsIt()
    {
        var (findings, _) = Evaluate(Warning, Lookup(), "See #12 for the background.");
        var missing = Assert.Single(findings);
        Assert.Equal(PrHygieneSkill.LinkedIssueMissingId, missing.Id);
        Assert.Equal(PrHygieneSkill.LinkedIssueRule, missing.Rule);
        Assert.Equal("The pull request closes no issue. Add a closing reference such as 'Closes #123'.", missing.Message);
        Assert.Equal("", missing.File);

        var (allowed, _) = Evaluate(Warning + "    requireClosingReference: false\n", Lookup(), "See #12.");
        Assert.Empty(allowed);
    }

    [Fact]
    public void OpenIssue_Passes_IncludingAReopenedOne()
    {
        var (findings, limits) = Evaluate(Warning, Lookup(Read("#12", true, null), Read("#13", true, "reopened")));
        Assert.Empty(findings);
        Assert.Empty(limits);
    }

    [Theory]
    [InlineData("completed", "completed")]
    [InlineData("not_planned", "not planned")]
    [InlineData("duplicate", "duplicate")]
    [InlineData(null, "reason unknown")]
    [InlineData("reopened", "reason unknown")]
    public void ClosedIssue_NamesTheCloseReasonInWords(string? reason, string words)
    {
        var (findings, _) = Evaluate(Warning, Lookup(Read("#12", false, reason)));
        var closed = Assert.Single(findings);
        Assert.Equal(PrHygieneSkill.LinkedIssueClosedId, closed.Id);
        Assert.Equal($"Linked issue #12 is closed ({words}).", closed.Message);
    }

    [Theory]
    [InlineData("completed", true)]
    [InlineData("not_planned", false)]
    [InlineData("duplicate", false)]
    [InlineData(null, false)]
    public void AllowClosedCompleted_AcceptsOnlyCompleted(string? reason, bool passes)
    {
        var (findings, _) = Evaluate(Warning + "    allowClosedCompleted: true\n", Lookup(Read("#12", false, reason)));
        Assert.Equal(passes, findings.Count == 0);
    }

    [Fact]
    public void EachOutcome_HasItsFindingAndFixedMessage()
    {
        var lookup = Lookup(
            new LinkedIssueCheck("#1", true, LinkedIssueStatus.NotFound),
            Read("#2", true, null, pullRequest: true),
            new LinkedIssueCheck("#3", true, LinkedIssueStatus.Moved),
            new LinkedIssueCheck("acme-co/acme-billing#4", false, LinkedIssueStatus.Disabled),
            new LinkedIssueCheck("acme-co/acme-legacy#5", false, LinkedIssueStatus.OutsideAllowedRepositories));
        var (findings, limits) = Evaluate(Warning, lookup);
        Assert.Empty(limits);
        Assert.Equal(new[]
        {
            (PrHygieneSkill.LinkedIssueNotFoundId, "Linked issue #1 does not exist or the run token cannot see it."),
            (PrHygieneSkill.LinkedIssueIsPullRequestId, "#2 is a pull request, not an issue."),
            (PrHygieneSkill.LinkedIssueMovedId, "Linked issue #3 has moved to another repository. Reference it at its new place."),
            (PrHygieneSkill.LinkedIssueDisabledId, "Issues are turned off in the repository of acme-co/acme-billing#4, so it cannot be a linked issue."),
            (PrHygieneSkill.LinkedIssueRepositoryId, "Linked issue acme-co/acme-legacy#5 is in a repository the policy does not allow (prHygiene.linkedIssue.allowedRepositories)."),
        }, findings.Select(f => (f.Id, f.Message)));
        Assert.All(findings, f => Assert.Equal(PrHygieneSkill.LinkedIssueRule, f.Rule));
    }

    [Fact]
    public void RequiredLabel_IsMatchedWithoutRegardToCase()
    {
        var yaml = Warning + "    requiredLabel: Ready\n";
        var (has, _) = Evaluate(yaml, Lookup(Read("#12", true, null, false, "ready")));
        Assert.Empty(has);

        var (lacks, _) = Evaluate(yaml, Lookup(Read("#12", true, null, false, "backend")));
        var label = Assert.Single(lacks);
        Assert.Equal(PrHygieneSkill.LinkedIssueLabelId, label.Id);
        Assert.Equal("Linked issue #12 lacks the label 'Ready' that the policy requires (prHygiene.linkedIssue.requiredLabel).", label.Message);
    }

    [Theory]
    [InlineData(LinkedIssueReasons.ApiUnavailable, AnalysisLimitKinds.Skip)]
    [InlineData(LinkedIssueReasons.RateLimited, AnalysisLimitKinds.Skip)]
    [InlineData(LinkedIssueReasons.Timeout, AnalysisLimitKinds.Timeout)]
    [InlineData(LinkedIssueReasons.NoToken, AnalysisLimitKinds.Skip)]
    [InlineData(LinkedIssueReasons.NoAccess, AnalysisLimitKinds.Skip)]
    public void IssueNotRead_GivesNoFinding_AndAnAnalysisLimitWithTheReasonCode(string code, string kind)
    {
        var (findings, limits) = Evaluate(Warning, Lookup(new LinkedIssueCheck("#12", true, LinkedIssueStatus.NotChecked, ReasonCode: code)));
        Assert.Empty(findings);
        var limit = Assert.Single(limits);
        Assert.Equal(PrHygieneSkill.LinkedIssueLimitArea, limit.Area);
        Assert.Equal(kind, limit.Kind);
        Assert.StartsWith($"linked-issue: #12 not checked ({code}): ", limit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ReferencesBeyondTheCap_AreOneCapEntry()
    {
        var lookup = new LinkedIssueLookup { References = Enumerable.Range(1, 5).Select(i => Read($"#{i}", true, null)).ToArray(), ReferencesBeyondCap = 2 };
        var (findings, limits) = Evaluate(Warning, lookup);
        Assert.Empty(findings);
        var limit = Assert.Single(limits);
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Equal(2, limit.Count);
        Assert.StartsWith("linked-issue: 2 closing references after the first 5 not checked (cap-reached)", limit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutAHostLookup_EveryReferenceIsNotCheckedWithNoToken()
    {
        var (findings, limits) = Evaluate(Warning, null, "Closes #12");
        Assert.Empty(findings);
        Assert.Contains(limits, l => l.Detail.StartsWith("linked-issue: #12 not checked (no-token)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("warning", true, false)]
    [InlineData("error", false, true)]
    public void Mode_SetsAdvisoryOrBlocksAtAnySeverity(string mode, bool advisory, bool blocks)
    {
        var (findings, _) = Evaluate($"prHygiene:\n  linkedIssue:\n    mode: {mode}\n    severity: Info\n", Lookup(Read("#12", false, "not_planned")));
        var finding = Assert.Single(findings);
        Assert.Equal(advisory, finding.Advisory);
        Assert.Equal(blocks, finding.BlocksAtAnySeverity);
        Assert.Equal(blocks, GateLogic.Blocks(finding, MinorGate));
        Assert.Equal("prHygiene.linkedIssue", PrHygieneSkill.PolicyKeyOfRule(finding.Rule));
    }

    [Fact]
    public void ModeOff_RunsNothing()
    {
        var (findings, limits) = Evaluate("prHygiene:\n  linkedIssue:\n    mode: off\n", Lookup(), "No reference.");
        Assert.Empty(findings);
        Assert.Empty(limits);
    }

    // --- Pre-merge checks row ---

    private PreMergeCheck Row(string yaml, LinkedIssueLookup? lookup, string body = "Closes #12")
    {
        var (findings, _) = Evaluate(yaml, lookup, body);
        var checks = PreMergeChecksBuilder.Build(PolicyLoader.LoadPrHygiene(Policy(yaml)), findings, "feat: add the order export", "success", MinorGate, null, lookup);
        return Assert.Single(checks!.Checks);
    }

    [Fact]
    public void Row_Pass_Fail_Warning_AndNotRun()
    {
        var pass = Row(Warning, Lookup(Read("#12", true, null)));
        Assert.Equal(PreMergeChecksBuilder.LinkedIssueStateCheck, pass.Name);
        Assert.Equal(PreMergeCheckResult.Pass, pass.Result);
        Assert.Equal("Every linked issue was read and meets the policy.", pass.Why);

        var none = Row(Warning + "    requireClosingReference: false\n", Lookup(), "No reference.");
        Assert.Equal(PreMergeCheckResult.Pass, none.Result);
        Assert.Equal("The pull request closes no issue, and the policy does not require a closing reference.", none.Why);

        var warning = Row(Warning, Lookup(Read("#12", false, null)));
        Assert.Equal(PreMergeCheckResult.Warning, warning.Result);
        Assert.Equal("1 linked issue is closed, but it does not block the merge.", warning.Why);

        var fail = Row("prHygiene:\n  linkedIssue:\n    mode: error\n", Lookup(Read("#12", true, null, true), Read("#13", true, null, true)));
        Assert.Equal(PreMergeCheckResult.Fail, fail.Result);
        Assert.Equal("2 closing references name pull requests, so it blocks the merge.", fail.Why);

        var missing = Row("prHygiene:\n  linkedIssue:\n    mode: error\n", Lookup(), "No reference.");
        Assert.Equal("The pull request closes no issue, so it blocks the merge.", missing.Why);

        var notRun = Row(Warning, Lookup(new LinkedIssueCheck("#12", true, LinkedIssueStatus.NotChecked, ReasonCode: LinkedIssueReasons.ApiUnavailable)));
        Assert.Equal(PreMergeCheckResult.NotRun, notRun.Result);
        Assert.Equal("The issue could not be read, so the check did not decide.", notRun.Why);

        var capped = Row(Warning, new LinkedIssueLookup { References = new[] { Read("#12", true, null) }, ReferencesBeyondCap = 1 });
        Assert.Equal(PreMergeCheckResult.NotRun, capped.Result);
    }

    [Fact]
    public void Row_AFindingWins_OverAnIssueNotRead()
    {
        var row = Row(Warning, Lookup(Read("#1", false, null), new LinkedIssueCheck("#2", true, LinkedIssueStatus.NotChecked, ReasonCode: LinkedIssueReasons.Timeout)));
        Assert.Equal(PreMergeCheckResult.Warning, row.Result);
    }

    // --- The token ---

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task Token_AppearsInNoFinding_Limit_OrArtefact()
    {
        var tokens = new GitHubIssueTokens(GitHubIssueToken.From(TokenValue), GitHubIssueToken.From(TokenValue + "x"));
        var calls = 0;
        using var provider = new GitHubIssueProvider(new StubHandler(_ => (++calls) switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"state\": \"closed\", \"state_reason\": \"not_planned\", \"labels\": []}", Encoding.UTF8, "application/json") },
            2 => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        }));
        var yaml = Warning + "    requiredLabel: ready\n";
        var rule = PolicyLoader.LoadPrHygiene(Policy(yaml)).LinkedIssue;
        var body = "Closes #1\nCloses #2\nCloses #3\nCloses acme-co/acme-legacy#4";
        var lookup = await LinkedIssueLookupRunner.RunAsync(rule, "feat: add the order export", body, Repo, provider, tokens);
        var (findings, limits) = Evaluate(yaml, lookup, body);
        Assert.NotEmpty(findings);
        Assert.NotEmpty(limits);

        var outDir = Path.Combine(Path.GetTempPath(), $"eip-linked-issue-out-{Guid.NewGuid():N}");
        _tempPaths.Add(outDir);
        var checks = PreMergeChecksBuilder.Build(PolicyLoader.LoadPrHygiene(Policy(yaml)), findings, "feat: add the order export", "success", MinorGate, null, lookup);
        ArtifactWriter.Write(outDir, findings, new ArtifactMetadata { PreMergeChecks = checks }, limits: limits);
        var written = Directory.GetFiles(outDir).Select(File.ReadAllText).ToList();
        Assert.NotEmpty(written);
        foreach (var text in written.Concat(findings.Select(f => f.Message + f.Suggestion)).Concat(limits.Select(l => l.Detail)))
            Assert.DoesNotContain(TokenValue, text, StringComparison.Ordinal);
    }

    [Fact]
    public void TakeFromEnvironment_RemovesBothVariables()
    {
        var oldRun = Environment.GetEnvironmentVariable(GitHubIssueTokens.RunTokenVariable);
        var oldOther = Environment.GetEnvironmentVariable(GitHubIssueTokens.OtherTokenVariable);
        try
        {
            Environment.SetEnvironmentVariable(GitHubIssueTokens.RunTokenVariable, TokenValue);
            Environment.SetEnvironmentVariable(GitHubIssueTokens.OtherTokenVariable, "  ");
            var tokens = GitHubIssueTokens.TakeFromEnvironment();
            Assert.NotNull(tokens.RunToken);
            Assert.Null(tokens.OtherToken);
            Assert.Null(Environment.GetEnvironmentVariable(GitHubIssueTokens.RunTokenVariable));
            Assert.Null(Environment.GetEnvironmentVariable(GitHubIssueTokens.OtherTokenVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(GitHubIssueTokens.RunTokenVariable, oldRun);
            Environment.SetEnvironmentVariable(GitHubIssueTokens.OtherTokenVariable, oldOther);
        }
    }
}
