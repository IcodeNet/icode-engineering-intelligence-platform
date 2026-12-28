using System.Text;
using System.Text.Json;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>The findings read from scanner output, and the notes (one sentence each) for everything that was refused or skipped.</summary>
public sealed record SarifIngestResult(IReadOnlyList<Finding> Findings, IReadOnlyList<string> Notes);

/// <summary>
/// Reads SARIF 2.1.0 files that scanners wrote to an ingest directory and turns each result into a <see cref="Finding"/>.
/// The directory must lie outside the checkout, so a pull request cannot plant or alter scanner output. Files are read only when
/// they are regular files of at most <see cref="IngestLimits.MaxFileBytes"/> bytes reached through no symbolic link. Nothing here
/// throws on bad input: a file that cannot be used becomes a note.
/// </summary>
public static partial class SarifIngest
{
    /// <summary>Where a result's location points.</summary>
    internal enum LocationKind
    {
        /// <summary>The result has no usable location.</summary>
        None,
        /// <summary>A path inside the repository; <c>file</c> holds it, relative with forward slashes.</summary>
        Repository,
        /// <summary>A path that leaves the repository or is not a path (another scheme, a parent segment, a control character).</summary>
        Refused
    }

    /// <summary>Path matching for source globs: whole path, case-sensitive.</summary>
    private static class PathGlob
    {
        public static bool Matches(string glob, string path) => CustomRuleGlob.MatchesCaseSensitive(glob, path);
    }

    private sealed record RuleInfo(string? Id, string? Level, string? Description, bool SecretTagged);

    private sealed record SarifResult(string RuleId, string Level, string Message, string? Uri, int? Line, bool Secret);

    /// <summary>
    /// Reads every source of <paramref name="config"/> from <paramref name="ingestDir"/> and returns the findings in scope.
    /// A source with <c>advisory: true</c> reports anything it could not read as an Info note. A source with <c>advisory: false</c>
    /// fails closed: when its results were not fully read (no directory, no matching file, a refused, unreadable or malformed
    /// file, a file or result limit, a location outside the repository) it reports one non-advisory
    /// <c>&lt;name&gt;.ingest-incomplete</c> finding, at least Major, so the gate cannot pass on results nobody read.
    /// Every cap that cuts what is read (the directory listing, the number of files, the results of a file, the results in scope, <c>maxFindings</c>)
    /// and every file that is too large is also recorded in <paramref name="limits"/> when it is given, under the area <c>SarifIngest</c>.
    /// </summary>
    public static SarifIngestResult Collect(
        IngestConfig config,
        string? ingestDir,
        string repoRoot,
        IReadOnlyList<string> changedFiles,
        string? unifiedDiff,
        AnalysisLimits? limits = null)
    {
        var notes = new List<string>(config.Warnings);
        var findings = new List<Finding>();
        if (config.Sources.Count == 0)
            return new SarifIngestResult(findings, notes);

        var dir = CheckedIngestDir(ingestDir, repoRoot, out var globalProblem);
        if (dir == null)
        {
            ReportNothingRead(config, globalProblem, notes, findings);
            return new SarifIngestResult(findings, notes);
        }

        var run = StartRun(config, dir, repoRoot, changedFiles, unifiedDiff, notes, limits);
        foreach (var source in config.Sources)
            findings.AddRange(CollectSource(run, source));
        return new SarifIngestResult(findings, notes);
    }

    /// <summary>What the sources of one <see cref="Collect"/> call share: the checked ingest directory and its listing, the changed files and added lines, the notes, the limits and the number of files read so far.</summary>
    private sealed class IngestRun
    {
        public required string Dir { get; init; }
        public required string RepoRoot { get; init; }
        public required List<string> Files { get; init; }
        public required bool ListingTruncated { get; init; }
        public required HashSet<string> Changed { get; init; }
        public required bool HasDiff { get; init; }
        public required AddedLines Added { get; init; }
        public Dictionary<string, HashSet<int>> LineSets { get; } = new(StringComparer.OrdinalIgnoreCase);
        public required List<string> Notes { get; init; }
        public AnalysisLimits? Limits { get; init; }
        /// <summary>Files read over all sources; <see cref="IngestLimits.MaxFiles"/> applies to the run, not to one source.</summary>
        public int FilesRead { get; set; }
    }

    /// <summary>One source while its files are read: what it could not read, its results in scope so far, the locations refused and whether a cap cut the results.</summary>
    private sealed class SourceRead(IngestRun run, IngestSource source)
    {
        public IngestRun Run => run;
        public IngestSource Source => source;
        public List<string> Problems { get; } = new();
        public List<Finding> Candidates { get; set; } = new();
        public int Refused { get; set; }
        public bool Capped { get; set; }

        /// <summary>Records an analysis-limit entry for the source, when the run has a limits collector.</summary>
        public void Limit(string kind, string detail, int? count = null) =>
            run.Limits?.Record("SarifIngest", kind, $"Source '{source.Name}': {detail}", count);

        /// <summary>Something the source could not read: a note for an advisory source, a part of the incomplete-read finding for a gating one.</summary>
        public void Problem(string detail)
        {
            if (source.Advisory)
                run.Notes.Add($"Ingest source '{source.Name}': {detail}");
            else
                Problems.Add(detail);
        }
    }

    /// <summary>The ingest directory once <see cref="CheckIngestDir"/> accepts it, or null with the reason in <paramref name="problem"/>.</summary>
    private static string? CheckedIngestDir(string? ingestDir, string repoRoot, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(ingestDir))
        {
            problem = "EIP_INGEST_DIR is not set";
            return null;
        }
        var dirError = CheckIngestDir(ingestDir.Trim(), repoRoot, out var checkedDir);
        if (dirError != null)
        {
            problem = $"EIP_INGEST_DIR {dirError}";
            return null;
        }
        return checkedDir;
    }

    /// <summary>When no directory can be read: one note, and an incomplete-read finding for every gating source.</summary>
    private static void ReportNothingRead(IngestConfig config, string? globalProblem, List<string> notes, List<Finding> findings)
    {
        notes.Add($"Ingest: {globalProblem}; no scanner results were read");
        foreach (var source in config.Sources.Where(s => !s.Advisory))
            findings.Add(IncompleteFinding(source, new List<string> { $"{globalProblem}, so no scanner results were read" }));
    }

    /// <summary>Lists the ingest directory, records a listing that was cut, and gathers what every source needs.</summary>
    private static IngestRun StartRun(IngestConfig config, string dir, string repoRoot, IReadOnlyList<string> changedFiles, string? unifiedDiff, List<string> notes, AnalysisLimits? limits)
    {
        var files = ListFiles(dir, notes, out var listingTruncated);
        if (listingTruncated)
            limits?.Record("SarifIngest", AnalysisLimitKinds.Cap, $"The ingest directory listing is incomplete (more than {IngestLimits.MaxEntriesListed} entries or deeper than {IngestLimits.MaxDepth} levels), so a matching scanner file may not have been read.");
        var changed = new HashSet<string>(changedFiles.Select(f => f.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
        var hasDiff = !string.IsNullOrEmpty(unifiedDiff);
        var added = config.Sources.Any(s => s.Scope == IngestScope.Lines) && hasDiff
            ? UnifiedDiffLines.ParseAddedLines(unifiedDiff)
            : new AddedLines();
        return new IngestRun
        {
            Dir = dir,
            RepoRoot = repoRoot,
            Files = files,
            ListingTruncated = listingTruncated,
            Changed = changed,
            HasDiff = hasDiff,
            Added = added,
            Notes = notes,
            Limits = limits
        };
    }

    /// <summary>Reads the files of one source and returns its findings, then its incomplete-read finding when a gating source was not fully read.</summary>
    private static List<Finding> CollectSource(IngestRun run, IngestSource source)
    {
        var read = new SourceRead(run, source);
        if (run.ListingTruncated)
            read.Problem($"the ingest directory listing is incomplete (more than {IngestLimits.MaxEntriesListed} entries or deeper than {IngestLimits.MaxDepth} levels), so a matching file may not have been read");
        var matched = run.Files.Where(f => PathGlob.Matches(source.Pattern, f)).ToList();
        if (matched.Count == 0)
        {
            read.Problem($"no file in the ingest directory matches '{PolicyLoader.SanitiseForMessage(source.Pattern)}'; its scanner results were not read");
        }

        foreach (var relative in matched)
        {
            if (run.FilesRead >= IngestLimits.MaxFiles)
            {
                read.Limit(AnalysisLimitKinds.Cap, $"more than {IngestLimits.MaxFiles} scanner files in this run; the files after the first {IngestLimits.MaxFiles} were not read.");
                read.Problem($"more than {IngestLimits.MaxFiles} files were read in this run; '{PolicyLoader.SanitiseForMessage(relative)}' and later files were not read");
                break;
            }
            ReadFile(read, relative);
        }

        return FinishSource(read);
    }

    /// <summary>Checks, reads and parses one matched file, and adds its results in scope to the source's candidates.</summary>
    private static void ReadFile(SourceRead read, string relative)
    {
        var status = SafeFileReader.Check(read.Run.Dir, relative, out var fullPath, IngestLimits.MaxFileBytes);
        if (status != SafeReadStatus.Ok)
        {
            if (status == SafeReadStatus.TooLarge)
                read.Limit(AnalysisLimitKinds.Skip, $"'{PolicyLoader.SanitiseForMessage(relative)}' is larger than {IngestLimits.MaxFileBytes / (1024 * 1024)} MB and was not read.");
            read.Problem($"'{PolicyLoader.SanitiseForMessage(relative)}' was not read ({Describe(status)})");
            return;
        }
        read.Run.FilesRead++;

        var bytes = ReadBytes(fullPath);
        if (bytes == null)
        {
            read.Problem($"'{PolicyLoader.SanitiseForMessage(relative)}' was not read (it cannot be read or is larger than {IngestLimits.MaxFileBytes / (1024 * 1024)} MB)");
            return;
        }

        var document = ParseJson(bytes);
        if (document == null)
        {
            read.Problem($"'{PolicyLoader.SanitiseForMessage(relative)}' is not valid JSON or is nested too deeply; it was not read");
            return;
        }

        using (document)
        {
            ReadDocument(read, relative, document);
        }
    }

    /// <summary>Parses a SARIF file, skipping a UTF-8 byte order mark; null when it is not valid JSON or is nested deeper than <see cref="IngestLimits.MaxJsonDepth"/>.</summary>
    private static JsonDocument? ParseJson(byte[] bytes)
    {
        try
        {
            var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return JsonDocument.Parse(
                new ReadOnlyMemory<byte>(bytes, start, bytes.Length - start),
                new JsonDocumentOptions { MaxDepth = IngestLimits.MaxJsonDepth, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads the results of a parsed SARIF file and adds each one in scope to the source's candidates.</summary>
    private static void ReadDocument(SourceRead read, string relative, JsonDocument document)
    {
        if (!TryGet(document.RootElement, "runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
        {
            read.Problem($"'{PolicyLoader.SanitiseForMessage(relative)}' is not SARIF (no runs array); it was not read");
            return;
        }

        var map = read.Source.SeverityMap;
        var results = ReadResults(runs, lv => map.TryGetValue(lv, out var mapped) ? mapped : map["warning"], out var truncated);
        if (truncated)
            read.Limit(AnalysisLimitKinds.Truncated, $"'{PolicyLoader.SanitiseForMessage(relative)}' holds more than {IngestLimits.MaxResultsPerFile} results; the most severe {IngestLimits.MaxResultsPerFile} were kept and the rest were not read.");
        if (truncated)
            read.Problem($"'{PolicyLoader.SanitiseForMessage(relative)}' holds more than {IngestLimits.MaxResultsPerFile} results; the most severe {IngestLimits.MaxResultsPerFile} were kept and the rest were not read");

        foreach (var result in results)
            AddCandidate(read, result);
    }

    /// <summary>
    /// Counts a result whose location leaves the repository, skips one out of scope, and otherwise adds it as a finding. Once the candidates reach
    /// twice <see cref="IngestLimits.MaxCandidatesPerSource"/>, the most severe <see cref="IngestLimits.MaxCandidatesPerSource"/> are kept.
    /// </summary>
    private static void AddCandidate(SourceRead read, SarifResult result)
    {
        var run = read.Run;
        var source = read.Source;
        var map = source.SeverityMap;
        var kind = NormalizeLocation(result.Uri, run.RepoRoot, out var file);
        if (kind == LocationKind.Refused)
        {
            read.Refused++;
            return;
        }
        if (!InScope(source.Scope, file, result.Line, run.Changed, run.Added, run.LineSets, run.HasDiff))
            return;
        var level = map.ContainsKey(result.Level) ? result.Level : "warning";
        var rule = BuildRule(source.Name, result.RuleId);
        read.Candidates.Add(new Finding
        {
            Id = $"SarifIngest-{rule}",
            Severity = map[level],
            Rule = rule,
            Message = result.Message,
            File = file,
            Category = "Ingest",
            Line = file.Length > 0 ? result.Line : null,
            Advisory = source.Advisory,
            NoInlineSuppression = !source.AllowInlineSuppression,
            IsSecret = source.IsSecretSource || result.Secret
        });
        if (read.Candidates.Count >= 2 * IngestLimits.MaxCandidatesPerSource)
        {
            read.Candidates = read.Candidates.OrderByDescending(f => f.Severity).Take(IngestLimits.MaxCandidatesPerSource).ToList();
            read.Capped = true;
        }
    }

    /// <summary>
    /// Applies the candidate cap and <c>maxFindings</c> to one source, records and reports what they and the refused locations left out, and
    /// returns the findings, most severe first, followed by the incomplete-read finding when there were problems.
    /// </summary>
    private static List<Finding> FinishSource(SourceRead read)
    {
        var source = read.Source;
        if (read.Candidates.Count > IngestLimits.MaxCandidatesPerSource)
        {
            read.Candidates = read.Candidates.OrderByDescending(f => f.Severity).Take(IngestLimits.MaxCandidatesPerSource).ToList();
            read.Capped = true;
        }
        if (read.Refused > 0)
            read.Limit(AnalysisLimitKinds.Skip, $"{read.Refused} result(s) were skipped because their location is not a path inside the repository.", read.Refused);
        if (read.Capped)
            read.Limit(AnalysisLimitKinds.Cap, $"more than {IngestLimits.MaxCandidatesPerSource} results are in scope; the most severe {IngestLimits.MaxCandidatesPerSource} were kept and the rest were not read.");
        if (read.Refused > 0)
            read.Problem($"{read.Refused} result(s) were skipped because their location is not a path inside the repository");
        if (read.Capped)
            read.Problem($"more than {IngestLimits.MaxCandidatesPerSource} results are in scope; the most severe {IngestLimits.MaxCandidatesPerSource} were kept and the rest were not read");

        var unique = MostSevereFirstWithoutDuplicates(read.Candidates);
        if (unique.Count > source.MaxFindings)
        {
            read.Limit(AnalysisLimitKinds.Cap, $"{unique.Count} results are in scope; only the most severe {source.MaxFindings} are reported (maxFindings), and {unique.Count - source.MaxFindings} are not.", unique.Count - source.MaxFindings);
            // The cap is applied before suppression and baseline, so for a gating source an overflow is an incomplete read.
            read.Problem($"{unique.Count} results are in scope; only the most severe {source.MaxFindings} are reported (maxFindings)");
            unique = unique.Take(source.MaxFindings).ToList();
        }
        if (read.Problems.Count > 0)
            unique.Add(IncompleteFinding(source, read.Problems));
        return unique;
    }

    /// <summary>
    /// The candidates most severe first, then by file (ordinal), line and rule, with duplicates (same rule, file, line, message and secret flag) removed.
    /// Sorted before duplicates are removed, so of two copies of one result at different levels the most severe is kept.
    /// </summary>
    private static List<Finding> MostSevereFirstWithoutDuplicates(List<Finding> candidates)
    {
        var seen = new HashSet<(string, string, int?, string, bool)>();
        return candidates
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.File, StringComparer.Ordinal)
            .ThenBy(f => f.Line ?? 0)
            .ThenBy(f => f.Rule, StringComparer.Ordinal)
            .Where(f => seen.Add((f.Rule, f.File, f.Line, f.Message, f.IsSecret)))
            .ToList();
    }

    /// <summary>The finding a gating source reports when its results were not fully read: not advisory, no inline suppression, Major or the source's highest mapped severity if that is higher.</summary>
    private static Finding IncompleteFinding(IngestSource source, IReadOnlyList<string> problems)
    {
        var severity = source.SeverityMap.Values.Append(Severity.Major).Max();
        var shown = string.Join("; ", problems.Take(3));
        var more = problems.Count > 3 ? $"; and {problems.Count - 3} more" : "";
        var rule = $"{source.Name}.ingest-incomplete";
        return new Finding
        {
            Id = $"SarifIngest-{rule}",
            Severity = severity,
            Rule = rule,
            Message = Clean($"Scanner results for source '{source.Name}' were not fully read, so the gate cannot rely on them: {shown}{more}", IngestLimits.MaxMessageLength),
            File = "",
            Category = "Ingest",
            Suggestion = "Fix the scanner job or the ingest settings so every result is read.",
            Advisory = false,
            NoInlineSuppression = true,
            AlwaysGates = true
        };
    }

    /// <summary>
    /// Returns null when <paramref name="ingestDir"/> may be read, otherwise the reason it is refused. It must exist, be a directory
    /// that is not itself a link, and neither lie inside the checkout nor contain it.
    /// </summary>
    internal static string? CheckIngestDir(string ingestDir, string repoRoot, out string fullDir)
    {
        fullDir = "";
        string full;
        string root;
        try
        {
            full = TrimTrailing(Path.GetFullPath(ingestDir));
            root = TrimTrailing(Path.GetFullPath(repoRoot));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "is not a valid path";
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var dirWithSeparator = full + Path.DirectorySeparatorChar;
        var rootWithSeparator = root + Path.DirectorySeparatorChar;
        if (dirWithSeparator.StartsWith(rootWithSeparator, comparison))
            return "is inside the checkout and is refused; scanner results must come from outside the pull request";
        if (rootWithSeparator.StartsWith(dirWithSeparator, comparison))
            return "contains the checkout and is refused; scanner results must come from outside the pull request";
        // The same two checks on the real paths, so a link in an ancestor directory cannot hide the overlap.
        var realDir = Resolve(full) + Path.DirectorySeparatorChar;
        var realRoot = Resolve(root) + Path.DirectorySeparatorChar;
        if (realDir.StartsWith(realRoot, comparison))
            return "is inside the checkout (through a link) and is refused; scanner results must come from outside the pull request";
        if (realRoot.StartsWith(realDir, comparison))
            return "contains the checkout (through a link) and is refused; scanner results must come from outside the pull request";
        if (!Directory.Exists(full))
            return "does not exist or is not a directory";
        try
        {
            var info = new DirectoryInfo(full);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null)
                return "is a symbolic link and is refused";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "cannot be read";
        }
        fullDir = full;
        return null;
    }

    /// <summary>Resolves symbolic links in every component of an absolute path. A component that cannot be resolved is kept as written.</summary>
    private static string Resolve(string full)
    {
        var current = Path.GetPathRoot(full) ?? "";
        foreach (var part in full[current.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                var target = info.ResolveLinkTarget(true);
                if (target != null)
                    current = TrimTrailing(target.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the component as written.
            }
        }
        return TrimTrailing(current);
    }

    private static string TrimTrailing(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }

    /// <summary>Lists the files (and links) under the ingest directory as relative paths with forward slashes, sorted. Links are listed so a source that matches one can report it as refused.</summary>
    private static List<string> ListFiles(string dir, List<string> notes, out bool truncated)
    {
        var listing = new DirectoryListing(dir);
        var options = ListingOptions();
        listing.Pending.Push((dir, 0));
        while (listing.Pending.Count > 0 && !listing.Stopped)
        {
            var (current, depth) = listing.Pending.Pop();
            var entries = EntriesOf(current, options);
            if (entries == null)
                continue;
            ListEntries(listing, entries, depth);
        }
        truncated = listing.DepthCut || listing.Stopped;
        if (listing.Stopped)
            notes.Add($"Ingest: the ingest directory holds more than {IngestLimits.MaxEntriesListed} entries; {IngestLimits.MaxEntriesListed} were listed (folders included), chosen by the order the file system returned them in and then by name, so not necessarily the first {IngestLimits.MaxEntriesListed} by name");
        listing.Files.Sort(StringComparer.Ordinal);
        return listing.Files;
    }

    /// <summary>One <see cref="ListFiles"/> walk: the files found, the directories still to read with their depth, the entries counted so far, and whether the entry cap or the depth limit cut the walk.</summary>
    private sealed class DirectoryListing(string dir)
    {
        public string Dir => dir;
        public List<string> Files { get; } = new();
        public Stack<(string Path, int Depth)> Pending { get; } = new();
        public int Listed { get; set; }
        /// <summary>More than <see cref="IngestLimits.MaxEntriesListed"/> entries were met, so the walk stopped.</summary>
        public bool Stopped { get; set; }
        /// <summary>A directory deeper than <see cref="IngestLimits.MaxDepth"/> was met and not read.</summary>
        public bool DepthCut { get; set; }
    }

    /// <summary>How one directory is read: its own entries only, hidden and system entries included, inaccessible ones skipped.</summary>
    private static EnumerationOptions ListingOptions() => new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = (FileAttributes)0,
        ReturnSpecialDirectories = false
    };

    /// <summary>
    /// The first <see cref="IngestLimits.MaxEntriesListed"/> + 1 entries that the file system returns for <paramref name="current"/>, then
    /// sorted by name (ordinal); null when the directory cannot be read. The entries are taken before they are sorted, so a huge directory is
    /// never read in full; when it holds more entries than that, which ones are kept depends on the file system's order, not on their names.
    /// </summary>
    private static List<FileSystemInfo>? EntriesOf(string current, EnumerationOptions options)
    {
        try
        {
            IEnumerable<FileSystemInfo> found = new DirectoryInfo(current).EnumerateFileSystemInfos("*", options);
            var probe = ListingProbe.Current.Value;
            if (probe != null)
                found = probe.Count(found);
            return found
                .Take(IngestLimits.MaxEntriesListed + 1)
                .OrderBy(e => e.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Test-only: records how much of the file system one <see cref="ListFiles"/> walk reads. A test sets <see cref="Current"/> before the walk;
    /// when it is not set (always, outside tests) <see cref="EntriesOf"/> reads exactly as it would without it.
    /// </summary>
    internal sealed class ListingProbe
    {
        /// <summary>The probe of the current call flow, so tests that run at the same time do not share one.</summary>
        internal static readonly AsyncLocal<ListingProbe?> Current = new();

        /// <summary>The entries read from each folder that was opened, in the order the folders were opened.</summary>
        internal List<int> EntriesReadPerFolder { get; } = new();

        /// <summary>Passes <paramref name="entries"/> through and counts each entry the walk takes from the file system.</summary>
        internal IEnumerable<FileSystemInfo> Count(IEnumerable<FileSystemInfo> entries)
        {
            var folder = EntriesReadPerFolder.Count;
            EntriesReadPerFolder.Add(0);
            foreach (var entry in entries)
            {
                EntriesReadPerFolder[folder]++;
                yield return entry;
            }
        }
    }

    /// <summary>Counts each entry of one directory and adds it to the listing, and stops the walk at the first entry over <see cref="IngestLimits.MaxEntriesListed"/>.</summary>
    private static void ListEntries(DirectoryListing listing, List<FileSystemInfo> entries, int depth)
    {
        foreach (var entry in entries)
        {
            listing.Listed++;
            if (listing.Listed > IngestLimits.MaxEntriesListed)
            {
                listing.Stopped = true;
                return;
            }
            AddEntry(listing, entry, depth);
        }
    }

    /// <summary>
    /// A directory that is not a link is pushed onto the stack of folders still to open (last in, first out) when it is within
    /// <see cref="IngestLimits.MaxDepth"/>, else marks the depth cut; anything else (a file or a link) is listed.
    /// </summary>
    private static void AddEntry(DirectoryListing listing, FileSystemInfo entry, int depth)
    {
        var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
        var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        if (isDirectory && !isLink)
        {
            if (depth < IngestLimits.MaxDepth)
                listing.Pending.Push((entry.FullName, depth + 1));
            else
                listing.DepthCut = true;
            return;
        }
        listing.Files.Add(Path.GetRelativePath(listing.Dir, entry.FullName).Replace('\\', '/'));
    }

    private static string Describe(SafeReadStatus status) => status switch
    {
        SafeReadStatus.SymbolicLink => "it is a symbolic link or under one",
        SafeReadStatus.TooLarge => $"it is larger than {IngestLimits.MaxFileBytes / (1024 * 1024)} MB",
        SafeReadStatus.NotRegularFile => "it is not a regular file",
        SafeReadStatus.OutsideRepository => "it is outside the ingest directory",
        SafeReadStatus.NameNotUtf8 => "its name is not valid UTF-8, the usual way of writing text as bytes, so opening it by that name could open a different file",
        _ => "it is missing or cannot be read"
    };

    /// <summary>Reads a file that <see cref="SafeFileReader.Check"/> accepted, as <see cref="ReadBytes(string, out SafeReadStatus)"/> does. Returns null when the file is refused, cannot be read or is too large.</summary>
    private static byte[]? ReadBytes(string fullPath) => ReadBytes(fullPath, out _);

    /// <summary>
    /// Reads a file that <see cref="SafeFileReader.Check"/> accepted, stopping once it passes the size limit. It opens through
    /// <see cref="SafeFileReader.OpenForRead"/>, so a named pipe, socket, device or symbolic link put in place after the check is refused
    /// without waiting; <paramref name="opened"/> then gives the reason. Returns null when the file is refused, cannot be read or is too large
    /// (<paramref name="opened"/> is <see cref="SafeReadStatus.Ok"/> for the last two).
    /// </summary>
    internal static byte[]? ReadBytes(string fullPath, out SafeReadStatus opened)
    {
        opened = SafeReadStatus.Ok;
        try
        {
            using var stream = SafeFileReader.OpenForRead(fullPath, out opened);
            if (stream == null)
                return null;
            using var memory = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (memory.Length + read > IngestLimits.MaxFileBytes)
                    return null;
                memory.Write(buffer, 0, read);
            }
            return memory.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool InScope(IngestScope scope, string file, int? line, HashSet<string> changed, AddedLines added, Dictionary<string, HashSet<int>> lineSets, bool hasDiff)
    {
        if (scope == IngestScope.All)
            return true;
        file = LocationAsChanged(file, changed);
        // Paths compare case-insensitively here, as the changed-file list and the added lines do everywhere in the host.
        if (file.Length == 0 || !changed.Contains(file))
            return false;
        if (scope == IngestScope.Changed || line == null || !hasDiff)
            return true;
        // A location reads a backslash as /, while the diff keys a file by its real name, which may hold one. Every file the location can stand for
        // counts: the file of that name and each backslash twin (GitQuotedPath.BackslashTwinsOf, AddedLines.UnderNameOrSlashForm).
        if (added.UnparsedFiles.Contains(file) || GitQuotedPath.BackslashTwinsOf(added.UnparsedFiles, file).Count > 0)
            return true;
        if (!lineSets.TryGetValue(file, out var set))
        {
            set = LineSet(file, added);
            lineSets[file] = set;
        }
        if (set.Contains(AnyLine))
            return true;
        return set.Contains(line.Value);
    }

    private static List<SarifResult> ReadResults(JsonElement runs, Func<string, Severity> severityOf, out bool truncated)
    {
        truncated = false;
        var list = new List<SarifResult>();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.ValueKind != JsonValueKind.Object)
                continue;
            ReadRun(run, severityOf, ref list, ref truncated);
        }
        if (list.Count > IngestLimits.MaxResultsPerFile)
        {
            list = KeepMostSevere(list, severityOf);
            truncated = true;
        }
        return list;
    }

    /// <summary>
    /// Adds the results of one SARIF run to <paramref name="list"/>. Once the list holds twice <see cref="IngestLimits.MaxResultsPerFile"/> results,
    /// the most severe are kept before the next result is read and <paramref name="truncated"/> is set.
    /// </summary>
    private static void ReadRun(JsonElement run, Func<string, Severity> severityOf, ref List<SarifResult> list, ref bool truncated)
    {
        // A run of a known secret scanner (the SARIF tool name) reports secrets whatever the policy source is called.
        var driverIsSecretScanner = IsSecretScannerRun(run);
        var rules = ReadRules(run);

        if (!TryGet(run, "results", out var results) || results.ValueKind != JsonValueKind.Array)
            return;
        foreach (var result in results.EnumerateArray())
        {
            if (result.ValueKind != JsonValueKind.Object)
                continue;
            if (list.Count >= 2 * IngestLimits.MaxResultsPerFile)
            {
                list = KeepMostSevere(list, severityOf);
                truncated = true;
            }

            var read = ReadResult(result, rules, driverIsSecretScanner);
            if (read != null)
                list.Add(read);
        }
    }

    /// <summary>True when the SARIF <c>tool.driver.name</c> of the run is a known secret scanner (<see cref="SecretFindings.IsSecretScannerName"/>).</summary>
    private static bool IsSecretScannerRun(JsonElement run) =>
        TryGet(run, "tool", out var toolForName) && TryGet(toolForName, "driver", out var driverForName)
        && SecretFindings.IsSecretScannerName(GetString(driverForName, "name"));

    /// <summary>The rules of the run's <c>tool.driver.rules</c>, in their order, so a result's <c>ruleIndex</c> points into the list; empty when there are none.</summary>
    private static List<RuleInfo> ReadRules(JsonElement run)
    {
        var rules = new List<RuleInfo>();
        if (TryGet(run, "tool", out var tool) && TryGet(tool, "driver", out var driver)
            && TryGet(driver, "rules", out var ruleArray) && ruleArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var rule in ruleArray.EnumerateArray())
                rules.Add(ReadRule(rule));
        }
        return rules;
    }

    /// <summary>One rule: its id, default level, short description and whether its tags mark it as a secret rule.</summary>
    private static RuleInfo ReadRule(JsonElement rule)
    {
        string? defaultLevel = null;
        if (TryGet(rule, "defaultConfiguration", out var configuration))
            defaultLevel = GetString(configuration, "level");
        string? description = null;
        if (TryGet(rule, "shortDescription", out var shortDescription))
            description = GetString(shortDescription, "text");
        return new RuleInfo(GetString(rule, "id"), defaultLevel, description, HasSecretTag(rule));
    }

    /// <summary>
    /// One SARIF result, or null when it is not a finding (kind <c>pass</c> or <c>notApplicable</c>, or suppressed by the scanner). The rule is the one at
    /// <c>ruleIndex</c>, else the first with the result's rule id.
    /// </summary>
    private static SarifResult? ReadResult(JsonElement result, List<RuleInfo> rules, bool driverIsSecretScanner)
    {
        if (IsNotAFinding(result))
            return null;

        var info = RuleAtIndex(result, rules);
        var ruleId = RuleIdOf(result, info);
        info ??= rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));

        var level = (GetString(result, "level") ?? info?.Level ?? "warning").Trim().ToLowerInvariant();
        var messageText = MessageOf(result, info, ruleId);
        ReadLocation(result, out var uri, out var line);

        return new SarifResult(ruleId, level, messageText, uri, line, driverIsSecretScanner || info?.SecretTagged == true || HasSecretTag(result));
    }

    /// <summary>True for a result of kind <c>pass</c> or <c>notApplicable</c>, and for a result the scanner itself marks as suppressed.</summary>
    private static bool IsNotAFinding(JsonElement result)
    {
        var kind = GetString(result, "kind");
        if (string.Equals(kind, "pass", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "notApplicable", StringComparison.OrdinalIgnoreCase))
            return true;
        // A result the scanner itself marks as suppressed is not a finding.
        return TryGet(result, "suppressions", out var suppressions) && suppressions.ValueKind == JsonValueKind.Array && suppressions.GetArrayLength() > 0;
    }

    /// <summary>The rule at the result's <c>ruleIndex</c>, or null when there is none or it is not a whole number in range.</summary>
    private static RuleInfo? RuleAtIndex(JsonElement result, List<RuleInfo> rules)
    {
        if (TryGet(result, "ruleIndex", out var indexElement) && indexElement.ValueKind == JsonValueKind.Number
            && indexElement.TryGetInt32(out var index) && index >= 0 && index < rules.Count)
            return rules[index];
        return null;
    }

    /// <summary>The rule id: <c>ruleId</c>, then <c>rule.id</c>, then the id of the rule at <c>ruleIndex</c>, the first that is not blank, else <c>unknown</c>.</summary>
    private static string RuleIdOf(JsonElement result, RuleInfo? info)
    {
        var ruleId = GetString(result, "ruleId");
        if (string.IsNullOrWhiteSpace(ruleId) && TryGet(result, "rule", out var ruleRef))
            ruleId = GetString(ruleRef, "id");
        if (string.IsNullOrWhiteSpace(ruleId))
            ruleId = info?.Id;
        if (string.IsNullOrWhiteSpace(ruleId))
            ruleId = "unknown";
        return ruleId;
    }

    /// <summary>The message: <c>message.text</c>, else <c>message.markdown</c>; when that is blank, the rule description, else the rule id. Cleaned by <see cref="Clean"/>.</summary>
    private static string MessageOf(JsonElement result, RuleInfo? info, string ruleId)
    {
        string? text = null;
        if (TryGet(result, "message", out var message))
            text = GetString(message, "text") ?? GetString(message, "markdown");
        return Clean(string.IsNullOrWhiteSpace(text) ? (info?.Description ?? ruleId) : text, IngestLimits.MaxMessageLength);
    }

    /// <summary>The URI and start line of the result's first location's <c>physicalLocation</c>; null for each that is missing. The line counts only when it is a whole number above zero.</summary>
    private static void ReadLocation(JsonElement result, out string? uri, out int? line)
    {
        uri = null;
        line = null;
        if (!TryGet(result, "locations", out var locations) || locations.ValueKind != JsonValueKind.Array
            || locations.GetArrayLength() == 0 || !TryGet(locations[0], "physicalLocation", out var physical))
            return;
        if (TryGet(physical, "artifactLocation", out var artifact))
            uri = GetString(artifact, "uri");
        if (TryGet(physical, "region", out var region)
            && TryGet(region, "startLine", out var startLine)
            && startLine.ValueKind == JsonValueKind.Number
            && startLine.TryGetInt32(out var number) && number > 0)
            line = number;
    }

    /// <summary>Keeps the <see cref="IngestLimits.MaxResultsPerFile"/> most severe results (file order among equals), so a flood of minor results cannot push a severe one out.</summary>
    private static List<SarifResult> KeepMostSevere(List<SarifResult> list, Func<string, Severity> severityOf) =>
        list.OrderByDescending(r => severityOf(r.Level)).Take(IngestLimits.MaxResultsPerFile).ToList();

    /// <summary>
    /// True when <c>properties.tags</c> of a SARIF rule or result holds a tag that contains <c>secret</c> once normalised (letters and digits, lower-case). Non-string tags are ignored.
    /// Every tag is read: the size of the SARIF file is already bounded, so the total work is too, and a secret tag placed after many other tags still counts.
    /// </summary>
    private static bool HasSecretTag(JsonElement element) =>
        TryGet(element, "properties", out var properties) && TryGet(properties, "tags", out var tags) && tags.ValueKind == JsonValueKind.Array
        && SecretFindings.HasSecretTag(tags.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!));

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string name) =>
        TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The finding rule: the source name, a dot and the scanner's rule id with every character outside letters, digits, '.', '_' and '-' replaced by '_'. At most 64 characters, so it is a valid <c>eip-ignore</c> rule id.</summary>
    internal static string BuildRule(string source, string ruleId)
    {
        var limit = 63 - source.Length;
        var sb = new StringBuilder();
        foreach (var c in ruleId)
        {
            if (sb.Length >= limit)
                break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-' ? c : '_');
        }
        if (sb.Length == 0)
            sb.Append("unknown");
        return $"{source}.{sb}";
    }

    /// <summary>
    /// Makes scanner text safe to report, in this order: invisible characters are removed (<see cref="TextNormaliser.StripInvisibleCharacters"/>) and other control,
    /// bidirectional and zero-width characters are removed or replaced; the text is taken back to a whitespace break within <see cref="IngestLimits.MaxMaskInputLength"/>
    /// characters (or <paramref name="max"/>, when that is larger), so matching a long text costs a bounded amount; credential shapes are hidden by
    /// <see cref="PolicySecretMasker.Hide"/>; lone surrogates become U+FFFD; and the text is cut at <paramref name="max"/> characters. The mask runs before the cut,
    /// so a secret that straddles the cut is hidden whole. A text longer than the bound that has no whitespace to break at is replaced by the mask.
    /// The rule id does not go through this method: it is part of the finding fingerprint and is only made a valid rule id by <see cref="BuildRule"/>.
    /// </summary>
    internal static string Clean(string? value, int max)
    {
        var stripped = TextNormaliser.StripUnsafeCharacters(TextNormaliser.StripInvisibleCharacters(value)).Trim();
        var bounded = SarifWriter.BoundInput(stripped, Math.Max(max, IngestLimits.MaxMaskInputLength));
        var cutBeforeMask = bounded.Length < stripped.Length;
        var text = (cutBeforeMask && bounded.Length == 0 ? PolicySecretMasker.Mask : PolicySecretMasker.Hide(bounded)).Trim();
        var cleaned = CutKeepingPairs(text, max);
        return cleaned.Length < text.Length || cutBeforeMask ? cleaned.TrimEnd() + "..." : cleaned;
    }

    /// <summary>The first <paramref name="max"/> characters of <paramref name="text"/>, never splitting a surrogate pair, with each lone surrogate replaced by U+FFFD.</summary>
    private static string CutKeepingPairs(string text, int max)
    {
        var sb = new StringBuilder(Math.Min(text.Length, max));
        for (var i = 0; i < text.Length && sb.Length < max; i++)
        {
            var taken = AppendCharacter(sb, text, i, max);
            if (taken == 0)
                break;
            i += taken - 1;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Appends the character at <paramref name="i"/>, or the surrogate pair that starts there, and returns how many characters of <paramref name="text"/> it took:
    /// 2 for a pair, 1 otherwise, and 0 when a pair would pass <paramref name="max"/>, which ends the cut. A lone surrogate is appended as U+FFFD.
    /// </summary>
    private static int AppendCharacter(StringBuilder sb, string text, int i, int max)
    {
        var c = text[i];
        if (IsSurrogatePairAt(text, i))
        {
            if (sb.Length + 2 > max)
                return 0;
            sb.Append(c).Append(text[i + 1]);
            return 2;
        }
        sb.Append(char.IsSurrogate(c) ? '\uFFFD' : c);
        return 1;
    }

    private static bool IsSurrogatePairAt(string text, int i) =>
        char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);

    /// <summary>
    /// Turns a SARIF artefact URI into a repository-relative path with forward slashes. A <c>file:</c> URI or an absolute path
    /// counts only when it lies under <paramref name="repoRoot"/>. Percent-encoding is decoded first, and a path with a <c>..</c>
    /// segment, a control character, a drive-relative form or another scheme is refused, and so is a URI with a query or a fragment (a literal <c>?</c> or <c>#</c>);
    /// a percent-encoded <c>%3F</c> or <c>%23</c> is part of a file name and is kept. Any <c>uriBaseId</c> is read as the repository root.
    /// </summary>
    internal static LocationKind NormalizeLocation(string? uri, string repoRoot, out string file)
    {
        file = "";
        if (string.IsNullOrWhiteSpace(uri))
            return LocationKind.None;
        var text = uri.Trim();
        if (text.Length > IngestLimits.MaxPathLength)
            return LocationKind.Refused;
        if (text.IndexOfAny(['?', '#']) >= 0)
            return LocationKind.Refused;

        var path = WithoutFileScheme(text);
        if (path == null)
            return LocationKind.Refused;

        var decoded = DecodedPath(path);
        if (decoded == null)
            return LocationKind.Refused;

        var stopped = WithoutRoot(decoded, repoRoot, out var relative);
        if (stopped != null)
            return stopped.Value;

        return JoinSegments(relative, out file);
    }

    /// <summary>
    /// The path of a <c>file:</c> URI (with an empty host or <c>localhost</c>), or the text itself when it has no scheme; null when the URI names
    /// another host or has another scheme.
    /// </summary>
    private static string? WithoutFileScheme(string text)
    {
        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = text[5..];
            if (!rest.StartsWith("//", StringComparison.Ordinal))
                return rest;
            rest = rest[2..];
            var slash = rest.IndexOf('/');
            var host = slash < 0 ? rest : rest[..slash];
            if (host.Length > 0 && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                return null;
            return slash < 0 ? "" : rest[slash..];
        }
        return text.Contains("://", StringComparison.Ordinal) ? null : text;
    }

    /// <summary>The path percent-decoded once, with a backslash read as <c>/</c> and the <c>/</c> before a drive letter removed; null when it holds a control character.</summary>
    private static string? DecodedPath(string text)
    {
        var decoded = Uri.UnescapeDataString(text).Replace('\\', '/');
        if (decoded.Any(char.IsControl))
            return null;
        if (decoded.Length >= 3 && decoded[0] == '/' && char.IsAsciiLetter(decoded[1]) && decoded[2] == ':')
            decoded = decoded[1..];
        return decoded;
    }

    /// <summary>
    /// For an absolute path, the part under <paramref name="repoRoot"/> in <paramref name="relative"/>. Returns <see cref="LocationKind.None"/> for the root
    /// itself, <see cref="LocationKind.Refused"/> for a path outside it, and null to go on with <paramref name="relative"/> (a relative path as given).
    /// </summary>
    private static LocationKind? WithoutRoot(string decoded, string repoRoot, out string relative)
    {
        relative = decoded;
        var isAbsolute = decoded.StartsWith('/') || (decoded.Length >= 2 && char.IsAsciiLetter(decoded[0]) && decoded[1] == ':');
        if (!isAbsolute)
            return null;
        var root = Path.GetFullPath(repoRoot).Replace('\\', '/').TrimEnd('/');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (root.Length == 0)
            return LocationKind.Refused;
        if (string.Equals(decoded.TrimEnd('/'), root, comparison))
            return LocationKind.None;
        if (!decoded.StartsWith(root + "/", comparison))
            return LocationKind.Refused;
        relative = decoded[(root.Length + 1)..];
        return null;
    }

    /// <summary>
    /// Joins the segments of a relative path with <c>/</c>, skipping empty and <c>.</c> segments. A <c>..</c> segment or a first segment that is a
    /// drive (<c>C:</c>) is refused, and a path with no segment left is <see cref="LocationKind.None"/>.
    /// </summary>
    private static LocationKind JoinSegments(string relative, out string file)
    {
        file = "";
        var segments = new List<string>();
        foreach (var segment in relative.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
                return LocationKind.Refused;
            segments.Add(segment);
        }
        if (segments.Count == 0)
            return LocationKind.None;
        if (segments[0].Length == 2 && char.IsAsciiLetter(segments[0][0]) && segments[0][1] == ':')
            return LocationKind.Refused;
        file = string.Join('/', segments);
        return LocationKind.Repository;
    }
}
