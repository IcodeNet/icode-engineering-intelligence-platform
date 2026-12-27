using System.Diagnostics;

namespace ReviewHost.Tests.Core;

/// <summary>
/// A test that needs a file whose name is not valid UTF-8 (the usual way of writing text as bytes), made with the shell's <c>printf</c>. It is
/// reported as skipped, not passed, where such a name cannot be made: on Windows, where the file system refuses it (macOS APFS may), or where
/// <c>sh</c> or <c>printf</c> does not work. The probe makes the name <c>bad\377</c> (the byte 0xFF) in an empty temporary folder.
/// </summary>
public sealed class RawNameFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Unsupported = new(Probe);

    public RawNameFactAttribute()
    {
        if (Unsupported.Value is { } reason)
            Skip = reason;
    }

    // Null when a name that is not valid UTF-8 can be made, otherwise why not.
    private static string? Probe()
    {
        if (OperatingSystem.IsWindows())
            return "A file name that is not valid UTF-8 cannot be made on Windows.";
        var dir = Path.Combine(Path.GetTempPath(), $"eip-rawname-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var psi = new ProcessStartInfo("sh") { WorkingDirectory = dir, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("printf 'x' > \"$(printf 'bad\\377')\"");
            using var p = Process.Start(psi);
            if (p == null)
                return "sh could not be started.";
            var error = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
                return $"sh and printf could not make a file whose name is not valid UTF-8: {error.Trim()}";
            return Directory.GetFiles(dir).Length == 1 ? null : "sh and printf made no file whose name is not valid UTF-8.";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return $"sh could not be run: {ex.Message}";
        }
        finally
        {
            using (var rm = Process.Start(new ProcessStartInfo("rm", ["-rf", dir]) { UseShellExecute = false }))
                rm?.WaitForExit();
        }
    }
}
