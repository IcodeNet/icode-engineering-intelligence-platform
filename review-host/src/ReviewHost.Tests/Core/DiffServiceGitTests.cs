using System.Diagnostics;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The file list, the file filter and the walkthrough over a real git repository: a non-ASCII path, a submodule, a symbolic link to a directory, a binary
/// file and a file over the size limit.
/// </summary>
public class DiffServiceGitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-diffgit-{Guid.NewGuid():N}");

    public DiffServiceGitTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (!Directory.Exists(_root))
            return;
        // .NET cannot name a file whose name is not valid UTF-8, so such a file is removed by rm.
        if (!OperatingSystem.IsWindows())
        {
            using var rm = Process.Start(new ProcessStartInfo("rm", ["-rf", _root]) { UseShellExecute = false });
            rm?.WaitForExit();
        }
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-c", "user.name=EIP Test", "-c", "user.email=test@example.test", "-c", "commit.gpgsign=false" }.Concat(args))
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        // Both streams are read at the same time, so a long error message cannot fill its pipe while the output is read.
        var errorRead = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        var error = errorRead.GetAwaiter().GetResult();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public void NonAsciiPaths_Submodules_AndDirectoryLinks_AreNotTakenForFilesOverTheSizeLimit()
    {
        if (OperatingSystem.IsWindows())
            return; // A symbolic link needs extra rights on Windows; CI runs on Linux.

        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");

        Write("src/app/café.ts", "export const a = 1;\n");
        Write("src/shared/util.ts", "export const b = 2;\n");
        Directory.CreateSymbolicLink(Path.Combine(_root, "src/link"), "shared");
        Write("assets/logo.png", "not really a png");
        Write("data/seed.sql", new string('x', (int)DiffService.DefaultMaxFileBytes + 10) + "\n");
        Git("add", "-A");
        Git("update-index", "--add", "--cacheinfo", $"160000,{baseSha},vendor/lib");
        Git("commit", "-q", "-m", "head");
        var headSha = Git("rev-parse", "HEAD");

        var changed = DiffService.GetChangedFiles(_root, baseSha, headSha);
        Assert.Contains("src/app/café.ts", changed);
        Assert.Contains("vendor/lib", changed);
        Assert.Contains("src/link", changed);

        var limits = new AnalysisLimits();
        var filter = DiffService.Filter(_root, changed, limits);
        Assert.Equal(new[] { "src/app/café.ts", "src/shared/util.ts" }, filter.Kept.OrderBy(p => p, StringComparer.Ordinal));
        var reasons = filter.Skipped.ToDictionary(f => f.Path, f => f.Reason);
        Assert.Equal(ReviewSkipReason.Binary, reasons["assets/logo.png"]);
        Assert.Equal(ReviewSkipReason.OverSizeLimit, reasons["data/seed.sql"]);
        Assert.Equal(ReviewSkipReason.Missing, reasons["vendor/lib"]);
        Assert.Equal(ReviewSkipReason.Missing, reasons["src/link"]);
        // The Diff limit counts the same files that the walkthrough names as over the size limit.
        Assert.Equal(1, Assert.Single(limits.Snapshot(), l => l.Area == "Diff").Count);

        var diff = DiffService.GetUnifiedDiff(_root, baseSha, headSha);
        var section = new List<string>();
        WalkthroughMarkdown.AppendSection(section, ChangeWalkthroughBuilder.Build(filter.Kept, diff, filter.Skipped));
        var text = string.Join("\n", section);

        Assert.Contains("| `src/app` | 1 | +1 / −0 | 1 source; adds `café.ts` |", section);
        Assert.Contains("skips `assets/logo.png` (binary) and `data/seed.sql` (over the size limit)", text);
        Assert.Equal(1, section.Count(l => l.StartsWith('|') && l.Contains("over the size limit")));
        Assert.DoesNotContain("vendor/lib", text);
        Assert.DoesNotContain("src/link", text);
    }

    // The file list is read NUL-separated, so a name with a backslash, a tab or a trailing space is listed as it is, the same as the diff reader keys it.
    [Fact]
    public void UnusualNames_AreListedAsTheyAre_AndMatchTheDiff()
    {
        if (OperatingSystem.IsWindows())
            return; // A backslash or a tab cannot be in a Windows file name; CI runs on Linux.

        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");

        string[] names = ["src/x.js", "src\\x.js", "src/acme trail ", "src/acme\ttab.ts", "src/caf\u00e9.ts"];
        foreach (var name in names)
            Write(name, "export const a = 1;\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "head");
        var headSha = Git("rev-parse", "HEAD");

        var changed = DiffService.GetChangedFiles(_root, baseSha, headSha);
        Assert.Equal(names.Order(StringComparer.Ordinal), changed.Order(StringComparer.Ordinal));
        var added = UnifiedDiffLines.ParseAddedLines(DiffService.GetUnifiedDiff(_root, baseSha, headSha));
        Assert.Equal(names.Order(StringComparer.Ordinal), added.Order.Order(StringComparer.Ordinal));
    }

    // The name with the byte 0xFF, which UTF-8 (the usual way of writing text as bytes) cannot read, as git quotes it; and a different file whose
    // name really holds U+FFFD, the replacement character shown for unreadable text.
    private const string LossyKey = "\"src/bad\\377.js\"";
    private const string TwinName = "src/bad\uFFFD.js";

    // A fake key built at run time, so no key-shaped text is in the source.
    private static readonly string FakeKey = "AKIA" + new string('7', 16);

    /// <summary>
    /// Writes <paramref name="content"/> to a file whose name is given as a shell <c>printf</c> format with octal escapes, so its bytes need not be
    /// valid UTF-8. False when it could not be made; a test that needs one is a <see cref="RawNameFactAttribute"/>, skipped where such a name cannot be made.
    /// </summary>
    private bool TryWriteRawName(string printfName, string content)
    {
        var psi = new ProcessStartInfo("sh") { WorkingDirectory = _root, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("f=\"$(printf \"$2\")\" && mkdir -p \"$(dirname \"$f\")\" && printf '%s' \"$1\" > \"$f\"");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add(content);
        psi.ArgumentList.Add(printfName);
        using var p = Process.Start(psi)!;
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 && Git("ls-files", "--others", "--exclude-standard").Length > 0;
    }

    // A base commit, then a head commit that adds the file with an invalid byte in its name. False when the file system refuses the name.
    private bool CommitLossyFile(string content, out string baseSha, out string headSha)
    {
        baseSha = headSha = "";
        Git("init", "-q");
        // The twin, whose name really holds U+FFFD, is in the base commit and is not changed; its key is on line 5.
        Write(TwinName, "c\nsafe\na\nb\nkey " + FakeKey + "\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        baseSha = Git("rev-parse", "HEAD");
        if (!TryWriteRawName("src/bad\\377.js", content))
            return false;
        Git("add", "-A");
        Git("commit", "-q", "-m", "head");
        headSha = Git("rev-parse", "HEAD");
        return true;
    }

    [RawNameFact]
    public void ANameThatIsNotValidUtf8_AndItsReplacementCharacterTwin_HaveSeparateKeys_AndTheListKeyIsTheDiffKey()
    {
        Assert.True(CommitLossyFile("lossy line\n", out var baseSha, out _), "sh and printf could not make the file whose name is not valid UTF-8.");
        Write(TwinName, "c\nsafe\na\nb\nkey " + FakeKey + "\ntwin line\n");
        Git("commit", "-q", "-am", "twin");
        var headSha = Git("rev-parse", "HEAD");

        var changed = DiffService.GetChangedFiles(_root, baseSha, headSha);
        var added = UnifiedDiffLines.ParseAddedLines(DiffService.GetUnifiedDiff(_root, baseSha, headSha));

        Assert.Equal(new[] { LossyKey, TwinName }.Order(StringComparer.Ordinal), changed.Order(StringComparer.Ordinal));
        Assert.Equal(changed.Order(StringComparer.Ordinal), added.Order.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "lossy line" }, added.ByFile[LossyKey].Select(l => l.Text).ToArray());
        Assert.Equal(new[] { "twin line" }, added.ByFile[TwinName].Select(l => l.Text).ToArray());
        // The file filter keeps the name: it is a changed file, though no check opens it by this text.
        Assert.Contains(LossyKey, DiffService.Filter(_root, changed).Kept);
    }

    [RawNameFact]
    public void SecretScanRecovery_ForANameThatIsNotValidUtf8_ScansItsAddedLines_NeverReadsTheTwin_AndRecordsTheLimit()
    {
        Assert.True(CommitLossyFile("safe\nkey " + FakeKey + "\n", out var baseSha, out var headSha), "sh and printf could not make the file whose name is not valid UTF-8.");
        // The diff from git, cut off: its hunk header promises a line more than it holds, so the scan cannot follow it and tries to read the file whole.
        var diff = DiffService.GetUnifiedDiff(_root, baseSha, headSha)!;
        Assert.Contains("@@ -0,0 +1,2 @@", diff);
        diff = diff.Replace("@@ -0,0 +1,2 @@", "@@ -0,0 +1,9 @@", StringComparison.Ordinal);
        Assert.NotEmpty(UnifiedDiffLines.ParseAddedLines(diff).UnparsedFiles);
        var policy = Path.Combine(_root, "policy.yml");
        File.WriteAllText(policy, "secretScan:\n  enabled: true\n  severity: Blocker\n  patterns:\n    - id: AwsKey\n      regex: \"AKIA[0-9A-Z]{16}\"\n");
        var context = new ReviewContext { RepoRoot = _root, PolicyPath = policy, UnifiedDiff = diff, ChangedFiles = DiffService.GetChangedFiles(_root, baseSha, headSha) };

        var findings = new ReviewHost.Skills.SecretScanSkill().Evaluate(context);
        var limits = new AnalysisLimits();
        context.ReadSkips.AddTo(limits);

        // Only the added line of the file itself, line 2; the twin's key on line 5 is never read in its place.
        var finding = Assert.Single(findings);
        Assert.Equal((LossyKey, (int?)2), (finding.File, finding.Line));
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal("SafeFileReader", limit.Area);
        Assert.Contains("not valid UTF-8", limit.Detail, StringComparison.Ordinal);
    }

    [RawNameFact]
    public void QuoteBytes_WritesANameAsGitQuotesIt()
    {
        Git("init", "-q");
        // Each name as a printf format: a byte that is not valid UTF-8, a valid non-ASCII letter, control characters, a quote, a backslash, DEL, a space.
        string[] formats = ["q/bad\\377.js", "q/caf\\303\\251.js", "q/t\\tn\\nr\\rv\\vf\\fa\\ab\\b.js", "q/c\\001\\037.js", "q/q\\\"b\\\\\\\\.js", "q/del\\177.js", "q/mix \\303\\251\\200.js"];
        foreach (var format in formats)
        {
            Assert.True(TryWriteRawName(format, "x\n"), $"sh and printf could not make the file '{format}'.");
        }
        Git("add", "-A");

        var raw = GitBytes("ls-files", "-z").Split((byte)0);
        var quoted = Git("-c", "core.quotepath=true", "ls-files").Split('\n');

        Assert.Equal(formats.Length, raw.Length);
        Assert.Equal(raw.Length, quoted.Length);
        for (var i = 0; i < raw.Length; i++)
            Assert.Equal(quoted[i], GitQuotedPath.QuoteBytes(raw[i]));
    }

    // The bytes of git's standard output, entries split by the caller.
    private GitOutput GitBytes(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _root, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var bytes = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(bytes);
        p.WaitForExit();
        return new GitOutput(bytes.ToArray());
    }

    private sealed record GitOutput(byte[] Bytes)
    {
        public byte[][] Split(byte separator)
        {
            var parts = new List<byte[]>();
            var start = 0;
            for (var i = 0; i < Bytes.Length; i++)
            {
                if (Bytes[i] != separator)
                    continue;
                parts.Add(Bytes[start..i]);
                start = i + 1;
            }
            if (start < Bytes.Length)
                parts.Add(Bytes[start..]);
            return parts.ToArray();
        }
    }

    // In a linked worktree (git worktree add), .git is a file that points to the repository. The diff and the file list are read there as in the
    // main checkout, not left empty.
    [Fact]
    public void ALinkedWorktree_GivesTheSameFilesAndDiff()
    {
        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        Write("src/acme.cs", "class Acme { }\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "head");
        var headSha = Git("rev-parse", "HEAD");
        var worktree = _root + "-worktree";
        Git("worktree", "add", "-q", worktree, headSha);
        try
        {
            Assert.True(File.Exists(Path.Combine(worktree, ".git")));

            Assert.Equal(new[] { "src/acme.cs" }, DiffService.GetChangedFiles(worktree, baseSha, headSha));
            Assert.Equal(DiffService.GetUnifiedDiff(_root, baseSha, headSha), DiffService.GetUnifiedDiff(worktree, baseSha, headSha));
            Assert.NotNull(DiffService.GetUnifiedDiff(worktree, baseSha, headSha));
        }
        finally
        {
            try { Directory.Delete(worktree, true); } catch { }
        }
    }

    // The failure that EIP writes for git's exit code 128, with the first line of git's error output after it. Only what EIP controls is asserted:
    // git's own wording differs between versions (one says "not a git repository" where another says "gitfile ..."), so it is not pinned.
    private static void AssertGitError(string? failure)
    {
        const string prefix = "git exited with code 128: ";
        Assert.NotNull(failure);
        Assert.StartsWith(prefix, failure);
        Assert.True(failure!.Length > prefix.Length && failure != prefix + "no error message", $"no line of git's error output follows: {failure}");
    }

    // A checkout that git reads gives the change and no failure.
    [Fact]
    public void ReadChange_GivesTheFilesAndTheDiff_AndNoFailure()
    {
        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        Write("src/acme.cs", "class Acme { }\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "head");

        var change = DiffService.ReadChange(_root, baseSha, Git("rev-parse", "HEAD"));

        Assert.Null(change.Failure);
        Assert.Equal(new[] { "src/acme.cs" }, change.Files);
        Assert.NotNull(change.Diff);
    }

    // A branch that is behind its base: the base gained a commit after the branch started. The change is the branch's own, measured from the merge
    // base, as GitHub's file list shows it: the base's newer commit is not counted as the pull request undoing it.
    [Fact]
    public void ReadChange_ABranchBehindItsBase_GivesOnlyTheBranchsOwnChange()
    {
        var (baseSha, headSha) = BranchBehindItsBase();

        var change = DiffService.ReadChange(_root, baseSha, headSha);

        Assert.Null(change.Failure);
        Assert.Null(change.RangeNote);
        Assert.Equal(new[] { "docs/guide.md" }, change.Files);
        Assert.DoesNotContain("src/orders.cs", change.Diff);
        Assert.Equal(Git("merge-base", baseSha, headSha), DiffService.ResolveRange(_root, baseSha, headSha).From);
        // The related pull requests section blames the edited lines at the same commit.
        Assert.Equal(Git("merge-base", baseSha, headSha), change.From);
        // The file list GitHub shows for the pull request is the three-dot diff.
        Assert.Equal(Git("diff", "--name-only", $"{baseSha}...{headSha}"), string.Join('\n', change.Files));
    }

    // A shallow checkout of the pull request's merge commit holds the base and head commits one deep, and no merge base. The change is read from the
    // base to the merge commit, which holds the branch's own change on top of the base, and the range says so for Analysis limits.
    [Fact]
    public void ReadChange_AShallowMergeCheckout_ReadsTheMergeCommit_AndSaysSo()
    {
        var (baseSha, headSha) = BranchBehindItsBase();
        Git("checkout", "-q", "--detach", baseSha);
        Git("merge", "-q", "--no-ff", "--no-edit", headSha);
        Git("update-ref", "refs/heads/acme-merge", "HEAD");
        Git("branch", "-f", "acme-base", baseSha);
        Git("branch", "-f", "acme-head", headSha);
        var shallow = Path.Combine(_root, "shallow");
        Git("clone", "-q", "--depth", "1", "--branch", "acme-merge", "file://" + _root, shallow);
        GitIn(shallow, "fetch", "-q", "--depth=1", "origin", "acme-base", "acme-head");

        var change = DiffService.ReadChange(shallow, baseSha, headSha);

        Assert.Null(change.Failure);
        Assert.Equal(new[] { "docs/guide.md" }, change.Files);
        Assert.Contains("merge commit", change.RangeNote);
    }

    // No merge base and no merge commit (unrelated histories): the change is read from the base to the head, and the range says what that may show.
    [Fact]
    public void ReadChange_NoMergeBase_ReadsBaseToHead_AndSaysSo()
    {
        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "--orphan", "acme-other");
        Write("docs/guide.md", "Guide\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "other");

        var change = DiffService.ReadChange(_root, baseSha, Git("rev-parse", "HEAD"));

        Assert.Null(change.Failure);
        Assert.Contains("undoing them", change.RangeNote);
    }

    // The base gains src/orders.cs after the branch starts; the branch adds docs/guide.md. Returns the base's newest commit and the branch's head.
    private (string BaseSha, string HeadSha) BranchBehindItsBase()
    {
        Git("init", "-q", "-b", "main");
        Write("README.md", "acme-orders-web\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "start");
        Git("checkout", "-q", "-b", "acme-docs");
        Write("docs/guide.md", "Guide\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "docs");
        var headSha = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "main");
        Write("src/orders.cs", string.Concat(Enumerable.Repeat("class Orders { }\n", 50)));
        Git("add", "-A");
        Git("commit", "-q", "-m", "orders");
        return (Git("rev-parse", "HEAD"), headSha);
    }

    private void GitIn(string directory, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
    }

    // A .git file that points to a folder that does not exist: git cannot read the checkout, and the failure says so with git's own message.
    [Fact]
    public void ReadChange_ABrokenGitFile_IsAFailure()
    {
        File.WriteAllText(Path.Combine(_root, ".git"), "gitdir: " + Path.Combine(_root, "missing-repository") + "\n");

        var change = DiffService.ReadChange(_root, "HEAD~1", "HEAD");

        Assert.Empty(change.Files);
        Assert.Null(change.Diff);
        AssertGitError(change.Failure);
    }

    // A base commit that is not in the checkout (a shallow clone, for example) is a failure, not an empty change.
    [Fact]
    public void ReadChange_AMissingBaseCommit_IsAFailure()
    {
        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");

        var change = DiffService.ReadChange(_root, new string('1', 40), Git("rev-parse", "HEAD"));

        Assert.Empty(change.Files);
        AssertGitError(change.Failure);
    }

    // A checkout that git does not trust, because another user owns it ("dubious ownership"), is a failure. GIT_TEST_ASSUME_DIFFERENT_OWNER makes
    // git treat the checkout as owned by another user, for this test's git calls only; the test is skipped where git does not honour it.
    [DubiousOwnershipFact]
    public void ReadChange_AnUntrustedCheckout_IsAFailure()
    {
        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var head = Git("rev-parse", "HEAD");
        DiffService.GitEnvironmentForTests.Value = new Dictionary<string, string> { ["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1" };
        try
        {
            var change = DiffService.ReadChange(_root, head, head);

            Assert.Empty(change.Files);
            AssertGitError(change.Failure);
        }
        finally
        {
            DiffService.GitEnvironmentForTests.Value = null;
        }
    }

    // No .git folder or file at all.
    [Fact]
    public void ReadChange_NoCheckout_IsAFailure()
    {
        Assert.Equal("the checkout has no .git folder or file", DiffService.ReadChange(_root, "HEAD~1", "HEAD").Failure);
    }

    // The failure is an Analysis limits entry in every run; the note says whether the gate fails, and only a gating run fails.
    [Theory]
    [InlineData(true, "so the gate fails")]
    [InlineData(false, "This run is advisory, so it does not fail")]
    public void RecordFailure_RecordsALimit_AndFailsOnlyAGatingRun(bool gating, string noteEnds)
    {
        var limits = new AnalysisLimits();
        var warnings = new List<string>();

        var fails = DiffService.RecordFailure("git exited with code 128: fatal: bad object acme", limits, warnings, gating);

        Assert.Equal(gating, fails);
        var limit = Assert.Single(limits.Snapshot());
        Assert.Equal(("Diff", "skip"), (limit.Area, limit.Kind));
        Assert.Contains("fatal: bad object acme", limit.Detail);
        Assert.Contains(noteEnds, Assert.Single(warnings));
    }

    // A shell script that the git calls of this test run in place of git, with a .git folder so the checkout counts as one.
    private void FakeGit(string body, TimeSpan deadline)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        var script = Path.Combine(_root, "fake-git.sh");
        File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        DiffService.GitExecutableForTests.Value = script;
        DiffService.GitTimeoutForTests.Value = deadline;
    }

    private static void RealGit()
    {
        DiffService.GitExecutableForTests.Value = null;
        DiffService.GitTimeoutForTests.Value = null;
    }

    // A git that hangs with its pipes open is stopped at the deadline, and the call is a failure.
    [UnixShellFact]
    public void ReadChange_AGitThatHangs_IsStoppedAtTheDeadline()
    {
        FakeGit("sleep 60", TimeSpan.FromSeconds(1));
        try
        {
            var clock = Stopwatch.StartNew();
            var change = DiffService.ReadChange(_root, "base", "head");

            Assert.Equal("git did not finish within 1 second(s)", change.Failure);
            Assert.Empty(change.Files);
            // One call: the merge base, stopped at its one-second deadline, ends the read.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
        }
        finally
        {
            RealGit();
        }
    }

    // A git that writes much more to its error output than a pipe holds (about 64 KB) before it writes its output does not block the read.
    [UnixShellFact]
    public void ReadChange_AGitThatWritesMuchErrorOutput_DoesNotBlock()
    {
        FakeGit("head -c 300000 /dev/zero | tr '\\000' 'e' >&2\nprintf 'src/acme.cs\\000'", TimeSpan.FromSeconds(20));
        try
        {
            var change = DiffService.ReadChange(_root, "base", "head");

            Assert.Null(change.Failure);
            Assert.Equal(new[] { "src/acme.cs" }, change.Files);
        }
        finally
        {
            RealGit();
        }
    }

    // The file list reads but the diff fails: the change is a failure, with no files and no diff, so no check sees a partial change.
    [UnixShellFact]
    public void ReadChange_AFailedDiff_IsAFailure_EvenWhenTheFileListReads()
    {
        FakeGit("case \"$*\" in *--name-only*) printf 'src/acme.cs\\000' ;; *) echo 'fatal: acme diff failed' >&2; exit 1 ;; esac", TimeSpan.FromSeconds(20));
        try
        {
            var change = DiffService.ReadChange(_root, "base", "head");

            Assert.Equal("git exited with code 1: fatal: acme diff failed", change.Failure);
            Assert.Empty(change.Files);
            Assert.Null(change.Diff);
        }
        finally
        {
            RealGit();
        }
    }

    // The Review Host itself, run as a process on a checkout without the base commit: a gating run exits 1 and records the gate as failed in
    // run-summary.json; an advisory run exits 0. Both record the Analysis limits entry. An EIP_GIT_TIMEOUT_SECONDS that cannot be used gives its
    // EIP-Config note in report.md.
    [Theory]
    [InlineData(false, 1, false, null)]
    [InlineData(true, 0, true, null)]
    [InlineData(true, 0, true, "two minutes")]
    public async Task TheHost_FailsAGatingRun_WhenGitCannotReadTheChange(bool advisory, int exitCode, bool gatePassed, string? timeout)
    {
        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var policy = Path.Combine(_root, "eip-policy.yml");
        File.WriteAllText(policy, "gate:\n  advisoryOnly: false\n");
        var output = Path.Combine(_root, "eip-out");
        var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = _root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ReviewHost.dll"));
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("EIP_", StringComparison.Ordinal) || k.StartsWith("GITHUB_", StringComparison.Ordinal)).ToList())
            psi.Environment.Remove(name);
        psi.Environment["GITHUB_WORKSPACE"] = _root;
        psi.Environment["EIP_POLICY_PATH"] = policy;
        psi.Environment["EIP_BASE_POLICY_PATH"] = policy;
        psi.Environment["EIP_OUTPUT"] = output;
        psi.Environment["EIP_ADVISORY_ONLY"] = advisory ? "true" : "false";
        psi.Environment["EIP_BASE_SHA"] = new string('1', 40);
        psi.Environment["EIP_HEAD_SHA"] = Git("rev-parse", "HEAD");
        if (timeout != null)
            psi.Environment["EIP_GIT_TIMEOUT_SECONDS"] = timeout;
        using var host = Process.Start(psi)!;
        var stdout = host.StandardOutput.ReadToEndAsync();
        var stderr = host.StandardError.ReadToEndAsync();
        Assert.True(host.WaitForExit(TimeSpan.FromSeconds(120)), "the host did not finish");

        Assert.True(exitCode == host.ExitCode, $"exit {host.ExitCode}: {await stderr} {await stdout}");
        using var summary = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "run-summary.json")));
        Assert.Equal(gatePassed, summary.RootElement.GetProperty("GatePassed").GetBoolean());
        var report = File.ReadAllText(Path.Combine(output, "report.md"));
        Assert.Contains("git could not read the change between the base and head commits", report);
        var note = $"EIP_GIT_TIMEOUT_SECONDS: '{timeout}' is not a whole number of seconds from 1 to 3600; each git call is limited to 120 seconds";
        Assert.Equal(timeout != null, report.Contains(note, StringComparison.Ordinal));
    }

    // When the file list fails, the diff is not run: a git that hangs on every call costs one deadline. The fake git counts its calls.
    [UnixShellFact]
    public void ReadChange_AFailedFileList_DoesNotRunTheDiff()
    {
        FakeGit("echo call >> calls.txt\nsleep 60", TimeSpan.FromSeconds(1));
        try
        {
            var clock = Stopwatch.StartNew();
            var change = DiffService.ReadChange(_root, "base", "head");

            Assert.Equal("git did not finish within 1 second(s)", change.Failure);
            Assert.Single(File.ReadAllLines(Path.Combine(_root, "calls.txt")));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        }
        finally
        {
            RealGit();
        }
    }

    // A git that starts a child process, which keeps the pipes open, is stopped with the child: the whole process tree, not git alone.
    [ProcFsFact]
    public void ReadChange_AtTheDeadline_StopsTheProcessesThatGitStarted()
    {
        FakeGit("sleep 60 &\necho $! > child.pid\nwait", TimeSpan.FromSeconds(1));
        var child = 0;
        try
        {
            var change = DiffService.ReadChange(_root, "base", "head");
            child = int.Parse(File.ReadAllText(Path.Combine(_root, "child.pid")).Trim());

            Assert.Equal("git did not finish within 1 second(s)", change.Failure);
            var clock = Stopwatch.StartNew();
            while (IsRunning(child) && clock.Elapsed < TimeSpan.FromSeconds(5))
                Thread.Sleep(50);
            Assert.False(IsRunning(child), $"the child process {child} of the fake git still runs");
        }
        finally
        {
            RealGit();
            if (child > 0 && IsRunning(child))
                Process.GetProcessById(child).Kill();
        }
    }

    // True while the process runs: /proc holds it and it is not a zombie (a process that has ended and waits to be reaped).
    private static bool IsRunning(int pid)
    {
        var stat = $"/proc/{pid}/stat";
        if (!File.Exists(stat))
            return false;
        try
        {
            var text = File.ReadAllText(stat);
            var state = text[(text.LastIndexOf(')') + 2)..].TrimStart();
            return state.Length > 0 && state[0] != 'Z' && state[0] != 'X';
        }
        catch (IOException)
        {
            return false;
        }
    }

    // A value of EIP_GIT_TIMEOUT_SECONDS that is set but cannot be used gives a note that names it and says the default is used; a usable or
    // unset value gives none.
    [Theory]
    [InlineData("0", true)]
    [InlineData("3601", true)]
    [InlineData("1.5", true)]
    [InlineData("two minutes", true)]
    [InlineData("-5", true)]
    [InlineData(" 30 ", false)]
    [InlineData("3600", false)]
    [InlineData("1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void GitTimeoutWarning_NamesAnUnusableValue(string? value, bool warns)
    {
        var note = DiffService.GitTimeoutWarning(value);

        Assert.Equal(warns, note != null);
        if (warns)
            Assert.Equal($"EIP_GIT_TIMEOUT_SECONDS: '{value!.Trim()}' is not a whole number of seconds from 1 to 3600; each git call is limited to 120 seconds.", note);
    }

    // A git that cannot be started (not installed, or not on PATH) is a failure with no exit code.
    [Fact]
    public void ReadChange_AGitThatCannotBeRun_IsAFailureWithoutAnExitCode()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        DiffService.GitExecutableForTests.Value = Path.Combine(_root, "no-such-git");
        try
        {
            var change = DiffService.ReadChange(_root, "base", "head");

            Assert.StartsWith("git could not be run (", change.Failure);
            Assert.Empty(change.Files);
        }
        finally
        {
            RealGit();
        }
    }

    // Real git: a file whose name holds the byte 0xFF and a file whose real name is "\377", quotes and backslash included. Each has its own key in the
    // file list and the diff, its own lines, and the file named "\377" is read whole by its key, while the other is never opened.
    [RawNameFact]
    public void ALossyName_AndAFileNamedWithItsQuotedText_KeepTheirOwnKeys_AndReads()
    {
        Git("init", "-q");
        Write("README.md", "acme-orders-web\n");
        Git("add", "README.md");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        Assert.True(TryWriteRawName("\\377", "lossy line\n"), "sh and printf could not make the file whose name is not valid UTF-8.");
        Assert.True(TryWriteRawName("\\042\\134377\\042", "literal line\n"), "sh and printf could not make the file named with the quoted text.");
        Git("add", "-A");
        Git("commit", "-q", "-m", "head");

        var change = DiffService.ReadChange(_root, baseSha, Git("rev-parse", "HEAD"));
        var added = UnifiedDiffLines.ParseAddedLines(change.Diff);

        Assert.Null(change.Failure);
        Assert.Equal(new[] { "\"\\377\"", "/\"\\377\"" }.Order(StringComparer.Ordinal), change.Files.Order(StringComparer.Ordinal));
        Assert.Equal(change.Files.Order(StringComparer.Ordinal), added.Order.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "literal line" }, added.ByFile["/\"\\377\""].Select(l => l.Text).ToArray());
        Assert.Equal("literal line\n", SafeFileReader.ReadText(_root, "/\"\\377\"").Text);
        Assert.Equal(SafeReadStatus.NameNotUtf8, SafeFileReader.ReadText(_root, "\"\\377\"").Status);
    }
}
