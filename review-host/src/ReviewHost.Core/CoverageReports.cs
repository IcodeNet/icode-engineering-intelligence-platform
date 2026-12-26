using System.Globalization;
using System.Text;
using System.Xml;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Limits on the coverage reports that the changed-line coverage check reads. A report is input from the pull request's own build, so every part of it is capped.</summary>
public static class CoverageLimits
{
    /// <summary>Largest report read, in bytes (16 MB). A larger one is skipped with a note.</summary>
    public const long MaxReportBytes = 16L * 1024 * 1024;

    /// <summary>Most reports read in one run; the rest are skipped with a note.</summary>
    public const int MaxReports = 20;

    /// <summary>Most entries (files and folders) looked at while finding reports; past it the search stops with a note.</summary>
    public const int MaxEntriesListed = 20000;

    /// <summary>Deepest folder level searched below the fixed start of a glob.</summary>
    public const int MaxDepth = 12;

    /// <summary>Most <c>&lt;source&gt;</c> folders read from one Cobertura report.</summary>
    public const int MaxSources = 50;

    /// <summary>Longest path read from a report, in characters; a longer one is ignored.</summary>
    public const int MaxPathLength = 1000;

    /// <summary>Longest LCOV line read, in characters; a longer one is ignored.</summary>
    public const int MaxLcovLineLength = 4000;
}

/// <summary>The format of a coverage report.</summary>
public enum CoverageFormat
{
    /// <summary>Cobertura XML: <c>&lt;class filename="..."&gt;</c> elements with <c>&lt;line number="..." hits="..."/&gt;</c> children.</summary>
    Cobertura,
    /// <summary>LCOV tracefile: <c>SF:</c> records with <c>DA:line,hits</c> entries, ended by <c>end_of_record</c>.</summary>
    Lcov
}

/// <summary>
/// One parsed coverage report: per source file path as the report writes it, the hit count of each executable line (a line the report lists).
/// <see cref="Sources"/> are the Cobertura <c>&lt;source&gt;</c> folders that relative file names are relative to (empty for LCOV).
/// </summary>
public sealed class CoverageReport
{
    public CoverageReport(CoverageFormat format) => Format = format;

    public CoverageFormat Format { get; }

    public List<string> Sources { get; } = [];

    /// <summary>Hit counts by line number, per file path as written in the report. A line listed twice keeps the higher count.</summary>
    public Dictionary<string, Dictionary<int, long>> Files { get; } = new(StringComparer.Ordinal);

    internal void AddLine(string file, int line, long hits)
    {
        if (!Files.TryGetValue(file, out var lines))
            Files[file] = lines = new Dictionary<int, long>();
        lines[line] = lines.TryGetValue(line, out var old) ? Math.Max(old, hits) : hits;
    }
}

/// <summary>
/// Reads Cobertura XML and LCOV coverage reports. Nothing here throws on bad input: a report that cannot be read gives null. The XML reader
/// refuses document type definitions, so an entity cannot expand or point at another file. <paramref name="keep"/> on each method decides which
/// file paths are kept, so a large report holds only the files that a check needs.
/// </summary>
public static class CoverageReportParser
{
    /// <summary>The format of <paramref name="text"/>: Cobertura when it starts (after white space and a byte order mark) with <c>&lt;</c>, otherwise LCOV.</summary>
    public static CoverageFormat Detect(string text) =>
        text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<') ? CoverageFormat.Cobertura : CoverageFormat.Lcov;

    /// <summary>Parses a report of either format, or returns null when it is not a readable report of the detected format.</summary>
    public static CoverageReport? Parse(string text, Func<string, bool>? keep = null) =>
        Detect(text) == CoverageFormat.Cobertura ? ParseCobertura(text, keep) : ParseLcov(text, keep);

    /// <summary>Parses a Cobertura XML report, or returns null when the XML is not well formed, has a document type, or its root is not <c>coverage</c>.</summary>
    public static CoverageReport? ParseCobertura(string text, Func<string, bool>? keep = null)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
            MaxCharactersInDocument = CoverageLimits.MaxReportBytes,
        };
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "coverage")
                return null;
            var report = new CoverageReport(CoverageFormat.Cobertura);
            ReadCoberturaElements(reader, report, keep);
            return report;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static void ReadCoberturaElements(XmlReader reader, CoverageReport report, Func<string, bool>? keep)
    {
        string? file = null;
        // ReadElementContentAsString leaves the reader on the node after </source>,
        // so the next Read() must be skipped once, or a following <source> is lost.
        var alreadyOnNext = false;
        while (alreadyOnNext || reader.Read())
        {
            alreadyOnNext = false;
            if (reader.NodeType != XmlNodeType.Element)
                continue;
            switch (reader.LocalName)
            {
                case "source":
                    AddSource(report, reader.ReadElementContentAsString());
                    alreadyOnNext = !reader.EOF;
                    break;
                case "class":
                    file = KeptPath(reader.GetAttribute("filename"), keep);
                    break;
                case "line" when file != null:
                    AddCoberturaLine(report, file, reader.GetAttribute("number"), reader.GetAttribute("hits"));
                    break;
            }
        }
    }

    private static void AddSource(CoverageReport report, string source)
    {
        var trimmed = source.Trim();
        if (trimmed.Length > 0 && trimmed.Length <= CoverageLimits.MaxPathLength && report.Sources.Count < CoverageLimits.MaxSources)
            report.Sources.Add(trimmed);
    }

    // The path as the report writes it, spaces included, as the diff reader keeps them: a file name may end with a space.
    private static string? KeptPath(string? path, Func<string, bool>? keep)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > CoverageLimits.MaxPathLength)
            return null;
        return keep == null || keep(path) ? path : null;
    }

    private static void AddCoberturaLine(CoverageReport report, string file, string? number, string? hits)
    {
        if (TryLine(number, out var line) && TryHits(hits, out var count))
            report.AddLine(file, line, count);
    }

    /// <summary>Parses an LCOV tracefile, or returns null when it has no <c>SF:</c> record.</summary>
    public static CoverageReport? ParseLcov(string text, Func<string, bool>? keep = null)
    {
        var lcov = new LcovReader(keep);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
            lcov.Read(raw);
        return lcov.SawRecord ? lcov.Report : null;
    }

    /// <summary>Reads an LCOV tracefile one line at a time for <see cref="ParseLcov"/>.</summary>
    private sealed class LcovReader(Func<string, bool>? keep)
    {
        private string? _file;

        public CoverageReport Report { get; } = new(CoverageFormat.Lcov);
        public bool SawRecord { get; private set; }

        public void Read(string raw)
        {
            if (raw.Length > CoverageLimits.MaxLcovLineLength)
            {
                // An over-long SF: line still starts a new record, so the lines after it are not credited to the previous file.
                if (raw.AsSpan().TrimStart().StartsWith("SF:", StringComparison.Ordinal))
                    StartRecord(null);
                return;
            }
            var line = raw.Trim();
            // Only the line break goes from the path of an SF: line: a space at its end is part of the file name.
            if (line.StartsWith("SF:", StringComparison.Ordinal))
                StartRecord(KeptPath(raw.TrimStart()[3..].TrimEnd('\r'), keep));
            else if (line == "end_of_record")
                _file = null;
            else if (_file != null && line.StartsWith("DA:", StringComparison.Ordinal))
                AddLcovLine(Report, _file, line[3..]);
        }

        private void StartRecord(string? file)
        {
            SawRecord = true;
            _file = file;
        }
    }

    private static void AddLcovLine(CoverageReport report, string file, string data)
    {
        var parts = data.Split(',');
        if (parts.Length >= 2 && TryLine(parts[0], out var line) && TryHits(parts[1], out var hits))
            report.AddLine(file, line, hits);
    }

    private static bool TryLine(string? text, out int line) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out line) && line > 0;

    // A hit count is a whole number of at least 0; some tools write a decimal or a very large count, which is read as covered when above zero.
    private static bool TryHits(string? text, out long hits)
    {
        hits = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out hits))
            return true;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0 || double.IsNaN(value))
            return false;
        hits = value > 0 ? 1 : 0;
        return true;
    }
}

/// <summary>
/// Turns the paths that coverage reports write into repository paths. Reports are often written on another machine or from another folder,
/// so each path is first normalised: back slashes become forward slashes, and empty and <c>.</c> parts are dropped. A Cobertura file name that
/// is not absolute is also tried joined to each of the report's <c>&lt;source&gt;</c> folders. Then two rules apply, in order:
/// <list type="number">
/// <item><b>Strip a prefix.</b> A path relative to the repository root is used as it is. From an absolute path (one that starts with <c>/</c>, <c>\</c>
/// or a drive letter), leading folders are dropped one at a time until what is left names a file in the checkout, so
/// <c>/home/runner/work/acme-orders/acme-orders/src/Orders/Cart.cs</c> becomes <c>src/Orders/Cart.cs</c>. The first (longest) path that exists wins,
/// so a report entry for <c>legacy/src/Orders/Cart.cs</c> is never taken for <c>src/Orders/Cart.cs</c>.</item>
/// <item><b>Match a suffix.</b> When no prefix gives a file in the checkout (for example <c>Orders/Cart.cs</c>, relative to a folder that the
/// report does not name), the path matches the one changed file that ends with it at a folder boundary, ignoring letter case. When several changed
/// files end with it, it is ambiguous and not used.</item>
/// </list>
/// Lines that several entries give for one file are merged: a line counts as run when any entry ran it.
/// </summary>
public static class CoveragePathMatcher
{
    /// <summary>The parts of a path, as compared: forward slashes, no empty or <c>.</c> parts.</summary>
    public static string[] Parts(string path) =>
        path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();

    /// <summary>The file name (last part) of a path, for a quick test before the full match.</summary>
    public static string FileName(string path) => Parts(path) is { Length: > 0 } parts ? parts[^1] : "";

    /// <summary>True when <paramref name="path"/> ends with all of <paramref name="suffix"/> at a folder boundary, ignoring letter case.</summary>
    public static bool EndsWith(string[] path, string[] suffix)
    {
        if (suffix.Length == 0 || suffix.Length > path.Length)
            return false;
        for (var i = 1; i <= suffix.Length; i++)
        {
            if (!string.Equals(path[^i], suffix[^i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The hit counts per line of each changed file that a report names, keyed by the changed file's path. <paramref name="ambiguous"/> counts the
    /// report paths that matched more than one changed file by suffix and so were not used.
    /// </summary>
    public static Dictionary<string, Dictionary<int, long>> Map(string repoRoot, IReadOnlyList<CoverageReport> reports, IReadOnlyCollection<string> changedFiles, out int ambiguous)
    {
        var changed = new HashSet<string>(changedFiles, StringComparer.Ordinal);
        var changedParts = changedFiles.Select(f => (File: f, Parts: Parts(f))).ToList();
        var result = new Dictionary<string, Dictionary<int, long>>(StringComparer.Ordinal);
        ambiguous = 0;
        foreach (var report in reports)
        {
            foreach (var (file, lines) in report.Files)
            {
                var target = Resolve(repoRoot, Variants(file, report.Sources), changedParts, out var isAmbiguous);
                ambiguous += isAmbiguous ? 1 : 0;
                if (target != null && changed.Contains(target))
                    Merge(result, target, lines);
            }
        }
        return result;
    }

    // The repository path of a report entry by the two rules, or null.
    private static string? Resolve(string repoRoot, List<(string[] Parts, bool Absolute)> variants, List<(string File, string[] Parts)> changed, out bool ambiguous)
    {
        ambiguous = false;
        foreach (var (parts, absolute) in variants)
        {
            if (StripPrefix(repoRoot, parts, absolute ? parts.Length : 1) is { } existing)
                return existing;
        }
        var matches = changed.Where(c => variants.Any(v => EndsWith(c.Parts, v.Parts))).Select(c => c.File).Distinct().ToList();
        ambiguous = matches.Count > 1;
        return matches.Count == 1 ? matches[0] : null;
    }

    // An absolute path may lose any leading folders; a relative one is tried only as it is, from the repository root.
    private static List<(string[] Parts, bool Absolute)> Variants(string file, IReadOnlyList<string> sources)
    {
        // The file name as written comes first, so a repository-relative name that exists wins over a source-joined one,
        // as the cookbook's matching order says; the source-joined forms are fallbacks.
        var variants = new List<(string[], bool)> { (Parts(file), IsAbsolute(file)) };
        if (!IsAbsolute(file))
            variants.AddRange(sources.Select(s => (Parts(s + "/" + file), IsAbsolute(s))));
        return variants;
    }

    // The longest tail of the parts, dropping at most maxDropped - 1 leading parts, that names a regular file inside the checkout reached through no symbolic link.
    private static string? StripPrefix(string repoRoot, string[] parts, int maxDropped)
    {
        for (var start = 0; start < Math.Min(maxDropped, parts.Length); start++)
        {
            var tail = parts.Skip(start).ToArray();
            if (tail.Contains(".."))
                continue;
            var candidate = string.Join('/', tail);
            if (SafeFileReader.Check(repoRoot, candidate, out _, long.MaxValue) == SafeReadStatus.Ok)
                return candidate;
        }
        return null;
    }

    private static bool IsAbsolute(string path) =>
        path.StartsWith('/') || path.StartsWith('\\') || (path.Length > 1 && path[1] == ':');

    private static void Merge(Dictionary<string, Dictionary<int, long>> result, string target, Dictionary<int, long> lines)
    {
        if (!result.TryGetValue(target, out var merged))
            result[target] = merged = new Dictionary<int, long>();
        foreach (var (line, hits) in lines)
            merged[line] = merged.TryGetValue(line, out var old) ? Math.Max(old, hits) : hits;
    }
}

/// <summary>
/// Finds coverage reports in the checkout from globs. The search starts at the fixed folders at the front of each glob (<c>coverage/</c> for
/// <c>coverage/**/lcov.info</c>), goes at most <see cref="CoverageLimits.MaxDepth"/> levels down, never follows a symbolic link, and skips
/// <c>.git</c> and <c>node_modules</c> folders. It looks at no more than <see cref="CoverageLimits.MaxEntriesListed"/> entries in all.
/// </summary>
public static class CoverageReportFinder
{
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules" };

    /// <summary>The repository-relative paths (forward slashes, sorted) of the files that match a glob. <paramref name="truncated"/> is true when the search stopped at a limit.</summary>
    public static IReadOnlyList<string> Find(string repoRoot, IReadOnlyList<string> globs, out bool truncated)
    {
        truncated = false;
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var budget = new int[] { CoverageLimits.MaxEntriesListed };
        foreach (var glob in globs)
        {
            var start = FixedStart(glob);
            if (Walk(repoRoot, start, glob, found, budget))
                truncated = true;
        }
        return found.ToList();
    }

    /// <summary>The folders at the front of a glob before its first wildcard, for example <c>coverage</c> for <c>coverage/**/lcov.info</c>. Empty for a glob that starts with a wildcard.</summary>
    public static string FixedStart(string glob)
    {
        var parts = glob.Replace('\\', '/').Split('/');
        var fixedParts = parts.Take(parts.Length - 1).TakeWhile(p => p.IndexOfAny(['*', '?']) < 0 && p != "..").Where(p => p.Length > 0 && p != ".");
        return string.Join('/', fixedParts);
    }

    // Returns true when the search stopped at the entry limit or the depth limit.
    private static bool Walk(string repoRoot, string start, string glob, SortedSet<string> found, int[] budget)
    {
        if (start.Length > 0 && SafeFileReader.Check(repoRoot, start, out _, long.MaxValue) != SafeReadStatus.NotRegularFile)
            return false;
        var root = Path.GetFullPath(repoRoot);
        var pending = new Stack<(string Relative, int Depth)>();
        pending.Push((start, 0));
        var stopped = false;
        while (pending.Count > 0)
        {
            var (relative, depth) = pending.Pop();
            foreach (var entry in Entries(Path.Combine(root, relative)))
            {
                if (--budget[0] < 0)
                    return true;
                var path = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
                if (IsLink(entry))
                    continue;
                if (entry is DirectoryInfo)
                    stopped |= Push(pending, entry.Name, path, depth);
                else if (CustomRuleGlob.Matches(glob, path))
                    found.Add(path);
            }
        }
        return stopped;
    }

    // Queues a folder to search; returns true when it lies past the depth limit and is left out.
    private static bool Push(Stack<(string, int)> pending, string name, string path, int depth)
    {
        if (SkippedFolders.Contains(name))
            return false;
        if (depth + 1 > CoverageLimits.MaxDepth)
            return true;
        pending.Push((path, depth + 1));
        return false;
    }

    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget != null;

    private static List<FileSystemInfo> Entries(string folder)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false };
            return new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options).Take(CoverageLimits.MaxEntriesListed + 1)
                .OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>
    /// Reads a report found by <see cref="Find"/> with the checks of <see cref="SafeFileReader"/> (inside the checkout, no symbolic link on the way,
    /// a regular file) and a size cap of <see cref="CoverageLimits.MaxReportBytes"/>. Returns null with the status when it cannot be read.
    /// </summary>
    public static string? ReadReport(string repoRoot, string relativePath, out SafeReadStatus status)
    {
        status = SafeFileReader.Check(repoRoot, relativePath, out var full, CoverageLimits.MaxReportBytes);
        if (status != SafeReadStatus.Ok)
            return null;
        try
        {
            using var stream = SafeFileReader.OpenForRead(full, out var opened);
            if (stream == null)
            {
                status = opened;
                return null;
            }
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[8192];
            var text = new StringBuilder();
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (text.Length + read > CoverageLimits.MaxReportBytes)
                {
                    status = SafeReadStatus.TooLarge;
                    return null;
                }
                text.Append(buffer, 0, read);
            }
            return text.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status = SafeReadStatus.Missing;
            return null;
        }
    }
}
