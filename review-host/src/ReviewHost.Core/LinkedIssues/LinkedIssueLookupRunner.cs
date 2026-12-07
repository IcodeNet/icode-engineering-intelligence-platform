// The host side of the prHygiene.linkedIssue rule: finds the closing references and reads their issues before any check runs, so the token stays in the host.

using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// The reason codes of a closing reference whose issue was not read. Each is written under Analysis limits as
/// <c>linked-issue: #123 not checked (&lt;code&gt;)</c>, and none is a finding: the check did not decide for that issue.
/// </summary>
public static class LinkedIssueReasons
{
    /// <summary>GitHub answered with a status of 500 or more or another unexpected status, the network failed, the answer was larger than 2 MB or was not an issue, or <c>GITHUB_API_URL</c> is not an <c>https</c> address.</summary>
    public const string ApiUnavailable = "api-unavailable";
    /// <summary>GitHub answered 429, or 403 with a rate-limit header: the token has used up its API requests for now.</summary>
    public const string RateLimited = "rate-limited";
    /// <summary>The 10-second time limit of all the issue reads of the run ran out before this issue was read.</summary>
    public const string Timeout = "timeout";
    /// <summary>No token reached the Review Host (<c>EIP_ISSUES_TOKEN</c> is not set), for example in a local run.</summary>
    public const string NoToken = "no-token";
    /// <summary>The token may not read the issue: 401 or 403 without a rate-limit header, or 404 in another repository without the <c>issues-token</c> secret.</summary>
    public const string NoAccess = "no-access";
    /// <summary>The pull request closes more than 5 issues; the ones after the first 5 are not read.</summary>
    public const string CapReached = "cap-reached";

    /// <summary>Every reason code, in the order the documentation lists them.</summary>
    public static IReadOnlyList<string> All { get; } = [ApiUnavailable, RateLimited, Timeout, NoToken, NoAccess, CapReached];

    /// <summary>One plain sentence that says what a reason code means, for the Analysis limits entry.</summary>
    public static string Explain(string code) => code switch
    {
        ApiUnavailable => "GitHub could not answer (a server error, a network failure or an answer that is not an issue), or GITHUB_API_URL is not an https address",
        RateLimited => "the token has used up its GitHub API requests for now",
        Timeout => "the 10-second limit for reading the linked issues ran out",
        NoToken => "no token for the GitHub issues API reached the Review Host",
        NoAccess => "the token may not read that repository; for another private repository pass the issues-token secret",
        CapReached => "the check reads at most 5 linked issues per run",
        _ => "the issue could not be read"
    };
}

/// <summary>
/// Finds the closing references of the pull request title and description and reads the issue of each through an <see cref="IGitHubIssueReader"/>,
/// under the limits of the rule: at most <see cref="PrHygieneLimits.MaxLinkedIssues"/> issues and one time limit for all reads together. A reference to a
/// repository that the rule does not allow is not read. The result holds no token and no issue text, and is handed to the PrHygiene check through the review context.
/// </summary>
public static class LinkedIssueLookupRunner
{
    /// <summary>The text the rule reads: the title and the description without HTML comments, one line apart.</summary>
    public static string ReferenceText(string? title, string? body) =>
        (title ?? "").Trim() + "\n" + TextNormaliser.StripHtmlComments(body).Trim();

    /// <summary>
    /// Reads the issues. <paramref name="thisRepository"/> is <c>&lt;org&gt;/&lt;repo&gt;</c> of the run (<c>GITHUB_REPOSITORY</c>) and <paramref name="serverUrl"/>
    /// its GitHub server (<c>GITHUB_SERVER_URL</c>), whose host an issue URL must have. <paramref name="timeLimit"/> defaults to
    /// <see cref="PrHygieneLimits.LinkedIssueTimeLimitSeconds"/> seconds. Never throws for an API failure: each one is a reason code.
    /// </summary>
    public static async Task<LinkedIssueLookup> RunAsync(
        PrLinkedIssueRule rule,
        string? title,
        string? body,
        string? thisRepository,
        IGitHubIssueReader? reader,
        GitHubIssueTokens tokens,
        TimeSpan? timeLimit = null,
        string? serverUrl = null,
        CancellationToken cancellationToken = default)
    {
        var references = LinkedIssueReferenceParser.Parse(ReferenceText(title, body), thisRepository, serverUrl);
        var taken = references.Take(PrHygieneLimits.MaxLinkedIssues).ToList();
        var beyond = references.Count - taken.Count;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeLimit ?? TimeSpan.FromSeconds(PrHygieneLimits.LinkedIssueTimeLimitSeconds));

        var checks = new List<LinkedIssueCheck>();
        foreach (var reference in taken)
            checks.Add(await CheckOneAsync(rule, reference, thisRepository, reader, tokens, deadline.Token).ConfigureAwait(false));

        return new LinkedIssueLookup { References = checks, ReferencesBeyondCap = beyond };
    }

    /// <summary>Looks at one closing reference: the allowed repositories, the token, the time limit, then one read.</summary>
    private static async Task<LinkedIssueCheck> CheckOneAsync(
        PrLinkedIssueRule rule, LinkedIssueReference reference, string? thisRepository, IGitHubIssueReader? reader, GitHubIssueTokens tokens, CancellationToken deadline)
    {
        var inThis = reference.Repository == null || string.Equals(reference.Repository, thisRepository, StringComparison.OrdinalIgnoreCase);
        var display = inThis ? $"#{reference.Number}" : $"{reference.Repository}#{reference.Number}";

        if (!inThis && !rule.IsAllowedRepository(reference.Repository!, thisRepository))
            return new LinkedIssueCheck(display, false, LinkedIssueStatus.OutsideAllowedRepositories);

        var token = inThis ? tokens.RunToken : tokens.OtherToken ?? tokens.RunToken;
        if (token == null || reader == null)
            return NotChecked(display, inThis, LinkedIssueReasons.NoToken);

        // A bare #123 in a run that does not name its repository (GITHUB_REPOSITORY is not set) cannot be read.
        var repository = reference.Repository ?? thisRepository;
        if (repository == null || repository.Split('/') is not [var owner, var repo])
            return NotChecked(display, inThis, LinkedIssueReasons.ApiUnavailable);

        if (deadline.IsCancellationRequested)
            return NotChecked(display, inThis, LinkedIssueReasons.Timeout);

        var answer = await reader.GetIssueAsync(owner, repo, reference.Number, token, deadline).ConfigureAwait(false);
        return FromAnswer(answer, display, inThis, tokens.OtherToken != null);
    }

    /// <summary>
    /// The check for one answer. A 404 is also GitHub's answer for a private repository the token cannot see: in this repository, or with the
    /// <c>issues-token</c> secret for another one, the token can see the repository, so the issue does not exist; otherwise the check cannot tell.
    /// </summary>
    internal static LinkedIssueCheck FromAnswer(GitHubIssueAnswer answer, string display, bool inThis, bool hasOtherToken) => answer.Kind switch
    {
        GitHubIssueAnswerKind.Issue when answer.Issue != null => new LinkedIssueCheck(display, inThis, LinkedIssueStatus.Read, answer.Issue),
        GitHubIssueAnswerKind.Moved => new LinkedIssueCheck(display, inThis, LinkedIssueStatus.Moved),
        GitHubIssueAnswerKind.Gone => new LinkedIssueCheck(display, inThis, LinkedIssueStatus.Disabled),
        GitHubIssueAnswerKind.NotFound when inThis || hasOtherToken => new LinkedIssueCheck(display, inThis, LinkedIssueStatus.NotFound),
        GitHubIssueAnswerKind.NotFound or GitHubIssueAnswerKind.NoAccess => NotChecked(display, inThis, LinkedIssueReasons.NoAccess),
        GitHubIssueAnswerKind.RateLimited => NotChecked(display, inThis, LinkedIssueReasons.RateLimited),
        GitHubIssueAnswerKind.TimedOut => NotChecked(display, inThis, LinkedIssueReasons.Timeout),
        _ => NotChecked(display, inThis, LinkedIssueReasons.ApiUnavailable)
    };

    /// <summary>
    /// The lookup of a run in which the host read no issue (the PrHygiene check runs without the host, as in tests): every closing reference, up to the cap,
    /// is listed as not checked with <see cref="LinkedIssueReasons.NoToken"/>, so the check never decides without reading.
    /// </summary>
    public static LinkedIssueLookup Unread(string? title, string? body, string? thisRepository = null, string? serverUrl = null)
    {
        var references = LinkedIssueReferenceParser.Parse(ReferenceText(title, body), thisRepository, serverUrl);
        var taken = references.Take(PrHygieneLimits.MaxLinkedIssues)
            .Select(r =>
            {
                // <this org>/<this repo>#N is this repository, whatever the letter case.
                var inThis = r.Repository == null || string.Equals(r.Repository, thisRepository, StringComparison.OrdinalIgnoreCase);
                return NotChecked(inThis ? $"#{r.Number}" : $"{r.Repository}#{r.Number}", inThis, LinkedIssueReasons.NoToken);
            })
            .ToList();
        return new LinkedIssueLookup { References = taken, ReferencesBeyondCap = references.Count - taken.Count };
    }

    private static LinkedIssueCheck NotChecked(string display, bool inThis, string code) =>
        new(display, inThis, LinkedIssueStatus.NotChecked, ReasonCode: code);
}
