using System.Text.RegularExpressions;
using ReviewHost.Core;
using YamlDotNet.Serialization;

namespace ReviewHost.Tests.Core;

/// <summary>
/// <c>--explain-policy</c> prints no credential. These tests put fake credentials into the process environment and into the policy file, so they run in the collection that
/// never runs in parallel with another test. The variables are restored when each test ends.
/// </summary>
[Collection("AiChainEnvironment")]
public sealed class PolicyExplainSecretsTests : IDisposable
{
    private static readonly Dictionary<string, string> FakeEnvironment = new()
    {
        ["AZURE_AI_KEY"] = "fake-azure-key-4f9c2a7e1b3d",
        ["AZURE_AI_ENDPOINT"] = "https://fake-endpoint-7c1d.example",
        ["OPENAI_API_KEY"] = "sk-fake-openai-0123456789abcdef",
        ["ANTHROPIC_API_KEY"] = "sk-ant-fake-0123456789abcdefghij",
        ["EIP_AI_API_KEY"] = "fake-compat-key-8d2e6f",
        ["EIP_AZURE_DEVOPS_PAT"] = "fake-pat-3b7a91c4d5e6f",
        ["AZURE_STORAGE_CONNECTION_STRING"] = "AccountKey=fakestoragekey0123456789==;EndpointSuffix=core.example"
    };

    private const string Policy = """
        ai:
          enabled: true
          provider: azure-openai
          model: gpt-4o
          baseUrl: "https://user:hunter2pw@gateway.acme-co.example/v1?token=abc123tok&api-version=1"
          apiKey: sk-live-ABCDEFGHIJKLMNOP1234
          systemPrompt: "Review with key AKIAABCDEFGHIJKLMNOP and Bearer abcdefgh12345678"
        businessContext:
          enabled: true
          azureDevOpsOrg: acme-co
        persistence:
          enabled: true
        """;

    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"eip-secrets-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _saved = FakeEnvironment.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    public PolicyExplainSecretsTests()
    {
        Directory.CreateDirectory(Path.Combine(_parent, "checkout", ".github", "eip"));
        File.WriteAllText(Path.Combine(_parent, "checkout", ".github", "eip", "policy.yml"), Policy);
        foreach (var (name, value) in FakeEnvironment)
            Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
            Environment.SetEnvironmentVariable(name, value);
        try { Directory.Delete(_parent, true); } catch { }
    }

    [Fact]
    public void Explain_PrintsNoEnvironmentValueAndNoCredentialOfThePolicy()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        var env = new Dictionary<string, string?> { ["EIP_BASE_POLICY_PATH"] = basePolicy, ["EIP_POLICY_SOURCE"] = "base" };
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = PolicyCommands.Run(["--explain-policy"], output, error, Path.Combine(_parent, "checkout"), name => env.TryGetValue(name, out var value) ? value : null);

        var printed = output + "\n" + error;
        Assert.Equal(0, exit);
        foreach (var value in FakeEnvironment.Values)
            Assert.DoesNotContain(value, printed);
        foreach (var secret in new[] { "hunter2pw", "sk-live-ABCDEFGHIJKLMNOP1234", "AKIAABCDEFGHIJKLMNOP", "abcdefgh12345678", "abc123tok", "fakestoragekey", "4f9c2a7e1b3d" })
            Assert.DoesNotContain(secret, printed);

        // What stays: the key and the host of the endpoint, with the credential part hidden.
        Assert.Contains("apiKey: \"***\"", printed);
        Assert.Contains("https://***@gateway.acme-co.example/v1?token=***&api-version=1", printed);
        Assert.Contains("endpoint: https://gateway.acme-co.example", printed);
        Assert.Contains("ai.apiKey: unknown key; ignored", printed);
        Assert.Contains("Credentials are read from environment variables when the AI review runs; their values are never printed here.", printed);
    }

    [Fact]
    public void Masker_HidesCredentialShapesAndKeepsOrdinaryValues()
    {
        Assert.Equal("***", PolicySecretMasker.Clean("apiKey", "anything"));
        Assert.Equal("***", PolicySecretMasker.Clean("clientSecret", "x"));
        Assert.Equal("***", PolicySecretMasker.Clean("azureDevOpsPat", "x"));
        Assert.Equal("4096", PolicySecretMasker.Clean("maxTokens", "4096"));
        Assert.Equal("true", PolicySecretMasker.Clean("secretScan", "true"));
        Assert.Equal("gpt-4o", PolicySecretMasker.Clean("model", "gpt-4o"));
        Assert.Equal("AKIA[0-9A-Z]{16}", PolicySecretMasker.Clean("regex", "AKIA[0-9A-Z]{16}"));
        Assert.Equal("ghp_[A-Za-z0-9]{36,}", PolicySecretMasker.Clean("regex", "ghp_[A-Za-z0-9]{36,}"));
        Assert.Equal("-----BEGIN (RSA|EC|OPENSSH|PRIVATE) KEY-----", PolicySecretMasker.Clean("regex", "-----BEGIN (RSA|EC|OPENSSH|PRIVATE) KEY-----"));
        Assert.Equal("src/ReviewHost.Core/Policy/Some/Long/Path/Of/A/Source/File.cs", PolicySecretMasker.Clean("file", "src/ReviewHost.Core/Policy/Some/Long/Path/Of/A/Source/File.cs"));
        Assert.Equal("***", PolicySecretMasker.Clean("note", "ghp_" + new string('a', 36)));
        Assert.Equal("***", PolicySecretMasker.Clean("note", "xoxb-1234567890-abcdef"));
        Assert.Equal("***", PolicySecretMasker.Clean("note", "sk-ant-api03-abcdefghijklmnop"));
        Assert.Equal("***", PolicySecretMasker.Clean("note", "-----BEGIN RSA PRIVATE KEY-----"));
        Assert.Equal("***", PolicySecretMasker.Clean("note", "a1b2c3d4e5f6a7b8c9d0a1b2c3d4e5f6"));
        Assert.Equal("Server=db;***;Pooling=true", PolicySecretMasker.Clean("note", "Server=db;Password=hunter2;Pooling=true"));
        Assert.Equal("a b", PolicySecretMasker.Clean("note", "a\nb"));
        Assert.Equal(PolicySecretMasker.MaxLength + 3, PolicySecretMasker.Clean("note", new string('a', 300)).Length);
    }

    [Fact]
    public void RenderedPolicy_IsTheSamePolicyOnceTheLayerCommentsAreRemoved()
    {
        var basePolicy = Path.Combine(AppContext.BaseDirectory, "policy", "policy.yml");
        string? refusal = null;
        var effective = OrgPolicyLayer.ReadLayer(basePolicy, "base", ref refusal);
        var layers = new PolicyLayers(effective, null, new Dictionary<string, object>(), Array.Empty<string>());

        var rendered = PolicyYamlText.Render(effective, layers);
        var plain = Regex.Replace(rendered, @"  # (base|org|repo)( \(locked\))?$", "", RegexOptions.Multiline);
        var path = Path.Combine(_parent, "rendered.yml");
        File.WriteAllText(path, plain);

        Assert.Null(refusal);
        Assert.Contains("# base", rendered);
        Assert.Empty(PolicyValidator.Validate(path));
        var root = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(plain);
        var patterns = (List<object>)((Dictionary<object, object>)root["secretScan"])["patterns"];
        var basePatterns = PolicyLoader.LoadSecretScan(basePolicy).Patterns;
        Assert.Equal(basePatterns.Count, patterns.Count);
        Assert.Equal("(AKIA|ASIA)[0-9A-Z]{16}", ((Dictionary<object, object>)patterns[0])["regex"]);
        // The dotenvx pattern holds a double quote, a single quote and \t, so it shows that YAML escapes survive the rendering.
        Assert.Equal(basePatterns.Single(p => p.Id == "dotenvx-private-key").Regex,
            PolicyLoader.LoadSecretScan(path).Patterns.Single(p => p.Id == "dotenvx-private-key").Regex);
        Assert.Equal(PolicyLoader.LoadPaths(basePolicy).Exclude, PolicyLoader.LoadPaths(path).Exclude);
        var baseAi = PolicyLoader.LoadAIConfig(basePolicy);
        var renderedAi = PolicyLoader.LoadAIConfig(path);
        Assert.Equal(baseAi.Provider, renderedAi.Provider);
        Assert.Equal(baseAi.Model, renderedAi.Model);
        Assert.Equal(baseAi.TimeoutSeconds, renderedAi.TimeoutSeconds);
        Assert.Equal(baseAi.MaxTokens, renderedAi.MaxTokens);
        Assert.Equal(PolicyLoader.LoadGate(basePolicy), PolicyLoader.LoadGate(path));
    }
}
