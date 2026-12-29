using System.Diagnostics;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// <c>source: repo-file</c>: the repository's own pull request template, read at the base commit with <c>git cat-file blob</c> in a real git repository, and the parser
/// that turns it into sections.
/// </summary>
public class TemplatesBaseCommitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-basecommit-{Guid.NewGuid():N}");

    public TemplatesBaseCommitTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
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

    private const string BaseTemplate = """
        # Pull request

        ## Summary

        <!-- What does the change do? -->

        ## Testing

        Describe how you tested the change.

        ## Notes
        <!-- eip: optional -->

        - [ ] Release note written
        """;

    /// <summary>A repository whose base commit holds <see cref="BaseTemplate"/> and whose head commit (the checkout) changes it.</summary>
    private string CommitBaseAndHead()
    {
        Git("init", "-q");
        Write(".github/pull_request_template.md", BaseTemplate);
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        Write(".github/pull_request_template.md", "## Anything\n\nThe pull request rewrites its own template.\n");
        Git("commit", "-q", "-am", "head");
        return baseSha;
    }

    private static TemplatesConfig RepoFile(string path = TemplatesLimits.DefaultPullRequestPath) =>
        new() { Defined = true, PullRequest = new PullRequestTemplateConfig { Source = TemplateSource.RepoFile, Path = path } };

    [Fact]
    public void RepoFile_IsReadAtTheBaseCommit_NotFromThePullRequest()
    {
        var baseSha = CommitBaseAndHead();

        var template = EffectiveTemplate.Resolve(RepoFile(), new GitBaseCommitReader(_root, baseSha));

        Assert.Equal(EffectiveTemplateStatus.Ready, template.Status);
        Assert.Equal(TemplateSource.RepoFile, template.Source);
        Assert.Equal(new[] { "Summary", "Testing", "Notes" }, template.Sections.Select(s => s.Heading));
        Assert.Equal(new[] { true, true, false }, template.Sections.Select(s => s.Required));
        Assert.Null(template.Sections[0].Placeholder);
        Assert.Equal("Describe how you tested the change.", template.Sections[1].Placeholder);
        Assert.Equal(new[] { "Release note written" }, template.Sections[2].Checkboxes);
        Assert.Null(TemplateNotes.ForRepoFile(template));
    }

    [Fact]
    public void RepoFile_InUpperCase_IsReadAtThePolicySpelling()
    {
        // git matches tree paths with letter case, so a template committed as .github/PULL_REQUEST_TEMPLATE.md must be read at that spelling.
        Git("init", "-q");
        Write(".github/PULL_REQUEST_TEMPLATE.md", BaseTemplate);
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        Assert.Null(TemplatePaths.CheckPullRequestPath(".github/PULL_REQUEST_TEMPLATE.md", out var path));

        var template = EffectiveTemplate.Resolve(RepoFile(path), new GitBaseCommitReader(_root, baseSha));

        Assert.Equal(EffectiveTemplateStatus.Ready, template.Status);
        Assert.Equal(".github/PULL_REQUEST_TEMPLATE.md", template.Path);
        Assert.Equal(new[] { "Summary", "Testing", "Notes" }, template.Sections.Select(s => s.Heading));
        Assert.Null(TemplateNotes.ForRepoFile(template));
    }

    [Fact]
    public void Reader_ReturnsTheBaseCopy()
    {
        var baseSha = CommitBaseAndHead();

        var result = new GitBaseCommitReader(_root, baseSha).Read(".github/pull_request_template.md");

        Assert.Equal(BaseFileStatus.Read, result.Status);
        Assert.Equal(BaseTemplate, result.Content);
    }

    [Fact]
    public void MissingFile_AtTheBaseCommit_IsANote()
    {
        var baseSha = CommitBaseAndHead();

        var template = EffectiveTemplate.Resolve(RepoFile("docs/pull_request_template.md"), new GitBaseCommitReader(_root, baseSha));

        Assert.Equal(EffectiveTemplateStatus.FileMissing, template.Status);
        Assert.Empty(template.Sections);
        Assert.StartsWith("templates.pullRequest.source is repo-file, but the base commit has no file at docs/pull_request_template.md", TemplateNotes.ForRepoFile(template), StringComparison.Ordinal);
    }

    [Fact]
    public void Directory_AtThePath_CountsAsNoFile()
    {
        var baseSha = CommitBaseAndHead();

        Assert.Equal(BaseFileStatus.NotFound, new GitBaseCommitReader(_root, baseSha).Read(".github").Status);
    }

    [Fact]
    public void LargeFile_IsNotRead()
    {
        Git("init", "-q");
        Write(".github/pull_request_template.md", "## Summary\n" + new string('x', TemplatesLimits.MaxBaseFileBytes + 1));
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");

        var template = EffectiveTemplate.Resolve(RepoFile(), new GitBaseCommitReader(_root, Git("rev-parse", "HEAD")));

        Assert.Equal(EffectiveTemplateStatus.FileTooLarge, template.Status);
        Assert.NotNull(TemplateNotes.ForRepoFile(template));
    }

    [Fact]
    public void FileAtExactlyTheCap_IsRead_AndOneByteMoreIsTooLarge()
    {
        Git("init", "-q");
        Write("a.txt", new string('a', 64));
        Write("b.txt", new string('b', 65));
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var reader = new GitBaseCommitReader(_root, Git("rev-parse", "HEAD"), maxFileBytes: 64);

        Assert.Equal(new string('a', 64), reader.Read("a.txt").Content);
        Assert.Equal(BaseFileStatus.TooLarge, reader.Read("b.txt").Status);
    }

    [Fact]
    public void OneReader_ReadsManyFiles_AndTellsAMissingFileFromAMissingCommit()
    {
        Git("init", "-q");
        for (var i = 0; i < 5; i++)
            Write($"docs/f{i}.md", $"file {i}\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var reader = new GitBaseCommitReader(_root, Git("rev-parse", "HEAD"));

        for (var i = 0; i < 5; i++)
            Assert.Equal($"file {i}\n", reader.Read($"docs/f{i}.md").Content);
        Assert.Equal(BaseFileStatus.NotFound, reader.Read("docs/missing.md").Status);
        Assert.Equal(BaseFileStatus.NotFound, reader.Read("docs").Status);
        Assert.Equal(BaseFileStatus.BaseUnavailable, new GitBaseCommitReader(_root, new string('0', 40)).Read("docs/f0.md").Status);
    }

    [Fact]
    public void BoundedProcess_StopsAProgramThatRunsPastItsTimeLimit()
    {
        if (OperatingSystem.IsWindows())
            return;
        var marker = Path.Combine(_root, "child-ran-on");
        var clock = Stopwatch.StartNew();

        // The child in the background would write the marker after one second, so a marker means the child was not stopped with its parent.
        var result = BoundedProcess.Run("sh", _root, ["-c", $"(sleep 1; touch '{marker}') & sleep 30"], 1024, TimeSpan.FromMilliseconds(300));

        Assert.Null(result);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        Thread.Sleep(TimeSpan.FromSeconds(1.5));
        Assert.False(File.Exists(marker), "the child process was not stopped");
    }

    // A program that stands in for git: it answers the commit check as the real git would, and sleeps for anything else (or for everything).
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private string FakeGit(bool commitCheckAnswers)
    {
        var script = Path.Combine(_root, "fake-git");
        var body = commitCheckAnswers ? "case \"$3\" in -e) exit 0;; esac\nsleep 30\n" : "sleep 30\n";
        File.WriteAllText(script, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [Theory]
    [InlineData(false)] // the commit check hangs
    [InlineData(true)]  // the commit check answers, the file read hangs
    public void Reader_GitPastItsTimeLimit_IsBaseUnavailable(bool commitCheckAnswers)
    {
        if (OperatingSystem.IsWindows())
            return;
        var reader = new GitBaseCommitReader(_root, new string('a', 40), 1024, FakeGit(commitCheckAnswers), TimeSpan.FromMilliseconds(300));
        var clock = Stopwatch.StartNew();

        Assert.Equal(BaseFileStatus.BaseUnavailable, reader.Read("docs/a.md").Status);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public void BoundedProcess_ReadsALongErrorStream_WithoutBlocking()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = BoundedProcess.Run("sh", _root, ["-c", "head -c 300000 /dev/zero >&2; printf done"], 1024, TimeSpan.FromSeconds(20));

        Assert.NotNull(result);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("done", result.Text);
    }

    [Fact]
    public void BoundedProcess_StopsOutputPastItsCap()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = BoundedProcess.Run("sh", _root, ["-c", "head -c 300000 /dev/zero; sleep 30"], 1024, TimeSpan.FromSeconds(20));

        Assert.NotNull(result);
        Assert.True(result.OverLimit);
        Assert.Equal("", result.Text);
    }

    [Fact]
    public void BoundedProcess_GivesNull_WhenTheProgramCannotStart()
    {
        Assert.Null(BoundedProcess.Run("eip-no-such-program", _root, [], 1024, TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("0000000000000000000000000000000000000000")] // a commit that the checkout does not hold
    [InlineData("HEAD")]                                     // not a hexadecimal commit name
    [InlineData("--output=/tmp/x")]                          // never passed to git
    [InlineData("")]
    public void BaseCommit_ThatIsNotAvailable_IsBaseUnavailable_WithoutANote(string baseSha)
    {
        CommitBaseAndHead();

        var template = EffectiveTemplate.Resolve(RepoFile(), new GitBaseCommitReader(_root, baseSha));

        Assert.Equal(EffectiveTemplateStatus.BaseUnavailable, template.Status);
        Assert.Equal("base-unavailable", GitBaseCommitReader.BaseUnavailableReason);
        Assert.Null(TemplateNotes.ForRepoFile(template));
    }

    [Fact]
    public void ShortOrUpperCaseBaseCommit_IsNotAccepted_EvenWhenGitWouldFindIt()
    {
        var baseSha = CommitBaseAndHead();

        Assert.Equal(BaseFileStatus.BaseUnavailable, new GitBaseCommitReader(_root, baseSha[..7]).Read(TemplatesLimits.DefaultPullRequestPath).Status);
        Assert.Equal(BaseFileStatus.BaseUnavailable, new GitBaseCommitReader(_root, baseSha[..12]).Read(TemplatesLimits.DefaultPullRequestPath).Status);
        Assert.Equal(BaseFileStatus.BaseUnavailable, new GitBaseCommitReader(_root, baseSha.ToUpperInvariant()).Read(TemplatesLimits.DefaultPullRequestPath).Status);
        Assert.Equal(BaseFileStatus.Read, new GitBaseCommitReader(_root, baseSha).Read(TemplatesLimits.DefaultPullRequestPath).Status);
    }

    [Fact]
    public void NoReader_IsBaseUnavailable()
    {
        Assert.Equal(EffectiveTemplateStatus.BaseUnavailable, EffectiveTemplate.Resolve(RepoFile(), null).Status);
    }

    [Theory]
    [InlineData("-p")]
    [InlineData("../outside.md")]
    [InlineData("/etc/passwd")]
    [InlineData(".git/config")]
    public void UnsafePath_IsRefused_BeforeGitRuns(string path)
    {
        // The repository root does not exist, so any git call would fail differently; a refusal comes first.
        var result = new GitBaseCommitReader(Path.Combine(_root, "no-such-checkout"), "abcdef1").Read(path);

        Assert.Equal(BaseFileStatus.Refused, result.Status);
        Assert.NotNull(result.RefusalReason);
    }

    [Fact]
    public void PolicySource_UsesThePolicySections_AndReadsNothing()
    {
        var config = new TemplatesConfig { Defined = true };

        var template = EffectiveTemplate.Resolve(config, null);

        Assert.Equal(EffectiveTemplateStatus.Ready, template.Status);
        Assert.Equal(TemplatesDefaults.Sections, template.Sections);
    }

    // --- The parser ---

    [Fact]
    public void Parser_IgnoresHeadingsInCodeFences_AndDeeperHeadingsBelongToTheSection()
    {
        var sections = RepoFileTemplateParser.Parse("""
            ## Summary
            ```md
            ## Not a section
            ```
            ### Detail
            Text.

            ##Not a heading either
            """);

        var section = Assert.Single(sections);
        Assert.Equal("Summary", section.Heading);
        Assert.Contains("### Detail", section.Placeholder);
        Assert.Contains("## Not a section", section.Placeholder);
    }

    [Fact]
    public void Parser_SkipsRepeatedAndOverLongHeadings_AndKeepsAtMostTheLimit()
    {
        var text = "## Summary\n\n## summary\n\n## " + new string('x', TemplatesLimits.MaxHeadingLength + 1) + "\n"
            + string.Concat(Enumerable.Range(1, TemplatesLimits.MaxSections + 5).Select(i => $"## Part {i}\n"));

        var sections = RepoFileTemplateParser.Parse(text);

        Assert.Equal(TemplatesLimits.MaxSections, sections.Count);
        Assert.Equal("Summary", sections[0].Heading);
        Assert.Equal("Part 1", sections[1].Heading);
    }

    [Fact]
    public void Parser_ReadsCrLfFiles_AndTrailingHashes()
    {
        var sections = RepoFileTemplateParser.Parse("## Summary ##\r\n<!--  EIP: Optional  -->\r\nSay what changed.\r\n");

        var section = Assert.Single(sections);
        Assert.Equal("Summary", section.Heading);
        Assert.False(section.Required);
        Assert.Equal("Say what changed.", section.Placeholder);
    }
}
