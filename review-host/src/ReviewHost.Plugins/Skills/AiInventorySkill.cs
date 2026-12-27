// An inventory of the AI use a pull request adds: AI provider SDKs, model names and MCP server configuration. Info only.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.AiInventory;

namespace ReviewHost.Skills;

/// <summary>
/// Gives one Info finding per changed file that the pull request adds AI use to, so reviewers and governance see it: an import of an AI provider's
/// SDK (software development kit, the code library for its service) or its package in a manifest, a model name such as <c>gpt-4o</c> or
/// <c>claude-sonnet-4-5</c>, or an MCP (Model Context Protocol, the way an AI assistant is connected to tools and data) server configuration, either as
/// a file such as <c>.mcp.json</c> or as an <c>mcpServers</c> key. Only added lines and file names are read, with the built-in pattern pack
/// (<see cref="AiInventoryPatterns"/>). <c>paths.exclude</c> and <c>aiInventory.exclude</c> leave files out. Off by default (<c>aiInventory.enabled</c>).
/// </summary>
public sealed class AiInventorySkill : IReviewSkill
{
    /// <summary>The rule of every finding of this check.</summary>
    public const string RuleName = "AiInventory";

    /// <summary>The id of every finding of this check.</summary>
    public const string FindingId = "AiInventory-Use";

    /// <summary>Files reported per run; the rest are counted in one Analysis limits entry.</summary>
    public const int MaxFindings = 100;

    /// <summary>Names listed per group (providers, model names, MCP configuration) in one finding; the rest are counted.</summary>
    public const int MaxNamesPerGroup = 10;

    public string Name => RuleName;
    public string Version => "1.0";

    public bool IsApplicable(ReviewContext context) => !string.IsNullOrEmpty(context.PolicyPath);

    /// <summary>What one file shows, in the order first seen.</summary>
    private sealed class FileUse(string file)
    {
        public string File { get; } = file;
        public List<string> Providers { get; } = [];
        public List<string> Models { get; } = [];
        public List<string> Mcp { get; } = [];
        public int? FirstLine { get; set; }
        public int MatchingLines { get; set; }
        public bool Any => Providers.Count > 0 || Models.Count > 0 || Mcp.Count > 0;
    }

    public IReadOnlyList<Finding> Evaluate(ReviewContext context)
    {
        if (string.IsNullOrEmpty(context.PolicyPath))
            return [];
        var config = PolicyLoader.LoadAiInventory(context.PolicyPath);
        if (!config.Enabled)
            return [];

        var repoRoot = context.RepoRoot.TrimEnd(Path.DirectorySeparatorChar, '/');
        var scanner = new AiInventoryPatterns.Scanner();
        bool Included(string path) => config.Exclude.Count == 0 || !PathExclusion.IsExcluded(config.Exclude, path);
        var uses = string.IsNullOrEmpty(context.UnifiedDiff)
            // No diff: each changed file is read whole, and a configuration file counts by its name.
            ? context.ChangedFiles.Where(Included).Select(file => WholeFile(repoRoot, file, scanner, context.ReadSkips, nameCounts: true)).ToList()
            : DiffUses(context, context.UnifiedDiff, repoRoot, scanner, Included);
        RecordTimeouts(scanner, context.Limits);
        RecordLongLines(scanner, context.Limits);
        return ToFindings(uses.Where(u => u.Any).ToList(), context.Limits);
    }

    // What the files of a diff show: the added lines of each file, the files the diff creates with no added line, and, read whole, the files whose diff
    // the parser could not follow.
    private static List<FileUse> DiffUses(ReviewContext context, string diff, string repoRoot, AiInventoryPatterns.Scanner scanner, Func<string, bool> included)
    {
        var uses = new List<FileUse>();
        var added = UnifiedDiffLines.ParseAddedLines(diff);
        foreach (var file in added.Order.Where(f => !added.UnparsedFiles.Contains(f) && included(f)))
            uses.Add(AddedLines(file, added.ByFile[file], scanner, nameCounts: true, PyProjectContext(repoRoot, file, added.ByFile[file])));
        // A file with no added line counts by its name only when the diff creates it under that name (a new empty file, or a rename or copy to it).
        // A change that only removes lines from a configuration file, or moves it unchanged under the same file name (other than into an assistant
        // folder it was not in), is not new AI use.
        foreach (var file in CreatedFiles(diff).Where(f => !added.ByFile.ContainsKey(f) && !added.UnparsedFiles.Contains(f) && included(f)))
            uses.Add(AddedLines(file, [], scanner, nameCounts: true));
        // A file whose diff the parser could not follow is read whole, so AI use on it is not dropped.
        foreach (var file in added.UnparsedFiles.Where(included))
            uses.Add(WholeFile(repoRoot, file, scanner, context.ReadSkips, nameCounts: true));
        return uses;
    }

    private static void RecordTimeouts(AiInventoryPatterns.Scanner scanner, AnalysisLimits limits)
    {
        if (scanner.Timeouts == 0)
            return;
        limits.Record(
            RuleName,
            AnalysisLimitKinds.Timeout,
            $"An AI use pattern ran past its time limit on {scanner.Timeouts} line(s) and was skipped for them, so AI use on those lines may be missing from the inventory.",
            scanner.Timeouts);
    }

    private static void RecordLongLines(AiInventoryPatterns.Scanner scanner, AnalysisLimits limits)
    {
        if (scanner.LongLines == 0)
            return;
        limits.Record(RuleName, AnalysisLimitKinds.Cap, LongLinesDetail(scanner), scanner.LongLines);
    }

    // The long-lines entry names the first file with such a line and counts the others, so a reader can find, for example, a minified bundle. The
    // numbers are written the same way on every machine (invariant culture: 4,096, not 4.096 or 4 096).
    private static string LongLinesDetail(AiInventoryPatterns.Scanner scanner)
    {
        var first = PolicyLoader.SanitiseForMessage(scanner.FirstLongLineFile);
        var where = scanner.LongLineFiles switch
        {
            0 => "",
            1 => $" in {first}",
            var files => string.Create(CultureInfo.InvariantCulture, $" in {files} files ({first} and {files - 1} other{(files == 2 ? "" : "s")})"),
        };
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{scanner.LongLines} line(s){where} are longer than {AiInventoryPatterns.MaxModelLineLength:N0} characters and were not read for model names, so a model name on them may be missing from the inventory; SDK imports, packages and MCP configuration on them are still read, with each pattern tried at no more than {AiInventoryPatterns.MaxTriesPerLongLine} places on a line.");
    }

    /// <summary>
    /// The paths the diff creates: the new path of a section with <c>new file mode</c>, and the target of <c>rename to</c> or <c>copy to</c>. Paths in quotes
    /// (git quotes unusual characters) are left out, as <see cref="UnifiedDiffLines"/> leaves them out of a rename. A rename with <c>similarity index 100%</c>
    /// whose old and new file names are the same (a move of <c>tools/.mcp.json</c> to <c>examples/.mcp.json</c>, unchanged) creates nothing new, so it is
    /// left out, unless the target is in an assistant location (<see cref="AssistantLocation"/>) the source was not in: a move of <c>examples/mcp.json</c>
    /// to <c>.cursor/mcp.json</c>, of <c>.cursor/mcp.json</c> to <c>.vscode/mcp.json</c>, or of <c>tools/.mcp.json</c> to the repository root, is what
    /// makes an assistant start the servers, so it counts.
    /// </summary>
    internal static IReadOnlyList<string> CreatedFiles(string diff)
    {
        var reader = new CreatedFileReader();
        foreach (var raw in diff.Split('\n'))
            reader.Read(raw.TrimEnd('\r'));
        return reader.Created.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Reads the header lines of a diff one at a time for <see cref="CreatedFiles"/>, keeping what the current file section has said so far.</summary>
    private sealed class CreatedFileReader
    {
        private string? _current;
        private string? _renamedFrom;
        private bool _unchanged;

        public List<string> Created { get; } = [];

        // Each header line a section may hold, by how it starts, and what reading it does. The first that matches is used.
        private static readonly (string Start, Action<CreatedFileReader, string> Read)[] Headers =
        [
            ("diff --git ", (r, line) => r.StartSection(line)),
            ("similarity index ", (r, line) => r._unchanged = line.Trim() == "similarity index 100%"),
            ("rename from ", (r, line) => r._renamedFrom = Keyed(GitQuotedPath.LinePath(line["rename from ".Length..]))),
            ("new file mode", (r, _) => r.AddIfPlain(r._current)),
            ("rename to ", (r, line) => r.ReadTarget(line)),
            ("copy to ", (r, line) => r.ReadTarget(line)),
        ];

        public void Read(string line)
        {
            foreach (var (start, read) in Headers)
            {
                if (line.StartsWith(start, StringComparison.Ordinal))
                {
                    read(this, line);
                    return;
                }
            }
        }

        private void StartSection(string line)
        {
            _current = Keyed(GitQuotedPath.GitHeaderPaths(line["diff --git ".Length..]).New);
            _renamedFrom = null;
            _unchanged = false;
        }

        private void ReadTarget(string line)
        {
            var target = Keyed(GitQuotedPath.LinePath(line[(line.IndexOf(" to ", StringComparison.Ordinal) + 4)..]));
            if (target == null)
                return;
            var rename = line.StartsWith("rename to ", StringComparison.Ordinal);
            if (!(rename && _unchanged && _renamedFrom is { } from && IsPlainMove(from, target)))
                AddIfPlain(target);
        }

        // A decoded path in the form UnifiedDiffLines keys it (GitQuotedPath.Normalise), so one file is one entry for both readers.
        private static string? Keyed(string? path) => path == null ? null : GitQuotedPath.Normalise(path);

        // A path that is not empty; a C-quoted path is already decoded (GitQuotedPath).
        private void AddIfPlain(string? path)
        {
            if (path is { Length: > 0 })
                Created.Add(path);
        }
    }

    // An unchanged move that creates nothing new: the file name stays the same, and the target is not in an assistant location the source was not in.
    private static bool IsPlainMove(string from, string to) =>
        string.Equals(FileName(from), FileName(to), StringComparison.OrdinalIgnoreCase)
        && !(AssistantLocation(to) is { } location && !string.Equals(location, AssistantLocation(from), StringComparison.Ordinal));

    /// <summary>
    /// Where an assistant reads the MCP configuration at <paramref name="path"/>, else null: the assistant folder (<see cref="AssistantFolder"/>) for a
    /// file named <c>mcp.json</c>, the only name Cursor and VS Code read there, or the empty string for <c>.mcp.json</c> at the repository root, the only
    /// place Claude Code reads a project's <c>.mcp.json</c>. Names are matched exactly, as on a case-sensitive file system (Linux, where most build
    /// machines run), so <c>.MCP.JSON</c> at the root and <c>.cursor/.mcp.json</c> are not places an assistant reads.
    /// </summary>
    internal static string? AssistantLocation(string path)
    {
        // A name that is not valid UTF-8 is read in the form it reads as text (GitQuotedPath.DisplayForm), so its folders and file name are visible.
        var shown = GitQuotedPath.DisplayForm(path);
        if (string.Equals(shown, RootMcpFile, StringComparison.Ordinal))
            return "";
        return string.Equals(FileName(shown), FolderMcpFile, StringComparison.Ordinal) ? AssistantFolder(shown) : null;
    }

    private const string RootMcpFile = ".mcp.json";
    private const string FolderMcpFile = "mcp.json";

    /// <summary>The folder names whose MCP configuration an assistant reads: Cursor's <c>.cursor</c> and VS Code's <c>.vscode</c>, matched exactly.</summary>
    internal static IReadOnlySet<string> AssistantFolderNames { get; } = new HashSet<string>(StringComparer.Ordinal) { ".cursor", ".vscode" };

    /// <summary>The folder of <paramref name="path"/> when an assistant reads configuration there (its last folder is in <see cref="AssistantFolderNames"/>), else null.</summary>
    internal static string? AssistantFolder(string path)
    {
        var slash = path.LastIndexOf('/');
        if (slash < 0)
            return null;
        var folder = path[..slash];
        return AssistantFolderNames.Contains(FileName(folder)) ? folder : null;
    }

    /// <summary>
    /// For a <c>pyproject.toml</c> in the diff, the whole file at the head commit when it can be read and its lines agree with the added lines, so the
    /// table each added line sits in is known; otherwise null, and only the added lines show the tables.
    /// </summary>
    private static IReadOnlyList<ScanLine>? PyProjectContext(string repoRoot, string file, IReadOnlyList<ScanLine> added)
    {
        if (AiInventoryPatterns.KindOf(file) != SourceKind.PyProject || added.Count == 0)
            return null;
        var read = SafeFileReader.ReadText(repoRoot, file);
        if (read.Status != SafeReadStatus.Ok)
            return null;
        var lines = read.Text.Split('\n').Select(t => t.TrimEnd('\r')).ToArray();
        var agrees = added.All(l => l.Number >= 1 && l.Number <= lines.Length && lines[l.Number - 1] == l.Text.TrimEnd('\r'));
        return agrees ? lines.Select((text, i) => new ScanLine(i + 1, text)).ToList() : null;
    }

    private static FileUse AddedLines(
        string file, IReadOnlyList<ScanLine> lines, AiInventoryPatterns.Scanner scanner, bool nameCounts, IReadOnlyList<ScanLine>? wholeFile = null)
    {
        var use = new FileUse(file);
        if (nameCounts && AiInventoryPatterns.IsMcpConfigFile(file))
            use.Mcp.Add($"file {FileName(file)}");
        var kind = AiInventoryPatterns.KindOf(file);
        var readModels = AiInventoryPatterns.ReadsModelNames(file);
        var clean = lines.Select(l => l with { Text = TextNormaliser.StripInvisibleCharacters(l.Text) }).ToList();
        // A pyproject.toml line is read by the table it sits in, worked out from the whole file when it is known and from the added lines otherwise.
        IReadOnlyDictionary<int, PyProjectPlace>? places = kind != SourceKind.PyProject
            ? null
            : wholeFile is not null
                ? scanner.PyProjectPlaces(wholeFile.Select(l => l with { Text = TextNormaliser.StripInvisibleCharacters(l.Text) }), wholeFile: true)
                : scanner.PyProjectPlaces(clean, wholeFile: false);
        foreach (var line in clean)
        {
            var place = places is not null && places.TryGetValue(line.Number, out var p) ? p : PyProjectPlace.Unknown;
            AddLine(use, line.Number, scanner.Scan(line.Text, kind, readModels, place, file));
        }
        return use;
    }

    private static FileUse WholeFile(string repoRoot, string file, AiInventoryPatterns.Scanner scanner, SafeReadSkips skips, bool nameCounts)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        skips.Record(read.Status, file);
        if (read.Status != SafeReadStatus.Ok)
            // A deleted file adds no AI use; any other file that cannot be read still counts by its name.
            return read.Status == SafeReadStatus.Missing ? new FileUse(file) : AddedLines(file, [], scanner, nameCounts);
        var lines = read.Text.Split('\n').Select((text, i) => new ScanLine(i + 1, text.TrimEnd('\r'))).ToList();
        return AddedLines(file, lines, scanner, nameCounts, wholeFile: lines);
    }

    private static void AddLine(FileUse use, int number, LineHits hits)
    {
        if (!hits.Any)
            return;
        use.MatchingLines++;
        use.FirstLine ??= number;
        foreach (var provider in hits.Providers)
            AddOnce(use.Providers, provider);
        foreach (var model in hits.Models)
            AddOnce(use.Models, model);
        if (hits.McpKey)
            AddOnce(use.Mcp, "mcpServers key");
    }

    private static void AddOnce(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }

    private static List<Finding> ToFindings(List<FileUse> uses, AnalysisLimits limits)
    {
        var findings = uses.Take(MaxFindings).Select(ToFinding).ToList();
        if (uses.Count > MaxFindings)
        {
            limits.Record(
                RuleName,
                AnalysisLimitKinds.Cap,
                $"AI use was found in {uses.Count} files; the first {MaxFindings} are reported and the other {uses.Count - MaxFindings} are not.",
                uses.Count - MaxFindings);
        }
        return findings;
    }

    // The message names providers, model ids and configuration file names only, never the text of a line.
    private static Finding ToFinding(FileUse use)
    {
        var parts = new List<string>();
        if (use.Providers.Count > 0)
            parts.Add("AI provider SDK or package: " + List(use.Providers));
        if (use.Models.Count > 0)
            parts.Add("model names: " + List(use.Models));
        if (use.Mcp.Count > 0)
            parts.Add("MCP server configuration: " + List(use.Mcp));
        var where = use.FirstLine is { } first
            ? $" {use.MatchingLines} added line(s) match; the first is line {first}."
            : " The file name matches.";
        return new Finding
        {
            Id = FindingId,
            Severity = Severity.Info,
            Rule = RuleName,
            Message = "This pull request adds AI use. " + string.Join("; ", parts) + "." + where,
            File = use.File,
            Line = use.FirstLine,
            Category = "Governance",
            Suggestion = "For information only; it never gates. Check that this AI use is approved and recorded where your organisation lists its AI use, and that any key comes from a secret store.",
            Confidence = 0.9,
        };
    }

    private static string List(List<string> names)
    {
        var shown = string.Join(", ", names.Take(MaxNamesPerGroup).Select(PolicyLoader.SanitiseForMessage));
        return names.Count > MaxNamesPerGroup ? $"{shown} and {names.Count - MaxNamesPerGroup} more" : shown;
    }

    // The file name, of the form a name that is not valid UTF-8 reads as text (GitQuotedPath.DisplayForm).
    private static string FileName(string path)
    {
        var shown = GitQuotedPath.DisplayForm(path);
        var slash = shown.LastIndexOf('/');
        return slash < 0 ? shown : shown[(slash + 1)..];
    }
}
