using System.Runtime.InteropServices;
using System.Text;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// A <see cref="FactAttribute"/> for tests that make a real named pipe (FIFO) with <c>mkfifo</c>. The test is reported as skipped on
/// Windows, which has no named pipes in the file system, and where <c>mkfifo</c> fails. It has a timeout, so a read that waits on the
/// pipe fails the test instead of hanging the run; the test method must be async for xUnit to apply it.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FifoFactAttribute : FactAttribute
{
    /// <summary>The longest a FIFO test may run, in milliseconds.</summary>
    public const int TimeoutMilliseconds = 30_000;

    private static readonly Lazy<bool> Supported = new(Probe);

    public FifoFactAttribute()
    {
        Timeout = TimeoutMilliseconds;
        if (!Supported.Value)
            Skip = "Named pipes (FIFOs) cannot be made in this environment.";
    }

    private static bool Probe()
    {
        if (OperatingSystem.IsWindows())
            return false;
        var path = Path.Combine(Path.GetTempPath(), "eip-fifo-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            return Fifo.TryCreate(path);
        }
        finally
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Makes named pipes (FIFOs) for tests, and runs work that must not wait on one.</summary>
public static class Fifo
{
    /// <summary>The longest a refusal of a named pipe may take before a test fails it as waiting.</summary>
    public static readonly TimeSpan Quick = TimeSpan.FromSeconds(10);

    /// <summary>Makes a named pipe at <paramref name="path"/>, with its parent folders; true when it was made.</summary>
    public static bool TryCreate(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return mkfifo(Encoding.UTF8.GetBytes(path + "\0"), 0x1A4) == 0; // mode 0644 (octal)
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Makes a named pipe at <paramref name="path"/>, or fails the test.</summary>
    public static void Create(string path) => Assert.True(TryCreate(path), $"mkfifo failed for {path}");

    /// <summary>
    /// Runs <paramref name="work"/> on another thread and fails the test unless it ends within <see cref="Quick"/>, so a read that
    /// waits on a named pipe fails instead of hanging the run.
    /// </summary>
    public static async Task<T> RunQuickly<T>(Func<T> work)
    {
        var task = Task.Run(work);
        var finished = await Task.WhenAny(task, Task.Delay(Quick));
        Assert.True(ReferenceEquals(finished, task), $"The work did not end within {Quick.TotalSeconds} seconds; it waits on the named pipe.");
        return await task;
    }

    /// <summary>
    /// An action for <c>SafeFileReader.BeforeOpenForTests</c> that replaces the file named <paramref name="fileName"/> by a named pipe just
    /// before it is opened, after the reader's check has passed: the race that the open must refuse without waiting.
    /// </summary>
    public static Action<string> SwapBeforeOpen(string fileName) => fullPath =>
    {
        if (Path.GetFileName(fullPath) != fileName)
            return;
        File.Delete(fullPath);
        Create(fullPath);
    };

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo(byte[] path, int mode);
}
