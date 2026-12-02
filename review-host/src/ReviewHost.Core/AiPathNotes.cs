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

    /// <summary>The note a run adds when the notes are not used because the pull request controls the policy.</summary>
    public const string UntrustedPolicyNote =
        "ai.pathNotes: the notes are not sent to the AI review because the policy of this run comes from the pull request (policy-source head or head-fallback); the prompt presents them as maintainer guidance, so they are read only from the base commit (policy-source: base)";

    /// <summary>
    /// True when the policy does not come from the pull request: the source is <c>base</c>, or unset (a run outside the workflow, where the policy is the runner's own file).
    /// With <c>head</c> or <c>head-fallback</c> the pull request author wrote the policy, so the notes are not used.
    /// </summary>
    public static bool IsTrusted(string? policySource) => !RepositoryPolicyGuard.IsPullRequestControlled(policySource);

    /// <summary>
    /// The one Info <c>EIP-Config</c> note of a run with <c>ai.pathNotes</c>, or null: <see cref="UntrustedPolicyNote"/> when the pull request controls the policy,
    /// otherwise <see cref="AiPathNoteSelection.DroppedNote"/>.
    /// </summary>
    public static string? ConfigNote(IReadOnlyList<AiPathNote> notes, IReadOnlyList<string> changedFiles, string? policySource)
    {
        if (notes.Count == 0)
            return null;
        return IsTrusted(policySource) ? Select(notes, changedFiles).DroppedNote() : UntrustedPolicyNote;
    }

    private static readonly Regex Delimiter = new(@"<\s*/?\s*reviewer-guidance[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    /// <summary>Replaces any spelling of the reviewer-guidance tags (spaces, a slash, attributes, any case) with <c>[reviewer-guidance]</c>, so policy text cannot close the block.</summary>
    public static string NeutraliseDelimiters(string text)
    {
        try
        {
            return Delimiter.Replace(text, "[reviewer-guidance]");
        }
        catch (RegexMatchTimeoutException)
        {
            return text.Replace("<", "[", StringComparison.Ordinal).Replace(">", "]", StringComparison.Ordinal);
        }
    }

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
