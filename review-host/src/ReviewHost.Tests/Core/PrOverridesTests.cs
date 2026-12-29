using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The one-pull-request override of a pre-merge check (<c>prHygiene.overrides</c>, <c>/eip override</c>): the comment parser, the commit rule, the check-name folding,
/// who may override, what the run does with a wrong commit, a new push, an edited comment, a check that cannot be overridden and a missing confirmation, and what an applied
/// override changes in the findings, the Pre-merge checks table and the merge risk.
/// </summary>
public class PrOverridesTests
{
    private const string Head = "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678";
    private const string OldHead = "0123456789abcdef0123456789abcdef01234567";
    private const string Repo = "acme-co/acme-orders-web";
    private const string Author = "sam-author";
    private const string Approver = "rita-reviewer";
    private const string Reason = "Release train, the scope is declared in the linked ticket";
    private const string Created = "2030-01-01T10:00:00Z";
    private const string Edited = "2030-01-01T10:05:00Z";

    /// <summary>A stub of the GitHub reads. Counts every call so a test can show that nothing was read.</summary>
    private sealed class StubApi : IOverrideApi
    {
        public List<OverrideComment> Comments { get; } = [];
        public List<OverrideReview> Reviews { get; } = [];
        public HashSet<string> Writers { get; } = new(StringComparer.OrdinalIgnoreCase) { Approver, "carl-code-owner", "ada-allowed", "tess-team-member" };
        public HashSet<string> TeamMembers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? PullAuthor { get; set; } = Author;
        public string? HeadRepository { get; set; } = Repo;
        public bool PullFails { get; set; }
        public bool CommentsFail { get; set; }
        public bool CommentsCapped { get; set; }
        public string? PullHead { get; set; } = Head;
        public bool ReviewsCapped { get; set; }
        public bool PermissionUnknown { get; set; }
        public HashSet<string> PermissionUnknownFor { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool TeamUnknown { get; set; }
        public int Calls { get; private set; }

        public Task<OverridePullRequest?> GetPullRequestAsync(int pullRequest, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<OverridePullRequest?>(PullFails ? null : new OverridePullRequest(PullAuthor, HeadRepository, PullHead));
        }

        public Task<OverridePageResult<OverrideComment>> ListCommentsAsync(int pullRequest, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new OverridePageResult<OverrideComment>(Comments, CommentsCapped, CommentsFail));
        }

        public Task<OverridePageResult<OverrideReview>> ListReviewsAsync(int pullRequest, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new OverridePageResult<OverrideReview>(Reviews, ReviewsCapped, false));
        }

        public Task<bool?> HasWriteAccessAsync(string login, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<bool?>(PermissionUnknown || PermissionUnknownFor.Contains(login) ? null : Writers.Contains(login));
        }

        public Task<bool?> IsTeamMemberAsync(string organisation, string team, string login, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<bool?>(TeamUnknown ? null : TeamMembers.Contains($"{organisation}/{team}:{login}"));
        }
    }

    private static PrOverridesRule Rule(params string[] checks) => new() { Enabled = true, Checks = checks };

    private static OverrideContext Context(PrOverridesRule? rule = null, string? codeowners = null, string? head = Head, IReadOnlyList<string>? changed = null) => new()
    {
        Config = rule ?? Rule("scope", "description"),
        RunningChecks = new HashSet<string> { "title", "description", "linked-work-item", "linked-issue", "scope", "docstrings" },
        HeadSha = head,
        PullRequestNumber = 7,
        Repository = Repo,
        ServerUrl = "https://github.com",
        CodeownersText = codeowners,
        ChangedFiles = changed ?? ["src/Orders/Cart.cs"],
    };

    private static OverrideComment Person(long id, string login, string body, string? updated = null) =>
        new(id, login, "User", body, Created, updated ?? Created);

    private static OverrideComment Confirmation(long id, string check, long commentId, string head = Head, string login = PrOverrides.ConfirmationLogin, string? updated = null) =>
        new(id, login, "Bot", $"Override accepted.\n{PrOverrides.Marker(check, commentId, head)}", Created, updated ?? Created);

    private static string Command(string check = "scope", string commit = "a1b2c3d4e5f6", string reason = Reason) => $"/eip override {check}@{commit} {reason}";

    private static async Task<OverrideEvaluation> Evaluate(StubApi api, OverrideContext? context = null, AnalysisLimits? limits = null) =>
        await PrOverrides.EvaluateAsync(context ?? Context(), api, limits ?? new AnalysisLimits(), CancellationToken.None);

    /// <summary>An approver's override comment, its confirmation and the approval of the head commit.</summary>
    private static StubApi Approved(string check = "scope", string commit = "a1b2c3d4e5f6", string login = Approver)
    {
        var api = new StubApi();
        api.Comments.Add(Person(10, login, Command(check, commit)));
        api.Comments.Add(Confirmation(11, PrOverrides.CanonicalCheckId(check) ?? check, 10));
        api.Reviews.Add(new OverrideReview(1, login, "APPROVED", Head));
        return api;
    }

    private static string? Code(OverrideEvaluation evaluation) => Assert.Single(evaluation.Entries).ReasonCode;

    // ---- the comment parser ----

    [Fact]
    public void ParseComment_ReadsAnOverrideAndAClear_AndNothingElse()
    {
        var command = PrOverrides.ParseComment($"  /eip override Scope@a1b2c3d4e5f6 {Reason}  \n");
        Assert.NotNull(command);
        Assert.False(command!.Clear);
        Assert.Equal("Scope", command.CheckToken);
        Assert.Equal("a1b2c3d4e5f6", command.Commit);
        Assert.Equal(Reason, command.Reason);

        var clear = PrOverrides.ParseComment("/eip override-clear scope");
        Assert.NotNull(clear);
        Assert.True(clear!.Clear);
        Assert.Equal("scope", clear.CheckToken);
        Assert.Null(clear.Commit);

        Assert.Null(PrOverrides.ParseComment(null));
        Assert.Null(PrOverrides.ParseComment("looks good, /eip override scope@a1b2c3d4e5f6 " + Reason));
        Assert.Null(PrOverrides.ParseComment("/eip overridescope@a1b2c3d4e5f6 " + Reason));
        Assert.Null(PrOverrides.ParseComment("/eip override scope " + Reason));
    }

    [Theory]
    [InlineData("")]
    [InlineData("too short")]
    public void ParseComment_RequiresAReason(string reason)
    {
        Assert.Null(PrOverrides.ParseComment($"/eip override scope@a1b2c3d4e5f6 {reason}"));
        Assert.Null(PrOverrides.ParseComment($"/eip override scope@a1b2c3d4e5f6{(reason.Length == 0 ? "" : " ")}{reason}"));
    }

    [Fact]
    public void ParseComment_CapsTheReasonAndTheComment_AndTakesOneLineOnly()
    {
        Assert.NotNull(PrOverrides.ParseComment(Command(reason: new string('r', PrOverrides.MaxReasonLength))));
        Assert.Null(PrOverrides.ParseComment(Command(reason: new string('r', PrOverrides.MaxReasonLength + 1))));
        Assert.Null(PrOverrides.ParseComment(Command(reason: new string('r', PrOverrides.MaxCommentLength))));
        Assert.Null(PrOverrides.ParseComment(Command() + "\nand then a second line"));
        Assert.Null(PrOverrides.ParseComment("first line\n" + Command()));
        Assert.Null(PrOverrides.ParseComment(Command() + "\r\n/eip override title@a1b2c3d4e5f6 " + Reason));
    }

    // ---- the check name ----

    [Theory]
    [InlineData("scope", "scope")]
    [InlineData("SCOPE", "scope")]
    [InlineData("Scope", "scope")]
    [InlineData("sc​ope", "scope")]
    [InlineData("s‍c⁠o﻿pe", "scope")]
    [InlineData("ｓｃｏｐｅ", "scope")]
    [InlineData("linked-work-item", "linked-work-item")]
    [InlineData("linked_work_item", "linked-work-item")]
    [InlineData("LinkedWorkItem", "linked-work-item")]
    [InlineData("linked-ISSUE", "linked-issue")]
    [InlineData("Title", "title")]
    [InlineData("description", "description")]
    public void CanonicalCheckId_FoldsCaseInvisibleCharactersAndCompatibilityForms(string text, string expected) =>
        Assert.Equal(expected, PrOverrides.CanonicalCheckId(text));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("secrets")]
    [InlineData("SecretScan")]
    [InlineData("secret-scan")]
    [InlineData("gate")]
    [InlineData("EIP-Policy-Lock")]
    [InlineData("policy-lock")]
    [InlineData("all")]
    [InlineData("*")]
    [InlineData("scopes")]
    [InlineData("​")]
    public void CanonicalCheckId_IsNullForAnythingThatIsNotOneOfTheFiveChecks(string? text) =>
        Assert.Null(PrOverrides.CanonicalCheckId(text));

    // ---- the commit ----

    [Theory]
    [InlineData("a1b2c3d4e5f6", PrOverrides.CommitMatch.Head)]
    [InlineData("A1B2C3D4E5F6", PrOverrides.CommitMatch.Head)]
    [InlineData(Head, PrOverrides.CommitMatch.Head)]
    [InlineData("a1b2c3d4e5f6071", PrOverrides.CommitMatch.Head)]
    [InlineData("a1b2c3d4e5f0", PrOverrides.CommitMatch.Other)]
    [InlineData("0123456789ab", PrOverrides.CommitMatch.Other)]
    [InlineData("a1b2c3d4e5f", PrOverrides.CommitMatch.Malformed)]
    [InlineData("a1b2c3d", PrOverrides.CommitMatch.Malformed)]
    [InlineData("a", PrOverrides.CommitMatch.Malformed)]
    [InlineData("a1b2c3d4e5f6g", PrOverrides.CommitMatch.Malformed)]
    [InlineData("HEAD", PrOverrides.CommitMatch.Malformed)]
    [InlineData("a1b2c3d4e5f60718293a4b5c6d7e8f90123456789", PrOverrides.CommitMatch.Malformed)]
    public void MatchCommit_AcceptsOnlyTwelveToFortyHexCharactersThatStartTheHead(string commit, PrOverrides.CommitMatch expected) =>
        Assert.Equal(expected, PrOverrides.MatchCommit(commit, Head));

    [Fact]
    public void MatchCommit_IsOtherWhenTheRunHasNoFullHead()
    {
        Assert.Equal(PrOverrides.CommitMatch.Other, PrOverrides.MatchCommit("a1b2c3d4e5f6", null));
        Assert.Equal(PrOverrides.CommitMatch.Other, PrOverrides.MatchCommit("a1b2c3d4e5f6", "a1b2c3d4e5f6"));
    }

    [Theory]
    [InlineData("refs/heads/gh-readonly-queue/master/pr-42-a1b2c3d4e5f60718293a4b5c6d7e8f9012345678", 42)]
    [InlineData("gh-readonly-queue/release/2030/pr-7-a1b2c3d4e5f60718293a4b5c6d7e8f9012345678", 7)]
    [InlineData("refs/heads/gh-readonly-queue/feature/pr-3-x/pr-9-a1b2c3d4e5f60718293a4b5c6d7e8f9012345678", 9)]
    public void ParseMergeQueueRef_ReadsOnlyTheNumberFromTheEndOfTheName(string refName, int number) =>
        Assert.Equal(number, PrOverrides.ParseMergeQueueRef(refName));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("refs/pull/7/merge")]
    [InlineData("refs/heads/pr-7-A1B2C3D4E5F60718293A4B5C6D7E8F9012345678")]
    [InlineData("refs/heads/pr-7-a1b2c3d4e5f6")]
    [InlineData("refs/heads/pr-0-a1b2c3d4e5f60718293a4b5c6d7e8f9012345678")]
    [InlineData("refs/heads/pr-7-a1b2c3d4e5f60718293a4b5c6d7e8f9012345678\n")]
    [InlineData("refs/heads/pr-99999999999-a1b2c3d4e5f60718293a4b5c6d7e8f9012345678")]
    public void ParseMergeQueueRef_IsNullForAnyOtherName(string? refName) => Assert.Null(PrOverrides.ParseMergeQueueRef(refName));

    [Fact]
    public async Task Evaluate_OnAMergeQueueRun_JudgesAgainstTheHeadOfThePullRequest_NotTheQueueCommit()
    {
        // The run has no head of its own (it reviews a merge commit); the head is the pull request's.
        var api = Approved();
        var context = Context(head: null);
        var entry = Assert.Single((await Evaluate(api, context)).Entries);
        Assert.Equal(OverrideCodes.StatusApplied, entry.Status);
        Assert.Equal(Head, entry.HeadSha);

        // A comment that names the queue's commit, or an older head, is stale, as on a pull request run.
        var stale = Approved(commit: OldHead[..12]);
        Assert.Equal(OverrideCodes.StaleHead, Code(await Evaluate(stale, Context(head: null))));

        // The pull request's head could not be read: nothing is applied.
        var unknown = Approved();
        unknown.PullHead = null;
        var limits = new AnalysisLimits();
        Assert.Empty((await Evaluate(unknown, Context(head: null), limits)).Entries);
        Assert.NotEmpty(limits.Snapshot());
    }

    // ---- the confirmation ----

    [Fact]
    public void IsConfirmation_NeedsTheBotAccount_TheMarkerExactly_ANewerComment_AndNoEdit()
    {
        var command = Person(10, Approver, Command());
        Assert.True(PrOverrides.IsConfirmation(Confirmation(11, "scope", 10), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(Confirmation(11, "scope", 10, login: "mallory"), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(Confirmation(11, "scope", 10, login: "github-actions"), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(Confirmation(9, "scope", 10), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(new OverrideComment(11, PrOverrides.ConfirmationLogin, "User", PrOverrides.Marker("scope", 10, Head), Created, Created), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(Confirmation(11, "scope", 10, updated: Edited), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(Confirmation(11, "scope", 99), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(Confirmation(11, "title", 10), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(Confirmation(11, "scope", 10, head: OldHead), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(new OverrideComment(11, PrOverrides.ConfirmationLogin, "Bot", "no marker here", Created, Created), command, "scope", Head));
        Assert.False(PrOverrides.IsConfirmation(new OverrideComment(11, PrOverrides.ConfirmationLogin, "Bot", $"quoted: > {PrOverrides.Marker("scope", 10, Head)}", Created, Created), command, "scope", Head));
    }

    // ---- who may override ----

    [Fact]
    public async Task Evaluate_AppliesTheOverrideOfAnApproverWhoCommentedTheCurrentHead()
    {
        var evaluation = await Evaluate(Approved());
        var entry = Assert.Single(evaluation.Entries);
        Assert.Equal(OverrideCodes.StatusApplied, entry.Status);
        Assert.Null(entry.ReasonCode);
        Assert.Equal("scope", entry.Check);
        Assert.Equal(Approver, entry.By);
        Assert.Equal(10, entry.CommentId);
        Assert.Equal(Head, entry.HeadSha);
        Assert.Equal($"https://github.com/{Repo}/pull/7#issuecomment-10", entry.CommentUrl);
        Assert.True(evaluation.AppliedByCheck.ContainsKey("scope"));
    }

    [Fact]
    public async Task Evaluate_MakesNoCallAndKeepsNothing_WhenTheKeyIsOff()
    {
        var api = Approved();
        var evaluation = await Evaluate(api, Context(new PrOverridesRule { Enabled = false, Checks = ["scope"] }));
        Assert.Empty(evaluation.Entries);
        Assert.Equal(0, api.Calls);
    }

    [Fact]
    public async Task Evaluate_AppliesNothing_WhenNoCommentHoldsACommand()
    {
        var api = new StubApi();
        api.Comments.Add(Person(1, Approver, "Looks good to me."));
        var evaluation = await Evaluate(api);
        Assert.Empty(evaluation.Entries);
    }

    [Fact]
    public async Task Evaluate_RefusesAWrongCommit_AsAStaleHead()
    {
        var evaluation = await Evaluate(Approved(commit: "0123456789ab"));
        Assert.Equal(OverrideCodes.StaleHead, Code(evaluation));
        Assert.Empty(evaluation.AppliedByCheck);
    }

    [Fact]
    public async Task Evaluate_VoidsAnOverride_WhenANewCommitWasPushed()
    {
        // The override named the old head and was confirmed for it; the run now sees a newer head.
        var api = new StubApi();
        api.Comments.Add(Person(10, Approver, Command(commit: OldHead[..12])));
        api.Comments.Add(Confirmation(11, "scope", 10, OldHead));
        api.Reviews.Add(new OverrideReview(1, Approver, "APPROVED", OldHead));
        var evaluation = await Evaluate(api);
        Assert.Equal(OverrideCodes.StaleHead, Code(evaluation));
        Assert.Empty(evaluation.AppliedByCheck);
    }

    [Fact]
    public async Task Evaluate_IgnoresAConfirmationOfAnOlderHead_WhenTheCommentNamesTheNewHead()
    {
        var api = new StubApi();
        api.Comments.Add(Person(10, Approver, Command()));
        api.Comments.Add(Confirmation(11, "scope", 10, OldHead));
        api.Reviews.Add(new OverrideReview(1, Approver, "APPROVED", Head));
        Assert.Equal(OverrideCodes.NoConfirmation, Code(await Evaluate(api)));
    }

    [Theory]
    [InlineData("a1b2c3d")]
    [InlineData("a1b2c3d4e5f")]
    [InlineData("not-a-hash")]
    [InlineData("a1b2c3d4e5f6zz")]
    public async Task Evaluate_RefusesAShortOrMalformedCommit(string commit)
    {
        var evaluation = await Evaluate(Approved(commit: commit));
        Assert.Equal(OverrideCodes.BadCommit, Code(evaluation));
    }

    [Fact]
    public async Task Evaluate_AcceptsALongerCommitAndUppercaseHex()
    {
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(Approved(commit: Head))).Entries).Status);
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(Approved(commit: "A1B2C3D4E5F6"))).Entries).Status);
    }

    [Fact]
    public async Task Evaluate_RefusesACheckThatIsNotListed_AndCheckNamesThatAreNotChecks()
    {
        var onlyScope = Context(Rule("scope"));
        Assert.Equal(OverrideCodes.NotOverridable, Code(await Evaluate(Approved("title"), onlyScope)));
        foreach (var name in new[] { "secrets", "SecretScan", "secret-scan", "policy-lock", "EIP-Policy-Lock", "all", "*", "gate" })
        {
            var evaluation = await Evaluate(Approved(name));
            Assert.Equal(OverrideCodes.NotOverridable, Code(evaluation));
            Assert.Equal(PrOverrides.UnknownCheck, evaluation.Entries[0].Check);
            Assert.Empty(evaluation.AppliedByCheck);
        }
    }

    [Theory]
    [InlineData("SCOPE")]
    [InlineData("Scope")]
    [InlineData("sc​ope")]
    [InlineData("s‍c⁠o﻿pe")]
    [InlineData("ｓｃｏｐｅ")]
    public async Task Evaluate_ReadsASpoofedSpellingOfAListedCheckAsThatCheck_ButOnlyThatCheck(string spelling)
    {
        var api = new StubApi();
        api.Comments.Add(Person(10, Approver, Command(spelling)));
        api.Comments.Add(Confirmation(11, "scope", 10));
        api.Reviews.Add(new OverrideReview(1, Approver, "APPROVED", Head));
        var evaluation = await Evaluate(api);
        Assert.Equal("scope", Assert.Single(evaluation.Entries).Check);
        Assert.Equal(OverrideCodes.StatusApplied, evaluation.Entries[0].Status);
    }

    [Fact]
    public async Task Evaluate_DoesNotLetASpoofedNameReachACheckThatIsNotListed()
    {
        // "title" is a real check but not in this policy's list: a spoofed spelling of it is refused the same way.
        var evaluation = await Evaluate(Approved("T​ITLE"), Context(Rule("scope")));
        Assert.Equal("title", evaluation.Entries[0].Check);
        Assert.Equal(OverrideCodes.NotOverridable, evaluation.Entries[0].ReasonCode);
    }

    [Fact]
    public async Task Evaluate_RefusesACheckThatIsOffInThePolicy()
    {
        var context = Context() with { RunningChecks = new HashSet<string> { "description" } };
        Assert.Equal(OverrideCodes.CheckOff, Code(await Evaluate(Approved(), context)));
    }

    [Fact]
    public async Task Evaluate_AppliesNothingWithoutAConfirmation_OrWithAForgedOne()
    {
        var none = Approved();
        none.Comments.RemoveAll(c => c.Id == 11);
        Assert.Equal(OverrideCodes.NoConfirmation, Code(await Evaluate(none)));

        var forged = Approved();
        forged.Comments.RemoveAll(c => c.Id == 11);
        forged.Comments.Add(Confirmation(11, "scope", 10, login: "mallory"));
        Assert.Equal(OverrideCodes.NoConfirmation, Code(await Evaluate(forged)));

        var asPerson = Approved();
        asPerson.Comments.RemoveAll(c => c.Id == 11);
        asPerson.Comments.Add(Person(11, Approver, PrOverrides.Marker("scope", 10, Head)));
        Assert.Equal(OverrideCodes.NoConfirmation, Code(await Evaluate(asPerson)));

        var edited = Approved();
        edited.Comments.RemoveAll(c => c.Id == 11);
        edited.Comments.Add(Confirmation(11, "scope", 10, updated: Edited));
        Assert.Equal(OverrideCodes.NoConfirmation, Code(await Evaluate(edited)));

        var older = Approved();
        older.Comments.RemoveAll(c => c.Id == 11);
        older.Comments.Add(Confirmation(9, "scope", 10));
        Assert.Equal(OverrideCodes.NoConfirmation, Code(await Evaluate(older)));
    }

    [Fact]
    public async Task Evaluate_RefusesAnEditedOverrideComment()
    {
        var api = new StubApi();
        api.Comments.Add(Person(10, Approver, Command(), Edited));
        api.Comments.Add(Confirmation(11, "scope", 10));
        api.Reviews.Add(new OverrideReview(1, Approver, "APPROVED", Head));
        Assert.Equal(OverrideCodes.Edited, Code(await Evaluate(api)));
    }

    [Fact]
    public async Task Evaluate_IgnoresACommentOfABot_AndOfAnInvalidLogin()
    {
        var api = Approved();
        api.Comments[0] = new OverrideComment(10, Approver, "Bot", Command(), Created, Created);
        Assert.Empty((await Evaluate(api)).Entries);

        var odd = Approved();
        odd.Comments[0] = new OverrideComment(10, "bad login!", "User", Command(), Created, Created);
        Assert.Empty((await Evaluate(odd)).Entries);
    }

    [Fact]
    public async Task Evaluate_RefusesThePullRequestAuthor_EvenWithWriteAccessAndAnApproval()
    {
        var api = Approved(login: Author);
        api.Writers.Add(Author);
        Assert.Equal(OverrideCodes.IsAuthor, Code(await Evaluate(api)));

        var upper = Approved(login: Author.ToUpperInvariant());
        upper.Writers.Add(Author);
        Assert.Equal(OverrideCodes.IsAuthor, Code(await Evaluate(upper)));
    }

    [Fact]
    public async Task Evaluate_RefusesAPersonWithoutWriteAccess_EvenWithAnApprovingReview()
    {
        // On a public repository anyone can leave an approving review, so an approval is not permission.
        var api = Approved(login: "randy-reader");
        var evaluation = await Evaluate(api);
        Assert.Equal(OverrideCodes.NoWriteAccess, Code(evaluation));
    }

    [Fact]
    public async Task Evaluate_RefusesWhenThePermissionCannotBeRead_AndSaysSoUnderAnalysisLimits()
    {
        var api = Approved();
        api.PermissionUnknown = true;
        var limits = new AnalysisLimits();
        var evaluation = await Evaluate(api, limits: limits);
        Assert.Equal(OverrideCodes.NoWriteAccess, Code(evaluation));
        Assert.Contains(limits.Snapshot(), l => l.Area == PrOverrides.LimitArea && l.Detail.StartsWith("override-permission-unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Evaluate_RefusesAWriterWhoIsNotAnApprover()
    {
        var api = Approved();
        api.Reviews.Clear();
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(api)));
    }

    [Theory]
    [InlineData("COMMENTED", Head)]
    [InlineData("CHANGES_REQUESTED", Head)]
    [InlineData("DISMISSED", Head)]
    [InlineData("APPROVED", OldHead)]
    public async Task Evaluate_CountsOnlyAnApprovalOfTheCurrentHead(string state, string commit)
    {
        var api = Approved();
        api.Reviews.Clear();
        api.Reviews.Add(new OverrideReview(1, Approver, state, commit));
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(api)));
    }

    [Fact]
    public async Task Evaluate_UsesTheNewestReviewOfAPerson()
    {
        var api = Approved();
        api.Reviews.Add(new OverrideReview(2, Approver, "COMMENTED", Head));
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(api)));

        var changes = Approved();
        changes.Reviews.Add(new OverrideReview(2, Approver, "CHANGES_REQUESTED", Head));
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(changes)));

        var again = Approved();
        again.Reviews.Insert(0, new OverrideReview(0, Approver, "CHANGES_REQUESTED", Head));
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(again)).Entries).Status);
    }

    [Fact]
    public async Task Evaluate_AcceptsAllowedUsersAndCodeOwners_WithoutAnApproval()
    {
        var allowed = Approved(login: "ada-allowed");
        allowed.Reviews.Clear();
        var rule = new PrOverridesRule { Enabled = true, Checks = ["scope"], AllowedUsers = ["Ada-Allowed"] };
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(allowed, Context(rule))).Entries).Status);

        var owner = Approved(login: "carl-code-owner");
        owner.Reviews.Clear();
        var context = Context(codeowners: "# owners\n* @someone-else\nsrc/Orders/ @Carl-Code-Owner\n");
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(owner, context)).Entries).Status);

        var notOwner = Approved(login: "carl-code-owner");
        notOwner.Reviews.Clear();
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(notOwner, Context(codeowners: "docs/ @carl-code-owner\n"))));
    }

    [Fact]
    public async Task Evaluate_ResolvesATeamOwner_OrReportsThatItCouldNot()
    {
        const string codeowners = "src/ @acme-co/orders-team\n";
        var member = Approved(login: "tess-team-member");
        member.Reviews.Clear();
        member.TeamMembers.Add("acme-co/orders-team:tess-team-member");
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(member, Context(codeowners: codeowners))).Entries).Status);

        var outsider = Approved(login: "tess-team-member");
        outsider.Reviews.Clear();
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(outsider, Context(codeowners: codeowners))));

        var unknown = Approved(login: "tess-team-member");
        unknown.Reviews.Clear();
        unknown.TeamUnknown = true;
        Assert.Equal(OverrideCodes.TeamUnresolved, Code(await Evaluate(unknown, Context(codeowners: codeowners))));
    }

    [Fact]
    public async Task Evaluate_RefusesEveryOverrideOnAForkPullRequest()
    {
        var api = Approved();
        api.HeadRepository = "mallory/acme-orders-web";
        Assert.Equal(OverrideCodes.Fork, Code(await Evaluate(api)));

        var deleted = Approved();
        deleted.HeadRepository = null;
        Assert.Equal(OverrideCodes.Fork, Code(await Evaluate(deleted)));
    }

    [Fact]
    public async Task Evaluate_AppliesNothing_AndSaysSo_WhenGitHubCannotBeRead()
    {
        var limits = new AnalysisLimits();
        var comments = Approved();
        comments.CommentsFail = true;
        Assert.Empty((await Evaluate(comments, limits: limits)).Entries);

        var pull = Approved();
        pull.PullFails = true;
        Assert.Empty((await Evaluate(pull, limits: limits)).Entries);

        Assert.Equal(2, limits.Snapshot().Count(l => l.Area == PrOverrides.LimitArea && l.Detail.StartsWith("override-unavailable", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Evaluate_SaysWhenTheCommentsWereCapped()
    {
        var api = Approved();
        api.CommentsCapped = true;
        var limits = new AnalysisLimits();
        await Evaluate(api, limits: limits);
        Assert.Contains(limits.Snapshot(), l => l.Detail.StartsWith("override-comments-capped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Evaluate_DoesNothing_WhenTheRunHasNoFullHeadOrNoPullRequestNumber()
    {
        var limits = new AnalysisLimits();
        var noHead = Approved();
        noHead.PullHead = null;
        Assert.Empty((await Evaluate(noHead, Context(head: "a1b2c3"), limits)).Entries);
        Assert.Empty((await Evaluate(Approved(), Context() with { PullRequestNumber = 0 }, limits)).Entries);
        Assert.Equal(2, limits.Snapshot().Count);
    }

    [Fact]
    public async Task Evaluate_JudgesAtMostFiftyOverrideComments_AndCountsTheRest()
    {
        var api = new StubApi();
        for (var i = 0; i < PrOverrides.MaxEntries + 5; i++)
            api.Comments.Add(Person(100 + i, $"reader-{i}", Command()));
        var limits = new AnalysisLimits();
        var evaluation = await Evaluate(api, limits: limits);
        Assert.Equal(PrOverrides.MaxEntries, evaluation.Entries.Count);
        Assert.Contains(limits.Snapshot(), l => l.Area == PrOverrides.LimitArea && l.Count == 5 && l.Detail.StartsWith("override-entries-capped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Evaluate_KeepsOnlyTheNewestFewCommandsOfOnePerson_SoJunkCannotPushARealOverrideOut()
    {
        var api = Approved();
        for (var i = 0; i < 200; i++)
            api.Comments.Add(Person(100 + i, "randy-reader", Command()));
        var evaluation = await Evaluate(api);
        Assert.Equal(PrOverrides.MaxEntriesPerLogin + 1, evaluation.Entries.Count);
        Assert.Equal(OverrideCodes.StatusApplied, evaluation.Entries.Single(e => e.By == Approver).Status);
    }

    [Fact]
    public async Task Evaluate_AppliesNothingAndRefusesEveryEntry_WhenTheCommentsWereCapped()
    {
        // A later /eip override-clear may be among the comments that were not read.
        var api = Approved();
        api.CommentsCapped = true;
        var evaluation = await Evaluate(api);
        Assert.Equal(OverrideCodes.CommentsCapped, Code(evaluation));
        Assert.Empty(evaluation.AppliedByCheck);
    }

    [Fact]
    public async Task Evaluate_CountsNoApproval_WhenTheReviewsWereCapped()
    {
        var api = Approved();
        api.ReviewsCapped = true;
        var limits = new AnalysisLimits();
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(api, limits: limits)));
        Assert.Contains(limits.Snapshot(), l => l.Detail.StartsWith("override-comments-capped", StringComparison.Ordinal));

        // An allowed user does not need a review, so a capped list does not matter for that person.
        var allowed = Approved(login: "ada-allowed");
        allowed.ReviewsCapped = true;
        var rule = new PrOverridesRule { Enabled = true, Checks = ["scope"], AllowedUsers = ["ada-allowed"] };
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(allowed, Context(rule))).Entries).Status);
    }

    // ---- clear ----

    [Fact]
    public async Task Clear_EndsAnOverride_WhenAnEligiblePersonClearsIt()
    {
        var api = Approved();
        api.Comments.Add(Person(20, Approver, "/eip override-clear scope"));
        var evaluation = await Evaluate(api);
        Assert.Equal(OverrideCodes.Cleared, Code(evaluation));
        Assert.Empty(evaluation.AppliedByCheck);
    }

    [Fact]
    public async Task Clear_ByAnIneligiblePersonOrTheAuthor_DoesNothing()
    {
        var stranger = Approved();
        stranger.Comments.Add(Person(20, "randy-reader", "/eip override-clear scope"));
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(stranger)).Entries).Status);

        var author = Approved();
        author.Writers.Add(Author);
        author.Comments.Add(Person(20, Author, "/eip override-clear scope"));
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(author)).Entries).Status);
    }

    [Fact]
    public async Task Clear_ByAnyWriterWhoIsNotTheAuthor_EndsTheOverride_EvenWithoutAnApproval()
    {
        // A dismissed approval must not bring a cleared override back, so a clear does not need the person to be an approver.
        var api = Approved();
        api.Writers.Add("wendy-writer");
        api.Comments.Add(Person(20, "wendy-writer", "/eip override-clear scope"));
        Assert.Equal(OverrideCodes.Cleared, Code(await Evaluate(api)));
    }

    [Fact]
    public async Task Clear_IsHonoured_WhenThePermissionOfTheClearerCannotBeRead()
    {
        var api = Approved();
        api.PermissionUnknownFor.Add("wendy-writer");
        api.Comments.Add(Person(20, "wendy-writer", "/eip override-clear scope"));
        Assert.Equal(OverrideCodes.Cleared, Code(await Evaluate(api)));
    }

    [Fact]
    public async Task Clear_AnEditedClearStillCounts_BecauseItOnlyMakesTheRunStricter()
    {
        var api = Approved();
        api.Comments.Add(Person(20, Approver, "/eip override-clear scope", Edited));
        Assert.Equal(OverrideCodes.Cleared, Code(await Evaluate(api)));
    }

    [Fact]
    public async Task Clear_OfAnotherCheck_LeavesTheOverrideApplied()
    {
        var api = Approved();
        api.Comments.Add(Person(20, Approver, "/eip override-clear description"));
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(api)).Entries).Status);
    }

    [Fact]
    public async Task Clear_ReadsASpoofedSpellingOfTheCheck()
    {
        var api = Approved();
        api.Comments.Add(Person(20, Approver, "/eip override-clear SC​OPE"));
        Assert.Equal(OverrideCodes.Cleared, Code(await Evaluate(api)));
    }

    [Fact]
    public async Task Clear_DoesNotEndAnOverrideThatWasCommentedAfterIt()
    {
        var api = new StubApi();
        api.Comments.Add(Person(5, Approver, "/eip override-clear scope"));
        api.Comments.Add(Person(10, Approver, Command()));
        api.Comments.Add(Confirmation(11, "scope", 10));
        api.Reviews.Add(new OverrideReview(1, Approver, "APPROVED", Head));
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(api)).Entries).Status);
    }

    [Fact]
    public async Task Clear_OnlyEndsTheOverridesBeforeIt_SoANewOverrideAppliesAfterAClear()
    {
        var api = Approved();
        api.Comments.Add(Person(20, Approver, "/eip override-clear scope"));
        api.Comments.Add(Person(30, Approver, Command()));
        api.Comments.Add(Confirmation(31, "scope", 30));
        var evaluation = await Evaluate(api);
        Assert.Equal(2, evaluation.Entries.Count);
        Assert.Equal(OverrideCodes.Cleared, evaluation.Entries[0].ReasonCode);
        Assert.Equal(OverrideCodes.StatusApplied, evaluation.Entries[1].Status);
        Assert.Equal(30, evaluation.AppliedByCheck["scope"].CommentId);
    }

    // ---- what an applied override changes ----

    private static Finding PrFinding(string rule, string id, Severity severity = Severity.Minor, string? plugin = PrHygieneSkill.PluginName) => new()
    {
        Id = id,
        Rule = rule,
        Severity = severity,
        Message = "A pull request finding.",
        File = "",
        Category = "PrHygiene",
        SourcePlugin = plugin,
    };

    private static OverrideEvaluation AppliedFor(string check) => new()
    {
        Entries = [new OverrideEntry { Check = check, By = Approver, CommentId = 10, HeadSha = Head, Status = OverrideCodes.StatusApplied }]
    };

    [Fact]
    public void Apply_SuppressesOnlyTheFindingsOfTheOverriddenCheck_WithSourceOverride()
    {
        var scope = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId);
        var title = PrFinding(PrHygieneSkill.TitleRule, PrHygieneSkill.TitleTooShortId);
        var lockFinding = PrFinding("EIP-Policy-Lock", "EIP-Policy-Lock", Severity.Major, plugin: null);
        var other = PrFinding("Some-Other-Rule", "Some-Other-Rule", plugin: "Other");

        var (findings, evaluation) = PrOverrides.Apply([scope, title, lockFinding, other], AppliedFor("scope"), PrHygieneSkill.CheckIdOfFinding);

        Assert.True(findings[0].IsSuppressed);
        Assert.Equal("override", findings[0].SuppressionSource);
        Assert.Equal($"Overridden by {Approver} on commit a1b2c3d4e5f6", findings[0].SuppressionReason);
        Assert.False(findings[1].IsSuppressed);
        Assert.False(findings[2].IsSuppressed);
        Assert.False(findings[3].IsSuppressed);
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single(evaluation.Entries).Status);
    }

    [Fact]
    public void Apply_NeverSuppressesABlocker_ASecret_OrAnAlreadySuppressedFinding_AndRefusesTheOverride()
    {
        var blocker = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId, Severity.Blocker);
        var minor = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.ScopeMissingId);
        var (findings, evaluation) = PrOverrides.Apply([blocker, minor], AppliedFor("scope"), PrHygieneSkill.CheckIdOfFinding);
        Assert.All(findings, f => Assert.False(f.IsSuppressed));
        var entry = Assert.Single(evaluation.Entries);
        Assert.Equal(OverrideCodes.StatusRefused, entry.Status);
        Assert.Equal(OverrideCodes.NotOverridable, entry.ReasonCode);
        Assert.Empty(evaluation.AppliedByCheck);

        var secret = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId) with { IsSecret = true };
        var (secretFindings, secretEvaluation) = PrOverrides.Apply([secret], AppliedFor("scope"), PrHygieneSkill.CheckIdOfFinding);
        Assert.False(secretFindings[0].IsSuppressed);
        Assert.Equal(OverrideCodes.NotOverridable, secretEvaluation.Entries[0].ReasonCode);

        var decided = minor with { IsSuppressed = true, SuppressionSource = "decision", SuppressionReason = "A reviewer dismissed it." };
        var (decidedFindings, _) = PrOverrides.Apply([decided], AppliedFor("scope"), PrHygieneSkill.CheckIdOfFinding);
        Assert.Equal("decision", decidedFindings[0].SuppressionSource);
    }

    [Fact]
    public void Apply_ChangesNothing_WhenNoOverrideIsApplied()
    {
        var scope = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId);
        var refused = new OverrideEvaluation
        {
            Entries = [new OverrideEntry { Check = "scope", By = Approver, HeadSha = Head, Status = OverrideCodes.StatusRefused, ReasonCode = OverrideCodes.StaleHead }]
        };
        var (findings, evaluation) = PrOverrides.Apply([scope], refused, PrHygieneSkill.CheckIdOfFinding);
        Assert.False(findings[0].IsSuppressed);
        Assert.Same(refused, evaluation);
    }

    [Fact]
    public void ASuppressedFindingByAnOverride_NoLongerBlocksTheGate_WhileTheSameFindingActiveStillDoes()
    {
        var gate = new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = false };
        var scope = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId, Severity.Major);
        Assert.True(GateLogic.Blocks(scope, gate, null));
        var (findings, _) = PrOverrides.Apply([scope], AppliedFor("scope"), PrHygieneSkill.CheckIdOfFinding);
        Assert.False(GateLogic.Blocks(findings[0], gate, null));
    }

    [Fact]
    public void CheckIdOfFinding_NamesTheCheckOfAPrHygieneFinding_AndNothingElse()
    {
        Assert.Equal("scope", PrHygieneSkill.CheckIdOfFinding(PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId)));
        Assert.Equal("title", PrHygieneSkill.CheckIdOfFinding(PrFinding(PrHygieneSkill.TitleRule, PrHygieneSkill.TitleTooShortId)));
        Assert.Equal("docstrings", PrHygieneSkill.CheckIdOfFinding(PrFinding(PrHygieneSkill.DocstringsRule, DocstringCoverageCheck.CoverageId)));
        Assert.Null(PrHygieneSkill.CheckIdOfFinding(PrFinding(PrHygieneSkill.DocstringsRule, DocstringCoverageCheck.CoverageId, plugin: "Other")));
        Assert.Null(PrHygieneSkill.CheckIdOfFinding(PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId, plugin: "SecretScan")));
        Assert.Null(PrHygieneSkill.CheckIdOfFinding(PrFinding("EIP-Policy-Lock", "EIP-Policy-Lock", plugin: null)));
        Assert.Null(PrHygieneSkill.CheckIdOfFinding(PrFinding("SecretScan", "SecretScan-Key", plugin: "SecretScan")));
    }

    [Fact]
    public void ThePreMergeChecksRow_OfAnOverriddenCheck_ReadsPassOverridden_AndTheMergeRiskNamesIt()
    {
        var gate = new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = false };
        var config = new PrHygieneConfig
        {
            Scope = new PrScopeRule { Enabled = true, Mode = PrCheckMode.Error },
            Overrides = Rule("scope"),
        };
        var scope = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId, Severity.Major);

        var before = PreMergeChecksBuilder.Build(config, [scope], "A title that is long enough", "success", gate)!;
        Assert.Equal(PreMergeCheckResult.Fail, Assert.Single(before.Checks).Result);

        var evaluation = AppliedFor("scope");
        var (suppressed, applied) = PrOverrides.Apply([scope], evaluation, PrHygieneSkill.CheckIdOfFinding);
        var after = PreMergeChecksBuilder.Build(config, suppressed, "A title that is long enough", "success", gate, overrides: applied)!;
        var row = Assert.Single(after.Checks);
        Assert.Equal(PreMergeCheckResult.Pass, row.Result);
        Assert.True(row.Overridden);
        Assert.Equal("pass (overridden)", PreMergeChecksMarkdown.ResultText(row));
        Assert.Contains(Approver, row.Why);
        Assert.Contains("a1b2c3d4e5f6", row.Why);
    }

    [Fact]
    public void CheckIds_ListTheSixPreMergeChecks_InTheOrderOfTheTable_AndDocstringsIsCanonical()
    {
        Assert.Equal(["title", "description", "linked-work-item", "linked-issue", "scope", "docstrings"], PrOverrides.CheckIds);
        Assert.Equal("docstrings", PrOverrides.CanonicalCheckId("Docstrings"));
        Assert.Equal("docstrings", PrOverrides.CanonicalCheckId("DOC_STRINGS"));
        Assert.Null(PrOverrides.CanonicalCheckId("docstring"));
        Assert.Null(PrOverrides.CanonicalCheckId(PrHygieneSkill.DocstringsRule));
    }

    [Fact]
    public async Task AnOverrideOfTheDocstringCheck_IsApplied_WhenThePolicyListsItAndTheCheckRuns()
    {
        var api = Approved("docstrings");

        var evaluation = await Evaluate(api, Context(Rule("docstrings")));

        var entry = Assert.Single(evaluation.Entries);
        Assert.Equal(("docstrings", OverrideCodes.StatusApplied), (entry.Check, entry.Status));
        Assert.True(evaluation.AppliedByCheck.ContainsKey("docstrings"));
    }

    [Fact]
    public void TheDocstringRow_OfAnOverriddenCheck_ReadsPassOverridden_AndItsFindingNoLongerBlocks()
    {
        var gate = new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = false };
        var config = new PrHygieneConfig
        {
            Docstrings = new PrDocstringsRule { Enabled = true, Mode = PrCheckMode.Error, MinCoverage = 80 },
            Overrides = Rule("docstrings"),
        };
        var coverage = new DocstringCoverage(DocstringCoverageState.Measured, 4, 1, [new UndocumentedFunction("src/a.cs", "A", 1)]);
        var docstrings = PrFinding(PrHygieneSkill.DocstringsRule, DocstringCoverageCheck.CoverageId, Severity.Major);

        var before = PreMergeChecksBuilder.Build(config, [docstrings], "A title that is long enough", "success", gate, docstrings: coverage)!;
        Assert.Equal(PreMergeCheckResult.Fail, Assert.Single(before.Checks).Result);

        var (suppressed, applied) = PrOverrides.Apply([docstrings], AppliedFor("docstrings"), PrHygieneSkill.CheckIdOfFinding);
        Assert.True(suppressed[0].IsSuppressed);
        Assert.False(GateLogic.Blocks(suppressed[0], gate, null));
        var row = Assert.Single(PreMergeChecksBuilder.Build(config, suppressed, "A title that is long enough", "success", gate, overrides: applied, docstrings: coverage)!.Checks);
        Assert.Equal(PreMergeCheckResult.Pass, row.Result);
        Assert.True(row.Overridden);
        var entry = PreMergeChecksBuilder.BuildSummary(config, suppressed, "A title that is long enough", "success", gate, true, overrides: applied, docstrings: coverage).Checks[^1];
        Assert.Equal(("docstrings", PreMergeCheckCodes.ResultPass), (entry.Id, entry.Result));
        Assert.Contains(Approver, entry.Reason);
    }

    [Fact]
    public void TheMergeRisk_OfAnOverriddenCheck_IsAtLeastModerate_SoTheAutoMergeRecipeNeverMergesIt()
    {
        var gate = new GateConfig { FailThreshold = Severity.Minor, AdvisoryOnly = false };
        var config = new PrHygieneConfig { Scope = new PrScopeRule { Enabled = true, Mode = PrCheckMode.Error }, Overrides = Rule("scope") };
        var scope = PrFinding(PrHygieneSkill.ScopeRule, PrHygieneSkill.OutOfScopeId, Severity.Major);
        var (suppressed, applied) = PrOverrides.Apply([scope], AppliedFor("scope"), PrHygieneSkill.CheckIdOfFinding);
        var summary = PreMergeChecksBuilder.BuildSummary(config, suppressed, "A title that is long enough", "success", gate, true, overrides: applied)!;

        var risk = MergeRiskBuilder.Build(suppressed, gate, null, null, false, summary, Head, overrides: applied);
        Assert.Equal("Moderate", risk.Level);
        Assert.Contains(risk.Reasons, r => r.Code == MergeRiskCodes.CheckOverridden && r.Text.Contains(Approver, StringComparison.Ordinal));
        Assert.DoesNotContain(risk.Reasons, r => r.Code == MergeRiskCodes.NothingFound);
    }

    // A changed file whose name is not valid UTF-8 is keyed as git quotes it, "src/Orders/bad\377.cs": read as a path, its quote and its escape would
    // let the repository-wide rule name the owner instead of the folder's rule. Its real folders cannot be read from the name, so nobody counts as a
    // code owner, and the repository-wide owner cannot override.
    [Fact]
    public async Task ANameThatIsNotValidUtf8_GivesNoCodeOwner()
    {
        const string codeowners = "* @carl-code-owner\nsrc/Orders/ @someone-else\n";
        var owner = Approved(login: "carl-code-owner");
        owner.Reviews.Clear();

        var lossy = Context(codeowners: codeowners, changed: ["\"src/Orders/bad\\377.cs\""]);
        Assert.Equal(OverrideCodes.NotApprover, Code(await Evaluate(owner, lossy)));

        var other = Approved(login: "carl-code-owner");
        other.Reviews.Clear();
        Assert.Equal(OverrideCodes.StatusApplied, Assert.Single((await Evaluate(other, Context(codeowners: codeowners, changed: ["README.md"]))).Entries).Status);
    }
}
