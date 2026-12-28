namespace ReviewHost.Core;

/// <summary>
/// Builds an optional, display-only section of <c>report.md</c> (such as the change type line or the related issues list) so that a failure in it can never
/// stop the artefacts being written: when the builder throws, a warning goes to the error output and the section is left out.
/// </summary>
public static class OptionalReportSection
{
    /// <summary>
    /// Returns what <paramref name="build"/> returns, or null when it throws. The warning names the section and the exception type only, never its message,
    /// because the message could quote pull request text.
    /// </summary>
    public static T? TryBuild<T>(string section, Func<T?> build, TextWriter warnings) where T : class
    {
        try
        {
            return build();
        }
        catch (Exception ex)
        {
            warnings.WriteLine($"EIP warning: the {section} section of report.md is left out, because building it failed ({ex.GetType().Name}). The rest of the review is not affected.");
            return null;
        }
    }
}
