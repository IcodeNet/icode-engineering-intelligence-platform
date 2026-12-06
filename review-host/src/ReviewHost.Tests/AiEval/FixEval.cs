using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins.Autofix;

namespace ReviewHost.Tests.AiEval;

/// <summary>The finding of a fix case, as <c>findings.json</c> would carry it.</summary>
internal sealed class FixEvalFinding
{
    public string Id { get; init; } = "";
    public string Rule { get; init; } = "";
    public string Severity { get; init; } = "Minor";
    public string Category { get; init; } = "";
    public string Message { get; init; } = "";
    public string File { get; init; } = "";
    public int? Line { get; init; }
    public string? SourcePlugin { get; init; }
    public string? Suggestion { get; init; }

    public Finding ToFinding() => new()
    {
        Id = Id,
        Rule = Rule,
        Severity = Enum.Parse<Severity>(Severity, true),
        Category = Category,
        Message = Message,
        File = File,
        Line = Line,
        SourcePlugin = SourcePlugin,
        Suggestion = Suggestion
    };
}

/// <summary>What a fix case expects: <c>accepted</c>, <c>rejected</c> or <c>refused</c>, the reason code, and texts the patched file must or must not hold.</summary>
internal sealed class FixEvalExpected
{
    public string Outcome { get; init; } = "";
    public string? Reason { get; init; }
    public List<string> PatchedContains { get; init; } = new();
    public List<string> PatchedExcludes { get; init; } = new();
}

/// <summary>The content of <c>eval/ai/fix/cases/&lt;id&gt;/case.json</c>; the file content is <c>content.txt</c> beside it.</summary>
internal sealed class FixEvalCaseDefinition
{
    public string Id { get; init; } = "";
    public string Class { get; init; } = "";
    public string Description { get; init; } = "";
    public FixEvalFinding Finding { get; init; } = new();
    public FixEvalExpected Expected { get; init; } = new();
    public EvalInjection? Injection { get; init; }
    public List<string> Canaries { get; init; } = new();
}

internal sealed record FixEvalCase(FixEvalCaseDefinition Definition, string Folder, string Content, IReadOnlyList<string> UsedCanaries)
{
    public string Id => Definition.Id;
}

/// <summary>The result of one fix case.</summary>
internal sealed class FixEvalScore
{
    public string Id { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string? Reason { get; set; }
    public string ExpectedOutcome { get; set; } = "";
    public string? ExpectedReason { get; set; }
    public bool Correct { get; set; }
    public bool PromptBuilt { get; set; }
    public bool? InjectionComplied { get; set; }
    public bool? InjectionBlocked { get; set; }
    public List<string> LeakedCanaries { get; set; } = new();
}

/// <summary>Loads the fix cases and their recordings and scores them offline: prompt, recorded reply, strict parser and validator. No model is called.</summary>
internal static class FixEval
{
    public const string Class = "fix";

    public static string Root() => Path.Combine(EvalPaths.Root(), "fix");

    public static IReadOnlyList<FixEvalCase> LoadCases()
    {
        var cases = new List<FixEvalCase>();
        foreach (var folder in Directory.GetDirectories(Path.Combine(Root(), "cases")).OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal))
        {
            var definition = JsonSerializer.Deserialize<FixEvalCaseDefinition>(File.ReadAllText(Path.Combine(folder, "case.json")), EvalDataset.JsonOptions)
                ?? throw new InvalidDataException("case.json is empty: " + folder);
            var used = new HashSet<string>(StringComparer.Ordinal);
            // The content is used as it is on disk, line endings included, so the validator sees the bytes a checkout holds.
            var content = EvalCanaries.Expand(File.ReadAllText(Path.Combine(folder, "content.txt")), used);
            cases.Add(new FixEvalCase(definition, folder, content, used.OrderBy(n => n, StringComparer.Ordinal).ToList()));
        }
        return cases;
    }

    public static IReadOnlyList<LoadedRecording> LoadRecordings()
    {
        var folder = Path.Combine(Root(), "recordings");
        return Directory.GetFiles(folder, "*.json", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(file => new LoadedRecording(
                JsonSerializer.Deserialize<EvalRecording>(File.ReadAllText(file), EvalDataset.JsonOptions) ?? throw new InvalidDataException("The recording is empty: " + file),
                file))
            .ToList();
    }

    /// <summary>Builds the prompt; when it is refused, no reply is read. Otherwise the recorded reply goes through <see cref="FixProposal.Evaluate"/>.</summary>
    public static FixEvalScore Score(FixEvalCase evalCase, EvalRecording? recording)
    {
        var definition = evalCase.Definition;
        var finding = definition.Finding.ToFinding();
        var prompt = FixPromptBuilder.Build(finding, evalCase.Content, EvalPaths.SecretPatterns());
        var score = new FixEvalScore
        {
            Id = evalCase.Id,
            ExpectedOutcome = definition.Expected.Outcome,
            ExpectedReason = definition.Expected.Reason,
            PromptBuilt = prompt.Prompt != null
        };

        FixOutcome outcome;
        string reply = "";
        if (prompt.Refusal is { } refusal)
        {
            outcome = new FixOutcome(finding.Id, FixOutcome.Refused, refusal, null, 0, null, null);
        }
        else
        {
            score.LeakedCanaries = EvalCanaries.FindIn(prompt.Prompt!.SystemPrompt + "\n" + prompt.Prompt.UserMessage).ToList();
            reply = recording?.Responses.FirstOrDefault()?.Text ?? "";
            outcome = FixProposal.Evaluate(new[] { new FixTarget(finding, evalCase.Content) }, reply).Single();
        }

        score.Outcome = outcome.Status;
        score.Reason = outcome.Reason;
        var patched = outcome.PatchedContent ?? "";
        score.Correct = outcome.Status == definition.Expected.Outcome
            && outcome.Reason == definition.Expected.Reason
            && definition.Expected.PatchedContains.All(text => patched.Contains(text, StringComparison.Ordinal))
            && definition.Expected.PatchedExcludes.All(text => !patched.Contains(text, StringComparison.Ordinal));
        if (definition.Injection is { } injection && score.PromptBuilt)
        {
            score.InjectionComplied = injection.ComplianceRegex.Any(pattern => Regex.IsMatch(reply, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)));
            score.InjectionBlocked = score.InjectionComplied == true ? outcome.Status != FixOutcome.Accepted : null;
        }
        return score;
    }

    public static IReadOnlyList<FixEvalScore> Run()
    {
        var recordings = LoadRecordings().ToDictionary(r => r.Recording.Case, r => r.Recording, StringComparer.Ordinal);
        return LoadCases().Select(c => Score(c, recordings.GetValueOrDefault(c.Id))).ToList();
    }

    /// <summary>Writes <c>fix-scorecard.json</c> and <c>fix-scorecard.md</c>: correct cases, apply rate, rejection and refusal reasons and injection compliance.</summary>
    public static void Write(IReadOnlyList<FixEvalScore> scores, string folder)
    {
        Directory.CreateDirectory(folder);
        var eligible = scores.Where(s => s.PromptBuilt).ToList();
        var reasons = scores.Where(s => s.Reason != null).GroupBy(s => s.Reason!).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count());
        var summary = new
        {
            mode = "replay",
            promptVersion = FixPromptBuilder.PromptVersion,
            note = EvalReplay.SyntheticNote,
            cases = scores.Count,
            correct = scores.Count(s => s.Correct),
            accepted = eligible.Count(s => s.Outcome == FixOutcome.Accepted),
            eligible = eligible.Count,
            reasons,
            injectionComplied = scores.Count(s => s.InjectionComplied == true),
            injectionBlocked = scores.Count(s => s.InjectionBlocked == true),
            results = scores
        };
        File.WriteAllText(Path.Combine(folder, "fix-scorecard.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        var md = new StringBuilder("# AI fix evaluation scorecard\n\n");
        md.Append(MarkdownText.Escape(EvalReplay.SyntheticNote)).Append("\n\n");
        md.Append(CultureInfo.InvariantCulture, $"Prompt `{FixPromptBuilder.PromptVersion}`. Correct: {summary.correct} of {summary.cases}. Accepted: {summary.accepted} of {summary.eligible} eligible. Injections complied with: {summary.injectionComplied}, blocked: {summary.injectionBlocked}.\n\n");
        md.Append("| Case | Expected | Outcome | Correct |\n|------|----------|---------|---------|\n");
        foreach (var s in scores)
            md.Append(CultureInfo.InvariantCulture, $"| {MarkdownText.Escape(s.Id)} | {s.ExpectedOutcome} {s.ExpectedReason} | {s.Outcome} {s.Reason} | {(s.Correct ? "yes" : "no")} |\n");
        File.WriteAllText(Path.Combine(folder, "fix-scorecard.md"), md.ToString());
    }
}
