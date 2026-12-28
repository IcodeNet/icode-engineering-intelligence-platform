using System.Globalization;

namespace ReviewHost.Core;

/// <summary>The three security surface ratings, lowest first: how much of what guards the system the change touches (<c>SecuritySurfaceBuilder</c> in <c>ReviewHost.Plugins</c>).</summary>
public enum SecuritySurfaceLevel
{
    /// <summary>No signal: the change touches nothing that the rules look for.</summary>
    Low = 0,
    /// <summary>One or two signals, none of them High.</summary>
    Medium = 1,
    /// <summary>A High signal, or three or more signals of any level.</summary>
    High = 2
}

/// <summary>
/// One signal of the security surface: a fixed code, such as <c>sensitive-paths</c>, the level the signal gives on its own (<c>Medium</c> or <c>High</c>), the
/// number of files, lines or findings it counts, and its fixed sentence with that count. No pull request text, file name or finding message reaches it.
/// </summary>
public sealed record SecuritySurfaceSignal(string Code, string Level, int Count, string Text);

/// <summary>
/// The <c>SecuritySurface</c> object of <c>run-summary.json</c> (schema 1.14): the rating and every signal that fired, High signals first and then in the
/// order of <see cref="SecuritySurfaceCodes"/>. An empty list means Low. <c>report.md</c> shows the rating and one line per signal. Null in
/// <c>run-summary.json</c> when <c>report.securitySurface.enabled</c> is false.
/// </summary>
public sealed record SecuritySurfaceSummary
{
    /// <summary><c>High</c>, <c>Medium</c> or <c>Low</c>.</summary>
    public required string Level { get; init; }

    /// <summary>Every signal that fired.</summary>
    public IReadOnlyList<SecuritySurfaceSignal> Signals { get; init; } = [];

    /// <summary>Whether callers and operators need to change anything (since 1.17); null when it was not worked out.</summary>
    public CallerImpactSummary? CallerImpact { get; init; }
}

/// <summary>The fixed signal codes of <see cref="SecuritySurfaceSummary.Signals"/>, in their order. A reader treats a code it does not know as unknown, so a minor version can add codes.</summary>
public static class SecuritySurfaceCodes
{
    /// <summary>Changed files whose path names auth, crypto, secrets or permissions (Medium).</summary>
    public const string SensitivePaths = "sensitive-paths";
    /// <summary>Added or removed <c>permissions:</c>, <c>secrets:</c> or <c>pull_request_target</c> lines in a workflow file (High when an added line grants write access, passes every secret or adds the <c>pull_request_target</c> trigger, otherwise Medium).</summary>
    public const string WorkflowAccess = "workflow-access";
    /// <summary>Added source lines that make a network call or start a process (Medium).</summary>
    public const string NetworkOrProcess = "network-or-process";
    /// <summary>A new dependency: dependency manifests and lockfiles with added lines, together with the lockfiles that the dependency review lists added packages for (Medium).</summary>
    public const string NewDependency = "new-dependency";
    /// <summary>A changed CODEOWNERS file, EIP policy file or other file under <c>.github/eip/</c> (High).</summary>
    public const string OwnershipOrPolicy = "ownership-or-policy";
    /// <summary>Active unpinned action findings of the action pinning check (Medium).</summary>
    public const string UnpinnedActions = "unpinned-actions";
}

/// <summary>
/// Writes the security surface section of <c>report.md</c> (<c>report.securitySurface.enabled</c>), between <see cref="StartMarker"/> and
/// <see cref="EndMarker"/>: a folded block whose summary line names the rating and the number of signals, with one line per signal inside, and under it the
/// "Callers and operators" line (<see cref="CallerImpactMarkdown.Line"/>). Every word is fixed text, a level name or a count, so nothing needs escaping.
/// </summary>
public static class SecuritySurfaceMarkdown
{
    public const string StartMarker = "<!-- eip-security-surface:start -->";
    public const string EndMarker = "<!-- eip-security-surface:end -->";

    /// <summary>The plain meaning of each rating, as the summary line shows it in brackets.</summary>
    public static string Meaning(string level) => level switch
    {
        nameof(SecuritySurfaceLevel.High) => "check the security impact closely",
        nameof(SecuritySurfaceLevel.Medium) => "check the parts that the signals name",
        nameof(SecuritySurfaceLevel.Low) => "no security signal found",
        _ => "unknown rating",
    };

    /// <summary>The summary line of the folded block, for example "Security surface: Medium (check the parts that the signals name), 2 signals".</summary>
    public static string Summary(SecuritySurfaceSummary surface)
    {
        var level = Enum.TryParse<SecuritySurfaceLevel>(surface.Level, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed) ? parsed.ToString() : "unknown";
        var n = surface.Signals.Count;
        return string.Create(CultureInfo.InvariantCulture, $"Security surface: {level} ({Meaning(level)}), {n} {(n == 1 ? "signal" : "signals")}");
    }

    /// <summary>Appends the section between its markers, with a blank line after it, when <paramref name="surface"/> is set.</summary>
    public static void AppendSection(List<string> lines, SecuritySurfaceSummary? surface)
    {
        if (surface == null)
            return;
        lines.Add(StartMarker);
        lines.Add("<details>");
        lines.Add($"<summary><strong>{Summary(surface)}</strong></summary>");
        lines.Add("");
        if (surface.Signals.Count == 0)
            lines.Add("No changed path, workflow line, added call, dependency, ownership or policy file, or unpinned action gives a security signal.");
        foreach (var signal in surface.Signals)
            lines.Add($"- **{signal.Level}:** {signal.Text}");
        lines.Add("");
        lines.Add("The rating is drawn from fixed path and line rules and from the findings of the run, not AI. It is for information only: it never adds a finding or affects the gate.");
        lines.Add("");
        lines.Add("</details>");
        if (surface.CallerImpact is { } impact)
        {
            lines.Add("");
            lines.Add(CallerImpactMarkdown.Line(impact));
        }
        lines.Add(EndMarker);
        lines.Add("");
    }
}
