using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;
using ReviewHost.Tests.Golden;

namespace ReviewHost.Tests.Skills;

public class ChangedLinesBlamerTests : IDisposable
{
    private const string Repo = "acme-co/acme-orders-web";
    private const string File = "src/orders/checkout.ts";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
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
        var dir = Path.Combine(Path.GetTempPath(), $"eip-blame-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        return dir;
    }

    private static GoldenHistoryCommit C(int daysAgo, string subject, string text, bool merge = false) =>
        new() { DaysAgo = daysAgo, Subject = subject, Files = [File], Contents = new() { [File] = text }, Merge = merge };

    private (string Dir, string Tip) Build(params GoldenHistoryCommit[] commits)
    {
        var dir = NewDir();
        return (dir, GoldenCaseEngine.BuildHistory(dir, commits));
    }

    private static HashSet<string> Files(params string[] files) => files.ToHashSet(StringComparer.Ordinal);

    // A diff of the file that removes the given old-side lines (and adds one line for each), from a file of the given length.
    private static string Removing(string path, int length, params int[] removed)
    {
        var lines = new List<string> { $"diff --git a/{path} b/{path}", "index 1111111..2222222 100644", $"--- a/{path}", $"+++ b/{path}", $"@@ -1,{length} +1,{length} @@" };
        for (var i = 1; i <= length; i++)
        {
            if (removed.Contains(i))
            {
                lines.Add($"-old {i}");
                lines.Add($"+new {i}");
            }
            else
                lines.Add($" same {i}");
        }
        return string.Join("\n", lines) + "\n";
    }

    private const string Six = "l1\nl2\nl3\nl4\nl5\nl6\n";

    [Fact]
    public void TheEditedLines_AreChargedToTheirPullRequests_MostLinesFirst_AndOnlyNumbersAreKept()
    {
        var (dir, tip) = Build(
            C(300, "Add checkout (#3)", Six),
            C(120, "Merge pull request #9 from acme-co/discounts", "l1\nl2\nl3\nD4\nD5\nl6\n", merge: true),
            C(60, "Fix rounding, see http://example.invalid (#11)", "l1\nR2\nl3\nD4\nD5\nl6\n"),
            C(30, "Bump a helper without a pull request", "l1\nR2\nl3\nD4\nD5\nH6\n"));
        var limits = new AnalysisLimits();

        var blame = new ChangedLinesBlamer(new ProcessGitRunner()).Blame(dir, tip, Removing(File, 6, 2, 4, 5, 6), Files(File), 50, limits);

        Assert.NotNull(blame);
        Assert.Equal(4, blame.TracedLines);
        Assert.Equal(new[] { new BlamedPullRequest(9, 2), new BlamedPullRequest(11, 1) }, blame.Items);
        Assert.Empty(limits.Snapshot());
    }

    [Fact]
    public void ThePullRequestUnderReview_IsLeftOut()
    {
        var (dir, tip) = Build(C(300, "Add checkout (#3)", Six), C(10, "Early part of this change (#50)", "l1\nX2\nl3\nl4\nl5\nl6\n"));

        var blame = new ChangedLinesBlamer(new ProcessGitRunner()).Blame(dir, tip, Removing(File, 6, 1, 2), Files(File), 50, new AnalysisLimits());

        Assert.Equal(new[] { new BlamedPullRequest(3, 1) }, blame!.Items);
        Assert.Equal(2, blame.TracedLines);
    }

    [Fact]
    public void TheFinder_ListsTheBlamedPullRequestsFirst_AndDoesNotRepeatThemInTheFilesList()
    {
        var (dir, tip) = Build(C(80, "Add checkout (#3)", Six), C(60, "Fix rounding (#11)", "l1\nR2\nl3\nl4\nl5\nl6\n"));
        var limits = new AnalysisLimits();

        var related = new RelatedPullRequestsFinder().Find(dir, tip, [File], 50, Repo, Now, limits, new ChangedLinesInput(Removing(File, 6, 2), tip));

        Assert.Equal(new[] { 11 }, related!.Blame!.Items.Select(b => b.Number));
        Assert.Equal(new[] { 3 }, related.Items.Select(r => r.Number));
        Assert.Empty(limits.Snapshot());
    }

    [Fact]
    public void AShallowCheckout_RecordsOneLimit_AndBlamesNothing()
    {
        var git = new FakeGit { Shallow = true };
        var limits = new AnalysisLimits();

        var related = new RelatedPullRequestsFinder(git).Find("/repo", Sha, [File], 50, Repo, Now, limits, new ChangedLinesInput(Removing(File, 3, 2), Sha));

        Assert.Null(related);
        Assert.DoesNotContain(git.Calls, c => c.Contains("blame"));
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Skip, limit.Kind);
        Assert.Contains("shallow", limit.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ABlameCommitThatIsNotACommitId_IsNotPassedToGit()
    {
        var git = new FakeGit();

        new RelatedPullRequestsFinder(git).Find("/repo", Sha, [File], 50, Repo, Now, new AnalysisLimits(), new ChangedLinesInput(Removing(File, 3, 2), "--output=/tmp/x"));

        Assert.DoesNotContain(git.Calls, c => c.Contains("blame"));
    }

    [Fact]
    public void DeletedBinaryDocumentationAndUnlistedFiles_AreNotBlamed()
    {
        var diff = string.Join("\n",
            "diff --git a/src/orders/legacy.ts b/src/orders/legacy.ts", "deleted file mode 100644", "--- a/src/orders/legacy.ts", "+++ /dev/null", "@@ -1,2 +0,0 @@", "-a", "-b",
            "diff --git a/assets/logo.png b/assets/logo.png", "Binary files a/assets/logo.png and b/assets/logo.png differ",
            "diff --git a/assets/icon.png b/assets/icon.png", "--- a/assets/icon.png", "+++ b/assets/icon.png", "@@ -1 +1 @@", "-x", "+y",
            "diff --git a/src/orders/other.ts b/src/orders/other.ts", "--- a/src/orders/other.ts", "+++ b/src/orders/other.ts", "@@ -1 +1 @@", "-x", "+y",
            "diff --git a/src/orders/new.ts b/src/orders/new.ts", "new file mode 100644", "--- /dev/null", "+++ b/src/orders/new.ts", "@@ -0,0 +1 @@", "+x") + "\n";
        var git = new FakeGit();

        var blame = new ChangedLinesBlamer(git).Blame("/repo", Sha, diff, Files("src/orders/legacy.ts", "assets/logo.png", "assets/icon.png", "src/orders/new.ts"), 50, new AnalysisLimits());

        Assert.Null(blame);
        Assert.Empty(git.Calls);
    }

    [Fact]
    public void TheOldSideLineNumbers_FollowContextAndAddedLines_AndARenameIsBlamedAtItsOldPath()
    {
        var diff = string.Join("\n",
            "diff --git a/src/orders/old.ts b/src/orders/checkout.ts", "similarity index 80%", "rename from src/orders/old.ts", "rename to src/orders/checkout.ts",
            "--- a/src/orders/old.ts", "+++ b/src/orders/checkout.ts",
            "@@ -3,4 +3,3 @@", " c3", "+added", "-r4", "--- r5 looks like a header", " c6", "\\ No newline at end of file",
            "@@ -20,2 +21,1 @@", "-r20", " c21") + "\n";

        var removed = Assert.Single(ChangedLinesBlamer.Parse(diff, Files(File)));

        Assert.Equal("src/orders/old.ts", removed.OldPath);
        Assert.Equal(new[] { 4, 5, 20 }, removed.Lines);
    }

    [Fact]
    public void TheLineCap_BlamesOnlyTheFirstLines_AndRecordsACap()
    {
        var git = new FakeGit();
        var limits = new AnalysisLimits();

        new ChangedLinesBlamer(git, maxLines: 2).Blame("/repo", Sha, Removing(File, 6, 2, 3, 5), Files(File), 50, limits);

        var call = Assert.Single(git.Calls, c => c.Contains("blame"));
        Assert.Equal(new[] { "-L", "2,3" }, call.SkipWhile(a => a != "-L").Take(2));
        Assert.Single(call, a => a == "-L");
        Assert.Equal(new[] { Sha, "--", File }, call[^3..]);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Cap, limit.Kind);
        Assert.Equal(RelatedPullRequestsMarkdown.LimitArea, limit.Area);
    }

    [Fact]
    public void ATimeout_RecordsATimeoutLimit_AndAnUsedUpBudgetCallsNoGit()
    {
        var limits = new AnalysisLimits();
        Assert.Null(new ChangedLinesBlamer(new FakeGit { BlameResult = new GitRunResult(-1, "", TimedOut: true) }).Blame("/repo", Sha, Removing(File, 3, 2), Files(File), 50, limits));
        Assert.Equal(AnalysisLimitKinds.Timeout, Assert.Single(limits.Snapshot()).Kind);

        var git = new FakeGit();
        var spent = new AnalysisLimits();
        Assert.Null(new ChangedLinesBlamer(git, budget: TimeSpan.Zero).Blame("/repo", Sha, Removing(File, 3, 2), Files(File), 50, spent));
        Assert.Empty(git.Calls);
        Assert.Equal(AnalysisLimitKinds.Timeout, Assert.Single(spent.Snapshot()).Kind);
    }

    [Fact]
    public void AFailedBlame_RecordsASkipLimit()
    {
        var limits = new AnalysisLimits();

        Assert.Null(new ChangedLinesBlamer(new FakeGit { BlameResult = new GitRunResult(128, "") }).Blame("/repo", Sha, Removing(File, 3, 2), Files(File), 50, limits));

        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void LineText_IsNeverRead_SoAHostileLineCannotNameAPullRequest()
    {
        var sha = new string('a', 40);
        var porcelain = string.Join("\n",
            $"{sha} 1 1 2", "author x", "summary Plain commit without a number", "filename f.ts", "\tsummary Fix (#99)",
            $"{sha} 2 2", $"\t{new string('b', 40)} 1 1 1", "");
        var counts = new Dictionary<int, int>();

        Assert.Equal(2, ChangedLinesBlamer.Count(porcelain, counts, null));
        Assert.Empty(counts);
    }

    [Fact]
    public void AFileWithOnlyAddedLines_IsNeverBlamed_SoTheWholeFileIsNotRead()
    {
        var appendOnly = string.Join("\n",
            "diff --git a/src/orders/a.ts b/src/orders/a.ts", "--- a/src/orders/a.ts", "+++ b/src/orders/a.ts", "@@ -1,2 +1,3 @@", " a1", " a2", "+a3") + "\n";
        var git = new FakeGit();

        new ChangedLinesBlamer(git).Blame("/repo", Sha, appendOnly + Removing("src/orders/b.ts", 3, 2), Files("src/orders/a.ts", "src/orders/b.ts"), 50, new AnalysisLimits());

        var call = Assert.Single(git.Calls);
        Assert.Equal("src/orders/b.ts", call[^1]);
        Assert.Contains("-L", call);

        var onlyAdded = new FakeGit();
        Assert.Null(new ChangedLinesBlamer(onlyAdded).Blame("/repo", Sha, appendOnly, Files("src/orders/a.ts"), 50, new AnalysisLimits()));
        Assert.Empty(onlyAdded.Calls);
    }

    [Fact]
    public void AFileWithOnlyAddedLines_BeforeTheLineCap_DoesNotTakeAPlaceInIt()
    {
        var appendOnly = string.Join("\n",
            "diff --git a/src/orders/a.ts b/src/orders/a.ts", "--- a/src/orders/a.ts", "+++ b/src/orders/a.ts", "@@ -1 +1,2 @@", " a1", "+a2") + "\n";
        var git = new FakeGit();

        new ChangedLinesBlamer(git, maxLines: 1).Blame("/repo", Sha, appendOnly + Removing("src/orders/b.ts", 3, 2, 3), Files("src/orders/a.ts", "src/orders/b.ts"), 50, new AnalysisLimits());

        var call = Assert.Single(git.Calls);
        Assert.Equal(new[] { "-L", "2,2" }, call.SkipWhile(a => a != "-L").Take(2));
        Assert.Equal("src/orders/b.ts", call[^1]);
    }

    [Fact]
    public void AChangedFileNamedWithABackslash_IsBlamedUnderItsGitName()
    {
        var git = new FakeGit();
        const string name = "src\\orders\\x.ts";

        new RelatedPullRequestsFinder(git).Find("/repo", Sha, [name], 50, Repo, Now, new AnalysisLimits(), new ChangedLinesInput(Removing(name, 3, 2), Sha));

        var call = Assert.Single(git.Calls, c => c.Contains("blame"));
        Assert.Equal(name, call[^1]);
    }

    [Fact]
    public void AValidQuotedName_IsBlamed_AndANameThatIsNotUtf8_IsNot()
    {
        var odd = string.Join("\n",
            "diff --git \"a/\\\"odd.ts\" \"b/\\\"odd.ts\"", "--- \"a/\\\"odd.ts\"", "+++ \"b/\\\"odd.ts\"", "@@ -1 +1 @@", "-x", "+y") + "\n";
        var removed = Assert.Single(ChangedLinesBlamer.Parse(odd, Files("\"odd.ts")));
        Assert.Equal("\"odd.ts", removed.OldPath);
        Assert.Equal(new[] { 1 }, removed.Lines);

        var lossy = string.Join("\n",
            "diff --git \"a/src/\\377.ts\" \"b/src/\\377.ts\"", "--- \"a/src/\\377.ts\"", "+++ \"b/src/\\377.ts\"", "@@ -1 +1 @@", "-x", "+y") + "\n";
        var key = GitQuotedPath.NewHeaderPath("\"b/src/\\377.ts\"")!;
        Assert.Empty(ChangedLinesBlamer.Parse(lossy, Files(key)));
    }

    [Fact]
    public void AFailedLog_AfterABlameThatWorked_KeepsTheBlamedList_AndNamesOnlyTheFilesList()
    {
        var sha = new string('c', 40);
        var git = new FakeGit
        {
            BlameResult = new GitRunResult(0, $"{sha} 2 2 1\nsummary Fix rounding (#11)\nfilename {File}\n\tx\n"),
            LogResult = new GitRunResult(128, ""),
        };
        var limits = new AnalysisLimits();

        var related = new RelatedPullRequestsFinder(git).Find("/repo", Sha, [File], 50, Repo, Now, limits, new ChangedLinesInput(Removing(File, 3, 2), Sha));

        Assert.Equal(new[] { 11 }, related!.Blame!.Items.Select(b => b.Number));
        Assert.Empty(related.Items);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Skip, limit.Kind);
        Assert.Contains("touched the same files or modules are not listed", limit.Detail, StringComparison.Ordinal);

        var slowGit = new FakeGit { BlameResult = git.BlameResult, LogResult = new GitRunResult(-1, "", TimedOut: true) };
        var slow = new AnalysisLimits();
        var timedOut = new RelatedPullRequestsFinder(slowGit).Find("/repo", Sha, [File], 50, Repo, Now, slow, new ChangedLinesInput(Removing(File, 3, 2), Sha));
        Assert.Equal(new[] { 11 }, timedOut!.Blame!.Items.Select(b => b.Number));
        var timeout = Assert.Single(slow.Snapshot());
        Assert.Equal(AnalysisLimitKinds.Timeout, timeout.Kind);
        Assert.Contains("touched the same files or modules are not listed", timeout.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void EqualLineCounts_PutTheLowerNumberFirst()
    {
        var porcelain = string.Join("\n",
            $"{new string('a', 40)} 1 1 1", "summary Later change (#30)", "\tx",
            $"{new string('b', 40)} 2 2 1", "summary Earlier change (#12)", "\ty",
            $"{new string('c', 40)} 3 3 1", "summary Another change (#21)", "\tz", "");
        var git = new FakeGit { BlameResult = new GitRunResult(0, porcelain) };

        var blame = new ChangedLinesBlamer(git).Blame("/repo", Sha, Removing(File, 3, 1, 2, 3), Files(File), 50, new AnalysisLimits());

        Assert.Equal(new[] { 12, 21, 30 }, blame!.Items.Select(b => b.Number));
    }

    [Fact]
    public void AFailedBlameOfOneFile_PassesOverIt_AndTracesTheNextFile()
    {
        var sha = new string('d', 40);
        var git = new FakeGit
        {
            BlameFor = call => call[^1] == "src/orders/a.ts"
                ? new GitRunResult(128, "")
                : new GitRunResult(0, $"{sha} 2 2 1\nsummary Fix totals (#14)\n\tx\n"),
        };
        var limits = new AnalysisLimits();

        var blame = new ChangedLinesBlamer(git).Blame("/repo", Sha, Removing("src/orders/a.ts", 3, 2) + Removing("src/orders/b.ts", 3, 2), Files("src/orders/a.ts", "src/orders/b.ts"), 50, limits);

        Assert.Equal(2, git.Calls.Count);
        Assert.Equal(new[] { new BlamedPullRequest(14, 1) }, blame!.Items);
        Assert.Equal(1, blame.TracedLines);
        Assert.Equal(AnalysisLimitKinds.Skip, Assert.Single(limits.Snapshot()).Kind);
    }

    [Fact]
    public void Ranges_MergeConsecutiveLines()
    {
        Assert.Equal(new[] { (1, 3), (5, 5), (9, 10) }, ChangedLinesBlamer.Ranges([3, 1, 2, 5, 10, 9, 2, 0]));
    }

    private sealed class FakeGit : IGitRunner
    {
        public List<string[]> Calls { get; } = new();

        public bool Shallow { get; init; }

        public GitRunResult? BlameResult { get; init; }

        public GitRunResult? LogResult { get; init; }

        public Func<string[], GitRunResult>? BlameFor { get; init; }

        public GitRunResult Run(string workingDirectory, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Calls.Add(arguments.ToArray());
            if (arguments[0] == "rev-parse")
                return new GitRunResult(0, Shallow ? "true\n" : "false\n");
            if (arguments.Contains("blame"))
                return BlameFor?.Invoke(arguments.ToArray()) ?? BlameResult ?? new GitRunResult(0, "");
            return LogResult ?? new GitRunResult(0, "");
        }
    }
}

public class ChangedLinesBlameMarkdownTests
{
    private const string Repo = "acme-co/acme-orders-web";

    [Fact]
    public void TheFirstLine_IsMarked_AndALineHoldsOnlyTheLinkedNumberAndCounts()
    {
        Assert.Equal(
            "- [#24](https://github.com/acme-co/acme-orders-web/pull/24) · most likely brought in the changed code · last changed 2 of the 4 lines checked",
            RelatedPullRequestsMarkdown.BlameLine(Repo, new BlamedPullRequest(24, 2), 4, first: true));
        Assert.Equal(
            "- [#27](https://github.com/acme-co/acme-orders-web/pull/27) · last changed 1 of the 1 line checked",
            RelatedPullRequestsMarkdown.BlameLine(Repo, new BlamedPullRequest(27, 1), 1, first: false));
        Assert.Equal("- #27 · last changed 1 of the 4 lines checked", RelatedPullRequestsMarkdown.BlameLine("not a slug", new BlamedPullRequest(27, 1), 4, first: false));
    }

    [Fact]
    public void TheSection_ShowsTheBlamedPullRequests_WithoutAFilesList()
    {
        var lines = new List<string>();

        RelatedPullRequestsMarkdown.AppendSection(lines, new RelatedPullRequestList(Repo, [], Blame: new ChangedLinesBlame([new BlamedPullRequest(24, 3)], 3)));

        Assert.Equal("<summary><strong>Related pull requests (1)</strong></summary>", lines[1]);
        Assert.Contains(lines, l => l.StartsWith("Pull requests that last changed the lines", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("Pull requests merged into the base branch", StringComparison.Ordinal));
        Assert.Contains("- [#24](https://github.com/acme-co/acme-orders-web/pull/24) · most likely brought in the changed code · last changed 3 of the 3 lines checked", lines);
    }

    [Fact]
    public void AnEmptyList_AppendsNothing()
    {
        var lines = new List<string>();

        RelatedPullRequestsMarkdown.AppendSection(lines, new RelatedPullRequestList(Repo, [], Blame: new ChangedLinesBlame([], 2)));

        Assert.Empty(lines);
    }
}
