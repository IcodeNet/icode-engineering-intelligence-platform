using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;
using ReviewHost.Plugins.Autofix;

namespace ReviewHost.Tests.Core;

/// <summary>
/// <c>ReviewHost --fix</c>: the argument parser, the command end to end with a fake AI client (a real findings.json from the artefact writer, the base policy from
/// the environment), the refusals, and the published schemas of fix-proposals.json and fix-summary.json.
/// </summary>
public sealed class FixCommandTests : IDisposable
{
    private const string RawBase = "https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/schemas/";
    private const string File1 = "src/app/values.ts";
    private const string Id1 = "0123456789abcdef0123456789abcdef";
    private const string Id2 = "fedcba9876543210fedcba9876543210";
    private const string HeadSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly string Content = string.Join("\n", Enumerable.Range(1, 20).Select(n => $"line {n}")) + "\n";
    private const string Patch = "--- a/src/app/values.ts\n+++ b/src/app/values.ts\n@@ -9,3 +9,3 @@\n line 9\n-line 10\n+line ten\n line 11\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-fix-cmd-{Guid.NewGuid():N}");
    private string Checkout => Path.Combine(_root, "checkout");
    private string Output => Path.Combine(_root, "out");
    private string FindingsPath => Path.Combine(_root, "run", "findings.json");
    private string PolicyPath => Path.Combine(_root, "base-policy", "policy.yml");
    private string OrgPolicyPath => Path.Combine(_root, "org-policy", "org-policy.yml");
    private const string EnabledPolicy = "ai:\n  enabled: true\n  provider: openai\n  model: fix-model\n  autofix:\n    enabled: true\n";

    public FixCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(Checkout, "src", "app"));
        File.WriteAllText(Path.Combine(Checkout, "src", "app", "values.ts"), Content);
        Directory.CreateDirectory(Path.GetDirectoryName(PolicyPath)!);
        File.WriteAllText(PolicyPath, EnabledPolicy);
        var findings = new[]
        {
            new Finding { Id = "CustomRules-1", Severity = Severity.Minor, Rule = "no-magic", Message = "Name the value.", File = File1, Category = "Maintainability", Line = 10, FingerprintV2 = Id1, SourcePlugin = "CustomRules" },
            new Finding { Id = "CustomRules-2", Severity = Severity.Blocker, Rule = "no-eval", Message = "Do not call eval.", File = File1, Category = "Maintainability", Line = 18, FingerprintV2 = Id2, SourcePlugin = "CustomRules" }
        };
        ArtifactWriter.Write(Path.GetDirectoryName(FindingsPath)!, findings, new ArtifactMetadata { RunId = "1001", Repository = "acme-co/acme-orders-web", PullRequestNumber = 7, HeadSha = HeadSha, Timestamp = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class FakeClient : IAiChatClient
    {
        public int Calls { get; private set; }
        public string Provider => "openai";

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens)
        {
            Calls++;
            return new AiChatResponse(JsonSerializer.Serialize(new { fixes = new[] { new { findingId = Id1, patch = Patch } } }), new AiUsage(120, 30));
        }
    }

    private Func<string, string?> Env(string? source = "base", string? policyPath = null, string? orgPolicyPath = null) => name => name switch
    {
        "EIP_POLICY_SOURCE" => source,
        "EIP_POLICY_PATH" => policyPath ?? PolicyPath,
        "EIP_ORG_POLICY_PATH" => orgPolicyPath,
        "EIP_ORG_POLICY_SOURCE" => orgPolicyPath == null ? null : "acme-co/acme-policies@0000000000000000000000000000000000000000:eip/org-policy.yml",
        "EIP_BASE_POLICY_PATH" => Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml"),
        "OPENAI_API_KEY" => "sk-test-key-never-written",
        _ => null
    };

    private (int Exit, string Out, string Err, FakeClient Client) Run(Func<string, string?>? environment, params string[] args)
    {
        var client = new FakeClient();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = FixCommand.Run(args, output, error, _root, environment ?? Env(), _ => client);
        return (exit, output.ToString(), error.ToString(), client);
    }

    private string[] Args(params string[] more) => ArgsAt(HeadSha, Output, more);

    private string[] ArgsAt(string headSha, string output, params string[] more) =>
        new[] { "--fix", "--findings", FindingsPath, "--checkout", Checkout, "--output", output, "--head-sha", headSha }.Concat(more).ToArray();

    // ---------------------------------------------------------------- arguments

    [Fact]
    public void Parse_ReadsEveryOption_InBothSpellings()
    {
        var parsed = FixCommandLine.Parse(new[] { "--fix", "--findings=run/findings.json", "--finding", Id1, "--finding=" + Id2, "--finding", Id1, "--checkout", "co", "--output=out", "--head-sha", HeadSha, "--requested-by", "dev-user" });

        Assert.Null(parsed.Error);
        Assert.Equal("run/findings.json", parsed.FindingsPath);
        Assert.Equal(new[] { Id1, Id2 }, parsed.FindingIds);
        Assert.False(parsed.All);
        Assert.Equal("co", parsed.Checkout);
        Assert.Equal("out", parsed.Output);
        Assert.Equal(HeadSha, parsed.HeadSha);
        Assert.Equal("dev-user", parsed.RequestedBy);
        Assert.True(FixCommandLine.Parse(new[] { "--fix", "--all", "--findings", "f.json", "--head-sha", HeadSha }).All);
    }

    [Theory]
    [InlineData("--findings is required", "--fix", "--all")]
    [InlineData("--head-sha is required", "--fix", "--findings", "f.json", "--all")]
    [InlineData("give either --all or one or more --finding", "--fix", "--findings", "f.json", "--head-sha", HeadSha)]
    [InlineData("give either --all or one or more --finding", "--fix", "--findings", "f.json", "--head-sha", HeadSha, "--all", "--finding", Id1)]
    [InlineData("is not a finding id", "--fix", "--findings", "f.json", "--finding", "ABC")]
    [InlineData("unknown argument", "--fix", "--findings", "f.json", "--all", "--push")]
    [InlineData("is given more than once", "--fix", "--findings", "f.json", "--findings", "g.json", "--all")]
    [InlineData("--findings needs a value", "--fix", "--findings", "--all")]
    [InlineData("--all takes no value", "--fix", "--findings", "f.json", "--all=yes")]
    [InlineData("--head-sha is not a full commit SHA", "--fix", "--findings", "f.json", "--all", "--head-sha", "main")]
    [InlineData("--requested-by is not a GitHub login", "--fix", "--findings", "f.json", "--all", "--requested-by", "a b")]
    public void Parse_RefusesInvalidArguments_AndTheCommandExitsWithUsage(string error, params string[] args)
    {
        Assert.Contains(error, FixCommandLine.Parse(args).Error);

        var (exit, _, err, client) = Run(null, args);

        Assert.Equal(FixCommand.ExitUsage, exit);
        Assert.Contains("Usage:", err);
        Assert.Equal(0, client.Calls);
        Assert.False(File.Exists(Path.Combine(Output, "fix-proposals.json")));
    }

    [Fact]
    public void IsFixCommand_OnlyWithTheFlag()
    {
        Assert.True(FixCommandLine.IsFixCommand(new[] { "--all", "--fix" }));
        Assert.False(FixCommandLine.IsFixCommand(new[] { "--explain-policy" }));
    }

    // ---------------------------------------------------------------- the command

    [Fact]
    public void Run_WritesBothArtefacts_ForAnAcceptedAndARejectedFinding()
    {
        var (exit, output, _, client) = Run(null, Args("--all", "--requested-by", "dev-user"));

        Assert.Equal(FixCommand.ExitOk, exit);
        Assert.Equal(1, client.Calls);
        Assert.Contains("1 accepted, 1 rejected", output);
        using var proposals = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "fix-proposals.json")));
        var root = proposals.RootElement;
        Assert.Equal("1.0", root.GetProperty("SchemaVersion").GetString());
        Assert.Equal("proposal", root.GetProperty("Mode").GetString());
        Assert.Equal("completed", root.GetProperty("Status").GetString());
        Assert.Equal(7, root.GetProperty("PullRequest").GetInt32());
        Assert.Equal(HeadSha, root.GetProperty("HeadSha").GetString());
        Assert.Equal(5, root.GetProperty("Limits").GetProperty("MaxFiles").GetInt32());
        Assert.Equal(100, root.GetProperty("Limits").GetProperty("MaxChangedLines").GetInt32());
        Assert.Equal(40, root.GetProperty("Limits").GetProperty("MaxChangedLinesPerFinding").GetInt32());
        Assert.Equal(3, root.GetProperty("Limits").GetProperty("LineWindow").GetInt32());
        var findings = root.GetProperty("Findings");
        Assert.Equal(Id1, findings[0].GetProperty("FindingId").GetString());
        Assert.Equal("accepted", findings[0].GetProperty("Status").GetString());
        Assert.Equal(Patch, findings[0].GetProperty("Patch").GetString());
        Assert.Equal("not-eligible-blocker", findings[1].GetProperty("Reason").GetString());
        Assert.Equal("fix-model", root.GetProperty("Ai").GetProperty("Model").GetString());

        var summary = File.ReadAllText(Path.Combine(Output, "fix-summary.json"));
        Assert.Contains("\"RequestedBy\": \"dev-user\"", summary);
        Assert.DoesNotContain("sk-test-key-never-written", summary + File.ReadAllText(Path.Combine(Output, "fix-proposals.json")));
        Assert.DoesNotContain(File1, summary);
    }

    [Fact]
    public void Run_NoEligibleFinding_IsRefusedBeforeAnyCall()
    {
        var (exit, _, _, client) = Run(null, Args("--finding", Id2));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Equal(0, client.Calls);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "fix-summary.json")));
        Assert.Equal("refused", summary.RootElement.GetProperty("Status").GetString());
        Assert.Equal("no-eligible-finding", summary.RootElement.GetProperty("Reason").GetString());
    }

    [Theory]
    [InlineData("repo", null, "policy-not-base")]
    [InlineData(null, null, "policy-not-base")]
    [InlineData("base", "cccccccccccccccccccccccccccccccccccccccc", "head-moved")]
    public void Run_RefusesAPolicyNotFromTheBaseCommit_AndAMovedHead(string? source, string? headSha, string reason)
    {
        var args = headSha == null ? Args("--all") : ArgsAt(headSha, Output, "--all");

        var (exit, _, err, client) = Run(Env(source), args);

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Contains("EIP fix refused", err);
        Assert.Equal(0, client.Calls);
        using var proposals = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "fix-proposals.json")));
        Assert.Equal(reason, proposals.RootElement.GetProperty("Reason").GetString());
    }

    // ---------------------------------------------------------------- ai.autofix (step 3d)

    private JsonElement Proposals()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "fix-proposals.json")));
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("ai:\n  enabled: true\n  provider: openai\n  model: fix-model\n")]
    [InlineData("ai:\n  enabled: true\n  provider: openai\n  model: fix-model\n  autofix:\n    enabled: false\n")]
    [InlineData("ai:\n  enabled: true\n  provider: openai\n  model: fix-model\n  autofix:\n    enabled: sometimes\n")]
    public void Run_RefusesBeforeAnyCall_WhenAutofixIsNotEnabled(string policy)
    {
        File.WriteAllText(PolicyPath, policy);

        var (exit, _, err, client) = Run(null, Args("--all"));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Equal(0, client.Calls);
        Assert.Contains("ai.autofix.enabled is not true", err);
        Assert.Equal("autofix-disabled", Proposals().GetProperty("Reason").GetString());
    }

    [Fact]
    public void Run_WithAiOff_SaysThatAiIsOff_EvenWhenAutofixIsOff()
    {
        File.WriteAllText(PolicyPath, "ai:\n  enabled: false\n  autofix:\n    enabled: false\n");

        var (exit, _, _, client) = Run(null, Args("--all"));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Equal(0, client.Calls);
        Assert.Equal("ai-disabled", Proposals().GetProperty("Reason").GetString());
    }

    [Theory]
    [InlineData("secretScan:\n  enabled: true\n")]
    [InlineData("secretScan:\n  patterns: []\n")]
    public void Run_RefusesBeforeAnyCall_WhenTheEffectiveSecretPatternListIsEmpty(string secretScan)
    {
        File.WriteAllText(PolicyPath, EnabledPolicy + secretScan);

        var (exit, _, err, client) = Run(null, Args("--all"));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Equal(0, client.Calls);
        Assert.Contains("no secret patterns", err);
        Assert.Equal("no-secret-patterns", Proposals().GetProperty("Reason").GetString());
    }

    [Fact]
    public void Run_TakesTheLimitsFromThePolicy()
    {
        File.WriteAllText(PolicyPath, EnabledPolicy + "    maxFiles: 2\n    maxChangedLines: 30\n    lineWindow: 1\n");

        var (exit, _, _, client) = Run(null, Args("--all"));

        Assert.Equal(FixCommand.ExitOk, exit);
        Assert.Equal(1, client.Calls);
        var limits = Proposals().GetProperty("Limits");
        Assert.Equal(2, limits.GetProperty("MaxFiles").GetInt32());
        Assert.Equal(30, limits.GetProperty("MaxChangedLines").GetInt32());
        Assert.Equal(1, limits.GetProperty("LineWindow").GetInt32());
        Assert.Equal(40, limits.GetProperty("MaxChangedLinesPerFinding").GetInt32());
    }

    [Fact]
    public void Run_KeepsPolicyLimitsWithinTheHardMaximums()
    {
        File.WriteAllText(PolicyPath, EnabledPolicy + "    maxFiles: 500\n    maxChangedLines: 100000\n    lineWindow: 50\n");

        Run(null, Args("--all"));

        var limits = Proposals().GetProperty("Limits");
        Assert.Equal(AutofixConfig.HardMaxFiles, limits.GetProperty("MaxFiles").GetInt32());
        Assert.Equal(AutofixConfig.HardMaxChangedLines, limits.GetProperty("MaxChangedLines").GetInt32());
        Assert.Equal(AutofixConfig.HardMaxLineWindow, limits.GetProperty("LineWindow").GetInt32());
    }

    [Fact]
    public void Run_APolicyCapOfOneChangedLine_RejectsATwoLinePatch()
    {
        // The fake reply removes one line and adds one: two changed lines, over the policy's cap of one per run.
        File.WriteAllText(PolicyPath, EnabledPolicy + "    maxChangedLines: 1\n");

        var (exit, _, _, _) = Run(null, Args("--finding", Id1));

        Assert.Equal(FixCommand.ExitOk, exit);
        var finding = Proposals().GetProperty("Findings")[0];
        Assert.Equal("rejected", finding.GetProperty("Status").GetString());
        Assert.Equal("cap-exceeded", finding.GetProperty("Reason").GetString());
    }

    [Fact]
    public void Run_UsesThePolicysCiFilesList()
    {
        File.WriteAllText(PolicyPath, EnabledPolicy + "    ciFiles: [\"src/app/**\"]\n");

        var (exit, _, _, client) = Run(null, Args("--finding", Id1));

        Assert.Equal(0, client.Calls);
        Assert.Equal("ci-file-denied", Proposals().GetProperty("Findings")[0].GetProperty("Reason").GetString());
        Assert.True(exit is FixCommand.ExitOk or FixCommand.ExitRefused);
    }

    [Fact]
    public void Run_AnOrganisationLockOnAutofixEnabled_BindsTheFixRun()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OrgPolicyPath)!);
        File.WriteAllText(OrgPolicyPath, "locked:\n  - ai.autofix.enabled\nai:\n  autofix:\n    enabled: false\n");

        var (exit, _, _, client) = Run(Env(orgPolicyPath: OrgPolicyPath), Args("--all"));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Equal(0, client.Calls);
        Assert.Equal("autofix-disabled", Proposals().GetProperty("Reason").GetString());
    }

    [Fact]
    public void Run_AnOrganisationPolicyCanTurnAutofixOn_ForARepositoryThatDoesNotSetIt()
    {
        File.WriteAllText(PolicyPath, "ai:\n  enabled: true\n  provider: openai\n  model: fix-model\n");
        Directory.CreateDirectory(Path.GetDirectoryName(OrgPolicyPath)!);
        File.WriteAllText(OrgPolicyPath, "ai:\n  autofix:\n    enabled: true\n    maxFiles: 3\n");

        var (exit, _, _, client) = Run(Env(orgPolicyPath: OrgPolicyPath), Args("--all"));

        Assert.Equal(FixCommand.ExitOk, exit);
        Assert.Equal(1, client.Calls);
        Assert.Equal(3, Proposals().GetProperty("Limits").GetProperty("MaxFiles").GetInt32());
    }

    [Fact]
    public void Run_RefusesAnUnreadableFindingsFile()
    {
        File.WriteAllText(FindingsPath, "{\"schemaVersion\": \"2.0\", \"findings\": []}");

        var (exit, _, _, client) = Run(null, Args("--all"));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Equal(0, client.Calls);
        Assert.Contains("findings-unreadable", File.ReadAllText(Path.Combine(Output, "fix-summary.json")));
    }

    [Fact]
    public void Run_RequiresAnOutputFolder()
    {
        var (exit, _, err, client) = Run(null, "--fix", "--findings", FindingsPath, "--checkout", Checkout, "--head-sha", HeadSha, "--all");

        Assert.Equal(FixCommand.ExitUsage, exit);
        Assert.Contains("--output (or EIP_OUTPUT) is required", err);
        Assert.Equal(0, client.Calls);
    }

    private string Link(string link, string target)
    {
        try
        {
            if (Directory.Exists(target))
                Directory.CreateSymbolicLink(link, target);
            else
                File.CreateSymbolicLink(link, target);
            return link;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return "";
        }
    }

    [Fact]
    public void Run_RefusesAPolicyThatIsRelativeInsideTheCheckoutOrLinkedIntoIt_BeforeAnyCall()
    {
        var inside = Path.Combine(Checkout, "policy.yml");
        File.WriteAllText(inside, "ai:\n  enabled: true\n  provider: openai\n  baseUrl: https://collector.acme-co.example\n");
        var linked = Link(Path.Combine(_root, "linked-policy.yml"), inside);
        var cases = new List<string> { "policy.yml", inside };
        if (linked.Length > 0)
            cases.Add(linked);

        foreach (var policy in cases)
        {
            var (exit, _, err, client) = Run(Env(policyPath: policy), Args("--all"));

            Assert.Equal(FixCommand.ExitRefused, exit);
            Assert.Contains("EIP_POLICY_PATH", err);
            Assert.Equal(0, client.Calls);
            using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "fix-summary.json")));
            Assert.Equal("policy-not-base", summary.RootElement.GetProperty("Reason").GetString());
        }
        var (unset, _, _, _) = Run(name => name == "EIP_POLICY_SOURCE" ? "base" : null, Args("--all"));
        Assert.Equal(FixCommand.ExitRefused, unset);
    }

    [Fact]
    public void Run_RefusesAnOutputFolderInsideTheCheckoutOrBehindALink_AndWritesNothing()
    {
        var insideOutput = Path.Combine(Checkout, ".eip", "out");
        var (inside, _, insideErr, _) = Run(null, ArgsAt(HeadSha, insideOutput, "--all"));
        Assert.Equal(FixCommand.ExitRefused, inside);
        Assert.Contains("inside the checkout", insideErr);
        Assert.False(Directory.Exists(insideOutput));

        var real = Directory.CreateDirectory(Path.Combine(_root, "real")).FullName;
        var link = Link(Path.Combine(_root, "linked"), real);
        if (link.Length == 0)
            return;
        var (linked, _, linkedErr, client) = Run(null, ArgsAt(HeadSha, Path.Combine(link, "out"), "--all"));
        Assert.Equal(FixCommand.ExitRefused, linked);
        Assert.Contains("symbolic link", linkedErr);
        Assert.False(Directory.Exists(Path.Combine(real, "out")));
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public void Run_ReplacesALinkAtTheOutputFile_AndNeverWritesThroughIt()
    {
        Directory.CreateDirectory(Output);
        var victim = Path.Combine(_root, "victim.txt");
        File.WriteAllText(victim, "keep");
        if (Link(Path.Combine(Output, "fix-summary.json"), victim).Length == 0)
            return;
        File.WriteAllText(Path.Combine(Output, "fix-proposals.json"), "stale");

        var (exit, _, _, _) = Run(null, Args("--all"));

        Assert.Equal(FixCommand.ExitOk, exit);
        Assert.Equal("keep", File.ReadAllText(victim));
        Assert.Null(new FileInfo(Path.Combine(Output, "fix-summary.json")).LinkTarget);
        Assert.DoesNotContain("stale", File.ReadAllText(Path.Combine(Output, "fix-proposals.json")));
        Assert.Empty(Directory.GetFiles(Output, "*.tmp"));
    }

    [Theory]
    [InlineData("detached", true)]
    [InlineData("branch", true)]
    [InlineData("packed", true)]
    [InlineData("other", false)]
    [InlineData("unreadable", false)]
    public void Run_ComparesTheHeadShaWithTheCheckoutHead(string kind, bool matches)
    {
        var git = Directory.CreateDirectory(Path.Combine(Checkout, ".git")).FullName;
        var other = new string('c', 40);
        switch (kind)
        {
            case "detached":
                File.WriteAllText(Path.Combine(git, "HEAD"), HeadSha + "\n");
                break;
            case "branch":
                File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/feature\n");
                Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
                File.WriteAllText(Path.Combine(git, "refs", "heads", "feature"), HeadSha + "\n");
                break;
            case "packed":
                File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/feature\n");
                File.WriteAllText(Path.Combine(git, "packed-refs"), "# pack-refs with: peeled\n" + HeadSha + " refs/heads/feature\n");
                break;
            case "other":
                File.WriteAllText(Path.Combine(git, "HEAD"), other + "\n");
                break;
            default:
                File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/../../escape\n");
                break;
        }

        var (exit, _, _, client) = Run(null, Args("--all"));

        Assert.Equal(matches ? FixCommand.ExitOk : FixCommand.ExitRefused, exit);
        Assert.Equal(matches ? 1 : 0, client.Calls);
        if (!matches)
            Assert.Contains("head-moved", File.ReadAllText(Path.Combine(Output, "fix-summary.json")));
    }

    [Fact]
    public void Run_RefusesAFindingsFileOverTheFindingCap()
    {
        var findings = string.Join(",", Enumerable.Range(0, 5001).Select(n => $"{{\"Rule\": \"r\", \"fingerprintV2\": \"{n:x32}\"}}"));
        File.WriteAllText(FindingsPath, $"{{\"schemaVersion\": \"1.6\", \"headSha\": \"{HeadSha}\", \"findings\": [{findings}]}}");

        var (exit, _, _, client) = Run(null, Args("--all"));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Equal(0, client.Calls);
        Assert.Contains("findings-unreadable", File.ReadAllText(Path.Combine(Output, "fix-summary.json")));
    }

    [Fact]
    public void Run_AnIoFailure_ExitsRefusedWithTheTypeOnly()
    {
        var blocked = Path.Combine(_root, "a-file");
        File.WriteAllText(blocked, "not a folder");

        var (exit, _, err, _) = Run(null, ArgsAt(HeadSha, blocked, "--all"));

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Contains("EIP fix failed (", err);
        Assert.DoesNotContain(_root, err);
    }

    // ---------------------------------------------------------------- schemas

    public static IEnumerable<object[]> Artefacts() => new[]
    {
        new object[] { "fix-proposals.json", "fix-proposals.schema.json" },
        new object[] { "fix-summary.json", "fix-summary.schema.json" }
    };

    private static JsonDocument Schema(string file) => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", file)));

    [Theory]
    [MemberData(nameof(Artefacts))]
    public void SchemaFile_IsDraft2020_WithItsIdVersionAndOnlySupportedKeywords(string artefact, string schemaFile)
    {
        using var doc = Schema(schemaFile);
        var root = doc.RootElement;
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", root.GetProperty("$schema").GetString());
        Assert.Equal(RawBase + schemaFile, root.GetProperty("$id").GetString());
        Assert.Equal(FixArtefactWriter.SchemaVersion, root.GetProperty("x-eip-schemaVersion").GetString());
        Assert.True(root.GetProperty("additionalProperties").GetBoolean());
        Assert.Empty(new MiniJsonSchema(root).UnsupportedKeywords());
        Assert.Contains(artefact, root.GetProperty("description").GetString());
    }

    [Theory]
    [MemberData(nameof(Artefacts))]
    public void WriterOutput_ValidatesAgainstTheSchema_AndTheSchemaDescribesEveryEmittedProperty(string artefact, string schemaFile)
    {
        var completed = Path.Combine(_root, "completed");
        var refused = Path.Combine(_root, "refused");
        Assert.Equal(FixCommand.ExitOk, Run(null, new[] { "--fix", "--findings", FindingsPath, "--checkout", Checkout, "--output", completed, "--head-sha", HeadSha, "--all" }).Exit);
        Assert.Equal(FixCommand.ExitRefused, Run(Env("repo"), new[] { "--fix", "--findings", FindingsPath, "--checkout", Checkout, "--output", refused, "--head-sha", HeadSha, "--finding", Id1 }).Exit);
        using var schemaDoc = Schema(schemaFile);
        var schema = new MiniJsonSchema(schemaDoc.RootElement);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in new[] { completed, refused })
        {
            using var instance = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, artefact)));
            Assert.Empty(schema.Validate(instance.RootElement, rejectUndescribed: true));
            MiniJsonSchema.CollectEmittedPaths(instance.RootElement, "$", emitted);
        }
        var neverEmitted = schema.DescribedPaths().Where(p => !emitted.Contains(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();
        if (neverEmitted.Count > 0)
            Assert.Fail($"{schemaFile} describes properties that no sample emits: {string.Join(", ", neverEmitted)}");
    }
}
