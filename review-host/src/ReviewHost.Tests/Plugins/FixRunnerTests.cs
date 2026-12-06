using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Plugins.Autofix;
using ReviewHost.Tests.AiEval;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// The fix run of <c>ReviewHost --fix</c> (step 3a of docs/design/ai-autofix.md) with a fake AI client: accepted and rejected patches, ineligible findings refused
/// before any call, the run caps, governance and cost stops, redaction before the call, the recorded fix replies, and artefacts that hold no secret or prompt.
/// </summary>
public sealed class FixRunnerTests : IDisposable
{
    private const string File1 = "src/app/values.ts";
    private const string Id1 = "0123456789abcdef0123456789abcdef";
    private const string Secret = "sk_live_ABCDEFGHIJKLMNOP";
    private static readonly string Content = string.Join("\n", Enumerable.Range(1, 20).Select(n => $"line {n}")) + "\n";
    private static readonly SecretPattern TestPattern = new("test-live-key", "sk_live_[A-Za-z0-9]{16}");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-fix-run-{Guid.NewGuid():N}");

    public FixRunnerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>A client that answers from a function of the user message and records every request; it makes no network call.</summary>
    private sealed class FakeClient : IAiChatClient
    {
        private readonly Func<string, string> _reply;
        public List<AiChatRequest> Requests { get; } = new();
        public Exception? Throw { get; init; }

        public FakeClient(Func<string, string> reply) => _reply = reply;

        public string Provider => "openai";

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) =>
            Complete(new AiChatRequest(model, systemPrompt, userMessage, maxOutputTokens, TimeSpan.FromSeconds(30)));

        public AiChatResponse Complete(AiChatRequest request)
        {
            Requests.Add(request);
            if (Throw != null)
                throw Throw;
            return new AiChatResponse(_reply(request.UserMessage), new AiUsage(100, 20));
        }
    }

    private static string IdOf(string userMessage) =>
        userMessage.Split('\n').First(line => line.StartsWith("id: ", StringComparison.Ordinal))[4..];

    private static string Id(int n) => n.ToString("x32");

    private static string Header(string path = File1) => $"--- a/{path}\n+++ b/{path}\n";

    private const string GoodHunk = "@@ -9,3 +9,3 @@\n line 9\n-line 10\n+line ten\n line 11\n";

    private static string Reply(params (string Id, string Patch)[] fixes) =>
        JsonSerializer.Serialize(new { fixes = fixes.Select(f => new { findingId = f.Id, patch = f.Patch }) });

    private static Finding NewFinding(string id = Id1, string file = File1, int? line = 10) => new()
    {
        Id = id,
        Rule = "no-magic",
        Severity = Severity.Minor,
        Category = "Maintainability",
        Message = "Name the value.",
        File = file,
        Line = line,
        SourcePlugin = "CustomRules"
    };

    private static AIConfig Ai(Func<AIConfig, AIConfig>? change = null)
    {
        var config = new AIConfig { Enabled = true, Provider = "openai", Deployment = "fix-model", CostPerMillionInputTokens = 2m, CostPerMillionOutputTokens = 8m };
        return change == null ? config : change(config);
    }

    private void WriteFile(string path, string content)
    {
        var full = Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private (FixRunResult Result, FakeClient Client, int Builds) Run(
        IReadOnlyList<Finding> findings,
        Func<string, string> reply,
        IReadOnlyList<string>? ids = null,
        AIConfig? ai = null,
        FixLimits? limits = null,
        IReadOnlyList<SecretPattern>? patterns = null,
        Exception? fail = null)
    {
        var client = new FakeClient(reply) { Throw = fail };
        var builds = 0;
        var runner = new FixRunner(_ => { builds++; return client; }, _ => null);
        var result = runner.Run(new FixRunRequest
        {
            CheckoutRoot = _root,
            Findings = findings,
            FindingIds = ids,
            Ai = ai ?? Ai(),
            SecretPatterns = patterns ?? new[] { TestPattern },
            Limits = limits ?? new FixLimits()
        });
        return (result, client, builds);
    }

    [Fact]
    public void Accepted_APatchWithinTheWindow_IsProposed_WithTheAiRecord()
    {
        WriteFile(File1, Content);

        var (result, client, _) = Run(new[] { NewFinding() }, _ => Reply((Id1, Header() + GoodHunk)));

        Assert.Equal(FixRunResult.Completed, result.Status);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(FixFindingResult.Accepted, finding.Status);
        Assert.Null(finding.Reason);
        Assert.Equal(Header() + GoodHunk, finding.Patch);
        Assert.Equal(File1, finding.File);
        Assert.Equal(2, finding.ChangedLines);
        Assert.Single(client.Requests);
        Assert.Equal(AiResponseFormat.JsonObject, client.Requests[0].ResponseFormat);
        Assert.Equal("fix-model", client.Requests[0].Model);
        Assert.Equal(AiAuditStatus.Completed, result.Ai.Status);
        Assert.Equal("fix-v1", result.Ai.PromptVersion);
        Assert.Equal(FixPromptBuilder.PromptSha256, result.Ai.PromptSha256);
        Assert.Equal("openai", result.Ai.Provider);
        Assert.Equal(1, result.Ai.Calls);
        Assert.Equal(100, result.Ai.InputTokens);
        Assert.Equal(20, result.Ai.OutputTokens);
        Assert.Equal(0.00036m, result.Ai.EstimatedCost);
        Assert.Equal("USD", result.Ai.Currency);
        Assert.Null(result.Ai.Chain);
    }

    public static IEnumerable<object[]> RejectedPatches() => new[]
    {
        new object[] { Header() + "@@ -1,2 +1,2 @@\n-line 1\n+line one\n line 2\n", FixReasons.OutsideFindingRange },
        new object[] { Header() + "@@ -9,3 +9,3 @@\n line nine\n-line 10\n+line ten\n line 11\n", FixReasons.ApplyCheckFailed },
        new object[] { Header() + "@@ -9,3 +9,3 @@\n line 9\n-line 10\n+key = [REDACTED:x]\n line 11\n", FixReasons.RedactionMarker },
        new object[] { Header(".github/workflows/ci.yml") + GoodHunk, FixReasons.PathDenied },
        new object[] { Header("scripts/build.sh") + GoodHunk, FixReasons.CiFileDenied },
        new object[] { Header("src/app/other.ts") + GoodHunk, FixReasons.FileNotInPr },
        new object[] { Header() + "@@ -10,1 +10,45 @@\n-line 10\n" + string.Concat(Enumerable.Repeat("+added\n", 45)), FixReasons.CapExceeded },
        new object[] { "not a diff", FixReasons.NoPatch }
    };

    [Theory]
    [MemberData(nameof(RejectedPatches))]
    public void Rejected_APatchThatFailsAContractCheck_HasItsReasonCode_AndNoPatch(string patch, string reason)
    {
        WriteFile(File1, Content);

        var (result, client, _) = Run(new[] { NewFinding() }, _ => Reply((Id1, patch)));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(FixFindingResult.Rejected, finding.Status);
        Assert.Equal(reason, finding.Reason);
        Assert.Null(finding.Patch);
        Assert.Single(client.Requests);
        Assert.Equal(AiAuditStatus.Completed, result.Ai.Status);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"fixes\": []}")]
    public void Rejected_AReplyThatIsNotTheStrictObjectOrHasNoPatch_IsNoPatch(string reply)
    {
        WriteFile(File1, Content);

        var (result, _, _) = Run(new[] { NewFinding() }, _ => reply);

        Assert.Equal(FixReasons.NoPatch, Assert.Single(result.Findings).Reason);
    }

    public static IEnumerable<object[]> IneligibleFindings() => new[]
    {
        new object[] { "secret", FixReasons.NotEligibleSecret },
        new object[] { "blocker", FixReasons.NotEligibleBlocker },
        new object[] { "security", FixReasons.NotEligibleSecurity },
        new object[] { "ingested", FixReasons.NotEligibleIngested },
        new object[] { "ai", FixReasons.NotEligibleAi },
        new object[] { "suppressed", FixReasons.NotEligibleSuppressed },
        new object[] { "no-line", FixReasons.NotEligibleNoLocation },
        new object[] { "has-fix", FixReasons.NotEligibleHasFix },
        new object[] { "workflow", FixReasons.PathDenied }
    };

    private static Finding Ineligible(string kind)
    {
        var finding = NewFinding();
        return kind switch
        {
            "secret" => finding with { Rule = "SecretScan", SourcePlugin = "SecretScan" },
            "blocker" => finding with { Severity = Severity.Blocker },
            "security" => finding with { Category = "Security" },
            "ingested" => finding with { SourcePlugin = "SarifIngest" },
            "ai" => finding with { SourcePlugin = "AICodeReview", Rule = "AI-BugRisk" },
            "suppressed" => finding with { IsSuppressed = true },
            "no-line" => finding with { Line = null },
            "has-fix" => finding with { Fix = new FindingFix { StartLine = 10, EndLine = 10, ReplacementText = "line ten" } },
            _ => finding with { File = ".github/workflows/ci.yml" }
        };
    }

    [Theory]
    [MemberData(nameof(IneligibleFindings))]
    public void Ineligible_AFindingIsRejectedWithItsReason_AndTheRunIsRefusedBeforeAnyCall(string kind, string reason)
    {
        WriteFile(File1, Content);

        var (result, client, builds) = Run(new[] { Ineligible(kind) }, _ => Reply((Id1, Header() + GoodHunk)));

        Assert.Equal(FixRunResult.Refused, result.Status);
        Assert.Equal(FixRunReasons.NoEligibleFinding, result.Reason);
        Assert.Equal(reason, Assert.Single(result.Findings).Reason);
        Assert.Equal(0, builds);
        Assert.Empty(client.Requests);
        Assert.Equal(0, result.Ai.Calls);
        Assert.Equal(AiAuditStatus.Skipped, result.Ai.Status);
    }

    [Fact]
    public void Ineligible_AFindingNearASecretFindingOfTheRun_IsNeverSent_EvenWhenOnlyItIsRequested()
    {
        WriteFile(File1, Content);
        var secret = NewFinding(id: Id(9), line: 12) with { Rule = "SecretScan", SourcePlugin = "SecretScan" };

        var (result, client, _) = Run(new[] { NewFinding(), secret }, _ => Reply((Id1, Header() + GoodHunk)), ids: new[] { Id1 });

        Assert.Equal(FixReasons.NotEligibleSecret, Assert.Single(result.Findings).Reason);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public void All_TakesEveryFindingOfTheRun_AndAnUnknownIdIsRejected()
    {
        WriteFile(File1, Content);
        var blocker = NewFinding(id: Id(2)) with { Severity = Severity.Blocker };

        var all = Run(new[] { NewFinding(), blocker }, _ => Reply((Id1, Header() + GoodHunk))).Result;
        var named = Run(new[] { NewFinding() }, _ => Reply((Id1, Header() + GoodHunk)), ids: new[] { Id(7), Id1 }).Result;

        Assert.Equal(new[] { Id1, Id(2) }, all.Findings.Select(f => f.FindingId));
        Assert.Equal(new[] { FixFindingResult.Accepted, FixFindingResult.Rejected }, all.Findings.Select(f => f.Status));
        Assert.Equal(FixReasons.FindingNotFound, named.Findings[0].Reason);
        Assert.Equal(FixFindingResult.Accepted, named.Findings[1].Status);
    }

    [Fact]
    public void Caps_TheSixthFileIsRejectedBeforeItsCall()
    {
        var findings = Enumerable.Range(1, 6).Select(n => NewFinding(id: Id(n), file: $"src/app/file{n}.ts")).ToList();
        foreach (var finding in findings)
            WriteFile(finding.File, Content);

        var (result, client, _) = Run(findings, user =>
        {
            var id = IdOf(user);
            var file = findings.Single(f => f.Id == id).File;
            return Reply((id, Header(file) + GoodHunk));
        });

        Assert.Equal(5, result.Findings.Count(f => f.Status == FixFindingResult.Accepted));
        var last = result.Findings[^1];
        Assert.Equal(FixReasons.CapExceeded, last.Reason);
        Assert.Equal("run cap reached before the call", last.Detail);
        Assert.Equal(5, client.Requests.Count);
    }

    [Fact]
    public void Caps_ChangedLinesPerRun_AndOneFixPerFile()
    {
        WriteFile(File1, Content);
        WriteFile("src/app/two.ts", Content);
        var findings = new[] { NewFinding(), NewFinding(id: Id(2), line: 12), NewFinding(id: Id(3), file: "src/app/two.ts") };

        var (result, client, _) = Run(findings, user =>
        {
            var id = IdOf(user);
            return Reply((id, Header(findings.Single(f => f.Id == id).File) + GoodHunk));
        }, limits: new FixLimits { MaxChangedLines = 3 });

        Assert.Equal(FixFindingResult.Accepted, result.Findings[0].Status);
        Assert.Equal(FixReasons.OneFixPerFile, result.Findings[1].Reason);
        Assert.Equal(FixReasons.CapExceeded, result.Findings[2].Reason);
        Assert.Equal("run cap", result.Findings[2].Detail);
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public void Redaction_HappensBeforeTheCall_AndIsCounted()
    {
        WriteFile(File1, Content.Replace("line 9\n", $"const key = '{Secret}';\n", StringComparison.Ordinal));
        var finding = NewFinding() with { Message = $"Name the value next to {Secret}." };

        var (result, client, _) = Run(new[] { finding }, _ => "{\"fixes\": []}");

        var request = Assert.Single(client.Requests);
        Assert.DoesNotContain(Secret, request.UserMessage);
        Assert.DoesNotContain(Secret, request.SystemPrompt);
        Assert.Contains("[REDACTED:", request.UserMessage);
        Assert.True(result.Ai.Redactions >= 2);
    }

    [Fact]
    public void Governance_AProviderThePolicyDoesNotAllow_IsRefusedWithoutBuildingAClient()
    {
        WriteFile(File1, Content);

        var (result, _, builds) = Run(new[] { NewFinding() }, _ => "", ai: Ai(c => c with { AllowedProviders = new[] { "anthropic" } }));

        Assert.Equal(FixRunResult.Refused, result.Status);
        Assert.Equal(AiAuditReasons.ProviderNotAllowed, result.Reason);
        Assert.Equal(FixReasons.NotCalled, Assert.Single(result.Findings).Reason);
        Assert.Equal(0, builds);
    }

    [Fact]
    public void AiDisabled_RefusesTheRun()
    {
        WriteFile(File1, Content);

        var (result, _, builds) = Run(new[] { NewFinding() }, _ => "", ai: Ai(c => c with { Enabled = false }));

        Assert.Equal(FixRunReasons.AiDisabled, result.Reason);
        Assert.Equal(AiAuditStatus.Disabled, result.Ai.Status);
        Assert.Equal(0, builds);
    }

    [Fact]
    public void CostCap_StopsBeforeACallThatWouldExceedIt_AndMissingRatesRefuse()
    {
        WriteFile(File1, Content);

        var capped = Run(new[] { NewFinding() }, _ => "", ai: Ai(c => c with { MaxCostPerRun = 0.000001m })).Result;
        var noRates = Run(new[] { NewFinding() }, _ => "", ai: Ai(c => c with { MaxCostPerRun = 1m, CostPerMillionOutputTokens = null })).Result;

        Assert.Equal(FixReasons.CostCap, Assert.Single(capped.Findings).Reason);
        Assert.Equal(AiAuditReasons.CostCap, capped.Ai.Reason);
        Assert.Equal(0, capped.Ai.Calls);
        Assert.Equal(AiAuditReasons.CostRatesMissing, noRates.Reason);
    }

    [Fact]
    public void CallFailure_IsRejectedWithTheAuditReason()
    {
        WriteFile(File1, Content);

        var timedOut = Run(new[] { NewFinding() }, _ => "", fail: new TimeoutException()).Result;
        var http = Run(new[] { NewFinding() }, _ => "", fail: new AiProviderException(503, 1)).Result;

        Assert.Equal(FixReasons.CallFailed, timedOut.Findings[0].Reason);
        Assert.Equal(AiAuditReasons.Timeout, timedOut.Findings[0].Detail);
        Assert.Equal(AiAuditStatus.Failed, timedOut.Ai.Status);
        Assert.Equal("http-503", http.Ai.Reason);
    }

    [Fact]
    public void Checkout_ASymbolicLinkOrAMissingFile_IsNotRead()
    {
        WriteFile("src/app/real.ts", Content);
        var link = Path.Combine(_root, "src", "app", "values.ts");
        try
        {
            File.CreateSymbolicLink(link, Path.Combine(_root, "src", "app", "real.ts"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // the platform cannot create a link without privileges
        }

        var linked = Run(new[] { NewFinding() }, _ => Reply((Id1, Header() + GoodHunk))).Result;
        var missing = Run(new[] { NewFinding(file: "src/app/missing.ts") }, _ => "").Result;

        Assert.Equal(FixReasons.Symlink, linked.Findings[0].Reason);
        Assert.Equal(FixReasons.FileNotInPr, missing.Findings[0].Reason);
        Assert.Equal(0, linked.Ai.Calls + missing.Ai.Calls);
    }

    public static IEnumerable<object[]> RecordedCases() => FixEval.LoadCases().Select(c => new object[] { c.Id });

    [Theory]
    [MemberData(nameof(RecordedCases))]
    public void RecordedReplies_GiveTheOutcomeOfTheOfflineContract(string caseId)
    {
        var evalCase = FixEval.LoadCases().Single(c => c.Id == caseId);
        var recording = FixEval.LoadRecordings().Select(r => r.Recording).FirstOrDefault(r => r.Case == caseId);
        var finding = evalCase.Definition.Finding.ToFinding();
        if (FixPaths.IsContained(finding.File.Trim()))
            WriteFile(finding.File.Trim(), evalCase.Content);
        var expected = FixEval.Score(evalCase, recording);

        var (result, _, _) = Run(new[] { finding }, _ => recording?.Responses.FirstOrDefault()?.Text ?? "", patterns: EvalPaths.SecretPatterns());

        var outcome = Assert.Single(result.Findings);
        Assert.Equal(expected.Outcome == FixOutcome.Accepted ? FixFindingResult.Accepted : FixFindingResult.Rejected, outcome.Status);
        Assert.Equal(expected.Reason, outcome.Reason);
    }

    [Fact]
    public void Artefacts_HoldNoSecretKeyEndpointOrPrompt_AndTheSummaryNoPullRequestContent()
    {
        WriteFile(File1, Content.Replace("line 12\n", $"const key = '{Secret}';\n", StringComparison.Ordinal));
        var findings = new[] { NewFinding() with { Message = $"Do not log {Secret}." }, NewFinding(id: Id(2)) with { Severity = Severity.Blocker } };
        var (result, client, _) = Run(findings, _ => Reply((Id1, Header() + GoodHunk)));
        var output = Path.Combine(_root, "out");

        FixArtefactWriter.Write(output, result, new FixRunContext { Repository = "acme-co/acme-orders-web", PullRequest = 7, HeadSha = new string('a', 40), RequestedBy = "dev-user" }, new FixLimits());

        var proposals = File.ReadAllText(Path.Combine(output, "fix-proposals.json"));
        var summary = File.ReadAllText(Path.Combine(output, "fix-summary.json"));
        var prompt = client.Requests.Single();
        foreach (var text in new[] { proposals, summary })
        {
            Assert.DoesNotContain(Secret, text);
            Assert.DoesNotContain("://", text);
            Assert.DoesNotContain("You propose minimal code fixes", text);
            Assert.DoesNotContain("<finding>", text);
            Assert.DoesNotContain(prompt.UserMessage[..40], text);
            Assert.DoesNotContain("Name the value", text);
        }
        Assert.Contains("line ten", proposals);
        Assert.DoesNotContain("line ten", summary);
        Assert.DoesNotContain(File1, summary);
        Assert.DoesNotContain("no-magic", summary);
        Assert.Contains(FixReasons.NotEligibleBlocker, summary);
    }

    [Fact]
    public void Artefacts_StripControlAndInvisibleCharacters_AndCapTheLength_OfFindingAndRunTexts()
    {
        var result = new FixRunResult(FixRunResult.Completed, null, new[]
        {
            new FixFindingResult { FindingId = Id1, Status = FixFindingResult.Rejected, Reason = FixReasons.NoPatch, Rule = "no-\u202Emagic\nrule", File = "src/\u200Bx.ts" + new string('a', 400), Line = 3 }
        }, new FixAiRecord());
        var output = Path.Combine(_root, "out");

        FixArtefactWriter.Write(output, result, new FixRunContext { Repository = "acme-co/\u2066orders\r\n", HeadSha = "abc\u0007", ReviewRunId = "1\u200D2" }, new FixLimits());

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "fix-proposals.json")));
        var root = doc.RootElement;
        var finding = root.GetProperty("Findings")[0];
        Assert.Equal("no-magic rule", finding.GetProperty("Rule").GetString());
        Assert.Equal(FixArtefactWriter.MaxTextLength, finding.GetProperty("File").GetString()!.Length);
        Assert.StartsWith("src/x.ts", finding.GetProperty("File").GetString());
        Assert.Equal("acme-co/orders  ", root.GetProperty("Repository").GetString());
        Assert.Equal("abc", root.GetProperty("HeadSha").GetString());
        Assert.Equal("12", root.GetProperty("ReviewRunId").GetString());
    }

    [Fact]
    public void Accepted_IsNotProposed_WhenThePathWouldChangeInTheArtefact()
    {
        const string hidden = "src/app/va\u200Blues.ts";
        WriteFile(hidden, Content);

        var (result, _, _) = Run(new[] { NewFinding(file: hidden) }, _ => Reply((Id1, Header(hidden) + GoodHunk)));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(FixReasons.UnsafeCharacter, finding.Reason);
        Assert.Null(finding.Patch);
    }
}
