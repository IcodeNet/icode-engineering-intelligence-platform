namespace ReviewHost.Tests.Core;

/// <summary>
/// A test that runs a shell script in place of git and reads <c>/proc</c> to see whether a process still runs. It is reported as skipped where there
/// is no <c>/proc</c> (Windows and macOS); CI runs on Linux.
/// </summary>
public sealed class ProcFsFactAttribute : FactAttribute
{
    public ProcFsFactAttribute()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/proc/self/stat"))
            Skip = "There is no /proc on this system to see whether a process still runs.";
    }
}
