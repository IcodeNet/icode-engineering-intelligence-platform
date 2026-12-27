namespace ReviewHost.Tests.Core;

/// <summary>A test that runs a shell script in place of git. It is reported as skipped on Windows, where such a script cannot be run as a program.</summary>
public sealed class UnixShellFactAttribute : FactAttribute
{
    public UnixShellFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "A shell script cannot be run in place of git on Windows.";
    }
}
