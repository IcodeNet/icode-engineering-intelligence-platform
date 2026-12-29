// The packages a pull request adds, removes or changes in the lockfiles it changes, checked against licence and package lists in policy.

using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.DependencyReview;

namespace ReviewHost.Skills;

/// <summary>
/// Compares each lockfile the pull request changes (npm <c>package-lock.json</c>, NuGet <c>packages.lock.json</c>, pip <c>requirements*.txt</c>,
/// <c>poetry.lock</c> and <c>uv.lock</c>) as it is on the base commit (read through <see cref="IBaseCommitReader"/>) with the version in the checkout,
/// and lists the packages added, removed and changed in one Info finding per lockfile. The added and changed packages are checked against
/// <c>dependencyReview.deniedPackages</c>, <c>deniedLicences</c> and <c>allowedLicences</c>. Licences come only from the lockfile, and a licence the
/// lockfile does not give is unknown: nothing is guessed and nothing is fetched. A lockfile that cannot be read safely (outside the checkout, a
/// symbolic link, over <see cref="MaxLockfileBytes"/>, not well-formed) is noted under Analysis limits and skipped. Off by default
/// (<c>dependencyReview.enabled</c>).
/// </summary>
public sealed class DependencyReviewSkill : IReviewSkill
{
    /// <summary>The rule of every finding of this check, and the Analysis limits area of its notes.</summary>
    public const string RuleName = "DependencyReview";

    /// <summary>The Info finding, one per changed lockfile, that lists the packages added, removed and changed.</summary>
    public const string ChangesId = "DependencyReview-Changes";

    /// <summary>A package on <c>deniedPackages</c> is added or changed.</summary>
    public const string DeniedPackageId = "DependencyReview-DeniedPackage";

    /// <summary>An added or changed package has a licence on <c>deniedLicences</c>.</summary>
    public const string DeniedLicenceId = "DependencyReview-DeniedLicence";

    /// <summary>An added or changed package has a licence that is not on <c>allowedLicences</c>.</summary>
    public const string LicenceNotAllowedId = "DependencyReview-LicenceNotAllowed";

    /// <summary>One finding per lockfile that lists the added or changed packages whose licence is not known, when <c>allowedLicences</c> is set.</summary>
    public const string UnknownLicenceId = "DependencyReview-UnknownLicence";

    /// <summary>
    /// Largest lockfile read, at the base commit and in the checkout, in bytes. The npm lockfile of a large monorepo runs to 10 or 15 MB, so
    /// 20 MiB reads real files while bounding the memory one file can take. This is larger than the 2 MB cap of files the other checks read,
    /// because a lockfile is machine-written and often large.
    /// </summary>
    public const long MaxLockfileBytes = 20L * 1024 * 1024;

    /// <summary>Most lockfiles read per run; the rest are counted under Analysis limits. A monorepo can hold one per package, and each can be large.</summary>
    public const int MaxLockfiles = 50;

    /// <summary>Most findings per run for denied or not-allowed packages; the rest are counted under Analysis limits, so one large change cannot flood the comment.</summary>
    public const int MaxPackageFindings = 100;

    /// <summary>Packages named per group (added, removed, changed, unknown licence) in one message; the rest are counted, so a message stays readable.</summary>
    public const int MaxListedPerGroup = 20;

    private readonly Func<ReviewContext, IBaseCommitReader> _baseReaderFactory;

    public DependencyReviewSkill()
        : this(null)
    {
    }

    /// <summary>A skill that reads the base commit through <paramref name="baseReaderFactory"/> (tests); null gives <see cref="GitBaseCommitReader"/>.</summary>
    internal DependencyReviewSkill(Func<ReviewContext, IBaseCommitReader>? baseReaderFactory) =>
        _baseReaderFactory = baseReaderFactory ?? (context => new GitBaseCommitReader(context.RepoRoot, context.BaseSha, MaxLockfileBytes));

    public string Name => RuleName;
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) => !string.IsNullOrEmpty(context.PolicyPath);

    /// <summary>
    /// How a package differs between the base commit and the pull request. <see cref="LicenceChanged"/> is a package whose versions are the same on
    /// both sides but whose licences differ, so a licence swapped in place is listed and checked like a new version.
    /// </summary>
    internal enum ChangeKind { Added, Removed, Upgraded, Downgraded, Changed, LicenceChanged }

    /// <summary>
    /// One package name in a lockfile. A name can appear more than once (for example nested npm copies), so <see cref="Versions"/> holds every version
    /// and <see cref="Licences"/> every distinct licence given, each item of npm's old list form on its own (see <see cref="LockedPackage.Licences"/>);
    /// <see cref="Licence"/> is the first licence given as one text, or null when no copy gives one.
    /// </summary>
    internal sealed record PackageState(string Name, SortedSet<string> Versions, string? Licence, int? Line)
    {
        /// <summary>Every distinct licence that a copy of the package gives, so a copy under a denied licence is not hidden by another copy.</summary>
        public SortedSet<string> Licences { get; init; } = Licence == null ? new(StringComparer.Ordinal) : new([Licence], StringComparer.Ordinal);

        /// <summary>True when at least one copy of the package gives no licence, so that copy is reported as unknown, not hidden by a sibling.</summary>
        public bool AnyCopyWithoutLicence { get; set; } = Licence == null;
    }

    /// <summary>One difference between the two versions of a lockfile.</summary>
    internal sealed record PackageChange(ChangeKind Kind, PackageState? Base, PackageState? Head)
    {
        public PackageState Current => Head ?? Base!;
    }

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadDependencyReview(context.PolicyPath);
        if (!config.Enabled)
            return [];

        var lockfiles = ChangedLockfiles(context, config);
        if (lockfiles.Count == 0)
            return [];
        if (lockfiles.Count > MaxLockfiles)
        {
            Note(context, AnalysisLimitKinds.Cap, $"The pull request changes {lockfiles.Count} lockfiles; only the first {MaxLockfiles} were read.", lockfiles.Count - MaxLockfiles);
            lockfiles = lockfiles.Take(MaxLockfiles).ToList();
        }

        var findings = new List<Finding>();
        var packageFindings = new List<Finding>();
        var run = new LockfileRun(context, config, _baseReaderFactory(context), NewFilesInDiff(context.FullUnifiedDiff),
            new LicencePolicy(config.AllowedLicences, config.DeniedLicences), DeniedPackageList.Parse(config.DeniedPackages), findings, packageFindings);
        foreach (var (path, kind) in lockfiles)
            ReviewLockfile(run, path, kind);

        if (packageFindings.Count > MaxPackageFindings)
        {
            Note(context, AnalysisLimitKinds.Cap, $"{packageFindings.Count} packages were denied or not allowed; only the first {MaxPackageFindings} are reported.", packageFindings.Count - MaxPackageFindings);
            packageFindings = packageFindings.Take(MaxPackageFindings).ToList();
        }
        findings.AddRange(packageFindings);
        return findings;
    }

    /// <summary>
    /// The lockfiles the pull request adds, changes, renames or deletes, sorted by path. Read from every path the pull request touches, before
    /// <c>paths.exclude</c> (lockfiles are often excluded from the other checks because they are noisy, and that must not hide a new dependency),
    /// and without the lockfiles that <c>dependencyReview.exclude</c> names.
    /// </summary>
    internal static List<(string Path, LockfileKind Kind)> ChangedLockfiles(ReviewContext context, DependencyReviewConfig config)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in (context.PullRequestPaths ?? []).Concat(context.AllChangedFiles))
        {
            // The path as git writes it: a backslash is part of a name, so src\lib/package-lock.json is never read as src/lib/package-lock.json.
            var path = raw.TrimStart('/');
            if (path.Length > 0)
                paths.Add(path);
        }
        var result = new List<(string, LockfileKind)>();
        foreach (var path in paths)
        {
            if (DependencyLockfiles.KindOf(path) is { } kind && !PathExclusion.IsExcluded(config.Exclude, path))
                result.Add((path, kind));
        }
        return result;
    }

    /// <summary>The paths the diff marks as new files (<c>new file mode</c>), whose base version is empty even when the base commit is not in the checkout.</summary>
    internal static HashSet<string> NewFilesInDiff(string? diff)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(diff))
            return result;
        var isNew = false;
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                isNew = false;
            else if (line.StartsWith("new file mode", StringComparison.Ordinal))
                isNew = true;
            else if (isNew && line.StartsWith("+++ ", StringComparison.Ordinal) && GitQuotedPath.HeaderPath(line[4..], "b/") is { } path)
                result.Add(path);
        }
        return result;
    }

    /// <summary>The values every lockfile of one run shares: the context, the policy, the base commit reader and the finding lists that collect the results.</summary>
    private sealed record LockfileRun(ReviewContext Context, DependencyReviewConfig Config, IBaseCommitReader Reader, HashSet<string> NewFiles,
        LicencePolicy Licences, DeniedPackageList Denied, List<Finding> Findings, List<Finding> PackageFindings);

    /// <summary>One lockfile being reviewed: its path, its kind, the path as shown in messages, the name a person uses for its kind, and its ecosystem.</summary>
    private sealed record LockfileUnderReview(string Path, LockfileKind Kind, string Shown, string Described, PackageEcosystem Ecosystem);

    /// <summary>The base version of a lockfile: <see cref="Known"/> is false when it could not be read, and <see cref="Text"/> is null when there is none.</summary>
    private readonly record struct BaseVersion(bool Known, string? Text);

    // Reads the head and base versions of one lockfile, lists the changes and checks the added and changed packages against the lists.
    private static void ReviewLockfile(LockfileRun run, string path, LockfileKind kind)
    {
        var file = new LockfileUnderReview(path, kind, PolicyLoader.SanitiseForMessage(path), DependencyLockfiles.Describe(kind), DependencyLockfiles.EcosystemOf(kind));
        if (!TryReadHead(run.Context, file, out var headText))
            return;
        var baseVersion = ReadBase(run, file);
        if (headText == null && !baseVersion.Known)
            return; // deleted, and the base cannot be read: nothing to list and nothing added

        var head = headText == null ? new Dictionary<string, PackageState>() : ReadPackages(run.Context, kind, headText, file.Shown, file.Described, "the pull request's version");
        if (head == null)
            return;
        var toCheck = PackagesToCheck(run, file, head, baseVersion);
        if (toCheck != null)
            CheckPackages(run, file, toCheck);
    }

    // The pull request's version, from the checkout: true with null text when the file is missing (deleted), false when it is not read.
    private static bool TryReadHead(ReviewContext context, LockfileUnderReview file, out string? headText)
    {
        headText = null;
        var headStatus = SafeFileReader.Check(context.RepoRoot, file.Path, out var fullPath, MaxLockfileBytes);
        if (headStatus == SafeReadStatus.Missing)
            return true;
        if (headStatus != SafeReadStatus.Ok)
        {
            Note(context, AnalysisLimitKinds.Skip, $"The {file.Described} '{file.Shown}' was not read ({DescribeStatus(headStatus)}), so its packages were not reviewed.");
            return false;
        }
        SafeReadStatus opened;
        try
        {
            opened = ReadOpened(fullPath, out headText);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            opened = SafeReadStatus.Missing;
        }
        if (opened == SafeReadStatus.Ok)
            return true;
        // A read error and a file gone between the check and the open both get the could-not-be-read note.
        var reason = opened == SafeReadStatus.Missing ? "could not be read" : $"was not read ({DescribeStatus(opened)})";
        Note(context, AnalysisLimitKinds.Skip, $"The {file.Described} '{file.Shown}' {reason}, so its packages were not reviewed.");
        return false;
    }

    /// <summary>
    /// Reads a lockfile that <see cref="SafeFileReader.Check"/> accepted, through <see cref="SafeFileReader.OpenForRead"/>, so a named pipe,
    /// socket, device or symbolic link put in place after the check is refused without waiting. The text is null unless the status is
    /// <see cref="SafeReadStatus.Ok"/>; a regular file is read as <c>File.ReadAllText</c> reads it (UTF-8, or the encoding its byte order mark names).
    /// </summary>
    internal static SafeReadStatus ReadOpened(string fullPath, out string? text)
    {
        text = null;
        using var stream = SafeFileReader.OpenForRead(fullPath, out var status);
        if (stream == null)
            return status;
        using var reader = new StreamReader(stream);
        text = reader.ReadToEnd();
        return SafeReadStatus.Ok;
    }

    // The version on the base commit, with a note under Analysis limits when it cannot be read.
    private static BaseVersion ReadBase(LockfileRun run, LockfileUnderReview file)
    {
        var baseRead = run.Reader.Read(file.Path);
        switch (baseRead.Status)
        {
            case BaseFileStatus.Read:
                return new BaseVersion(true, baseRead.Content);
            case BaseFileStatus.NotFound:
                return new BaseVersion(true, null);
            case BaseFileStatus.BaseUnavailable when run.NewFiles.Contains(file.Path):
                return new BaseVersion(true, null);
            case BaseFileStatus.Refused:
                Note(run.Context, AnalysisLimitKinds.Skip, $"The base version of '{file.Shown}' was not read, because EIP does not read a file at this path from git ({Show(baseRead.RefusalReason ?? "the path is not safe to read")}), so the changes could not be listed; every package in the pull request's version was checked against the lists.");
                return new BaseVersion(false, null);
            case BaseFileStatus.TooLarge:
                Note(run.Context, AnalysisLimitKinds.Skip, $"The base version of '{file.Shown}' is over the {MaxLockfileBytes / (1024 * 1024)} MiB size cap, so the changes could not be listed; every package in the pull request's version was checked against the lists.");
                return new BaseVersion(false, null);
            default:
                Note(run.Context, AnalysisLimitKinds.Skip, $"The base version of '{file.Shown}' could not be read ({GitBaseCommitReader.BaseUnavailableReason}: the base commit is not in the checkout, or git did not answer within its time limit), so the changes could not be listed; every package in the pull request's version was checked against the lists. Fetch the base commit, for example with fetch-depth: 0 in the checkout step.");
                return new BaseVersion(false, null);
        }
    }

    // The packages to check: the added and changed ones when the base version is read (with the changes finding added), every package in the
    // pull request's version when it is not, or null when nothing changed.
    private static List<PackageState>? PackagesToCheck(LockfileRun run, LockfileUnderReview file, Dictionary<string, PackageState> head, BaseVersion baseVersion)
    {
        var baseline = ReadBaseline(run.Context, file, baseVersion);
        if (baseline == null)
            return head.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
        var changes = Compare(baseline, head);
        if (changes.Count == 0)
            return null;
        run.Findings.Add(ChangesFinding(file.Path, file.Shown, file.Described, changes));
        return changes.Where(c => c.Head != null).Select(c => c.Head!).ToList();
    }

    // The base version's packages (none for a new file), or null when the base version is not known or cannot be read.
    private static Dictionary<string, PackageState>? ReadBaseline(ReviewContext context, LockfileUnderReview file, BaseVersion baseVersion)
    {
        if (!baseVersion.Known)
            return null;
        if (baseVersion.Text == null)
            return new Dictionary<string, PackageState>();
        var baseline = ReadPackages(context, file.Kind, baseVersion.Text, file.Shown, file.Described, "the base version");
        if (baseline == null)
            Note(context, AnalysisLimitKinds.Skip, $"The changes in '{file.Shown}' could not be listed; every package in the pull request's version was checked against the lists.");
        return baseline;
    }

    // Checks each package against the denied package list and the licence lists, and adds one finding for the packages whose licence is unknown.
    private static void CheckPackages(LockfileRun run, LockfileUnderReview file, List<PackageState> toCheck)
    {
        var unknown = new List<PackageState>();
        foreach (var package in toCheck)
        {
            if (run.Denied.Matches(file.Ecosystem, package.Name))
            {
                run.PackageFindings.Add(PackageFinding(DeniedPackageId, run.Config.Severity, "Security", file.Path, package,
                    $"The package '{Show(package.Name)}' ({ShowVersions(package)}) is on the denied package list of the policy (dependencyReview.deniedPackages).",
                    "Remove the package, or use an approved alternative."));
                continue;
            }
            var (verdict, licence) = WorstLicence(run.Licences, package);
            if (LicenceFinding(run.Config.Severity, file.Path, package, verdict, licence) is { } finding)
                run.PackageFindings.Add(finding);
            else if ((verdict is LicenceVerdict.Unknown or LicenceVerdict.Unreadable) && run.Licences.HasAllowedList)
                unknown.Add(package);
        }
        if (unknown.Count > 0)
            run.Findings.Add(UnknownLicenceFinding(file.Path, file.Shown, file.Described, unknown, run.Config.UnknownLicenceSeverity));
    }

    // The finding for a package whose licence is denied or not on the allowed list, or null for any other verdict.
    private static Finding? LicenceFinding(Severity severity, string path, PackageState package, LicenceVerdict verdict, string? licence) => verdict switch
    {
        LicenceVerdict.Denied => PackageFinding(DeniedLicenceId, severity, "Governance", path, package,
            $"The package '{Show(package.Name)}' ({ShowVersions(package)}) has the licence '{Show(licence)}', which the policy denies (dependencyReview.deniedLicences).",
            "Remove the package or use one under an allowed licence; if the use is approved, record the decision and suppress this finding."),
        LicenceVerdict.NotAllowed when LicencePolicy.IsUnlicensed(licence) => PackageFinding(LicenceNotAllowedId, severity, "Governance", path, package,
            $"The package '{Show(package.Name)}' ({ShowVersions(package)}) gives '{LicencePolicy.Unlicensed}', npm's word for a package whose owner grants no licence to use it, so it is not allowed unless the allowed licence list of the policy (dependencyReview.allowedLicences) names {LicencePolicy.Unlicensed}.",
            UnlicensedSuggestion),
        LicenceVerdict.NotAllowed => PackageFinding(LicenceNotAllowedId, severity, "Governance", path, package,
            $"The package '{Show(package.Name)}' ({ShowVersions(package)}) has the licence '{Show(licence)}', which is not on the allowed licence list of the policy (dependencyReview.allowedLicences).",
            "Use a package under an allowed licence, or add the licence to dependencyReview.allowedLicences once it is approved."),
        _ => null,
    };

    /// <summary>
    /// What to do about a package marked <see cref="LicencePolicy.Unlicensed"/>. An allowed list allows only the licences it names, so adding
    /// <c>UNLICENSED</c> alone to a policy with only <c>deniedLicences</c> would make every other licence, such as MIT, not allowed.
    /// </summary>
    internal const string UnlicensedSuggestion =
        "Check that the package is your own or that you have written permission to use it. If so, either add UNLICENSED to dependencyReview.allowedLicences "
        + "together with every other licence you approve (an allowed list allows only the licences it names, so UNLICENSED alone would make every other "
        + "licence, such as MIT, not allowed), or add a policy suppression with rule DependencyReview, a file glob for this lockfile, a reason and a short "
        + "expiry; while it is active, that suppression hides every dependency review finding in the lockfile.";

    /// <summary>
    /// The worst verdict over every licence that a copy of <paramref name="package"/> gives, and the licence that gave it.
    /// From worst to best: denied, not on the allowed list, unknown or unreadable, allowed.
    /// </summary>
    internal static (LicenceVerdict Verdict, string? Licence) WorstLicence(LicencePolicy licences, PackageState package)
    {
        if (package.Licences.Count == 0)
            return (licences.Check(null), null);
        (LicenceVerdict Verdict, string? Licence)? worst = package.AnyCopyWithoutLicence ? (licences.Check(null), null) : null;
        foreach (var licence in package.Licences)
        {
            var verdict = licences.Check(licence);
            if (worst == null || Badness(verdict) > Badness(worst.Value.Verdict))
                worst = (verdict, licence);
        }
        return worst!.Value;
    }

    private static int Badness(LicenceVerdict verdict) => verdict switch
    {
        LicenceVerdict.Denied => 3,
        LicenceVerdict.NotAllowed => 2,
        LicenceVerdict.Unknown or LicenceVerdict.Unreadable => 1,
        _ => 0,
    };

    private static Dictionary<string, PackageState>? ReadPackages(ReviewContext context, LockfileKind kind, string text, string shown, string described, string which)
    {
        var read = DependencyLockfiles.Read(kind, text);
        if (!read.Ok)
        {
            Note(context, AnalysisLimitKinds.Skip, $"{Capitalise(which)} of the {described} '{shown}' could not be read ({read.Problem}).");
            return null;
        }
        if (read.Truncated)
            Note(context, AnalysisLimitKinds.Cap, $"{Capitalise(which)} of '{shown}' holds more than {DependencyLockfiles.MaxPackagesPerLockfile} package entries; only the first {DependencyLockfiles.MaxPackagesPerLockfile} were read.");
        if (read.LongLinesSkipped > 0)
            Note(context, AnalysisLimitKinds.Cap, $"{Capitalise(which)} of '{shown}' has {read.LongLinesSkipped} line(s) longer than {DependencyLockfiles.MaxLineLength} characters, which were not read; a package on such a line is not checked.");
        var ecosystem = DependencyLockfiles.EcosystemOf(kind);
        var result = new Dictionary<string, PackageState>(StringComparer.Ordinal);
        foreach (var package in read.Packages)
        {
            var key = DependencyLockfiles.NameKey(ecosystem, package.Name);
            if (result.TryGetValue(key, out var state))
            {
                state.Versions.Add(package.Version);
                state.Licences.UnionWith(package.Licences);
                state.AnyCopyWithoutLicence |= package.Licences.Count == 0;
                if (state.Licence == null && package.Licence != null)
                    result[key] = state with { Licence = package.Licence };
            }
            else
            {
                result[key] = new PackageState(package.Name, new SortedSet<string>([package.Version], StringComparer.Ordinal), package.Licence, package.Line)
                {
                    Licences = new SortedSet<string>(package.Licences, StringComparer.Ordinal),
                    AnyCopyWithoutLicence = package.Licences.Count == 0,
                };
            }
        }
        return result;
    }

    /// <summary>The packages added, removed and changed between <paramref name="baseline"/> and <paramref name="head"/>, sorted by kind, then name.</summary>
    internal static List<PackageChange> Compare(IReadOnlyDictionary<string, PackageState> baseline, IReadOnlyDictionary<string, PackageState> head)
    {
        var changes = new List<PackageChange>();
        foreach (var (key, after) in head)
        {
            if (!baseline.TryGetValue(key, out var before))
                changes.Add(new PackageChange(ChangeKind.Added, null, after));
            else if (!before.Versions.SetEquals(after.Versions))
                changes.Add(new PackageChange(Direction(before, after), before, after));
            else if (!SameLicences(before, after))
                changes.Add(new PackageChange(ChangeKind.LicenceChanged, before, after));
        }
        foreach (var (key, before) in baseline)
        {
            if (!head.ContainsKey(key))
                changes.Add(new PackageChange(ChangeKind.Removed, before, null));
        }
        return changes.OrderBy(c => c.Kind).ThenBy(c => c.Current.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>True when both sides give the same licences, and either both or neither have a copy that gives none.</summary>
    internal static bool SameLicences(PackageState before, PackageState after) =>
        before.AnyCopyWithoutLicence == after.AnyCopyWithoutLicence && before.Licences.SetEquals(after.Licences);

    /// <summary>Upgraded or downgraded when each side holds one version and their release numbers (the dotted numbers before any <c>-</c> or <c>+</c>) differ; changed otherwise.</summary>
    internal static ChangeKind Direction(PackageState before, PackageState after)
    {
        if (before.Versions.Count != 1 || after.Versions.Count != 1)
            return ChangeKind.Changed;
        var a = ReleaseNumbers(before.Versions.Min!);
        var b = ReleaseNumbers(after.Versions.Min!);
        if (a == null || b == null)
            return ChangeKind.Changed;
        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            var x = i < a.Count ? a[i] : 0;
            var y = i < b.Count ? b[i] : 0;
            if (x != y)
                return y > x ? ChangeKind.Upgraded : ChangeKind.Downgraded;
        }
        return ChangeKind.Changed;
    }

    private static List<long>? ReleaseNumbers(string version)
    {
        var core = version.TrimStart('v', 'V');
        var cut = core.IndexOfAny(['-', '+']);
        if (cut >= 0)
            core = core[..cut];
        var parts = new List<long>();
        foreach (var part in core.Split('.'))
        {
            if (!long.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
                return null;
            parts.Add(n);
        }
        return parts.Count == 0 ? null : parts;
    }

    private static Finding ChangesFinding(string path, string shown, string described, List<PackageChange> changes)
    {
        var groups = new List<string>();
        var parts = new List<string>();
        foreach (var kind in Enum.GetValues<ChangeKind>())
        {
            var group = changes.Where(c => c.Kind == kind).ToList();
            if (group.Count == 0)
                continue;
            var word = kind == ChangeKind.LicenceChanged ? "licence changed" : kind.ToString().ToLowerInvariant();
            groups.Add($"{group.Count} {word}");
            var listed = group.Take(MaxListedPerGroup).Select(c => kind switch
            {
                ChangeKind.Added => $"{Show(c.Head!.Name)} {ShowVersions(c.Head)}",
                ChangeKind.Removed => $"{Show(c.Base!.Name)} {ShowVersions(c.Base)}",
                ChangeKind.LicenceChanged => $"{Show(c.Head!.Name)} {ShowVersions(c.Head)} from {ShowLicences(c.Base!)} to {ShowLicences(c.Head)}",
                _ => $"{Show(c.Head!.Name)} {ShowVersions(c.Base!)} to {ShowVersions(c.Head)}",
            });
            var more = group.Count > MaxListedPerGroup ? $" and {group.Count - MaxListedPerGroup} more" : "";
            parts.Add($"{Capitalise(word)}: {string.Join(", ", listed)}{more}.");
        }
        return new Finding
        {
            Id = ChangesId,
            Severity = Severity.Info,
            Rule = RuleName,
            Message = $"Dependency changes in the {described} '{shown}': {string.Join(", ", groups)}. {string.Join(" ", parts)}",
            File = path,
            Category = "Governance",
            Suggestion = "Check that each new or changed package is needed and comes from a source you trust.",
            Confidence = 1.0,
        };
    }

    private static Finding UnknownLicenceFinding(string path, string shown, string described, List<PackageState> unknown, Severity severity)
    {
        var listed = string.Join(", ", unknown.Take(MaxListedPerGroup).Select(p => Show(p.Name)));
        var more = unknown.Count > MaxListedPerGroup ? $" and {unknown.Count - MaxListedPerGroup} more" : "";
        return new Finding
        {
            Id = UnknownLicenceId,
            Severity = severity,
            Rule = RuleName,
            Message = $"The {described} '{shown}' does not give a licence that can be read for {unknown.Count} added or changed package(s), so they could not be checked against the allowed licence list: {listed}{more}.",
            File = path,
            Category = "Governance",
            Suggestion = "Check the licence of each package where it is published. EIP reads licences only from the lockfile and never guesses one.",
            Confidence = 1.0,
        };
    }

    private static Finding PackageFinding(string id, Severity severity, string category, string path, PackageState package, string message, string suggestion) => new()
    {
        Id = id,
        Severity = severity,
        Rule = RuleName,
        Message = message,
        File = path,
        Line = package.Line,
        Category = category,
        Suggestion = suggestion,
        Confidence = 1.0,
    };

    // Package names, versions and licences come from the pull request, so they are untrusted text.
    private static string Show(string? text) => PolicyLoader.SanitiseForMessage(text);

    private static string ShowVersions(PackageState package) => string.Join(" and ", package.Versions.Select(Show));

    // The licences of every copy, or "no licence" for a copy that gives none, for the licence changed group.
    private static string ShowLicences(PackageState package)
    {
        var names = package.Licences.Select(Show).ToList();
        if (package.AnyCopyWithoutLicence)
            names.Add("no licence");
        return string.Join(" and ", names);
    }

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string DescribeStatus(SafeReadStatus status) => status switch
    {
        SafeReadStatus.TooLarge => $"over the {MaxLockfileBytes / (1024 * 1024)} MiB size cap",
        SafeReadStatus.OutsideRepository => "outside the repository",
        SafeReadStatus.NameNotUtf8 => "its name is not valid UTF-8, the usual way of writing text as bytes, so opening it by that name could open a different file",
        _ => "not a regular file, or a symbolic link",
    };

    private static void Note(ReviewContext context, string kind, string detail, int? count = null) =>
        context.Limits.Record(RuleName, kind, detail, count);
}

/// <summary>
/// The <c>dependencyReview.deniedPackages</c> list: a bare name denies the package in every ecosystem, and <c>npm:</c>, <c>nuget:</c> or <c>pip:</c>
/// before the name (letter case ignored) denies it in one. Names are compared as the ecosystem compares them (see <see cref="DependencyLockfiles.NameKey"/>).
/// </summary>
internal sealed class DeniedPackageList
{
    private readonly List<(PackageEcosystem? Ecosystem, string Name)> _entries = [];

    public static DeniedPackageList Parse(IEnumerable<string> entries)
    {
        var list = new DeniedPackageList();
        foreach (var entry in entries)
        {
            var colon = entry.IndexOf(':');
            PackageEcosystem? ecosystem = null;
            var name = entry;
            if (colon > 0)
            {
                ecosystem = entry[..colon].Trim().ToLowerInvariant() switch
                {
                    "npm" => PackageEcosystem.Npm,
                    "nuget" => PackageEcosystem.NuGet,
                    "pip" or "pypi" => PackageEcosystem.Pip,
                    _ => null,
                };
                if (ecosystem != null)
                    name = entry[(colon + 1)..];
            }
            if (name.Trim().Length > 0)
                list._entries.Add((ecosystem, name.Trim()));
        }
        return list;
    }

    public bool Matches(PackageEcosystem ecosystem, string name)
    {
        var key = DependencyLockfiles.NameKey(ecosystem, name);
        return _entries.Any(e => (e.Ecosystem == null || e.Ecosystem == ecosystem) && DependencyLockfiles.NameKey(ecosystem, e.Name) == key);
    }
}
