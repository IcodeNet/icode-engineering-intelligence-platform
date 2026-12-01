using System.Text.Json;

namespace ReviewHost.Plugins;

/// <summary>
/// The JSON schema sent with <c>ai.responseFormat: json-schema</c>. Every property is required, every object is closed, and the optional values
/// (<c>line</c>, <c>suggestion</c>) are nullable, which is what strict structured output requires. It has no <c>minimum</c>, <c>maximum</c>,
/// <c>minLength</c> or <c>maxLength</c>, because several providers reject them; the host clamps and caps instead (<see cref="AiFindingValidator"/>).
/// </summary>
internal static class AiFindingsSchema
{
    internal const string Name = "eip_findings";

    internal const string Json = """
        {
          "type": "object",
          "properties": {
            "findings": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "rule": { "type": "string" },
                  "severity": { "type": "string", "enum": ["Info", "Minor", "Major", "Blocker"] },
                  "message": { "type": "string" },
                  "file": { "type": "string" },
                  "line": { "type": ["integer", "null"] },
                  "suggestion": { "type": ["string", "null"] },
                  "category": { "type": "string" },
                  "confidence": { "type": "number" }
                },
                "required": ["rule", "severity", "message", "file", "line", "suggestion", "category", "confidence"],
                "additionalProperties": false
              }
            }
          },
          "required": ["findings"],
          "additionalProperties": false
        }
        """;

    /// <summary>The schema as a stand-alone element that the chat client can send.</summary>
    internal static JsonElement Element { get; } = JsonSerializer.Deserialize<JsonElement>(Json);
}
