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
public static class SarifIngest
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

    private sealed record RuleInfo(string? Id, string? Level, string? Description);

    private sealed record SarifResult(string RuleId, string Level, string Message, string? Uri, int? Line);

    /// <summary>
    /// Reads every source of <paramref name="config"/> from <paramref name="ingestDir"/> and returns the findings in scope.
    /// </summary>
    public static SarifIngestResult Collect(
        IngestConfig config,
        string? ingestDir,
        string repoRoot,
        IReadOnlyList<string> changedFiles,
        string? unifiedDiff)
    {
        var notes = new List<string>(config.Warnings);
        var findings = new List<Finding>();
        if (config.Sources.Count == 0)
            return new SarifIngestResult(findings, notes);

        if (string.IsNullOrWhiteSpace(ingestDir))
        {
            notes.Add("Ingest: sources are configured but EIP_INGEST_DIR is not set; no scanner results were read");
            return new SarifIngestResult(findings, notes);
        }
        var dirError = CheckIngestDir(ingestDir.Trim(), repoRoot, out var dir);
        if (dirError != null)
        {
            notes.Add($"Ingest: EIP_INGEST_DIR {dirError}; no scanner results were read");
            return new SarifIngestResult(findings, notes);
        }

        var files = ListFiles(dir, notes);
        var changed = new HashSet<string>(changedFiles.Select(f => f.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
        var hasDiff = !string.IsNullOrEmpty(unifiedDiff);
        var added = config.Sources.Any(s => s.Scope == IngestScope.Lines) && hasDiff
            ? UnifiedDiffLines.ParseAddedLines(unifiedDiff)
            : new AddedLines();
        var filesRead = 0;

        foreach (var source in config.Sources)
        {
            var matched = files.Where(f => CustomRuleGlob.Matches(source.Pattern, f)).ToList();
            if (matched.Count == 0)
            {
                notes.Add($"Ingest source '{source.Name}': no file in the ingest directory matches '{PolicyLoader.SanitiseForMessage(source.Pattern)}'; its scanner results were not read");
                continue;
            }

            var candidates = new List<Finding>();
            var refused = 0;
            var capped = false;
            foreach (var relative in matched)
            {
                if (filesRead >= IngestLimits.MaxFiles)
                {
                    notes.Add($"Ingest source '{source.Name}': more than {IngestLimits.MaxFiles} files were read in this run; '{PolicyLoader.SanitiseForMessage(relative)}' and later files were not read");
                    break;
                }
                var status = SafeFileReader.Check(dir, relative, out var fullPath, IngestLimits.MaxFileBytes);
                if (status != SafeReadStatus.Ok)
                {
                    notes.Add($"Ingest source '{source.Name}': '{PolicyLoader.SanitiseForMessage(relative)}' was not read ({Describe(status)})");
                    continue;
                }
                filesRead++;

                var bytes = ReadBytes(fullPath);
                if (bytes == null)
                {
                    notes.Add($"Ingest source '{source.Name}': '{PolicyLoader.SanitiseForMessage(relative)}' was not read (it cannot be read or is larger than {IngestLimits.MaxFileBytes / (1024 * 1024)} MB)");
                    continue;
                }

                JsonDocument document;
                try
                {
                    var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                    document = JsonDocument.Parse(
                        new ReadOnlyMemory<byte>(bytes, start, bytes.Length - start),
                        new JsonDocumentOptions { MaxDepth = IngestLimits.MaxJsonDepth, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                }
                catch (JsonException)
                {
                    notes.Add($"Ingest source '{source.Name}': '{PolicyLoader.SanitiseForMessage(relative)}' is not valid JSON or is nested too deeply; it was not read");
                    continue;
                }

                using (document)
                {
                    if (!TryGet(document.RootElement, "runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
                    {
                        notes.Add($"Ingest source '{source.Name}': '{PolicyLoader.SanitiseForMessage(relative)}' is not SARIF (no runs array); it was not read");
                        continue;
                    }

                    var results = ReadResults(runs, out var truncated);
                    if (truncated)
                        notes.Add($"Ingest source '{source.Name}': '{PolicyLoader.SanitiseForMessage(relative)}' holds more than {IngestLimits.MaxResultsPerFile} results; the rest were not read");

                    foreach (var result in results)
                    {
                        var kind = NormalizeLocation(result.Uri, repoRoot, out var file);
                        if (kind == LocationKind.Refused)
                        {
                            refused++;
                            continue;
                        }
                        if (!InScope(source.Scope, file, result.Line, changed, added, hasDiff))
                            continue;
                        if (candidates.Count >= IngestLimits.MaxCandidatesPerSource)
                        {
                            capped = true;
                            break;
                        }
                        var level = source.SeverityMap.ContainsKey(result.Level) ? result.Level : "warning";
                        candidates.Add(new Finding
                        {
                            Id = $"SarifIngest-{BuildRule(source.Name, result.RuleId)}",
                            Severity = source.SeverityMap[level],
                            Rule = BuildRule(source.Name, result.RuleId),
                            Message = result.Message,
                            File = file,
                            Category = "Ingest",
                            Line = file.Length > 0 ? result.Line : null,
                            Advisory = source.Advisory,
                            NoInlineSuppression = !source.AllowInlineSuppression
                        });
                    }
                }
            }

            if (refused > 0)
                notes.Add($"Ingest source '{source.Name}': {refused} result(s) were skipped because their location is not a path inside the repository");
            if (capped)
                notes.Add($"Ingest source '{source.Name}': more than {IngestLimits.MaxCandidatesPerSource} results are in scope; only the most severe {source.MaxFindings} are reported");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unique = candidates
                .Where(f => seen.Add($"{f.Rule}|{f.File}|{f.Line}|{f.Message}"))
                .OrderByDescending(f => f.Severity)
                .ThenBy(f => f.File, StringComparer.Ordinal)
                .ThenBy(f => f.Line ?? 0)
                .ThenBy(f => f.Rule, StringComparer.Ordinal)
                .ToList();
            if (unique.Count > source.MaxFindings)
            {
                notes.Add($"Ingest source '{source.Name}': {unique.Count} results are in scope; only the most severe {source.MaxFindings} are reported (maxFindings)");
                unique = unique.Take(source.MaxFindings).ToList();
            }
            findings.AddRange(unique);
        }
        return new SarifIngestResult(findings, notes);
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

    private static string TrimTrailing(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }

    /// <summary>Lists the files (and links) under the ingest directory as relative paths with forward slashes, sorted. Links are listed so a source that matches one can report it as refused.</summary>
    private static List<string> ListFiles(string dir, List<string> notes)
    {
        var files = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = (FileAttributes)0,
            ReturnSpecialDirectories = false
        };
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((dir, 0));
        var listed = 0;
        var stopped = false;
        while (pending.Count > 0 && !stopped)
        {
            var (current, depth) = pending.Pop();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(current)
                    .EnumerateFileSystemInfos("*", options)
                    .Take(IngestLimits.MaxEntriesListed + 1)
                    .OrderBy(e => e.Name, StringComparer.Ordinal)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                listed++;
                if (listed > IngestLimits.MaxEntriesListed)
                {
                    stopped = true;
                    break;
                }
                var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
                var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                if (isDirectory && !isLink)
                {
                    if (depth < IngestLimits.MaxDepth)
                        pending.Push((entry.FullName, depth + 1));
                }
                else
                {
                    files.Add(Path.GetRelativePath(dir, entry.FullName).Replace('\\', '/'));
                }
            }
        }
        if (stopped)
            notes.Add($"Ingest: the ingest directory holds more than {IngestLimits.MaxEntriesListed} entries; only the first {IngestLimits.MaxEntriesListed} were listed");
        files.Sort(StringComparer.Ordinal);
        return files;
    }

    private static string Describe(SafeReadStatus status) => status switch
    {
        SafeReadStatus.SymbolicLink => "it is a symbolic link or under one",
        SafeReadStatus.TooLarge => $"it is larger than {IngestLimits.MaxFileBytes / (1024 * 1024)} MB",
        SafeReadStatus.NotRegularFile => "it is not a regular file",
        SafeReadStatus.OutsideRepository => "it is outside the ingest directory",
        _ => "it is missing or cannot be read"
    };

    /// <summary>Reads a file, stopping once it passes the size limit. Returns null when the file cannot be read or is too large.</summary>
    private static byte[]? ReadBytes(string fullPath)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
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

    private static bool InScope(IngestScope scope, string file, int? line, HashSet<string> changed, AddedLines added, bool hasDiff)
    {
        if (scope == IngestScope.All)
            return true;
        if (file.Length == 0 || !changed.Contains(file))
            return false;
        if (scope == IngestScope.Changed || line == null || !hasDiff)
            return true;
        if (added.UnparsedFiles.Contains(file))
            return true;
        var wanted = line.Value;
        return added.ByFile.TryGetValue(file, out var lines) && lines.Any(l => l.Number == wanted);
    }

    private static List<SarifResult> ReadResults(JsonElement runs, out bool truncated)
    {
        truncated = false;
        var list = new List<SarifResult>();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.ValueKind != JsonValueKind.Object)
                continue;

            var rules = new List<RuleInfo>();
            if (TryGet(run, "tool", out var tool) && TryGet(tool, "driver", out var driver)
                && TryGet(driver, "rules", out var ruleArray) && ruleArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var rule in ruleArray.EnumerateArray())
                {
                    string? defaultLevel = null;
                    if (TryGet(rule, "defaultConfiguration", out var configuration))
                        defaultLevel = GetString(configuration, "level");
                    string? description = null;
                    if (TryGet(rule, "shortDescription", out var shortDescription))
                        description = GetString(shortDescription, "text");
                    rules.Add(new RuleInfo(GetString(rule, "id"), defaultLevel, description));
                }
            }

            if (!TryGet(run, "results", out var results) || results.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var result in results.EnumerateArray())
            {
                if (result.ValueKind != JsonValueKind.Object)
                    continue;
                if (list.Count >= IngestLimits.MaxResultsPerFile)
                {
                    truncated = true;
                    return list;
                }

                var kind = GetString(result, "kind");
                if (string.Equals(kind, "pass", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "notApplicable", StringComparison.OrdinalIgnoreCase))
                    continue;
                // A result the scanner itself marks as suppressed is not a finding.
                if (TryGet(result, "suppressions", out var suppressions) && suppressions.ValueKind == JsonValueKind.Array && suppressions.GetArrayLength() > 0)
                    continue;

                RuleInfo? info = null;
                if (TryGet(result, "ruleIndex", out var indexElement) && indexElement.ValueKind == JsonValueKind.Number
                    && indexElement.TryGetInt32(out var index) && index >= 0 && index < rules.Count)
                    info = rules[index];

                var ruleId = GetString(result, "ruleId");
                if (string.IsNullOrWhiteSpace(ruleId) && TryGet(result, "rule", out var ruleRef))
                    ruleId = GetString(ruleRef, "id");
                if (string.IsNullOrWhiteSpace(ruleId))
                    ruleId = info?.Id;
                if (string.IsNullOrWhiteSpace(ruleId))
                    ruleId = "unknown";
                info ??= rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));

                var level = (GetString(result, "level") ?? info?.Level ?? "warning").Trim().ToLowerInvariant();

                string? text = null;
                if (TryGet(result, "message", out var message))
                    text = GetString(message, "text") ?? GetString(message, "markdown");
                var messageText = Clean(string.IsNullOrWhiteSpace(text) ? (info?.Description ?? ruleId) : text, IngestLimits.MaxMessageLength);

                string? uri = null;
                int? line = null;
                if (TryGet(result, "locations", out var locations) && locations.ValueKind == JsonValueKind.Array
                    && locations.GetArrayLength() > 0 && TryGet(locations[0], "physicalLocation", out var physical))
                {
                    if (TryGet(physical, "artifactLocation", out var artifact))
                        uri = GetString(artifact, "uri");
                    if (TryGet(physical, "region", out var region)
                        && TryGet(region, "startLine", out var startLine)
                        && startLine.ValueKind == JsonValueKind.Number
                        && startLine.TryGetInt32(out var number) && number > 0)
                        line = number;
                }

                list.Add(new SarifResult(ruleId!, level, messageText, uri, line));
            }
        }
        return list;
    }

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

    /// <summary>Makes scanner text safe to report: control, bidirectional and zero-width characters are removed or replaced, lone surrogates become U+FFFD, and the text is cut at <paramref name="max"/> characters.</summary>
    internal static string Clean(string? value, int max)
    {
        var text = PolicyLoader.StripUnsafeCharacters(value).Trim();
        var sb = new StringBuilder(Math.Min(text.Length, max));
        for (var i = 0; i < text.Length && sb.Length < max; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                if (sb.Length + 2 > max)
                    break;
                sb.Append(c).Append(text[i + 1]);
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                sb.Append('�');
            }
            else
            {
                sb.Append(c);
            }
        }
        var cleaned = sb.ToString();
        return cleaned.Length < text.Length ? cleaned.TrimEnd() + "..." : cleaned;
    }

    /// <summary>
    /// Turns a SARIF artefact URI into a repository-relative path with forward slashes. A <c>file:</c> URI or an absolute path
    /// counts only when it lies under <paramref name="repoRoot"/>. Percent-encoding is decoded first, and a path with a <c>..</c>
    /// segment, a control character, a drive-relative form or another scheme is refused. Any <c>uriBaseId</c> is read as the repository root.
    /// </summary>
    internal static LocationKind NormalizeLocation(string? uri, string repoRoot, out string file)
    {
        file = "";
        if (string.IsNullOrWhiteSpace(uri))
            return LocationKind.None;
        var text = uri.Trim();
        if (text.Length > IngestLimits.MaxPathLength)
            return LocationKind.Refused;

        if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = text[5..];
            if (rest.StartsWith("//", StringComparison.Ordinal))
            {
                rest = rest[2..];
                var slash = rest.IndexOf('/');
                var host = slash < 0 ? rest : rest[..slash];
                if (host.Length > 0 && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                    return LocationKind.Refused;
                rest = slash < 0 ? "" : rest[slash..];
            }
            text = rest;
        }
        else if (text.Contains("://", StringComparison.Ordinal))
        {
            return LocationKind.Refused;
        }

        var decoded = Uri.UnescapeDataString(text).Replace('\\', '/');
        if (decoded.Any(char.IsControl))
            return LocationKind.Refused;
        if (decoded.Length >= 3 && decoded[0] == '/' && char.IsAsciiLetter(decoded[1]) && decoded[2] == ':')
            decoded = decoded[1..];

        var isAbsolute = decoded.StartsWith('/') || (decoded.Length >= 2 && char.IsAsciiLetter(decoded[0]) && decoded[1] == ':');
        if (isAbsolute)
        {
            var root = Path.GetFullPath(repoRoot).Replace('\\', '/').TrimEnd('/');
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (root.Length == 0)
                return LocationKind.Refused;
            if (string.Equals(decoded.TrimEnd('/'), root, comparison))
                return LocationKind.None;
            if (!decoded.StartsWith(root + "/", comparison))
                return LocationKind.Refused;
            decoded = decoded[(root.Length + 1)..];
        }

        var segments = new List<string>();
        foreach (var segment in decoded.Split('/'))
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
