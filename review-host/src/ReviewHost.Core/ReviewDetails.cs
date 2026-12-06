using System.Globalization;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>Why a changed file is not among the files that the checks review, as the "Review details" block of <c>report.md</c> names it.</summary>
public enum ReviewDetailsSkipReason
{
    /// <summary>Removed by <c>paths.exclude</c>, and generated output by its name.</summary>
    Generated,

    /// <summary>Removed by <c>paths.exclude</c>, and under a <c>vendor</c>, <c>vendored</c>, <c>third_party</c> or <c>node_modules</c> directory.</summary>
    Vendored,

    /// <summary>A binary file by its extension (<see cref="ReviewSkipReason.Binary"/>).</summary>
    Binary,

    /// <summary>Larger than <c>EIP_MAX_FILE_BYTES</c> (<see cref="ReviewSkipReason.OverSizeLimit"/>).</summary>
    TooLarge,

    /// <summary>Removed by <c>paths.exclude</c>, and neither generated nor vendored by its name.</summary>
    ExcludedByPolicy,

    /// <summary>The change deletes the file, so the checkout has no file at the path.</summary>
    Deleted,

    /// <summary>The checkout has no regular file at the path although the change does not delete it: a submodule or a symbolic link to a directory.</summary>
    NotARegularFile,

    /// <summary>The file's size could not be read (<see cref="ReviewSkipReason.Unreadable"/>).</summary>
    Unreadable
}

/// <summary>A changed file that no check reviews, with its reason. <see cref="Path"/> is already normalised and redacted.</summary>
public sealed record ReviewDetailsSkippedFile(string Path, ReviewDetailsSkipReason Reason);

/// <summary>The configuration of a run as the "Run configuration" part of the block shows it. Every text is from the run, the policy or the build.</summary>
public sealed record ReviewRunConfiguration
{
    /// <summary>The EIP version of the build (<see cref="EipStamp.Version"/>).</summary>
    public string? EipVersion { get; init; }

    /// <summary>The commit of the EIP checkout (<see cref="EipStamp.Commit"/>), shown when it is a hexadecimal commit id.</summary>
    public string? EipCommit { get; init; }

    /// <summary>Where the repository policy came from (<c>base</c>, <c>head</c> or <c>head-fallback</c>; null: the workflow does not say, read as <c>head</c>).</summary>
    public string? PolicySource { get; init; }

    /// <summary>True when a repository policy file was read; false when the run uses the EIP default policy alone.</summary>
    public bool RepositoryPolicyRead { get; init; }

    /// <summary>True when an organisation policy layer was applied.</summary>
    public bool OrgPolicyApplied { get; init; }

    /// <summary>True when the AI review is on for the run.</summary>
    public bool AiEnabled { get; init; }

    /// <summary>The AI provider, shown when <see cref="AiEnabled"/>.</summary>
    public string? AiProvider { get; init; }

    /// <summary>The AI model, shown when <see cref="AiEnabled"/>.</summary>
    public string? AiModel { get; init; }

    /// <summary>The gate of the policy.</summary>
    public GateConfig Gate { get; init; } = new();

    /// <summary>The workflow run id (<c>GITHUB_RUN_ID</c>).</summary>
    public string? RunId { get; init; }
}

/// <summary>
/// What a run reviewed, for the collapsed "Review details" block at the bottom of <c>report.md</c> (and so of the pull request comment): the commits,
/// the files reviewed, the files skipped with their reasons and the run configuration. The paths are normalised and redacted before they are stored here.
/// </summary>
public sealed record ReviewDetails(
    string? BaseSha,
    string? HeadSha,
    IReadOnlyList<string> ReviewedFiles,
    IReadOnlyList<ReviewDetailsSkippedFile> SkippedFiles,
    ReviewRunConfiguration Configuration);

/// <summary>
/// Writes the "Review details" block of <c>report.md</c>: one collapsed <c>&lt;details&gt;</c> with four nested collapsed sections. File names are untrusted:
/// each one is a code span (<see cref="WalkthroughMarkdown.PathSpan"/> without the table escape), so it cannot form a link, a mention or HTML, and cannot end the block.
/// Each file list is capped by <see cref="MaxListedFiles"/> and <see cref="MaxListChars"/>, so the block stays within the size budget of the comment.
/// </summary>
public static class ReviewDetailsMarkdown
{
    /// <summary>At most this many files are listed in each of the two file lists; the rest are counted.</summary>
    public const int MaxListedFiles = 100;

    /// <summary>A file list stops before an entry that would take its text past this many characters; the rest are counted.</summary>
    public const int MaxListChars = 10_000;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex CommitId = new("^[0-9a-f]{7,40}$", RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>Appends the block when <paramref name="details"/> is set, with a blank line before it. Appends nothing otherwise.</summary>
    public static void AppendSection(List<string> lines, ReviewDetails? details)
    {
        if (details == null)
            return;

        if (lines.Count > 0 && lines[^1].Length > 0)
            lines.Add("");
        lines.Add("<details>");
        lines.Add("<summary><strong>Review details</strong></summary>");
        lines.Add("");

        Open(lines, "Commits");
        lines.Add($"- Base: {ShortSha(details.BaseSha)}");
        lines.Add($"- Head: {ShortSha(details.HeadSha)}");
        Close(lines);

        var reviewed = details.ReviewedFiles.OrderBy(p => p, StringComparer.Ordinal).ToList();
        Open(lines, string.Create(CultureInfo.InvariantCulture, $"Files reviewed ({reviewed.Count})"));
        AppendList(lines, reviewed.Select(p => "- " + Span(p)).ToList(), "No file was reviewed.");
        Close(lines);

        var skipped = details.SkippedFiles.OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Reason).ToList();
        Open(lines, string.Create(CultureInfo.InvariantCulture, $"Files skipped ({skipped.Count})"));
        AppendList(lines, skipped.Select(f => $"- {Span(f.Path)} ({ReasonText(f.Reason)})").ToList(), "No file was skipped.");
        Close(lines);

        Open(lines, "Run configuration");
        foreach (var line in ConfigurationLines(details.Configuration))
            lines.Add(line);
        Close(lines);

        lines.Add("</details>");
        lines.Add("");
    }

    /// <summary>The words for a skip reason.</summary>
    public static string ReasonText(ReviewDetailsSkipReason reason) => reason switch
    {
        ReviewDetailsSkipReason.Generated => "generated",
        ReviewDetailsSkipReason.Vendored => "vendored",
        ReviewDetailsSkipReason.Binary => "binary",
        ReviewDetailsSkipReason.TooLarge => "too large",
        ReviewDetailsSkipReason.ExcludedByPolicy => "excluded by policy",
        ReviewDetailsSkipReason.Deleted => "deleted",
        ReviewDetailsSkipReason.NotARegularFile => "not a regular file",
        _ => "unreadable"
    };

    /// <summary>The lines of the "Run configuration" section.</summary>
    public static IReadOnlyList<string> ConfigurationLines(ReviewRunConfiguration config)
    {
        var lines = new List<string>();
        var version = config.EipVersion is { Length: > 0 } v ? Span(EipVersion.Split(v).Version) : "unknown";
        if (config.EipCommit is { } commit && CommitId.IsMatch(commit))
            version += $" ({Span(commit[..7])})";
        lines.Add($"- EIP version: {version}");
        lines.Add($"- Policy: {PolicyText(config)}");
        lines.Add("- AI review: " + (config.AiEnabled
            ? $"on (provider {Span(config.AiProvider)}, model {Span(config.AiModel)})"
            : "off"));
        var gate = config.Gate;
        var gateText = gate.AdvisoryOnly
            ? $"advisory only (findings of {gate.FailThreshold} or above are reported, the check does not fail)"
            : $"fails on {gate.FailThreshold} or above";
        if (gate.NewFindingsOnly)
            gateText += "; new findings only";
        lines.Add($"- Gate: {gateText}");
        lines.Add($"- Run id: {(string.IsNullOrWhiteSpace(config.RunId) ? "—" : Span(config.RunId))}");
        return lines;
    }

    private static string PolicyText(ReviewRunConfiguration config)
    {
        string text;
        if (!config.RepositoryPolicyRead)
            text = "EIP default policy (no repository policy file)";
        else
            text = config.PolicySource?.Trim().ToLowerInvariant() switch
            {
                "base" => "repository policy from the base branch",
                "head-fallback" => "repository policy from the pull request (the base branch has no policy file)",
                _ => "repository policy from the pull request"
            };
        return config.OrgPolicyApplied ? text + ", with the organisation policy" : text;
    }

    private static void Open(List<string> lines, string title)
    {
        lines.Add("<details>");
        lines.Add($"<summary>{title}</summary>");
        lines.Add("");
    }

    private static void Close(List<string> lines)
    {
        lines.Add("");
        lines.Add("</details>");
        lines.Add("");
    }

    // Lists entries up to MaxListedFiles and MaxListChars, then counts the rest in one line.
    private static void AppendList(List<string> lines, IReadOnlyList<string> entries, string empty)
    {
        if (entries.Count == 0)
        {
            lines.Add(empty);
            return;
        }
        var chars = 0;
        var shown = 0;
        foreach (var entry in entries)
        {
            if (shown >= MaxListedFiles || chars + entry.Length + 1 > MaxListChars)
                break;
            lines.Add(entry);
            chars += entry.Length + 1;
            shown++;
        }
        if (shown < entries.Count)
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"- … and {entries.Count - shown} more"));
    }

    private static string ShortSha(string? sha)
    {
        var text = sha?.Trim().ToLowerInvariant() ?? "";
        return CommitId.IsMatch(text) ? $"`{text[..7]}`" : "—";
    }

    // An untrusted value as a code span outside a table: no pipe escape, because a backslash shows literally inside a code span.
    private static string Span(string? text) => WalkthroughMarkdown.PathSpan(text, escapePipe: false);
}
