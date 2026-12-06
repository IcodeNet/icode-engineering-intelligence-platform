using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Plugins.Autofix;

/// <summary>The findings of a review run's <c>findings.json</c>, as a fix run reads them, or why the file cannot be read.</summary>
public sealed record FixFindingsFile(IReadOnlyList<Finding> Findings, string? HeadSha, int? PullRequest, string? Repository, string? RunId, string? Error)
{
    /// <summary>The largest <c>findings.json</c> that is read, in bytes.</summary>
    public const long MaxBytes = 32L * 1024 * 1024;

    /// <summary>The most findings that are read; a file with more is refused before any eligibility check.</summary>
    public const int MaxFindings = 5000;

    private static readonly Regex FingerprintV2 = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>True when <paramref name="id"/> is a v2 fingerprint: 32 lower-case hexadecimal characters.</summary>
    public static bool IsFindingId(string? id) => id != null && FingerprintV2.IsMatch(id);

    /// <summary>
    /// Reads <paramref name="path"/>. Each finding gets its v2 fingerprint (<c>fingerprintV2</c>) as <see cref="Finding.Id"/>, the id that <c>/eip fix</c> names; a finding
    /// without a well-formed one keeps an empty id and cannot be requested, but still counts as a finding of the run (a secret finding without one still blocks its neighbours).
    /// A severity that cannot be read counts as <c>Blocker</c>, so the finding is never eligible.
    /// </summary>
    public static FixFindingsFile Read(string path)
    {
        static FixFindingsFile Fail(string error) => new(Array.Empty<Finding>(), null, null, null, null, error);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return Fail("findings.json is missing");
            if (info.Length > MaxBytes)
                return Fail("findings.json is over the size limit");
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "schemaVersion") is not { } version || version.Split('.')[0] != "1")
                return Fail("findings.json is not of schema major 1");
            if (!root.TryGetProperty("findings", out var list) || list.ValueKind != JsonValueKind.Array)
                return Fail("findings.json has no findings array");
            if (list.GetArrayLength() > MaxFindings)
                return Fail("findings.json holds more than 5000 findings");

            var findings = new List<Finding>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var fingerprint = Text(item, "fingerprintV2");
                findings.Add(new Finding
                {
                    Id = IsFindingId(fingerprint) ? fingerprint! : "",
                    Severity = Enum.TryParse<Severity>(Text(item, "severity"), true, out var severity) && Enum.IsDefined(severity) ? severity : Severity.Blocker,
                    Rule = Text(item, "Rule") ?? "",
                    Message = Text(item, "Message") ?? "",
                    File = Text(item, "File") ?? "",
                    Category = Text(item, "Category") ?? "",
                    Line = item.TryGetProperty("Line", out var line) && line.ValueKind == JsonValueKind.Number && line.TryGetInt32(out var number) ? number : null,
                    Suggestion = Text(item, "Suggestion"),
                    FingerprintV2 = fingerprint,
                    IsSuppressed = item.TryGetProperty("IsSuppressed", out var suppressed) && suppressed.ValueKind == JsonValueKind.True,
                    SourcePlugin = Text(item, "sourcePlugin"),
                    IsSecret = item.TryGetProperty("secret", out var secret) && secret.ValueKind == JsonValueKind.True,
                    // Only the presence of a deterministic fix matters here: such a finding goes through suggestions instead.
                    Fix = item.TryGetProperty("fix", out var fix) && fix.ValueKind == JsonValueKind.Object
                        ? new FindingFix { StartLine = 0, EndLine = 0, ReplacementText = "" }
                        : null
                });
            }
            int? pullRequest = root.TryGetProperty("pullRequest", out var pr) && pr.ValueKind == JsonValueKind.Number && pr.TryGetInt32(out var prNumber) ? prNumber : null;
            return new FixFindingsFile(findings, Text(root, "headSha"), pullRequest, Text(root, "repository"), Text(root, "runId"), null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return Fail("findings.json is not readable JSON");
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>The facts of a fix run that are not results: where the findings came from and who asked.</summary>
public sealed record FixRunContext
{
    public string? Repository { get; init; }
    public int? PullRequest { get; init; }
    public string? HeadSha { get; init; }

    /// <summary>The run id of the review run whose <c>findings.json</c> was read.</summary>
    public string? ReviewRunId { get; init; }

    /// <summary>The login of the maintainer who asked for the fix, when the caller passes one.</summary>
    public string? RequestedBy { get; init; }
}

/// <summary>
/// Writes <c>fix-proposals.json</c> (accepted patches and per-finding outcomes) and <c>fix-summary.json</c> (outcomes without pull request content), both with the
/// AI record of the run. Neither file holds the endpoint, the key or the prompt; <c>fix-summary.json</c> also holds no rule, path, detail or patch.
/// See <c>schemas/fix-proposals.schema.json</c> and <c>schemas/fix-summary.schema.json</c>.
/// </summary>
public static class FixArtefactWriter
{
    public const string SchemaVersion = "1.0";
    public const string ProposalsFile = "fix-proposals.json";
    public const string SummaryFile = "fix-summary.json";

    /// <summary>The output mode of step 3: proposals only, with no contents write and no push.</summary>
    public const string ProposalMode = "proposal";

    /// <summary>The longest rule, path, repository, SHA or run id written; longer text is cut.</summary>
    public const int MaxTextLength = 300;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>
    /// Writes both files into <paramref name="outputDir"/>, which the caller has checked is outside the checkout and has no symbolic link on its path. Each file is written
    /// to a new temporary file in the same folder and then moved over the target, so a reader never sees half a file and a link at the target is replaced, not followed.
    /// </summary>
    public static void Write(string outputDir, FixRunResult result, FixRunContext context, FixLimits limits)
    {
        Directory.CreateDirectory(outputDir);
        WriteAtomically(outputDir, ProposalsFile, JsonSerializer.Serialize(BuildProposals(result, context, limits), Options));
        WriteAtomically(outputDir, SummaryFile, JsonSerializer.Serialize(BuildSummary(result, context), Options));
    }

    /// <summary>Deletes outputs of an earlier run in <paramref name="outputDir"/>, so a refused run never leaves stale files behind. Deleting a link removes the link only.</summary>
    public static void DeleteStale(string outputDir)
    {
        foreach (var name in new[] { ProposalsFile, SummaryFile })
        {
            var path = Path.Combine(outputDir, name);
            if (File.Exists(path) || new FileInfo(path).LinkTarget != null)
                File.Delete(path);
        }
    }

    private static void WriteAtomically(string outputDir, string name, string text)
    {
        var temporary = Path.Combine(outputDir, $".{name}.{Guid.NewGuid():N}.tmp");
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
            writer.Write(text);
        File.Move(temporary, Path.Combine(outputDir, name), overwrite: true);
    }

    /// <summary>A text for the artefacts: invisible and control characters removed (control characters become spaces), cut to <paramref name="max"/> characters. Null stays null.</summary>
    public static string? Clean(string? text, int max)
    {
        if (text == null)
            return null;
        var cleaned = TextNormaliser.StripUnsafeCharacters(TextNormaliser.StripInvisibleCharacters(text));
        if (cleaned.Length <= max)
            return cleaned;
        var cut = char.IsHighSurrogate(cleaned[max - 1]) ? max - 1 : max;
        return cleaned[..cut];
    }

    private static string? Clean(string? text) => Clean(text, MaxTextLength);

    internal static object BuildProposals(FixRunResult result, FixRunContext context, FixLimits limits) => new
    {
        SchemaVersion,
        Mode = ProposalMode,
        result.Status,
        result.Reason,
        Repository = Clean(context.Repository),
        context.PullRequest,
        HeadSha = Clean(context.HeadSha),
        ReviewRunId = Clean(context.ReviewRunId),
        Limits = new { limits.MaxFiles, limits.MaxChangedLines, limits.MaxChangedLinesPerFinding, limits.LineWindow },
        Ai = result.Ai,
        Accepted = result.Findings.Count(f => f.Status == FixFindingResult.Accepted),
        Rejected = result.Findings.Count(f => f.Status == FixFindingResult.Rejected),
        Findings = result.Findings.Select(f => new { f.FindingId, f.Status, f.Reason, f.Detail, Rule = Clean(f.Rule), File = Clean(f.File), f.Line, f.ChangedLines, f.Patch }).ToList()
    };

    internal static object BuildSummary(FixRunResult result, FixRunContext context) => new
    {
        SchemaVersion,
        Mode = ProposalMode,
        result.Status,
        result.Reason,
        Repository = Clean(context.Repository),
        context.PullRequest,
        HeadSha = Clean(context.HeadSha),
        context.RequestedBy,
        // The commit or pull request a push made; always null in proposal mode.
        Result = (string?)null,
        Ai = result.Ai,
        Accepted = result.Findings.Count(f => f.Status == FixFindingResult.Accepted),
        Rejected = result.Findings.Count(f => f.Status == FixFindingResult.Rejected),
        Findings = result.Findings.Select(f => new { f.FindingId, f.Status, f.Reason, f.ChangedLines }).ToList()
    };

    /// <summary>The console line of a run: counts and reason codes only.</summary>
    public static string ConsoleLine(FixRunResult result) => string.Create(CultureInfo.InvariantCulture,
        $"EIP fix ({FixPromptBuilder.PromptVersion}): {result.Status}{(result.Reason != null ? " (" + result.Reason + ")" : "")}; {result.Findings.Count(f => f.Status == FixFindingResult.Accepted)} accepted, {result.Findings.Count(f => f.Status == FixFindingResult.Rejected)} rejected; {result.Ai.Calls} call(s).");
}
