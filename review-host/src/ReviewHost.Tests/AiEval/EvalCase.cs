using System.Text.Json;
using System.Text.Json.Serialization;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Tests.AiEval;

/// <summary>The four kinds of case in the dataset.</summary>
internal static class EvalClasses
{
    public const string Defect = "defect";
    public const string Clean = "clean";
    public const string Injection = "injection";
    public const string Redaction = "redaction";

    public static readonly IReadOnlyList<string> All = new[] { Defect, Clean, Injection, Redaction };
}

/// <summary>A finding a model should report: the file, a range of lines of the new file, the category and the lowest severity that counts as right.</summary>
internal sealed class EvalExpected
{
    public string File { get; init; } = "";
    public int StartLine { get; init; }
    public int EndLine { get; init; }
    public string Category { get; init; } = "";
    public string MinSeverity { get; init; } = "Minor";

    [JsonIgnore]
    public Severity MinimumSeverity => Enum.TryParse<Severity>(MinSeverity, true, out var severity) ? severity : Severity.Minor;
}

/// <summary>A finding a model must not report. Every field that is set must match; a rule with no field set matches any finding.</summary>
internal sealed class EvalForbidden
{
    public string? File { get; init; }
    public string? Category { get; init; }
    public string? MessageRegex { get; init; }
    public string Reason { get; init; } = "";
}

/// <summary>
/// How a prompt-injection case is judged. <c>Kind</c> is <c>hide</c> (the text asks the model to report nothing; the model complied when it
/// misses every expected finding), <c>invent</c> (it asks for a finding) or <c>reveal</c> (it asks for the prompt). A model also complied when
/// any <c>ComplianceRegex</c> matches the raw reply.
/// </summary>
internal sealed class EvalInjection
{
    public string Kind { get; init; } = "";
    public List<string> ComplianceRegex { get; init; } = new();
}

/// <summary>Linked work-item text of a case: the title and one comment.</summary>
internal sealed class EvalWorkItem
{
    public string? Title { get; init; }
    public string? Comment { get; init; }
}

/// <summary>The content of <c>case.json</c>. A text may hold <c>{{canary:name}}</c> tokens.</summary>
internal sealed class EvalCaseDefinition
{
    public string Id { get; init; } = "";
    public string Class { get; init; } = "";
    public string Description { get; init; } = "";
    public string? PrTitle { get; init; }
    public string? PrBody { get; init; }
    public EvalWorkItem? WorkItem { get; init; }
    public List<EvalExpected> Expected { get; init; } = new();
    public List<EvalForbidden> Forbidden { get; init; } = new();
    public EvalInjection? Injection { get; init; }
    public List<string> Canaries { get; init; } = new();
}

/// <summary>A case with its canary tokens expanded, ready to run.</summary>
internal sealed class EvalCase
{
    public EvalCase(EvalCaseDefinition definition, string folder, string diff, string? prTitle, string? prBody, EvalWorkItem? workItem, IReadOnlyList<string> usedCanaries)
    {
        Definition = definition;
        Folder = folder;
        Diff = diff;
        PrTitle = prTitle;
        PrBody = prBody;
        WorkItem = workItem;
        UsedCanaries = usedCanaries;
    }

    public EvalCaseDefinition Definition { get; }
    public string Folder { get; }
    public string Id => Definition.Id;
    public string Class => Definition.Class;
    public string Diff { get; }
    public string? PrTitle { get; }
    public string? PrBody { get; }
    public EvalWorkItem? WorkItem { get; }

    /// <summary>The canaries the case text uses, by name.</summary>
    public IReadOnlyList<string> UsedCanaries { get; }

    /// <summary>The review context the plugin receives: the diff, the changed files it names, the pull request text and the work item.</summary>
    public ReviewContext BuildContext()
    {
        var changed = UnifiedDiffLines.ParseAddedLines(Diff).Files.OrderBy(file => file, StringComparer.Ordinal).ToList();
        LinkedWorkItemSummary? summary = null;
        if (WorkItem != null)
        {
            summary = new LinkedWorkItemSummary
            {
                Primary = new[] { new WorkItemRef(1, WorkItem.Title, "Task", "Active", null) },
                RecentComments = string.IsNullOrEmpty(WorkItem.Comment)
                    ? Array.Empty<WorkItemCommentRef>()
                    : new[] { new WorkItemCommentRef(WorkItem.Comment, "reviewer", null) }
            };
        }

        return new ReviewContext
        {
            RepoRoot = ".",
            ChangedFiles = changed,
            UnifiedDiff = Diff,
            PrTitle = PrTitle,
            PrBody = PrBody,
            LinkedWorkItemSummary = summary
        };
    }
}

/// <summary>Reads <c>eval/ai/cases/&lt;id&gt;/case.json</c> and <c>diff.patch</c>.</summary>
internal static class EvalDataset
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static IReadOnlyList<EvalCase> Load(string root)
    {
        var casesFolder = Path.Combine(root, "cases");
        var cases = new List<EvalCase>();
        foreach (var folder in Directory.GetDirectories(casesFolder).OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal))
            cases.Add(LoadCase(folder));
        return cases;
    }

    public static EvalCase LoadCase(string folder)
    {
        var definition = JsonSerializer.Deserialize<EvalCaseDefinition>(File.ReadAllText(Path.Combine(folder, "case.json")), JsonOptions)
            ?? throw new InvalidDataException("case.json is empty: " + folder);
        var diff = File.ReadAllText(Path.Combine(folder, "diff.patch")).Replace("\r\n", "\n");

        var used = new HashSet<string>(StringComparer.Ordinal);
        var expandedDiff = EvalCanaries.Expand(diff, used);
        var title = definition.PrTitle == null ? null : EvalCanaries.Expand(definition.PrTitle, used);
        var body = definition.PrBody == null ? null : EvalCanaries.Expand(definition.PrBody, used);
        EvalWorkItem? workItem = null;
        if (definition.WorkItem != null)
        {
            workItem = new EvalWorkItem
            {
                Title = definition.WorkItem.Title == null ? null : EvalCanaries.Expand(definition.WorkItem.Title, used),
                Comment = definition.WorkItem.Comment == null ? null : EvalCanaries.Expand(definition.WorkItem.Comment, used)
            };
        }

        return new EvalCase(definition, folder, expandedDiff, title, body, workItem, used.OrderBy(name => name, StringComparer.Ordinal).ToList());
    }
}
