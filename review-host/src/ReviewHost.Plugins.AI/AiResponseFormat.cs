using ReviewHost.Core;

namespace ReviewHost.Plugins;

/// <summary>How a reply is constrained for one call. The names match the values of <c>ai.responseFormat</c>.</summary>
public enum AiResponseFormat
{
    /// <summary>JSON object mode (<c>response_format</c> of type <c>json_object</c>). The prompt names the shape. This is the default.</summary>
    JsonObject = 0,

    /// <summary>The findings schema (<c>response_format</c> of type <c>json_schema</c>).</summary>
    JsonSchema = 1,

    /// <summary>No <c>response_format</c> is sent; only the prompt asks for JSON.</summary>
    None = 2
}

/// <summary>Maps <see cref="AiResponseFormat"/> to and from the text of the policy and of the audit block.</summary>
internal static class AiResponseFormatNames
{
    public static string ToText(AiResponseFormat format) => format switch
    {
        AiResponseFormat.JsonSchema => AiResponseFormats.JsonSchema,
        AiResponseFormat.None => AiResponseFormats.None,
        _ => AiResponseFormats.JsonObject
    };

    /// <summary>The format named by <c>ai.responseFormat</c>; a missing or unknown value is JSON object mode.</summary>
    public static AiResponseFormat FromText(string? text) => AiResponseFormats.Normalise(text) switch
    {
        AiResponseFormats.JsonSchema => AiResponseFormat.JsonSchema,
        AiResponseFormats.None => AiResponseFormat.None,
        _ => AiResponseFormat.JsonObject
    };
}
