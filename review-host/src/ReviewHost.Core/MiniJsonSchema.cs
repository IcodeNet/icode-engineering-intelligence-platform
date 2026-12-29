using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReviewHost.Core;

/// <summary>
/// A small JSON Schema reader, so that neither the host nor the contract tests need a validator package. The host validates the
/// baseline decisions file with it (<see cref="BaselineDecisions"/>); the tests check the artefact writers. It supports exactly the keywords
/// the files in <c>schemas/</c> use: <c>type</c> (a name or a list), <c>properties</c>, <c>required</c>, <c>items</c>,
/// <c>additionalProperties</c> (a boolean or a schema), <c>const</c>, <c>pattern</c>, <c>minimum</c> (the lowest number allowed) and a local <c>$ref</c> to <c>#/$defs/&lt;name&gt;</c>.
/// Annotation keywords (<c>description</c>, <c>format</c>, <c>title</c>, <c>x-*</c>) are ignored. A keyword outside this list in a schema file is
/// a test failure, so the files cannot rely on a keyword that no test checks.
/// </summary>
internal sealed class MiniJsonSchema
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$defs", "$ref", "$comment", "title", "description", "type", "properties", "required", "items",
        "additionalProperties", "const", "pattern", "format", "minimum"
    };

    private readonly JsonElement _root;

    public MiniJsonSchema(JsonElement root)
    {
        _root = root;
    }

    /// <summary>
    /// Validates <paramref name="instance"/>. With <paramref name="rejectUndescribed"/>, a property that the schema does not list is an error
    /// in every object that lists properties, which turns the schema's forward-compatible top level into a check that the schema
    /// describes everything a writer emits.
    /// </summary>
    public List<string> Validate(JsonElement instance, bool rejectUndescribed)
    {
        var errors = new List<string>();
        Check(_root, instance, "$", errors, rejectUndescribed);
        return errors;
    }

    /// <summary>The paths of every property the schema lists, for example <c>$.findings[].Rule</c>. Map keys (<c>additionalProperties</c> as a schema) are not paths.</summary>
    public HashSet<string> DescribedPaths()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        Describe(_root, "$", paths);
        return paths;
    }

    /// <summary>The paths of every property in <paramref name="instance"/>, in the same notation as <see cref="DescribedPaths"/>.</summary>
    public static void CollectEmittedPaths(JsonElement instance, string path, HashSet<string> paths)
    {
        if (instance.ValueKind == JsonValueKind.Object)
        {
            foreach (var member in instance.EnumerateObject())
            {
                var child = path + "." + member.Name;
                paths.Add(child);
                CollectEmittedPaths(member.Value, child, paths);
            }
        }
        else if (instance.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in instance.EnumerateArray())
                CollectEmittedPaths(item, path + "[]", paths);
        }
    }

    /// <summary>Keywords used anywhere in the schema that this reader does not check. Empty when the reader covers the file.</summary>
    public List<string> UnsupportedKeywords()
    {
        var found = new List<string>();
        Scan(_root, "$", found);
        return found;
    }

    private void Scan(JsonElement schema, string path, List<string> found)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return;
        var hasReference = schema.TryGetProperty("$ref", out _);
        foreach (var member in schema.EnumerateObject())
        {
            if (!Known.Contains(member.Name) && !member.Name.StartsWith("x-", StringComparison.Ordinal))
                found.Add(path + "." + member.Name);
            // Check follows a $ref and ignores its siblings, so only annotations may stand beside one.
            else if (hasReference && member.Name != "$ref" && member.Name != "description" && member.Name != "title" && member.Name != "$comment")
                found.Add(path + "." + member.Name + " (beside $ref)");
        }
        if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
            foreach (var p in props.EnumerateObject())
                Scan(p.Value, path + ".properties." + p.Name, found);
        if (schema.TryGetProperty("$defs", out var defs) && defs.ValueKind == JsonValueKind.Object)
            foreach (var d in defs.EnumerateObject())
                Scan(d.Value, path + ".$defs." + d.Name, found);
        if (schema.TryGetProperty("items", out var items))
            Scan(items, path + ".items", found);
        if (schema.TryGetProperty("additionalProperties", out var additional))
            Scan(additional, path + ".additionalProperties", found);
    }

    private JsonElement Resolve(string reference)
    {
        const string prefix = "#/$defs/";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported $ref '{reference}'.");
        return _root.GetProperty("$defs").GetProperty(reference.Substring(prefix.Length));
    }

    private void Describe(JsonElement schema, string path, HashSet<string> paths)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return;
        if (schema.TryGetProperty("$ref", out var reference))
        {
            Describe(Resolve(reference.GetString()!), path, paths);
            return;
        }
        if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in props.EnumerateObject())
            {
                var child = path + "." + p.Name;
                paths.Add(child);
                Describe(p.Value, child, paths);
            }
        }
        if (schema.TryGetProperty("items", out var items))
            Describe(items, path + "[]", paths);
    }

    private static bool TypeMatches(JsonElement type, JsonElement value)
    {
        if (type.ValueKind == JsonValueKind.Array)
        {
            foreach (var one in type.EnumerateArray())
                if (TypeMatches(one, value))
                    return true;
            return false;
        }
        return type.GetString() switch
        {
            "null" => value.ValueKind == JsonValueKind.Null,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False,
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            _ => false
        };
    }

    // The checks of one value against const, pattern (a string) and minimum (a number).
    private static void CheckValue(JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        if (schema.TryGetProperty("const", out var constant) && constant.GetRawText() != value.GetRawText())
            errors.Add($"{path}: expected {constant.GetRawText()} but found {value.GetRawText()}");
        if (value.ValueKind == JsonValueKind.String && schema.TryGetProperty("pattern", out var pattern)
            && !Regex.IsMatch(value.GetString()!, pattern.GetString()!, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            errors.Add($"{path}: '{value.GetString()}' does not match {pattern.GetString()}");
        if (value.ValueKind == JsonValueKind.Number && schema.TryGetProperty("minimum", out var minimum) && value.GetDouble() < minimum.GetDouble())
            errors.Add($"{path}: {value.GetRawText()} is below the minimum {minimum.GetRawText()}");
    }

    private void Check(JsonElement schema, JsonElement value, string path, List<string> errors, bool rejectUndescribed)
    {
        if (schema.ValueKind == JsonValueKind.True)
            return;
        if (schema.ValueKind == JsonValueKind.False)
        {
            errors.Add(path + ": no value is allowed here");
            return;
        }
        if (schema.TryGetProperty("$ref", out var reference))
        {
            Check(Resolve(reference.GetString()!), value, path, errors, rejectUndescribed);
            return;
        }
        if (schema.TryGetProperty("type", out var type) && !TypeMatches(type, value))
        {
            errors.Add($"{path}: expected type {type.GetRawText()} but found {value.ValueKind}");
            return;
        }
        CheckValue(schema, value, path, errors);
        if (value.ValueKind == JsonValueKind.Object)
            CheckObject(schema, value, path, errors, rejectUndescribed);
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
            CheckArray(items, value, path, errors, rejectUndescribed);
    }

    // An object: its required properties, then each member against its property schema, additionalProperties, or the undescribed check.
    private void CheckObject(JsonElement schema, JsonElement value, string path, List<string> errors, bool rejectUndescribed)
    {
        CheckRequired(schema, value, path, errors);
        JsonElement? props = schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : null;
        JsonElement? additional = schema.TryGetProperty("additionalProperties", out var a) ? a : null;
        foreach (var member in value.EnumerateObject())
            CheckMember(props, additional, member, path + "." + member.Name, errors, rejectUndescribed);
    }

    // One member of an object: its property schema first, then an additionalProperties schema, then additionalProperties false, then the undescribed check.
    private void CheckMember(JsonElement? props, JsonElement? additional, JsonProperty member, string child, List<string> errors, bool rejectUndescribed)
    {
        if (props is { } described && described.TryGetProperty(member.Name, out var schema))
        {
            Check(schema, member.Value, child, errors, rejectUndescribed);
            return;
        }
        if (additional is { ValueKind: JsonValueKind.Object } extra)
        {
            Check(extra, member.Value, child, errors, rejectUndescribed);
            return;
        }
        if (additional is { ValueKind: JsonValueKind.False })
        {
            errors.Add(child + ": property is not allowed");
            return;
        }
        if (rejectUndescribed && props != null)
            errors.Add(child + ": property is not described by the schema");
    }

    private static void CheckRequired(JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        if (!schema.TryGetProperty("required", out var required))
            return;
        foreach (var name in required.EnumerateArray())
        {
            if (!value.TryGetProperty(name.GetString()!, out _))
                errors.Add($"{path}: required property '{name.GetString()}' is missing");
        }
    }

    // An array: each item against the items schema, with its index in the path.
    private void CheckArray(JsonElement items, JsonElement value, string path, List<string> errors, bool rejectUndescribed)
    {
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            Check(items, item, $"{path}[{index}]", errors, rejectUndescribed);
            index++;
        }
    }
}
