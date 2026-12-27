using System.Globalization;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// The fixed codes of an <see cref="OverrideEntry"/>: its <c>Status</c> and, for a refused override, the reason. A reader treats a code it does not know as unknown.
/// Every reason is a short code with a fixed meaning; none carries text of a comment.
/// </summary>
public static class OverrideCodes
{
    /// <summary>The override was accepted and the check's findings are suppressed.</summary>
    public const string StatusApplied = "applied";
    /// <summary>The override was not accepted; <see cref="OverrideEntry.ReasonCode"/> says why.</summary>
    public const string StatusRefused = "refused";

    /// <summary>The person has no approved review on the head commit, is not a code owner of a changed file and is not in <c>prHygiene.overrides.allowedUsers</c>.</summary>
    public const string NotApprover = "not-approver";
    /// <summary>The person wrote the pull request. The author can never override.</summary>
    public const string IsAuthor = "is-author";
    /// <summary>The check is not in <c>prHygiene.overrides.checks</c>, is not a pre-merge check id, or has a finding that no override can hide (a secret or a Blocker).</summary>
    public const string NotOverridable = "not-overridable";
    /// <summary>The check's mode is <c>off</c>, so it does not run.</summary>
    public const string CheckOff = "check-off";
    /// <summary>The comment was edited after it was written, so it is not read.</summary>
    public const string Edited = "edited";
    /// <summary>The person is a code owner only through a team that the run cannot resolve (no <c>org-read-token</c>, or the token cannot read the team).</summary>
    public const string TeamUnresolved = "team-unresolved";
    /// <summary>The comment names another commit than the head commit of this run.</summary>
    public const string StaleHead = "stale-head";
    /// <summary>No valid confirmation from the command workflow was found for the comment: the workflow did not accept it, is not installed, or its reply was edited.</summary>
    public const string NoConfirmation = "no-confirmation";
    /// <summary>The pull request comes from a fork, where overrides never apply.</summary>
    public const string Fork = "fork";
    /// <summary>The commit in the comment is not 12 to 40 hexadecimal characters.</summary>
    public const string BadCommit = "bad-commit";
    /// <summary>The person has no write access to this repository (or the run could not tell), so a review or a listing in the policy is not enough.</summary>
    public const string NoWriteAccess = "no-write-access";
    /// <summary>A later <c>/eip override-clear</c> by a person who may override ended the override.</summary>
    public const string Cleared = "cleared";
    /// <summary>The pull request has more comments than the run reads, so a later <c>/eip override-clear</c> may be unseen and no override is applied.</summary>
    public const string CommentsCapped = "comments-capped";
}

/// <summary>
/// One override of <c>run-summary.json</c> (<c>Overrides</c>, schema 1.13): a <c>/eip override</c> comment that the run applied or refused. It holds only values the host
/// checked itself: a fixed check id (or <c>unknown</c>), a GitHub login that passes the login pattern (or <c>unknown</c>), the comment's number and link, the head
/// commit of the run and fixed codes. The reason the person wrote stays in the comment and is never copied here.
/// </summary>
public sealed record OverrideEntry
{
    /// <summary>The check id (<see cref="PreMergeCheckCodes"/>), or <c>unknown</c> when the comment names no pre-merge check.</summary>
    public required string Check { get; init; }
    /// <summary>The login of the commenter, or <c>unknown</c> when it is not a valid login.</summary>
    public required string By { get; init; }
    /// <summary>The number of the comment.</summary>
    public long CommentId { get; init; }
    /// <summary>The link to the comment, built from the repository and the number; null when the run does not know the repository.</summary>
    public string? CommentUrl { get; init; }
    /// <summary>The full 40-character head commit of the run that judged the override.</summary>
    public required string HeadSha { get; init; }
    /// <summary><see cref="OverrideCodes.StatusApplied"/> or <see cref="OverrideCodes.StatusRefused"/>.</summary>
    public required string Status { get; init; }
    /// <summary>Why the override was refused (a code of <see cref="OverrideCodes"/>); null for an applied override.</summary>
    public string? ReasonCode { get; init; }
}

/// <summary>What the override step decided: every entry in the order of the comments, and the applied override of each check.</summary>
public sealed record OverrideEvaluation
{
    /// <summary>No override: the key is off, or no comment held a command.</summary>
    public static OverrideEvaluation None { get; } = new();

    /// <summary>Every override comment that the run read, applied or refused, oldest first. At most <see cref="PrOverrides.MaxEntries"/>.</summary>
    public IReadOnlyList<OverrideEntry> Entries { get; init; } = [];

    /// <summary>The applied override of each check id: the newest one when a check has several.</summary>
    public IReadOnlyDictionary<string, OverrideEntry> AppliedByCheck =>
        Entries.Where(e => e.Status == OverrideCodes.StatusApplied)
            .GroupBy(e => e.Check, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.CommentId).Last(), StringComparer.Ordinal);
}

/// <summary>A comment of the pull request, as much of it as the override step reads.</summary>
public sealed record OverrideComment(long Id, string? Login, string? UserType, string? Body, string? CreatedAt, string? UpdatedAt);

/// <summary>A review of the pull request, as much of it as the override step reads.</summary>
public sealed record OverrideReview(long Id, string? Login, string? State, string? CommitId);

/// <summary>The facts of the pull request that the override step needs: its author, the repository its head branch is in (null when that repository was deleted) and its head commit.</summary>
public sealed record OverridePullRequest(string? Author, string? HeadRepository, string? HeadSha = null);

/// <summary>One list read from the API: what was read, whether a page cap stopped it, and whether it failed.</summary>
public sealed record OverridePageResult<T>(IReadOnlyList<T> Items, bool Capped, bool Failed);

/// <summary>The GitHub reads of the override step. <see cref="GitHubOverrideApi"/> is the REST implementation; tests pass a stub. No method throws.</summary>
public interface IOverrideApi
{
    /// <summary>The pull request's author and head repository; null when they could not be read.</summary>
    Task<OverridePullRequest?> GetPullRequestAsync(int pullRequest, CancellationToken cancellationToken);

    /// <summary>The comments of the pull request, oldest first, up to <see cref="PrOverrides.MaxCommentPages"/> pages.</summary>
    Task<OverridePageResult<OverrideComment>> ListCommentsAsync(int pullRequest, CancellationToken cancellationToken);

    /// <summary>The reviews of the pull request, oldest first, up to <see cref="PrOverrides.MaxReviewPages"/> pages.</summary>
    Task<OverridePageResult<OverrideReview>> ListReviewsAsync(int pullRequest, CancellationToken cancellationToken);

    /// <summary>True when <paramref name="login"/> has write, maintain or admin permission on the repository; null when the answer could not be read.</summary>
    Task<bool?> HasWriteAccessAsync(string login, CancellationToken cancellationToken);

    /// <summary>True when <paramref name="login"/> is an active member of the team <c>&lt;org&gt;/&lt;team&gt;</c>; false when not; null when the run cannot tell (no token, or the token cannot read it).</summary>
    Task<bool?> IsTeamMemberAsync(string organisation, string team, string login, CancellationToken cancellationToken);
}

/// <summary>What the override step needs to know about the run.</summary>
public sealed record OverrideContext
{
    public required PrOverridesRule Config { get; init; }
    /// <summary>The check ids whose mode is not <c>off</c> in the effective policy.</summary>
    public IReadOnlySet<string> RunningChecks { get; init; } = new HashSet<string>();
    /// <summary>The full 40-character head commit of the pull request that this run reviews. Null on a merge queue run, which reviews a merge commit: the head is then read from the pull request.</summary>
    public string? HeadSha { get; init; }
    public int PullRequestNumber { get; init; }
    /// <summary>This repository as <c>&lt;org&gt;/&lt;repo&gt;</c>. A pull request whose head branch is in another repository is a fork pull request.</summary>
    public string? Repository { get; init; }
    public string? ServerUrl { get; init; }
    /// <summary>The text of CODEOWNERS at the base commit; null when it could not be read or does not exist.</summary>
    public string? CodeownersText { get; init; }
    /// <summary>Every path the pull request changes.</summary>
    public IReadOnlyList<string> ChangedFiles { get; init; } = [];
}

/// <summary>
/// The one-pull-request override of a pre-merge check (<c>prHygiene.overrides</c>, <c>/eip override</c>). Pure rules, with every GitHub read behind
/// <see cref="IOverrideApi"/>. The authority and the commit come from the person's own comment, which the run checks again here (it is not edited, its author may
/// override, its commit starts the head commit); the command workflow's confirmation only shows that the workflow accepted the comment while that commit was the head.
/// </summary>
public static class PrOverrides
{
    /// <summary>The most comment pages read (100 comments each).</summary>
    public const int MaxCommentPages = 10;
    /// <summary>The most review pages read (100 reviews each).</summary>
    public const int MaxReviewPages = 5;
    /// <summary>The most override and clear comments judged in one run; older ones are counted under Analysis limits.</summary>
    public const int MaxEntries = 50;
    /// <summary>The most override and clear comments judged for one commenter (the newest), so that a person who cannot override cannot push a real override out of the window.</summary>
    public const int MaxEntriesPerLogin = 5;
    /// <summary>The shortest reason, in characters.</summary>
    public const int MinReasonLength = 10;
    /// <summary>The longest reason, in characters.</summary>
    public const int MaxReasonLength = 300;
    /// <summary>The longest comment that is read as a command, in characters.</summary>
    public const int MaxCommentLength = 1000;
    /// <summary>The fewest hexadecimal characters of a commit in a command.</summary>
    public const int MinCommitLength = 12;
    /// <summary>The Analysis limits area of the override step.</summary>
    public const string LimitArea = "PrHygiene.Overrides";
    /// <summary>The check name in an entry whose comment names no pre-merge check.</summary>
    public const string UnknownCheck = "unknown";
    /// <summary>The login in an entry whose commenter has no valid login.</summary>
    public const string UnknownLogin = "unknown";
    /// <summary>The login that the confirmation of the command workflow comes from.</summary>
    public const string ConfirmationLogin = "github-actions[bot]";
    /// <summary>The user type GitHub reports for a person.</summary>
    public const string PersonType = "User";
    /// <summary>The user type GitHub reports for the account of a workflow (<c>github-actions[bot]</c>).</summary>
    public const string BotType = "Bot";

    /// <summary>The check ids that can be overridden, in the order of the Pre-merge checks table.</summary>
    public static IReadOnlyList<string> CheckIds { get; } =
    [
        PreMergeCheckCodes.TitleId,
        PreMergeCheckCodes.DescriptionId,
        PreMergeCheckCodes.LinkedWorkItemId,
        PreMergeCheckCodes.LinkedIssueId,
        PreMergeCheckCodes.ScopeId,
    ];

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // GitHub logins, plus an underscore for Enterprise Managed User logins.
    private static readonly Regex LoginPattern = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,38}\z", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex OverridePattern = new(@"^/eip[ \t]+override[ \t]+([^\s@]+)@(\S+)[ \t]+(\S.*)\z", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex ClearPattern = new(@"^/eip[ \t]+override-clear[ \t]+(\S+)\z", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex HexPattern = new(@"^[0-9a-fA-F]+\z", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex MarkerPattern = new(
        @"^<!-- eip-override v1 check=(?<check>[a-z-]{1,32}) comment=(?<comment>[0-9]{1,18}) head=(?<head>[0-9a-f]{40}) -->[ \t]*\r?$",
        RegexOptions.CultureInvariant | RegexOptions.Multiline, MatchTimeout);
    private static readonly Regex MergeQueuePattern = new(@"pr-([0-9]+)-[0-9a-f]{40}\z", RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// The check id that <paramref name="text"/> names, or null. The text is compared as <see cref="PrHygieneScopeIds.Key"/> folds it (invisible characters removed, compatibility
    /// forms such as full-width letters folded, letters and digits only, lower case), so <c>Scope</c>, <c>SC&#8203;OPE</c> and <c>linked_work_item</c> are the ids they look like, and a
    /// name that is not one of the five ids, however written, is null.
    /// </summary>
    public static string? CanonicalCheckId(string? text)
    {
        var key = PrHygieneScopeIds.Key(text);
        if (key.Length == 0)
            return null;
        foreach (var id in CheckIds)
        {
            if (PrHygieneScopeIds.Key(id) == key)
                return id;
        }
        return null;
    }

    /// <summary>True for a GitHub login: 1 to 39 letters, digits, hyphens and underscores, not starting with a hyphen or underscore.</summary>
    public static bool IsLogin(string? text) => text != null && LoginPattern.IsMatch(text);

    /// <summary>A parsed <c>/eip override</c> or <c>/eip override-clear</c> comment. <see cref="Commit"/> and <see cref="Reason"/> are null for a clear.</summary>
    public sealed record Command(bool Clear, string CheckToken, string? Commit, string? Reason);

    /// <summary>
    /// The command a comment holds, or null for any other comment. The whole comment, without surrounding white space, must be one line of at most
    /// <see cref="MaxCommentLength"/> characters: <c>/eip override &lt;check&gt;@&lt;commit&gt; &lt;reason&gt;</c> or <c>/eip override-clear &lt;check&gt;</c>. The commit and the reason are
    /// checked later, so that a malformed one is a refusal with a code. A reason outside <see cref="MinReasonLength"/> to <see cref="MaxReasonLength"/> characters is not a command.
    /// </summary>
    public static Command? ParseComment(string? body)
    {
        if (body == null || body.Length > MaxCommentLength)
            return null;
        var text = body.Trim();
        if (text.Contains('\n') || text.Contains('\r'))
            return null;
        try
        {
            if (ClearPattern.Match(text) is { Success: true } clear)
                return new Command(true, clear.Groups[1].Value, null, null);
            if (OverridePattern.Match(text) is { Success: true } match)
            {
                var reason = match.Groups[3].Value.Trim();
                var length = reason.EnumerateRunes().Count();
                if (length < MinReasonLength || length > MaxReasonLength)
                    return null;
                return new Command(false, match.Groups[1].Value, match.Groups[2].Value, reason);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        return null;
    }

    /// <summary>
    /// True when <paramref name="commit"/> is 12 to 40 hexadecimal characters (<see cref="MinCommitLength"/> is 48 bits, too many to match by trying commits until one fits)
    /// and starts <paramref name="headSha"/>, a full lower-case 40-character SHA.
    /// </summary>
    public static CommitMatch MatchCommit(string? commit, string? headSha)
    {
        if (commit == null || commit.Length < MinCommitLength || commit.Length > 40 || !HexPattern.IsMatch(commit))
            return CommitMatch.Malformed;
        if (!MergeRiskMarkdown.IsFullSha(headSha))
            return CommitMatch.Other;
        return headSha!.StartsWith(commit.ToLowerInvariant(), StringComparison.Ordinal) ? CommitMatch.Head : CommitMatch.Other;
    }

    /// <summary>How the commit of a command relates to the head commit of the run.</summary>
    public enum CommitMatch
    {
        /// <summary>The commit starts the head commit.</summary>
        Head,
        /// <summary>A well-formed commit that does not start the head commit.</summary>
        Other,
        /// <summary>Not 12 to 40 hexadecimal characters.</summary>
        Malformed
    }

    /// <summary>
    /// The pull request number in the name of a merge queue branch (<c>gh-readonly-queue/&lt;base&gt;/pr-&lt;number&gt;-&lt;sha&gt;</c>), or null when the name has another form. The base
    /// branch name can itself contain <c>/</c>, so the name is read from its end. The <c>&lt;sha&gt;</c> at the end is the queue's own commit, not the pull request's head, so it is
    /// not used: the head commit comes from the pull request.
    /// </summary>
    public static int? ParseMergeQueueRef(string? refName)
    {
        if (string.IsNullOrEmpty(refName) || refName.Length > 400)
            return null;
        try
        {
            var match = MergeQueuePattern.Match(refName);
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                return null;
            return number;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>The hidden line the command workflow's confirmation holds, for one override comment.</summary>
    public static string Marker(string checkId, long commentId, string headSha) =>
        string.Create(CultureInfo.InvariantCulture, $"<!-- eip-override v1 check={checkId} comment={commentId} head={headSha} -->");

    /// <summary>
    /// True when <paramref name="confirmation"/> is a valid confirmation of the override comment <paramref name="overrideComment"/> for <paramref name="checkId"/> on
    /// <paramref name="headSha"/>: written by <see cref="ConfirmationLogin"/> (an account of type <see cref="BotType"/>), never edited, newer than the override comment, and holding the marker line exactly,
    /// with the comment's number, the check and the full head commit of this run.
    /// </summary>
    public static bool IsConfirmation(OverrideComment confirmation, OverrideComment overrideComment, string checkId, string headSha)
    {
        if (!string.Equals(confirmation.Login, ConfirmationLogin, StringComparison.Ordinal)
            || !string.Equals(confirmation.UserType, BotType, StringComparison.Ordinal)
            || confirmation.Id <= overrideComment.Id
            || IsEdited(confirmation)
            || confirmation.Body == null
            || confirmation.Body.Length > 4000)
            return false;
        try
        {
            foreach (Match match in MarkerPattern.Matches(confirmation.Body))
            {
                if (match.Groups["check"].Value == checkId
                    && match.Groups["comment"].Value == overrideComment.Id.ToString(CultureInfo.InvariantCulture)
                    && match.Groups["head"].Value == headSha)
                    return true;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
        return false;
    }

    /// <summary>True when a comment was changed after it was written (its two timestamps differ), or when either timestamp is missing.</summary>
    public static bool IsEdited(OverrideComment comment) =>
        string.IsNullOrEmpty(comment.CreatedAt) || string.IsNullOrEmpty(comment.UpdatedAt) || !string.Equals(comment.CreatedAt, comment.UpdatedAt, StringComparison.Ordinal);

    /// <summary>The first 12 characters of a commit, for the words of a report.</summary>
    public static string ShortSha(string? sha) => sha is { Length: >= MinCommitLength } ? sha[..MinCommitLength] : sha ?? "";

    /// <summary>
    /// Judges every override comment of the pull request. Nothing is read when the key is off. The result lists one entry per override comment (at most
    /// <see cref="MaxEntries"/>), applied or refused with a code; an unreadable API means no override is applied and the limit is listed under Analysis limits, so a check
    /// in <c>error</c> mode keeps blocking.
    /// </summary>
    public static async Task<OverrideEvaluation> EvaluateAsync(OverrideContext context, IOverrideApi api, AnalysisLimits limits, CancellationToken cancellationToken)
    {
        if (!context.Config.Enabled)
            return OverrideEvaluation.None;
        if (context.PullRequestNumber <= 0)
        {
            limits.Record(LimitArea, AnalysisLimitKinds.Skip, "override-unavailable: the run has no pull request number, so no override is applied.");
            return OverrideEvaluation.None;
        }

        var comments = await api.ListCommentsAsync(context.PullRequestNumber, cancellationToken).ConfigureAwait(false);
        if (comments.Failed)
        {
            limits.Record(LimitArea, AnalysisLimitKinds.Skip, "override-unavailable: the pull request's comments could not be read, so no override is applied.");
            return OverrideEvaluation.None;
        }
        if (comments.Capped)
            limits.Record(LimitArea, AnalysisLimitKinds.Cap, "override-comments-capped: the pull request has more comments than the run reads, so a later /eip override-clear may not have been seen and no override is applied.");

        var ordered = comments.Items.OrderBy(c => c.Id).ToList();
        var commands = new List<(OverrideComment Comment, Command Command)>();
        foreach (var comment in ordered)
        {
            if (!string.Equals(comment.UserType, PersonType, StringComparison.Ordinal) || !IsLogin(comment.Login))
                continue;
            if (ParseComment(comment.Body) is { } command)
                commands.Add((comment, command));
        }
        if (commands.Count == 0)
            return OverrideEvaluation.None;
        // Only the newest few commands of each commenter are judged, and then only the newest MaxEntries in all, so that comments of people who cannot override push no real override out.
        var window = commands
            .GroupBy(c => c.Comment.Login!, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => g.OrderBy(c => c.Comment.Id).TakeLast(MaxEntriesPerLogin))
            .OrderBy(c => c.Comment.Id)
            .ToList();
        if (window.Count > MaxEntries)
            window = window.Skip(window.Count - MaxEntries).ToList();
        if (window.Count < commands.Count)
            limits.Record(LimitArea, AnalysisLimitKinds.Cap, "override-entries-capped: the pull request has more override comments than the run judges (the newest 5 of each person and the newest 50 in all), so the older ones are not listed.", commands.Count - window.Count);
        commands = window;

        var pull = await api.GetPullRequestAsync(context.PullRequestNumber, cancellationToken).ConfigureAwait(false);
        if (pull == null)
        {
            limits.Record(LimitArea, AnalysisLimitKinds.Skip, "override-unavailable: the pull request could not be read, so no override is applied.");
            return OverrideEvaluation.None;
        }
        // A pull request run knows its head from the event. A merge queue run reviews a merge commit, so the head is the pull request's own.
        var head = MergeRiskMarkdown.IsFullSha(context.HeadSha) ? context.HeadSha : pull.HeadSha;
        if (!MergeRiskMarkdown.IsFullSha(head))
        {
            limits.Record(LimitArea, AnalysisLimitKinds.Skip, "override-unavailable: the head commit of the pull request is not known, so no override is applied.");
            return OverrideEvaluation.None;
        }
        // A head branch in another repository (or in a deleted one) is a fork: overrides never apply there.
        var isFork = pull.HeadRepository == null || !string.Equals(pull.HeadRepository, context.Repository, StringComparison.OrdinalIgnoreCase);
        var judge = new Judge(context, api, limits, ordered, head!, pull.Author, isFork, cancellationToken);

        // A clear only makes the run stricter, so it is honoured for anyone who is not the author and has write access, and also when the permission cannot be read.
        var clears = new List<(OverrideComment Comment, string Check)>();
        foreach (var (comment, command) in commands.Where(c => c.Command.Clear))
        {
            if (CanonicalCheckId(command.CheckToken) is { } checkId && await judge.MayClearAsync(comment.Login!).ConfigureAwait(false))
                clears.Add((comment, checkId));
        }

        var entries = new List<OverrideEntry>();
        foreach (var (comment, command) in commands.Where(c => !c.Command.Clear))
        {
            var checkId = CanonicalCheckId(command.CheckToken);
            var code = comments.Capped ? OverrideCodes.CommentsCapped : await judge.RefusalAsync(comment, command, checkId).ConfigureAwait(false);
            if (code == null && checkId != null && clears.Any(c => c.Check == checkId && c.Comment.Id > comment.Id))
                code = OverrideCodes.Cleared;
            entries.Add(new OverrideEntry
            {
                Check = checkId ?? UnknownCheck,
                By = comment.Login!,
                CommentId = comment.Id,
                CommentUrl = CommentUrl(context, comment.Id),
                HeadSha = head!,
                Status = code == null ? OverrideCodes.StatusApplied : OverrideCodes.StatusRefused,
                ReasonCode = code,
            });
        }
        return new OverrideEvaluation { Entries = entries };
    }

    /// <summary>The link to a comment of the pull request, or null when the repository or the number is not valid.</summary>
    public static string? CommentUrl(OverrideContext context, long commentId)
    {
        var pull = RelatedPullRequestsMarkdown.PullRequestUrl(context.Repository, context.PullRequestNumber, context.ServerUrl);
        return pull == null ? null : string.Create(CultureInfo.InvariantCulture, $"{pull}#issuecomment-{commentId}");
    }

    /// <summary>The judgement of one comment: the checks of the design's list, in order, each with its fixed code.</summary>
    private sealed class Judge
    {
        private readonly OverrideContext _context;
        private readonly IOverrideApi _api;
        private readonly AnalysisLimits _limits;
        private readonly IReadOnlyList<OverrideComment> _comments;
        private readonly string _head;
        private readonly string? _author;
        private readonly bool _isFork;
        private readonly CancellationToken _token;
        private readonly Dictionary<string, string?> _eligibility = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, OverrideReview>? _latestReviews;
        private bool _reviewsFailed;
        private HashSet<string>? _ownerLogins;
        private List<string>? _ownerTeams;

        public Judge(OverrideContext context, IOverrideApi api, AnalysisLimits limits, IReadOnlyList<OverrideComment> comments, string head, string? author, bool isFork, CancellationToken token)
        {
            _context = context;
            _api = api;
            _limits = limits;
            _comments = comments;
            _head = head;
            _author = author;
            _isFork = isFork;
            _token = token;
        }

        /// <summary>The refusal code of an override comment, or null when it is applied.</summary>
        public async Task<string?> RefusalAsync(OverrideComment comment, Command command, string? checkId)
        {
            if (_isFork)
                return OverrideCodes.Fork;
            if (IsEdited(comment))
                return OverrideCodes.Edited;
            if (checkId == null || !_context.Config.Checks.Contains(checkId, StringComparer.Ordinal))
                return OverrideCodes.NotOverridable;
            if (!_context.RunningChecks.Contains(checkId))
                return OverrideCodes.CheckOff;
            switch (MatchCommit(command.Commit, _head))
            {
                case CommitMatch.Malformed:
                    return OverrideCodes.BadCommit;
                case CommitMatch.Other:
                    return OverrideCodes.StaleHead;
            }
            if (await EligibleAsync(comment.Login!).ConfigureAwait(false) is { } refusal)
                return refusal;
            var confirmed = _comments.Any(c => IsConfirmation(c, comment, checkId, _head));
            return confirmed ? null : OverrideCodes.NoConfirmation;
        }

        /// <summary>True when a clear by <paramref name="login"/> counts: not the author, and not known to lack write access. An unreadable permission does not stop a clear.</summary>
        public async Task<bool> MayClearAsync(string login)
        {
            if (_author == null || string.Equals(login, _author, StringComparison.OrdinalIgnoreCase))
                return false;
            return await _api.HasWriteAccessAsync(login, _token).ConfigureAwait(false) != false;
        }

        /// <summary>Null when <paramref name="login"/> may override, otherwise the code of the refusal. The answer is kept per login.</summary>
        public async Task<string?> EligibleAsync(string login)
        {
            if (_eligibility.TryGetValue(login, out var known))
                return known;
            var answer = await ComputeEligibilityAsync(login).ConfigureAwait(false);
            _eligibility[login] = answer;
            return answer;
        }

        private async Task<string?> ComputeEligibilityAsync(string login)
        {
            if (_author == null || string.Equals(login, _author, StringComparison.OrdinalIgnoreCase))
                return OverrideCodes.IsAuthor;
            // A review or a listing is not permission by itself: on a public repository anyone can leave an approving review.
            var write = await _api.HasWriteAccessAsync(login, _token).ConfigureAwait(false);
            if (write != true)
            {
                if (write == null)
                    _limits.Record(LimitArea, AnalysisLimitKinds.Skip, "override-permission-unavailable: the permission of a person who commented an override could not be read, so that override is refused.");
                return OverrideCodes.NoWriteAccess;
            }
            if (_context.Config.AllowedUsers.Contains(login, StringComparer.OrdinalIgnoreCase))
                return null;
            if (await IsApproverAsync(login).ConfigureAwait(false))
                return null;
            LoadOwners();
            if (_ownerLogins!.Contains(login))
                return null;
            if (_ownerTeams!.Count > 0)
            {
                var unresolved = false;
                foreach (var team in _ownerTeams)
                {
                    var slash = team.IndexOf('/');
                    var member = await _api.IsTeamMemberAsync(team[..slash], team[(slash + 1)..], login, _token).ConfigureAwait(false);
                    if (member == true)
                        return null;
                    if (member == null)
                        unresolved = true;
                }
                if (unresolved)
                    return OverrideCodes.TeamUnresolved;
            }
            return OverrideCodes.NotApprover;
        }

        /// <summary>True when the newest review of <paramref name="login"/> is an approval of the head commit.</summary>
        private async Task<bool> IsApproverAsync(string login)
        {
            if (_latestReviews == null && !_reviewsFailed)
            {
                var reviews = await _api.ListReviewsAsync(_context.PullRequestNumber, _token).ConfigureAwait(false);
                if (reviews.Failed)
                {
                    _reviewsFailed = true;
                    _limits.Record(LimitArea, AnalysisLimitKinds.Skip, "override-unavailable: the pull request's reviews could not be read, so an approval is not counted.");
                }
                else if (reviews.Capped)
                {
                    // The newest reviews are the ones that are missing, and one of them may withdraw an approval: no approval is counted.
                    _reviewsFailed = true;
                    _limits.Record(LimitArea, AnalysisLimitKinds.Cap, "override-comments-capped: the pull request has more reviews than the run reads, so a later review may have withdrawn an approval and no approval is counted.");
                }
                else
                {
                    _latestReviews = new Dictionary<string, OverrideReview>(StringComparer.OrdinalIgnoreCase);
                    foreach (var review in reviews.Items.OrderBy(r => r.Id))
                    {
                        if (review.Login != null)
                            _latestReviews[review.Login] = review;
                    }
                }
            }
            return _latestReviews != null
                && _latestReviews.TryGetValue(login, out var latest)
                && string.Equals(latest.State, "APPROVED", StringComparison.Ordinal)
                && string.Equals(latest.CommitId, _head, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The code owners of the changed files, from CODEOWNERS at the base commit: logins (compared without regard to case) and teams as <c>&lt;org&gt;/&lt;team&gt;</c>.
        /// When a changed file has a name that is not valid UTF-8 (<see cref="GitQuotedPath.IsLossy"/>), its real folders cannot be read from the name, so
        /// CODEOWNERS could name the wrong owner for it: nobody counts as a code owner then, and only the allowlist and approvals can grant an override.
        /// </summary>
        private void LoadOwners()
        {
            if (_ownerLogins != null)
                return;
            _ownerLogins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _ownerTeams = [];
            var owners = _context.ChangedFiles.Any(GitQuotedPath.IsLossy)
                ? CodeownersOwners.None
                : CodeownersOwnership.OwnersOf(_context.CodeownersText, _context.ChangedFiles);
            foreach (var login in owners.Logins)
            {
                if (IsLogin(login))
                    _ownerLogins.Add(login);
            }
            foreach (var team in owners.Teams)
            {
                if (IsTeamName(team) && !_ownerTeams.Contains(team, StringComparer.OrdinalIgnoreCase))
                    _ownerTeams.Add(team);
            }
        }
    }

    private static readonly Regex TeamPattern = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,38}/[A-Za-z0-9_-]{1,100}\z", RegexOptions.CultureInvariant, MatchTimeout);

    private static bool IsTeamName(string text) => TeamPattern.IsMatch(text);

    /// <summary>
    /// Applies the applied overrides to the findings. An override of a check suppresses that check's findings (<c>SuppressionSource</c> <c>override</c>) and nothing else:
    /// <paramref name="checkOfFinding"/> names the check of a finding, or null for a finding that belongs to no pre-merge check, and such a finding (a secret, an
    /// <c>EIP-Policy-Lock</c> finding, a configuration note) is never touched. A check that has a secret or a <c>Blocker</c> finding is not overridden: its entry becomes a
    /// refusal with <see cref="OverrideCodes.NotOverridable"/> and its findings stay active.
    /// </summary>
    public static (IReadOnlyList<Finding> Findings, OverrideEvaluation Evaluation) Apply(IReadOnlyList<Finding> findings, OverrideEvaluation evaluation, Func<Finding, string?> checkOfFinding)
    {
        var applied = evaluation.AppliedByCheck;
        if (applied.Count == 0)
            return (findings, evaluation);

        var refusedChecks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var checkId in applied.Keys)
        {
            if (findings.Any(f => checkOfFinding(f) == checkId && !f.IsSuppressed && (f.Severity == Severity.Blocker || SecretFindings.IsSecret(f))))
                refusedChecks.Add(checkId);
        }

        var result = new List<Finding>(findings.Count);
        foreach (var finding in findings)
        {
            var checkId = checkOfFinding(finding);
            if (checkId != null && applied.TryGetValue(checkId, out var entry) && !refusedChecks.Contains(checkId) && !finding.IsSuppressed
                && finding.Severity != Severity.Blocker && !SecretFindings.IsSecret(finding))
            {
                result.Add(finding with
                {
                    IsSuppressed = true,
                    SuppressionSource = SuppressionSourceName,
                    SuppressionReason = $"Overridden by {entry.By} on commit {ShortSha(entry.HeadSha)}"
                });
            }
            else
            {
                result.Add(finding);
            }
        }

        var entries = evaluation.Entries
            .Select(e => e.Status == OverrideCodes.StatusApplied && refusedChecks.Contains(e.Check)
                ? e with { Status = OverrideCodes.StatusRefused, ReasonCode = OverrideCodes.NotOverridable }
                : e)
            .ToList();
        return (result, new OverrideEvaluation { Entries = entries });
    }

    /// <summary>The <see cref="Finding.SuppressionSource"/> of a finding that an override suppresses.</summary>
    public const string SuppressionSourceName = "override";

    /// <summary>The words of the Pre-merge checks row of an overridden check.</summary>
    public static string OverriddenWhy(OverrideEntry entry) => $"Overridden by {entry.By} on commit {ShortSha(entry.HeadSha)}: see the comment.";
}
