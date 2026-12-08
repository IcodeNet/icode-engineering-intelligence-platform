// Reads the comments, reviews, permissions and team members that the override step needs, through the GitHub REST API. The tokens are used only as the Authorization header.

using System.Globalization;
using System.Net;
using System.Text.Json;

namespace ReviewHost.Core;

/// <summary>
/// The tokens of the override step. <see cref="RunToken"/> (<c>EIP_OVERRIDE_TOKEN</c>, the workflow run's own <c>github.token</c>) reads this repository's comments, reviews and
/// collaborator permissions; <see cref="OrgReadToken"/> (<c>EIP_ORG_READ_TOKEN</c>, the optional <c>org-read-token</c> secret or input, with organisation members read access) reads
/// team membership, which the run token cannot. A token is read once and removed from the process environment, so no check that runs later can read it.
/// </summary>
public sealed record GitHubOverrideTokens(GitHubIssueToken? RunToken, GitHubIssueToken? OrgReadToken)
{
    /// <summary>The variable that carries the run token.</summary>
    public const string RunTokenVariable = "EIP_OVERRIDE_TOKEN";
    /// <summary>The variable that carries the <c>org-read-token</c> secret.</summary>
    public const string OrgReadTokenVariable = "EIP_ORG_READ_TOKEN";

    /// <summary>Reads both tokens from the environment and then removes both variables from the process environment.</summary>
    public static GitHubOverrideTokens TakeFromEnvironment()
    {
        var tokens = new GitHubOverrideTokens(
            GitHubIssueToken.From(Environment.GetEnvironmentVariable(RunTokenVariable)),
            GitHubIssueToken.From(Environment.GetEnvironmentVariable(OrgReadTokenVariable)));
        Environment.SetEnvironmentVariable(RunTokenVariable, null);
        Environment.SetEnvironmentVariable(OrgReadTokenVariable, null);
        return tokens;
    }

    /// <summary>A fixed text that names which tokens are set, never a value.</summary>
    public override string ToString() => $"GitHubOverrideTokens(run: {(RunToken != null ? "set" : "not set")}, org-read: {(OrgReadToken != null ? "set" : "not set")})";
}

/// <summary>
/// <see cref="IOverrideApi"/> over the GitHub REST API at the run's API base URL (<c>GITHUB_API_URL</c>, default <c>https://api.github.com</c>). Only an absolute <c>https</c> base URL
/// is used: with any other value nothing is sent and every read fails, so a token never travels unencrypted. Redirects are not followed. Only GET requests are made, to four
/// endpoints: the comments and the reviews of the pull request, <c>collaborators/&lt;login&gt;/permission</c> and <c>orgs/&lt;org&gt;/teams/&lt;team&gt;/memberships/&lt;login&gt;</c>. No message of this class holds a token.
/// </summary>
public sealed class GitHubOverrideApi : IOverrideApi, IDisposable
{
    private const int PageSize = 100;
    private const int MaxPageBytes = 8 * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly Uri? _apiBase;
    private readonly string? _repository;
    private readonly GitHubOverrideTokens _tokens;

    /// <param name="handler">The HTTP handler; tests pass an in-process one. Null uses <see cref="GitHubIssueProvider.CreateDefaultHandler"/>, which does not follow redirects.</param>
    /// <param name="apiBaseUrl">The API base URL; see <see cref="GitHubIssueProvider.ParseBase"/>.</param>
    /// <param name="repository">The repository as <c>&lt;org&gt;/&lt;repo&gt;</c> (<c>GITHUB_REPOSITORY</c>); a value that is not a valid slug fails every read.</param>
    public GitHubOverrideApi(GitHubOverrideTokens tokens, string? repository, HttpMessageHandler? handler = null, string? apiBaseUrl = null)
    {
        _httpClient = handler == null
            ? new HttpClient(GitHubIssueProvider.CreateDefaultHandler(), disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _apiBase = GitHubIssueProvider.ParseBase(apiBaseUrl);
        _repository = RelatedPullRequestsMarkdown.IsValidRepository(repository) ? repository : null;
        _tokens = tokens;
    }

    /// <summary>True when the run can read the API at all: a valid repository, an https base URL and a run token.</summary>
    public bool CanRead => _apiBase != null && _repository != null && _tokens.RunToken != null;

    /// <inheritdoc />
    public async Task<OverridePullRequest?> GetPullRequestAsync(int pullRequest, CancellationToken cancellationToken)
    {
        if (!CanRead)
            return null;
        var answer = await GetAsync($"repos/{_repository}/pulls/{pullRequest.ToString(CultureInfo.InvariantCulture)}", _tokens.RunToken!, cancellationToken).ConfigureAwait(false);
        if (answer.Status != 200 || answer.Body == null)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(answer.Body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var author = root.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? Text(user, "login") : null;
            string? headRepository = null, headSha = null;
            if (root.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object)
            {
                headSha = Text(head, "sha");
                if (head.TryGetProperty("repo", out var repo) && repo.ValueKind == JsonValueKind.Object)
                    headRepository = Text(repo, "full_name");
            }
            return new OverridePullRequest(author, headRepository, headSha);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<OverridePageResult<OverrideComment>> ListCommentsAsync(int pullRequest, CancellationToken cancellationToken) =>
        await ListAsync<OverrideComment>($"issues/{pullRequest.ToString(CultureInfo.InvariantCulture)}/comments", PrOverrides.MaxCommentPages, ReadComment, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<OverridePageResult<OverrideReview>> ListReviewsAsync(int pullRequest, CancellationToken cancellationToken) =>
        await ListAsync<OverrideReview>($"pulls/{pullRequest.ToString(CultureInfo.InvariantCulture)}/reviews", PrOverrides.MaxReviewPages, ReadReview, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool?> HasWriteAccessAsync(string login, CancellationToken cancellationToken)
    {
        if (!CanRead || !PrOverrides.IsLogin(login))
            return null;
        var answer = await GetAsync($"repos/{_repository}/collaborators/{Uri.EscapeDataString(login)}/permission", _tokens.RunToken!, cancellationToken).ConfigureAwait(false);
        if (answer.Status == 404)
            return false;
        if (answer.Status != 200 || answer.Body == null)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(answer.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("permission", out var permission)
                || permission.ValueKind != JsonValueKind.String)
                return null;
            // Only `permission` is read: `role_name` can name a custom role. The field reports maintain as write and triage as read.
            return permission.GetString() is "admin" or "write";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool?> IsTeamMemberAsync(string organisation, string team, string login, CancellationToken cancellationToken)
    {
        if (_apiBase == null || _tokens.OrgReadToken == null || !PrOverrides.IsLogin(login) || !PrOverrides.IsLogin(organisation) || team.Length == 0 || team.Length > 100)
            return null;
        var answer = await GetAsync($"orgs/{Uri.EscapeDataString(organisation)}/teams/{Uri.EscapeDataString(team)}/memberships/{Uri.EscapeDataString(login)}", _tokens.OrgReadToken, cancellationToken).ConfigureAwait(false);
        if (answer.Status == 404)
            return false;
        if (answer.Status != 200 || answer.Body == null)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(answer.Body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("state", out var state)
                && state.ValueKind == JsonValueKind.String
                && state.GetString() == "active";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<OverridePageResult<T>> ListAsync<T>(string path, int maxPages, Func<JsonElement, T?> read, CancellationToken cancellationToken) where T : class
    {
        var items = new List<T>();
        if (!CanRead)
            return new OverridePageResult<T>(items, false, true);
        for (var page = 1; page <= maxPages; page++)
        {
            var answer = await GetAsync($"repos/{_repository}/{path}?per_page={PageSize}&page={page}", _tokens.RunToken!, cancellationToken).ConfigureAwait(false);
            if (answer.Status != 200 || answer.Body == null)
                return new OverridePageResult<T>(items, false, true);
            int count;
            try
            {
                using var doc = JsonDocument.Parse(answer.Body);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return new OverridePageResult<T>(items, false, true);
                count = doc.RootElement.GetArrayLength();
                foreach (var element in doc.RootElement.EnumerateArray())
                {
                    if (element.ValueKind == JsonValueKind.Object && read(element) is { } item)
                        items.Add(item);
                }
            }
            catch (JsonException)
            {
                return new OverridePageResult<T>(items, false, true);
            }
            if (count < PageSize)
                return new OverridePageResult<T>(items, false, false);
        }
        // Every page up to the cap was full, so there may be more.
        return new OverridePageResult<T>(items, true, false);
    }

    private static OverrideComment? ReadComment(JsonElement element)
    {
        if (!element.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number) || number <= 0)
            return null;
        string? login = null, type = null;
        if (element.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
        {
            login = Text(user, "login");
            type = Text(user, "type");
        }
        return new OverrideComment(number, login, type, Text(element, "body"), Text(element, "created_at"), Text(element, "updated_at"));
    }

    private static OverrideReview? ReadReview(JsonElement element)
    {
        if (!element.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var number) || number <= 0)
            return null;
        string? login = null;
        if (element.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
            login = Text(user, "login");
        return new OverrideReview(number, login, Text(element, "state"), Text(element, "commit_id"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record Answer(int Status, byte[]? Body);

    /// <summary>One GET. A network failure, a time-out and an answer over the size cap are status 0.</summary>
    private async Task<Answer> GetAsync(string path, GitHubIssueToken token, CancellationToken cancellationToken)
    {
        if (_apiBase == null)
            return new Answer(0, null);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_apiBase, path));
            token.ApplyTo(request);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.UserAgent.ParseAdd("EIP-ReviewHost/1.0");
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status != (int)HttpStatusCode.OK)
                return new Answer(status, null);
            if (response.Content.Headers.ContentLength is { } length && length > MaxPageBytes)
                return new Answer(0, null);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (buffer.Length + read > MaxPageBytes)
                    return new Answer(0, null);
                buffer.Write(chunk, 0, read);
            }
            return new Answer(status, buffer.ToArray());
        }
        catch (OperationCanceledException)
        {
            return new Answer(0, null);
        }
        catch (HttpRequestException)
        {
            return new Answer(0, null);
        }
        catch (IOException)
        {
            return new Answer(0, null);
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
