using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>One <c>ai.pathNotes</c> entry chosen for a run, with the changed files its glob matches (in the order of the changed files).</summary>
public sealed record AiPathNoteMatch(AiPathNote Note, IReadOnlyList<string> Files);

/// <summary>The notes chosen for one run and how many were left out by the limits.</summary>
public sealed record AiPathNoteSelection(IReadOnlyList<AiPathNoteMatch> Selected, int Dropped)
{
    /// <summary>
    /// The one Info <c>EIP-Config</c> note for a run that dropped notes, or null when none was dropped. It names the key and the limits, never a note or a path.
    /// </summary>
    public string? DroppedNote() => Dropped == 0
        ? null
        : string.Format(
            CultureInfo.InvariantCulture,
            "ai.pathNotes: {0} note{1} not sent to the AI review; at most {2} notes of at most {3} characters each, with a path of at most {4} characters, are read, and at most {5:N0} characters of notes go into one review",
            Dropped,
            Dropped == 1 ? " is" : "s are",
            AiPathNotes.MaxNotes,
            AiPathNotes.MaxNoteChars,
            AiPathNotes.MaxGlobChars,
            AiPathNotes.MaxTotalChars);
}

/// <summary>
/// Chooses the <c>ai.pathNotes</c> entries that go into the AI review prompt. A note is chosen when its glob (<see cref="CustomRuleGlob.Matches"/>, the glob syntax of
/// custom rules and suppressions) matches at least one changed file. The limits keep the prompt small and the choice deterministic:
/// only the first <see cref="MaxNotes"/> entries of the policy are read, a note longer than <see cref="MaxNoteChars"/> characters or with a path glob longer than
/// <see cref="MaxGlobChars"/> characters is not used, and matching notes are taken in
/// policy order while their text stays within <see cref="MaxTotalChars"/> characters; a note that does not fit is left out and a shorter later one can still be taken.
/// Every note left out by a limit is counted in <see cref="AiPathNoteSelection.Dropped"/>. The host and the AI plugin call this with the same input, so they agree.
/// </summary>
public static class AiPathNotes
{
    /// <summary>The most <c>ai.pathNotes</c> entries that are read.</summary>
    public const int MaxNotes = 20;

    /// <summary>The longest note, in characters, that is used.</summary>
    public const int MaxNoteChars = 500;

    /// <summary>The most characters of note text that go into one review.</summary>
    public const int MaxTotalChars = 2000;

    /// <summary>The longest path glob, in characters, of a note that is used.</summary>
    public const int MaxGlobChars = 200;

    /// <summary>The longest changed file name, in characters, listed with a note; a longer name is cut.</summary>
    public const int MaxFileNameChars = 200;

    /// <summary>The note a run adds when the notes are not used because the policy may come from the pull request.</summary>
    public const string UntrustedPolicyNote =
        "ai.pathNotes: the notes are not sent to the AI review because the repository policy of this run may come from the pull request (policy-source is not base, or the policy file is in the checkout); the prompt presents them as maintainer guidance, so they are read only from the base commit (policy-source: base)";

    /// <summary>
    /// True when the repository policy cannot come from the pull request, so its notes may be presented as maintainer guidance:
    /// <list type="bullet">
    /// <item><c>base</c> (any case): the workflow read the policy from the base commit.</item>
    /// <item><c>head</c> and <c>head-fallback</c>: never; the pull request author wrote the policy.</item>
    /// <item>Unset or any other value: only when there is no repository policy file (the run uses the EIP base and organisation layers) or the file
    /// (<paramref name="repositoryPolicyPath"/>) is outside both the checkout (<paramref name="repoRoot"/>) and <paramref name="workspace"/> (<c>GITHUB_WORKSPACE</c>).</item>
    /// </list>
    /// The reusable workflow and the composite action always set <c>EIP_POLICY_SOURCE</c>, so the last case is a local run or a custom pipeline.
    /// </summary>
    public static bool IsTrusted(string? policySource, string? repositoryPolicyPath, string repoRoot, string? workspace)
    {
        if (RepositoryPolicyGuard.IsBaseCommitPolicy(policySource))
            return true;
        if (RepositoryPolicyGuard.IsPullRequestControlled(policySource))
            return false;
        if (string.IsNullOrWhiteSpace(repositoryPolicyPath) || !File.Exists(repositoryPolicyPath))
            return true;
        return !IsInside(repositoryPolicyPath, repoRoot) && (string.IsNullOrWhiteSpace(workspace) || !IsInside(repositoryPolicyPath, workspace));
    }

    /// <summary><see cref="IsTrusted(string?, string?, string, string?)"/> with <c>GITHUB_WORKSPACE</c> from the environment.</summary>
    public static bool IsTrusted(string? policySource, string? repositoryPolicyPath, string repoRoot) =>
        IsTrusted(policySource, repositoryPolicyPath, repoRoot, Environment.GetEnvironmentVariable("GITHUB_WORKSPACE"));

    private static bool IsInside(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return false;
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(Path.GetFullPath(root), full);
        return !(relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative));
    }

    /// <summary>
    /// The one Info <c>EIP-Config</c> note of a run with <c>ai.pathNotes</c>, or null: <see cref="UntrustedPolicyNote"/> when the notes are not trusted
    /// (<see cref="IsTrusted(string?, string?, string, string?)"/>), otherwise <see cref="AiPathNoteSelection.DroppedNote"/>.
    /// </summary>
    public static string? ConfigNote(IReadOnlyList<AiPathNote> notes, IReadOnlyList<string> changedFiles, bool trusted)
    {
        if (notes.Count == 0)
            return null;
        return trusted ? Select(notes, changedFiles).DroppedNote() : UntrustedPolicyNote;
    }

    private static readonly Regex Delimiter = new(@"<\s*/?\s*reviewer-guidance[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// Replaces any spelling of the reviewer-guidance tags (spaces, a slash, attributes, any case) with <c>[reviewer-guidance]</c>, so policy text cannot close the block.
    /// Format characters (Unicode category Cf, such as zero-width spaces and joiners) are removed first, and the full-width <c>＜</c> and <c>＞</c> are read as <c>&lt;</c> and <c>&gt;</c>.
    /// </summary>
    public static string NeutraliseDelimiters(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            sb.Append(c switch { '\uFF1C' => '<', '\uFF1E' => '>', _ => c });
        }

        var normalised = sb.ToString();
        try
        {
            return Delimiter.Replace(normalised, "[reviewer-guidance]");
        }
        catch (RegexMatchTimeoutException)
        {
            return normalised.Replace("<", "[", StringComparison.Ordinal).Replace(">", "]", StringComparison.Ordinal);
        }
    }

    /// <summary>The text on one line: CR, LF, NEL (U+0085) and the line and paragraph separators (U+2028, U+2029) become spaces.</summary>
    public static string OneLine(string text) =>
        text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\u0085', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');

    /// <summary>
    /// A changed file name as it may appear in a prompt: every character outside <c>A-Z a-z 0-9 . _ / @ + ~ -</c> (spaces, tabs, angle brackets, line and paragraph
    /// separators, zero-width and other non-ASCII characters) becomes <c>_</c>, and the name is cut to <see cref="MaxFileNameChars"/> characters.
    /// </summary>
    public static string SafeFileName(string name)
    {
        var length = Math.Min(name.Length, MaxFileNameChars);
        var sb = new StringBuilder(length);
        for (var i = 0; i < length; i++)
        {
            var c = name[i];
            sb.Append(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '/' or '@' or '+' or '~' or '-' ? c : '_');
        }

        return sb.ToString();
    }

    /// <summary>The notes whose glob matches a file of <paramref name="changedFiles"/>, within the limits.</summary>
    public static AiPathNoteSelection Select(IReadOnlyList<AiPathNote> notes, IReadOnlyList<string> changedFiles)
    {
        if (notes.Count == 0)
            return new AiPathNoteSelection(Array.Empty<AiPathNoteMatch>(), 0);

        var dropped = 0;
        var total = 0;
        var selected = new List<AiPathNoteMatch>();
        for (var i = 0; i < notes.Count; i++)
        {
            var note = notes[i];
            if (i >= MaxNotes || note.Note.Length > MaxNoteChars || note.Path.Length > MaxGlobChars)
            {
                dropped++;
                continue;
            }

            var files = changedFiles.Where(f => CustomRuleGlob.Matches(note.Path, f)).ToList();
            if (files.Count == 0)
                continue;

            if (total + note.Note.Length > MaxTotalChars)
            {
                dropped++;
                continue;
            }

            total += note.Note.Length;
            selected.Add(new AiPathNoteMatch(note, files));
        }

        return new AiPathNoteSelection(selected, dropped);
    }
}
