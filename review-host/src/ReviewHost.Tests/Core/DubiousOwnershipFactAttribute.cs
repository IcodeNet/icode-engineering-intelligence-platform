using System.Diagnostics;

namespace ReviewHost.Tests.Core;

/// <summary>
/// A test that needs git to treat a checkout as owned by another user, through git's own test variable <c>GIT_TEST_ASSUME_DIFFERENT_OWNER</c>. Not every
/// git honours it, so a probe asks git once: the test is reported as skipped, not passed, where git still reads the probe's checkout with the variable set.
/// </summary>
public sealed class DubiousOwnershipFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Unsupported = new(Probe);

    public DubiousOwnershipFactAttribute()
    {
        if (Unsupported.Value is { } reason)
            Skip = reason;
    }

    // Null when git refuses a checkout under GIT_TEST_ASSUME_DIFFERENT_OWNER, otherwise why the test cannot run.
    private static string? Probe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eip-dubious-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            if (Run(dir, false, "init", "-q") != 0)
                return "git could not make a repository for the probe.";
            return Run(dir, true, "rev-parse", "--git-dir") == 0
                ? "This git does not honour GIT_TEST_ASSUME_DIFFERENT_OWNER, so a checkout owned by another user cannot be simulated."
                : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return $"git could not be run: {ex.Message}";
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static int Run(string dir, bool differentOwner, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        if (differentOwner)
            psi.Environment["GIT_TEST_ASSUME_DIFFERENT_OWNER"] = "1";
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }
}
