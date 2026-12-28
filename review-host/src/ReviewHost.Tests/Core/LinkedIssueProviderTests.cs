using System.Net;
using System.Text;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The linked issue reads of the host: the closing reference parser, the GitHub issue provider against an in-process HTTP handler (no network) for every
/// HTTP status, the close reasons, the 2 MB answer cap and the token, and the lookup runner with its cap of 5 issues, the allowed repositories, the reason codes
/// and the time limit.
/// </summary>
public class LinkedIssueProviderTests
{
    private const string Repo = "acme-co/acme-orders-web";
    private const string RunTokenValue = "synthetic-run-token-for-tests";
    private const string OtherTokenValue = "synthetic-other-token-for-tests";

    private static readonly GitHubIssueTokens RunOnly = new(GitHubIssueToken.From(RunTokenValue), null);
    private static readonly GitHubIssueTokens Both = new(GitHubIssueToken.From(RunTokenValue), GitHubIssueToken.From(OtherTokenValue));
    private static readonly PrLinkedIssueRule Rule = new() { Enabled = true };

    /// <summary>An in-process handler: records each request and answers from a function, so no network is used.</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : this((r, _) => Task.FromResult(respond(r)))
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Status(int status, string? body = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        if (body != null)
            response.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return response;
    }

    private static string IssueJson(string state, string? stateReason, bool pullRequest = false, params string[] labels)
    {
        var reason = stateReason == null ? "null" : $"\"{stateReason}\"";
        var pr = pullRequest ? ", \"pull_request\": {\"url\": \"https://api.github.com/repos/acme-co/acme-orders-web/pulls/12\"}" : "";
        var labelJson = string.Join(", ", labels.Select(l => $"{{\"name\": \"{l}\"}}"));
        return $"{{\"number\": 12, \"title\": \"Synthetic title\", \"body\": \"Synthetic body\", \"state\": \"{state}\", \"state_reason\": {reason}, \"labels\": [{labelJson}]{pr}}}";
    }

    private static async Task<GitHubIssueAnswer> Read(StubHandler handler, string? apiBase = null)
    {
        using var provider = new GitHubIssueProvider(handler, apiBase);
        return await provider.GetIssueAsync("acme-co", "acme-orders-web", 12, GitHubIssueToken.From(RunTokenValue)!, CancellationToken.None);
    }

    // --- Parser ---

    [Theory]
    [InlineData("Closes #12", null, 12)]
    [InlineData("closes #12", null, 12)]
    [InlineData("CLOSED #12", null, 12)]
    [InlineData("close #12", null, 12)]
    [InlineData("Fix #12", null, 12)]
    [InlineData("Fixes: #12", null, 12)]
    [InlineData("fixed #12.", null, 12)]
    [InlineData("Resolve #12", null, 12)]
    [InlineData("resolves #12", null, 12)]
    [InlineData("Resolved #12", null, 12)]
    [InlineData("Closes acme-co/acme-billing#7", "acme-co/acme-billing", 7)]
    [InlineData("Fixes https://github.com/acme-co/acme-billing/issues/7", "acme-co/acme-billing", 7)]
    public void Parser_ReadsEveryClosingForm(string text, string? repository, int number)
    {
        var reference = Assert.Single(LinkedIssueReferenceParser.Parse(text, Repo));
        Assert.Equal(repository, reference.Repository);
        Assert.Equal(number, reference.Number);
    }

    [Theory]
    [InlineData("See #12")]
    [InlineData("Related to #12 and acme-co/acme-billing#7")]
    [InlineData("Closes AB#12")]
    [InlineData("Discloses #12")]
    [InlineData("Closes #12abc")]
    [InlineData("Fixes https://github.com/acme-co/acme-billing/pull/7")]
    [InlineData("Closes #0")]
    [InlineData("")]
    public void Parser_IgnoresMentionsAndOtherForms(string text)
    {
        Assert.Empty(LinkedIssueReferenceParser.Parse(text, Repo));
    }

    [Theory]
    // Only the ASCII digits 0 to 9 make an issue number. In .NET, \d also matches other scripts' digits, such as the Arabic-Indic one and two
    // (U+0661, U+0662), the fullwidth one and two (U+FF11, U+FF12) and the Devanagari one (U+0967); these are ignored, without an exception.
    [InlineData("Fixes #\u0661\u0662")]
    [InlineData("Fixes #\uFF11\uFF12")]
    [InlineData("Closes #\u0967")]
    [InlineData("Fixes #1\u0662")]
    [InlineData("#1\u0662")]
    [InlineData("Closes acme-co/acme-billing#1\u0662")]
    [InlineData("Fixes https://github.com/acme-co/acme-billing/issues/1\u0662")]
    [InlineData("Fixes https://github.com/acme-co/acme-billing/issues/7#issuecomment-1\u0662")]
    [InlineData("Closes acme-co/acme-billing#\u0661\u0662")]
    [InlineData("Fixes https://github.com/acme-co/acme-billing/issues/\u0661\u0662")]
    [InlineData("Fixes https://github.com/acme-co/acme-billing/issues/7#issuecomment-\u0661\u0662")]
    // A number of more than 9 digits is too long to be an issue number, so it is ignored, including one past the largest int (2147483647).
    [InlineData("Fixes #99999999999")]
    [InlineData("Fixes #2147483648")]
    [InlineData("Fixes #0000000001")]
    [InlineData("Closes acme-co/acme-billing#99999999999")]
    [InlineData("Fixes https://github.com/acme-co/acme-billing/issues/99999999999")]
    public void Parser_NonAsciiOrTooLongNumbers_AreIgnored(string text)
    {
        Assert.Empty(LinkedIssueReferenceParser.Parse(text, Repo));
    }

    [Fact]
    public void Parser_MixedDigitNumber_IsIgnoredButTheAsciiNumberIsRead()
    {
        Assert.Empty(LinkedIssueReferenceParser.Parse("Fixes #1\u0662", Repo));
        var reference = Assert.Single(LinkedIssueReferenceParser.Parse("Fixes #1", Repo));
        Assert.Equal(1, reference.Number);
    }

    [Fact]
    public void Parser_NonAsciiAndTooLongNumbers_LeaveTheNormalReferences()
    {
        var references = LinkedIssueReferenceParser.Parse("Fixes #\u0661\u0662, fixes #99999999999, closes #7 and resolves #999999999", Repo);
        Assert.Equal([7, 999999999], references.Select(r => r.Number));
    }

    [Theory]
    // A repository named ".." would make the API path climb a level, so it is not a reference at all.
    [InlineData("Closes acme-co/..#1")]
    [InlineData("Closes acme-co/.#1")]
    // A percent sign is not allowed in a repository name, so an encoded slash cannot smuggle a path segment in.
    [InlineData("Closes acme-co/a%2F..#1")]
    [InlineData("Fixes https://github.com/acme-co/a%2F../issues/1")]
    // A ".." segment in an issue URL is not a reference, in the repository place or the organisation place.
    [InlineData("Fixes https://github.com/acme-co/../issues/1")]
    [InlineData("Fixes https://github.com/../acme-co/issues/1")]
    // An issue URL on another host than the run's GitHub server is not a reference.
    [InlineData("Fixes https://evil.example/acme-co/acme-billing/issues/7")]
    [InlineData("Fixes https://github.com.evil.example/acme-co/acme-billing/issues/7")]
    [InlineData("Fixes https://token@github.com/acme-co/acme-billing/issues/7")]
    // A host with a look-alike letter is not read: the Turkish dotless i (U+0131) in place of i.
    [InlineData("Fixes https://g\u0131thub.com/acme-co/acme-billing/issues/7")]
    // A trailing dot names the same host in DNS, but the text is not the server's host, so it is not read.
    [InlineData("Fixes https://github.com./acme-co/acme-billing/issues/7")]
    public void Parser_HostileReferences_AreNotReferences(string text)
    {
        Assert.Empty(LinkedIssueReferenceParser.Parse(text, Repo));
    }

    [Theory]
    // A link to a comment of the issue still names the issue, so the reference is issue 7.
    [InlineData("Fixes https://github.com/acme-co/acme-billing/issues/7#issuecomment-123456")]
    // The host is compared without regard to case.
    [InlineData("Fixes https://GitHub.com/acme-co/acme-billing/issues/7")]
    public void Parser_IssueUrlForms_NameTheIssue(string text)
    {
        var reference = Assert.Single(LinkedIssueReferenceParser.Parse(text, Repo));
        Assert.Equal("acme-co/acme-billing", reference.Repository);
        Assert.Equal(7, reference.Number);
    }

    [Theory]
    // The Kelvin sign (U+212A) in place of the k of the server's host: some case-folding rules map it to k, but it is not ASCII, so it is not read.
    [InlineData("Fixes https://ghe.\u212Ait.example/acme-co/acme-billing/issues/7")]
    // A host with an underscore, or an IPv6 address in square brackets, is not read.
    [InlineData("Fixes https://ghe_kit.example/acme-co/acme-billing/issues/7")]
    [InlineData("Fixes https://[::1]/acme-co/acme-billing/issues/7")]
    public void Parser_OnAServerWithAK_ReadsOnlyItsAsciiHost(string text)
    {
        const string server = "https://ghe.kit.example";
        Assert.Empty(LinkedIssueReferenceParser.Parse(text, Repo, server));
        var reference = Assert.Single(LinkedIssueReferenceParser.Parse("Fixes https://GHE.KIT.example/acme-co/acme-billing/issues/7", Repo, server));
        Assert.Equal(7, reference.Number);
    }

    [Fact]
    public void Parser_OnGitHubEnterpriseServer_ReadsOnlyUrlsOfItsHost()
    {
        const string server = "https://GHE.acme-co.example";
        var refs = LinkedIssueReferenceParser.Parse(
            "Fixes https://ghe.acme-co.example/acme-co/acme-billing/issues/7\nFixes https://github.com/acme-co/acme-billing/issues/8", Repo, server);
        var reference = Assert.Single(refs);
        Assert.Equal(7, reference.Number);
    }

    [Fact]
    public void Parser_KeepsTheOrder_AndCountsAReferenceOnce()
    {
        var refs = LinkedIssueReferenceParser.Parse("Fixes #3\nCloses acme-co/acme-orders-web#3, closes #1 and resolves acme-co/acme-billing#9", Repo);
        Assert.Equal(new[] { "#3", "#1", "acme-co/acme-billing#9" }, refs.Select(r => r.Repository == null ? $"#{r.Number}" : $"{r.Repository}#{r.Number}"));
    }

    [Fact]
    public void ReferenceText_LeavesOutHtmlComments()
    {
        var text = LinkedIssueLookupRunner.ReferenceText("feat: add the export", "Adds the export.\n<!-- Closes #99 -->\nCloses #4");
        var reference = Assert.Single(LinkedIssueReferenceParser.Parse(text, Repo));
        Assert.Equal(4, reference.Number);
    }

    // --- Provider: HTTP statuses ---

    [Fact]
    public async Task Provider_200_ReadsState_Reason_Labels_AndPullRequest()
    {
        var answer = await Read(new StubHandler(_ => Status(200, IssueJson("open", "reopened", false, "ready", "backend"))));
        Assert.Equal(GitHubIssueAnswerKind.Issue, answer.Kind);
        Assert.True(answer.Issue!.IsOpen);
        Assert.Equal("reopened", answer.Issue.StateReason);
        Assert.False(answer.Issue.IsPullRequest);
        Assert.Equal(new[] { "ready", "backend" }, answer.Issue.Labels);

        var pr = await Read(new StubHandler(_ => Status(200, IssueJson("open", null, true))));
        Assert.True(pr.Issue!.IsPullRequest);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("not_planned")]
    [InlineData("duplicate")]
    [InlineData(null)]
    public void Provider_KeepsTheCloseReasonAsItCame(string? stateReason)
    {
        var facts = GitHubIssueProvider.ParseIssue(Encoding.UTF8.GetBytes(IssueJson("closed", stateReason)));
        Assert.NotNull(facts);
        Assert.False(facts.IsOpen);
        Assert.Equal(stateReason, facts.StateReason);
    }

    [Fact]
    public void Provider_AnswerWithoutStateReason_IsReasonNull()
    {
        var facts = GitHubIssueProvider.ParseIssue(Encoding.UTF8.GetBytes("{\"state\": \"closed\", \"labels\": [\"ready\"]}"));
        Assert.NotNull(facts);
        Assert.Null(facts.StateReason);
        Assert.Equal(new[] { "ready" }, facts.Labels);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"state\": \"locked\"}")]
    [InlineData("{\"title\": \"no state\"}")]
    public void Provider_BodyThatIsNotAnIssue_IsNull(string body)
    {
        Assert.Null(GitHubIssueProvider.ParseIssue(Encoding.UTF8.GetBytes(body)));
    }

    [Theory]
    [InlineData(301, GitHubIssueAnswerKind.Moved)]
    [InlineData(404, GitHubIssueAnswerKind.NotFound)]
    [InlineData(410, GitHubIssueAnswerKind.Gone)]
    [InlineData(429, GitHubIssueAnswerKind.RateLimited)]
    [InlineData(401, GitHubIssueAnswerKind.NoAccess)]
    [InlineData(403, GitHubIssueAnswerKind.NoAccess)]
    [InlineData(500, GitHubIssueAnswerKind.Unavailable)]
    [InlineData(502, GitHubIssueAnswerKind.Unavailable)]
    [InlineData(503, GitHubIssueAnswerKind.Unavailable)]
    [InlineData(422, GitHubIssueAnswerKind.Unavailable)]
    [InlineData(302, GitHubIssueAnswerKind.Unavailable)]
    public async Task Provider_MapsEveryStatus(int status, GitHubIssueAnswerKind expected)
    {
        var answer = await Read(new StubHandler(_ => Status(status, "{}")));
        Assert.Equal(expected, answer.Kind);
        Assert.Null(answer.Issue);
    }

    [Fact]
    public void Provider_TheHandlerOfARun_DoesNotFollowRedirects()
    {
        // The provider built without a handler (as Program.cs builds it) uses this one, so a 301 (moved permanently) reaches the check as a 301.
        using var handler = GitHubIssueProvider.CreateDefaultHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task Provider_A301WithALocation_IsMoved_AndIsReadOnce()
    {
        var handler = new StubHandler(_ =>
        {
            var moved = Status(301);
            moved.Headers.Location = new Uri("https://api.github.com/repositories/1/issues/12");
            return moved;
        });
        var answer = await Read(handler);
        Assert.Equal(GitHubIssueAnswerKind.Moved, answer.Kind);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Provider_403WithRateLimitHeaders_IsRateLimited()
    {
        var remaining = await Read(new StubHandler(_ =>
        {
            var r = Status(403, "{}");
            r.Headers.Add("x-ratelimit-remaining", "0");
            return r;
        }));
        Assert.Equal(GitHubIssueAnswerKind.RateLimited, remaining.Kind);

        var retry = await Read(new StubHandler(_ =>
        {
            var r = Status(403, "{}");
            r.Headers.Add("Retry-After", "60");
            return r;
        }));
        Assert.Equal(GitHubIssueAnswerKind.RateLimited, retry.Kind);

        var left = await Read(new StubHandler(_ =>
        {
            var r = Status(403, "{}");
            r.Headers.Add("x-ratelimit-remaining", "41");
            return r;
        }));
        Assert.Equal(GitHubIssueAnswerKind.NoAccess, left.Kind);
    }

    [Fact]
    public async Task Provider_NetworkFailure_IsUnavailable()
    {
        var answer = await Read(new StubHandler((_, _) => throw new HttpRequestException("connection refused")));
        Assert.Equal(GitHubIssueAnswerKind.Unavailable, answer.Kind);
    }

    [Fact]
    public async Task Provider_AnswerOverTheCap_IsNotRead()
    {
        var padding = new string('x', 300);
        var big = IssueJson("open", null).Replace("Synthetic body", padding, StringComparison.Ordinal);
        using var provider = new GitHubIssueProvider(new StubHandler(_ => Status(200, big)), maxResponseBytes: 200);
        var answer = await provider.GetIssueAsync("acme-co", "acme-orders-web", 12, GitHubIssueToken.From(RunTokenValue)!, CancellationToken.None);
        Assert.Equal(GitHubIssueAnswerKind.Unavailable, answer.Kind);

        // Without a Content-Length header the stream is still cut at the cap.
        using var streamed = new GitHubIssueProvider(new StubHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(big))) };
            r.Content.Headers.ContentLength = null;
            return r;
        }), maxResponseBytes: 200);
        var cut = await streamed.GetIssueAsync("acme-co", "acme-orders-web", 12, GitHubIssueToken.From(RunTokenValue)!, CancellationToken.None);
        Assert.Equal(GitHubIssueAnswerKind.Unavailable, cut.Kind);

        Assert.Equal(2 * 1024 * 1024, PrHygieneLimits.MaxIssueResponseBytes);
    }

    [Fact]
    public async Task Provider_CallsOnlyTheIssueEndpoint_WithTheTokenInTheAuthorizationHeaderOnly()
    {
        var handler = new StubHandler(_ => Status(200, IssueJson("open", null)));
        await Read(handler);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.github.com/repos/acme-co/acme-orders-web/issues/12", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal(RunTokenValue, request.Headers.Authorization.Parameter);
        Assert.DoesNotContain(RunTokenValue, request.RequestUri.ToString(), StringComparison.Ordinal);
        foreach (var header in request.Headers.Where(h => h.Key != "Authorization"))
            Assert.DoesNotContain(header.Value, v => v.Contains(RunTokenValue, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Provider_UsesTheApiBaseUrlOfTheRun_ForGitHubEnterpriseServer()
    {
        var handler = new StubHandler(_ => Status(200, IssueJson("open", null)));
        await Read(handler, "https://ghe.acme-co.example/api/v3/");
        Assert.Equal("https://ghe.acme-co.example/api/v3/repos/acme-co/acme-orders-web/issues/12", handler.Requests[0].RequestUri!.ToString());

        using var unset = new GitHubIssueProvider(handler, null);
        Assert.Equal(GitHubIssueProvider.DefaultApiBaseUrl, unset.ApiBaseUrl);
    }

    [Theory]
    [InlineData("http://ghe.acme-co.example/api/v3")]
    [InlineData("not a url")]
    [InlineData("ftp://ghe.acme-co.example/api/v3")]
    [InlineData("/api/v3")]
    public async Task Provider_AnApiUrlThatIsNotHttps_SendsNothing_AndIsUnavailable(string apiBase)
    {
        // The token must never travel unencrypted, so only an https GITHUB_API_URL is used.
        var handler = new StubHandler(_ => Status(200, IssueJson("open", null)));
        using var provider = new GitHubIssueProvider(handler, apiBase);
        Assert.Null(provider.ApiBaseUrl);
        var answer = await provider.GetIssueAsync("acme-co", "acme-orders-web", 12, GitHubIssueToken.From(RunTokenValue)!, CancellationToken.None);
        Assert.Equal(GitHubIssueAnswerKind.Unavailable, answer.Kind);
        Assert.Empty(handler.Requests);

        var check = Assert.Single((await Run("Closes #12", provider, RunOnly)).References);
        Assert.Equal(LinkedIssueStatus.NotChecked, check.Status);
        Assert.Equal(LinkedIssueReasons.ApiUnavailable, check.ReasonCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Tokens_PrintNoValue()
    {
        Assert.DoesNotContain(RunTokenValue, GitHubIssueToken.From(RunTokenValue)!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(RunTokenValue, Both.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(OtherTokenValue, Both.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(RunTokenValue, $"{Both.RunToken}", StringComparison.Ordinal);
        Assert.Null(GitHubIssueToken.From("  "));
    }

    // --- Runner ---

    private static Task<LinkedIssueLookup> Run(string body, IGitHubIssueReader? reader, GitHubIssueTokens tokens, PrLinkedIssueRule? rule = null, TimeSpan? limit = null) =>
        LinkedIssueLookupRunner.RunAsync(rule ?? Rule, "feat: add the order export", body, Repo, reader, tokens, limit);

    [Fact]
    public async Task Runner_ReadsAtMostFiveIssues_AndCountsTheRest()
    {
        var handler = new StubHandler(_ => Status(200, IssueJson("open", null)));
        using var provider = new GitHubIssueProvider(handler);
        var lookup = await Run("Closes #1, closes #2, closes #3, closes #4, closes #5, closes #6, closes #7", provider, RunOnly);
        Assert.Equal(5, lookup.References.Count);
        Assert.Equal(2, lookup.ReferencesBeyondCap);
        Assert.Equal(7, lookup.TotalReferences);
        Assert.Equal(5, handler.Requests.Count);
        Assert.True(lookup.AnyUndecided);
        Assert.Equal(5, PrHygieneLimits.MaxLinkedIssues);
    }

    [Fact]
    public async Task Runner_DoesNotAskAboutARepositoryThePolicyDoesNotAllow()
    {
        var handler = new StubHandler(_ => Status(200, IssueJson("open", null)));
        using var provider = new GitHubIssueProvider(handler);
        var lookup = await Run("Closes acme-co/acme-billing#7", provider, Both);
        var check = Assert.Single(lookup.References);
        Assert.Equal(LinkedIssueStatus.OutsideAllowedRepositories, check.Status);
        Assert.Equal("acme-co/acme-billing#7", check.Reference);
        Assert.Empty(handler.Requests);

        var allowed = await Run("Closes ACME-CO/acme-billing#7", provider, Both, Rule with { AllowedRepositories = new[] { "acme-co/acme-billing" } });
        Assert.Equal(LinkedIssueStatus.Read, Assert.Single(allowed.References).Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Runner_UsesTheRunTokenHere_AndTheIssuesTokenElsewhere()
    {
        var handler = new StubHandler(_ => Status(200, IssueJson("open", null)));
        using var provider = new GitHubIssueProvider(handler);
        var rule = Rule with { AllowedRepositories = new[] { "acme-co/acme-billing" } };
        await Run("Closes #1\nCloses acme-co/acme-billing#7", provider, Both, rule);
        Assert.Equal(RunTokenValue, handler.Requests[0].Headers.Authorization!.Parameter);
        Assert.Equal(OtherTokenValue, handler.Requests[1].Headers.Authorization!.Parameter);

        await Run("Closes acme-co/acme-billing#7", provider, RunOnly, rule);
        Assert.Equal(RunTokenValue, handler.Requests[2].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Runner_404_IsNotFoundHere_AndNoAccessInAnotherRepositoryWithoutTheIssuesToken()
    {
        using var provider = new GitHubIssueProvider(new StubHandler(_ => Status(404, "{}")));
        var rule = Rule with { AllowedRepositories = new[] { "acme-co/acme-billing" } };

        var here = await Run("Closes #1", provider, RunOnly, rule);
        Assert.Equal(LinkedIssueStatus.NotFound, Assert.Single(here.References).Status);

        var elsewhere = await Run("Closes acme-co/acme-billing#7", provider, RunOnly, rule);
        var check = Assert.Single(elsewhere.References);
        Assert.Equal(LinkedIssueStatus.NotChecked, check.Status);
        Assert.Equal(LinkedIssueReasons.NoAccess, check.ReasonCode);

        var withToken = await Run("Closes acme-co/acme-billing#7", provider, Both, rule);
        Assert.Equal(LinkedIssueStatus.NotFound, Assert.Single(withToken.References).Status);
    }

    [Theory]
    [InlineData(301, LinkedIssueStatus.Moved, null)]
    [InlineData(410, LinkedIssueStatus.Disabled, null)]
    [InlineData(429, LinkedIssueStatus.NotChecked, LinkedIssueReasons.RateLimited)]
    [InlineData(403, LinkedIssueStatus.NotChecked, LinkedIssueReasons.NoAccess)]
    [InlineData(500, LinkedIssueStatus.NotChecked, LinkedIssueReasons.ApiUnavailable)]
    [InlineData(503, LinkedIssueStatus.NotChecked, LinkedIssueReasons.ApiUnavailable)]
    public async Task Runner_MapsEachAnswer(int status, LinkedIssueStatus expected, string? reason)
    {
        using var provider = new GitHubIssueProvider(new StubHandler(_ => Status(status, "{}")));
        var check = Assert.Single((await Run("Fixes #12", provider, RunOnly)).References);
        Assert.Equal(expected, check.Status);
        Assert.Equal(reason, check.ReasonCode);
        Assert.Equal("#12", check.Reference);
        Assert.True(check.InThisRepository);
    }

    [Fact]
    public async Task Runner_WithoutAToken_IsNoToken_AndMakesNoCall()
    {
        var handler = new StubHandler(_ => Status(200, IssueJson("open", null)));
        using var provider = new GitHubIssueProvider(handler);
        var check = Assert.Single((await Run("Fixes #12", provider, new GitHubIssueTokens(null, null))).References);
        Assert.Equal(LinkedIssueReasons.NoToken, check.ReasonCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Runner_TimeLimit_CancelsTheRead_AndMarksTheRestAsTimeout()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Status(200, IssueJson("open", null));
        });
        using var provider = new GitHubIssueProvider(handler);
        var started = DateTime.UtcNow;
        var lookup = await Run("Closes #1\nCloses #2", provider, RunOnly, limit: TimeSpan.FromMilliseconds(200));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.All(lookup.References, r => Assert.Equal(LinkedIssueReasons.Timeout, r.ReasonCode));
        Assert.Single(handler.Requests);
        Assert.Equal(10, PrHygieneLimits.LinkedIssueTimeLimitSeconds);
    }

    [Fact]
    public async Task Runner_Result_HoldsNoTokenAndNoIssueText()
    {
        using var provider = new GitHubIssueProvider(new StubHandler(_ => Status(200, IssueJson("closed", "not_planned", false, "ready"))));
        var lookup = await Run("Closes #12", provider, Both);
        var json = JsonSerializer.Serialize(lookup);
        Assert.DoesNotContain(RunTokenValue, json, StringComparison.Ordinal);
        Assert.DoesNotContain(OtherTokenValue, json, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic title", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic body", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Unread_TreatsThisRepositoryInAnyCase_AsThisRepository()
    {
        var lookup = LinkedIssueLookupRunner.Unread("feat: export", "Closes ACME-CO/Acme-Orders-Web#1 and closes acme-co/acme-billing#2", Repo);
        Assert.Equal(new[] { ("#1", true), ("acme-co/acme-billing#2", false) }, lookup.References.Select(r => (r.Reference, r.InThisRepository)));
    }

    [Fact]
    public void Unread_ListsEveryReferenceAsNoToken()
    {
        var lookup = LinkedIssueLookupRunner.Unread("feat: export", "Closes #1 and fixes acme-co/acme-billing#2");
        Assert.Equal(2, lookup.References.Count);
        Assert.All(lookup.References, r => Assert.Equal(LinkedIssueReasons.NoToken, r.ReasonCode));
    }

    [Fact]
    public void ReasonCodes_AreTheDocumentedSix()
    {
        Assert.Equal(new[] { "api-unavailable", "rate-limited", "timeout", "no-token", "no-access", "cap-reached" }, LinkedIssueReasons.All);
        foreach (var code in LinkedIssueReasons.All)
            Assert.NotEqual("the issue could not be read", LinkedIssueReasons.Explain(code));
    }
}
