using System.ClientModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// The <c>openai</c> and <c>openai-compatible</c> providers: factory, endpoint allow-list, response formats, retries and the repair call.
/// An in-process <see cref="HttpMessageHandler"/> stands in for the server, so the real OpenAI SDK and the real adapter run and no test
/// leaves the process; the one redirect test that needs a real handler listens on the loopback interface only. No test sets an environment variable.
/// </summary>
public class AiOpenAiCompatibleTests
{
    private const string BaseUrl = "https://gateway.acme-co.example/v1";
    private const string Host = "gateway.acme-co.example";

    private const string ValidReply = """{"findings":[{"rule":"AI-Security","severity":"Major","message":"m1","file":"src/a.cs","line":11,"suggestion":"s","category":"Security","confidence":0.9}]}""";

    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    // src/a.cs: new-file lines 10 to 13 (line 11 added). src/b.cs: lines 1 to 2 (line 2 added).
    private static readonly string TwoFileDiff = Diff(
        "diff --git a/src/a.cs b/src/a.cs",
        "--- a/src/a.cs",
        "+++ b/src/a.cs",
        "@@ -10,3 +10,4 @@ class A",
        " keep10",
        "+new11",
        " keep12",
        " keep13",
        "diff --git a/src/b.cs b/src/b.cs",
        "--- a/src/b.cs",
        "+++ b/src/b.cs",
        "@@ -1,1 +1,2 @@",
        " keep1",
        "+new2");

    // ----- The fake server -----

    private sealed record RecordedRequest(string Method, Uri Uri, string? Authorization, string Body)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _script = new();
        private readonly object _gate = new();

        public List<RecordedRequest> Requests { get; } = [];

        /// <summary>The answer once the script is used up; without one an extra request fails the test.</summary>
        public Func<HttpResponseMessage>? Otherwise { get; set; }

        public FakeServer Then(Func<HttpResponseMessage> response)
        {
            lock (_gate)
                _script.Enqueue(response);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var authorization = request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : null;
            Func<HttpResponseMessage>? next;
            lock (_gate)
            {
                Requests.Add(new RecordedRequest(request.Method.Method, request.RequestUri!, authorization, body));
                next = _script.Count > 0 ? _script.Dequeue() : Otherwise;
            }

            if (next == null)
                throw new InvalidOperationException("The fake server has no answer left for this request.");
            return next();
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string json, bool retryNow = false)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (retryNow)
            response.Headers.TryAddWithoutValidation("Retry-After", "0");
        return response;
    }

    private static string Completion(string content, string finishReason = "stop") => JsonSerializer.Serialize(new
    {
        id = "chatcmpl-test",
        @object = "chat.completion",
        created = 1700000000,
        model = "gpt-test",
        choices = new[]
        {
            new { index = 0, message = new { role = "assistant", content }, finish_reason = finishReason }
        },
        usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
    });

    private static Func<HttpResponseMessage> Ok(string content, string finishReason = "stop") =>
        () => Answer(HttpStatusCode.OK, Completion(content, finishReason));

    private static Func<HttpResponseMessage> Error(HttpStatusCode status, string message = "the request was refused") =>
        () => Answer(status, JsonSerializer.Serialize(new { error = new { message, type = "invalid_request_error" } }), retryNow: true);

    private static AiProviderConfig Config(
        string provider = "openai-compatible",
        string? baseUrl = BaseUrl,
        string? allowedHost = Host,
        bool allowPrivateNetwork = false,
        string? apiKey = "test-key") =>
        new(provider, "gpt-test", TimeSpan.FromSeconds(30), baseUrl, allowPrivateNetwork, null, apiKey,
            string.IsNullOrEmpty(allowedHost) ? Array.Empty<string>() : new[] { allowedHost });

    private static IAiChatClient Client(FakeServer server, AiProviderConfig? config = null) => AiClientFactory.Create(config ?? Config(), server);

    private static AiChatRequest Request(AiResponseFormat format = AiResponseFormat.JsonObject) =>
        new("gpt-test", "system text", "user text", 321, TimeSpan.FromSeconds(30), format);

    private static ReviewContext Context() => new() { RepoRoot = ".", UnifiedDiff = TwoFileDiff };

    private static AIConfig PolicyConfig(string responseFormat = "json-object") => new()
    {
        Enabled = true,
        Provider = "openai-compatible",
        BaseUrl = BaseUrl,
        AllowedHosts = new[] { Host },
        TimeoutSeconds = 30,
        ResponseFormat = responseFormat
    };

    private static IReadOnlyList<Finding> Review(ReviewContext context, IAiChatClient client, AIConfig? config = null) =>
        new AICodeReviewPlugin().Review(context, config ?? PolicyConfig(), "gpt-test", [], client);

    // ----- Factory: one test per provider value -----

    [Theory]
    [InlineData("openai-compatible")]
    [InlineData("OpenAI-Compatible")]
    [InlineData("  openai-compatible  ")]
    public void Create_OpenAiCompatible_ReturnsAClientLabelledOpenAiCompatible(string provider)
    {
        var client = AiClientFactory.Create(Config(provider));

        Assert.Equal("openai-compatible", client.Provider);
        Assert.IsType<MeaiAiChatClient>(client);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("OpenAI")]
    public void Create_OpenAi_ReturnsAClientLabelledOpenAi_WithoutABaseUrl(string provider)
    {
        var client = AiClientFactory.Create(Config(provider, baseUrl: null, allowedHost: null));

        Assert.Equal("openai", client.Provider);
        Assert.IsType<MeaiAiChatClient>(client);
    }

    [Fact]
    public void SupportedProviders_ListsTheOpenAiProviders_AndNotOthers()
    {
        Assert.Contains("openai", AiClientFactory.SupportedProviders);
        Assert.Contains("openai-compatible", AiClientFactory.SupportedProviders);
        Assert.True(AiClientFactory.IsSupportedProvider("OPENAI"));
        Assert.True(AiClientFactory.IsSupportedProvider(" openai-compatible "));
        Assert.False(AiClientFactory.IsSupportedProvider("mistral"));
    }

    [Fact]
    public void Create_OpenAi_WithoutAKey_Throws_AndNamesTheVariableOnly()
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config("openai", baseUrl: null, allowedHost: null, apiKey: "")));

        Assert.Contains("OPENAI_API_KEY", ex.Message);
    }

    [Fact]
    public void Create_OpenAiCompatible_WithoutAKey_IsAllowed_AndSendsThePlaceholderBearer()
    {
        var server = new FakeServer().Then(Ok(ValidReply));

        Client(server, Config(apiKey: "")).Complete(Request());

        Assert.Equal("Bearer " + AiClientFactory.NoKeyPlaceholder, Assert.Single(server.Requests).Authorization);
    }

    [Fact]
    public void Create_OpenAiCompatible_WithoutABaseUrl_Throws()
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: null)));

        Assert.Contains("ai.baseUrl is required", ex.Message);
    }

    // ----- Endpoint allow-list and address checks -----

    [Theory]
    [InlineData("https://gateway.acme-co.example/v1", "https://gateway.acme-co.example/v1/")]
    [InlineData("https://gateway.acme-co.example/v1/", "https://gateway.acme-co.example/v1/")]
    [InlineData("https://gateway.acme-co.example", "https://gateway.acme-co.example/")]
    [InlineData("https://Gateway.ACME-co.example:8443/openai/v1?x=1#frag", "https://gateway.acme-co.example:8443/openai/v1/")]
    public void ResolveOpenAiBaseUrl_KeepsThePath_AddsATrailingSlash_AndDropsQueryAndFragment(string baseUrl, string expected)
    {
        var uri = AiClientFactory.ResolveOpenAiBaseUrl("openai-compatible", baseUrl, false, new[] { Host });

        Assert.Equal(expected, uri.AbsoluteUri);
    }

    [Fact]
    public void ResolveOpenAiBaseUrl_OpenAiWithoutABaseUrl_IsTheDefaultHost_UnlessTheListLeavesItOut()
    {
        Assert.Equal("https://api.openai.com/v1/", AiClientFactory.ResolveOpenAiBaseUrl("openai", null, false, null).AbsoluteUri);
        Assert.Equal("https://api.openai.com/v1/", AiClientFactory.ResolveOpenAiBaseUrl("openai", " ", false, new[] { "API.OPENAI.COM" }).AbsoluteUri);
        Assert.Throws<AiConfigurationException>(() => AiClientFactory.ResolveOpenAiBaseUrl("openai", null, false, new[] { Host }));
    }

    [Fact]
    public void ResolveOpenAiBaseUrl_OpenAiWithABaseUrl_NeedsItsHostInTheList()
    {
        Assert.Equal("https://gateway.acme-co.example/v1/", AiClientFactory.ResolveOpenAiBaseUrl("openai-compatible", BaseUrl, false, new[] { Host }).AbsoluteUri);
        Assert.Throws<AiConfigurationException>(() => AiClientFactory.ResolveOpenAiBaseUrl("openai-compatible", BaseUrl, false, null));
        Assert.Throws<AiConfigurationException>(() => AiClientFactory.ResolveOpenAiBaseUrl("openai-compatible", BaseUrl, false, new[] { "other.acme-co.example" }));
        // The openai provider is pinned to its own host: a base URL is refused even when the host is listed.
        Assert.Throws<AiConfigurationException>(() => AiClientFactory.ResolveOpenAiBaseUrl("openai", BaseUrl, false, new[] { Host }));
    }

    [Theory]
    [InlineData("http://gateway.acme-co.example/v1", Host, false, AiEndpointGuard.NotHttps)]
    [InlineData("https://user:secret@gateway.acme-co.example/v1", Host, false, AiEndpointGuard.HasUserInfo)]
    [InlineData("https://127.0.0.1/v1", "127.0.0.1", false, AiEndpointGuard.PrivateAddress)]
    [InlineData("https://localhost/v1", "localhost", false, AiEndpointGuard.PrivateAddress)]
    [InlineData("https://10.0.0.5/v1", "10.0.0.5", false, AiEndpointGuard.PrivateAddress)]
    [InlineData("https://[::1]/v1", "::1", false, AiEndpointGuard.PrivateAddress)]
    [InlineData("https://169.254.169.254/latest/meta-data", "169.254.169.254", false, AiEndpointGuard.LinkLocal)]
    [InlineData("https://169.254.169.254/latest/meta-data", "169.254.169.254", true, AiEndpointGuard.LinkLocal)]
    [InlineData("https://gateway.acme-co.example/v1", "other.acme-co.example", false, AiEndpointGuard.NotInAllowList)]
    [InlineData("https://gateway.acme-co.example/v1", "https://gateway.acme-co.example", false, AiEndpointGuard.NotInAllowList)]
    [InlineData("https://gateway.acme-co.example/v1", "*.acme-co.example", false, AiEndpointGuard.NotInAllowList)]
    [InlineData("https://gateway.acme-co.example/v1", "", false, AiEndpointGuard.NoAllowList)]
    public void Create_AnEndpointTheGuardOrTheListRefuses_Throws_WithoutEchoingTheUrl(string baseUrl, string allowedHost, bool allowPrivateNetwork, string reason)
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: baseUrl, allowedHost: allowedHost, allowPrivateNetwork: allowPrivateNetwork)));

        Assert.Contains(reason, ex.Message);
        Assert.DoesNotContain("acme-co", ex.Message);
        Assert.DoesNotContain("secret", ex.Message);
    }

    [Fact]
    public void Create_APrivateEndpoint_IsAcceptedOnlyWithThePrivateNetworkFlag_AndTheList()
    {
        var client = AiClientFactory.Create(Config(baseUrl: "https://10.0.0.5:8443/v1", allowedHost: "10.0.0.5", allowPrivateNetwork: true));

        Assert.Equal("openai-compatible", client.Provider);
    }

    [Fact]
    public void Create_AzureOpenAi_WithAList_ChecksTheBaseUrlAgainstIt_AndWithoutOneDoesNot()
    {
        var azure = new AiProviderConfig("azure-openai", "gpt-test", TimeSpan.FromSeconds(30), "https://gateway.acme-co.example/azure", false, null, "test-key");

        Assert.Equal("azure-openai", AiClientFactory.Create(azure).Provider);
        Assert.Equal("azure-openai", AiClientFactory.Create(azure with { AllowedHosts = new[] { Host } }).Provider);
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(azure with { AllowedHosts = new[] { "other.acme-co.example" } }));
        Assert.Contains(AiEndpointGuard.NotInAllowList, ex.Message);
    }

    [Fact]
    public void IsAllowedHost_IsExact_IgnoresCaseAndATrailingDot()
    {
        var hosts = new[] { "Gateway.Acme-Co.Example.", "  models.acme-co.example " };

        Assert.True(AiEndpointGuard.IsAllowedHost("gateway.acme-co.example", hosts));
        Assert.True(AiEndpointGuard.IsAllowedHost("MODELS.acme-co.example.", hosts));
        Assert.False(AiEndpointGuard.IsAllowedHost("evil-gateway.acme-co.example", hosts));
        Assert.False(AiEndpointGuard.IsAllowedHost("gateway.acme-co.example.evil.example", hosts));
        Assert.False(AiEndpointGuard.IsAllowedHost("gateway.acme-co.example", new[] { "", "  " }));
    }

    // ----- Configuration notes (an Info EIP-Config finding and no AI call) -----

    private static Func<string, string?> Env(string? openAiKey = null) =>
        name => name == "OPENAI_API_KEY" ? openAiKey : null;

    [Fact]
    public void GetConfigWarnings_OpenAiCompatible_WithoutABaseUrl_IsOneInfoNote()
    {
        var warnings = AiClientFactory.GetConfigWarnings(new AIConfig { Enabled = true, Provider = "openai-compatible" }, Env());

        var warning = Assert.Single(warnings);
        Assert.StartsWith("ai.baseUrl:", warning);
        Assert.Contains("AI review skipped", warning);
        var finding = Assert.Single(ConfigFindings.FromWarnings(warnings));
        Assert.Equal(GateLogic.ConfigurationRule, finding.Rule);
        Assert.Equal(Severity.Info, finding.Severity);
        Assert.False(GateLogic.IsGating(finding));
    }

    [Fact]
    public void GetConfigWarnings_OpenAiCompatible_AHostOutsideTheList_IsANote_ThatDoesNotEchoTheUrl()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai-compatible", BaseUrl = "https://private-gateway.acme-co.example/secret-path", AllowedHosts = new[] { Host } };

        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env()));

        Assert.Contains(AiEndpointGuard.NotInAllowList, warning);
        Assert.Contains("AI review skipped", warning);
        Assert.DoesNotContain("private-gateway", warning);
        Assert.DoesNotContain("secret-path", warning);
    }

    [Fact]
    public void GetConfigWarnings_OpenAiCompatible_WithoutAList_IsANote()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai-compatible", BaseUrl = BaseUrl };

        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env()));

        Assert.Contains(AiEndpointGuard.NoAllowList, warning);
    }

    [Fact]
    public void GetConfigWarnings_OpenAiCompatible_AValidEndpoint_HasNoNote_AndNeedsNoKey()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai-compatible", BaseUrl = BaseUrl, AllowedHosts = new[] { Host } };

        Assert.Empty(AiClientFactory.GetConfigWarnings(config, Env()));
    }

    [Fact]
    public void GetConfigWarnings_OpenAi_NeedsTheKeyVariable_AndOnlyThat()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai" };

        var missing = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env()));
        Assert.Contains("OPENAI_API_KEY not set", missing);
        Assert.DoesNotContain("AZURE", missing);
        Assert.Empty(AiClientFactory.GetConfigWarnings(config, Env("test-key")));
        Assert.Single(AiClientFactory.GetConfigWarnings(config, Env(" ")));
    }

    [Fact]
    public void GetConfigWarnings_OpenAi_AListThatLeavesOutTheDefaultHost_IsANote()
    {
        var config = new AIConfig { Enabled = true, Provider = "openai", AllowedHosts = new[] { Host } };

        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(config, Env("test-key")));

        Assert.StartsWith("ai.allowedHosts:", warning);
        Assert.Empty(AiClientFactory.GetConfigWarnings(config with { AllowedHosts = new[] { "api.openai.com" } }, Env("test-key")));
    }

    [Fact]
    public void GetConfigWarnings_AzureOpenAi_ABaseUrlOutsideANonEmptyList_IsANote()
    {
        var config = new AIConfig { Enabled = true, BaseUrl = BaseUrl, AllowedHosts = new[] { "other.acme-co.example" } };

        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(config, name => name == "AZURE_AI_KEY" ? "test-key" : null));

        Assert.Contains(AiEndpointGuard.NotInAllowList, warning);
    }

    [Fact]
    public void GetConfigWarnings_AnotherProvider_StillNamesTheThreeSupportedOnes()
    {
        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(new AIConfig { Enabled = true, Provider = "mistral" }, Env()));

        Assert.Contains("azure-openai, openai, openai-compatible", warning);
        Assert.DoesNotContain("mistral", warning);
    }

    // ----- Requests that leave the client -----

    [Fact]
    public void Complete_JsonObject_PostsToTheBaseUrl_WithTheBearerKey_AndTheJsonObjectFormat()
    {
        var server = new FakeServer().Then(Ok(ValidReply));

        var response = Client(server).Complete(Request());

        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("https://gateway.acme-co.example/v1/chat/completions", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer test-key", request.Authorization);
        var body = request.Json;
        Assert.Equal("gpt-test", body.GetProperty("model").GetString());
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(321, body.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal(2, body.GetProperty("messages").GetArrayLength());
        Assert.Contains("system text", request.Body);
        Assert.Contains("user text", request.Body);
        Assert.Equal(ValidReply, response.Text);
        Assert.Equal("stop", response.FinishReason);
        Assert.False(response.HitOutputLimit);
        Assert.Equal(AiResponseFormat.JsonObject, response.ResponseFormat);
        Assert.Equal(1, response.Attempts);
        Assert.False(response.ResponseFormatFallback);
        Assert.Equal(10, response.Usage.InputTokens);
        Assert.Equal(5, response.Usage.OutputTokens);
    }

    [Fact]
    public void Complete_OpenAiWithoutABaseUrl_PostsToTheOpenAiHost_WithTheKey()
    {
        var server = new FakeServer().Then(Ok(ValidReply));

        Client(server, Config("openai", baseUrl: null, allowedHost: null, apiKey: "sk-test")).Complete(Request());

        var request = Assert.Single(server.Requests);
        Assert.Equal("https://api.openai.com/v1/chat/completions", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer sk-test", request.Authorization);
    }

    [Fact]
    public void Complete_JsonSchema_SendsTheFindingsSchema()
    {
        var server = new FakeServer().Then(Ok(ValidReply));

        var response = Client(server).Complete(Request(AiResponseFormat.JsonSchema));

        var format = Assert.Single(server.Requests).Json.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var schema = format.GetProperty("json_schema");
        Assert.Equal("eip_findings", schema.GetProperty("name").GetString());
        Assert.False(schema.GetProperty("schema").GetProperty("additionalProperties").GetBoolean());
        Assert.True(schema.GetProperty("schema").GetProperty("properties").TryGetProperty("findings", out _));
        Assert.Equal(AiResponseFormat.JsonSchema, response.ResponseFormat);
        Assert.False(response.ResponseFormatFallback);
    }

    [Fact]
    public void Complete_None_SendsNoResponseFormat()
    {
        var server = new FakeServer().Then(Ok(ValidReply));

        var response = Client(server).Complete(Request(AiResponseFormat.None));

        Assert.False(Assert.Single(server.Requests).Json.TryGetProperty("response_format", out _));
        Assert.Equal(AiResponseFormat.None, response.ResponseFormat);
    }

    [Fact]
    public void FindingsSchema_IsClosed_AndHasNoNumericOrLengthLimits()
    {
        Assert.False(AiFindingsSchema.Element.GetProperty("additionalProperties").GetBoolean());
        var item = AiFindingsSchema.Element.GetProperty("properties").GetProperty("findings").GetProperty("items");
        Assert.False(item.GetProperty("additionalProperties").GetBoolean());
        var required = item.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray();
        var properties = item.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(properties.OrderBy(n => n).ToArray(), required.OrderBy(n => n).ToArray());
        foreach (var keyword in new[] { "minimum", "maximum", "minLength", "maxLength" })
            Assert.DoesNotContain($"\"{keyword}\"", AiFindingsSchema.Json);
    }

    // ----- 400 on the schema: one fallback -----

    [Fact]
    public void Complete_JsonSchemaAnsweredWith400_IsRepeatedOnceAsJsonObject_AndSaysSo()
    {
        var server = new FakeServer()
            .Then(Error(HttpStatusCode.BadRequest, "response_format of type json_schema is not supported"))
            .Then(Ok(ValidReply));

        var response = Client(server).Complete(Request(AiResponseFormat.JsonSchema));

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("json_schema", server.Requests[0].Json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("json_object", server.Requests[1].Json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(ValidReply, response.Text);
        Assert.Equal(AiResponseFormat.JsonObject, response.ResponseFormat);
        Assert.True(response.ResponseFormatFallback);
        Assert.Equal(2, response.Attempts);
    }

    [Fact]
    public void Complete_JsonSchemaAnsweredWith400Twice_FailsWithTheStatus_AfterTwoRequestsOnly()
    {
        var server = new FakeServer { Otherwise = Error(HttpStatusCode.BadRequest, "unsupported response_format") };

        var ex = Assert.Throws<AiProviderException>(() => Client(server).Complete(Request(AiResponseFormat.JsonSchema)));

        Assert.Equal(400, ex.Status);
        Assert.Equal(2, ex.Attempts);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public void Complete_JsonSchemaAnsweredWithAnotherKindOf400_IsNotRepeated()
    {
        var server = new FakeServer { Otherwise = Error(HttpStatusCode.BadRequest, "the context length of the model is exceeded") };

        var ex = Assert.Throws<AiProviderException>(() => Client(server).Complete(Request(AiResponseFormat.JsonSchema)));

        Assert.Equal(400, ex.Status);
        Assert.Equal(1, ex.Attempts);
        Assert.Single(server.Requests);
    }

    [Fact]
    public void Complete_JsonObjectAnsweredWith400_IsNotRepeated()
    {
        var server = new FakeServer { Otherwise = Error(HttpStatusCode.BadRequest) };

        var ex = Assert.Throws<AiProviderException>(() => Client(server).Complete(Request()));

        Assert.Equal(400, ex.Status);
        Assert.Equal(1, ex.Attempts);
        Assert.Single(server.Requests);
    }

    // ----- 429 and 5xx: the SDK retry policy, then a failed audit with a reason -----

    [Fact]
    public void Complete_429_IsRetriedTwiceByTheSdk_ThenFailsWithTheStatus_AndTheMessageHoldsNoUrl()
    {
        var server = new FakeServer { Otherwise = Error(HttpStatusCode.TooManyRequests, "rate limit for https://gateway.acme-co.example reached") };

        var ex = Assert.Throws<AiProviderException>(() => Client(server).Complete(Request()));

        Assert.Equal(429, ex.Status);
        Assert.Equal(1 + AiClientFactory.MaxSdkRetries, server.Requests.Count);
        Assert.DoesNotContain("acme-co", ex.Message);
        Assert.Contains("429", ex.Message);
    }

    [Fact]
    public void Complete_ATransient503_IsRetried_AndTheNextAnswerIsUsed()
    {
        var server = new FakeServer().Then(Error(HttpStatusCode.ServiceUnavailable)).Then(Ok(ValidReply));

        var response = Client(server).Complete(Request());

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(ValidReply, response.Text);
    }

    [Fact]
    public void Review_429_IsAuditedAsFailed_WithAReasonAndNoFindings()
    {
        var server = new FakeServer { Otherwise = Error(HttpStatusCode.TooManyRequests) };
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Empty(findings);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, call.Status);
        Assert.Equal("http-429", call.Reason);
        Assert.Equal("openai-compatible", call.Provider);
        Assert.Null(call.Usage);
    }

    [Fact]
    public void Review_AServerError_IsAuditedAsFailed_WithTheStatusAsTheReason()
    {
        var server = new FakeServer { Otherwise = Error(HttpStatusCode.InternalServerError) };
        var context = Context();

        Review(context, Client(server));

        Assert.Equal("http-500", context.AiAudit.Call!.Reason);
        Assert.Equal(AiAuditStatus.Failed, context.AiAudit.Call.Status);
    }

    [Fact]
    public void Review_ATimeout_IsAuditedAsFailed_WithTheTimeoutReason()
    {
        var context = Context();
        var stub = new ThrowingClient(new TimeoutException("too slow"));

        var findings = Review(context, stub);

        Assert.Empty(findings);
        Assert.Equal("timeout", context.AiAudit.Call!.Reason);
        Assert.Equal(AiAuditStatus.Failed, context.AiAudit.Call.Status);
    }

    [Fact]
    public void Review_AnotherError_IsAuditedAsFailed_WithAGenericReason_ThatHoldsNoMessage()
    {
        var context = Context();

        Review(context, new ThrowingClient(new InvalidOperationException("request to https://private-endpoint.example failed")));

        var call = context.AiAudit.Call!;
        Assert.Equal("provider-error", call.Reason);
        Assert.DoesNotContain("private-endpoint", JsonSerializer.Serialize(call));
    }

    // ----- One deadline for the first call, the fallback and the repair call -----

    private sealed class ScriptedClient : IAiChatClient
    {
        private readonly Queue<(TimeSpan Delay, string Text)> _replies;

        public ScriptedClient(params (TimeSpan Delay, string Text)[] replies)
        {
            _replies = new Queue<(TimeSpan, string)>(replies);
        }

        public List<TimeSpan> Timeouts { get; } = new();

        public string Provider => "stub-provider";

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) => throw new NotSupportedException();

        public AiChatResponse Complete(AiChatRequest request)
        {
            Timeouts.Add(request.Timeout);
            var (delay, text) = _replies.Dequeue();
            if (delay > TimeSpan.Zero)
                Thread.Sleep(delay);
            return new AiChatResponse(text, new AiUsage(10, 5));
        }
    }

    [Fact]
    public void Review_TheRepairCall_GetsOnlyWhatIsLeftOfTheDeadline()
    {
        var client = new ScriptedClient((TimeSpan.FromMilliseconds(300), "not json"), (TimeSpan.Zero, ValidReply));

        Review(Context(), client);

        Assert.Equal(2, client.Timeouts.Count);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeouts[0]);
        Assert.True(client.Timeouts[1] < TimeSpan.FromSeconds(30) - TimeSpan.FromMilliseconds(250));
        Assert.True(client.Timeouts[1] > TimeSpan.Zero);
    }

    [Fact]
    public void Review_ASlowReplyThatIsNotJson_LeavesNoTimeForTheRepair_AndTheAuditKeepsTheTimeout()
    {
        var client = new ScriptedClient((TimeSpan.FromMilliseconds(1300), "not json"), (TimeSpan.Zero, ValidReply));
        var context = Context();

        var findings = Review(context, client, PolicyConfig() with { TimeoutSeconds = 1 });

        Assert.Empty(findings);
        Assert.Single(client.Timeouts);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, call.Status);
        Assert.Equal("timeout", call.Reason);
        Assert.Equal(1, call.Attempts);
        Assert.Equal(10, call.Usage!.InputTokens);
    }

    [Fact]
    public void Review_ATimeoutAfterAFormatFallback_CountsBothRequests()
    {
        var client = new ThrowingClient(new AiTimeoutException(TimeSpan.FromSeconds(30), 2));
        var context = Context();

        Review(context, client);

        var call = context.AiAudit.Call!;
        Assert.Equal("timeout", call.Reason);
        Assert.Equal(2, call.Attempts);
    }

    private sealed class ThrowingClient : IAiChatClient
    {
        private readonly Exception _exception;

        public ThrowingClient(Exception exception)
        {
            _exception = exception;
        }

        public string Provider => "stub-provider";

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) => throw _exception;
    }

    // ----- Redirects are never followed -----

    [Fact]
    public void CreateHandler_DoesNotFollowRedirects()
    {
        var handler = Assert.IsType<SocketsHttpHandler>(AiClientFactory.CreateHandler());

        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public void Complete_ARedirectAnswer_IsAnHttpError_AndTheLocationIsNeverRequested()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var capturedHits = 0;
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception)
                {
                    break;
                }

                if (context.Request.Url!.AbsolutePath == "/captured")
                {
                    Interlocked.Increment(ref capturedHits);
                    context.Response.StatusCode = 200;
                }
                else
                {
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = $"http://127.0.0.1:{port}/captured";
                }

                context.Response.Close();
            }
        });

        try
        {
            // The options are the ones every provider uses, with the real handler; the loopback address is for this test only (the guard refuses it for a policy).
            var options = AiClientFactory.BuildClientOptions(new Uri($"http://127.0.0.1:{port}/v1/"), TimeSpan.FromSeconds(10));
            var chat = new OpenAIClient(new ApiKeyCredential("test-key"), options).GetChatClient("gpt-test").AsIChatClient();
            var client = new MeaiAiChatClient("openai-compatible", chat, TimeSpan.FromSeconds(10));

            var ex = Assert.Throws<AiProviderException>(() => client.Complete(Request()));

            Assert.Equal(302, ex.Status);
            Assert.Equal(0, Volatile.Read(ref capturedHits));
        }
        finally
        {
            listener.Close();
        }
    }

    // ----- Truncated reply, invalid JSON and the one repair call -----

    [Fact]
    public void Review_AReplyCutOffAtTheTokenLimit_IsSkipped_NotRepaired_AndAudited()
    {
        var server = new FakeServer().Then(Ok("""{"findings":[{"rule":"AI-Security","severity":"Ma""", "length"));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Empty(findings);
        Assert.Single(server.Requests);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, call.Status);
        Assert.Equal(AiAuditReasons.OutputTruncated, call.Reason);
        Assert.True(call.OutputTruncated);
        Assert.Equal("length", call.FinishReason);
        Assert.Equal(1, call.Attempts);
        Assert.Equal(10, call.Usage!.InputTokens);
    }

    [Fact]
    public void Review_AValidReplyThatStoppedAtTheLimit_IsRead_AndMarkedTruncated()
    {
        var server = new FakeServer().Then(Ok(ValidReply, "length"));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Single(findings);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Completed, call.Status);
        Assert.True(call.OutputTruncated);
        Assert.Single(server.Requests);
    }

    [Fact]
    public void Review_AReplyThatStoppedAtTheOutputLimit_IsRecordedAsALimit()
    {
        var server = new FakeServer().Then(Ok(ValidReply, "length"));
        var context = Context();

        Review(context, Client(server));

        var limit = Assert.Single(context.Limits.Snapshot());
        Assert.Equal("AI", limit.Area);
        Assert.Equal("truncated", limit.Kind);
        Assert.Contains("ai.maxTokens", limit.Detail);
    }

    [Fact]
    public void Review_AReplyThatEndedNormally_RecordsNoLimit()
    {
        var server = new FakeServer().Then(Ok(ValidReply));
        var context = Context();

        Review(context, Client(server));

        Assert.True(context.Limits.IsEmpty);
    }

    [Fact]
    public void Review_ReplyThatIsNotJson_IsRepairedOnce_AndTheSecondReplyIsRead()
    {
        var server = new FakeServer().Then(Ok("Sorry, I could not produce that.")).Then(Ok(ValidReply));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Single(findings);
        Assert.Equal(2, server.Requests.Count);
        Assert.DoesNotContain("not valid JSON", server.Requests[0].Body);
        Assert.Contains("not valid JSON", server.Requests[1].Body);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Completed, call.Status);
        Assert.Null(call.Reason);
        Assert.Equal(2, call.Attempts);
        Assert.Equal(20, call.Usage!.InputTokens);
        Assert.Equal(10, call.Usage.OutputTokens);
    }

    [Fact]
    public void Review_ReplyThatIsNotJsonTwice_FailsAfterOneRepair_NeverAThirdCall()
    {
        var server = new FakeServer().Then(Ok("not json")).Then(Ok("still not json"));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Empty(findings);
        Assert.Equal(2, server.Requests.Count);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, call.Status);
        Assert.Equal(AiAuditReasons.ReplyNotJson, call.Reason);
        Assert.Equal(2, call.Attempts);
    }

    [Fact]
    public void Review_TheRepairCallFailing_IsAuditedAsFailed_WithTheStatus_AndTheFirstUsageKept()
    {
        var server = new FakeServer().Then(Ok("not json")).Then(Error(HttpStatusCode.BadRequest));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Empty(findings);
        Assert.Equal(2, server.Requests.Count);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, call.Status);
        Assert.Equal("http-400", call.Reason);
        Assert.Equal(2, call.Attempts);
        Assert.Equal(10, call.Usage!.InputTokens);
    }

    [Fact]
    public void Review_AValidReply_IsNotRepaired()
    {
        var server = new FakeServer().Then(Ok(ValidReply));

        Review(Context(), Client(server));

        Assert.Single(server.Requests);
    }

    // ----- The response format reaches the audit -----

    [Fact]
    public void Review_JsonSchemaRefusedWith400_IsRecordedAsAFallbackInTheAudit()
    {
        var server = new FakeServer().Then(Error(HttpStatusCode.BadRequest, "unsupported response_format")).Then(Ok(ValidReply));
        var context = Context();

        var findings = Review(context, Client(server), PolicyConfig("json-schema"));

        Assert.Single(findings);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Completed, call.Status);
        Assert.Equal("json-object", call.ResponseFormat);
        Assert.True(call.ResponseFormatFallback);
        Assert.Equal(2, call.Attempts);
        Assert.Equal("stop", call.FinishReason);
        Assert.False(call.OutputTruncated);
    }

    [Theory]
    [InlineData("json-schema", "json_schema")]
    [InlineData("json-object", "json_object")]
    public void Review_SendsTheFormatOfThePolicy(string policyValue, string wireValue)
    {
        var server = new FakeServer().Then(Ok(ValidReply));
        var context = Context();

        Review(context, Client(server), PolicyConfig(policyValue));

        Assert.Equal(wireValue, Assert.Single(server.Requests).Json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(policyValue, context.AiAudit.Call!.ResponseFormat);
        Assert.False(context.AiAudit.Call.ResponseFormatFallback);
    }

    [Fact]
    public void Review_ResponseFormatNone_SendsNoFormat()
    {
        var server = new FakeServer().Then(Ok(ValidReply));
        var context = Context();

        Review(context, Client(server), PolicyConfig("none"));

        Assert.False(Assert.Single(server.Requests).Json.TryGetProperty("response_format", out _));
        Assert.Equal("none", context.AiAudit.Call!.ResponseFormat);
    }

    // ----- The validator inside the plugin -----

    [Fact]
    public void Review_DropsAFindingForAFileOutsideTheDiff_AndCountsItInTheAudit()
    {
        var reply = """
            {"findings": [
              {"rule": "AI-Security", "severity": "Blocker", "message": "kept, severity capped", "file": "src/a.cs", "line": 11, "category": "Security", "confidence": 0.9},
              {"rule": "AI-BugRisk", "severity": "Major", "message": "file is not in the diff", "file": "src/not-in-the-diff.cs", "line": 3, "category": "BugRisk", "confidence": 0.9},
              {"rule": "AI-Style", "severity": "Minor", "message": "line is outside the hunk", "file": "src/a.cs", "line": 99, "category": "Style", "confidence": 0.9},
              {"severity": "Minor", "message": "no file"},
              {"rule": "AI-Style", "severity": "Info", "message": "file level", "file": "src/b.cs", "category": "Style", "confidence": 0.5}
            ]}
            """;
        var server = new FakeServer().Then(Ok(reply));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Equal(new[] { "kept, severity capped", "file level" }, findings.Select(f => f.Message).ToArray());
        Assert.Equal(Severity.Major, findings[0].Severity);
        Assert.Equal(new[] { "AICodeReview-0", "AICodeReview-1" }, findings.Select(f => f.Id).ToArray());
        Assert.Equal(new AiValidationCounts(Malformed: 1, FileNotInDiff: 1, LineNotInDiff: 1, SeverityCapped: 1, TextShortened: 0), context.AiAudit.Call!.Validation);
        Assert.Single(server.Requests);
    }

    [Fact]
    public void Review_AiFindingsOfEveryProvider_NeverGate()
    {
        var server = new FakeServer().Then(Ok(ValidReply));

        var findings = Review(Context(), Client(server)).Select(f => f with { SourcePlugin = AIPluginNames.AICodeReview }).ToList();

        var finding = Assert.Single(findings);
        Assert.Equal(Severity.Major, finding.Severity);
        Assert.False(GateLogic.IsGating(finding));
        Assert.True(GateLogic.Passes(findings, new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false }));
    }

    [Fact]
    public void Review_ASeededSecretNeverReachesTheRequest_OfTheOpenAiCompatibleClient()
    {
        // Built from two parts so that no complete key sits in the source.
        var awsKey = "AKIA" + "IOSFODNN7EXAMPLE";
        var server = new FakeServer().Then(Ok("""{"findings": []}"""));
        var context = new ReviewContext
        {
            RepoRoot = ".",
            UnifiedDiff = Diff("+++ b/src/a.cs", $"+var key = \"{awsKey}\";"),
            PrBody = $"The key {awsKey} was pasted here"
        };
        IReadOnlyList<SecretPattern> patterns = [new SecretPattern("aws-access-key", "AKIA[0-9A-Z]{16}")];

        new AICodeReviewPlugin().Review(context, PolicyConfig(), "gpt-test", patterns, Client(server));

        var body = Assert.Single(server.Requests).Body;
        Assert.DoesNotContain(awsKey, body);
        Assert.DoesNotContain("IOSFODNN7EXAMPLE", body);
        Assert.Contains("[REDACTED:aws-access-key]", body);
    }

    // ----- Policy reaches the factory; a refused endpoint makes no call -----

    private static string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-test-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void Run_PassesTheAllowedHostsAndTheFormatFromThePolicy()
    {
        var path = WriteTempPolicy($"""
            schemaVersion: "1.0"
            ai:
              enabled: true
              provider: openai-compatible
              model: policy-model
              baseUrl: {BaseUrl}
              allowedHosts: [{Host}]
              responseFormat: json-schema
              timeoutSeconds: 15
            """);
        try
        {
            AiProviderConfig? seen = null;
            var server = new FakeServer().Then(Ok(ValidReply));
            var plugin = new AICodeReviewPlugin(config =>
            {
                seen = config;
                return Client(server, config);
            });
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = TwoFileDiff, PolicyPath = path };

            var findings = plugin.Run(context);

            Assert.Single(findings);
            Assert.NotNull(seen);
            Assert.Equal("openai-compatible", seen.Provider);
            Assert.Equal("policy-model", seen.Model);
            Assert.Equal(BaseUrl, seen.BaseUrl);
            Assert.Equal(new[] { Host }, seen.AllowedHosts!.ToArray());
            Assert.Equal("json_schema", Assert.Single(server.Requests).Json.GetProperty("response_format").GetProperty("type").GetString());
            Assert.Equal("json-schema", context.AiAudit.Call!.ResponseFormat);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Run_AnEndpointOutsideTheAllowList_MakesNoCall_AndAuditsSkippedWithTheReason()
    {
        var path = WriteTempPolicy($"""
            schemaVersion: "1.0"
            ai:
              enabled: true
              provider: openai-compatible
              baseUrl: {BaseUrl}
              allowedHosts: [other.acme-co.example]
            """);
        try
        {
            var calls = 0;
            var plugin = new AICodeReviewPlugin(config =>
            {
                calls++;
                return AiClientFactory.Create(config, new FakeServer());
            });
            var context = new ReviewContext { RepoRoot = ".", UnifiedDiff = TwoFileDiff, PolicyPath = path };

            var findings = plugin.Run(context);

            Assert.Empty(findings);
            Assert.Equal(0, calls);
            Assert.Equal("host-not-allowed", context.AiAudit.Call!.Reason);
            var audit = AiAuditBuilder.Build(PolicyLoader.LoadAIConfig(path), context.AiAudit.Call, 0, 0);
            Assert.Equal(AiAuditStatus.Skipped, audit.Status);
            Assert.Equal("host-not-allowed", audit.Reason);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
