using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.Plugins;

/// <summary>
/// The <c>ollama</c> provider: the OpenAI-compatible endpoint of an Ollama server, no key, plain http only for a loopback host with <c>ai.allowPrivateNetwork: true</c>, the response formats,
/// and the allow-lists and the fallback chain. An in-process <see cref="HttpMessageHandler"/> stands in for the Ollama server, so the real OpenAI SDK and the real adapter run and no test
/// leaves the process. No test in this class sets an environment variable; the key variables are covered in <see cref="AiOllamaEnvironmentTests"/>.
/// </summary>
public class AiOllamaTests
{
    private const string Model = "example-model:7b";

    private const string ValidReply = """{"findings":[{"rule":"AI-Security","severity":"Major","message":"m1","file":"src/a.cs","line":2,"suggestion":"s","category":"Security","confidence":0.9}]}""";

    private const string Diff = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n@@ -0,0 +1,2 @@\n+var x = 1;\n+var y = 2;\n";

    // ----- The fake Ollama server -----

    private sealed record Seen(string Method, Uri Uri, List<KeyValuePair<string, string>> Headers, string Body, string? ContentType = null)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
    }

    private sealed class FakeOllama : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _script = new();

        public List<Seen> Requests { get; } = [];

        public FakeOllama Then(Func<HttpResponseMessage> response)
        {
            _script.Enqueue(response);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.SelectMany(h => h.Value.Select(v => KeyValuePair.Create(h.Key, v))).ToList();
            Requests.Add(new Seen(request.Method.Method, request.RequestUri!, headers, body, request.Content?.Headers.ContentType?.MediaType));

            if (_script.Count == 0)
                throw new InvalidOperationException("The fake server has no answer left for this request.");
            return _script.Dequeue()();
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string json)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        response.Headers.TryAddWithoutValidation("Retry-After", "0");
        return response;
    }

    private static string Completion(string content) => JsonSerializer.Serialize(new
    {
        id = "chatcmpl-test",
        @object = "chat.completion",
        created = 1700000000,
        model = Model,
        choices = new[]
        {
            new { index = 0, message = new { role = "assistant", content }, finish_reason = "stop" }
        },
        usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
    });

    private static Func<HttpResponseMessage> Ok(string content) => () => Answer(HttpStatusCode.OK, Completion(content));

    private static Func<HttpResponseMessage> Error(HttpStatusCode status, string message) =>
        () => Answer(status, JsonSerializer.Serialize(new { error = new { message, type = "invalid_request_error" } }));

    private static AiProviderConfig Config(
        string? baseUrl = null,
        bool allowPrivateNetwork = true,
        string model = Model,
        string? allowedHost = null,
        string? apiKey = null) =>
        new("ollama", model, TimeSpan.FromSeconds(30), baseUrl, allowPrivateNetwork, null, apiKey,
            string.IsNullOrEmpty(allowedHost) ? Array.Empty<string>() : new[] { allowedHost });

    private static AiChatRequest Request(AiResponseFormat format = AiResponseFormat.JsonObject) =>
        new(Model, "system text", "user text", 321, TimeSpan.FromSeconds(30), format);

    private static bool HasAuthorization(Seen request) =>
        request.Headers.Any(h => string.Equals(h.Key, "Authorization", StringComparison.OrdinalIgnoreCase));

    // ----- The provider -----

    [Fact]
    public void SupportedProviders_ListsOllama()
    {
        Assert.Contains("ollama", AiClientFactory.SupportedProviders);
        Assert.True(AiClientFactory.IsSupportedProvider(" Ollama "));
        Assert.Equal("ollama", AiClientFactory.NormaliseProvider(" Ollama "));
    }

    [Fact]
    public void Complete_WithoutABaseUrl_PostsToTheOllamaServerOfThisMachine_WithNoAuthorizationHeader()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var client = AiClientFactory.Create(Config(), server);

        var response = client.Complete(Request());

        Assert.Equal("ollama", client.Provider);
        var request = Assert.Single(server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("http://localhost:11434/v1/chat/completions", request.Uri.AbsoluteUri);
        Assert.False(HasAuthorization(request));
        var body = request.Json;
        Assert.Equal(Model, body.GetProperty("model").GetString());
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(321, body.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal(ValidReply, response.Text);
        Assert.Equal(AiResponseFormat.JsonObject, response.ResponseFormat);
        Assert.Equal(10, response.Usage.InputTokens);
        Assert.Equal(5, response.Usage.OutputTokens);
    }

    [Theory]
    [InlineData("http://localhost:11434", "http://localhost:11434/v1/")]
    [InlineData("http://localhost:11434/", "http://localhost:11434/v1/")]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1/")]
    [InlineData("http://LOCALHOST:11434/V1/", "http://localhost:11434/V1/")]
    [InlineData("http://127.0.0.1:11434", "http://127.0.0.1:11434/v1/")]
    [InlineData("http://127.0.0.2:8080/ollama?x=1#frag", "http://127.0.0.2:8080/ollama/v1/")]
    [InlineData("http://[::1]:11434", "http://[::1]:11434/v1/")]
    [InlineData("https://ollama.acme-co.example", "https://ollama.acme-co.example/v1/")]
    [InlineData("https://ollama.acme-co.example:8443/ollama/v1", "https://ollama.acme-co.example:8443/ollama/v1/")]
    public void ResolveOllamaBaseUrl_AppendsV1_KeepsAnExistingOne_AndDropsQueryAndFragment(string baseUrl, string expected)
    {
        var uri = AiClientFactory.ResolveOllamaBaseUrl(baseUrl, true, new[] { "ollama.acme-co.example", "localhost", "127.0.0.1", "127.0.0.2", "::1" });

        Assert.Equal(expected, uri.AbsoluteUri);
    }

    [Fact]
    public void ResolveOllamaBaseUrl_WithoutABaseUrl_IsTheServerOfThisMachine()
    {
        Assert.Equal("http://localhost:11434/v1/", AiClientFactory.ResolveOllamaBaseUrl(null, true, null).AbsoluteUri);
        Assert.Equal("http://localhost:11434/v1/", AiClientFactory.ResolveOllamaBaseUrl("  ", true, Array.Empty<string>()).AbsoluteUri);
    }

    [Fact]
    public void Create_AnHttpsHostThatIsNotLoopback_NeedsItsExactHostInTheList_AndNoPrivateNetworkFlag()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var client = AiClientFactory.Create(Config("https://ollama.acme-co.example:11434", allowPrivateNetwork: false, allowedHost: "ollama.acme-co.example"), server);

        client.Complete(Request());

        var request = Assert.Single(server.Requests);
        Assert.Equal("https://ollama.acme-co.example:11434/v1/chat/completions", request.Uri.AbsoluteUri);
        Assert.False(HasAuthorization(request));
    }

    [Fact]
    public void Create_APrivateHttpsHost_IsAcceptedWithThePrivateNetworkFlag_AndTheList()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var client = AiClientFactory.Create(Config("https://10.0.0.5:11434", allowPrivateNetwork: true, allowedHost: "10.0.0.5"), server);

        client.Complete(Request());

        Assert.Equal("https://10.0.0.5:11434/v1/chat/completions", Assert.Single(server.Requests).Uri.AbsoluteUri);
    }

    // ----- Where plain http is allowed -----

    [Theory]
    [InlineData(null, false, "", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://localhost:11434", false, "", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://127.0.0.1:11434", false, "127.0.0.1", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://ollama.acme-co.example:11434", true, "ollama.acme-co.example", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://ollama.acme-co.example:11434", false, "ollama.acme-co.example", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://10.0.0.5:11434", true, "10.0.0.5", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://localhost.acme-co.example:11434", true, "localhost.acme-co.example", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://169.254.169.254/latest/meta-data", true, "169.254.169.254", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("http://[fe80::1]:11434", true, "fe80::1", AiEndpointGuard.PlainHttpNeedsLoopback)]
    [InlineData("https://169.254.169.254/latest/meta-data", true, "169.254.169.254", AiEndpointGuard.LinkLocal)]
    [InlineData("http://user:secret@localhost:11434", true, "", AiEndpointGuard.HasUserInfo)]
    [InlineData("https://user:secret@ollama.acme-co.example", false, "ollama.acme-co.example", AiEndpointGuard.HasUserInfo)]
    [InlineData("ftp://localhost:11434", true, "", AiEndpointGuard.NotHttps)]
    [InlineData("https://ollama.acme-co.example", false, "", AiEndpointGuard.NoAllowList)]
    [InlineData("https://ollama.acme-co.example", false, "other.acme-co.example", AiEndpointGuard.NotInAllowList)]
    [InlineData("https://10.0.0.5:11434", false, "10.0.0.5", AiEndpointGuard.PrivateAddress)]
    [InlineData("http://localhost:11434", true, "other.acme-co.example", AiEndpointGuard.NotInAllowList)]
    public void Create_AnEndpointTheGuardOrTheListRefuses_Throws_WithoutEchoingTheUrl(string? baseUrl, bool allowPrivateNetwork, string allowedHost, string reason)
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(baseUrl, allowPrivateNetwork, allowedHost: allowedHost), new FakeOllama()));

        Assert.Contains(reason, ex.Message);
        Assert.DoesNotContain("acme-co", ex.Message);
        Assert.DoesNotContain("secret", ex.Message);
    }

    [Theory]
    [InlineData("http://localhost:11434", "")]
    [InlineData("http://localhost:11434", "localhost")]
    [InlineData("http://LocalHost.:11434", "localhost")]
    [InlineData("http://127.0.0.1:11434", "")]
    [InlineData("http://127.12.0.9:11434", "127.12.0.9")]
    [InlineData("http://[::1]:11434", "")]
    [InlineData("https://localhost:11434", "")]
    public void Create_AHttpLoopbackHost_IsAcceptedWithThePrivateNetworkFlag_WithOrWithoutTheList(string baseUrl, string allowedHost)
    {
        var server = new FakeOllama().Then(Ok(ValidReply));

        var client = AiClientFactory.Create(Config(baseUrl, true, allowedHost: allowedHost), server);
        client.Complete(Request());

        var request = Assert.Single(server.Requests);
        Assert.EndsWith("/v1/chat/completions", request.Uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.False(HasAuthorization(request));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("localhost.")]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("0x7f.1")]
    [InlineData("2130706433")]
    public void IsLoopbackHost_AcceptsLocalhostAndLoopbackAddresses(string host)
    {
        Assert.True(AiEndpointGuard.IsLoopbackHost(host));
    }

    [Theory]
    [InlineData("localhost.acme-co.example")]
    [InlineData("127.0.0.1.acme-co.example")]
    [InlineData("ollama.acme-co.example")]
    [InlineData("10.0.0.5")]
    [InlineData("128.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("169.254.169.254")]
    [InlineData("")]
    public void IsLoopbackHost_RefusesEveryOtherHost(string host)
    {
        Assert.False(AiEndpointGuard.IsLoopbackHost(host));
    }

    [Fact]
    public void TryValidateOllamaAddress_KeepsTheHttpSchemeOfALoopbackHost_AndTheOtherRulesOfTheGuard()
    {
        Assert.True(AiEndpointGuard.TryValidateOllamaAddress("http://localhost:11434", true, out var uri, out var reason));
        Assert.Null(reason);
        Assert.Equal("http://localhost:11434/", uri!.AbsoluteUri);

        Assert.False(AiEndpointGuard.TryValidateOllamaAddress("http://localhost:11434", false, out var refused, out var refusedReason));
        Assert.Null(refused);
        Assert.Equal(AiEndpointGuard.PlainHttpNeedsLoopback, refusedReason);

        Assert.True(AiEndpointGuard.TryValidateOllamaAddress("https://api.acme-co.example", false, out var secure, out _));
        Assert.Equal("https://api.acme-co.example/", secure!.AbsoluteUri);

        Assert.False(AiEndpointGuard.TryValidateOllamaAddress("", true, out _, out var emptyReason));
        Assert.Equal(AiEndpointGuard.NotAbsolute, emptyReason);
        Assert.False(AiEndpointGuard.TryValidateOllamaAddress(null, true, out _, out var nullReason));
        Assert.Equal(AiEndpointGuard.NotAbsolute, nullReason);
    }

    [Fact]
    public void TheOtherProviders_StillRefuseAPlainHttpLoopbackUrl()
    {
        Assert.False(AiEndpointGuard.TryValidate("http://localhost:11434", true, out _, out var reason));
        Assert.Equal(AiEndpointGuard.NotHttps, reason);

        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(
            new AiProviderConfig("openai-compatible", Model, TimeSpan.FromSeconds(30), "http://localhost:11434/v1", true, AllowedHosts: new[] { "localhost" }),
            new FakeOllama()));
        Assert.Contains(AiEndpointGuard.NotHttps, ex.Message);
    }

    // ----- No key -----

    [Fact]
    public void Create_Ollama_SendsNoCredentialOfAnyKind_EvenWhenAKeyIsPassed()
    {
        const string key = "synthetic-explicit-key-0001";
        var server = new FakeOllama().Then(Ok(ValidReply));

        AiClientFactory.Create(Config(apiKey: key), server).Complete(Request());

        var request = Assert.Single(server.Requests);
        Assert.False(HasAuthorization(request));
        Assert.DoesNotContain(request.Headers, h => h.Value.Contains(key, StringComparison.Ordinal));
        Assert.DoesNotContain(request.Headers, h => h.Value.Contains(AiClientFactory.NoKeyPlaceholder, StringComparison.Ordinal));
        Assert.DoesNotContain(key, request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheHeaderFilter_RemovesTheAuthorizationHeader_AndKeepsTheRest()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var invoker = new HttpMessageInvoker(new OllamaHeaderFilter(server));
        var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/v1/chat/completions");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer synthetic-token");
        request.Headers.TryAddWithoutValidation("User-Agent", "agent/test");

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        var seen = Assert.Single(server.Requests);
        Assert.False(HasAuthorization(seen));
        Assert.Contains(seen.Headers, h => h.Key == "User-Agent");
    }

    [Fact]
    public async Task TheHeaderFilter_RemovesAnInjectedHeader_AndKeepsTheOrdinaryOnesAndTheContentType()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var invoker = new HttpMessageInvoker(new OllamaHeaderFilter(server));
        var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost:11434/v1/chat/completions")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Injected-Header", "injected-value-31");
        request.Headers.TryAddWithoutValidation("X-Api-Key", "synthetic-key");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "agent/test");

        using var response = await invoker.SendAsync(request, CancellationToken.None);

        var seen = Assert.Single(server.Requests);
        Assert.DoesNotContain(seen.Headers, h => h.Value.Contains("injected-value-31", StringComparison.Ordinal));
        Assert.DoesNotContain(seen.Headers, h => string.Equals(h.Key, "X-Api-Key", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(seen.Headers, h => h.Key == "Accept");
        Assert.Contains(seen.Headers, h => h.Key == "User-Agent");
        Assert.Equal("application/json", seen.ContentType);
    }

    [Fact]
    public void Complete_TheRequestOfTheSdk_CarriesOnlyOrdinaryHeaders_AndTheJsonContentType()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var setBySdk = new List<string>();

        AiClientFactory.Create(Config(), server, r => setBySdk.AddRange(r.Headers.Select(h => h.Key))).Complete(Request());

        // The headers the SDK sets are recorded in front of the filter. Each is on the allow-list, apart from the bearer header of the placeholder credential and
        // the X-Stainless-* telemetry headers (language, runtime, operating system), which the filter removes on purpose. A header that a client update adds fails
        // here, so the allow-list is reviewed instead of dropping it unseen.
        static bool RemovedOnPurpose(string name) =>
            string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase) || name.StartsWith("X-Stainless-", StringComparison.OrdinalIgnoreCase);
        Assert.Contains(setBySdk, name => string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.All(setBySdk, name => Assert.True(
            OllamaHeaderFilter.IsKept(name) || RemovedOnPurpose(name),
            $"The SDK sets header '{name}', which is not on the allow-list."));

        var request = Assert.Single(server.Requests);
        Assert.All(request.Headers, h => Assert.True(OllamaHeaderFilter.IsKept(h.Key), $"Header '{h.Key}' is not on the allow-list."));
        Assert.Equal("application/json", request.ContentType);
    }

    [Fact]
    public void Complete_ARealRedirect_IsNotFollowed_ByTheHttpClientOfTheOllamaClient()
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
            // The loopback address is allowed for an Ollama server with ai.allowPrivateNetwork: true; the handler is the real one the factory creates.
            var client = AiClientFactory.Create(Config($"http://127.0.0.1:{port}", allowPrivateNetwork: true), null);

            var ex = Assert.Throws<AiProviderException>(() => client.Complete(Request()));

            Assert.Equal(302, ex.Status);
            Assert.Equal(0, Volatile.Read(ref capturedHits));
        }
        finally
        {
            listener.Close();
        }
    }

    // ----- The model -----

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("gpt-4o")]
    public void Create_WithoutAModelOfItsOwn_Throws(string model)
    {
        var ex = Assert.Throws<AiConfigurationException>(() => AiClientFactory.Create(Config(model: model), new FakeOllama()));

        Assert.Contains("ai.model", ex.Message);
    }

    // ----- Reply formats -----

    [Fact]
    public void Complete_JsonSchemaAnsweredWith400_IsRepeatedOnceAsJsonObject_AndSaysSo()
    {
        var server = new FakeOllama()
            .Then(Error(HttpStatusCode.BadRequest, "response_format of type json_schema is not supported"))
            .Then(Ok(ValidReply));

        var response = AiClientFactory.Create(Config(), server).Complete(Request(AiResponseFormat.JsonSchema));

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("json_schema", server.Requests[0].Json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("json_object", server.Requests[1].Json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.All(server.Requests, r => Assert.False(HasAuthorization(r)));
        Assert.Equal(AiResponseFormat.JsonObject, response.ResponseFormat);
        Assert.True(response.ResponseFormatFallback);
        Assert.Equal(2, response.Attempts);
    }

    [Fact]
    public void Complete_NoneSendsNoResponseFormat_AndAContextLengthErrorIsNotRepeated()
    {
        var plain = new FakeOllama().Then(Ok(ValidReply));
        AiClientFactory.Create(Config(), plain).Complete(Request(AiResponseFormat.None));
        Assert.False(Assert.Single(plain.Requests).Json.TryGetProperty("response_format", out _));

        var tooLong = new FakeOllama().Then(Error(HttpStatusCode.BadRequest, "the prompt is longer than the context length of the model"));
        var ex = Assert.Throws<AiProviderException>(() => AiClientFactory.Create(Config(), tooLong).Complete(Request(AiResponseFormat.JsonSchema)));
        Assert.Equal(400, ex.Status);
        Assert.Single(tooLong.Requests);
    }

    // ----- Configuration notes -----

    private static string? NoVariables(string name) => null;

    [Fact]
    public void GetConfigWarnings_AConfiguredLocalServer_HasNoNote_AndNeedsNoKeyVariable()
    {
        var config = new AIConfig { Enabled = true, Provider = "ollama", Deployment = Model, AllowPrivateNetwork = true };

        Assert.Empty(AiClientFactory.GetConfigWarnings(config, NoVariables));
    }

    [Fact]
    public void GetConfigWarnings_TheDefaultServerWithoutThePrivateNetworkFlag_IsOneNote_ThatNamesNoUrl()
    {
        var config = new AIConfig { Enabled = true, Provider = "ollama", Deployment = Model };

        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(config, NoVariables));

        Assert.Contains("ai.baseUrl: not allowed", warning);
        Assert.Contains("ai.allowPrivateNetwork: true", warning);
        Assert.EndsWith("AI review skipped.", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("11434", warning);
    }

    [Fact]
    public void GetConfigWarnings_WithoutAModel_IsOneNote()
    {
        var config = new AIConfig { Enabled = true, Provider = "ollama", AllowPrivateNetwork = true };

        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(config, NoVariables));

        Assert.Equal("ai.model: this provider needs a model name; AI review skipped.", warning);
    }

    [Fact]
    public void GetConfigWarnings_ARemoteHostWithoutTheList_IsOneNote()
    {
        var config = new AIConfig { Enabled = true, Provider = "ollama", Deployment = Model, BaseUrl = "https://ollama.acme-co.example" };

        var warning = Assert.Single(AiClientFactory.GetConfigWarnings(config, NoVariables));

        Assert.Contains(AiEndpointGuard.NoAllowList, warning);
        Assert.DoesNotContain("acme-co", warning);
    }

    // ----- Governance -----

    [Fact]
    public void CheckHost_Ollama_NeedsNoListForALoopbackHost_AndTheExactHostForAnyOther()
    {
        // The default server of this machine: a non-empty list must name localhost.
        Assert.Null(AiGovernance.CheckHost("ollama", null, true, []));
        Assert.Null(AiGovernance.CheckHost("ollama", " ", true, ["localhost"]));
        Assert.Equal(AiAuditReasons.HostNotAllowed, AiGovernance.CheckHost("ollama", null, true, ["api.acme-co.example"])?.Reason);

        // An explicit loopback URL: no list needed; a non-empty list must name the host.
        Assert.Null(AiGovernance.CheckHost("ollama", "http://localhost:11434", true, []));
        Assert.Null(AiGovernance.CheckHost("ollama", "http://127.0.0.1:11434", true, ["127.0.0.1"]));
        Assert.Equal(AiAuditReasons.HostNotAllowed, AiGovernance.CheckHost("ollama", "http://127.0.0.1:11434", true, ["localhost"])?.Reason);

        // Any other host needs the list, and its exact name in it.
        Assert.Equal(AiAuditReasons.HostNotAllowed, AiGovernance.CheckHost("ollama", "https://ollama.acme-co.example", false, [])?.Reason);
        Assert.Equal(AiAuditReasons.HostNotAllowed, AiGovernance.CheckHost("ollama", "https://ollama.acme-co.example", false, ["other.acme-co.example"])?.Reason);
        Assert.Null(AiGovernance.CheckHost("ollama", "https://ollama.acme-co.example", false, ["OLLAMA.acme-co.example"]));

        // A URL the guard refuses for another reason is the factory's note, not a host refusal.
        Assert.Null(AiGovernance.CheckHost("ollama", "http://localhost:11434", false, ["other.acme-co.example"]));
        Assert.Null(AiGovernance.CheckHost("ollama", "http://ollama.acme-co.example", true, []));
    }

    private sealed class FailingClient : IAiChatClient
    {
        private readonly int _status;

        public FailingClient(string provider, int status)
        {
            Provider = provider;
            _status = status;
        }

        public string Provider { get; }

        public int Calls { get; private set; }

        public AiChatResponse Complete(string model, string systemPrompt, string userMessage, int maxOutputTokens) =>
            throw new NotSupportedException("The plugin sends an AiChatRequest.");

        public AiChatResponse Complete(AiChatRequest request)
        {
            Calls++;
            throw new AiProviderException(_status, 1);
        }
    }

    private static ReviewContext Context() => new() { RepoRoot = ".", UnifiedDiff = Diff };

    private static AiCallRecord Review(AIConfig config, IAiChatClient primary, string model, FakeOllama server, out IReadOnlyList<Finding> findings)
    {
        var context = Context();
        IAiChatClient Build(AiProviderConfig c) => AiClientFactory.Create(c, server);
        findings = new AICodeReviewPlugin(Build).Review(context, config, model, [], primary);
        return Assert.IsType<AiCallRecord>(context.AiAudit.Call);
    }

    [Theory]
    [InlineData("provider-not-allowed", "openai", "example-model*")]
    [InlineData("model-not-allowed", "ollama", "other-model*")]
    public void Review_OllamaOutsideTheAllowLists_MakesNoCall_AndBuildsNoClient(string reason, string allowedProvider, string allowedModel)
    {
        var server = new FakeOllama();
        var primary = new FailingClient("ollama", 500);
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "ollama",
            Deployment = Model,
            AllowPrivateNetwork = true,
            AllowedProviders = [allowedProvider],
            AllowedModels = [allowedModel]
        };

        var record = Review(config, primary, Model, server, out var findings);

        Assert.Empty(findings);
        Assert.Equal(AiAuditStatus.Skipped, record.Status);
        Assert.Equal(reason, record.Reason);
        Assert.Equal(0, primary.Calls);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void Review_OllamaAsTheFallbackOfAHostedProvider_ServesWhenTheFirstFails_WithNoAuthorizationHeader()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var primary = new FailingClient("openai", 503);
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            AllowPrivateNetwork = true,
            AllowedProviders = ["openai", "ollama"],
            AllowedModels = ["gpt-*", "example-model*"],
            AllowedHosts = ["api.openai.com", "localhost"],
            Fallback = [new AiFallbackEntry("ollama", Model)]
        };

        var record = Review(config, primary, "gpt-test", server, out var findings);

        Assert.Single(findings);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal("ollama", record.Provider);
        Assert.Equal(Model, record.Model);
        Assert.Equal(new[] { "http-503", "completed" }, record.Chain!.Select(c => c.Outcome).ToArray());
        Assert.Equal(1, primary.Calls);
        var request = Assert.Single(server.Requests);
        Assert.Equal("http://localhost:11434/v1/chat/completions", request.Uri.AbsoluteUri);
        Assert.False(HasAuthorization(request));
    }

    [Fact]
    public void Review_OllamaAsAFallback_IsRefusedWhenTheHostListLeavesLocalhostOut_AndWhenTheModelIsNotListed()
    {
        var unlistedHost = new FakeOllama();
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            AllowPrivateNetwork = true,
            AllowedHosts = ["api.openai.com"],
            Fallback = [new AiFallbackEntry("ollama", Model)]
        };

        var hostRecord = Review(config, new FailingClient("openai", 503), "gpt-test", unlistedHost, out _);

        Assert.Equal(AiAuditStatus.Failed, hostRecord.Status);
        Assert.Equal(new[] { "http-503", "host-not-allowed" }, hostRecord.Chain!.Select(c => c.Outcome).ToArray());
        Assert.Empty(unlistedHost.Requests);

        var unlistedModel = new FakeOllama();
        var modelRecord = Review(config with { AllowedHosts = [], AllowedModels = ["gpt-*"] }, new FailingClient("openai", 503), "gpt-test", unlistedModel, out _);

        Assert.Equal(AiAuditStatus.Failed, modelRecord.Status);
        Assert.Equal(new[] { "http-503", "model-not-allowed" }, modelRecord.Chain!.Select(c => c.Outcome).ToArray());
        Assert.Empty(unlistedModel.Requests);
    }

    [Fact]
    public void Review_OllamaAsAFallback_WithoutThePrivateNetworkFlag_IsNotConfigured_AndNeverCalled()
    {
        var server = new FakeOllama();
        var config = new AIConfig
        {
            Enabled = true,
            Provider = "openai",
            Fallback = [new AiFallbackEntry("ollama", Model)]
        };

        var record = Review(config, new FailingClient("openai", 503), "gpt-test", server, out _);

        Assert.Equal(AiAuditStatus.Failed, record.Status);
        Assert.Equal("http-503", record.Reason);
        Assert.Equal(new[] { "http-503", "not-configured" }, record.Chain!.Select(c => c.Outcome).ToArray());
        Assert.Empty(server.Requests);
    }

    [Fact]
    public void Review_OllamaAsThePrimaryProvider_ReadsTheFindings_AndRecordsTheProviderLabel()
    {
        var server = new FakeOllama().Then(Ok(ValidReply));
        var config = new AIConfig { Enabled = true, Provider = "ollama", Deployment = Model, AllowPrivateNetwork = true };
        var primary = AiClientFactory.Create(Config(), server);

        var record = Review(config, primary, Model, new FakeOllama(), out var findings);

        var finding = Assert.Single(findings);
        Assert.Equal("src/a.cs", finding.File);
        Assert.Equal(AiAuditStatus.Completed, record.Status);
        Assert.Equal("ollama", record.Provider);
        Assert.Equal(Model, record.Model);
        Assert.Equal("json-object", record.ResponseFormat);
        Assert.Null(record.Chain);
    }
}
