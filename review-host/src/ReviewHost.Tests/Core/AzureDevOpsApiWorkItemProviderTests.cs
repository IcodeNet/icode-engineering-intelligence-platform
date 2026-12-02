// Tests for Azure DevOps work item context provider.

using System.Net;
using System.Text;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class AzureDevOpsApiWorkItemProviderTests
{
    [Fact]
    public async Task GetContextAsync_EmptyIds_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var cred = new AzureDevOpsCredential(useBearer: false, "test-pat");
        var result = await provider.GetContextAsync([], "org", "proj", cred);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetContextAsync_NullCredential_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var result = await provider.GetContextAsync([123], "org", "proj", null);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetContextAsync_EmptyOrg_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var cred = new AzureDevOpsCredential(useBearer: false, "test-pat");
        var result = await provider.GetContextAsync([123], "", "proj", cred);
        Assert.Null(result);
    }

    [Fact]
    public async Task GetContextAsync_EmptyProject_ReturnsNull()
    {
        var provider = new AzureDevOpsApiWorkItemProvider();
        var cred = new AzureDevOpsCredential(useBearer: false, "test-pat");
        var result = await provider.GetContextAsync([123], "org", "", cred);
        Assert.Null(result);
    }

    private const string Pat = "pat-0123456789abcdefghij";

    /// <summary>An in-process handler: records each request and answers from a function, so no network is used.</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task GetContextAsync_WithAPat_SendsBasicAuth_AndReturnsTheWorkItemAndItsComments()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/comments", StringComparison.Ordinal))
                return Json("{\"comments\":[{\"text\":\"Needs a retry\",\"createdDate\":\"2026-01-02T03:04:05Z\",\"createdBy\":{\"displayName\":\"A. Tester\"}}]}");
            return Json("{\"id\":42,\"fields\":{\"System.Title\":\"Retry failed orders\",\"System.State\":\"Active\",\"System.WorkItemType\":\"Bug\",\"System.Description\":\"Orders fail once.\"}}");
        });
        var provider = new AzureDevOpsApiWorkItemProvider(new HttpClient(handler));
        var credential = new AzureDevOpsCredential(useBearer: false, Pat);

        var summary = await provider.GetContextAsync([42], "acme-co", "acme-orders", credential);

        Assert.NotNull(summary);
        var primary = Assert.Single(summary!.Primary);
        Assert.Equal("Retry failed orders", primary.Title);
        Assert.Equal("Needs a retry", Assert.Single(summary.RecentComments).TextSnippet);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal("Basic", r.Headers.Authorization?.Scheme);
            Assert.Equal(Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + Pat)), r.Headers.Authorization?.Parameter);
            Assert.Equal("dev.azure.com", r.RequestUri!.Host);
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GetContextAsync_AnHttpFailure_ReturnsNull_AndCarriesNoCredential(HttpStatusCode status)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status) { ReasonPhrase = "denied" });
        var provider = new AzureDevOpsApiWorkItemProvider(new HttpClient(handler));
        var credential = new AzureDevOpsCredential(useBearer: false, Pat);

        var summary = await provider.GetContextAsync([42], "acme-co", "acme-orders", credential);

        Assert.Null(summary);
        Assert.NotEmpty(handler.Requests);
    }

    [Fact]
    public async Task GetContextAsync_ATransportFailure_ReturnsNull_AndDoesNotThrow()
    {
        var provider = new AzureDevOpsApiWorkItemProvider(new HttpClient(new ThrowingHandler()));
        var credential = new AzureDevOpsCredential(useBearer: false, Pat);

        var summary = await provider.GetContextAsync([42], "acme-co", "acme-orders", credential);

        Assert.Null(summary);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    [Fact]
    public void Credential_ToStringAndInterpolation_NeverShowTheToken()
    {
        var pat = new AzureDevOpsCredential(useBearer: false, Pat);
        var bearer = new AzureDevOpsCredential(useBearer: true, Pat);
        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + Pat));

        foreach (var text in new[] { pat.ToString(), $"{pat}", bearer.ToString(), $"credential: {bearer}" })
        {
            Assert.DoesNotContain(Pat, text);
            Assert.DoesNotContain(basic, text);
        }
    }

    [Fact]
    public async Task GetContextAsync_TheRequestUrlHoldsNoCredential()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var provider = new AzureDevOpsApiWorkItemProvider(new HttpClient(handler));
        var credential = new AzureDevOpsCredential(useBearer: false, Pat);

        await provider.GetContextAsync([42], "acme-co", "acme-orders", credential);

        Assert.All(handler.Requests, r => Assert.DoesNotContain(Pat, r.RequestUri!.ToString()));
    }
}
