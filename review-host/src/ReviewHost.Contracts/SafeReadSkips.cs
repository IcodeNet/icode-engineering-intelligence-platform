namespace ReviewHost.Contracts;

/// <summary>Limits shared by every safe read of a file from a pull request checkout.</summary>
public static class SafeReadLimits
{
    /// <summary>Largest file read, in bytes (2 MB).</summary>
    public const long MaxFileBytes = 2 * 1024 * 1024;
}

/// <summary>Why a safe file reader did or did not read a file.</summary>
public enum SafeReadStatus
{
    /// <summary>The file was read.</summary>
    Ok,
    /// <summary>The file does not exist (a deleted file, for example).</summary>
    Missing,
    /// <summary>The path leaves the repository root.</summary>
    OutsideRepository,
    /// <summary>The path, or one of its parent directories, is a symbolic link or reparse point.</summary>
    SymbolicLink,
    /// <summary>The path is not a regular file: a directory, a named pipe (FIFO), a socket or a character or block device.</summary>
    NotRegularFile,
    /// <summary>The file is larger than <see cref="SafeReadLimits.MaxFileBytes"/>.</summary>
    TooLarge
}

/// <summary>
/// Counts the files a run skipped because they were not safe to read, so a run reports one combined note instead of one per file or
/// per feature. Only symbolic links and oversize files are counted, once per file path however many checks read it. A missing file
/// (a deleted file), a directory (a submodule) and a path outside the repository are skipped without a note. Safe to share between
/// plugins that run in parallel.
/// </summary>
public sealed class SafeReadSkips
{
    private readonly object _gate = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private int _links;
    private int _tooLarge;

    /// <summary>The number of files skipped.</summary>
    public int Count { get { lock (_gate) return _links + _tooLarge; } }

    /// <summary>The number of files skipped because the path is, or is under, a symbolic link.</summary>
    public int SymbolicLinks { get { lock (_gate) return _links; } }

    /// <summary>The number of files skipped because they are larger than <see cref="SafeReadLimits.MaxFileBytes"/>.</summary>
    public int TooLarge { get { lock (_gate) return _tooLarge; } }

    /// <summary>
    /// Records the status of one read. When <paramref name="path"/> is given, a path already recorded is not counted again,
    /// so a file that several checks skip counts once.
    /// </summary>
    public void Record(SafeReadStatus status, string? path = null)
    {
        if (status is not (SafeReadStatus.SymbolicLink or SafeReadStatus.TooLarge))
            return;
        lock (_gate)
        {
            if (path != null && !_seen.Add(path.Replace('\\', '/')))
                return;
            if (status == SafeReadStatus.SymbolicLink)
                _links++;
            else
                _tooLarge++;
        }
    }

    /// <summary>
    /// Adds what was skipped to <paramref name="limits"/>: one <see cref="AnalysisLimitKinds.Skip"/> entry in the area <c>SafeFileReader</c> for the symbolic links
    /// and one for the files over <see cref="SafeReadLimits.MaxFileBytes"/>, each with its count. Nothing is added when nothing was skipped.
    /// Call it once the checks have read their files; an identical entry is recorded once, so a second call adds nothing new.
    /// </summary>
    public void AddTo(AnalysisLimits limits)
    {
        int links, tooLarge;
        lock (_gate)
        {
            links = _links;
            tooLarge = _tooLarge;
        }
        if (links > 0)
            limits.Record("SafeFileReader", AnalysisLimitKinds.Skip, $"{links} changed file(s) are a symbolic link or under one and were not read; checks that read file content do not see them.", links);
        if (tooLarge > 0)
            limits.Record("SafeFileReader", AnalysisLimitKinds.Skip, $"{tooLarge} changed file(s) are larger than {SafeReadLimits.MaxFileBytes / (1024 * 1024)} MB and were not read; checks that read file content do not see them.", tooLarge);
    }

    /// <summary>One sentence for the run, or null when nothing was skipped. <paramref name="prefix"/> names the note, for example <c>Safe file reads</c>.</summary>
    public string? ToNote(string prefix)
    {
        int links, tooLarge;
        lock (_gate)
        {
            links = _links;
            tooLarge = _tooLarge;
        }
        if (links + tooLarge == 0)
            return null;
        var parts = new List<string>();
        if (links > 0)
            parts.Add($"symbolic link or under one: {links}");
        if (tooLarge > 0)
            parts.Add($"larger than {SafeReadLimits.MaxFileBytes / (1024 * 1024)} MB: {tooLarge}");
        return $"{prefix}: {links + tooLarge} changed file(s) were not read ({string.Join("; ", parts)})";
    }
}
