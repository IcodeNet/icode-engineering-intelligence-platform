using ReviewHost.Contracts;

namespace ReviewHost.Tests.Golden;

/// <summary>
/// Input for one golden case: simulates a PR (diff + changed files + policy).
/// Optional fields let a case exercise any built-in skill, not only PrRisk.
/// </summary>
public sealed class GoldenCaseInput
{
    public string RepoRoot { get; set; } = ".";
    public string[] ChangedFiles { get; set; } = [];

    /// <summary>
    /// Optional paths that the host's file filter (<c>DiffService.Filter</c>) leaves out of <see cref="ChangedFiles"/>, each with its reason
    /// (<c>Binary</c>, <c>OverSizeLimit</c>, <c>Missing</c> or <c>Unreadable</c>). The walkthrough and the review details read them.
    /// </summary>
    public GoldenSkippedFile[] SkippedFiles { get; set; } = [];

    /// <summary>Skills/plugins to run, by name (e.g. "ArchitectureBoundary", "SecretScan"). Empty = PrRisk only.</summary>
    public string[] Skills { get; set; } = [];

    /// <summary>Optional file contents (repo-relative path to content). When set, files are written to a temp repo root.</summary>
    public Dictionary<string, string> Files { get; set; } = new();

    /// <summary>Optional PR title and body (used by work-item linkage and AI context).</summary>
    public string? PrTitle { get; set; }
    public string? PrBody { get; set; }

    /// <summary>Optional head branch name (<c>GITHUB_HEAD_REF</c> in a run), which the change type and the related issues read.</summary>
    public string? Branch { get; set; }

    /// <summary>
    /// Optional recorded issues that the pull request closes, as the host would have read them from the GitHub REST API: each has the reference as the
    /// messages show it (<c>#12</c>) and the issue body as recorded. The engine keeps only what the host keeps, the text under the body's <c>### Affected areas</c>
    /// heading, so the prHygiene scope check reads the same text as in a run, and its label names, which the change type reads. Every recorded issue is open and is not a pull request.
    /// </summary>
    public GoldenLinkedIssue[] LinkedIssues { get; set; } = [];

    /// <summary>Optional expected gate result (evaluated with the case policy's gate and advisory-only plugins).</summary>
    public bool? ExpectGatePass { get; set; }

    /// <summary>Optional number of findings that suppressions (inline markers or policy) must remove from the active list.</summary>
    public int? ExpectSuppressed { get; set; }

    /// <summary>
    /// Optional content of the baseline decisions file. When set, the engine computes the fingerprints, writes the file outside the repository root
    /// and applies its dismissals as the host does, with <see cref="GoldenCaseEngine.ReferenceNow"/> as the date that <c>expires</c> is compared with.
    /// Its notes become Info <c>EIP-Config</c> findings, and dismissed findings count towards <see cref="ExpectSuppressed"/>.
    /// </summary>
    public System.Text.Json.JsonElement? Decisions { get; set; }

    /// <summary>Optional <c>EIP_POLICY_SOURCE</c> for the decisions file (default <c>base</c>); <c>head</c> ignores the file with a note.</summary>
    public string PolicySource { get; set; } = "base";

    /// <summary>Optional number of the pull request under review; the related pull requests leave it out.</summary>
    public int? PullRequestNumber { get; set; }

    /// <summary>Optional repository slug (<c>owner/name</c>) that related pull request links point to.</summary>
    public string? Repository { get; set; }

    /// <summary>
    /// Optional base-branch history, oldest first. When set, the engine builds a git repository with these commits (dated relative to
    /// <see cref="GoldenCaseEngine.ReferenceNow"/>) and lists the related pull requests from it with the base commit at its tip.
    /// </summary>
    public GoldenHistoryCommit[] GitHistory { get; set; } = [];
    [System.Text.Json.Serialization.JsonConverter(typeof(UnifiedDiffConverter))]
    public string? UnifiedDiff { get; set; }
    public string PolicyYaml { get; set; } = """
        prRisk:
          enabled: true
          warnIfChangedFilesOver: 100
          warnIfDiffLinesOver: 5000
          warnIfDeletesUnderPaths: []
        """;
}

/// <summary>One recorded issue of a golden case: its reference, its body and its labels.</summary>
public sealed class GoldenLinkedIssue
{
    /// <summary>The reference as the messages show it, for example <c>#12</c>.</summary>
    public string Reference { get; set; } = "";

    /// <summary>The issue body as GitHub returned it, for example the Markdown that an issue form writes.</summary>
    public string Body { get; set; } = "";

    /// <summary>Optional label names of the issue as GitHub returned them, for example <c>bug</c> or <c>severity: high</c>. Empty by default.</summary>
    public string[] Labels { get; set; } = [];
}

/// <summary>One commit of a golden case's synthetic base-branch history.</summary>
public sealed class GoldenHistoryCommit
{
    /// <summary>Days before <see cref="GoldenCaseEngine.ReferenceNow"/> at which the commit lands on the base branch.</summary>
    public int DaysAgo { get; set; }

    /// <summary>The commit subject, for example <c>Add pricing rules (#12)</c> or <c>Merge pull request #12 from acme-co/pricing</c>.</summary>
    public string Subject { get; set; } = "";

    /// <summary>Optional commit body; for a merge commit its first line is the pull request title.</summary>
    public string? Body { get; set; }

    /// <summary>Paths the commit changes.</summary>
    public string[] Files { get; set; } = [];

    /// <summary>
    /// Optional text of some of <see cref="Files"/>, by path, so later commits and the case's diff can change single lines. A file without an entry is
    /// written as one line that names the commit.
    /// </summary>
    public Dictionary<string, string>? Contents { get; set; }

    /// <summary>True for a merge commit: the files change on a side branch that is merged with <c>--no-ff</c>.</summary>
    public bool Merge { get; set; }
}

/// <summary>
/// Deserializes unifiedDiff as either a string or an array of lines (e.g. from PowerShell export).
/// </summary>
internal sealed class UnifiedDiffConverter : System.Text.Json.Serialization.JsonConverter<string?>
{
    public override string? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        if (reader.TokenType == System.Text.Json.JsonTokenType.String)
            return reader.GetString();
        if (reader.TokenType == System.Text.Json.JsonTokenType.StartArray)
        {
            var lines = new List<string>();
            while (reader.Read())
            {
                if (reader.TokenType == System.Text.Json.JsonTokenType.EndArray)
                    break;
                lines.Add(reader.GetString() ?? "");
            }
            return string.Join("\n", lines);
        }
        return null;
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, string? value, System.Text.Json.JsonSerializerOptions options)
    {
        if (value == null)
            writer.WriteNullValue();
        else
            writer.WriteStringValue(value);
    }
}

/// <summary>The patch a finding must carry: the lines it replaces and the text that replaces them.</summary>
public sealed class ExpectedFix
{
    public int StartLine { get; set; }
    public int EndLine { get; set; }
    public string ReplacementText { get; set; } = "";
}

/// <summary>
/// One expected finding (manually verified as a true positive).
/// Matching is by Id; optional File/Line for stricter checks, and an optional Fix (the expected patch) that the actual finding must carry exactly.
/// </summary>
public sealed class ExpectedFinding
{
    public string Id { get; set; } = "";
    public string? File { get; set; }
    public int? Line { get; set; }

    /// <summary>The expected patch. Null: the fix of the actual finding is not checked. It is left out of expected_findings.json when null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ExpectedFix? Fix { get; set; }

    /// <summary>True when <paramref name="actual"/> has this Id and, where set, this File, Line and Fix.</summary>
    public bool Matches(Finding actual) =>
        string.Equals(Id, actual.Id, StringComparison.Ordinal)
        && (File == null || string.Equals(File, actual.File, StringComparison.OrdinalIgnoreCase))
        && (Line == null || Line == actual.Line)
        && (Fix == null
            || (actual.Fix != null
                && actual.Fix.StartLine == Fix.StartLine
                && actual.Fix.EndLine == Fix.EndLine
                && string.Equals(actual.Fix.ReplacementText, Fix.ReplacementText, StringComparison.Ordinal)));
}

/// <summary>
/// Result of running EIP on a golden case and comparing to expected.
/// </summary>
public sealed class GoldenCaseResult
{
    public string CaseName { get; init; } = "";
    public int ExpectedCount { get; init; }
    public int ActualCount { get; init; }
    public int TruePositives { get; init; }
    public int FalsePositives { get; init; }
    public int FalseNegatives { get; init; }
    public bool? ExpectedGatePass { get; init; }
    public int? ExpectedSuppressed { get; init; }
    public int Suppressed { get; init; }
    public bool GatePassed { get; init; }
    public string[] ActualIds { get; init; } = [];
    public bool GateMatches => ExpectedGatePass == null || ExpectedGatePass == GatePassed;
    public bool SuppressedMatches => ExpectedSuppressed == null || ExpectedSuppressed == Suppressed;
    public double Precision => ActualCount == 0 ? 1.0 : (double)TruePositives / ActualCount;
    public double Recall => ExpectedCount == 0 ? 1.0 : (double)TruePositives / ExpectedCount;
}

/// <summary>One path that the host's file filter leaves out, with the name of its <see cref="ReviewHost.Core.ReviewSkipReason"/>.</summary>
public sealed class GoldenSkippedFile
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}
