// Reads one GitHub issue through the REST API for the prHygiene.linkedIssue rule. The token is used only as the Authorization header.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>A GitHub token for the issues API. Never logged or serialised: <see cref="ToString"/> is a fixed text, and the value only sets the <c>Authorization</c> header.</summary>
public sealed class GitHubIssueToken
{
    internal string Value { get; }

    internal GitHubIssueToken(string value) => Value = value;

    /// <summary>A fixed text, so a token that reaches a log line or an exception message by string interpolation shows no value.</summary>
    public override string ToString() => "GitHubIssueToken(redacted)";

    /// <summary>A token from a value, or null when the value is null or blank.</summary>
    public static GitHubIssueToken? From(string? value) => string.IsNullOrWhiteSpace(value) ? null : new GitHubIssueToken(value.Trim());

    internal void ApplyTo(HttpRequestMessage request) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Value);
}

/// <summary>
/// The tokens of the linked issue check. <see cref="RunToken"/> (<c>EIP_ISSUES_TOKEN</c>, the workflow run's own <c>github.token</c>) reads this repository and
/// public ones; <see cref="OtherToken"/> (<c>EIP_ISSUES_OTHER_TOKEN</c>, the optional <c>issues-token</c> secret or input) reads issues in other private repositories.
/// </summary>
public sealed record GitHubIssueTokens(GitHubIssueToken? RunToken, GitHubIssueToken? OtherToken)
{
    /// <summary>The variable that carries the run token.</summary>
    public const string RunTokenVariable = "EIP_ISSUES_TOKEN";
    /// <summary>The variable that carries the <c>issues-token</c> secret.</summary>
    public const string OtherTokenVariable = "EIP_ISSUES_OTHER_TOKEN";

    /// <summary>
    /// Reads both tokens from the environment and then removes the two variables from the process environment, so no check that runs later
    /// (a plugin, the AI review) can read them.
    /// </summary>
    public static GitHubIssueTokens TakeFromEnvironment()
    {
        var tokens = new GitHubIssueTokens(
            GitHubIssueToken.From(Environment.GetEnvironmentVariable(RunTokenVariable)),
            GitHubIssueToken.From(Environment.GetEnvironmentVariable(OtherTokenVariable)));
        Environment.SetEnvironmentVariable(RunTokenVariable, null);
        Environment.SetEnvironmentVariable(OtherTokenVariable, null);
        return tokens;
    }

    /// <summary>A fixed text that names which tokens are set, never a value.</summary>
    public override string ToString() => $"GitHubIssueTokens(run: {(RunToken != null ? "set" : "not set")}, other: {(OtherToken != null ? "set" : "not set")})";
}

/// <summary>How the issues API answered one read.</summary>
public enum GitHubIssueAnswerKind
{
    /// <summary>200 (OK) with a readable body.</summary>
    Issue,
    /// <summary>404 (not found): no such issue, or a private repository the token cannot see.</summary>
    NotFound,
    /// <summary>301 (moved permanently): the issue was transferred. The redirect is not followed.</summary>
    Moved,
    /// <summary>410 (gone): issues are turned off in that repository.</summary>
    Gone,
    /// <summary>403 or 429 with a rate-limit header (<c>x-ratelimit-remaining: 0</c> or <c>retry-after</c>), or any 429.</summary>
    RateLimited,
    /// <summary>401 (unauthorised) or 403 (forbidden) without a rate-limit header: the token may not read the issue.</summary>
    NoAccess,
    /// <summary>500 or more, another status, a network failure, an answer over the size cap or a body that is not an issue.</summary>
    Unavailable,
    /// <summary>The time limit cancelled the read.</summary>
    TimedOut
}

/// <summary>One answer of the issues API: its kind and, for <see cref="GitHubIssueAnswerKind.Issue"/>, the facts of the issue.</summary>
public sealed record GitHubIssueAnswer(GitHubIssueAnswerKind Kind, LinkedIssueFacts? Issue = null);

/// <summary>Reads one issue. <see cref="GitHubIssueProvider"/> is the REST API implementation.</summary>
public interface IGitHubIssueReader
{
    /// <summary>Reads issue <paramref name="number"/> of <paramref name="owner"/>/<paramref name="repo"/> with <paramref name="token"/>. Never throws: every failure is an answer kind.</summary>
    Task<GitHubIssueAnswer> GetIssueAsync(string owner, string repo, int number, GitHubIssueToken token, CancellationToken cancellationToken);
}

/// <summary>
/// Reads issues through <c>GET /repos/&lt;org&gt;/&lt;repo&gt;/issues/&lt;number&gt;</c> of the GitHub REST API at the run's API base URL (<c>GITHUB_API_URL</c>,
/// default <c>https://api.github.com</c>, so GitHub Enterprise Server works too). Only an absolute <c>https</c> base URL is used: with any other value the provider
/// sends nothing and every read answers <see cref="GitHubIssueAnswerKind.Unavailable"/>, so the token never travels unencrypted. No other endpoint is called. Redirects are not followed, an answer is read up to
/// <see cref="PrHygieneLimits.MaxIssueResponseBytes"/> bytes, and only the state, the close reason, the labels, the <c>pull_request</c> field and the text under the issue body's "Affected areas" heading are kept.
/// The token goes only into the <c>Authorization</c> header of the request; no message of this class holds it.
/// </summary>
public sealed class GitHubIssueProvider : IGitHubIssueReader, IDisposable
{
    /// <summary>The API base URL when <c>GITHUB_API_URL</c> is not set.</summary>
    public const string DefaultApiBaseUrl = "https://api.github.com";

    private readonly HttpClient _httpClient;
    private readonly Uri? _apiBase;
    private readonly int _maxResponseBytes;

    /// <param name="handler">The HTTP handler; tests pass an in-process one. Null uses <see cref="CreateDefaultHandler"/>, which does not follow redirects.</param>
    /// <param name="apiBaseUrl">The API base URL. Null or blank uses <see cref="DefaultApiBaseUrl"/>; a value that is not an absolute <c>https</c> URL leaves the provider unusable (<see cref="ApiBaseUrl"/> is null).</param>
    /// <param name="maxResponseBytes">The largest answer read, in bytes.</param>
    public GitHubIssueProvider(HttpMessageHandler? handler = null, string? apiBaseUrl = null, int maxResponseBytes = PrHygieneLimits.MaxIssueResponseBytes)
    {
        _httpClient = handler == null
            ? new HttpClient(CreateDefaultHandler(), disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        // The caller's time limit cancels a read; the client's own timeout stays out of the way.
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _apiBase = ParseBase(apiBaseUrl);
        _maxResponseBytes = maxResponseBytes;
    }

    /// <summary>The handler the provider uses in a run: it does not follow redirects, so a 301 (moved permanently) answer reaches the check as it is.</summary>
    internal static HttpClientHandler CreateDefaultHandler() => new() { AllowAutoRedirect = false };

    /// <summary>The API base URL in use, with no trailing slash, or null when <c>GITHUB_API_URL</c> is set to something that is not an absolute <c>https</c> URL.</summary>
    public string? ApiBaseUrl => _apiBase?.ToString().TrimEnd('/');

    /// <summary>The base URL, or null when the value is set but is not an absolute <c>https</c> URL.</summary>
    internal static Uri? ParseBase(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return new Uri(DefaultApiBaseUrl + "/");
        if (Uri.TryCreate(value.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            return uri;
        return null;
    }

    /// <inheritdoc />
    public async Task<GitHubIssueAnswer> GetIssueAsync(string owner, string repo, int number, GitHubIssueToken token, CancellationToken cancellationToken)
    {
        if (_apiBase == null)
            return new GitHubIssueAnswer(GitHubIssueAnswerKind.Unavailable);
        var url = new Uri(_apiBase, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/issues/{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            token.ApplyTo(request);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.UserAgent.ParseAdd("EIP-ReviewHost/1.0");

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            switch (status)
            {
                case 200:
                    break;
                case 301:
                    return new GitHubIssueAnswer(GitHubIssueAnswerKind.Moved);
                case 404:
                    return new GitHubIssueAnswer(GitHubIssueAnswerKind.NotFound);
                case 410:
                    return new GitHubIssueAnswer(GitHubIssueAnswerKind.Gone);
                case 429:
                    return new GitHubIssueAnswer(GitHubIssueAnswerKind.RateLimited);
                case 403:
                    return new GitHubIssueAnswer(IsRateLimited(response) ? GitHubIssueAnswerKind.RateLimited : GitHubIssueAnswerKind.NoAccess);
                case 401:
                    return new GitHubIssueAnswer(GitHubIssueAnswerKind.NoAccess);
                default:
                    return new GitHubIssueAnswer(GitHubIssueAnswerKind.Unavailable);
            }

            var body = await ReadCappedAsync(response, cancellationToken).ConfigureAwait(false);
            if (body == null)
                return new GitHubIssueAnswer(GitHubIssueAnswerKind.Unavailable);
            var facts = ParseIssue(body);
            return facts == null
                ? new GitHubIssueAnswer(GitHubIssueAnswerKind.Unavailable)
                : new GitHubIssueAnswer(GitHubIssueAnswerKind.Issue, facts);
        }
        catch (OperationCanceledException)
        {
            return new GitHubIssueAnswer(GitHubIssueAnswerKind.TimedOut);
        }
        catch (HttpRequestException)
        {
            return new GitHubIssueAnswer(GitHubIssueAnswerKind.Unavailable);
        }
        catch (IOException)
        {
            return new GitHubIssueAnswer(GitHubIssueAnswerKind.Unavailable);
        }
    }

    /// <summary>True when a 403 answer is a rate limit: <c>x-ratelimit-remaining</c> is 0, or a <c>retry-after</c> header is present.</summary>
    internal static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter != null)
            return true;
        return response.Headers.TryGetValues("x-ratelimit-remaining", out var values)
            && values.Any(v => v.Trim() == "0");
    }

    /// <summary>The body as bytes, or null when it is longer than the cap (by its Content-Length or by what was read).</summary>
    private async Task<byte[]?> ReadCappedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } length && length > _maxResponseBytes)
            return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            if (buffer.Length + read > _maxResponseBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// The facts of an issue from the JSON of the issues API, or null when the body is not an issue object with <c>state</c> <c>open</c> or <c>closed</c>.
    /// <c>state_reason</c> is kept as it came, null included; the title is not read, and of the body only the text under its <c>### Affected areas</c> heading is kept
    /// (<see cref="ScopeAreaNames.ExtractIssueSection"/>).
    /// </summary>
    internal static LinkedIssueFacts? ParseIssue(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ReadOpen(root) is not { } isOpen)
                return null;
            var stateReason = root.TryGetProperty("state_reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String ? reasonEl.GetString() : null;
            var isPullRequest = root.TryGetProperty("pull_request", out var prEl) && prEl.ValueKind == JsonValueKind.Object;
            var issueText = root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String ? bodyEl.GetString() : null;
            return new LinkedIssueFacts(isOpen, stateReason, isPullRequest, ReadLabels(root), ScopeAreaNames.ExtractIssueSection(issueText));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True for <c>state</c> <c>open</c>, false for <c>closed</c>, null for anything else.</summary>
    private static bool? ReadOpen(JsonElement root)
    {
        if (!root.TryGetProperty("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.String)
            return null;
        var state = stateEl.GetString();
        if (string.Equals(state, "open", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase))
            return false;
        return null;
    }

    /// <summary>The label names: each entry of <c>labels</c> that is a string or an object with a string <c>name</c>.</summary>
    private static List<string> ReadLabels(JsonElement root)
    {
        var labels = new List<string>();
        if (!root.TryGetProperty("labels", out var labelsEl) || labelsEl.ValueKind != JsonValueKind.Array)
            return labels;
        foreach (var label in labelsEl.EnumerateArray())
        {
            var name = label.ValueKind switch
            {
                JsonValueKind.String => label.GetString(),
                JsonValueKind.Object when label.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String => nameEl.GetString(),
                _ => null
            };
            if (name != null)
                labels.Add(name);
        }
        return labels;
    }

    public void Dispose() => _httpClient.Dispose();
}
