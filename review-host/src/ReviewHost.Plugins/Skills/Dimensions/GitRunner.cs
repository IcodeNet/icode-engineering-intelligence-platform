using System.Diagnostics;
using System.Text;

namespace ReviewHost.Skills.Dimensions;

/// <summary>What one git call produced.</summary>
/// <param name="ExitCode">The exit code, or -1 when git did not run or was stopped.</param>
/// <param name="StandardOutput">The output; empty when <paramref name="TimedOut"/> is true.</param>
/// <param name="TimedOut">True when git was still running at the timeout and was stopped.</param>
/// <param name="Truncated">True when the output hit the size limit and git was stopped; the output is the part read.</param>
public sealed record GitRunResult(int ExitCode, string StandardOutput, bool TimedOut = false, bool Truncated = false)
{
    /// <summary>Git could not be started.</summary>
    public static GitRunResult NotRun { get; } = new(-1, "");
}

/// <summary>Runs git for an analyzer. A fake of this interface lets tests supply a large history without a repository.</summary>
public interface IGitRunner
{
    /// <summary>Runs <c>git</c> with <paramref name="arguments"/> in <paramref name="workingDirectory"/> and stops it after <paramref name="timeout"/>.</summary>
    GitRunResult Run(string workingDirectory, IReadOnlyList<string> arguments, TimeSpan timeout);
}

/// <summary>
/// Runs the real git. Output is read on another thread while the caller waits for it with the timeout, so a git call that
/// never finishes is stopped (with its child processes) at the timeout instead of blocking the run.
/// </summary>
public sealed class ProcessGitRunner : IGitRunner
{
    private const int MaxOutputChars = 32 * 1024 * 1024;
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);

    public GitRunResult Run(string workingDirectory, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
            return new GitRunResult(-1, "", TimedOut: true);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);

            using var process = Process.Start(psi);
            if (process == null)
                return GitRunResult.NotRun;

            // Drain stderr so a full pipe never blocks git; its text is not used.
            var errorDrain = process.StandardError.ReadToEndAsync();
            _ = errorDrain.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

            var output = new StringBuilder();
            var truncated = false;
            var reader = Task.Run(() =>
            {
                var buffer = new char[16 * 1024];
                int read;
                while ((read = process.StandardOutput.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Append(buffer, 0, read);
                    if (output.Length > MaxOutputChars)
                    {
                        truncated = true;
                        break;
                    }
                }
            });

            if (!reader.Wait(timeout))
            {
                Stop(process);
                try
                {
                    reader.Wait(ExitGrace);
                }
                catch (AggregateException)
                {
                    // The pipe was closed under the reader; the run is a timeout either way.
                }
                return new GitRunResult(-1, "", TimedOut: true);
            }

            if (truncated)
            {
                Stop(process);
                return new GitRunResult(0, output.ToString(), Truncated: true);
            }

            if (!process.WaitForExit(ExitGrace))
            {
                Stop(process);
                return new GitRunResult(-1, "", TimedOut: true);
            }

            return new GitRunResult(process.ExitCode, output.ToString());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException)
        {
            return GitRunResult.NotRun;
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The process has already exited.
        }
    }
}
