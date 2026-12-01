namespace ReviewHost.Tests.Skills;

/// <summary>
/// A <see cref="FactAttribute"/> that reports the test as skipped, not passed,
/// when the platform cannot create directory symbolic links.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SymlinkFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Supported = new(ProbeSymlinkSupport);

    public SymlinkFactAttribute()
    {
        if (!Supported.Value)
        {
            Skip = "Directory symbolic links cannot be created in this environment.";
        }
    }

    private static bool ProbeSymlinkSupport()
    {
        var probeRoot = Path.Combine(Path.GetTempPath(), "eip-symlink-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var target = Path.Combine(probeRoot, "target");
            Directory.CreateDirectory(target);
            Directory.CreateSymbolicLink(Path.Combine(probeRoot, "link"), target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(probeRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of the probe directory.
            }
        }
    }
}
