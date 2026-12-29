using System.Diagnostics;
using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The template drift check: <c>Templates</c> in <c>run-summary.json</c> and <c>dashboard-record.json</c>, the findings <c>Templates-Drift</c> and
/// <c>Templates-Missing</c>, and the <c>base-unavailable</c> Analysis limits entry.
/// </summary>
public class TemplatesDriftTests : IDisposable
{
    private const string PrPath = ".github/pull_request_template.md";
    private const string BugPath = ".github/ISSUE_TEMPLATE/bug.yml";
    private const string FeaturePath = ".github/ISSUE_TEMPLATE/feature.yml";
    private const string ChorePath = ".github/ISSUE_TEMPLATE/chore.yml";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eip-drift-{Guid.NewGuid():N}");

    public TemplatesDriftTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>A reader over a fixed set of files at the base commit; a path not in the set is not found.</summary>
    private sealed class FakeReader(Dictionary<string, BaseFileResult> files, bool baseAvailable = true) : IBaseCommitReader
    {
        public List<string> Reads { get; } = new();

        public BaseFileResult Read(string path)
        {
            Reads.Add(path);
            if (!baseAvailable)
                return new BaseFileResult(BaseFileStatus.BaseUnavailable);
            return files.TryGetValue(path, out var result) ? result : new BaseFileResult(BaseFileStatus.NotFound);
        }
    }

    private static TemplatesConfig Config(bool forms = true, TemplateSource source = TemplateSource.Policy) => new()
    {
        Defined = true,
        PullRequest = new PullRequestTemplateConfig { Source = source },
        IssueForms = new IssueFormsConfig { Enabled = forms },
        Areas = [new TemplateArea("web", ["src/web/**"]), new TemplateArea("docs", ["docs/**"])]
    };

    private static Dictionary<string, BaseFileResult> Rendered(TemplatesConfig config) =>
        TemplateRenderer.Render(config).ToDictionary(f => f.Path, f => new BaseFileResult(BaseFileStatus.Read, f.Content), StringComparer.Ordinal);

    // --- Status ---

    [Fact]
    public void NoTemplatesSection_IsNotUsed_AndReadsNothing()
    {
        var reader = new FakeReader(new());

        var summary = TemplateDrift.Check(new TemplatesConfig(), reader);

        Assert.Equal(TemplateDriftStatus.NotUsed, summary.Status);
        Assert.Empty(summary.Files);
        Assert.Empty(reader.Reads);
    }

    [Fact]
    public void EveryPathRefused_IsNotUsed()
    {
        var config = new TemplatesConfig
        {
            Defined = true,
            PullRequest = new PullRequestTemplateConfig { Path = null },
            IssueForms = new IssueFormsConfig { Enabled = true, Directory = null }
        };

        Assert.Equal(TemplateDriftStatus.NotUsed, TemplateDrift.Check(config, new FakeReader(new())).Status);
    }

    [Fact]
    public void NoDrift_FilesEqualToTheirRendering_AreInSync()
    {
        var config = Config();

        var summary = TemplateDrift.Check(config, new FakeReader(Rendered(config)));

        Assert.Equal(TemplateDriftStatus.InSync, summary.Status);
        Assert.Equal(new[] { PrPath, BugPath, FeaturePath, ChorePath }, summary.Files.Select(f => f.Path));
        Assert.Equal(new[] { TemplateFileKinds.PullRequestTemplate, TemplateFileKinds.IssueForm, TemplateFileKinds.IssueForm, TemplateFileKinds.IssueForm }, summary.Files.Select(f => f.Kind));
        Assert.All(summary.Files, f => Assert.Equal((TemplateDrift.PolicySource, TemplateDriftStatus.InSync, (string?)null), (f.Source, f.Status, f.Reason)));
    }

    [Fact]
    public void NoDrift_LineEndingsTrailingWhiteSpaceAndAByteOrderMark_AreIgnored()
    {
        var config = Config(forms: false);
        var rendered = TemplateRenderer.Render(config).Single().Content;
        var windows = "﻿" + rendered.Replace("\n", "  \r\n", StringComparison.Ordinal) + "\r\n\r\n";

        var summary = TemplateDrift.Check(config, new FakeReader(new() { [PrPath] = new BaseFileResult(BaseFileStatus.Read, windows) }));

        Assert.Equal(TemplateDriftStatus.InSync, summary.Status);
    }

    [Fact]
    public void Drift_AnEditedFile_IsDrifted_AndTheOthersStayInSync()
    {
        var config = Config();
        var files = Rendered(config);
        files[FeaturePath] = new BaseFileResult(BaseFileStatus.Read, files[FeaturePath].Content + "\n# a local change\n");

        var summary = TemplateDrift.Check(config, new FakeReader(files));

        Assert.Equal(TemplateDriftStatus.Drifted, summary.Status);
        Assert.Equal(TemplateDriftStatus.Drifted, summary.Files.Single(f => f.Path == FeaturePath).Status);
        Assert.All(summary.Files.Where(f => f.Path != FeaturePath), f => Assert.Equal(TemplateDriftStatus.InSync, f.Status));
    }

    [Fact]
    public void Drift_AChangedPolicy_DriftsEveryFileItRenders()
    {
        var files = Rendered(Config(forms: false));
        var changed = Config(forms: false) with
        {
            PullRequest = new PullRequestTemplateConfig { Sections = [new TemplateSection { Heading = "Why" }] }
        };

        Assert.Equal(TemplateDriftStatus.Drifted, TemplateDrift.Check(changed, new FakeReader(files)).Status);
    }

    [Fact]
    public void Drift_AFileOverTheReadLimit_IsDrifted_WithTooLarge()
    {
        var config = Config(forms: false);

        var file = TemplateDrift.Check(config, new FakeReader(new() { [PrPath] = new BaseFileResult(BaseFileStatus.TooLarge) })).Files.Single();

        Assert.Equal((TemplateDriftStatus.Drifted, TemplateDriftReasons.TooLarge), (file.Status, file.Reason));
    }

    [Fact]
    public void MissingFiles_AreMissing_AndMissingOutranksDrifted()
    {
        var config = Config();
        var files = Rendered(config);
        files.Remove(BugPath);
        files[PrPath] = new BaseFileResult(BaseFileStatus.Read, "## Something else\n");

        var summary = TemplateDrift.Check(config, new FakeReader(files));

        Assert.Equal(TemplateDriftStatus.Missing, summary.Status);
        Assert.Equal(TemplateDriftStatus.Missing, summary.Files.Single(f => f.Path == BugPath).Status);
        Assert.Equal(TemplateDriftStatus.Drifted, summary.Files.Single(f => f.Path == PrPath).Status);
    }

    [Fact]
    public void FormsLeftOut_AreNotManaged()
    {
        var config = Config() with { IssueForms = new IssueFormsConfig { Enabled = true, Forms = ["chore"] } };

        var summary = TemplateDrift.Check(config, new FakeReader(Rendered(config)));

        Assert.Equal(new[] { PrPath, ChorePath }, summary.Files.Select(f => f.Path));
    }

    // --- source: repo-file ---

    [Fact]
    public void RepoFile_WithARequiredSection_IsInSync_WhateverItsText()
    {
        var config = Config(forms: false, source: TemplateSource.RepoFile);

        var file = TemplateDrift.Check(config, new FakeReader(new() { [PrPath] = new BaseFileResult(BaseFileStatus.Read, "# Our template\n\n## What changed\n\nWrite it here.\n") })).Files.Single();

        Assert.Equal(new TemplateFileDrift(PrPath, TemplateFileKinds.PullRequestTemplate, TemplateDrift.RepoFileSource, TemplateDriftStatus.InSync), file);
    }

    [Fact]
    public void RepoFile_WithOnlyOptionalSections_IsDrifted_WithNoRequiredSection()
    {
        var config = Config(forms: false, source: TemplateSource.RepoFile);

        var file = TemplateDrift.Check(config, new FakeReader(new() { [PrPath] = new BaseFileResult(BaseFileStatus.Read, "## Notes\n<!-- eip: optional -->\n") })).Files.Single();

        Assert.Equal((TemplateDriftStatus.Drifted, TemplateDriftReasons.NoRequiredSection), (file.Status, file.Reason));
    }

    [Fact]
    public void RepoFile_Missing_IsMissing_AndTooLarge_IsUnknown()
    {
        var config = Config(forms: false, source: TemplateSource.RepoFile);

        Assert.Equal(TemplateDriftStatus.Missing, TemplateDrift.Check(config, new FakeReader(new())).Status);
        var large = TemplateDrift.Check(config, new FakeReader(new() { [PrPath] = new BaseFileResult(BaseFileStatus.TooLarge) }));
        Assert.Equal((TemplateDriftStatus.Unknown, TemplateDriftReasons.TooLarge), (large.Files.Single().Status, large.Files.Single().Reason));
    }

    [Fact]
    public void RepoFile_WithIssueForms_ChecksTheFormsAgainstTheirRendering()
    {
        var config = Config(source: TemplateSource.RepoFile);
        var files = Rendered(config);
        files[PrPath] = new BaseFileResult(BaseFileStatus.Read, "## Summary\n");

        var summary = TemplateDrift.Check(config, new FakeReader(files));

        Assert.Equal(TemplateDriftStatus.InSync, summary.Status);
        Assert.Equal(new[] { TemplateDrift.RepoFileSource, TemplateDrift.PolicySource, TemplateDrift.PolicySource, TemplateDrift.PolicySource }, summary.Files.Select(f => f.Source));
    }

    // --- Base commit unavailable ---

    [Fact]
    public void BaseUnavailable_IsUnknown_WithOneLimitEntry()
    {
        var limits = new AnalysisLimits();

        var summary = TemplateDrift.Check(Config(), new FakeReader(new(), baseAvailable: false));
        TemplateDrift.RecordLimits(summary, limits);

        Assert.Equal(TemplateDriftStatus.Unknown, summary.Status);
        Assert.All(summary.Files, f => Assert.Equal((TemplateDriftStatus.Unknown, TemplateDriftReasons.BaseUnavailable), (f.Status, f.Reason)));
        var entry = Assert.Single(limits.Snapshot());
        Assert.Equal((TemplateDrift.LimitArea, AnalysisLimitKinds.Skip, (int?)4), (entry.Area, entry.Kind, entry.Count));
        Assert.Contains("(base-unavailable)", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("fetch-depth: 0", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void NoReader_IsUnknown_BaseUnavailable()
    {
        var summary = TemplateDrift.Check(Config(forms: false, source: TemplateSource.RepoFile), null);

        Assert.Equal((TemplateDriftStatus.Unknown, TemplateDriftReasons.BaseUnavailable), (summary.Files.Single().Status, summary.Files.Single().Reason));
    }

    [Fact]
    public void NoLimitEntry_WhenTheBaseWasRead_OrTheSectionIsNotUsed()
    {
        var limits = new AnalysisLimits();
        var config = Config();
        TemplateDrift.RecordLimits(TemplateDrift.Check(config, new FakeReader(new())), limits);
        TemplateDrift.RecordLimits(TemplateDrift.Check(new TemplatesConfig(), null), limits);

        Assert.True(limits.IsEmpty);
    }

    [Fact]
    public void BaseUnavailable_InARealCheckout_WhenTheBaseCommitIsNotFetched()
    {
        Git("init", "-q");
        File.WriteAllText(Path.Combine(_root, "README.md"), "acme-orders-web\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "init");
        var missing = new string('a', 40);
        var limits = new AnalysisLimits();

        var summary = TemplateDrift.Check(Config(forms: false), new GitBaseCommitReader(_root, missing));
        TemplateDrift.RecordLimits(summary, limits);

        Assert.Equal(TemplateDriftStatus.Unknown, summary.Status);
        Assert.Single(limits.Snapshot());
    }

    [Fact]
    public void Drift_InARealCheckout_ReadsTheBaseCommit_NotTheWorkingTree()
    {
        var config = Config(forms: false);
        var rendered = TemplateRenderer.Render(config).Single();
        Git("init", "-q");
        Directory.CreateDirectory(Path.Combine(_root, ".github"));
        File.WriteAllText(Path.Combine(_root, PrPath), rendered.Content);
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
        var baseSha = Git("rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(_root, PrPath), "## Changed by the pull request\n");
        Git("commit", "-q", "-am", "head");
        var headSha = Git("rev-parse", "HEAD");

        Assert.Equal(TemplateDriftStatus.InSync, TemplateDrift.Check(config, new GitBaseCommitReader(_root, baseSha)).Status);
        Assert.Equal(TemplateDriftStatus.Drifted, TemplateDrift.Check(config, new GitBaseCommitReader(_root, headSha)).Status);
    }

    // --- Findings ---

    [Fact]
    public void TemplatesDrift_IsAddedAtEachEditedFileEipWrites_OnAPullRequestRun()
    {
        var config = Config();
        var summary = TemplateDrift.Check(config, new FakeReader(Rendered(config)));

        var findings = TemplateDrift.Findings(summary, [PrPath, BugPath, "src/web/app.ts"], pullRequestRun: true, defaultBranchRun: false);

        Assert.Equal(new[] { PrPath, BugPath }, findings.Select(f => f.File));
        Assert.All(findings, f =>
        {
            Assert.Equal((TemplateDrift.DriftId, TemplateDrift.Rule, Severity.Info), (f.Id, f.Rule, f.Severity));
            Assert.True(f.Advisory);
            Assert.False(string.IsNullOrEmpty(f.Suggestion));
        });
        Assert.Equal("This file is written by EIP from the templates policy section; change the policy instead, or set templates.pullRequest.source: repo-file.", findings[0].Message);
        Assert.Equal("This file is written by EIP from the templates policy section; change the policy instead, or leave this form out of templates.issueForms.forms.", findings[1].Message);
    }

    [Fact]
    public void TemplatesDrift_IsNotAdded_OnAMergeQueueRun_OrForTheRepositorysOwnFile()
    {
        var config = Config();
        var summary = TemplateDrift.Check(config, new FakeReader(Rendered(config)));
        var repoFile = TemplateDrift.Check(Config(forms: false, source: TemplateSource.RepoFile), new FakeReader(new() { [PrPath] = new BaseFileResult(BaseFileStatus.Read, "## Summary\n") }));

        Assert.Empty(TemplateDrift.Findings(summary, [PrPath], pullRequestRun: false, defaultBranchRun: false));
        Assert.Empty(TemplateDrift.Findings(repoFile, [PrPath], pullRequestRun: true, defaultBranchRun: false));
    }

    [Fact]
    public void TemplatesDrift_IsNotAdded_WhenTheFileIsMissingOrDriftedAtTheBase_SoASyncPullRequestPasses()
    {
        var config = Config();
        var files = Rendered(config);
        files.Remove(BugPath);
        files[PrPath] = new BaseFileResult(BaseFileStatus.Read, "## Something else\n");
        var summary = TemplateDrift.Check(config, new FakeReader(files));
        Assert.Equal(TemplateDriftStatus.Missing, summary.Files.Single(f => f.Path == BugPath).Status);
        Assert.Equal(TemplateDriftStatus.Drifted, summary.Files.Single(f => f.Path == PrPath).Status);

        Assert.Empty(TemplateDrift.Findings(summary, [PrPath, BugPath], pullRequestRun: true, defaultBranchRun: false));
    }

    [Fact]
    public void TemplatesDrift_IsNotAdded_WhenAnAlreadyDriftedFileIsChangedFurther_TheRecordsStillSayDrifted()
    {
        // Documented limit: the run does not compare the pull request's content with the rendering.
        var config = Config();
        var files = Rendered(config);
        files[PrPath] = new BaseFileResult(BaseFileStatus.Read, "## Something else\n");
        var summary = TemplateDrift.Check(config, new FakeReader(files));

        Assert.Empty(TemplateDrift.Findings(summary, [PrPath], pullRequestRun: true, defaultBranchRun: false));
        Assert.Equal(TemplateDriftStatus.Drifted, summary.Status);
    }

    [Fact]
    public void TemplatesDrift_IsAdded_WhenThePullRequestChangesTheFileInAnotherLetterCase()
    {
        var config = Config();
        var summary = TemplateDrift.Check(config, new FakeReader(Rendered(config)));

        var finding = Assert.Single(TemplateDrift.Findings(summary, [".github/PULL_REQUEST_TEMPLATE.md"], pullRequestRun: true, defaultBranchRun: false));
        Assert.Equal((TemplateDrift.DriftId, PrPath), (finding.Id, finding.File));
    }

    [Fact]
    public void PolicyPathInAnotherLetterCase_IsStillThePullRequestTemplate_AtGitHubsSpelling()
    {
        var config = new TemplatesConfig
        {
            Defined = true,
            PullRequest = new PullRequestTemplateConfig { Source = TemplateSource.Policy, Path = ".github/PULL_REQUEST_TEMPLATE.md" },
            IssueForms = new IssueFormsConfig { Enabled = false },
            Areas = [new TemplateArea("web", ["src/web/**"])]
        };

        var summary = TemplateDrift.Check(config, new FakeReader(Rendered(config)));

        var file = Assert.Single(summary.Files);
        Assert.Equal((PrPath, TemplateFileKinds.PullRequestTemplate, TemplateDriftStatus.InSync), (file.Path, file.Kind, file.Status));
        var finding = Assert.Single(TemplateDrift.Findings(summary, [PrPath], pullRequestRun: true, defaultBranchRun: false));
        Assert.Equal(TemplateDrift.DriftMessage(TemplateFileKinds.PullRequestTemplate), finding.Message);
    }

    [Fact]
    public void TemplatesMissing_IsAddedOnlyOnTheDefaultBranch_AtTheMissingPath()
    {
        var config = Config();
        var files = Rendered(config);
        files.Remove(BugPath);
        var summary = TemplateDrift.Check(config, new FakeReader(files));

        Assert.Empty(TemplateDrift.Findings(summary, [], pullRequestRun: true, defaultBranchRun: false));
        var finding = Assert.Single(TemplateDrift.Findings(summary, [], pullRequestRun: false, defaultBranchRun: true));
        Assert.Equal((TemplateDrift.MissingId, BugPath, Severity.Info, true), (finding.Id, finding.File, finding.Severity, finding.Advisory));
        Assert.Equal("The file .github/ISSUE_TEMPLATE/bug.yml, which the templates policy section manages, is missing. Tick \"Write the PR template and issue forms\" in the controls issue to add it, or, without a controls issue, run ReviewHost --render-templates and add the file through a pull request.", finding.Message);
    }

    [Fact]
    public void TemplatesMissing_IsNotAdded_ForTheRepositorysOwnFile()
    {
        var summary = TemplateDrift.Check(Config(forms: false, source: TemplateSource.RepoFile), new FakeReader(new()));

        Assert.Equal(TemplateDriftStatus.Missing, summary.Status);
        Assert.Empty(TemplateDrift.Findings(summary, [], pullRequestRun: false, defaultBranchRun: true));
    }

    [Fact]
    public void TemplatesFindings_NeverBlock_EvenAtAnInfoThreshold()
    {
        var config = Config();
        var files = Rendered(config);
        files.Remove(BugPath);
        var findings = TemplateDrift.Findings(TemplateDrift.Check(config, new FakeReader(files)), [PrPath], pullRequestRun: true, defaultBranchRun: true);

        Assert.Equal(2, findings.Count);
        Assert.True(GateLogic.Passes(findings, new GateConfig { FailThreshold = Severity.Info, AdvisoryOnly = false }));
    }

    [Theory]
    [InlineData("push", "refs/heads/main", "main", true)]
    [InlineData("workflow_dispatch", "refs/heads/main", "main", true)]
    [InlineData("schedule", "refs/heads/main", " main ", true)]
    [InlineData("push", "refs/heads/feature/x", "main", false)]
    [InlineData("pull_request", "refs/heads/main", "main", false)]
    [InlineData("pull_request_target", "refs/heads/main", "main", false)]
    [InlineData("merge_group", "refs/heads/main", "main", false)]
    [InlineData("push", "refs/heads/main", "", false)]
    [InlineData("push", "refs/heads/main", null, false)]
    [InlineData("push", "refs/tags/main", "main", false)]
    public void DefaultBranchRun_NeedsTheDefaultBranchRef_AndNoPullRequestEvent(string? eventName, string? gitRef, string? defaultBranch, bool expected)
    {
        Assert.Equal(expected, TemplateDrift.IsDefaultBranchRun(eventName, gitRef, defaultBranch));
    }

    // --- Records ---

    [Fact]
    public void RunSummary_WritesTemplates_OnEveryRun_AndTheRecordCopiesIt()
    {
        var config = Config(forms: false);
        var summary = TemplateDrift.Check(config, new FakeReader(new()));
        var run = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true, templates: summary);
        var bare = RunSummaryWriter.Build(Array.Empty<Finding>(), null, gatePassed: true);
        var record = DashboardRecordWriter.Build(run, Array.Empty<Finding>(), advisory: false, includeDetails: false);

        Assert.Equal("1.17", run.SchemaVersion);
        Assert.Equal(TemplateDriftStatus.NotUsed, bare.Templates!.Status);
        Assert.Equal("1.2", record.SchemaVersion);
        Assert.Equal(TemplateDriftStatus.Missing, record.Templates!.Status);
        var file = Assert.Single(record.Templates.Files);
        Assert.Equal((PrPath, TemplateFileKinds.PullRequestTemplate, TemplateDrift.PolicySource, TemplateDriftStatus.Missing, (string?)null), (file.Path, file.Kind, file.Source, file.Status, file.Reason));

        RunSummaryWriter.Write(_root, run);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "run-summary.json")));
        var templates = doc.RootElement.GetProperty("Templates");
        Assert.Equal(new[] { "Status", "Files" }, templates.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(new[] { "Path", "Kind", "Source", "Status", "Reason" }, templates.GetProperty("Files")[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(JsonValueKind.Null, templates.GetProperty("Files")[0].GetProperty("Reason").ValueKind);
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
}
