namespace ReviewHost.Tests.Skills;

/// <summary>
/// A <see cref="FactAttribute"/> that reports the test as skipped, not passed,
/// when the platform cannot make a directory unreadable (non-Unix platforms, or a user that ignores permissions).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class UnreadableDirectoryFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Supported = new(ProbeUnreadableSupport);

    public UnreadableDirectoryFactAttribute()
    {
        if (!Supported.Value)
        {
            Skip = "Directories cannot be made unreadable in this environment.";
        }
    }

    private static bool ProbeUnreadableSupport()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

        var probeRoot = Path.Combine(Path.GetTempPath(), "eip-unreadable-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(probeRoot);
            File.SetUnixFileMode(probeRoot, UnixFileMode.None);
            try
            {
                _ = new DirectoryInfo(probeRoot).EnumerateFiles().ToList();
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
        finally
        {
            try
            {
                File.SetUnixFileMode(probeRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(probeRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Best-effort cleanup of the probe directory.
            }
        }
    }
}
