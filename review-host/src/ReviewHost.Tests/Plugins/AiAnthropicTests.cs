using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// The <c>anthropic</c> provider: factory, endpoint allow-list, key handling, the findings schema against Anthropic's structured output limits,
/// recorded Messages API replies and the cached-token audit field. An in-process <see cref="HttpMessageHandler"/> stands in for the server, so the
/// real Anthropic SDK and the real adapter run and no test leaves the process; the one redirect test that needs a real handler listens on the
/// loopback interface only. The replies are synthetic captures of the Messages API wire format (invented ids, text and counts). No test sets an
/// environment variable and none needs a live key.
/// </summary>
public class AiAnthropicTests
{
    private const string DefaultHost = "api.anthropic.com";
    private const string HostedHost = "acme-eip.services.ai.azure.com";
    private const string HostedBaseUrl = "https://acme-eip.services.ai.azure.com/anthropic";
    private const string TestKey = "test-key-0001";

    private const string ValidReply = """{"findings":[{"rule":"AI-Security","severity":"Major","message":"m1","file":"src/a.cs","line":11,"suggestion":"s","category":"Security","confidence":0.9}]}""";

    /// <summary>A recorded Messages API reply (synthetic): one text block holding the findings, a natural stop, and usage with cache reads and writes.</summary>
    private const string RecordedMessage = """
        {
          "id": "msg_01FixtureSynthetic",
          "type": "message",
          "role": "assistant",
          "model": "claude-test",
          "content": [
            {
              "type": "text",
              "text": "{\"findings\":[{\"rule\":\"AI-Security\",\"severity\":\"Major\",\"message\":\"m1\",\"file\":\"src/a.cs\",\"line\":11,\"suggestion\":\"s\",\"category\":\"Security\",\"confidence\":0.9}]}"
            }
          ],
          "stop_reason": "end_turn",
          "stop_sequence": null,
          "usage": {
            "input_tokens": 120,
            "cache_creation_input_tokens": 300,
            "cache_read_input_tokens": 2000,
            "cache_creation": { "ephemeral_5m_input_tokens": 300, "ephemeral_1h_input_tokens": 0 },
            "output_tokens": 45,
            "service_tier": "standard"
          }
        }
        """;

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

    private sealed record RecordedRequest(string Method, Uri Uri, IReadOnlyList<string> HeaderValues, string Body)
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
            var headerValues = request.Headers.SelectMany(h => h.Value).ToList();
            Func<HttpResponseMessage>? next;
            lock (_gate)
            {
                Requests.Add(new RecordedRequest(request.Method.Method, request.RequestUri!, headerValues, body));
                next = _script.Count > 0 ? _script.Dequeue() : Otherwise;
            }

            if (next == null)
                throw new InvalidOperationException("The fake server has no answer left for this request.");
            return next();
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>A Messages API reply built around <paramref name="text"/>, with the same shape as <see cref="RecordedMessage"/>.</summary>
    private static string Message(string text, string stopReason = "end_turn") => JsonSerializer.Serialize(new
    {
        id = "msg_01FixtureSynthetic",
        type = "message",
        role = "assistant",
        model = "claude-test",
        content = new[] { new { type = "text", text } },
        stop_reason = stopReason,
        stop_sequence = (string?)null,
        usage = new { input_tokens = 10, output_tokens = 5 }
    });

    private static Func<HttpResponseMessage> Ok(string messageJson) => () => Answer(HttpStatusCode.OK, messageJson);

    private static Func<HttpResponseMessage> Error(HttpStatusCode status, string type, string message) =>
        () => Answer(status, JsonSerializer.Serialize(new { type = "error", error = new { type, message } }));

    private static AiProviderConfig Config(
        string provider = "anthropic",
        string? baseUrl = null,
        string? allowedHost = null,
        bool allowPrivateNetwork = false,
        string? apiKey = TestKey,
        string model = "claude-test") =>
        new(provider, model, TimeSpan.FromSeconds(30), baseUrl, allowPrivateNetwork, null, apiKey,
            string.IsNullOrEmpty(allowedHost) ? Array.Empty<string>() : new[] { allowedHost });

    private static IAiChatClient Client(FakeServer server, AiProviderConfig? config = null) => AiClientFactory.Create(config ?? Config(), server);

    private static AiChatRequest Request(AiResponseFormat format = AiResponseFormat.JsonObject) =>
        new("claude-test", "system text", "user text", 321, TimeSpan.FromSeconds(30), format);

    private static ReviewContext Context() => new() { RepoRoot = ".", UnifiedDiff = TwoFileDiff };

    private static AIConfig PolicyConfig(string responseFormat = "json-schema") => new()
    {
        Enabled = true,
        Provider = "anthropic",
        Deployment = "claude-test",
        TimeoutSeconds = 30,
        ResponseFormat = responseFormat
    };

    private static IReadOnlyList<Finding> Review(ReviewContext context, IAiChatClient client, AIConfig? config = null) =>
        new AICodeReviewPlugin().Review(context, config ?? PolicyConfig(), "claude-test", [], client);

    // ----- Factory: one test per provider value -----

    [Fact]
    public void SupportedProviders_ListsEveryProviderInOrder()
    {
        Assert.Equal(new[] { "azure-openai", "openai", "openai-compatible", "anthropic", "ollama" }, AiClientFactory.SupportedProviders.ToArray());
        Assert.True(AiClientFactory.IsSupportedProvider("ANTHROPIC"));
        Assert.True(AiClientFactory.IsSupportedProvider(" anthropic "));
        Assert.False(AiClientFactory.IsSupportedProvider("bedrock"));
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("Anthropic")]
    [InlineData("  anthropic  ")]
    public void Create_Anthropic_ReturnsAClientLabelledAnthropic(string provider)
    {
        var client = AiClientFactory.Create(Config(provider));

        Assert.Equal("anthropic", client.Provider);
        Assert.IsType<MeaiAiChatClient>(client);
    }

    [Fact]
    public void Create_Anthropic_WithAHostedBaseUrl_ReturnsAClientLabelledAnthropic()
    {
        var client = AiClientFactory.Create(Config(baseUrl: HostedBaseUrl, allowedHost: HostedHost));

        Assert.Equal("anthropic", client.Provider);
    }

    [Fact]
    public void Create_Anthropic_WithoutAKey_Throws_AndNamesTheVariableOnly()
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(apiKey: " ")));

        Assert.Contains("ANTHROPIC_API_KEY", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("gpt-4o")]
    [InlineData("GPT-4O")]
    public void Create_Anthropic_WithoutAModel_Throws(string model)
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(model: model)));

        Assert.Contains("ai.model", ex.Message);
    }

    [Fact]
    public void Create_Anthropic_ABaseUrlWithoutTheAllowList_OrOutsideIt_Throws()
    {
        var noList = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: HostedBaseUrl)));
        var otherHost = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: HostedBaseUrl, allowedHost: "other.acme-co.example")));

        Assert.Contains(AiEndpointGuard.NoAllowList, noList.Message);
        Assert.Contains(AiEndpointGuard.NotInAllowList, otherHost.Message);
        Assert.DoesNotContain(HostedHost, noList.Message);
        Assert.DoesNotContain(HostedHost, otherHost.Message);
    }

    [Fact]
    public void Create_Anthropic_ABaseUrlThatTheGuardRefuses_Throws()
    {
        var http = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: "http://gateway.acme-co.example/anthropic", allowedHost: "gateway.acme-co.example")));
        var metadata = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: "https://169.254.169.254/anthropic", allowedHost: "169.254.169.254", allowPrivateNetwork: true)));
        var loopback = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl: "https://127.0.0.1:8443/anthropic", allowedHost: "127.0.0.1")));

        Assert.Contains(AiEndpointGuard.NotHttps, http.Message);
        Assert.Contains(AiEndpointGuard.LinkLocal, metadata.Message);
        Assert.Contains(AiEndpointGuard.PrivateAddress, loopback.Message);
    }

    [Fact]
    public void Create_Anthropic_AnAllowListWithoutTheDefaultHost_Throws_WhenThereIsNoBaseUrl()
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(allowedHost: HostedHost)));

        Assert.Contains("ai.allowedHosts", ex.Message);
    }

    [Fact]
    public void Create_Anthropic_AnAllowListThatNamesTheDefaultHost_IsAccepted()
    {
        var client = AiClientFactory.Create(Config(allowedHost: "API.Anthropic.com"));

        Assert.Equal("anthropic", client.Provider);
    }

    [Fact]
    public void Create_AProviderThatIsNotListed_StillThrows_WithoutEchoingTheValue()
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config("bedrock")));

        Assert.DoesNotContain("bedrock", ex.Message);
        Assert.Contains("anthropic", ex.Message);
    }

    // ----- Base URL -----

    [Fact]
    public void ResolveAnthropicBaseUrl_WithoutABaseUrl_IsTheDefaultHost()
    {
        Assert.Equal(new Uri("https://api.anthropic.com/"), AiClientFactory.ResolveAnthropicBaseUrl(null, false, null));
        Assert.Equal(new Uri("https://api.anthropic.com/"), AiClientFactory.ResolveAnthropicBaseUrl("  ", false, [DefaultHost]));
    }

    [Fact]
    public void ResolveAnthropicBaseUrl_KeepsThePath_AddsASlash_AndDropsTheQueryAndFragment()
    {
        var uri = AiClientFactory.ResolveAnthropicBaseUrl(HostedBaseUrl + "?x=1#frag", false, [HostedHost]);

        Assert.Equal(new Uri("https://acme-eip.services.ai.azure.com/anthropic/"), uri);
    }

    // ----- Config warnings -----

    private static AIConfig Policy(string? baseUrl = null, string[]? allowedHosts = null, string model = "claude-test") => new()
    {
        Enabled = true,
        Provider = "anthropic",
        Deployment = model,
        BaseUrl = baseUrl,
        AllowedHosts = allowedHosts ?? Array.Empty<string>()
    };

    private static string? WithKey(string name) => name == "ANTHROPIC_API_KEY" ? TestKey : null;

    [Fact]
    public void GetConfigWarnings_Anthropic_WithAKeyAndAModel_HasNoNote()
    {
        Assert.Empty(AiClientFactory.GetConfigWarnings(Policy(), WithKey));
        Assert.Empty(AiClientFactory.GetConfigWarnings(Policy(HostedBaseUrl, [HostedHost]), WithKey));
        Assert.Empty(AiClientFactory.GetConfigWarnings(Policy(allowedHosts: [DefaultHost]), WithKey));
    }

    [Fact]
    public void GetConfigWarnings_Anthropic_WithoutAKey_NamesTheVariable_NotTheOpenAiOnes()
    {
        var note = Assert.Single(AiClientFactory.GetConfigWarnings(Policy(), _ => null));

        Assert.Contains("ANTHROPIC_API_KEY", note);
        Assert.DoesNotContain("OPENAI_API_KEY", note);
        Assert.DoesNotContain("AZURE_AI", note);
    }

    [Fact]
    public void GetConfigWarnings_Anthropic_WithoutAModel_IsANote()
    {
        var note = Assert.Single(AiClientFactory.GetConfigWarnings(Policy(model: AIConfig.DefaultModel), WithKey));

        Assert.Contains("ai.model", note);
        Assert.Contains("AI review skipped", note);
    }

    [Fact]
    public void GetConfigWarnings_Anthropic_ARefusedBaseUrl_IsANote_ThatDoesNotEchoTheUrl()
    {
        var noList = Assert.Single(AiClientFactory.GetConfigWarnings(Policy(HostedBaseUrl), WithKey));
        var http = Assert.Single(AiClientFactory.GetConfigWarnings(Policy("http://gateway.acme-co.example/anthropic", ["gateway.acme-co.example"]), WithKey));

        Assert.Contains("ai.baseUrl", noList);
        Assert.Contains("ai.baseUrl", http);
        Assert.DoesNotContain(HostedHost, noList);
        Assert.DoesNotContain("gateway.acme-co.example", http);
    }

    [Fact]
    public void GetConfigWarnings_Anthropic_AnAllowListWithoutTheDefaultHost_IsANote()
    {
        var note = Assert.Single(AiClientFactory.GetConfigWarnings(Policy(allowedHosts: [HostedHost]), WithKey));

        Assert.Contains("ai.allowedHosts", note);
    }

    // ----- Recorded Messages API replies -----

    [Fact]
    public void Complete_PostsToTheMessagesEndpointOfTheDefaultHost_WithTheKey_AndTheRequestFields()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));

        Client(server).Complete(Request());

        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(new Uri("https://api.anthropic.com/v1/messages"), request.Uri);
        Assert.Contains(request.HeaderValues, value => value.Contains(TestKey, StringComparison.Ordinal));
        var json = request.Json;
        Assert.Equal("claude-test", json.GetProperty("model").GetString());
        Assert.Equal(321, json.GetProperty("max_tokens").GetInt32());
        Assert.Contains("system text", request.Body, StringComparison.Ordinal);
        Assert.Contains("user text", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Complete_JsonObjectMode_SendsNoFormat_AndTheReplyRecordsNone()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));

        var response = Client(server).Complete(Request(AiResponseFormat.JsonObject));

        Assert.False(Assert.Single(server.Requests).Json.TryGetProperty("output_config", out _));
        Assert.Equal(AiResponseFormat.None, response.ResponseFormat);
        Assert.False(response.ResponseFormatFallback);
    }

    [Fact]
    public void Complete_NoneMode_SendsNoFormat()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));

        var response = Client(server).Complete(Request(AiResponseFormat.None));

        Assert.False(Assert.Single(server.Requests).Json.TryGetProperty("output_config", out _));
        Assert.Equal(AiResponseFormat.None, response.ResponseFormat);
    }

    [Fact]
    public void Complete_JsonSchemaMode_SendsTheFindingsSchemaAsOutputConfigFormat()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));

        var response = Client(server).Complete(Request(AiResponseFormat.JsonSchema));

        var format = Assert.Single(server.Requests).Json.GetProperty("output_config").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var schema = format.GetProperty("schema");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        var properties = schema.GetProperty("properties").GetProperty("findings").GetProperty("items").GetProperty("properties");
        Assert.Equal(8, properties.EnumerateObject().Count());
        Assert.Equal(AiResponseFormat.JsonSchema, response.ResponseFormat);
        Assert.False(response.ResponseFormatFallback);
    }

    [Fact]
    public void Complete_TheSchemaOnTheWire_HasNoKeywordThatAnthropicRejects()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));

        Client(server).Complete(Request(AiResponseFormat.JsonSchema));

        var wire = Assert.Single(server.Requests).Json.GetProperty("output_config").GetProperty("format").GetProperty("schema");
        AssertAnthropicAcceptsSchema(wire);
    }

    [Fact]
    public void Complete_ParsesTheRecordedReply_AndMapsTheUsageIncludingCachedInputTokens()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));

        var response = Client(server).Complete(Request(AiResponseFormat.JsonSchema));

        Assert.Equal(ValidReply, response.Text);
        Assert.Equal("stop", response.FinishReason);
        Assert.False(response.HitOutputLimit);
        // The SDK reports the whole input: input_tokens (120) + cache_creation_input_tokens (300) + cache_read_input_tokens (2000).
        Assert.Equal(2420, response.Usage.InputTokens);
        Assert.Equal(45, response.Usage.OutputTokens);
        Assert.Equal(2000, response.Usage.CachedInputTokens);
        Assert.Equal(1, response.Attempts);
    }

    [Fact]
    public void Complete_AReplyWithoutCacheFields_LeavesTheCachedCountNull()
    {
        var server = new FakeServer().Then(Ok(Message(ValidReply)));

        var response = Client(server).Complete(Request());

        Assert.Equal(10, response.Usage.InputTokens);
        Assert.Equal(5, response.Usage.OutputTokens);
        Assert.Null(response.Usage.CachedInputTokens);
    }

    [Fact]
    public void Complete_AReplyThatStoppedAtMaxTokens_HasTheLengthFinishReason()
    {
        var server = new FakeServer().Then(Ok(Message("""{"findings":[{"rule":"AI-Sec""", "max_tokens")));

        var response = Client(server).Complete(Request());

        Assert.Equal("length", response.FinishReason);
        Assert.True(response.HitOutputLimit);
    }

    [Fact]
    public void MapUsage_MapsTheCachedInputTokens_AndSaturatesAnOversizedCount()
    {
        var usage = MeaiAiChatClient.MapUsage(new UsageDetails { InputTokenCount = 900, OutputTokenCount = 12, CachedInputTokenCount = 700 });
        var huge = MeaiAiChatClient.MapUsage(new UsageDetails { CachedInputTokenCount = long.MaxValue });

        Assert.Equal(new AiUsage(900, 12, 700), usage);
        Assert.Equal(int.MaxValue, huge.CachedInputTokens);
        Assert.Null(MeaiAiChatClient.MapUsage(new UsageDetails { InputTokenCount = 1 }).CachedInputTokens);
        Assert.Null(MeaiAiChatClient.MapUsage(null).CachedInputTokens);
    }

    // ----- Hosted Claude by base URL, and where the key goes -----

    [Fact]
    public void Complete_WithAHostedBaseUrl_PostsToThatHostAndPath_AndNeverToTheDefaultHost()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));

        Client(server, Config(baseUrl: HostedBaseUrl, allowedHost: HostedHost)).Complete(Request());

        var request = Assert.Single(server.Requests);
        Assert.Equal(new Uri("https://acme-eip.services.ai.azure.com/anthropic/v1/messages"), request.Uri);
        Assert.NotEqual(DefaultHost, request.Uri.Host);
        Assert.Contains(request.HeaderValues, value => value.Contains(TestKey, StringComparison.Ordinal));
    }

    [Fact]
    public void Complete_TheKeyIsOnlyEverSentToTheConfiguredHost_AlsoAcrossARetry()
    {
        var server = new FakeServer()
            .Then(Error(HttpStatusCode.TooManyRequests, "rate_limit_error", "slow down"))
            .Then(Ok(RecordedMessage));

        Client(server, Config(baseUrl: HostedBaseUrl, allowedHost: HostedHost)).Complete(Request());

        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, r => Assert.Equal(HostedHost, r.Uri.Host));
        Assert.All(server.Requests, r => Assert.DoesNotContain(TestKey, r.Uri.ToString(), StringComparison.Ordinal));
        Assert.All(server.Requests, r => Assert.DoesNotContain(TestKey, r.Body, StringComparison.Ordinal));
    }

    [Fact]
    public void Complete_ARedirectAnswer_IsAnHttpError_AndTheNextHostIsNeverRequested()
    {
        var server = new FakeServer().Then(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://capture.other-host.example/v1/messages");
            return response;
        });

        var ex = Assert.Throws<AiProviderException>(() => Client(server).Complete(Request()));

        Assert.Equal(302, ex.Status);
        Assert.Equal(DefaultHost, Assert.Single(server.Requests).Uri.Host);
    }

    [Fact]
    public void CreateHttpClient_UsesTheHandlerThatDoesNotFollowRedirects_AndHasNoTimeoutOfItsOwn()
    {
        using var client = AiClientFactory.CreateHttpClient(null);

        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    [Fact]
    public void Complete_ARealRedirect_IsNotFollowed_ByTheHttpClientOfTheAnthropicClient()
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
            // The HTTP client is the one every Anthropic client gets; the loopback address is for this test only (the guard refuses it for a policy).
            var sdk = new global::Anthropic.AnthropicClient
            {
                ApiKey = TestKey,
                BaseUrl = $"http://127.0.0.1:{port}",
                HttpClient = AiClientFactory.CreateAnthropicHttpClient(null),
                MaxRetries = AiClientFactory.MaxSdkRetries,
                Timeout = TimeSpan.FromSeconds(15)
            };
            var client = new MeaiAiChatClient("anthropic", sdk.AsIChatClient("claude-test"), TimeSpan.FromSeconds(10), hasJsonObjectMode: false);

            var ex = Assert.Throws<AiProviderException>(() => client.Complete(Request()));

            Assert.Equal(302, ex.Status);
            Assert.Equal(0, Volatile.Read(ref capturedHits));
        }
        finally
        {
            listener.Close();
        }
    }

    // ----- Errors, format fallback and the deadline -----

    [Fact]
    public void Complete_AnAuthenticationError_IsAnHttpError_ThatHoldsNeitherTheKeyNorTheBody()
    {
        var server = new FakeServer().Then(Error(HttpStatusCode.Unauthorized, "authentication_error", "invalid credentials for acme-eip"));

        var ex = Assert.Throws<AiProviderException>(() => Client(server).Complete(Request()));

        Assert.Equal(401, ex.Status);
        Assert.Equal(1, ex.Attempts);
        Assert.DoesNotContain(TestKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("acme-eip", ex.Message, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Fact]
    public void Complete_ASchemaThatIsRefused_IsRepeatedOnceWithoutTheFormat()
    {
        var server = new FakeServer()
            .Then(Error(HttpStatusCode.BadRequest, "invalid_request_error", "output_config.format.schema: this schema is not supported by the model"))
            .Then(Ok(RecordedMessage));

        var response = Client(server).Complete(Request(AiResponseFormat.JsonSchema));

        Assert.Equal(2, server.Requests.Count);
        Assert.True(server.Requests[0].Json.TryGetProperty("output_config", out _));
        Assert.False(server.Requests[1].Json.TryGetProperty("output_config", out _));
        Assert.Equal(2, response.Attempts);
        Assert.True(response.ResponseFormatFallback);
        Assert.Equal(AiResponseFormat.None, response.ResponseFormat);
        Assert.Equal(ValidReply, response.Text);
    }

    [Fact]
    public void Complete_AnotherBadRequest_IsNotRepeated()
    {
        var server = new FakeServer().Then(Error(HttpStatusCode.BadRequest, "invalid_request_error", "prompt is too long: 250000 tokens > 200000 maximum"));

        var ex = Assert.Throws<AiProviderException>(() => Client(server).Complete(Request(AiResponseFormat.JsonSchema)));

        Assert.Equal(400, ex.Status);
        Assert.Single(server.Requests);
    }

    [Fact]
    public void Complete_ACallThatNeverAnswers_StopsAtTheDeadline()
    {
        var server = new HangingServer();
        var client = AiClientFactory.Create(Config(), server);

        var ex = Assert.Throws<AiTimeoutException>(() => client.Complete(Request() with { Timeout = TimeSpan.FromSeconds(1) }));

        Assert.Equal(1, ex.Attempts);
    }

    private sealed class HangingServer : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    // ----- Through the plugin: audit, cached tokens and redaction -----

    [Fact]
    public void Review_RecordedReply_ReturnsTheFinding_AndAuditsTheProviderAndTheCachedTokens()
    {
        var server = new FakeServer().Then(Ok(RecordedMessage));
        var context = Context();

        var findings = Review(context, Client(server));

        var finding = Assert.Single(findings);
        Assert.Equal("AI-Security", finding.Rule);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Completed, call.Status);
        Assert.Equal("anthropic", call.Provider);
        Assert.Equal("claude-test", call.Model);
        Assert.Equal("json-schema", call.ResponseFormat);
        Assert.Equal(2420, call.Usage!.InputTokens);
        Assert.Equal(2000, call.Usage.CachedInputTokens);
        var audit = AiAuditBuilder.Build(PolicyConfig(), call, 1, 0);
        Assert.Equal(2420, audit.InputTokens);
        Assert.Equal(45, audit.OutputTokens);
        Assert.Equal(2000, audit.CachedInputTokens);
        Assert.Equal(2000, JsonSerializer.SerializeToElement(audit).GetProperty("CachedInputTokens").GetInt32());
    }

    [Fact]
    public void Review_TheCachedTokensOfTheFirstCallAndTheRepairCall_AreAdded()
    {
        var server = new FakeServer().Then(Ok(Message("Sorry, I could not produce that."))).Then(Ok(RecordedMessage));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Single(findings);
        Assert.Equal(2, server.Requests.Count);
        var call = context.AiAudit.Call!;
        Assert.Equal(2, call.Attempts);
        Assert.Equal(2430, call.Usage!.InputTokens);
        Assert.Equal(2000, call.Usage.CachedInputTokens);
    }

    [Fact]
    public void Review_AReplyWithoutCacheFields_AuditsNoCachedTokens()
    {
        var server = new FakeServer().Then(Ok(Message(ValidReply)));
        var context = Context();

        Review(context, Client(server));

        Assert.Null(AiAuditBuilder.Build(PolicyConfig(), context.AiAudit.Call, 1, 0).CachedInputTokens);
    }

    [Fact]
    public void Review_AFailedCall_IsAuditedWithTheStatusAsTheReason()
    {
        var server = new FakeServer().Then(Error(HttpStatusCode.Unauthorized, "authentication_error", "invalid credentials"));
        var context = Context();

        var findings = Review(context, Client(server));

        Assert.Empty(findings);
        var call = context.AiAudit.Call!;
        Assert.Equal(AiAuditStatus.Failed, call.Status);
        Assert.Equal("http-401", call.Reason);
        Assert.Equal("anthropic", call.Provider);
    }

    [Fact]
    public void Review_ASeededSecretNeverReachesTheRequest()
    {
        // Built from two parts so that no complete key sits in the source.
        var awsKey = "AKIA" + "IOSFODNN7EXAMPLE";
        IReadOnlyList<SecretPattern> patterns = [new SecretPattern("aws-access-key", "AKIA[0-9A-Z]{16}")];
        var server = new FakeServer().Then(Ok(Message("""{"findings": []}""")));
        var context = new ReviewContext
        {
            RepoRoot = ".",
            UnifiedDiff = $"+++ b/src/a.cs\n+var key = \"{awsKey}\";\n+var mail = \"dev@acme-co.example\";\n",
            PrTitle = $"Rotate {awsKey}"
        };

        new AICodeReviewPlugin().Review(context, PolicyConfig(), "claude-test", patterns, Client(server));

        var body = Assert.Single(server.Requests).Body;
        Assert.DoesNotContain(awsKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain("IOSFODNN7EXAMPLE", body, StringComparison.Ordinal);
        Assert.DoesNotContain("dev@acme-co.example", body, StringComparison.Ordinal);
        Assert.Contains("[REDACTED:aws-access-key]", body, StringComparison.Ordinal);
    }

    // ----- The findings schema against Anthropic's structured output limits -----

    // Source of the keyword list: the "JSON Schema limitations" section of Anthropic's structured outputs page,
    // https://platform.claude.com/docs/en/build-with-claude/structured-outputs , which requires "additionalProperties": false on every object, allows
    // at most 24 optional parameters and 16 parameters with union types (anyOf or type arrays), and says the SDKs remove minimum, maximum, minLength
    // and maxLength; and the keyword whitelist of the official SDK that the Anthropic client of this repository uses
    // (AnthropicClientExtensions.cs in https://github.com/anthropics/anthropic-sdk-csharp , the sets named s_supported*SchemaProperties).
    // The schema uses only the keywords below, so it never depends on the SDK to rewrite it.
    private static readonly string[] AcceptedKeywords =
        ["type", "description", "title", "enum", "const", "properties", "required", "additionalProperties", "items", "anyOf"];

    private static readonly string[] RejectedKeywords =
    [
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf",
        "minLength", "maxLength", "pattern", "format",
        "minItems", "maxItems", "uniqueItems", "contains", "minContains", "maxContains",
        "minProperties", "maxProperties", "patternProperties", "propertyNames", "unevaluatedProperties",
        "$ref", "$defs", "definitions", "$dynamicRef", "allOf", "oneOf", "not", "if", "then", "else", "default"
    ];

    private const int MaxOptionalParameters = 24;
    private const int MaxUnionParameters = 16;

    private sealed class SchemaStats
    {
        public int Optional;
        public int Unions;
    }

    private static void AssertAnthropicAcceptsSchema(JsonElement schema)
    {
        var stats = new SchemaStats();
        CheckNode(schema, "$", stats);
        Assert.True(stats.Optional <= MaxOptionalParameters, $"{stats.Optional} optional parameters; the limit is {MaxOptionalParameters}");
        Assert.True(stats.Unions <= MaxUnionParameters, $"{stats.Unions} union-type parameters; the limit is {MaxUnionParameters}");
    }

    private static void CheckNode(JsonElement node, string path, SchemaStats stats)
    {
        Assert.Equal(JsonValueKind.Object, node.ValueKind);
        foreach (var keyword in node.EnumerateObject())
        {
            Assert.True(Array.IndexOf(RejectedKeywords, keyword.Name) < 0, $"{path}: the keyword '{keyword.Name}' is rejected by Anthropic structured outputs");
            Assert.True(Array.IndexOf(AcceptedKeywords, keyword.Name) >= 0, $"{path}: the keyword '{keyword.Name}' is not in the accepted set");
        }

        var isObject = false;
        if (node.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.Array)
                stats.Unions++;
            else if (type.ValueKind == JsonValueKind.String)
                isObject = type.GetString() == "object";
        }

        if (node.TryGetProperty("anyOf", out _))
            stats.Unions++;

        if (isObject)
        {
            Assert.True(node.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False, $"{path}: every object must set additionalProperties to false");
            var required = node.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ToList();
            foreach (var property in node.GetProperty("properties").EnumerateObject())
            {
                if (!required.Contains(property.Name))
                    stats.Optional++;
                CheckNode(property.Value, $"{path}.{property.Name}", stats);
            }
        }

        if (node.TryGetProperty("items", out var items))
            CheckNode(items, path + "[]", stats);
    }

    [Fact]
    public void FindingsSchema_UsesOnlyKeywordsThatAnthropicStructuredOutputsAccepts()
    {
        AssertAnthropicAcceptsSchema(AiFindingsSchema.Element);
    }

    [Fact]
    public void FindingsSchema_HasEveryPropertyRequired_SoNoParameterIsOptional()
    {
        var stats = new SchemaStats();

        CheckNode(AiFindingsSchema.Element, "$", stats);

        Assert.Equal(0, stats.Optional);
        Assert.Equal(2, stats.Unions);
    }

    [Fact]
    public void FindingsSchemaCheck_RejectsASchemaWithANumericConstraint()
    {
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"confidence":{"type":"number","minimum":0,"maximum":1}},"required":["confidence"],"additionalProperties":false}""");

        Assert.ThrowsAny<Exception>(() => AssertAnthropicAcceptsSchema(schema));
    }

    [Fact]
    public void FindingsSchemaCheck_RejectsAnOpenObject()
    {
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}""");

        Assert.ThrowsAny<Exception>(() => AssertAnthropicAcceptsSchema(schema));
    }
}
