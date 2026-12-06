using System.Text.Json;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost.Plugins.Autofix;

/// <summary>The patches of a reply by finding id, or the reason the reply was refused as a whole.</summary>
public sealed record FixReply(IReadOnlyDictionary<string, string> Patches, string? Error)
{
    public bool IsValid => Error == null;
}

/// <summary>A finding and the content of its file at the head commit.</summary>
public sealed record FixTarget(Finding Finding, string Content);

/// <summary>
/// The result for one finding: <c>accepted</c> with the patch and the patched content, <c>rejected</c> (the patch failed a limit) or <c>refused</c>
/// (the finding is not eligible). <see cref="Detail"/> is written by EIP and never holds reply text.
/// </summary>
public sealed record FixOutcome(string FindingId, string Status, string? Reason, string? Detail, int ChangedLines, string? Patch, string? PatchedContent)
{
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Refused = "refused";

    /// <summary>The trimmed path that the patch was validated against, set only on an accepted outcome; a writer uses exactly this path.</summary>
    public string? Path { get; init; }
}

/// <summary>
/// Reads a model reply as the strict fix JSON and validates each patch against the diff limits of <c>docs/design/ai-autofix.md</c>. It is a pure function: the
/// reply is data, never run and never treated as instructions, and no program is started.
/// </summary>
public static class FixProposal
{
    /// <summary>The largest reply that is read.</summary>
    public const int MaxReplyChars = 256 * 1024;

    private const string RedactionMarker = "[REDACTED:";

    /// <summary>
    /// Parses <c>{"fixes": [ {"findingId": "...", "patch": "..."} ]}</c> and nothing else: no text around the object, no other property, no duplicate
    /// property or finding id. Any deviation refuses the whole reply.
    /// </summary>
    public static FixReply ParseReply(string? reply)
    {
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(reply) || reply.Length > MaxReplyChars)
            return new FixReply(empty, "empty or too large");
        try
        {
            using var document = JsonDocument.Parse(reply);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !OnlyProperties(root, "fixes") || !root.TryGetProperty("fixes", out var fixes) || fixes.ValueKind != JsonValueKind.Array)
                return new FixReply(empty, "not a fixes object");
            var patches = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var fix in fixes.EnumerateArray())
            {
                if (fix.ValueKind != JsonValueKind.Object || !OnlyProperties(fix, "findingId", "patch")
                    || !fix.TryGetProperty("findingId", out var id) || id.ValueKind != JsonValueKind.String
                    || !fix.TryGetProperty("patch", out var patch) || patch.ValueKind != JsonValueKind.String)
                    return new FixReply(empty, "malformed fix entry");
                if (!patches.TryAdd(id.GetString()!, patch.GetString()!))
                    return new FixReply(empty, "duplicate finding id");
            }
            return new FixReply(patches, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // A lone surrogate, escaped or raw, in a string or a property name ends up here: the reply is refused, never thrown.
            return new FixReply(empty, "not JSON");
        }
    }

    /// <summary>
    /// Validates the reply for every target. Ineligible findings are refused before the reply is read; each patch is then checked alone, and the run caps
    /// (<see cref="FixLimits.MaxFiles"/> and <see cref="FixLimits.MaxChangedLines"/>) and the rule of one fix per file are applied to the accepted patches in the order of the targets.
    /// A patch for a finding id that is not a target is ignored.
    /// </summary>
    public static IReadOnlyList<FixOutcome> Evaluate(IReadOnlyList<FixTarget> targets, string? reply, FixLimits? limits = null)
    {
        limits ??= new FixLimits();
        var runFindings = targets.Select(t => t.Finding).ToList();
        var parsed = ParseReply(reply);
        var outcomes = new List<FixOutcome>();
        // Paths compare ignoring case, as in FixEligibility, so that src/A.cs and src/a.cs count as one file on a case-insensitive file system.
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        foreach (var target in targets)
        {
            var id = target.Finding.Id;
            if (FixEligibility.Check(target.Finding, runFindings, limits) is { } refusal)
            {
                outcomes.Add(new FixOutcome(id, FixOutcome.Refused, refusal, null, 0, null, null));
                continue;
            }
            if (!parsed.IsValid)
            {
                outcomes.Add(new FixOutcome(id, FixOutcome.Rejected, FixReasons.NoPatch, "reply " + parsed.Error, 0, null, null));
                continue;
            }
            if (!parsed.Patches.TryGetValue(id, out var patch))
            {
                outcomes.Add(new FixOutcome(id, FixOutcome.Rejected, FixReasons.NoPatch, "no patch for the finding", 0, null, null));
                continue;
            }

            var outcome = Validate(target, patch, limits);
            if (outcome.Status == FixOutcome.Accepted)
            {
                // Each patch is checked against the file as the pull request has it, so a second fix to the same file in one run is not applied on top of the first.
                var file = outcome.Path!;
                if (files.Contains(file))
                    outcome = outcome with { Status = FixOutcome.Rejected, Reason = FixReasons.OneFixPerFile, Detail = "another finding of the run fixes this file", Patch = null, PatchedContent = null, Path = null };
                else if (files.Count + 1 > limits.MaxFiles || total + outcome.ChangedLines > limits.MaxChangedLines)
                    outcome = outcome with { Status = FixOutcome.Rejected, Reason = FixReasons.CapExceeded, Detail = "run cap", Patch = null, PatchedContent = null, Path = null };
                else
                {
                    files.Add(file);
                    total += outcome.ChangedLines;
                }
            }
            outcomes.Add(outcome);
        }
        return outcomes;
    }

    /// <summary>Validates one finding's patch against its file content. The finding is assumed eligible: only <see cref="Evaluate"/>, which checks <see cref="FixEligibility"/> first, calls it.</summary>
    internal static FixOutcome Validate(FixTarget target, string patch, FixLimits limits)
    {
        var finding = target.Finding;
        FixOutcome Reject(string reason, string detail, int changed = 0) => new(finding.Id, FixOutcome.Rejected, reason, detail, changed, null, null);

        if (string.IsNullOrWhiteSpace(patch))
            return Reject(FixReasons.NoPatch, "empty patch");
        var parsed = FixPatch.Parse(patch);
        // Path rules come before structural ones, so a patch that reaches for a denied file is named for that even when another section is malformed.
        foreach (var file in parsed.Files)
        {
            if (FixPaths.Check(file.Path, limits) is { } pathReason)
                return Reject(pathReason, "patch path");
            if (!string.Equals(file.Path, finding.File.Trim(), StringComparison.Ordinal))
                return Reject(FixReasons.FileNotInPr, "a file other than the finding's file");
        }
        if (parsed.Reason != null)
            return Reject(parsed.Reason, parsed.Detail ?? "");
        if (target.Content.Contains('\0'))
            return Reject(FixReasons.Binary, "the file holds a NUL byte");

        var hunks = parsed.Files.Single().Hunks;
        var changed = hunks.Sum(h => h.Lines.Count(l => l.Kind != ' '));
        if (changed == 0)
            return Reject(FixReasons.NoPatch, "the patch changes nothing");
        if (hunks.Any(h => h.Lines.Any(l => l.Kind == '+' && l.Text.Contains(RedactionMarker, StringComparison.Ordinal))))
            return Reject(FixReasons.RedactionMarker, "an added line holds a redaction marker", changed);
        if (hunks.Any(h => h.Lines.Any(l => l.Kind == '+' && IsUnsafe(l.Text))))
            return Reject(FixReasons.UnsafeCharacter, "an added line holds a control character, a line or paragraph separator, a Hangul filler or an invisible character", changed);

        var line = finding.Line ?? 0;
        var low = line - limits.LineWindow;
        var high = line + limits.LineWindow;
        foreach (var hunk in hunks)
        {
            var number = hunk.OldCount == 0 ? hunk.OldStart + 1 : hunk.OldStart;
            foreach (var hunkLine in hunk.Lines)
            {
                // A removed line must lie in the window; an added line goes in before old line 'number', which may be one past the window.
                if ((hunkLine.Kind == '-' && (number < low || number > high)) || (hunkLine.Kind == '+' && (number < low || number > high + 1)))
                    return Reject(FixReasons.OutsideFindingRange, "a change outside the finding's lines", changed);
                if (hunkLine.Kind != '+')
                    number++;
            }
        }

        if (changed > limits.MaxChangedLinesPerFinding)
            return Reject(FixReasons.CapExceeded, "finding cap", changed);
        if (FixPatch.Apply(target.Content, hunks) is not { } patched)
            return Reject(FixReasons.ApplyCheckFailed, "the patch does not apply cleanly", changed);
        return new FixOutcome(finding.Id, FixOutcome.Accepted, null, null, changed, patch, patched) { Path = parsed.Files.Single().Path };
    }

    /// <summary>
    /// True when an added line holds a control character other than tab (NUL, carriage return, escape, backspace, delete, the C1 controls and U+0085, which C#
    /// reads as a line terminator), U+2028 or U+2029 (which C# and JavaScript read as line terminators, so they can end a comment and hide the code after it),
    /// a Hangul filler (U+115F, U+1160, U+3164, U+FFA0) or a character that <see cref="TextNormaliser.StripInvisibleCharacters"/> removes (format and
    /// bidirectional controls).
    /// </summary>
    private static bool IsUnsafe(string text) =>
        text.Any(c => (char.IsControl(c) && c != '\t') || c is '\u2028' or '\u2029' or '\u115F' or '\u1160' or '\u3164' or '\uFFA0')
        || !string.Equals(TextNormaliser.StripInvisibleCharacters(text), text, StringComparison.Ordinal);

    private static bool OnlyProperties(JsonElement element, params string[] names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!names.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                return false;
        }
        return true;
    }
}
