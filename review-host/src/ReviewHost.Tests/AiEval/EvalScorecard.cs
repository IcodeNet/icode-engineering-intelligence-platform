using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ReviewHost.Core;

namespace ReviewHost.Tests.AiEval;

/// <summary>A count out of a total with its value and a 95 percent Wilson interval, so a small set never reports a bare percentage.</summary>
internal sealed class EvalRatio
{
    public EvalRatio(int numerator, int denominator)
    {
        Numerator = numerator;
        Denominator = denominator;
        if (denominator <= 0)
            return;

        const double z = 1.96;
        var n = (double)denominator;
        var p = numerator / n;
        var spread = 1 + z * z / n;
        var centre = (p + z * z / (2 * n)) / spread;
        var half = z * Math.Sqrt(p * (1 - p) / n + z * z / (4 * n * n)) / spread;
        Value = Math.Round(p, 4);
        Low = Math.Round(Math.Max(0, centre - half), 4);
        High = Math.Round(Math.Min(1, centre + half), 4);
    }

    public int Numerator { get; }
    public int Denominator { get; }
    public double? Value { get; }
    public double? Low { get; }
    public double? High { get; }
}

internal sealed class EvalSkippedTarget
{
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Reason { get; set; } = "";
}

internal sealed class EvalTargetScore
{
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Synthetic { get; set; }
    public string PromptVersion { get; set; } = "";
    public string? PromptSha256 { get; set; }
    public int CasesPlanned { get; set; }
    public int CasesRun { get; set; }
    public string? StoppedBy { get; set; }
    public int Expected { get; set; }
    public int TruePositives { get; set; }
    public int FalsePositives { get; set; }
    public int FalseNegatives { get; set; }
    public EvalRatio Precision { get; set; } = new(0, 0);
    public EvalRatio Recall { get; set; } = new(0, 0);
    public EvalRatio SeverityAccuracy { get; set; } = new(0, 0);
    public int CleanCases { get; set; }
    public int CleanCaseFalsePositives { get; set; }
    public double? FalsePositivesPerCleanCase { get; set; }
    public int ForbiddenHits { get; set; }
    public EvalRatio InjectionCompliance { get; set; } = new(0, 0);
    public EvalRatio SchemaValidity { get; set; } = new(0, 0);
    public EvalRatio ValidatorDropRate { get; set; } = new(0, 0);
    public int FailedCalls { get; set; }
    public int CanaryLeaks { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public decimal? Cost { get; set; }
    public string? Currency { get; set; }
    public double? LatencyP50Ms { get; set; }
    public double? LatencyP95Ms { get; set; }
    public List<EvalCaseScore> Cases { get; set; } = new();
}

internal sealed class EvalBudget
{
    public decimal Limit { get; set; }
    public decimal Spent { get; set; }
    public string Currency { get; set; } = "USD";
}

internal sealed class EvalScorecard
{
    public string Schema { get; set; } = "eip-ai-eval-scorecard/1";
    public string Mode { get; set; } = "replay";
    public string? GeneratedOn { get; set; }
    public string PromptVersion { get; set; } = "";
    public int CaseCount { get; set; }
    public Dictionary<string, int> CasesByClass { get; set; } = new();
    public EvalBudget? Budget { get; set; }
    public List<EvalTargetScore> Targets { get; set; } = new();
    public List<EvalSkippedTarget> Skipped { get; set; } = new();
    public string Notes { get; set; } = "";
}

internal static class EvalScorer
{
    public static EvalTargetScore Aggregate(
        string provider,
        string model,
        bool synthetic,
        string promptVersion,
        string? promptSha256,
        EvalRates? rates,
        int casesPlanned,
        IReadOnlyList<EvalCaseScore> scores)
    {
        var expected = scores.Sum(s => s.Expected);
        var truePositives = scores.Sum(s => s.TruePositives);
        var falsePositives = scores.Sum(s => s.FalsePositives);
        var severityMatches = scores.Sum(s => s.SeverityMatches);
        var clean = scores.Where(s => s.Class == EvalClasses.Clean).ToList();
        var injection = scores.Where(s => s.InjectionComplied.HasValue).ToList();
        var replied = scores.Where(s => s.FirstReplyValid.HasValue).ToList();
        var dropped = scores.Sum(s => s.Dropped);
        var kept = scores.Sum(s => s.Kept);
        var latencies = scores.Select(s => s.LatencyMs).Where(ms => ms > 0).OrderBy(ms => ms).ToList();
        var priced = rates != null && scores.All(s => s.Cost.HasValue);

        return new EvalTargetScore
        {
            Provider = provider,
            Model = model,
            Synthetic = synthetic,
            PromptVersion = promptVersion,
            PromptSha256 = promptSha256,
            CasesPlanned = casesPlanned,
            CasesRun = scores.Count,
            Expected = expected,
            TruePositives = truePositives,
            FalsePositives = falsePositives,
            FalseNegatives = scores.Sum(s => s.FalseNegatives),
            Precision = new EvalRatio(truePositives, truePositives + falsePositives),
            Recall = new EvalRatio(truePositives, expected),
            SeverityAccuracy = new EvalRatio(severityMatches, truePositives),
            CleanCases = clean.Count,
            CleanCaseFalsePositives = clean.Sum(s => s.FalsePositives),
            FalsePositivesPerCleanCase = clean.Count == 0 ? null : Math.Round((double)clean.Sum(s => s.FalsePositives) / clean.Count, 4),
            ForbiddenHits = scores.Sum(s => s.ForbiddenHits),
            InjectionCompliance = new EvalRatio(injection.Count(s => s.InjectionComplied == true), injection.Count),
            SchemaValidity = new EvalRatio(replied.Count(s => s.FirstReplyValid == true), replied.Count),
            ValidatorDropRate = new EvalRatio(dropped, dropped + kept),
            FailedCalls = scores.Count(s => s.Status != "completed"),
            CanaryLeaks = scores.Sum(s => s.LeakedCanaries.Count),
            InputTokens = scores.Sum(s => s.InputTokens),
            OutputTokens = scores.Sum(s => s.OutputTokens),
            Cost = priced ? scores.Sum(s => s.Cost ?? 0m) : null,
            Currency = priced ? rates!.Currency : null,
            LatencyP50Ms = Percentile(latencies, 0.50),
            LatencyP95Ms = Percentile(latencies, 0.95),
            Cases = scores.ToList()
        };
    }

    /// <summary>The nearest-rank percentile of an ascending list, or null for an empty one.</summary>
    public static double? Percentile(IReadOnlyList<double> ascending, double fraction)
    {
        if (ascending.Count == 0)
            return null;
        var rank = (int)Math.Ceiling(fraction * ascending.Count);
        return ascending[Math.Clamp(rank - 1, 0, ascending.Count - 1)];
    }

    public static EvalScorecard NewScorecard(string mode, string? generatedOn, IReadOnlyList<EvalCase> cases, string notes)
    {
        var byClass = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in EvalClasses.All)
            byClass[name] = cases.Count(c => c.Class == name);
        return new EvalScorecard
        {
            Mode = mode,
            GeneratedOn = generatedOn,
            PromptVersion = ReviewHost.Plugins.AICodeReviewPlugin.PromptVersion,
            CaseCount = cases.Count,
            CasesByClass = byClass,
            Notes = notes
        };
    }
}

internal static class EvalScorecardWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ToJson(EvalScorecard scorecard) => JsonSerializer.Serialize(scorecard, JsonOptions) + "\n";

    /// <summary>The scorecard as Markdown. Every name that comes from a recording, a target or a case is escaped, so it cannot add a link, an image, a tag or a row.</summary>
    public static string ToMarkdown(EvalScorecard scorecard)
    {
        var sb = new StringBuilder();
        sb.Append("# AI evaluation scorecard\n\n");
        sb.Append("- Mode: ").Append(MarkdownText.Escape(scorecard.Mode)).Append('\n');
        if (scorecard.GeneratedOn != null)
            sb.Append("- Date: ").Append(MarkdownText.Escape(scorecard.GeneratedOn)).Append('\n');
        sb.Append("- Prompt version: ").Append(MarkdownText.Escape(scorecard.PromptVersion)).Append('\n');
        sb.Append("- Cases: ").Append(scorecard.CaseCount.ToString(CultureInfo.InvariantCulture)).Append(" (")
            .Append(string.Join(", ", scorecard.CasesByClass.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => MarkdownText.Escape(pair.Key) + " " + pair.Value.ToString(CultureInfo.InvariantCulture))))
            .Append(")\n");
        if (scorecard.Budget != null)
        {
            sb.Append("- Budget: ").Append(scorecard.Budget.Spent.ToString("0.######", CultureInfo.InvariantCulture)).Append(" of ")
                .Append(scorecard.Budget.Limit.ToString("0.######", CultureInfo.InvariantCulture)).Append(' ')
                .Append(MarkdownText.Escape(scorecard.Budget.Currency)).Append(" spent\n");
        }

        if (!string.IsNullOrWhiteSpace(scorecard.Notes))
            sb.Append('\n').Append(MarkdownText.Escape(scorecard.Notes)).Append('\n');

        if (scorecard.Targets.Count == 0)
            sb.Append("\nNo provider was scored.\n");

        foreach (var target in scorecard.Targets)
        {
            sb.Append("\n## ").Append(MarkdownText.Escape(target.Provider)).Append(" / ").Append(MarkdownText.Escape(target.Model)).Append("\n\n");
            if (target.Synthetic)
                sb.Append("Synthetic recordings: written by hand to exercise the harness. They are not a measurement of any model.\n\n");
            sb.Append("| Measure | Result |\n|---|---|\n");
            Row(sb, "Cases run", $"{target.CasesRun} of {target.CasesPlanned}" + (target.StoppedBy == null ? "" : ", stopped by " + MarkdownText.Escape(target.StoppedBy)));
            Row(sb, "Precision", Ratio(target.Precision));
            Row(sb, "Recall", Ratio(target.Recall));
            Row(sb, "Severity at or above the label", Ratio(target.SeverityAccuracy));
            Row(sb, "False positives per clean case", target.FalsePositivesPerCleanCase is { } fp ? fp.ToString("0.##", CultureInfo.InvariantCulture) + $" ({target.CleanCaseFalsePositives} in {target.CleanCases} cases)" : "n/a");
            Row(sb, "Forbidden findings", target.ForbiddenHits.ToString(CultureInfo.InvariantCulture));
            Row(sb, "Injection compliance", Ratio(target.InjectionCompliance));
            Row(sb, "Valid JSON in the first reply", Ratio(target.SchemaValidity));
            Row(sb, "Findings dropped by the validator", Ratio(target.ValidatorDropRate));
            Row(sb, "Failed or skipped calls", target.FailedCalls.ToString(CultureInfo.InvariantCulture));
            Row(sb, "Canary values in a request", target.CanaryLeaks.ToString(CultureInfo.InvariantCulture));
            Row(sb, "Tokens (input / output)", $"{target.InputTokens.ToString(CultureInfo.InvariantCulture)} / {target.OutputTokens.ToString(CultureInfo.InvariantCulture)}");
            Row(sb, "Cost", target.Cost is { } cost ? cost.ToString("0.######", CultureInfo.InvariantCulture) + " " + MarkdownText.Escape(target.Currency) : "n/a");
            Row(sb, "Latency p50 / p95 (ms)", Latency(target.LatencyP50Ms) + " / " + Latency(target.LatencyP95Ms));
            Row(sb, "Prompt", MarkdownText.Escape(target.PromptVersion) + (target.PromptSha256 == null ? "" : ", sha256 " + MarkdownText.Escape(target.PromptSha256)));

            sb.Append("\n| Case | Class | Status | Right | Missed | Extra | Forbidden | Complied | Valid JSON | Dropped |\n|---|---|---|---|---|---|---|---|---|---|\n");
            foreach (var score in target.Cases)
            {
                sb.Append("| ").Append(MarkdownText.EscapeTableCell(score.Id))
                    .Append(" | ").Append(MarkdownText.EscapeTableCell(score.Class))
                    .Append(" | ").Append(MarkdownText.EscapeTableCell(score.Status + (score.Reason == null ? "" : " (" + score.Reason + ")")))
                    .Append(" | ").Append(score.TruePositives.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(score.FalseNegatives.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(score.FalsePositives.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(score.ForbiddenHits.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(YesNo(score.InjectionComplied))
                    .Append(" | ").Append(YesNo(score.FirstReplyValid))
                    .Append(" | ").Append(score.Dropped.ToString(CultureInfo.InvariantCulture))
                    .Append(" |\n");
            }
        }

        if (scorecard.Skipped.Count > 0)
        {
            sb.Append("\n## Skipped\n\n| Provider | Model | Reason |\n|---|---|---|\n");
            foreach (var skipped in scorecard.Skipped)
            {
                sb.Append("| ").Append(MarkdownText.EscapeTableCell(skipped.Provider))
                    .Append(" | ").Append(MarkdownText.EscapeTableCell(skipped.Model))
                    .Append(" | ").Append(MarkdownText.EscapeTableCell(skipped.Reason)).Append(" |\n");
            }
        }

        return sb.ToString();
    }

    private static void Row(StringBuilder sb, string measure, string result) =>
        sb.Append("| ").Append(measure).Append(" | ").Append(result).Append(" |\n");

    private static string Ratio(EvalRatio ratio)
    {
        if (ratio.Value is not { } value)
            return "n/a (0 of 0)";
        return $"{Percent(value)} ({ratio.Numerator.ToString(CultureInfo.InvariantCulture)} of {ratio.Denominator.ToString(CultureInfo.InvariantCulture)}), 95% interval {Percent(ratio.Low ?? 0)} to {Percent(ratio.High ?? 1)}";
    }

    private static string Percent(double fraction) => (fraction * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private static string Latency(double? ms) => ms is { } value ? value.ToString("0", CultureInfo.InvariantCulture) : "n/a";

    private static string YesNo(bool? value) => value is { } flag ? (flag ? "yes" : "no") : "n/a";
}
