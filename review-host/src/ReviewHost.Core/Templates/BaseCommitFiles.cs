using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>What happened when a file was read at the base commit.</summary>
public enum BaseFileStatus
{
    /// <summary>The file was read; <see cref="BaseFileResult.Content"/> holds it.</summary>
    Read,
    /// <summary>The base commit was found, but it has no file at the path (or the path is a directory).</summary>
    NotFound,
    /// <summary>The base commit is not in the checkout, or no base commit was given: the reason code <c>base-unavailable</c>.</summary>
    BaseUnavailable,
    /// <summary>The path was refused by <see cref="TemplatePaths.Check"/> before git ran.</summary>
    Refused,
    /// <summary>The file is larger than the reader's size cap (<see cref="TemplatesLimits.MaxBaseFileBytes"/> unless the reader was given another), so it was not read.</summary>
    TooLarge
}

/// <summary>The result of reading one file at the base commit.</summary>
public sealed record BaseFileResult(BaseFileStatus Status, string? Content = null, string? RefusalReason = null);

/// <summary>Reads files as they are at the base commit of the pull request, never as the pull request changes them.</summary>
public interface IBaseCommitReader
{
    /// <summary>Reads <paramref name="path"/>, relative to the repository root, at the base commit.</summary>
    BaseFileResult Read(string path);
}

/// <summary>
/// Reads a file at the base commit with <c>git show "&lt;base commit&gt;:&lt;path&gt;"</c> in the checkout, the commit that <c>EIP_BASE_SHA</c> names.
/// The path is checked with <see cref="TemplatePaths.Check"/> first, the commit must be a full commit id (40 or 64 lower-case hexadecimal characters), and git runs without a shell, so neither
/// can be read as an option or a command. A file is read only when the commit exists in the checkout and the path names a file (a blob) in it.
/// </summary>
public sealed class GitBaseCommitReader : IBaseCommitReader
{
    /// <summary>The reason code written when the base commit is not in the checkout.</summary>
    public const string BaseUnavailableReason = "base-unavailable";

    /// <summary>A full commit id as the workflow passes it: 40 lower-case hexadecimal characters (SHA-1) or 64 (SHA-256). A short or upper-case id is not accepted.</summary>
    private static readonly Regex ObjectName = new("^([0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly TimeSpan GitTimeLimit = TimeSpan.FromSeconds(30);

    private readonly string _repoRoot;
    private readonly string? _baseSha;
    private readonly long _maxFileBytes;

    /// <summary>
    /// A reader for the checkout at <paramref name="repoRoot"/> and the commit <paramref name="baseSha"/> (normally <c>EIP_BASE_SHA</c>). A file larger than
    /// <paramref name="maxFileBytes"/> (by default <see cref="TemplatesLimits.MaxBaseFileBytes"/>) is not read and gives <see cref="BaseFileStatus.TooLarge"/>.
    /// </summary>
    public GitBaseCommitReader(string repoRoot, string? baseSha, long maxFileBytes = TemplatesLimits.MaxBaseFileBytes)
    {
        _repoRoot = repoRoot;
        _baseSha = baseSha?.Trim();
        _maxFileBytes = maxFileBytes;
    }

    /// <inheritdoc />
    public BaseFileResult Read(string path)
    {
        var refusal = TemplatePaths.Check(path, out var cleaned);
        if (refusal != null)
            return new BaseFileResult(BaseFileStatus.Refused, RefusalReason: refusal);
        if (string.IsNullOrEmpty(_baseSha) || !ObjectName.IsMatch(_baseSha) || !Directory.Exists(_repoRoot))
            return new BaseFileResult(BaseFileStatus.BaseUnavailable);

        if (Git("cat-file", "-e", $"{_baseSha}^{{commit}}") is not { ExitCode: 0 })
            return new BaseFileResult(BaseFileStatus.BaseUnavailable);

        var type = Git("cat-file", "-t", $"{_baseSha}:{cleaned}");
        if (type is not { ExitCode: 0 } || type.Output.Trim() != "blob")
            return new BaseFileResult(BaseFileStatus.NotFound);
        var size = Git("cat-file", "-s", $"{_baseSha}:{cleaned}");
        if (size is not { ExitCode: 0 } || !long.TryParse(size.Output.Trim(), out var bytes))
            return new BaseFileResult(BaseFileStatus.NotFound);
        if (bytes > _maxFileBytes)
            return new BaseFileResult(BaseFileStatus.TooLarge);

        var shown = Git("show", "--no-textconv", $"{_baseSha}:{cleaned}");
        return shown is { ExitCode: 0 }
            ? new BaseFileResult(BaseFileStatus.Read, shown.Output)
            : new BaseFileResult(BaseFileStatus.NotFound);
    }

    private sealed record GitResult(int ExitCode, string Output);

    private GitResult? Git(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = _repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--no-pager");
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process == null)
                return null;
            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            _ = stderrTask.GetAwaiter().GetResult();
            if (!process.WaitForExit(GitTimeLimit))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            return new GitResult(process.ExitCode, stdout);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
