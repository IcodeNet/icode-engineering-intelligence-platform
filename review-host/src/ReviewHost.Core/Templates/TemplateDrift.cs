using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>The values of <c>Templates.Status</c> and <c>Templates.Files[].Status</c> in <c>run-summary.json</c>.</summary>
public static class TemplateDriftStatus
{
    /// <summary>Every managed file at the base commit matches the policy (a file EIP writes equals its rendering; the repository's own template exists and has a required section).</summary>
    public const string InSync = "InSync";
    /// <summary>A managed file differs from what the policy renders, or the repository's own template has no required section.</summary>
    public const string Drifted = "Drifted";
    /// <summary>A managed file is not at the base commit.</summary>
    public const string Missing = "Missing";
    /// <summary>The effective policy has no <c>templates</c> section, or it manages no file, so nothing is compared. Top level only.</summary>
    public const string NotUsed = "NotUsed";
    /// <summary>A managed file could not be read, so the run cannot say whether it matches; <c>Reason</c> says why.</summary>
    public const string Unknown = "Unknown";
}

/// <summary>The reason codes of <c>Templates.Files[].Reason</c>: why a file is not <see cref="TemplateDriftStatus.InSync"/> when the status alone does not say it.</summary>
public static class TemplateDriftReasons
{
    /// <summary>The base commit is not in the checkout (or no base commit was given), so the file was not read. The run also adds an Analysis limits entry.</summary>
    public const string BaseUnavailable = GitBaseCommitReader.BaseUnavailableReason;
    /// <summary>The file at the base commit is larger than <see cref="TemplatesLimits.MaxBaseFileBytes"/>, so it was not read.</summary>
    public const string TooLarge = "too-large";
    /// <summary>The repository's own template (<c>source: repo-file</c>) has no required section, so there is nothing to judge a description by.</summary>
    public const string NoRequiredSection = "no-required-section";
}

/// <summary>The values of <c>Templates.Files[].Kind</c>.</summary>
public static class TemplateFileKinds
{
    /// <summary>The pull request template, <c>templates.pullRequest.path</c>.</summary>
    public const string PullRequestTemplate = "pull-request-template";
    /// <summary>One issue form under <c>templates.issueForms.directory</c>.</summary>
    public const string IssueForm = "issue-form";
}

/// <summary>
/// <c>Templates</c> of <c>run-summary.json</c> (schema 1.11): whether the files that the <c>templates</c> policy section manages match the effective policy at the
/// base commit. It is worked out on every run; <see cref="TemplateDriftStatus.NotUsed"/> with no files when the policy has no <c>templates</c> section.
/// </summary>
public sealed record TemplatesDriftSummary
{
    /// <summary>The summary for a policy without a <c>templates</c> section.</summary>
    public static TemplatesDriftSummary NotUsed { get; } = new() { Status = TemplateDriftStatus.NotUsed };

    /// <summary>
    /// <see cref="TemplateDriftStatus.Unknown"/> when any file is unknown, otherwise <see cref="TemplateDriftStatus.Missing"/> when any file is missing, otherwise
    /// <see cref="TemplateDriftStatus.Drifted"/> when any file drifted, otherwise <see cref="TemplateDriftStatus.InSync"/>; <see cref="TemplateDriftStatus.NotUsed"/>
    /// when no file is managed.
    /// </summary>
    public required string Status { get; init; }

    /// <summary>Each managed file, in the order <see cref="TemplateRenderer.Render"/> writes them: the pull request template, then the issue forms.</summary>
    public IReadOnlyList<TemplateFileDrift> Files { get; init; } = [];
}

/// <summary>One managed file of <see cref="TemplatesDriftSummary"/>.</summary>
/// <param name="Path">The path relative to the repository root, as the policy gives it after its checks.</param>
/// <param name="Kind">One of <see cref="TemplateFileKinds"/>.</param>
/// <param name="Source"><c>policy</c> when EIP writes the file from the policy, <c>repo-file</c> when the repository's own file is the definition.</param>
/// <param name="Status">One of <see cref="TemplateDriftStatus"/>, never <see cref="TemplateDriftStatus.NotUsed"/>.</param>
/// <param name="Reason">One of <see cref="TemplateDriftReasons"/>, or null when the status says it all.</param>
public sealed record TemplateFileDrift(string Path, string Kind, string Source, string Status, string? Reason = null);

/// <summary>
/// The template drift check (design item 3, "Drift check"). It compares each file that the <c>templates</c> policy section manages, as it is at the base commit,
/// with the effective policy, reports the result in <c>run-summary.json</c> and <c>dashboard-record.json</c>, and adds two Info findings that never block a merge:
/// <c>Templates-Drift</c> on a pull request that edits a file EIP writes, and <c>Templates-Missing</c> on a run of the default branch for a file EIP writes that is missing.
/// </summary>
public static class TemplateDrift
{
    /// <summary>The rule of both findings.</summary>
    public const string Rule = "Templates";
    /// <summary>The id of the finding on a pull request that edits a file EIP writes.</summary>
    public const string DriftId = "Templates-Drift";
    /// <summary>The id of the finding for a file EIP writes that is missing, on a run of the default branch.</summary>
    public const string MissingId = "Templates-Missing";
    /// <summary>The area of the Analysis limits entry.</summary>
    public const string LimitArea = "Templates";
    /// <summary>The value of <see cref="TemplateFileDrift.Source"/> for a file EIP writes.</summary>
    public const string PolicySource = "policy";
    /// <summary>The value of <see cref="TemplateFileDrift.Source"/> for the repository's own template.</summary>
    public const string RepoFileSource = "repo-file";
    /// <summary>The variable that names the default branch; the reusable workflow sets it from <c>github.event.repository.default_branch</c>.</summary>
    public const string DefaultBranchVariable = "EIP_DEFAULT_BRANCH";

    /// <summary>
    /// Compares the managed files with the policy. <paramref name="reader"/> reads a file at the base commit (null means no base commit is available).
    /// A file EIP writes (<c>source: policy</c>, and every issue form) is compared with its rendering after <see cref="Normalise"/>; the repository's own template
    /// (<c>source: repo-file</c>) only has to exist and have at least one required section.
    /// </summary>
    public static TemplatesDriftSummary Check(TemplatesConfig config, IBaseCommitReader? reader)
    {
        if (!config.Defined)
            return TemplatesDriftSummary.NotUsed;

        var files = new List<TemplateFileDrift>();
        var rendered = TemplateRenderer.Render(config);
        if (config.PullRequest.Source == TemplateSource.RepoFile && config.PullRequest.Path != null)
            files.Add(CheckRepoFile(config.PullRequest.Path, reader));
        // EIP writes the pull request template at GitHub's own spelling (TemplatePaths.CanonicalPullRequestPath), which can differ in letter case from the
        // policy's path, so the rendered file is matched against that spelling, not the policy's.
        var writtenPullRequestPath = config.PullRequest.Source == TemplateSource.Policy && config.PullRequest.Path != null
            ? TemplatePaths.CanonicalPullRequestPath(config.PullRequest.Path)
            : null;
        foreach (var file in rendered)
        {
            var kind = writtenPullRequestPath != null && string.Equals(file.Path, writtenPullRequestPath, StringComparison.Ordinal)
                ? TemplateFileKinds.PullRequestTemplate
                : TemplateFileKinds.IssueForm;
            files.Add(CheckRendered(file, kind, reader));
        }
        return files.Count == 0
            ? TemplatesDriftSummary.NotUsed
            : new TemplatesDriftSummary { Status = Overall(files), Files = files };
    }

    /// <summary>
    /// The text compared: line endings made the same (<c>\r\n</c> and <c>\r</c> become <c>\n</c>), a leading byte order mark removed, trailing white space
    /// removed from each line and blank lines removed from the end.
    /// </summary>
    public static string Normalise(string text)
    {
        var lines = text.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        return string.Join("\n", lines.Select(line => line.TrimEnd())).TrimEnd('\n');
    }

    /// <summary>
    /// The findings of the run, all Info and never blocking. <paramref name="changedFiles"/> are the paths the pull request changes (before <c>paths.exclude</c>).
    /// <c>Templates-Drift</c> is added at each file EIP writes that the pull request changes, only when <paramref name="pullRequestRun"/> is true (not on a merge queue
    /// run or any other run). <c>Templates-Missing</c> is added at each file EIP writes that is missing, only when <paramref name="defaultBranchRun"/> is true. The
    /// repository's own template never gets either finding: EIP does not write it, and a missing one already gives an <c>EIP-Config</c> note.
    /// </summary>
    public static IReadOnlyList<Finding> Findings(TemplatesDriftSummary summary, IReadOnlyCollection<string> changedFiles, bool pullRequestRun, bool defaultBranchRun)
    {
        var findings = new List<Finding>();
        // Letter case is ignored: GitHub reads a pull request template whatever its case, so a pull request that adds or edits
        // .github/PULL_REQUEST_TEMPLATE.md next to the file EIP writes at .github/pull_request_template.md changes the template too.
        var changed = new HashSet<string>(changedFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var file in summary.Files.Where(f => f.Source == PolicySource))
        {
            // A file that is already Missing or Drifted at the base is being added or repaired, most often by the pull request
            // that the templates-sync box or ReviewHost --render-templates produced, so that pull request gets no finding.
            if (pullRequestRun && changed.Contains(file.Path)
                && file.Status != TemplateDriftStatus.Missing && file.Status != TemplateDriftStatus.Drifted)
                findings.Add(Make(DriftId, file.Path, DriftMessage(file.Kind),
                    "Undo the change to this file and change the templates section of the EIP policy instead; ReviewHost --render-templates writes the file again from the policy."));
            if (defaultBranchRun && file.Status == TemplateDriftStatus.Missing)
                findings.Add(Make(MissingId, file.Path, MissingMessage(file.Path),
                    "Tick \"Write the PR template and issue forms\" in the EIP controls issue, which opens a pull request that a person merges; without the controls issue, run ReviewHost --render-templates <dir> and add the file through a pull request."));
        }
        return findings;
    }

    /// <summary>The message of <c>Templates-Drift</c>. The pull request template can become the repository's own file; an issue form can only be left out.</summary>
    public static string DriftMessage(string kind) => kind == TemplateFileKinds.PullRequestTemplate
        ? "This file is written by EIP from the templates policy section; change the policy instead, or set templates.pullRequest.source: repo-file."
        : "This file is written by EIP from the templates policy section; change the policy instead, or leave this form out of templates.issueForms.forms.";

    /// <summary>The message of <c>Templates-Missing</c>.</summary>
    public static string MissingMessage(string path) =>
        $"The file {path}, which the templates policy section manages, is missing. Tick \"Write the PR template and issue forms\" in the controls issue to add it, or, without a controls issue, run ReviewHost --render-templates and add the file through a pull request.";

    /// <summary>
    /// Records one <c>base-unavailable</c> Analysis limits entry when the base commit could not be read for any managed file, with the number of files not checked.
    /// </summary>
    public static void RecordLimits(TemplatesDriftSummary summary, AnalysisLimits limits)
    {
        var unread = summary.Files.Count(f => f.Reason == TemplateDriftReasons.BaseUnavailable);
        if (unread > 0)
            limits.Record(LimitArea, AnalysisLimitKinds.Skip,
                $"templates: {unread} managed file(s) not compared with the policy ({TemplateDriftReasons.BaseUnavailable}): the base commit is not in the checkout, or git did not answer within its time limit, so the template drift check could not read them and Templates says Unknown. Fetch the base commit, for example with fetch-depth: 0 in the checkout step.",
                unread);
    }

    /// <summary>
    /// True for a run of the default branch: <paramref name="eventName"/> (<c>GITHUB_EVENT_NAME</c>) is not a pull request or merge queue event, and
    /// <paramref name="gitRef"/> (<c>GITHUB_REF</c>) is <c>refs/heads/</c> followed by <paramref name="defaultBranch"/> (<see cref="DefaultBranchVariable"/>).
    /// </summary>
    public static bool IsDefaultBranchRun(string? eventName, string? gitRef, string? defaultBranch)
    {
        var name = eventName?.Trim() ?? "";
        var branch = defaultBranch?.Trim() ?? "";
        if (branch.Length == 0 || name.StartsWith("pull_request", StringComparison.Ordinal) || name == "merge_group")
            return false;
        return string.Equals(gitRef?.Trim(), "refs/heads/" + branch, StringComparison.Ordinal);
    }

    private static TemplateFileDrift CheckRendered(RenderedTemplateFile file, string kind, IBaseCommitReader? reader)
    {
        if (reader == null)
            return new TemplateFileDrift(file.Path, kind, PolicySource, TemplateDriftStatus.Unknown, TemplateDriftReasons.BaseUnavailable);
        var read = reader.Read(file.Path);
        return read.Status switch
        {
            BaseFileStatus.Read => new TemplateFileDrift(file.Path, kind, PolicySource,
                Normalise(read.Content ?? "") == Normalise(file.Content) ? TemplateDriftStatus.InSync : TemplateDriftStatus.Drifted),
            BaseFileStatus.NotFound => new TemplateFileDrift(file.Path, kind, PolicySource, TemplateDriftStatus.Missing),
            // The rendering is a few kilobytes, so a file over the read limit cannot equal it.
            BaseFileStatus.TooLarge => new TemplateFileDrift(file.Path, kind, PolicySource, TemplateDriftStatus.Drifted, TemplateDriftReasons.TooLarge),
            BaseFileStatus.BaseUnavailable => new TemplateFileDrift(file.Path, kind, PolicySource, TemplateDriftStatus.Unknown, TemplateDriftReasons.BaseUnavailable),
            _ => new TemplateFileDrift(file.Path, kind, PolicySource, TemplateDriftStatus.Unknown)
        };
    }

    private static TemplateFileDrift CheckRepoFile(string path, IBaseCommitReader? reader)
    {
        const string kind = TemplateFileKinds.PullRequestTemplate;
        if (reader == null)
            return new TemplateFileDrift(path, kind, RepoFileSource, TemplateDriftStatus.Unknown, TemplateDriftReasons.BaseUnavailable);
        var read = reader.Read(path);
        return read.Status switch
        {
            BaseFileStatus.Read => RepoFileTemplateParser.Parse(read.Content ?? "").Any(s => s.Required)
                ? new TemplateFileDrift(path, kind, RepoFileSource, TemplateDriftStatus.InSync)
                : new TemplateFileDrift(path, kind, RepoFileSource, TemplateDriftStatus.Drifted, TemplateDriftReasons.NoRequiredSection),
            BaseFileStatus.NotFound => new TemplateFileDrift(path, kind, RepoFileSource, TemplateDriftStatus.Missing),
            BaseFileStatus.TooLarge => new TemplateFileDrift(path, kind, RepoFileSource, TemplateDriftStatus.Unknown, TemplateDriftReasons.TooLarge),
            BaseFileStatus.BaseUnavailable => new TemplateFileDrift(path, kind, RepoFileSource, TemplateDriftStatus.Unknown, TemplateDriftReasons.BaseUnavailable),
            _ => new TemplateFileDrift(path, kind, RepoFileSource, TemplateDriftStatus.Unknown)
        };
    }

    private static string Overall(IReadOnlyList<TemplateFileDrift> files)
    {
        foreach (var status in new[] { TemplateDriftStatus.Unknown, TemplateDriftStatus.Missing, TemplateDriftStatus.Drifted })
            if (files.Any(f => f.Status == status))
                return status;
        return TemplateDriftStatus.InSync;
    }

    private static Finding Make(string id, string path, string message, string suggestion) => new()
    {
        Id = id,
        Severity = Severity.Info,
        Rule = Rule,
        Message = message,
        Suggestion = suggestion,
        File = path,
        Category = "Governance",
        Confidence = 1.0,
        // Information only: the gate never counts it, whatever gate.failThreshold says.
        Advisory = true
    };
}
