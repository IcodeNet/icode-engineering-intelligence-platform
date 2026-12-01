using System.Text.Json;
using ReviewHost.Contracts;

namespace ReviewHost.Plugins;

/// <summary>What <see cref="AiReplyParser.Parse"/> read from a reply: whether it was JSON of the expected shape, the findings in it and how many entries it had to skip.</summary>
/// <param name="IsValid">False when the text is not JSON, or its root is neither an object nor an array. An object without <c>findings</c> is valid and has none.</param>
/// <param name="Findings">The findings that have at least a <c>file</c> and a <c>message</c>, with ids <c>AICodeReview-0</c>, <c>-1</c> and so on in reply order.</param>
/// <param name="Malformed">Entries that are not objects, or lack a <c>file</c> or a <c>message</c>.</param>
internal readonly record struct AiParsedReply(bool IsValid, IReadOnlyList<Finding> Findings, int Malformed);

/// <summary>
/// Reads the findings from a model reply, one entry at a time: an entry that cannot be read is counted and skipped, so it does not discard the
/// others. Unknown properties are ignored. The reader trims a Markdown code fence and, failing that, text around the outermost braces.
/// The result is not yet validated against the diff (see <see cref="AiFindingValidator"/>).
/// </summary>
internal static class AiReplyParser
{
    private static readonly AiParsedReply Invalid = new(false, [], 0);

    public static AiParsedReply Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Invalid;

        var json = StripCodeFence(text);
        if (TryParse(json, out var parsed))
            return parsed;

        var open = json.IndexOf('{');
        var close = json.LastIndexOf('}');
        if (open >= 0 && close > open && TryParse(json[open..(close + 1)], out parsed))
            return parsed;

        return Invalid;
    }

    private static bool TryParse(string json, out AiParsedReply parsed)
    {
        parsed = Invalid;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement array;
            if (root.ValueKind == JsonValueKind.Array)
            {
                array = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty("findings", out array))
                {
                    parsed = new AiParsedReply(true, [], 0);
                    return true;
                }

                if (array.ValueKind != JsonValueKind.Array)
                    return false;
            }
            else
            {
                return false;
            }

            var findings = new List<Finding>();
            var malformed = 0;
            foreach (var item in array.EnumerateArray())
            {
                if (TryReadFinding(item, findings.Count, out var finding))
                    findings.Add(finding);
                else
                    malformed++;
            }

            parsed = new AiParsedReply(true, findings, malformed);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadFinding(JsonElement item, int index, out Finding finding)
    {
        finding = null!;
        if (item.ValueKind != JsonValueKind.Object)
            return false;

        var file = ReadString(item, "file");
        var message = ReadString(item, "message");
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(message))
            return false;

        var severityText = ReadString(item, "severity");
        if (severityText == null || !Enum.TryParse<Severity>(severityText, ignoreCase: true, out var severity) || !Enum.IsDefined(severity))
            severity = Severity.Info;

        int? line = null;
        if (item.TryGetProperty("line", out var lineElement) && lineElement.ValueKind == JsonValueKind.Number
            && lineElement.TryGetInt32(out var lineNumber) && lineNumber > 0)
            line = lineNumber;

        // A missing or non-numeric confidence stays null; ai.minConfidence counts null as 0.
        double? confidence = null;
        if (item.TryGetProperty("confidence", out var confidenceElement) && confidenceElement.ValueKind == JsonValueKind.Number
            && confidenceElement.TryGetDouble(out var confidenceValue) && double.IsFinite(confidenceValue))
            confidence = confidenceValue;

        finding = new Finding
        {
            Id = $"AICodeReview-{index}",
            Severity = severity,
            Rule = ReadString(item, "rule") ?? "",
            Message = message,
            File = file,
            Line = line,
            Category = ReadString(item, "category") ?? "",
            Suggestion = ReadString(item, "suggestion"),
            Confidence = confidence
        };
        return true;
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    /// <summary>Strips an optional Markdown code fence (for example <c>```json ... ```</c>) from the reply.</summary>
    private static string StripCodeFence(string text)
    {
        var t = text.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal))
        {
            var first = t.IndexOf('\n');
            if (first > 0 && t.EndsWith("```", StringComparison.Ordinal))
                return t[(first + 1)..t.LastIndexOf("```", StringComparison.Ordinal)].Trim();
        }

        return t;
    }
}
