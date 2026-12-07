using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>One commit since the last review, as the lookup step read it from the compare endpoint. <see cref="Subject"/> is untrusted text.</summary>
public sealed record PreviousReviewCommit(string Sha, string Subject, bool IsMerge);

/// <summary>One active deterministic finding of the earlier run. <see cref="Rule"/> and <see cref="File"/> come from the earlier artefact and are untrusted.</summary>
public sealed record PreviousReviewFinding(string Fingerprint, string? Rule, string? File, Severity? Severity);

/// <summary>
/// What the lookup step (<c>.github/scripts/fetch-previous-review.py</c>) found about the last reviewed commit of the pull request, read from the file that
/// <c>EIP_PREVIOUS_REVIEW_PATH</c> names. The step decides which earlier run counts through the Actions API; every value is still validated here, and the
/// earlier findings never reach the gate.
/// </summary>
public sealed record PreviousReview
{
    /// <summary><c>found</c>, <c>fork</c>, <c>not-default-base</c>, <c>no-previous-run</c>, <c>unavailable</c>, <c>refused</c> or <c>rewritten</c>.</summary>
    public required string Status { get; init; }

    /// <summary>The reason code of a status other than <c>found</c>; null when none was given or it is not a plain code.</summary>
    public string? Reason { get; init; }

    /// <summary>The id of the accepted earlier run.</summary>
    public long? RunId { get; init; }

    /// <summary>The head commit of the accepted earlier run: the last reviewed commit.</summary>
    public string? HeadSha { get; init; }

    /// <summary>The <c>status</c> of the compare endpoint for a found run: <c>ahead</c> or <c>identical</c>.</summary>
    public string? CompareStatus { get; init; }

    public IReadOnlyList<PreviousReviewCommit> Commits { get; init; } = [];

    /// <summary>The number of commits since the last review, which can be more than <see cref="Commits"/> lists.</summary>
    public int CommitsTotal { get; init; }

    /// <summary>The files changed since the last review, as the compare endpoint lists them (untrusted names).</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    /// <summary>True when the compare endpoint changed more files than it listed.</summary>
    public bool FilesPartial { get; init; }

    /// <summary>True when the caller workflow file is not the same blob on the earlier run's head or base commit as on the default branch.</summary>
    public bool WorkflowMismatch { get; init; }

    /// <summary>True when a commit since the last review changes <c>.github/workflows/</c>, <c>.github/eip/</c> or the policy file.</summary>
    public bool TrustedPathsChanged { get; init; }

    /// <summary>The effective-policy SHA-256 of the earlier run.</summary>
    public string? PolicySha256 { get; init; }

    public IReadOnlyList<PreviousReviewFinding> Findings { get; init; } = [];
}

/// <summary>Reads the file of the lookup step. It never throws: a file that cannot be used gives the status <c>refused</c> with a reason code.</summary>
public static class PreviousReviewFile
{
    /// <summary>The environment variable that names the file. The workflow sets it on pull request runs only, so a merge queue run has no block.</summary>
    public const string PathVariable = "EIP_PREVIOUS_REVIEW_PATH";

    public const string Kind = "eip-previous-review";
    public const long MaxBytes = 8 * 1024 * 1024;
    public const int MaxFindings = 5_000;
    public const int MaxCommits = 250;
    public const int MaxFiles = 3_000;
    public const int MaxText = 1_000;

    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal)
    {
        "found", "fork", "not-default-base", "no-previous-run", "unavailable", "refused", "rewritten"
    };

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    internal static readonly Regex Commit = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant, MatchTimeout);
    internal static readonly Regex FindingId = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant, MatchTimeout);
    internal static readonly Regex RuleId = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex ReasonCode = new("^[a-z][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex PolicyHash = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex SupportedVersion = new(@"^1\.[0-9]{1,4}$", RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>The file named by <paramref name="path"/>, or null when no path is set (no block at all). The file must lie outside <paramref name="repoRoot"/>.</summary>
    public static PreviousReview? Load(string? path, string? repoRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            if (repoRoot != null && PathContainment.IsInside(full, repoRoot))
                return Refused("inside-checkout");
            if (!File.Exists(full))
                return new PreviousReview { Status = "unavailable", Reason = "no-lookup" };
            if (BaselineStore.HasLinkComponent(full) || new FileInfo(full).Length > MaxBytes)
                return Refused("unreadable");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(full), new JsonDocumentOptions { MaxDepth = 16 });
            return Parse(doc.RootElement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return Refused("unreadable");
        }
    }

    /// <summary>The validated content of the file; anything that does not match its contract is left out or refuses the whole file.</summary>
    internal static PreviousReview Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Text(root, "kind") != Kind || !SupportedVersion.IsMatch(Text(root, "schemaVersion") ?? ""))
            return Refused("unreadable");
        var status = Text(root, "status");
        if (status == null || !Statuses.Contains(status))
            return Refused("unreadable");
        var reason = Text(root, "reason") is { } r && ReasonCode.IsMatch(r) ? r : null;
        if (status != "found")
        {
            var head = Text(root, "previousHeadSha") is { } h && Commit.IsMatch(h) ? h : null;
            return new PreviousReview { Status = status, Reason = reason, HeadSha = head };
        }

        var runId = root.TryGetProperty("previousRunId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var n) && n > 0 ? n : (long?)null;
        var headSha = Text(root, "previousHeadSha") is { } sha && Commit.IsMatch(sha) ? sha : null;
        var compare = Text(root, "compareStatus") is "ahead" or "identical" ? Text(root, "compareStatus") : null;
        if (runId == null || headSha == null || compare == null)
            return Refused("unreadable");

        var commits = new List<PreviousReviewCommit>();
        foreach (var c in Items(root, "commits").Take(MaxCommits))
        {
            if (c.ValueKind == JsonValueKind.Object && Text(c, "sha") is { } csha && Commit.IsMatch(csha))
                commits.Add(new PreviousReviewCommit(csha, Cut(Text(c, "subject")) ?? "", Bool(c, "merge")));
        }
        var files = Items(root, "files").Take(MaxFiles)
            .Where(f => f.ValueKind == JsonValueKind.String)
            .Select(f => Cut(f.GetString()) ?? "")
            .Where(f => f.Length > 0)
            .ToList();
        var findings = new List<PreviousReviewFinding>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in Items(root, "findings").Take(MaxFindings))
        {
            if (f.ValueKind != JsonValueKind.Object || Text(f, "fingerprint") is not { } fp || !FindingId.IsMatch(fp) || !seen.Add(fp))
                continue;
            var rule = Text(f, "rule") is { } ru && RuleId.IsMatch(ru) ? ru : null;
            Severity? severity = Text(f, "severity") switch
            {
                "Info" => Severity.Info,
                "Minor" => Severity.Minor,
                "Major" => Severity.Major,
                "Blocker" => Severity.Blocker,
                _ => null
            };
            findings.Add(new PreviousReviewFinding(fp, rule, Cut(Text(f, "file")), severity));
        }
        var total = root.TryGetProperty("commitsTotal", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var tn) && tn >= 0 ? tn : 0;
        return new PreviousReview
        {
            Status = status,
            RunId = runId,
            HeadSha = headSha,
            CompareStatus = compare,
            Commits = commits,
            CommitsTotal = Math.Max(total, commits.Count),
            Files = files,
            FilesPartial = Bool(root, "filesPartial"),
            WorkflowMismatch = Bool(root, "workflowMismatch"),
            TrustedPathsChanged = Bool(root, "trustedPathsChanged"),
            PolicySha256 = Text(root, "previousPolicySha256") is { } ph && PolicyHash.IsMatch(ph) ? ph : null,
            Findings = findings
        };
    }

    private static PreviousReview Refused(string reason) => new() { Status = "refused", Reason = reason };

    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static IEnumerable<JsonElement> Items(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static string? Cut(string? text) => text == null ? null : text.Length > MaxText ? text[..MaxText] : text;
}

/// <summary>One row of a finding group of the block. <see cref="File"/> is normalised and redacted; <see cref="InThisRun"/> is set on fixed rows only.</summary>
public sealed record SinceLastReviewRow(Severity? Severity, string? Rule, string File, string Fingerprint, string? InThisRun = null);

/// <summary>The "Since last review" block of <c>report.md</c>: what changed since the last commit EIP reviewed on the pull request. Display only.</summary>
public sealed record SinceLastReview
{
    /// <summary><c>compared</c>, <c>no-new-commits</c>, <c>rewritten</c>, <c>no-previous-run</c>, <c>unavailable</c>, <c>refused</c>, <c>fork</c> or <c>not-default-base</c>.</summary>
    public required string Status { get; init; }
    public string? Reason { get; init; }
    public long? PreviousRunId { get; init; }
    public string? PreviousHeadSha { get; init; }
    public string? HeadSha { get; init; }
    public IReadOnlyList<PreviousReviewCommit> Commits { get; init; } = [];
    public int CommitsTotal { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];
    public bool FilesPartial { get; init; }
    public bool MergeCommit { get; init; }
    public bool WorkflowMismatch { get; init; }
    public bool TrustedPathsChanged { get; init; }
    public bool PolicyChanged { get; init; }
    public IReadOnlyList<SinceLastReviewRow> New { get; init; } = [];
    public IReadOnlyList<SinceLastReviewRow> Fixed { get; init; } = [];
    public IReadOnlyList<SinceLastReviewRow> StillOpen { get; init; } = [];
}

/// <summary>
/// Compares the active deterministic findings of this run with those of the earlier run by their version 2 fingerprint. AI findings and <c>EIP-Config</c>
/// notes are left out on both sides, as the baseline leaves them out (<see cref="BaselineStore.IsBaselined"/>). The result is display only: it never changes a
/// finding, its status or the gate.
/// </summary>
public static class SinceLastReviewBuilder
{
    public static SinceLastReview Build(
        PreviousReview previous,
        IReadOnlyList<Finding> current,
        IReadOnlyCollection<string> pullRequestFiles,
        string? headSha,
        string? currentPolicySha256,
        Func<string, string>? redact = null)
    {
        string Clean(string? text)
        {
            var normalised = Normalise(text);
            return redact == null || normalised.Length == 0 ? normalised : redact(normalised);
        }

        var head = headSha?.Trim().ToLowerInvariant() is { } h && PreviousReviewFile.Commit.IsMatch(h) ? h : null;
        if (previous.Status != "found")
            return new SinceLastReview { Status = previous.Status, Reason = previous.Reason, PreviousHeadSha = previous.HeadSha, HeadSha = head };

        var active = new Dictionary<string, Finding>(StringComparer.Ordinal);
        var suppressed = new Dictionary<string, Finding>(StringComparer.Ordinal);
        foreach (var f in current.Where(f => BaselineStore.IsBaselined(f) && f.FingerprintV2 is { } fp && PreviousReviewFile.FindingId.IsMatch(fp)))
            (f.IsSuppressed ? suppressed : active).TryAdd(f.FingerprintV2!, f);
        var earlier = previous.Findings.ToDictionary(f => f.Fingerprint, StringComparer.Ordinal);

        SinceLastReviewRow Current(Finding f) => new(f.Severity, f.Rule, Clean(f.File), f.FingerprintV2!);
        var added = active.Values.Where(f => !earlier.ContainsKey(f.FingerprintV2!)).Select(Current);
        var stillOpen = active.Values.Where(f => earlier.ContainsKey(f.FingerprintV2!)).Select(Current);
        var fixedRows = earlier.Values.Where(p => !active.ContainsKey(p.Fingerprint)).Select(p =>
        {
            var state = !suppressed.TryGetValue(p.Fingerprint, out var now) ? "fixed or no longer detected"
                : now.SuppressionSource == BaselineDecisions.SuppressionSource ? "dismissed" : "suppressed";
            return new SinceLastReviewRow(p.Severity, p.Rule, Clean(p.File), p.Fingerprint, state);
        });

        // Only files that the pull request changes against its base, so a merge from the base branch does not list the base's files.
        var inPullRequest = new HashSet<string>(pullRequestFiles, StringComparer.Ordinal);
        var files = previous.Files.Where(inPullRequest.Contains).Distinct(StringComparer.Ordinal).Select(Clean).ToList();
        var commits = previous.Commits.Select(c => c with { Subject = Clean(c.Subject) }).ToList();
        return new SinceLastReview
        {
            Status = previous.CompareStatus == "identical" ? "no-new-commits" : "compared",
            PreviousRunId = previous.RunId,
            PreviousHeadSha = previous.HeadSha,
            HeadSha = head,
            Commits = commits,
            CommitsTotal = previous.CommitsTotal,
            Files = files,
            FilesPartial = previous.FilesPartial,
            MergeCommit = previous.Commits.Any(c => c.IsMerge),
            WorkflowMismatch = previous.WorkflowMismatch,
            TrustedPathsChanged = previous.TrustedPathsChanged,
            PolicyChanged = previous.PolicySha256 != null && currentPolicySha256 != null
                && !string.Equals(previous.PolicySha256, currentPolicySha256, StringComparison.OrdinalIgnoreCase),
            New = Order(added),
            Fixed = Order(fixedRows),
            StillOpen = Order(stillOpen)
        };
    }

    private static List<SinceLastReviewRow> Order(IEnumerable<SinceLastReviewRow> rows) =>
        rows.OrderByDescending(r => r.Severity.HasValue ? (int)r.Severity.Value : -1)
            .ThenBy(r => r.File, StringComparer.Ordinal)
            .ThenBy(r => r.Rule ?? "", StringComparer.Ordinal)
            .ThenBy(r => r.Fingerprint, StringComparer.Ordinal)
            .ToList();

    /// <summary>Untrusted text on one line before it is redacted: invisible characters and backticks go, control characters and white space fold to one space.</summary>
    internal static string Normalise(string? text)
    {
        var sb = new StringBuilder();
        var space = false;
        foreach (var c in TextNormaliser.StripInvisibleCharacters(text))
        {
            if (c == '`')
                continue;
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
                sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Writes the block between <see cref="StartMarker"/> and <see cref="EndMarker"/>, so the pull request comment can show it after the header and run link and
/// replace it with its one-line summary when the comment is over its size budget. Untrusted text (commit subjects, file names, a fixed finding's rule and file)
/// is written only as code spans or escaped text, and the block stays under <see cref="MaxChars"/> characters.
/// </summary>
public static class SinceLastReviewMarkdown
{
    public const string StartMarker = "<!-- eip-since-last-review:start -->";
    public const string EndMarker = "<!-- eip-since-last-review:end -->";
    public const int MaxChars = 6_000;
    public const int MaxCommits = 20;
    public const int MaxFiles = 50;
    public const int MaxRows = 25;
    public const int SubjectMax = 80;
    public const int FileMax = 200;

    private const string FingerprintNote = "finding id: the version 2 fingerprint, which stays the same when lines move";

    /// <summary>The plain-English text of each reason code that the lookup step or the reader gives.</summary>
    public static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["api-failed"] = "the GitHub API did not answer, or the token cannot read Actions runs and artefacts (a private repository needs the `baseline-token` secret, a token with Actions: read)",
        ["workflow-unknown"] = "the workflow file that runs EIP could not be read from the run (`github.workflow_ref`)",
        ["bad-artefact"] = "the earlier run's findings artefact could not be read: it is over the size limits (10 MB packed, 5 MB unpacked), is not a zip that holds only `findings.json`, or is not valid JSON",
        ["unsupported-schema"] = "the earlier `findings.json` does not have a schema version 1.x",
        ["head-mismatch"] = "the earlier `findings.json` names another head commit than the run that uploaded it, so it may be forged",
        ["repository-mismatch"] = "the earlier `findings.json` names another repository than this one",
        ["no-lookup"] = "the step that looks up the earlier run wrote no result",
        ["unreadable"] = "the result of the step that looks up the earlier run could not be read",
        ["inside-checkout"] = "the result of the step that looks up the earlier run is inside the pull request checkout, so it is not trusted"
    };

    /// <summary>Appends the block, with a blank line after it, when <paramref name="block"/> is set. <paramref name="runUrlPrefix"/> ends with <c>/actions/runs/</c>.</summary>
    public static void AppendSection(List<string> lines, SinceLastReview? block, string? runUrlPrefix = null)
    {
        if (block == null)
            return;
        lines.Add(StartMarker);
        if (block.Status is "compared" or "no-new-commits")
        {
            var caps = new[] { 1.0, 0.6, 0.4, 0.2, 0.1, 0.0 };
            List<string> body = [];
            foreach (var share in caps)
            {
                body = Compared(block, runUrlPrefix, (int)(MaxCommits * share), (int)(MaxFiles * share), (int)(MaxRows * share));
                if (body.Sum(l => l.Length + 1) <= MaxChars)
                    break;
            }
            lines.AddRange(body);
        }
        else
        {
            lines.Add(OneLine(block));
        }
        lines.Add(EndMarker);
        lines.Add("");
    }

    /// <summary>The bold summary line of the compared block, which the comment keeps on its own when it is over its size budget.</summary>
    public static string Summary(SinceLastReview block) => string.Create(CultureInfo.InvariantCulture,
        $"Since last review (commit {Short(block.PreviousHeadSha)} → {Short(block.HeadSha)}): {block.New.Count} new, {block.Fixed.Count} fixed, {block.StillOpen.Count} still open");

    /// <summary>The one line for a status that compares nothing.</summary>
    public static string OneLine(SinceLastReview block) => block.Status switch
    {
        "fork" => "**Since last review is not built for fork pull requests.** The fork controls the files that its earlier runs uploaded, so they cannot be trusted. The full review below covers every finding.",
        "not-default-base" => "**Since last review is built only for pull requests into the default branch.** Earlier runs of a pull request into another branch can use an edited copy of the workflow, so they are not trusted. The full review below covers every finding.",
        "rewritten" => $"**Since last review: full review only.** The last reviewed commit {Code(Short(block.PreviousHeadSha))} is not in the history of this branch (the branch was force-pushed or rebased, or the commit is gone), so findings are not compared with it. The full review below covers every finding.",
        "no-previous-run" => "**Since last review: nothing to compare with.** No earlier completed EIP run of this pull request with a findings artefact was found. This is the first review, the earlier runs were cancelled, or their artefacts expired (the `artifact-retention-days` input keeps them 14 days by default).",
        "refused" => $"**Since last review: the earlier run was not used.** {ReasonSentence(block.Reason)} The full review below covers every finding, and the merge check is not affected.",
        _ => $"**Since last review: not available for this run.** {ReasonSentence(block.Reason)} The full review below covers every finding, and the merge check is not affected."
    };

    private static string ReasonSentence(string? reason)
    {
        if (reason != null && Reasons.TryGetValue(reason, out var text))
            return $"Reason `{reason}`: {text}.";
        return reason == null ? "No reason was given." : $"Reason `{reason}`, which this version of EIP does not describe.";
    }

    private static List<string> Compared(SinceLastReview block, string? runUrlPrefix, int maxCommits, int maxFiles, int maxRows)
    {
        var lines = new List<string>
        {
            "<details>",
            $"<summary><strong>{Summary(block)}</strong></summary>",
            ""
        };
        var run = block.PreviousRunId is { } id
            ? (runUrlPrefix != null ? $"run [`{id.ToString(CultureInfo.InvariantCulture)}`]({runUrlPrefix}{id.ToString(CultureInfo.InvariantCulture)})" : $"run `{id.ToString(CultureInfo.InvariantCulture)}`")
            : "an earlier run";
        lines.Add($"EIP last reviewed this pull request at commit {CommitRef(block.PreviousHeadSha, runUrlPrefix)} ({run}); this run reviews commit {CommitRef(block.HeadSha, runUrlPrefix)}. "
            + $"Findings are matched by their {FingerprintNote}. This block is for information only: the full review below decides the merge check. "
            + "AI findings and EIP configuration notes (`EIP-Config`) are left out, because the wording of an AI finding, and so its id, changes between runs.");
        lines.Add("");

        var notes = new List<string>();
        if (block.Status == "no-new-commits")
            notes.Add("No new commits since the last review (an earlier run reviewed the same commit, for example before a change of the base branch). Findings are still compared, because a change of policy or base can change them.");
        if (block.WorkflowMismatch)
            notes.Add("The workflow file that runs EIP was not the same on the earlier run's commits as on the default branch, so the earlier results may not come from the trusted workflow.");
        if (block.TrustedPathsChanged)
            notes.Add("A commit since the last review changes `.github/workflows/`, `.github/eip/` or the policy file, so the earlier results may not come from the trusted workflow.");
        if (block.PolicyChanged)
            notes.Add("The effective policy changed since the last review (its SHA-256 hash differs), so some differences can come from the policy, not from the code.");
        if (block.MergeCommit)
            notes.Add("The commits since include a merge, for example from the base branch; the file list keeps only files that this pull request changes against its base.");
        foreach (var note in notes)
        {
            lines.Add("> " + note);
            lines.Add(">");
        }
        if (notes.Count > 0)
        {
            lines.RemoveAt(lines.Count - 1);
            lines.Add("");
        }

        lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"Commits since ({block.CommitsTotal}) · Files changed since ({block.Files.Count}) · New ({block.New.Count}) · Fixed ({block.Fixed.Count}) · Still open ({block.StillOpen.Count})"));
        lines.Add("");

        Heading(lines, "Commits since", block.CommitsTotal);
        var shownCommits = block.Commits.Take(maxCommits).Select(c => $"- {CommitRef(c.Sha, runUrlPrefix)} {Span(c.Subject, SubjectMax)}").ToList();
        AppendList(lines, shownCommits, block.CommitsTotal, "No new commit.");

        Heading(lines, "Files changed since", block.Files.Count);
        AppendList(lines, block.Files.Take(maxFiles).Select(f => "- " + Span(f, FileMax)).ToList(), block.Files.Count, "No file that this pull request changes.");
        if (block.FilesPartial)
        {
            lines.Insert(lines.Count - 1, "- The GitHub compare answer lists at most 300 files, so more files may have changed.");
        }

        Table(lines, "New since last review", block.New, maxRows, false);
        Table(lines, "Fixed since last review", block.Fixed, maxRows, true);
        Table(lines, "Still open", block.StillOpen, maxRows, false);
        lines.Add("</details>");
        return lines;
    }

    private static void Heading(List<string> lines, string title, int count)
    {
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"**{title} ({count})**"));
        lines.Add("");
    }

    private static void AppendList(List<string> lines, List<string> shown, int total, string empty)
    {
        if (total == 0)
            lines.Add(empty);
        lines.AddRange(shown);
        if (total > shown.Count)
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"- … and {total - shown.Count} more"));
        lines.Add("");
    }

    private static void Table(List<string> lines, string title, IReadOnlyList<SinceLastReviewRow> rows, int maxRows, bool withState)
    {
        Heading(lines, title, rows.Count);
        if (rows.Count == 0)
        {
            lines.Add("None.");
            lines.Add("");
            return;
        }
        var shown = rows.Take(maxRows).ToList();
        if (shown.Count > 0)
        {
            lines.Add(withState ? "| Severity | Rule | File | Finding id | In this run |" : "| Severity | Rule | File | Finding id |");
            lines.Add(withState ? "|----------|------|------|------------|-------------|" : "|----------|------|------|------------|");
            foreach (var r in shown)
            {
                var row = $"| {r.Severity?.ToString() ?? "not stated"} | {(r.Rule == null ? "not readable" : MarkdownText.EscapeTableCell(r.Rule))} | {(r.File.Length == 0 ? "no file (the whole pull request)" : WalkthroughMarkdown.PathSpan(r.File, FileMax))} | `{r.Fingerprint}` |";
                lines.Add(withState ? $"{row} {r.InThisRun} |" : row);
            }
        }
        if (rows.Count > shown.Count)
        {
            lines.Add("");
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"- … and {rows.Count - shown.Count} more"));
        }
        lines.Add("");
    }

    private static string Short(string? sha) => sha != null && PreviousReviewFile.Commit.IsMatch(sha) ? sha[..7] : "unknown";

    private static string Code(string text) => $"`{text}`";

    /// <summary>
    /// A short commit id in a code span, linked to its commit page when the run's URL prefix (<c>https://host/org/repo/actions/runs/</c>) is known. Only a
    /// 40-character lower-case hexadecimal id is linked; anything else is <c>unknown</c>.
    /// </summary>
    private static string CommitRef(string? sha, string? runUrlPrefix)
    {
        if (sha == null || !PreviousReviewFile.Commit.IsMatch(sha))
            return Code("unknown");
        const string runs = "actions/runs/";
        return runUrlPrefix != null && runUrlPrefix.EndsWith("/" + runs, StringComparison.Ordinal)
            ? $"[{Code(sha[..7])}]({runUrlPrefix[..^runs.Length]}commit/{sha})"
            : Code(sha[..7]);
    }

    private static string Span(string? text, int max) => text is { Length: > 0 } ? WalkthroughMarkdown.PathSpan(text, max, escapePipe: false) : "(no subject)";
}
