// GitHub Actions references in changed workflow and composite action files must name a full commit SHA.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Skills;

/// <summary>
/// Reports a <c>uses:</c> reference on an added line of a workflow file (<c>.github/workflows/*.yml</c> or <c>*.yaml</c>) or a composite action file
/// (<c>action.yml</c> or <c>action.yaml</c> anywhere) that names a tag or branch instead of a full 40-character commit SHA. A tag or branch can be
/// moved by whoever controls the other repository, so the code that runs can change with no change in this one. Local actions (<c>./</c>) are not
/// checked; a <c>docker://</c> image passes only with an <c>@sha256:</c> digest; a reference built from an expression (<c>${{ }}</c>) is not read.
/// Off by default (<c>actionPinning.enabled</c>).
/// </summary>
public sealed class ActionPinningSkill : IReviewSkill
{
    /// <summary>The rule of every finding of this check.</summary>
    public const string RuleName = "ActionPinning";

    /// <summary>The id of a finding for an unpinned reference.</summary>
    public const string UnpinnedId = "ActionPinning-Unpinned";

    /// <summary>The Actions lockfile; with it the runner uses the commits it records, whatever tag the workflow names.</summary>
    public const string LockfilePath = ".github/workflows/actions.lock";

    /// <summary>Findings reported per run; the rest are counted in one Analysis limits entry.</summary>
    public const int MaxFindings = 100;

    /// <summary>Longest reference echoed in a message; a longer one is not read.</summary>
    public const int MaxReferenceLength = 200;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    // A block-style `uses:` key, optionally as a list item, with an optionally quoted value of reference characters only and an optional comment.
    private static readonly Regex UsesLine = new(
        @"^\s*(?:-\s+)?uses\s*:\s*(?<q>[""']?)(?<ref>[A-Za-z0-9_.\-/@:]+)\k<q>\s*(?:#.*)?$",
        RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex FullSha = new("^[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex DockerDigest = new("@sha256:[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant, MatchTimeout);

    public string Name => RuleName;
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) => !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadActionPinning(context.PolicyPath);
        if (!config.Enabled)
            return [];

        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');
        var skipWorkflows = config.HonourLockfile && File.Exists(Path.Combine(repoRoot, LockfilePath.Replace('/', Path.DirectorySeparatorChar)));
        var allowed = new HashSet<string>(config.AllowedOwners.Select(o => o.Trim()).Where(o => o.Length > 0), StringComparer.OrdinalIgnoreCase);
        bool InScope(string file) => IsActionFile(file) && !(skipWorkflows && IsWorkflowFile(file));

        var lines = new List<(string File, int Line, string Text)>();
        if (!string.IsNullOrEmpty(context.UnifiedDiff))
        {
            var added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff);
            foreach (var file in added.Order.Where(InScope))
                lines.AddRange(added.ByFile[file].Select(l => (file, l.Number, l.Text)));
            // A file whose diff the parser could not follow is read whole, so a reference is never dropped without a finding.
            foreach (var file in added.UnparsedFiles.Where(InScope))
                AddWholeFile(repoRoot, file, context.ReadSkips, lines);
        }
        else
        {
            foreach (var file in context.ChangedFiles.Where(InScope))
                AddWholeFile(repoRoot, file, context.ReadSkips, lines);
        }

        var findings = new List<Finding>();
        var seen = new HashSet<(string, int)>();
        var over = 0;
        foreach (var (file, line, text) in lines)
        {
            if (!seen.Add((file, line)))
                continue;
            var reference = UnpinnedReference(TextNormaliser.StripInvisibleCharacters(text), allowed);
            if (reference == null)
                continue;
            if (findings.Count >= MaxFindings)
            {
                over++;
                continue;
            }
            findings.Add(CreateFinding(config.Severity, reference, file, line));
        }

        if (over > 0)
            context.Limits.Record(RuleName, AnalysisLimitKinds.Cap,
                $"More than {MaxFindings} unpinned action references; {over} more were not reported.", over);
        return findings;
    }

    /// <summary>True for a workflow file: a <c>.yml</c> or <c>.yaml</c> file directly under <c>.github/workflows/</c>.</summary>
    public static bool IsWorkflowFile(string path)
    {
        var p = path.Replace('\\', '/');
        if (!p.StartsWith(".github/workflows/", StringComparison.Ordinal))
            return false;
        var rest = p[".github/workflows/".Length..];
        return !rest.Contains('/') && (rest.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || rest.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True for a workflow file or a composite action file (<c>action.yml</c> or <c>action.yaml</c> in any folder).</summary>
    public static bool IsActionFile(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return IsWorkflowFile(path)
            || string.Equals(name, "action.yml", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "action.yaml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The reference on a <c>uses:</c> line when it is not pinned, otherwise null. Null too for a line that is not a <c>uses:</c> line, a comment,
    /// a local action, an action of an allowed owner, a reference longer than <see cref="MaxReferenceLength"/> or one the pattern cannot read.
    /// </summary>
    public static string? UnpinnedReference(string line, IReadOnlySet<string> allowedOwners)
    {
        Match match;
        try
        {
            match = UsesLine.Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        if (!match.Success)
            return null;
        var reference = match.Groups["ref"].Value;
        if (reference.Length > MaxReferenceLength || reference.StartsWith("./", StringComparison.Ordinal) || reference.StartsWith("../", StringComparison.Ordinal))
            return null;
        if (reference.StartsWith("docker://", StringComparison.OrdinalIgnoreCase))
            return DockerDigest.IsMatch(reference) ? null : reference;

        var at = reference.LastIndexOf('@');
        var name = at < 0 ? reference : reference[..at];
        var owner = name.Split('/')[0];
        if (allowedOwners.Contains(owner))
            return null;
        if (at > 0 && FullSha.IsMatch(reference[(at + 1)..]))
            return null;
        return reference;
    }

    private static void AddWholeFile(string repoRoot, string file, SafeReadSkips skips, List<(string, int, string)> lines)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        skips.Record(read.Status, file);
        if (read.Status != SafeReadStatus.Ok)
            return;
        var number = 0;
        foreach (var text in read.Text.Split('\n'))
            lines.Add((file, ++number, text.TrimEnd('\r')));
    }

    // The reference holds only letters, digits and . _ - / @ : (the pattern allows nothing else), so it is safe to show.
    private static Finding CreateFinding(Severity severity, string reference, string file, int line) => new()
    {
        Id = UnpinnedId,
        Severity = severity,
        Rule = RuleName,
        Message = $"Action reference '{reference}' names a tag or branch, not a full commit SHA, so the code it runs can change without a change in this repository.",
        File = file,
        Line = line,
        Category = "Security",
        Suggestion = "Pin the action to the full 40-character commit SHA of the release and keep the version as a comment, for example 'uses: owner/action@<sha> # v1.2.3'.",
        Confidence = 0.95
    };
}
