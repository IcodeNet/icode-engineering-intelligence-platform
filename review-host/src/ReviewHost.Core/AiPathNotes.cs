using System.Globalization;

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
            "ai.pathNotes: {0} note{1} not sent to the AI review; at most {2} notes of at most {3} characters each are read, and at most {4:N0} characters of notes go into one review",
            Dropped,
            Dropped == 1 ? " is" : "s are",
            AiPathNotes.MaxNotes,
            AiPathNotes.MaxNoteChars,
            AiPathNotes.MaxTotalChars);
}

/// <summary>
/// Chooses the <c>ai.pathNotes</c> entries that go into the AI review prompt. A note is chosen when its glob (<see cref="CustomRuleGlob.Matches"/>, the glob syntax of
/// custom rules and suppressions) matches at least one changed file. The limits keep the prompt small and the choice deterministic:
/// only the first <see cref="MaxNotes"/> entries of the policy are read, a note longer than <see cref="MaxNoteChars"/> characters is not used, and matching notes are taken in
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
            if (i >= MaxNotes || note.Note.Length > MaxNoteChars)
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
