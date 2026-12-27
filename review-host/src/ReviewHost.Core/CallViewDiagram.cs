using System.Text;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>One lifeline of the call view: a class, or the module (file) of a function that no class holds.</summary>
/// <param name="Key">A stable key: the repository-relative path, and the class name for a method.</param>
/// <param name="Label">The name shown: the class name, or the file name for a module.</param>
public sealed record CallViewParticipant(string Key, string Label);

/// <summary>One call between two participants, drawn as an arrow labelled with the name of the function that is called.</summary>
public sealed record CallViewMessage(int From, int To, string Callee);

/// <summary>
/// The call view of a change: the classes and modules of the changed functions and of their direct callers and callees in the changed files,
/// and the calls between them that resolve from what the caller's file declares. <see cref="Participants"/> are in the order they first appear in
/// <see cref="Messages"/>; a message names participants by their index in that list.
/// </summary>
public sealed record CallViewDiagram(IReadOnlyList<CallViewParticipant> Participants, IReadOnlyList<CallViewMessage> Messages);

/// <summary>
/// Writes the call view into <c>report.md</c> as a Mermaid <c>sequenceDiagram</c> in a collapsed section. Every name in the diagram comes from the
/// pull request, so it is reduced to a small set of characters that neither Mermaid nor Markdown interprets: a name cannot end the code fence, close the
/// section, start a directive, an init block, a comment or a link, or add a line.
/// </summary>
public static class CallViewMermaid
{
    /// <summary>The most participants a diagram holds; a larger call view is not drawn.</summary>
    public const int MaxParticipants = 8;

    /// <summary>The most messages a diagram holds; a larger call view is not drawn.</summary>
    public const int MaxMessages = 20;

    /// <summary>
    /// The fewest steps (arrows, a call to itself included) a diagram needs to be shown. A view of one or two calls says no more than the walkthrough table, so
    /// <see cref="AppendSection"/> leaves it out; with the walkthrough off, nothing replaces it.
    /// </summary>
    public const int MinSteps = 3;

    /// <summary>The area of the analysis limit that says why no diagram was drawn.</summary>
    public const string LimitArea = "Report.CallView";

    /// <summary>The heading of the collapsed section.</summary>
    public const string Title = "Call view of changed code (drawn from the parsed source, not AI)";

    /// <summary>The longest label, in characters, after it is cleaned.</summary>
    public const int MaxLabelLength = 60;

    private static readonly Regex Hyphens = new("-{2,}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // Words that start a Mermaid directive or interaction in some diagram type. Kept as text with a trailing underscore, so they never act as keywords.
    private static readonly Regex DirectiveWords = new(
        @"(?<![A-Za-z0-9])(click|call|href|link|links|init|initialize|properties|details)(?![A-Za-z0-9])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Text that is safe as a Mermaid label and inside a Markdown code fence: letters, digits, space, <c>_</c>, <c>.</c>, <c>/</c>, <c>(</c>, <c>)</c> and single
    /// hyphens. Every other character (<c>;</c>, <c>#</c>, <c>%</c>, <c>&lt;</c>, <c>&gt;</c>, <c>:</c>, backticks, tildes, braces, quotes, line breaks and all
    /// non-ASCII text) becomes <c>_</c>. Runs of hyphens collapse to one, so no arrow (<c>--&gt;</c>, <c>-&gt;&gt;</c>) can form, and directive words get a
    /// trailing underscore. The result is at most <see cref="MaxLabelLength"/> characters and never empty.
    /// </summary>
    public static string CleanLabel(string? text)
    {
        var sb = new StringBuilder();
        foreach (var c in text ?? "")
        {
            var safe = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or ' ' or '_' or '.' or '/' or '(' or ')' or '-';
            sb.Append(safe ? c : '_');
            if (sb.Length > MaxLabelLength * 2)
                break;
        }
        var cleaned = Hyphens.Replace(sb.ToString(), "-");
        cleaned = DirectiveWords.Replace(cleaned, m => m.Value + "_").Trim();
        if (cleaned.Length > MaxLabelLength)
            cleaned = cleaned[..(MaxLabelLength - 3)].TrimEnd() + "...";
        return cleaned.Length == 0 ? "unnamed" : cleaned;
    }

    /// <summary>
    /// A participant id: <c>p</c>, the one-based index, <c>_</c> and the label reduced to <c>[A-Za-z0-9_]</c> (at most 24 characters). The prefix keeps
    /// every id unique and distinct from the Mermaid keywords (<c>end</c>, <c>note</c>, <c>participant</c> and the rest).
    /// </summary>
    public static string ParticipantId(int index, string label)
    {
        var sb = new StringBuilder();
        foreach (var c in label)
        {
            if (sb.Length >= 24)
                break;
            sb.Append(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_');
        }
        return $"p{index + 1}_{sb.ToString().Trim('_')}".TrimEnd('_');
    }

    /// <summary>The lines of the Mermaid block, fence included.</summary>
    public static IReadOnlyList<string> Render(CallViewDiagram diagram)
    {
        var lines = new List<string> { "```mermaid", "sequenceDiagram" };
        var ids = new List<string>();
        for (var i = 0; i < diagram.Participants.Count; i++)
        {
            var label = CleanLabel(diagram.Participants[i].Label);
            var id = ParticipantId(i, label);
            ids.Add(id);
            lines.Add($"    participant {id} as {label}");
        }
        foreach (var message in diagram.Messages.Where(m => IsDrawable(m, ids.Count)))
            lines.Add($"    {ids[message.From]}->>{ids[message.To]}: {CleanLabel(message.Callee)}()");
        lines.Add("```");
        return lines;
    }

    /// <summary>The steps that <see cref="Render"/> draws: the messages whose two participants are in the diagram.</summary>
    public static int StepCount(CallViewDiagram diagram) => diagram.Messages.Count(m => IsDrawable(m, diagram.Participants.Count));

    private static bool IsDrawable(CallViewMessage message, int participantCount) =>
        message.From >= 0 && message.From < participantCount && message.To >= 0 && message.To < participantCount;

    /// <summary>
    /// The collapsed section of <c>report.md</c>. Nothing is added when <paramref name="diagram"/> is null or has fewer than <see cref="MinSteps"/> steps.
    /// </summary>
    public static void AppendSection(List<string> lines, CallViewDiagram? diagram)
    {
        if (diagram == null || StepCount(diagram) < MinSteps)
            return;
        lines.Add("<details>");
        lines.Add($"<summary><strong>{Title}</strong></summary>");
        lines.Add("");
        lines.Add("Lifelines are the classes and modules of the changed functions and of their direct callers and callees in the changed files. An arrow is a call, in source order within each caller, that resolves from what the caller's file declares: its own class or module, an imported symbol or module, or a receiver whose class the file shows (`new`, a typed field, property, parameter or local, or the class name). Other calls, including library calls, constructors and property access, are not drawn.");
        lines.Add("");
        lines.AddRange(Render(diagram));
        lines.Add("");
        lines.Add("</details>");
        lines.Add("");
    }
}
