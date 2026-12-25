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
/// (<c>./</c>) are not checked; a <c>docker://</c> image passes only with an <c>@sha256:</c> digest. The file at head is read as YAML
/// (<see cref="WorkflowUsesReader"/>), so a <c>uses</c> key is found however it is written, and only where GitHub reads it as a reference
/// (in a job, in a step of a job, or in a step of a composite action), not as an <c>env:</c> variable or <c>with:</c> input; a file the YAML reader cannot take (not safe to read, over the size cap,
/// not well-formed, or over <see cref="PolicyYamlBudget"/>) is read as text, with an Analysis limits entry and stricter rules (fail closed).
/// A <c>uses</c> key whose value cannot be read on its own line (a block scalar, a value on the next line, an alias, an expression), or a key the
/// text reader cannot resolve, is reported too, so an unpinned reference cannot be hidden by the way it is written. In a workflow file that the
/// Actions lockfile names, only calls to reusable workflows in other repositories, <c>docker://</c> images and unreadable values are checked,
/// because the lockfile pins action commits but none of those. Off by default (<c>actionPinning.enabled</c>).
/// </summary>
public sealed class ActionPinningSkill : IReviewSkill
{
    /// <summary>The rule of every finding of this check.</summary>
    public const string RuleName = "ActionPinning";

    /// <summary>The id of a finding for an unpinned reference.</summary>
    public const string UnpinnedId = "ActionPinning-Unpinned";

    /// <summary>The Actions lockfile. For each workflow named in its <c>workflows</c> section, the runner uses the action commits it records, whatever tag the workflow names.</summary>
    public const string LockfilePath = ".github/workflows/actions.lock";

    /// <summary>The id of a finding for a <c>uses</c> key whose value the check cannot read on that line.</summary>
    public const string UnreadableId = "ActionPinning-Unreadable";

    /// <summary>Findings reported per run; the rest are counted in one Analysis limits entry.</summary>
    public const int MaxFindings = 100;

    /// <summary>Longest reference the check reads (and echoes in a message); a longer value is reported as unreadable.</summary>
    public const int MaxReferenceLength = 200;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    // A block-style `uses` key, plain or in single or double quotes, optionally as a list item; the value is the rest of the line.
    private static readonly Regex UsesKey = new(
        @"^\s*(?:-\s+)?(?:uses|""uses""|'uses')\s*:(?<value>.*)$",
        RegexOptions.CultureInvariant, MatchTimeout);

    // A block-style key the text reader cannot resolve, optionally as a list item: a tag (`!!str uses:`), an explicit key (`? uses`), an alias
    // as the key (`*k :`) or a double-quoted key with an escape (`"u\x73es":`). Any of them could be `uses`, so the line is unreadable.
    private static readonly Regex UnreadableKey = new(
        @"^\s*(?:-\s+)?(?:![^\s]*\s+[^\s:]+\s*:|\?(?:\s|$)|\*\S+?\s*:|""[^""]*\\.*:)",
        RegexOptions.CultureInvariant, MatchTimeout);

    // The same key forms inside a flow mapping, after `{` or `,`.
    private static readonly Regex UnreadableFlowKey = new(
        @"[{,]\s*(?:![^\s]*\s+[^\s,}:]+\s*:|\?\s|\*[^\s,}]+?\s*:|""[^""]*\\[^,}]*:)",
        RegexOptions.CultureInvariant, MatchTimeout);

    // A line whose value is a flow mapping (a map written inline in braces), optionally as a list item, after a key or in a flow list.
    private static readonly Regex FlowStart = new(
        @"^\s*(?:-\s+)?(?:(?:""[^""]{0,200}""|'[^']{0,200}'|[A-Za-z0-9_.\-]+)\s*:\s*)?(?:\[\s*)?\{",
        RegexOptions.CultureInvariant, MatchTimeout);

    // A `uses` key inside a flow mapping, after `{` or `,`; the value runs to the next `,`, `}` or `]`.
    private static readonly Regex FlowUsesKey = new(
        @"[{,]\s*(?:uses|""uses""|'uses')\s*:(?<value>[^,}\]]*)",
        RegexOptions.CultureInvariant, MatchTimeout);

    // A value the check can read: an optional anchor (&name), then reference characters only, optionally quoted, then an optional comment.
    private static readonly Regex ReadableValue = new(
        @"^\s*(?:&[A-Za-z0-9_.\-]{1,100}\s+)?(?<q>[""']?)(?<ref>[A-Za-z0-9_.\-/@:+]{1,200})\k<q>\s*(?:#.*)?$",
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

    /// <summary>The note written when the pull request changes the lockfile and the versions on the base commit and in the pull request are both used.</summary>
    public const string LockfileFromBaseNote = "The lockfile is changed in this pull request, so it is not trusted on its own; a workflow was skipped only when both the version on the base commit and the version in this pull request name it.";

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
        return ToFindings(UsesInScope(context, repoRoot), locked, allowed, config.Severity, context.Limits);
    }

    /// <summary>A <c>uses</c> value found in a file, with the line it is reported on.</summary>
    private readonly record struct UsesAt(string File, int Line, UsesValue Uses);

    /// <summary>
    /// The <c>uses</c> values on the added lines of the workflow and composite action files of the change, or in each such changed file whole
    /// when there is no diff. A file whose diff the parser could not follow is read whole, so a reference is never dropped without a finding.
    /// Each file is read as YAML at head (<see cref="WorkflowUsesReader"/>), so the key is found however it is written; when the file cannot be
    /// used, its lines are read as text instead (<see cref="ReadAllUses"/>, <see cref="IsUnreadableInText"/>, <see cref="NoteTextFallback"/>), leaving out the lines inside a block scalar (the text of
    /// <c>run: |</c> or <c>run: &gt;</c>), because they are script text, not keys.
    /// </summary>
    private static List<UsesAt> UsesInScope(ReviewContext context, string repoRoot)
    {
        var found = new List<UsesAt>();
        if (string.IsNullOrEmpty(context.UnifiedDiff))
        {
            foreach (var file in context.ChangedFiles.Where(IsActionFile))
                AddWholeFile(repoRoot, file, context, found);
            return found;
        }
        var added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff);
        foreach (var file in added.Order.Where(IsActionFile))
            AddAddedLines(repoRoot, file, added.ByFile[file].Select(l => (l.Number, l.Text)).ToList(), context, found);
        foreach (var file in added.UnparsedFiles.Where(IsActionFile))
            AddWholeFile(repoRoot, file, context, found);
        return found;
    }

    // The uses values of the added lines: from the YAML of the file at head when it parses, otherwise from the text of the added lines.
    private static void AddAddedLines(string repoRoot, string file, List<(int Number, string Text)> fileLines, ReviewContext context, List<UsesAt> found)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        context.ReadSkips.Record(read.Status, file);
        var pairs = read.Status == SafeReadStatus.Ok ? WorkflowUsesReader.Read(read.Text) : null;
        if (pairs != null)
        {
            // A pair is checked when any added line is in its key's lines or its value's lines, so a change to the second line of a
            // multi-line value (`uses: >-` with the reference below it) is not missed.
            var addedNumbers = fileLines.Select(l => l.Number).ToList();
            found.AddRange(pairs.Where(p => addedNumbers.Exists(p.Covers))
                .Select(p => new UsesAt(file, p.KeyLine, p.Uses)));
            return;
        }
        var inBlocks = BlockScalarLines(read.Status == SafeReadStatus.Ok ? NumberedLines(read.Text) : fileLines);
        AddTextLines(file, fileLines.Where(l => !inBlocks.Contains(l.Number)), found);
        NoteTextFallback(file, read, fileLines.Count == 0 ? 0 : fileLines.Min(l => l.Number), context.Limits, found);
    }

    // Each line's uses values as text, and an unreadable value for a line with a form the text reader cannot follow (see IsUnreadableInText).
    private static void AddTextLines(string file, IEnumerable<(int Number, string Text)> lines, List<UsesAt> found)
    {
        foreach (var (number, text) in lines)
        {
            var clean = TextNormaliser.StripInvisibleCharacters(text);
            found.AddRange(ReadAllUses(clean).Select(u => new UsesAt(file, number, u)));
            if (IsUnreadableInText(clean))
                found.Add(new UsesAt(file, number, UnreadableValue));
        }
    }

    /// <summary>Why a file was read as text rather than as YAML, and whether the whole file is then reported as unreadable.</summary>
    private sealed record TextFallbackReason(string Because, bool ReportFile);

    /// <summary>
    /// Why the YAML reader was not used for a file it could not read: null for a missing file (only the diff's lines exist), not well-formed
    /// YAML (GitHub cannot run it either, so the text pass is enough), and otherwise a reason whose whole file is reported as unreadable: a file
    /// over the YAML complexity budget (<see cref="PolicyYamlBudget"/>), over the size cap, or not safe to read.
    /// </summary>
    private static TextFallbackReason? FallbackReason(SafeReadResult read) => read.Status switch
    {
        SafeReadStatus.Missing => null,
        SafeReadStatus.Ok when IsOverYamlBudget(read.Text) =>
            new($"its YAML anchors and aliases are too complex to expand (they {PolicyYamlBudget.Reason})", true),
        SafeReadStatus.Ok => new("it is not well-formed YAML", false),
        SafeReadStatus.TooLarge => new($"it is larger than {SafeReadLimits.MaxFileBytes / (1024 * 1024)} MiB (mebibytes), the most the check reads", true),
        _ => new("it could not be read safely (a symbolic link, not a regular file, or outside the repository)", true),
    };

    // True when well-formed YAML is over the budget; a file that is not well-formed (the parser may throw for it) is not.
    private static bool IsOverYamlBudget(string yaml)
    {
        try
        {
            return PolicyYamlBudget.IsTooComplex(yaml);
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// For a file read as text rather than as YAML: one Analysis limits entry that names the file and says why, and, unless the file is
    /// not well-formed YAML, one <see cref="UnreadableId"/> finding on <paramref name="firstLine"/>, so a file a pull request makes too large
    /// or too complex for the YAML reader cannot bring in an unpinned reference without a finding. Nothing for a missing file.
    /// </summary>
    private static void NoteTextFallback(string file, SafeReadResult read, int firstLine, AnalysisLimits limits, List<UsesAt> found)
    {
        if (firstLine <= 0 || FallbackReason(read) is not { } reason)
            return;
        limits.Record(RuleName, AnalysisLimitKinds.Skip, TextFallbackNote(file, reason.Because));
        if (reason.ReportFile)
            found.Add(new UsesAt(file, firstLine, UnreadableFileValue));
    }

    /// <summary>The Analysis limits note for a file read as text rather than as YAML.</summary>
    internal static string TextFallbackNote(string file, string because) =>
        $"{file} was read as text, not as YAML, because {because}. Some ways of writing a uses: reference (an alias, a merge key, a map spread over lines) cannot be followed as text, so they are reported as unreadable.";

    // A double- or single-quoted string, and a comment (a # at the start or after a space), removed before the text rules look for YAML syntax.
    private static readonly Regex QuotedText = new(@"""(?:[^""\\]|\\.)*""|'(?:[^']|'')*'", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex CommentText = new(@"(?:^|\s)#.*$", RegexOptions.CultureInvariant, MatchTimeout);

    // An alias (*name) at the start, after a space or after [ { or ,; a merge key (<<:); a flow continuation line that starts with a comma.
    private static readonly Regex AliasOrMerge = new(@"(?:^|[\s\[{,])(?:\*[^\s\[\]{},]|<<\s*:)", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex FlowContinuation = new(@"^\s*,", RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// True for a line the text reader cannot follow, so it is reported as unreadable when a file is read as text: an alias (<c>*name</c>,
    /// outside quotes and comments), which can bring in a whole step with its <c>uses</c> key from another line; a merge key (<c>&lt;&lt;:</c>),
    /// which copies in the keys of another map; and a line that starts with a comma, the rest of a flow mapping from the line before, when it
    /// holds <c>uses</c>, a tag (<c>!</c>), an explicit key (<c>?</c>) or an escape (<c>\</c>).
    /// </summary>
    internal static bool IsUnreadableInText(string line)
    {
        try
        {
            if (FlowContinuation.IsMatch(line) && line.IndexOfAny(['!', '?', '\\']) >= 0)
                return true;
            if (FlowContinuation.IsMatch(line) && line.Contains("uses", StringComparison.Ordinal))
                return true;
            var bare = CommentText.Replace(QuotedText.Replace(line, "''"), "");
            return AliasOrMerge.IsMatch(bare);
        }
        catch (RegexMatchTimeoutException)
        {
            return line.Contains('*') || line.Contains("<<", StringComparison.Ordinal) || line.Contains("uses", StringComparison.Ordinal);
        }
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
            // A `uses` key is never a block opener: its value is reported as unreadable instead, so its next lines are not hidden.
            return match.Success && !IsUsesKey(match.Groups["key"].Value) ? match.Groups["key"].Index : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static bool IsUsesKey(string key) => key.Trim('"', '\'') == "uses";

    private static int Indent(string text) => text.Length - text.TrimStart(' ', '\t').Length;

    private static List<(int Number, string Text)> NumberedLines(string text) =>
        text.Split('\n').Select((t, i) => (i + 1, t.TrimEnd('\r'))).ToList();

    /// <summary>
    /// One finding per line with an unpinned reference or unreadable <c>uses</c> value (the first such value of the line), at most
    /// <see cref="MaxFindings"/>; the rest are counted in one Analysis limits entry. In a workflow file that the lockfile names, only remote
    /// reusable workflow calls, <c>docker://</c> images and unreadable values are reported, because the lockfile pins neither of the first two
    /// and cannot vouch for a value the check cannot read.
    /// </summary>
    private static List<Finding> ToFindings(List<UsesAt> found, IReadOnlySet<string> locked,
        IReadOnlySet<string> allowed, Severity severity, AnalysisLimits limits)
    {
        var findings = new List<Finding>();
        var reported = new HashSet<(string, int)>();
        var over = 0;
        foreach (var (file, line, uses) in found)
        {
            if (reported.Contains((file, line)))
                continue;
            var finding = FindingFor(file, line, uses, locked, allowed, severity);
            if (finding == null)
                continue;
            reported.Add((file, line));
            if (findings.Count < MaxFindings)
                findings.Add(finding);
            else
                over++;
        }
        if (over > 0)
            limits.Record(RuleName, AnalysisLimitKinds.Cap,
                $"More than {MaxFindings} unpinned action references; {over} more were not reported.", over);
        return findings;
    }

    private static Finding? FindingFor(string file, int line, UsesValue uses, IReadOnlySet<string> locked, IReadOnlySet<string> allowed, Severity severity)
    {
        if (uses.Kind == UsesKind.Unreadable)
            return CreateUnreadableFinding(severity, file, line);
        if (uses.Kind == UsesKind.UnreadableFile)
            return CreateUnreadableFileFinding(severity, file, line);
        var reference = uses.Kind == UsesKind.Readable ? Unpinned(uses.Reference, allowed) : null;
        if (reference == null || (IsLockedWorkflow(file, locked) && !CheckedEvenWhenLocked(reference)))
            return null;
        return CreateFinding(severity, reference, file, line);
    }

    /// <summary>
    /// True for a reference that the lockfile does not pin, so it is checked even in a workflow file the lockfile names: a call to a reusable
    /// workflow in another repository, or a <c>docker://</c> image (the lockfile records action commits, and an image has no commit).
    /// </summary>
    public static bool CheckedEvenWhenLocked(string reference) =>
        IsReusableWorkflowCall(reference) || IsDockerImage(reference);

    private static bool IsDockerImage(string reference) => reference.StartsWith("docker://", StringComparison.OrdinalIgnoreCase);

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
    /// in the checkout is not trusted on its own: a workflow is skipped only when both the version on the base commit and the version in
    /// the checkout name it. A workflow the pull request takes out of the lockfile, or a lockfile it deletes, renames or makes unreadable,
    /// skips nothing, because the runner pins only what the lockfile at head names. When the base version cannot be read (no base commit,
    /// no lockfile on the base, or one that cannot be parsed) nothing is skipped. Either way one Analysis limits entry says so.
    /// </summary>
    private IReadOnlySet<string> TrustedLockedWorkflows(ReviewContext context, string repoRoot)
    {
        if (!LockfileChangedInPullRequest(context))
            return LockedWorkflows(repoRoot, context.Limits);
        var fromBase = _baseReaderFactory(context)?.Read(LockfilePath);
        if (fromBase is { Status: BaseFileStatus.Read, Content: { } text } && ParseLockfileWorkflows(text) is { } names)
        {
            context.Limits.Record(LockfileArea, AnalysisLimitKinds.Skip, LockfileFromBaseNote);
            var atHead = SafeFileReader.ReadText(repoRoot, LockfilePath);
            var headNames = atHead.Status == SafeReadStatus.Ok ? ParseLockfileWorkflows(atHead.Text) : null;
            if (headNames == null)
                return new HashSet<string>(StringComparer.Ordinal);
            names.IntersectWith(headNames);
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

    /// <summary>How a line's <c>uses</c> key, if any, reads.</summary>
    internal enum UsesKind
    {
        /// <summary>The line has no <c>uses</c> key (or is a comment).</summary>
        None,
        /// <summary>The value is a reference the check can read on this line.</summary>
        Readable,
        /// <summary>The line has a <c>uses</c> key whose value the check cannot read on this line.</summary>
        Unreadable,
        /// <summary>The file could not be read as YAML (too large or too complex), so its <c>uses</c> references could not all be checked.</summary>
        UnreadableFile,
    }

    /// <summary>What a line's <c>uses</c> key holds: its kind and, when readable, the reference.</summary>
    internal readonly record struct UsesValue(UsesKind Kind, string Reference);

    private static readonly UsesValue UnreadableValue = new(UsesKind.Unreadable, "");

    private static readonly UsesValue UnreadableFileValue = new(UsesKind.UnreadableFile, "");

    /// <summary>
    /// What the first <c>uses</c> key of a line holds, or the first unreadable one when the line has several (see <see cref="ReadAllUses"/>).
    /// </summary>
    internal static UsesValue ReadUses(string line)
    {
        var all = ReadAllUses(line);
        return all.FirstOrDefault(u => u.Kind == UsesKind.Unreadable, all.FirstOrDefault(new UsesValue(UsesKind.None, "")));
    }

    /// <summary>
    /// Reads the <c>uses</c> keys of a line as text, for a file that cannot be read or parsed as YAML: block style (<c>uses:</c>, <c>"uses":</c>
    /// or <c>'uses':</c>, optionally as a list item), or every one inside the flow mappings of the line (<c>- { uses: owner/action@v1 }</c>, or
    /// <c>steps: [ {uses: a@v1}, {uses: b@v1} ]</c>). A value is readable when it is reference characters only, optionally quoted, after an
    /// optional anchor (<c>&amp;name</c>), with an optional comment. Anything else (an empty value, a block scalar, an alias, an expression, a
    /// tag, a reference over <see cref="MaxReferenceLength"/> characters) is unreadable, so it is reported rather than passed. A key the text
    /// reader cannot resolve (a tag such as <c>!!str uses:</c>, an explicit key <c>? uses</c>, an alias key <c>*k :</c>, or a double-quoted key
    /// with an escape such as <c>"u\x73es":</c>) could be a <c>uses</c> key, so the line is unreadable too.
    /// </summary>
    internal static IReadOnlyList<UsesValue> ReadAllUses(string line)
    {
        try
        {
            if (UnreadableKey.IsMatch(line))
                return [UnreadableValue];
            var block = UsesKey.Match(line);
            if (block.Success)
                return [Classify(block.Groups["value"].Value)];
            if (!FlowStart.IsMatch(line))
                return [];
            if (UnreadableFlowKey.IsMatch(line))
                return [UnreadableValue];
            return FlowUsesKey.Matches(line).Select(m => Classify(m.Groups["value"].Value)).ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            return line.Contains("uses", StringComparison.Ordinal) ? [UnreadableValue] : [];
        }
    }

    private static UsesValue Classify(string value)
    {
        var match = ReadableValue.Match(value);
        return match.Success ? new UsesValue(UsesKind.Readable, match.Groups["ref"].Value) : UnreadableValue;
    }

    /// <summary>
    /// The reference on a <c>uses</c> line when it is readable and not pinned, otherwise null. Null too for a line without a <c>uses</c> key, a
    /// comment, a local action, an action of an allowed owner and a value the check cannot read (which <see cref="ReadUses"/> reports apart).
    /// </summary>
    public static string? UnpinnedReference(string line, IReadOnlySet<string> allowedOwners)
    {
        var uses = ReadUses(line);
        return uses.Kind == UsesKind.Readable ? Unpinned(uses.Reference, allowedOwners) : null;
    }

    private static string? Unpinned(string reference, IReadOnlySet<string> allowedOwners)
    {
        if (reference.StartsWith("./", StringComparison.Ordinal) || reference.StartsWith("../", StringComparison.Ordinal))
            return null;
        if (IsDockerImage(reference))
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

    private static void AddWholeFile(string repoRoot, string file, ReviewContext context, List<UsesAt> found)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        context.ReadSkips.Record(read.Status, file);
        if (read.Status == SafeReadStatus.Ok && WorkflowUsesReader.Read(read.Text) is { } pairs)
        {
            found.AddRange(pairs.Select(p => new UsesAt(file, p.KeyLine, p.Uses)));
            return;
        }
        if (read.Status == SafeReadStatus.Ok)
        {
            var numbered = NumberedLines(read.Text);
            var inBlocks = BlockScalarLines(numbered);
            AddTextLines(file, numbered.Where(l => !inBlocks.Contains(l.Number)), found);
        }
        NoteTextFallback(file, read, 1, context.Limits, found);
    }

    // The value is not echoed: it is not a readable reference, so it may hold any characters.
    private static Finding CreateUnreadableFinding(Severity severity, string file, int line) => new()
    {
        Id = UnreadableId,
        Severity = severity,
        Rule = RuleName,
        Message = "This uses: value cannot be read on its line (for example a multi-line value, a value on the next line, an alias or an expression), so it cannot be checked for a pinned commit.",
        File = file,
        Line = line,
        Category = "Security",
        Suggestion = "Write the uses: reference on one line, as owner/repo@<full commit SHA>, so it can be checked, for example 'uses: owner/action@<sha> # v1.2.3'.",
        Confidence = 0.9
    };

    /// <summary>The message of the one finding for a file that could not be read as YAML because it is too large or too complex.</summary>
    public const string UnreadableFileMessage = "This file could not be read as YAML (too large or too complex), so its uses: references could not all be checked.";

    private static Finding CreateUnreadableFileFinding(Severity severity, string file, int line) => CreateUnreadableFinding(severity, file, line) with
    {
        Message = UnreadableFileMessage,
        Suggestion = "Keep the file under the size cap and its YAML anchors and aliases simple, so every uses: reference can be read and checked.",
    };

    // The reference holds only letters, digits and . _ - / @ : + (the pattern allows nothing else), so it is safe to show.
    private static Finding CreateFinding(Severity severity, string reference, string file, int line)
    {
        var docker = IsDockerImage(reference);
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
