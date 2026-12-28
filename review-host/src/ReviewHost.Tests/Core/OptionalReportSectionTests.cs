using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>
/// The guard for optional sections of report.md (<see cref="OptionalReportSection"/>): a section that throws is left out with a warning on the error output,
/// so it can never stop the artefacts being written.
/// </summary>
public class OptionalReportSectionTests
{
    [Fact]
    public void ABuilderThatSucceeds_ReturnsItsSection_AndWritesNoWarning()
    {
        var warnings = new StringWriter();
        Assert.Equal("section", OptionalReportSection.TryBuild("change type", () => "section", warnings));
        Assert.Empty(warnings.ToString());
    }

    [Fact]
    public void ABuilderThatThrows_LeavesTheSectionOut_AndWarnsWithoutTheMessage()
    {
        var warnings = new StringWriter();
        var section = OptionalReportSection.TryBuild<string>("related issues", () => throw new FormatException("See #secret-text"), warnings);
        Assert.Null(section);
        var text = warnings.ToString();
        Assert.Contains("related issues section of report.md is left out", text);
        Assert.Contains(nameof(FormatException), text);
        Assert.DoesNotContain("secret-text", text);
    }

    [Fact]
    public void ABuilderThatReturnsNull_ReturnsNull_AndWritesNoWarning()
    {
        var warnings = new StringWriter();
        Assert.Null(OptionalReportSection.TryBuild<string>("related issues", () => null, warnings));
        Assert.Empty(warnings.ToString());
    }
}
