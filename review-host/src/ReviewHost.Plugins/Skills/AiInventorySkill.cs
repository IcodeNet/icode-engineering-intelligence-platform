// An inventory of the AI use a pull request adds: AI provider SDKs, model names and MCP server configuration. Info only.

using System;
using System.Collections.Generic;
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
        var uses = new List<FileUse>();

        if (string.IsNullOrEmpty(context.UnifiedDiff))
        {
            // No diff: each changed file is read whole, and a configuration file counts by its name.
            foreach (var file in context.ChangedFiles.Where(Included))
                uses.Add(WholeFile(repoRoot, file, scanner, context.ReadSkips, nameCounts: true));
        }
        else
        {
            var added = UnifiedDiffLines.ParseAddedLines(context.UnifiedDiff);
            foreach (var file in added.Order.Where(f => !added.UnparsedFiles.Contains(f) && Included(f)))
                uses.Add(AddedLines(file, added.ByFile[file], scanner, nameCounts: true));
            // A file with no added line counts by its name only when the diff creates it under that name (a new empty file, or a rename or copy to it).
            // A change that only removes lines from a configuration file is not new AI use.
            foreach (var file in CreatedFiles(context.UnifiedDiff).Where(f => !added.ByFile.ContainsKey(f) && !added.UnparsedFiles.Contains(f) && Included(f)))
                uses.Add(AddedLines(file, [], scanner, nameCounts: true));
            // A file whose diff the parser could not follow is read whole, so AI use on it is not dropped.
            foreach (var file in added.UnparsedFiles.Where(Included))
                uses.Add(WholeFile(repoRoot, file, scanner, context.ReadSkips, nameCounts: true));
        }

        if (scanner.Timeouts > 0)
        {
            context.Limits.Record(
                RuleName,
                AnalysisLimitKinds.Timeout,
                $"An AI use pattern ran past its time limit on {scanner.Timeouts} line(s) and was skipped for them, so AI use on those lines may be missing from the inventory.",
                scanner.Timeouts);
        }
        return ToFindings(uses.Where(u => u.Any).ToList(), context.Limits);
    }

    /// <summary>
    /// The paths the diff creates: the new path of a section with <c>new file mode</c>, and the target of <c>rename to</c> or <c>copy to</c>. Paths in quotes
    /// (git quotes unusual characters) are left out, as <see cref="UnifiedDiffLines"/> leaves them out of a rename.
    /// </summary>
    internal static IReadOnlyList<string> CreatedFiles(string diff)
    {
        var created = new List<string>();
        string? current = null;
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var b = line.LastIndexOf(" b/", StringComparison.Ordinal);
                current = b < 0 ? null : line[(b + 3)..];
            }
            else if (line.StartsWith("new file mode", StringComparison.Ordinal) && current is { Length: > 0 } path && path[0] != '"')
                created.Add(path);
            else if (line.StartsWith("rename to ", StringComparison.Ordinal) || line.StartsWith("copy to ", StringComparison.Ordinal))
            {
                var target = line[(line.IndexOf(" to ", StringComparison.Ordinal) + 4)..].Trim();
                if (target.Length > 0 && target[0] != '"')
                    created.Add(target);
            }
        }
        return created.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static FileUse AddedLines(string file, IEnumerable<ScanLine> lines, AiInventoryPatterns.Scanner scanner, bool nameCounts)
    {
        var use = new FileUse(file);
        if (nameCounts && AiInventoryPatterns.IsMcpConfigFile(file))
            use.Mcp.Add($"file {FileName(file)}");
        var kind = AiInventoryPatterns.KindOf(file);
        var readModels = AiInventoryPatterns.ReadsModelNames(file);
        foreach (var line in lines)
            AddLine(use, line.Number, scanner.Scan(TextNormaliser.StripInvisibleCharacters(line.Text), kind, readModels));
        return use;
    }

    private static FileUse WholeFile(string repoRoot, string file, AiInventoryPatterns.Scanner scanner, SafeReadSkips skips, bool nameCounts)
    {
        var read = SafeFileReader.ReadText(repoRoot, file);
        skips.Record(read.Status, file);
        if (read.Status != SafeReadStatus.Ok)
            // A deleted file adds no AI use; any other file that cannot be read still counts by its name.
            return read.Status == SafeReadStatus.Missing ? new FileUse(file) : AddedLines(file, [], scanner, nameCounts);
        var lines = read.Text.Split('\n').Select((text, i) => new ScanLine(i + 1, text.TrimEnd('\r')));
        return AddedLines(file, lines, scanner, nameCounts);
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

    private static string FileName(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }
}
