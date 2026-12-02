using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// The findings that <c>results.sarif</c> carries, and so the findings that Code Scanning shows as annotations, and how many were held back.
/// </summary>
public sealed record AnnotationSelection
{
    /// <summary>The findings written to <c>results.sarif</c>, in their original order.</summary>
    public required IReadOnlyList<Finding> Annotated { get; init; }

    /// <summary>The findings left out of <c>results.sarif</c>: below <see cref="MinSeverity"/>, or without a file. They stay in <c>findings.json</c>, <c>report.md</c> and the pull request comment.</summary>
    public int HeldBack { get; init; }

    /// <summary>The lowest severity that is annotated (<c>report.annotations.minSeverity</c>).</summary>
    public Severity MinSeverity { get; init; } = AnnotationBudget.DefaultMinSeverity;
}

/// <summary>
/// The annotation budget: which findings go to Code Scanning. A finding is annotated when its severity is at or above <c>report.annotations.minSeverity</c>
/// and it names a file. A finding without a file is a pull request level signal (PR risk totals, configuration notes): Code Scanning cannot place it on the diff,
/// so it is never annotated, whatever its severity. The setting changes only <c>results.sarif</c>; the gate, <c>findings.json</c>, <c>report.md</c> and the comment keep every finding.
/// </summary>
public static class AnnotationBudget
{
    /// <summary>The default of <c>report.annotations.minSeverity</c>: Minor, so Info findings stay out of Code Scanning.</summary>
    public const Severity DefaultMinSeverity = Severity.Minor;

    /// <summary>True when the finding is annotated at <paramref name="minSeverity"/>: its severity is at or above it and it has a file.</summary>
    public static bool IsAnnotated(Finding finding, Severity minSeverity) =>
        finding.Severity >= minSeverity && !string.IsNullOrEmpty(finding.File);

    /// <summary>Splits <paramref name="findings"/> into the annotated findings and the count of those held back.</summary>
    public static AnnotationSelection Select(IReadOnlyList<Finding> findings, Severity minSeverity)
    {
        var annotated = findings.Where(f => IsAnnotated(f, minSeverity)).ToList();
        return new AnnotationSelection
        {
            Annotated = annotated,
            HeldBack = findings.Count - annotated.Count,
            MinSeverity = minSeverity
        };
    }
}
