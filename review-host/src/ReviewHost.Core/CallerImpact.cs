using System.Globalization;

namespace ReviewHost.Core;

/// <summary>
/// One kind of change that people who call or run the code may have to act on: a fixed code, such as <c>action-required-input</c>, the number of
/// signatures, inputs, keys, names or files it counts (at least 1), and its fixed phrase with that count, for example "1 new required input of an action
/// or reusable workflow". No pull request text, file name, key or variable name reaches it.
/// </summary>
public sealed record CallerImpactChange(string Code, int Count, string Text);

/// <summary>
/// The <c>CallerImpact</c> object of the security surface in <c>run-summary.json</c> (schema 1.17): every kind of change that callers and operators may
/// have to act on, in the order of <see cref="CallerImpactCodes"/>, and the AI reading. An empty list means "no change needed".
/// </summary>
public sealed record CallerImpactSummary
{
    /// <summary>Every kind of change that was found, in the order of <see cref="CallerImpactCodes"/>.</summary>
    public IReadOnlyList<CallerImpactChange> Changes { get; init; } = [];

    /// <summary>The sum of the counts of <see cref="Changes"/>; 0 means no change needed.</summary>
    public int Total => Changes.Sum(c => c.Count);

    /// <summary>The fixed AI reading sentence: <see cref="CallerImpactMarkdown.AiOff"/> or <see cref="CallerImpactMarkdown.AiNotBuilt"/>.</summary>
    public required string AiReading { get; init; }
}

/// <summary>The fixed codes of <see cref="CallerImpactSummary.Changes"/>, in their order. A reader treats a code it does not know as unknown, so a minor version can add codes.</summary>
public static class CallerImpactCodes
{
    /// <summary>Added lines that change a public interface or signature, as the interface change count of PR risk reads them.</summary>
    public const string PublicSignature = "public-signature";
    /// <summary>A new input of <c>action.yml</c> or of a reusable workflow (<c>workflow_call</c>) that is required.</summary>
    public const string RequiredInput = "action-required-input";
    /// <summary>An existing input of <c>action.yml</c> or of a reusable workflow that becomes required.</summary>
    public const string InputBecomesRequired = "action-input-becomes-required";
    /// <summary>A removed or renamed input or output of <c>action.yml</c> or of a reusable workflow.</summary>
    public const string RemovedInputOrOutput = "action-removed-input-or-output";
    /// <summary>A removed or renamed key of a policy file or of a JSON Schema file.</summary>
    public const string PolicyKey = "policy-key";
    /// <summary>A new environment variable name that source code reads, or a new key of an example environment file.</summary>
    public const string NewEnvironmentVariable = "new-environment-variable";
    /// <summary>An environment variable name that source code no longer reads, or a removed key of an example environment file.</summary>
    public const string RemovedEnvironmentVariable = "removed-environment-variable";
    /// <summary>A changed configuration file.</summary>
    public const string Configuration = "configuration";
    /// <summary>A changed deployment file.</summary>
    public const string Deployment = "deployment";
    /// <summary>A changed database migration.</summary>
    public const string DatabaseMigration = "database-migration";
}

/// <summary>The fixed text of the "Callers and operators" line that <see cref="SecuritySurfaceMarkdown"/> writes under the security surface rating.</summary>
public static class CallerImpactMarkdown
{
    /// <summary>The AI reading when AI review is off.</summary>
    public const string AiOff = "AI reading: not checked (AI review is off).";

    /// <summary>The AI reading when AI review is on: the AI review does not read the impact on callers and operators, so it is still not checked.</summary>
    public const string AiNotBuilt = "AI reading: not checked (the AI review does not read the impact on callers and operators).";

    /// <summary>
    /// The line, for example "**Callers and operators:** no change needed. AI reading: not checked (AI review is off)." or
    /// "**Callers and operators:** 2 changes (1 new required input of an action or reusable workflow; 1 removed or renamed key of a policy file or schema). …".
    /// </summary>
    public static string Line(CallerImpactSummary impact)
    {
        var total = impact.Total;
        var what = total == 0
            ? "no change needed"
            : string.Create(CultureInfo.InvariantCulture, $"{total} {(total == 1 ? "change" : "changes")} ({string.Join("; ", impact.Changes.Select(c => c.Text))})");
        return $"**Callers and operators:** {what}. {impact.AiReading}";
    }
}
