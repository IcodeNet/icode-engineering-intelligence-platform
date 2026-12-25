// GitHub Actions references in changed workflow and composite action files must name a full commit SHA.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace ReviewHost.Skills;

/// <summary>
/// Reports a <c>uses:</c> reference on an added line of a workflow file (<c>.github/workflows/*.yml</c> or <c>*.yaml</c>) or a composite action file
/// (<c>action.yml</c> or <c>action.yaml</c> anywhere) that names a tag or branch instead of a full 40-character commit SHA in lower-case hex. A tag
/// or branch can be moved by whoever controls the other repository, so the code that runs can change with no change in this one. Local actions
/// (<c>./</c>) are not checked; a <c>docker://</c> image passes only with an <c>@sha256:</c> digest; a reference built from an expression
/// (<c>${{ }}</c>) is not read. In a workflow file that the Actions lockfile names, only calls to reusable workflows in other repositories are
/// checked, because the lockfile pins actions but not those calls. Off by default (<c>actionPinning.enabled</c>).
/// </summary>
public sealed class ActionPinningSkill : IReviewSkill
{
    /// <summary>The rule of every finding of this check.</summary>
    public const string RuleName = "ActionPinning";

    /// <summary>The id of a finding for an unpinned reference.</summary>
    public const string UnpinnedId = "ActionPinning-Unpinned";

    /// <summary>The Actions lockfile. For each workflow named in its <c>workflows</c> section, the runner uses the action commits it records, whatever tag the workflow names.</summary>
    public const string LockfilePath = ".github/workflows/actions.lock";

    /// <summary>Findings reported per run; the rest are counted in one Analysis limits entry.</summary>
    public const int MaxFindings = 100;

    /// <summary>Longest reference echoed in a message; a longer one is not read.</summary>
    public const int MaxReferenceLength = 200;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    // A block-style `uses:` key, optionally as a list item, with an optionally quoted value of reference characters only and an optional comment.
    private static readonly Regex UsesLine = new(
        @"^\s*(?:-\s+)?uses\s*:\s*(?<q>[""']?)(?<ref>[A-Za-z0-9_.\-/@:+]+)\k<q>\s*(?:#.*)?$",
        RegexOptions.CultureInvariant, MatchTimeout);

    // A block scalar opener: any key, plain or in single or double quotes (optionally a list item), whose value is | or > with an optional chomping sign or indentation digit.
    private static readonly Regex BlockOpener = new(
        @"^\s*(?:-\s+)?(?<key>""[^""]{0,200}""|'[^']{0,200}'|[A-Za-z0-9_.\-]+)\s*:\s*[|>][1-9+\-]{0,2}\s*(?:#.*)?$",
        RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex FullSha = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex DockerDigest = new("@sha256:[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant, MatchTimeout);

    public string Name => RuleName;
    public string Version => "1.0";

    /// <summary>The Analysis limits area of a note about the lockfile.</summary>
    public const string LockfileArea = RuleName + ".Lockfile";

    /// <summary>The note written when the pull request changes the lockfile and the base version cannot be used.</summary>
    public const string LockfileChangedNote = "The lockfile is changed in this pull request, so it is not trusted; every workflow is checked.";

    /// <summary>The note written when the pull request changes the lockfile and the version on the base commit is used instead.</summary>
    public const string LockfileFromBaseNote = "The lockfile is changed in this pull request, so it is not trusted; the version on the base commit was used instead.";

    private readonly Func<ReviewContext, IBaseCommitReader?> _baseReaderFactory;

    /// <summary>A skill that reads a lockfile changed by the pull request at the base commit (<see cref="ReviewContext.BaseSha"/>) with git.</summary>
    public ActionPinningSkill() : this(null) { }

    /// <summary>A skill whose base commit reader comes from <paramref name="baseReaderFactory"/> (tests); null reads the checkout with git.</summary>
    internal ActionPinningSkill(Func<ReviewContext, IBaseCommitReader?>? baseReaderFactory) =>
        _baseReaderFactory = baseReaderFactory ?? (context => new GitBaseCommitReader(context.RepoRoot, context.BaseSha));

    public bool IsApplicable(ReviewContext context) => !string.IsNullOrEmpty(context.PolicyPath);

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadActionPinning(context.PolicyPath);
        if (!config.Enabled)
            return [];

        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');
        var locked = config.HonourLockfile ? TrustedLockedWorkflows(context, repoRoot) : new HashSet<string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(config.AllowedOwners.Select(o => o.Trim()).Where(o => o.Length > 0), StringComparer.OrdinalIgnoreCase);
        return ToFindings(LinesInScope(context, repoRoot), locked, allowed, config.Severity, context.Limits);
    }

    /// <summary>
    /// The added lines of the workflow and composite action files of the change, or each such changed file whole when there is no diff.
    /// A file whose diff the parser could not follow is read whole, so a reference is never dropped without a finding. Lines inside a
    /// block scalar (the text of <c>run: |</c> or <c>run: &gt;</c>) are left out, because they are script text, not keys.
    /// </summary>
    private static List<(string File, int Line, string Text)> LinesInScope(ReviewContext context, string repoRoot)
    {
        var lines = new List<(string File, int Line, string Text)>();
        if (string.IsNullOrEmpty(context.UnifiedDiff))
        {
            foreach (var file in context.ChangedFiles.Where(IsActionFile))
                AddWholeFile(repoRoot, file, context.ReadSkips, lines);
            return lines;
        }
        var added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff);
        foreach (var file in added.Order.Where(IsActionFile))
        {
            var fileLines = added.ByFile[file].Select(l => (l.Number, l.Text)).ToList();
            var inBlocks = BlockLinesAtHead(repoRoot, file) ?? BlockScalarLines(fileLines);
            lines.AddRange(fileLines.Where(l => !inBlocks.Contains(l.Number)).Select(l => (file, l.Number, l.Text)));
        }
        foreach (var file in added.UnparsedFiles.Where(IsActionFile))
            AddWholeFile(repoRoot, file, context.ReadSkips, lines);
        return lines;
    }

    // The block scalar lines of the file as it is at head, or null when the file cannot be read (then the added lines alone are used).
    private static HashSet<int>? BlockLinesAtHead(string repoRoot, string file)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        return read.Status == SafeReadStatus.Ok ? BlockScalarLines(NumberedLines(read.Text)) : null;
    }

    /// <summary>
    /// The numbers of the lines that are the content of a block scalar: the lines after a <c>key: |</c> or <c>key: &gt;</c> opener (with an
    /// optional <c>-</c>, <c>+</c> or indentation digit), up to the first non-blank line indented no deeper than the key.
    /// </summary>
    internal static HashSet<int> BlockScalarLines(IEnumerable<(int Number, string Text)> lines)
    {
        var inside = new HashSet<int>();
        int? keyColumn = null;
        foreach (var (number, text) in lines)
        {
            if (keyColumn is { } column && (text.Trim().Length == 0 || Indent(text) > column))
            {
                inside.Add(number);
                continue;
            }
            keyColumn = BlockOpenerKeyColumn(text);
        }
        return inside;
    }

    private static int? BlockOpenerKeyColumn(string text)
    {
        try
        {
            var match = BlockOpener.Match(text);
            return match.Success ? match.Groups["key"].Index : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static int Indent(string text) => text.Length - text.TrimStart(' ', '\t').Length;

    private static List<(int Number, string Text)> NumberedLines(string text) =>
        text.Split('\n').Select((t, i) => (i + 1, t.TrimEnd('\r'))).ToList();

    /// <summary>
    /// One finding per unpinned reference, at most <see cref="MaxFindings"/>; the rest are counted in one Analysis limits entry. In a workflow file
    /// that the lockfile names, only remote reusable workflow calls are reported, because the lockfile does not pin them.
    /// </summary>
    private static List<Finding> ToFindings(List<(string File, int Line, string Text)> lines, IReadOnlySet<string> locked,
        IReadOnlySet<string> allowed, Severity severity, AnalysisLimits limits)
    {
        var findings = new List<Finding>();
        var seen = new HashSet<(string, int)>();
        var over = 0;
        foreach (var (file, line, text) in lines)
        {
            if (!seen.Add((file, line)))
                continue;
            var reference = UnpinnedReference(TextNormaliser.StripInvisibleCharacters(text), allowed);
            if (reference == null || (IsLockedWorkflow(file, locked) && !IsReusableWorkflowCall(reference)))
                continue;
            if (findings.Count < MaxFindings)
                findings.Add(CreateFinding(severity, reference, file, line));
            else
                over++;
        }
        if (over > 0)
            limits.Record(RuleName, AnalysisLimitKinds.Cap,
                $"More than {MaxFindings} unpinned action references; {over} more were not reported.", over);
        return findings;
    }

    private static bool IsLockedWorkflow(string file, IReadOnlySet<string> locked) =>
        locked.Count > 0 && IsWorkflowFile(file) && locked.Contains(NormaliseWorkflowPath(file));

    /// <summary>
    /// True for a call to a reusable workflow in another repository (<c>owner/repo/.github/workflows/build.yml@ref</c>). GitHub's Actions lockfile
    /// does not pin these calls, so they are checked even in a workflow file that the lockfile names. A local call (<c>./</c>) is never reported.
    /// </summary>
    public static bool IsReusableWorkflowCall(string reference) =>
        reference.Contains("/.github/workflows/", StringComparison.Ordinal);

    /// <summary>
    /// The workflow files the lockfile covers, from a lockfile the pull request cannot have changed. A pull request that adds, changes or
    /// renames the lockfile could name its own new workflow in it and so hide that workflow's unpinned references, so then the lockfile
    /// in the checkout is not used: the version on the base commit is read instead, and when that cannot be read (no base commit, no
    /// lockfile on the base, or one that cannot be parsed) nothing is skipped. Either way one Analysis limits entry says so.
    /// </summary>
    private IReadOnlySet<string> TrustedLockedWorkflows(ReviewContext context, string repoRoot)
    {
        if (!LockfileChangedInPullRequest(context))
            return LockedWorkflows(repoRoot, context.Limits);
        var fromBase = _baseReaderFactory(context)?.Read(LockfilePath);
        if (fromBase is { Status: BaseFileStatus.Read, Content: { } text } && ParseLockfileWorkflows(text) is { } names)
        {
            context.Limits.Record(LockfileArea, AnalysisLimitKinds.Skip, LockfileFromBaseNote);
            return names;
        }
        context.Limits.Record(LockfileArea, AnalysisLimitKinds.Skip, LockfileChangedNote);
        return new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// True when the pull request adds, changes or renames the lockfile: it is among the pull request's paths, the changed files or the files
    /// of the diff, all read before <c>paths.exclude</c>, so excluding the lockfile does not hide a change to it.
    /// </summary>
    public static bool LockfileChangedInPullRequest(ReviewContext context)
    {
        static bool IsLockfile(string path) => string.Equals(path.Replace('\\', '/').TrimStart('/'), LockfilePath, StringComparison.Ordinal);
        if ((context.PullRequestPaths ?? []).Any(IsLockfile) || context.AllChangedFiles.Any(IsLockfile))
            return true;
        var diff = context.UnifiedDiffBeforeExclusion ?? context.UnifiedDiff;
        return !string.IsNullOrEmpty(diff) && UnifiedDiffLines.ParseAddedLines(diff).Files.Any(IsLockfile);
    }

    /// <summary>
    /// The workflow files that the Actions lockfile (<see cref="LockfilePath"/>) names in its <c>workflows</c> section, as paths from the
    /// repository root. Empty when there is no lockfile. When the lockfile exists but cannot be read (not a regular file, too large, not
    /// well-formed YAML, too complex, or without a <c>workflows</c> map), the set is empty, so every workflow file is checked, and one
    /// Analysis limits entry says so.
    /// </summary>
    public static IReadOnlySet<string> LockedWorkflows(string repoRoot, AnalysisLimits limits)
    {
        var none = new HashSet<string>(StringComparer.Ordinal);
        var read = SafeFileReader.ReadText(repoRoot, LockfilePath);
        if (read.Status == SafeReadStatus.Missing)
            return none;
        var workflows = read.Status == SafeReadStatus.Ok ? ParseLockfileWorkflows(read.Text) : null;
        if (workflows != null)
            return workflows;
        limits.Record(LockfileArea, AnalysisLimitKinds.Skip,
            $"The Actions lockfile ({LockfilePath}) could not be read, so it was not used and every workflow file was checked.");
        return none;
    }

    /// <summary>The workflow paths named in the <c>workflows</c> section of a lockfile, or null when the text is not a readable lockfile.</summary>
    internal static HashSet<string>? ParseLockfileWorkflows(string yaml)
    {
        try
        {
            if (PolicyYamlBudget.IsTooComplex(yaml))
                return null;
            var stream = new YamlStream();
            using (var reader = new StringReader(yaml))
                stream.Load(reader);
            if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root)
                return null;
            if (!root.Children.TryGetValue(new YamlScalarNode("workflows"), out var section))
                return null;
            var names = section switch
            {
                YamlMappingNode map => map.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value),
                YamlSequenceNode list => list.Children.OfType<YamlScalarNode>().Select(k => k.Value),
                _ => null,
            };
            return names?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => NormaliseWorkflowPath(n!)).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is YamlException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    // A path from the repository root with forward slashes and no leading "./"; a bare file name is taken to be in .github/workflows/.
    private static string NormaliseWorkflowPath(string path)
    {
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p.Contains('/') ? p : ".github/workflows/" + p;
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
        var numbered = NumberedLines(read.Text);
        var inBlocks = BlockScalarLines(numbered);
        lines.AddRange(numbered.Where(l => !inBlocks.Contains(l.Number)).Select(l => (file, l.Number, l.Text)));
    }

    // The reference holds only letters, digits and . _ - / @ : + (the pattern allows nothing else), so it is safe to show.
    private static Finding CreateFinding(Severity severity, string reference, string file, int line)
    {
        var docker = reference.StartsWith("docker://", StringComparison.OrdinalIgnoreCase);
        return new Finding
        {
            Id = UnpinnedId,
            Severity = severity,
            Rule = RuleName,
            Message = docker
                ? $"Container image '{reference}' names a tag, not a sha256 digest, so the image it runs can change without a change in this repository."
                : $"Action reference '{reference}' names a tag or branch, not a full commit SHA, so the code it runs can change without a change in this repository.",
            File = file,
            Line = line,
            Category = "Security",
            Suggestion = docker
                ? "Pin the image to its digest and keep the tag as a comment, for example 'uses: docker://image@sha256:<64 hex characters> # 1.2'."
                : "Pin the action to the full 40-character commit SHA of the release and keep the version as a comment, for example 'uses: owner/action@<sha> # v1.2.3'.",
            Confidence = 0.95
        };
    }
}
