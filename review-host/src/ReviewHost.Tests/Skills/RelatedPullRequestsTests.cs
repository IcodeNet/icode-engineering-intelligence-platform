using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;
using ReviewHost.Tests.Golden;

namespace ReviewHost.Tests.Skills;

public class RelatedPullRequestsFinderTests : IDisposable
{
    private const string Repo = "acme-co/acme-orders-web";
    private static readonly DateTimeOffset Now = GoldenCaseEngine.ReferenceNow;
    private readonly List<string> _dirs = new();

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
            catch (IOException)
            {
                // best effort
            }
            catch (UnauthorizedAccessException)
            {
                // best effort
            }
        }
    }

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-related-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        return dir;
    }

    private static GoldenHistoryCommit C(int daysAgo, string subject, params string[] files) =>
        new() { DaysAgo = daysAgo, Subject = subject, Files = files };

    private (string Dir, string Tip) Build(params GoldenHistoryCommit[] commits)
    {
        var dir = NewDir();
        return (dir, GoldenCaseEngine.BuildHistory(dir, commits));
    }

    private static RelatedPullRequestList? Find(string dir, string? tip, string[] changed, AnalysisLimits limits, int? self = 50, string? repo = Repo) =>
        new RelatedPullRequestsFinder().Find(dir, tip, changed, self, repo, Now, limits);

    [Fact]
    public void RanksBySharedFiles_ThenSharedModules_ThenTheMostRecent()
    {
        var (dir, tip) = Build(
            C(60, "Touch one file (#1)", "src/orders/checkout.ts"),
            C(50, "Touch the module only (#2)", "src/orders/notes.ts"),
            C(40, "Touch both files (#3)", "src/orders/checkout.ts", "src/orders/pricing.ts"),
            C(30, "Touch one file again (#4)", "src/orders/pricing.ts"),
            C(20, "Touch the module again (#5)", "src/orders/status.ts"));
        var limits = new AnalysisLimits();

        var related = Find(dir, tip, ["src/orders/checkout.ts", "src/orders/pricing.ts"], limits);

        Assert.NotNull(related);
        Assert.Equal(new[] { 3, 4, 1, 5, 2 }, related.Items.Select(r => r.Number));
        Assert.Equal(new[] { 2, 1, 1, 0, 0 }, related.Items.Select(r => r.SharedFiles));
        Assert.All(related.Items, r => Assert.Equal(1, r.SharedModules));
        Assert.Equal("Touch both files", related.Items[0].Title);
        Assert.Equal(Now.AddDays(-40).ToUnixTimeSeconds(), related.Items[0].MergedAt.ToUnixTimeSeconds());
        Assert.Equal(Repo, related.Repository);
        Assert.Empty(limits.Snapshot());
    }

    [Fact]
    public void LeavesOut_ThisPullRequest_OlderOnes_UnnumberedCommits_OtherModules_AndDocsOnlyChanges()
    {
        var (dir, tip) = Build(
            C(91, "Too old (#1)", "src/orders/checkout.ts"),
            C(89, "Just inside the window (#2)", "src/orders/checkout.ts"),
            C(30, "No pull request number", "src/orders/checkout.ts"),
            C(25, "Another module (#3)", "src/billing/export.ts"),
            C(20, "Docs only (#4)", "README.md", "docs/guide.md"),
            C(15, "A root file (#5)", "build.ts"),
            C(10, "The pull request under review (#50)", "src/orders/checkout.ts"),
            C(5, "Mid-subject (#6) is not a number", "src/orders/checkout.ts"));
        var limits = new AnalysisLimits();

        var related = Find(dir, tip, ["src/orders/checkout.ts", "README.md", "other.ts"], limits);

        Assert.NotNull(related);
        Assert.Equal(new[] { 2 }, related.Items.Select(r => r.Number));
    }

    [Fact]
    public void ShowsAtMostFive_AndAPullRequestNumberOnce()
    {
        var commits = Enumerable.Range(1, 8).Select(i => C(80 - i, $"Change {i} (#{i})", "src/orders/checkout.ts")).ToList();
        commits.Add(C(2, "Revert of an earlier change (#8)", "src/orders/checkout.ts"));
        var (dir, tip) = Build([.. commits]);

        var related = Find(dir, tip, ["src/orders/checkout.ts"], new AnalysisLimits());

        Assert.NotNull(related);
        Assert.Equal(RelatedPullRequestsMarkdown.MaxItems, related.Items.Count);
        Assert.Equal(new[] { 8, 7, 6, 5, 4 }, related.Items.Select(r => r.Number));
        Assert.Equal("Revert of an earlier change", related.Items[0].Title);
    }

    [Fact]
    public void AMergeCommit_TakesItsFilesFromTheFirstParent_AndItsTitleFromTheBody()
    {
        var (dir, tip) = Build(
            new GoldenHistoryCommit { DaysAgo = 30, Subject = "Merge pull request #21 from acme-co/split", Body = "\nSplit pricing\n\nDetails.", Merge = true, Files = ["src/orders/pricing.ts"] },
            new GoldenHistoryCommit { DaysAgo = 20, Subject = "Merge pull request #22 from acme-co/untitled", Merge = true, Files = ["src/orders/pricing.ts", "src/orders/checkout.ts"] });

        var related = Find(dir, tip, ["src/orders/pricing.ts", "src/orders/checkout.ts"], new AnalysisLimits());

        Assert.NotNull(related);
        Assert.Equal(new[] { 22, 21 }, related.Items.Select(r => r.Number));
        Assert.Equal(new[] { 2, 1 }, related.Items.Select(r => r.SharedFiles));
        Assert.Equal("Split pricing", related.Items[1].Title);
        Assert.Equal("", related.Items[0].Title);
        Assert.Contains(RelatedPullRequestsMarkdown.NoTitle, RelatedPullRequestsMarkdown.Line(Repo, related.Items[0]));
    }

    [Fact]
    public void ReadsOnlyTheHistoryOfTheBaseCommit()
    {
        // A commit after the base commit, as the pull request's own commits are, is not read.
        var (dir, _) = Build(C(30, "On the base branch (#1)", "src/orders/checkout.ts"), C(10, "After the base commit (#2)", "src/orders/checkout.ts"));
        var baseCommit = new ProcessGitRunner().Run(dir, ["rev-parse", "HEAD~1"], TimeSpan.FromSeconds(10)).StandardOutput.Trim();

        var related = Find(dir, baseCommit, ["src/orders/checkout.ts"], new AnalysisLimits());

        Assert.Equal(new[] { 1 }, related!.Items.Select(r => r.Number));
    }

    [Fact]
    public void AShallowCheckout_RecordsALimit_AndListsNothing()
    {
        var (source, _) = Build(C(30, "One (#1)", "src/orders/checkout.ts"), C(20, "Two (#2)", "src/orders/checkout.ts"));
        var clone = NewDir();
        var git = new ProcessGitRunner();
        var cloned = git.Run(Path.GetTempPath(), ["-c", "protocol.file.allow=always", "clone", "-q", "--depth", "1", "file://" + source, clone], TimeSpan.FromSeconds(30));
        Assert.Equal(0, cloned.ExitCode);
        var tip = git.Run(clone, ["rev-parse", "HEAD"], TimeSpan.FromSeconds(10)).StandardOutput.Trim();
        var limits = new AnalysisLimits();

        var related = Find(clone, tip, ["src/orders/checkout.ts"], limits);

        Assert.Null(related);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(RelatedPullRequestsMarkdown.LimitArea, limit.Area);
        Assert.Equal(AnalysisLimitKinds.Skip, limit.Kind);
        Assert.Contains("shallow", limit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ADirectoryWithoutGit_RecordsALimit_AndListsNothing()
    {
        var dir = NewDir();
        Directory.CreateDirectory(dir);
        var limits = new AnalysisLimits();

        Assert.Null(Find(dir, "0123456789abcdef0123456789abcdef01234567", ["src/orders/checkout.ts"], limits));
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void NoBaseCommit_OrNoCountedFile_ReadsNothing_AndRecordsNothing()
    {
        var git = new RecordingGit();
        var limits = new AnalysisLimits();
        var finder = new RelatedPullRequestsFinder(git);

        Assert.Null(finder.Find("/repo", null, ["src/orders/checkout.ts"], 50, Repo, Now, limits));
        Assert.Null(finder.Find("/repo", " ", ["src/orders/checkout.ts"], 50, Repo, Now, limits));
        Assert.Null(finder.Find("/repo", "abcdef1", ["README.md", "docs/guide.md", "config/app.json"], 50, Repo, Now, limits));
        Assert.Empty(git.Calls);
        Assert.Empty(limits.Snapshot());
    }

    [Fact]
    public void TheEmptyTreeAsBase_ReadsNothing_AndRecordsNothing()
    {
        // The baseline job reviews the whole tree against the empty tree; there is no pull request to relate.
        var git = new RecordingGit();
        var limits = new AnalysisLimits();

        Assert.Null(new RelatedPullRequestsFinder(git).Find("/repo", RelatedPullRequestsFinder.EmptyTree, ["src/orders/checkout.ts"], null, Repo, Now, limits));
        Assert.Null(new RelatedPullRequestsFinder(git).Find("/repo", " 4B825DC642CB6EB9A060E54BF8D69288FBEE4904 ", ["src/orders/checkout.ts"], null, Repo, Now, limits));
        Assert.Empty(git.Calls);
        Assert.Empty(limits.Snapshot());
    }

    [Fact]
    public void ABaseCommitThatIsNotACommitId_IsNeverPassedToGit()
    {
        var git = new RecordingGit();
        var limits = new AnalysisLimits();

        Assert.Null(new RelatedPullRequestsFinder(git).Find("/repo", "--output=/tmp/x", ["src/orders/checkout.ts"], 50, Repo, Now, limits));
        Assert.Empty(git.Calls);
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void NeedsNoToken_FetchesNothing_AndRunsOnlyLocalReads()
    {
        // The finder reads no environment value: no token, no API, no fetch. Its only git calls are rev-parse and one first-parent log of the base commit.
        var git = new RecordingGit { Log = "\u00011900000000\u0002Add pricing (#7)\u0002\n\0\nsrc/orders/pricing.ts\0" };
        var limits = new AnalysisLimits();

        var related = new RelatedPullRequestsFinder(git).Find("/repo", "abcdef1", ["src/orders/pricing.ts"], null, Repo, DateTimeOffset.FromUnixTimeSeconds(1900000000), limits);

        Assert.Equal(7, Assert.Single(related!.Items).Number);
        Assert.Equal(2, git.Calls.Count);
        Assert.Equal(new[] { "rev-parse", "--is-shallow-repository" }, git.Calls[0]);
        Assert.Contains("--first-parent", git.Calls[1]);
        Assert.Contains("--no-show-signature", git.Calls[1]);
        Assert.Contains("log.showSignature=false", git.Calls[1]);
        Assert.Equal(new[] { "abcdef1", "--" }, git.Calls[1].TakeLast(2));
        Assert.DoesNotContain(git.Calls.SelectMany(c => c), a => a is "fetch" or "pull" or "clone" or "remote");
        Assert.Empty(limits.Snapshot());
    }

    [Fact]
    public void ATimeout_AFailedLog_AndACappedLog_EachRecordALimit()
    {
        var timedOut = new AnalysisLimits();
        Assert.Null(new RelatedPullRequestsFinder(new RecordingGit { LogResult = new GitRunResult(-1, "", TimedOut: true) })
            .Find("/repo", "abcdef1", ["src/orders/a.ts"], 50, Repo, Now, timedOut));
        Assert.Equal(AnalysisLimitKinds.Timeout, Assert.Single(timedOut.Snapshot()).Kind);

        var failed = new AnalysisLimits();
        Assert.Null(new RelatedPullRequestsFinder(new RecordingGit { LogResult = new GitRunResult(128, "") })
            .Find("/repo", "abcdef1", ["src/orders/a.ts"], 50, Repo, Now, failed));
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(failed.Snapshot()).Kind);

        var capped = new AnalysisLimits();
        var at = Now.ToUnixTimeSeconds();
        var two = $"\u0001{at}\u0002A (#1)\u0002\n\0\nsrc/orders/a.ts\0\u0001{at}\u0002B (#2)\u0002\n\0\nsrc/orders/a.ts\0";
        var exactly = new AnalysisLimits();
        var capGit = new RecordingGit { Log = two };
        Assert.Equal(2, new RelatedPullRequestsFinder(capGit, maxCommits: 2).Find("/repo", "abcdef1", ["src/orders/a.ts"], 50, Repo, Now, exactly)!.Items.Count);
        Assert.Contains("--max-count=3", capGit.Calls[1]);
        Assert.Empty(exactly.Snapshot());

        var log = two + $"\u0001{at}\u0002C (#3)\u0002\n\0\nsrc/orders/a.ts\0";
        var related = new RelatedPullRequestsFinder(new RecordingGit { Log = log }, maxCommits: 2).Find("/repo", "abcdef1", ["src/orders/a.ts"], 50, Repo, Now, capped);
        Assert.Equal(new[] { 2, 1 }, related!.Items.Select(r => r.Number));
        var cap = Assert.Single(capped.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Cap, cap.Kind);
        Assert.Equal(RelatedPullRequestsMarkdown.LimitArea, cap.Area);
    }

    [Fact]
    public void AHostileLog_CannotForgeAFileOrANumber()
    {
        // A body that holds the field and commit markers and a path-like line still gives one commit with its own number and file.
        var at = Now.ToUnixTimeSeconds();
        var log = $"\u0001{at}\u0002Real title (#3)\u0002body \u0002 with \u0001 markers\nsrc/orders/a.ts\n\0\nsrc/billing/b.ts\0";
        var related = new RelatedPullRequestsFinder(new RecordingGit { Log = log }).Find("/repo", "abcdef1", ["src/orders/a.ts"], 50, Repo, Now, new AnalysisLimits());

        Assert.Null(related);
    }

    [Theory]
    [InlineData("Add pricing (#12)", true, 12, "Add pricing")]
    [InlineData("Add pricing (#12)  ", true, 12, "Add pricing")]
    [InlineData("Revert \"Add pricing (#12)\" (#15)", true, 15, "Revert \"Add pricing (#12)\"")]
    [InlineData("Add pricing (#0)", false, 0, "")]
    [InlineData("Add pricing (#1234567890)", false, 0, "")]
    [InlineData("Add pricing (#12) later", false, 0, "")]
    [InlineData("Add pricing #12", false, 0, "")]
    [InlineData("Add pricing (#١٢)", false, 0, "")]
    [InlineData("Merge pull request #34 from acme-co/pricing", true, 34, "Body title")]
    [InlineData("Merge pull request #34", false, 0, "")]
    [InlineData("Merge branch 'main' into pricing", false, 0, "")]
    public void TryPullRequest_ReadsOnlyTheTwoMergeForms(string subject, bool ok, int number, string title)
    {
        Assert.Equal(ok, RelatedPullRequestsFinder.TryPullRequest(subject, "\n  Body title  \nmore", out var n, out var t));
        Assert.Equal(number, n);
        Assert.Equal(title, t);
    }

    private sealed class RecordingGit : IGitRunner
    {
        public List<string[]> Calls { get; } = new();

        public string Log { get; init; } = "";

        public GitRunResult? LogResult { get; init; }

        public GitRunResult Run(string workingDirectory, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Calls.Add(arguments.ToArray());
            if (arguments[0] == "rev-parse")
                return new GitRunResult(0, "false\n");
            return LogResult ?? new GitRunResult(0, Log);
        }
    }
}

public class RelatedPullRequestsMarkdownTests
{
    private const string Repo = "acme-co/acme-orders-web";
    private static readonly DateTimeOffset Merged = new(2030, 5, 1, 23, 30, 0, TimeSpan.FromHours(-5));

    private static RelatedPullRequest Pr(int number, string title, int files = 1, int modules = 1) => new(number, title, Merged, files, modules);

    [Fact]
    public void ALine_LinksThePullRequestOfThisRepository_WithTheDateInUtc()
    {
        Assert.Equal(
            "- [#12](https://github.com/acme-co/acme-orders-web/pull/12) Add pricing rules · merged 2030-05-02 · touched 2 of these files",
            RelatedPullRequestsMarkdown.Line(Repo, Pr(12, "Add pricing rules", 2)));
        Assert.Equal(
            "- [#7](https://github.com/acme-co/acme-orders-web/pull/7) Add order status · merged 2030-05-02 · touched 0 of these files, 3 of these modules",
            RelatedPullRequestsMarkdown.Line(Repo, Pr(7, "Add order status", 0, 3)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("acme-co")]
    [InlineData("acme-co/acme-orders-web/pull")]
    [InlineData("acme-co/..")]
    [InlineData("acme-co/.")]
    [InlineData("-acme/web")]
    [InlineData("acme--co/web")]
    [InlineData("evil.example/x")]
    [InlineData("acme-co/web)[x](https://example.invalid")]
    [InlineData("acme-co/web#x")]
    [InlineData("acme-co/web x")]
    public void AnInvalidRepositorySlug_GivesNoLink(string? repository)
    {
        Assert.False(RelatedPullRequestsMarkdown.IsValidRepository(repository));
        Assert.Null(RelatedPullRequestsMarkdown.PullRequestUrl(repository, 12));
        var line = RelatedPullRequestsMarkdown.Line(repository, Pr(12, "Add pricing rules"));
        Assert.StartsWith("- #12 Add pricing rules", line, StringComparison.Ordinal);
        Assert.DoesNotContain("](", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ANumberThatIsNotPositive_GivesNoLink()
    {
        Assert.Null(RelatedPullRequestsMarkdown.PullRequestUrl(Repo, 0));
        Assert.Null(RelatedPullRequestsMarkdown.PullRequestUrl(Repo, -3));
        Assert.Equal("https://github.com/acme-co/acme-orders-web/pull/123456789", RelatedPullRequestsMarkdown.PullRequestUrl(Repo, 123456789));
    }

    [Theory]
    [InlineData(null, "https://github.com")]
    [InlineData("", "https://github.com")]
    [InlineData("https://github.com", "https://github.com")]
    [InlineData("https://ghes.example.com", "https://ghes.example.com")]
    [InlineData("https://ghes.example.com/", "https://ghes.example.com")]
    [InlineData("https://GHES.Example.COM", "https://ghes.example.com")]
    [InlineData("https://ghes.example.com:443", "https://ghes.example.com")]
    [InlineData("https://ghes.example.com:8443", "https://ghes.example.com:8443")]
    public void TheServerUrl_IsAPlainHttpsServerAddress(string? value, string expected) =>
        Assert.Equal(expected, RelatedPullRequestsMarkdown.ServerUrl(value));

    [Theory]
    [InlineData("http://ghes.example.com")]
    [InlineData("ghes.example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret@ghes.example.com")]
    [InlineData("https://user@ghes.example.com")]
    [InlineData("https://ghes.example.com/path")]
    [InlineData("https://ghes.example.com/./")]
    [InlineData("https://ghes.example.com//")]
    [InlineData("https://ghes.example.com?x=1")]
    [InlineData("https://ghes.example.com?")]
    [InlineData("https://ghes.example.com#frag")]
    [InlineData("https://ghes.example.com)[x](https://evil.example")]
    [InlineData("https://ghes.example.com\n[x](https://evil.example)")]
    [InlineData("https://ghes example.com")]
    [InlineData(" https://ghes.example.com")]
    [InlineData("https://ghes.example.com\t")]
    [InlineData("https://192.0.2.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://ghes.exämple.com")]
    [InlineData("https://")]
    public void AHostileOrMalformedServerUrl_IsRejected_ForGitHubCom(string value)
    {
        Assert.Equal(RelatedPullRequestsMarkdown.DefaultServerUrl, RelatedPullRequestsMarkdown.ServerUrl(value));
        Assert.Equal("https://github.com/acme-co/acme-orders-web/pull/12", RelatedPullRequestsMarkdown.PullRequestUrl(Repo, 12, value));
    }

    [Fact]
    public void ALine_LinksToTheServerOfTheRun()
    {
        Assert.Equal(
            "- [#12](https://ghes.example.com/acme-co/acme-orders-web/pull/12) Add pricing rules · merged 2030-05-02 · touched 2 of these files",
            RelatedPullRequestsMarkdown.Line(Repo, Pr(12, "Add pricing rules", 2), "https://ghes.example.com/"));

        var lines = new List<string>();
        RelatedPullRequestsMarkdown.AppendSection(lines, new RelatedPullRequestList(Repo, [Pr(3, "Change 3")], "https://ghes.example.com"));
        Assert.Contains(lines, l => l.StartsWith("- [#3](https://ghes.example.com/acme-co/acme-orders-web/pull/3) ", StringComparison.Ordinal));

        lines.Clear();
        RelatedPullRequestsMarkdown.AppendSection(lines, new RelatedPullRequestList(Repo, [Pr(3, "Change 3")], "https://evil.example/x"));
        Assert.Contains(lines, l => l.StartsWith("- [#3](https://github.com/acme-co/acme-orders-web/pull/3) ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[click](https://example.invalid/steal)", "\\[click\\]\\(https\\://example.invalid/steal\\)")]
    [InlineData("![x](https://example.invalid/i.png)", "\\!\\[x\\]\\(https\\://example.invalid/i.png\\)")]
    [InlineData("see https://example.invalid/a and HTTPS://example.invalid/b", "see https\\://example.invalid/a and HTTPS\\://example.invalid/b")]
    [InlineData("ftp://example.invalid", "ftp\\://example.invalid")]
    [InlineData("www.example.invalid and WwW.example.invalid", "www\\.example.invalid and WwW\\.example.invalid")]
    [InlineData("go to (www.example.invalid)", "go to \\(www\\.example.invalid\\)")]
    [InlineData("awww.example.invalid stays", "awww.example.invalid stays")]
    [InlineData("mail a@b.example", "mail a\u2060&#64;b.example")]
    [InlineData("mailto:a@b.example and MAILTO:c@d.example", "mailto\\:a\u2060&#64;b.example and MAILTO\\:c\u2060&#64;d.example")]
    [InlineData("xmpp:a@b.example", "xmpp\\:a\u2060&#64;b.example")]
    [InlineData("fixes #12 and #3x, not #x", "fixes \\#\u206012 and \\#\u20603x, not \\#x")]
    [InlineData("acme-co/acme-orders-web#12", "acme-co/acme-orders-web\\#\u206012")]
    [InlineData("see GH-5 and gh-7, not GH-x or AGH-5", "see GH\\-5 and gh\\-7, not GH-x or AGH-5")]
    [InlineData("@64 and @acme #7", "\u2060&#64;64 and \u2060&#64;acme \\#\u20607")]
    [InlineData("</details><script>x</script>", "&lt;/details&gt;&lt;script&gt;x&lt;/script&gt;")]
    [InlineData("<!-- hide the rest", "&lt;\\!-- hide the rest")]
    [InlineData("ping @acme-co/admins", "ping \u2060&#64;acme-co/admins")]
    [InlineData("a `code` | b", "a \\`code\\` \\| b")]
    [InlineData("line one\nline two\r\n- [ ] item", "line one line two - \\[ \\] item")]
    [InlineData("rtl‮evil​", "rtlevil")]
    [InlineData("   ", RelatedPullRequestsMarkdown.NoTitle)]
    [InlineData("\u0000\u0007", RelatedPullRequestsMarkdown.NoTitle)]
    public void AHostileTitle_IsEscapedInsideOneLine(string title, string expected)
    {
        var text = RelatedPullRequestsMarkdown.TitleText(title);
        Assert.Equal(expected, text);
        var line = RelatedPullRequestsMarkdown.Line(Repo, Pr(5, title));
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.StartsWith("- [#5](https://github.com/acme-co/acme-orders-web/pull/5) ", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ALongTitle_IsCutToOneHundredCharacters_BeforeEscaping_WithoutSplittingASurrogatePair()
    {
        var cut = RelatedPullRequestsMarkdown.TitleText(new string('a', 150));
        Assert.Equal(new string('a', 99) + "…", cut);
        Assert.Equal(new string('a', 100), RelatedPullRequestsMarkdown.TitleText(new string('a', 100)));

        var emoji = new string('a', 98) + "😀" + "tail";
        var withPair = RelatedPullRequestsMarkdown.TitleText(emoji);
        Assert.Equal(new string('a', 98) + "…", withPair);

        // Escaping happens after the cut, so the cut text is at most 100 characters of the title.
        var pipes = RelatedPullRequestsMarkdown.TitleText(new string('|', 150));
        Assert.Equal(string.Concat(Enumerable.Repeat("\\|", 99)) + "…", pipes);
    }

    [Fact]
    public void TheSection_IsCollapsed_CountsItsItems_AndShowsAtMostFive()
    {
        var lines = new List<string>();
        var items = Enumerable.Range(1, 7).Select(i => Pr(i, $"Change {i}")).ToList();

        RelatedPullRequestsMarkdown.AppendSection(lines, new RelatedPullRequestList(Repo, items));

        Assert.Equal("<details>", lines[0]);
        Assert.Equal("<summary><strong>Related pull requests (5)</strong></summary>", lines[1]);
        Assert.Equal(5, lines.Count(l => l.StartsWith("- [#", StringComparison.Ordinal)));
        Assert.Equal("</details>", lines[^2]);
        Assert.Equal("", lines[^1]);
    }

    [Fact]
    public void NoItem_OrNoList_WritesNothing()
    {
        var lines = new List<string>();
        RelatedPullRequestsMarkdown.AppendSection(lines, null);
        RelatedPullRequestsMarkdown.AppendSection(lines, new RelatedPullRequestList(Repo, []));
        Assert.Empty(lines);
    }

    [Fact]
    public void ReportMd_CarriesTheSection_AfterTheCallView_AndBeforeTheAnalysisLimits()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-related-report-{Guid.NewGuid():N}");
        try
        {
            var limits = new List<AnalysisLimit> { new(RelatedPullRequestsMarkdown.LimitArea, AnalysisLimitKinds.Cap, "capped") };
            ArtifactWriter.Write(dir, [], limits: limits, relatedPullRequests: new RelatedPullRequestList(Repo, [Pr(9, "Split </details> pricing")]));
            var report = File.ReadAllText(Path.Combine(dir, "report.md"));

            var section = report.IndexOf("<summary><strong>Related pull requests (1)</strong></summary>", StringComparison.Ordinal);
            var limitsAt = report.IndexOf("Analysis limits", StringComparison.Ordinal);
            Assert.True(section > 0 && limitsAt > section, report);
            Assert.Contains("- [#9](https://github.com/acme-co/acme-orders-web/pull/9) Split &lt;/details&gt; pricing · merged 2030-05-02 · touched 1 of these files", report);
            Assert.Equal(1, CountOf(report, "</details>"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}

public class RelatedPullRequestsPolicyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"eip-related-policy-{Guid.NewGuid():N}");

    public RelatedPullRequestsPolicyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void IsOnByDefault_AndOffOnlyWhenSetToFalse()
    {
        Assert.True(PolicyLoader.LoadReportRelatedPullRequests(Path.Combine(_dir, "missing.yml")).Enabled);
        Assert.True(PolicyLoader.LoadReportRelatedPullRequests(Write("gate:\n  failThreshold: Major\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportRelatedPullRequests(Write("report:\n  walkthrough:\n    enabled: false\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportRelatedPullRequests(Write("report:\n  relatedPullRequests: {}\n")).Enabled);
        Assert.True(PolicyLoader.LoadReportRelatedPullRequests(Write("report:\n  relatedPullRequests:\n    enabled: true\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportRelatedPullRequests(Write("report:\n  relatedPullRequests:\n    enabled: false\n")).Enabled);
        Assert.False(PolicyLoader.LoadReportRelatedPullRequests(Write("report:\n  relatedPullRequests:\n    enabled: off\n")).Enabled);
    }

    [Fact]
    public void AnUnrecognisedValue_StaysOn_WithOneWarning_AndTheKeyIsKnown()
    {
        var path = Write("report:\n  relatedPullRequests:\n    enabled: maybe\n");
        Assert.True(PolicyLoader.LoadReportRelatedPullRequests(path).Enabled);
        Assert.Equal("report.relatedPullRequests.enabled: 'maybe' is not a boolean; using true", Assert.Single(PolicyLoader.GetBooleanWarnings(path)));
        Assert.Empty(ReviewHost.PolicyDiagnostics.StructureWarnings(Write("report:\n  relatedPullRequests:\n    enabled: false\n")));
    }
}

/// <summary>
/// The list lines of hostile titles, shared with <c>.github/scripts/tests/test_related_pr_rendering.py</c>, which renders them with cmark-gfm (the
/// parser GitHub uses) and checks that the only link of a line is the built pull request link. This test keeps the fixture equal to what the code writes;
/// set <c>EIP_WRITE_FIXTURES=1</c> to rewrite it.
/// </summary>
public class RelatedPullRequestsRenderingFixtureTests
{
    internal const string Repo = "acme-co/acme-orders-web";

    internal static readonly string[] Titles =
    [
        "Plain title",
        "see https://example.invalid/a and HTTPS://example.invalid/b",
        "ftp://example.invalid/file and Http://example.invalid",
        "go to (www.example.invalid) or [WWW.example.invalid]",
        "a@b.com wrote it",
        "mailto:a@b.com and MAILTO:c@d.example",
        "xmpp:a@b.example",
        "[click](https://example.invalid/steal) ![x](https://example.invalid/i.png) <https://example.invalid/auto>",
        "<a href=\"https://example.invalid\">x</a> </details> <!-- hide",
        "fixes #12, GH-5 and acme-co/acme-orders-web#7, mentions @acme-co/admins",
        new string('a', 85) + " https://evil.invalid/steal/more",
        new string('a', 88) + " www.evil.invalid/more",
        new string('a', 90) + " a@evil.invalid",
    ];

    internal static string FixturePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, ".github", "scripts", "tests")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, ".github", "scripts", "tests", "fixtures", "related-pr-lines.json");
    }

    internal static string Render()
    {
        var merged = new DateTimeOffset(2030, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var items = Titles.Select((title, i) => new
        {
            title,
            url = RelatedPullRequestsMarkdown.PullRequestUrl(Repo, i + 1),
            line = RelatedPullRequestsMarkdown.Line(Repo, new RelatedPullRequest(i + 1, title, merged, 1, 1))
        });
        return System.Text.Json.JsonSerializer.Serialize(items, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";
    }

    [Fact]
    public void TheRenderingFixture_MatchesTheCode()
    {
        var path = FixturePath();
        var actual = Render();
        if (Environment.GetEnvironmentVariable("EIP_WRITE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
        }
        Assert.True(File.Exists(path), $"{path} is missing; run the tests with EIP_WRITE_FIXTURES=1 to write it.");
        Assert.Equal(actual, File.ReadAllText(path).Replace("\r\n", "\n"));
    }
}
