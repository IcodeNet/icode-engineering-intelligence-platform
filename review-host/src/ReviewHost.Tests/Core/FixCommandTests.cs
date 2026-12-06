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
    private static readonly string HeadSha = new('b', 40);
    private static readonly string Content = string.Join("\n", Enumerable.Range(1, 20).Select(n => $"line {n}")) + "\n";
    private const string Patch = "--- a/src/app/values.ts\n+++ b/src/app/values.ts\n@@ -9,3 +9,3 @@\n line 9\n-line 10\n+line ten\n line 11\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-fix-cmd-{Guid.NewGuid():N}");
    private string Checkout => Path.Combine(_root, "checkout");
    private string Output => Path.Combine(_root, "out");
    private string FindingsPath => Path.Combine(_root, "run", "findings.json");
    private string PolicyPath => Path.Combine(_root, "base-policy", "policy.yml");

    public FixCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(Checkout, "src", "app"));
        File.WriteAllText(Path.Combine(Checkout, "src", "app", "values.ts"), Content);
        Directory.CreateDirectory(Path.GetDirectoryName(PolicyPath)!);
        File.WriteAllText(PolicyPath, "ai:\n  enabled: true\n  provider: openai\n  model: fix-model\n");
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

    private Func<string, string?> Env(string? source = "base") => name => name switch
    {
        "EIP_POLICY_SOURCE" => source,
        "EIP_POLICY_PATH" => PolicyPath,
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

    private string[] Args(params string[] more) =>
        new[] { "--fix", "--findings", FindingsPath, "--checkout", Checkout, "--output", Output }.Concat(more).ToArray();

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
        Assert.True(FixCommandLine.Parse(new[] { "--fix", "--all", "--findings", "f.json" }).All);
    }

    [Theory]
    [InlineData("--findings is required", "--fix", "--all")]
    [InlineData("give either --all or one or more --finding", "--fix", "--findings", "f.json")]
    [InlineData("give either --all or one or more --finding", "--fix", "--findings", "f.json", "--all", "--finding", Id1)]
    [InlineData("is not a v2 fingerprint", "--fix", "--findings", "f.json", "--finding", "ABC")]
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
        var (exit, output, _, client) = Run(null, Args("--all", "--head-sha", HeadSha, "--requested-by", "dev-user"));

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
        var args = headSha == null ? Args("--all") : Args("--all", "--head-sha", headSha);

        var (exit, _, err, client) = Run(Env(source), args);

        Assert.Equal(FixCommand.ExitRefused, exit);
        Assert.Contains("EIP fix refused", err);
        Assert.Equal(0, client.Calls);
        using var proposals = JsonDocument.Parse(File.ReadAllText(Path.Combine(Output, "fix-proposals.json")));
        Assert.Equal(reason, proposals.RootElement.GetProperty("Reason").GetString());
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
        Assert.Equal(FixCommand.ExitOk, Run(null, new[] { "--fix", "--findings", FindingsPath, "--checkout", Checkout, "--output", completed, "--all" }).Exit);
        Assert.Equal(FixCommand.ExitRefused, Run(Env("repo"), new[] { "--fix", "--findings", FindingsPath, "--checkout", Checkout, "--output", refused, "--finding", Id1 }).Exit);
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
