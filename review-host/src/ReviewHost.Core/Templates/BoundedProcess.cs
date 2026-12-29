using System.Diagnostics;
using System.Text;

namespace ReviewHost.Core;

/// <summary>What a bounded process wrote and how it ended.</summary>
/// <param name="ExitCode">The exit code, or -1 when the output ran past its cap and the process was stopped.</param>
/// <param name="Text">Standard output read as UTF-8 (a byte order mark is dropped), or empty when the output ran past its cap.</param>
/// <param name="OverLimit">True when standard output was longer than the cap, so the process was stopped and its output dropped.</param>
internal sealed record BoundedProcessResult(int ExitCode, string Text, bool OverLimit);

/// <summary>
/// Runs a program without a shell, with a time limit and a cap on the output it keeps. Standard output and standard error are read at the same time, so a
/// program that writes a lot to either cannot block on a full pipe. A program that runs past the time limit is stopped, with every process it started.
/// </summary>
internal static class BoundedProcess
{
    private const int BufferBytes = 81920;

    /// <summary>
    /// Runs <paramref name="fileName"/> with <paramref name="arguments"/> in <paramref name="workingDirectory"/>. Gives null when the program cannot be
    /// started or runs past <paramref name="timeLimit"/>; otherwise its exit code and output, or <see cref="BoundedProcessResult.OverLimit"/> when standard
    /// output is longer than <paramref name="maxOutputBytes"/>.
    /// </summary>
    public static BoundedProcessResult? Run(string fileName, string workingDirectory, IReadOnlyList<string> arguments, long maxOutputBytes, TimeSpan timeLimit)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(psi);
            return process == null ? null : Collect(process, maxOutputBytes, timeLimit);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException)
        {
            // A failed read of either stream surfaces from Wait as an AggregateException: the output is then not available.
            return null;
        }
    }

    // Reads both streams at once and waits for the program within the time limit; stops it when the limit passes or the output runs past its cap.
    private static BoundedProcessResult? Collect(Process process, long maxOutputBytes, TimeSpan timeLimit)
    {
        try
        {
            return Wait(process, maxOutputBytes, timeLimit);
        }
        catch (AggregateException)
        {
            // A read of either stream failed: the output is not available, and the process is stopped.
            return Stop(process, null);
        }
    }

    private static BoundedProcessResult? Wait(Process process, long maxOutputBytes, TimeSpan timeLimit)
    {
        var clock = Stopwatch.StartNew();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var output = ReadCappedAsync(process.StandardOutput.BaseStream, maxOutputBytes);
        if (!output.Wait(timeLimit))
            return Stop(process, null);
        if (output.Result is not { } bytes)
            return Stop(process, new BoundedProcessResult(-1, "", OverLimit: true));
        var left = timeLimit - clock.Elapsed;
        if (left <= TimeSpan.Zero || !process.WaitForExit(left))
            return Stop(process, null);
        errors.Wait(TimeSpan.FromSeconds(1));
        return new BoundedProcessResult(process.ExitCode, Decode(bytes), OverLimit: false);
    }

    // The bytes of the stream, or null as soon as there are more than maxBytes.
    private static async Task<byte[]?> ReadCappedAsync(Stream stream, long maxBytes)
    {
        var buffer = new byte[BufferBytes];
        using var kept = new MemoryStream();
        int read;
        while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            if (kept.Length + read > maxBytes)
                return null;
            kept.Write(buffer, 0, read);
        }
        return kept.ToArray();
    }

    private static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static BoundedProcessResult? Stop(Process process, BoundedProcessResult? result)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The process has already ended.
        }
        return result;
    }
}
