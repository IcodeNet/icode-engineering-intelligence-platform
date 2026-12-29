using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>What happened when a file was read at the base commit.</summary>
public enum BaseFileStatus
{
    /// <summary>The file was read; <see cref="BaseFileResult.Content"/> holds it.</summary>
    Read,
    /// <summary>The base commit was found, but it has no file at the path (or the path is a directory).</summary>
    NotFound,
    /// <summary>
    /// The base commit is not in the checkout, no base commit was given, or git could not be run or ran past its time limit: the reason code
    /// <c>base-unavailable</c>.
    /// </summary>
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
/// Reads a file at the base commit with <c>git cat-file blob "&lt;base commit&gt;:&lt;path&gt;"</c> in the checkout, the commit that <c>EIP_BASE_SHA</c> names.
/// The path is checked with <see cref="TemplatePaths.Check"/> first, the commit must be a full commit id (40 or 64 lower-case hexadecimal characters), and git runs without a shell, so neither
/// can be read as an option or a command. A file is read only when the commit exists in the checkout and the path names a file (a blob) in it. The commit
/// is checked once per reader, and each file then costs one git process (<c>git cat-file blob</c>). Each git process has a 30-second time limit: a git that
/// runs past it is stopped, with any processes it started, and the read gives <see cref="BaseFileStatus.BaseUnavailable"/>, so the caller falls back.
/// </summary>
public sealed class GitBaseCommitReader : IBaseCommitReader
{
    /// <summary>The reason code written when the base commit is not in the checkout.</summary>
    public const string BaseUnavailableReason = "base-unavailable";

    /// <summary>A full commit id as the workflow passes it: 40 lower-case hexadecimal characters (SHA-1) or 64 (SHA-256). A short or upper-case id is not accepted.</summary>
    private static readonly Regex ObjectName = new("^([0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly TimeSpan DefaultGitTimeLimit = TimeSpan.FromSeconds(30);

    private readonly string _repoRoot;
    private readonly string? _baseSha;
    private readonly long _maxFileBytes;
    private readonly string _gitProgram;
    private readonly TimeSpan _gitTimeLimit;
    private bool? _commitAvailable;

    /// <summary>The most output kept from the commit check, which writes nothing when it succeeds.</summary>
    private const long CommitCheckOutputBytes = 4096;

    /// <summary>
    /// A reader for the checkout at <paramref name="repoRoot"/> and the commit <paramref name="baseSha"/> (normally <c>EIP_BASE_SHA</c>). A file larger than
    /// <paramref name="maxFileBytes"/> (by default <see cref="TemplatesLimits.MaxBaseFileBytes"/>) is not read and gives <see cref="BaseFileStatus.TooLarge"/>.
    /// </summary>
    public GitBaseCommitReader(string repoRoot, string? baseSha, long maxFileBytes = TemplatesLimits.MaxBaseFileBytes)
        : this(repoRoot, baseSha, maxFileBytes, "git", DefaultGitTimeLimit)
    {
    }

    /// <summary>A reader that runs <paramref name="gitProgram"/> in place of git, with the time limit <paramref name="gitTimeLimit"/> (tests).</summary>
    internal GitBaseCommitReader(string repoRoot, string? baseSha, long maxFileBytes, string gitProgram, TimeSpan gitTimeLimit)
    {
        _repoRoot = repoRoot;
        _baseSha = baseSha?.Trim();
        _maxFileBytes = maxFileBytes;
        _gitProgram = gitProgram;
        _gitTimeLimit = gitTimeLimit;
    }

    /// <inheritdoc />
    public BaseFileResult Read(string path)
    {
        var refusal = TemplatePaths.Check(path, out var cleaned);
        if (refusal != null)
            return new BaseFileResult(BaseFileStatus.Refused, RefusalReason: refusal);
        if (!CommitAvailable())
            return new BaseFileResult(BaseFileStatus.BaseUnavailable);

        // One git process per file: "git cat-file blob" fails for a missing path, a folder (a tree) or a submodule (a commit), and the output is read only up
        // to the size cap, so a larger file is stopped there and never held in memory.
        var shown = BoundedProcess.Run(_gitProgram, _repoRoot, ["--no-pager", "cat-file", "blob", $"{_baseSha}:{cleaned}"], _maxFileBytes, _gitTimeLimit);
        return shown switch
        {
            null => new BaseFileResult(BaseFileStatus.BaseUnavailable),
            { OverLimit: true } => new BaseFileResult(BaseFileStatus.TooLarge),
            { ExitCode: 0 } => new BaseFileResult(BaseFileStatus.Read, shown.Text),
            _ => new BaseFileResult(BaseFileStatus.NotFound)
        };
    }

    /// <summary>
    /// Whether the commit is a full commit id that names a commit in the checkout. Git is asked once per reader, and the answer is kept, so a run that reads
    /// many files checks the commit once.
    /// </summary>
    private bool CommitAvailable()
    {
        if (_commitAvailable is { } known)
            return known;
        var available = !string.IsNullOrEmpty(_baseSha) && ObjectName.IsMatch(_baseSha) && Directory.Exists(_repoRoot)
            && BoundedProcess.Run(_gitProgram, _repoRoot, ["--no-pager", "cat-file", "-e", $"{_baseSha}^{{commit}}"], CommitCheckOutputBytes, _gitTimeLimit) is { ExitCode: 0, OverLimit: false };
        _commitAvailable = available;
        return available;
    }
}
