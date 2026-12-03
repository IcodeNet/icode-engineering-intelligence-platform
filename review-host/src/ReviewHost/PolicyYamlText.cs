using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ReviewHost.Core;

namespace ReviewHost;

/// <summary>Writes a policy map as YAML for display, with a comment after each value that names the layer that set it. Scalars go through <see cref="PolicySecretMasker"/>.</summary>
public static class PolicyYamlText
{
    private static readonly Regex Plain = new(@"^[A-Za-z0-9_][A-Za-z0-9_.\-/]*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// The YAML of <paramref name="effective"/>. A value that sits at a key of the schema is followed by <c># base</c>, <c># org</c> or <c># repo</c> (with <c>(locked)</c> when the organisation policy
    /// locks it); the items of a list of maps carry no comment of their own, because the list key does.
    /// </summary>
    public static string Render(Dictionary<string, object> effective, PolicyLayers layers)
    {
        var sb = new StringBuilder();
        WriteMap(sb, effective, new List<string>(), 0, layers);
        return sb.ToString();
    }

    private static void WriteMap(StringBuilder sb, Dictionary<string, object> map, List<string> path, int indent, PolicyLayers? layers)
    {
        var pad = new string(' ', indent);
        foreach (var entry in map)
        {
            path.Add(entry.Key);
            var name = Scalar("", entry.Key);
            switch (entry.Value)
            {
                case Dictionary<string, object> child when child.Count > 0:
                    sb.Append(pad).Append(name).Append(":\n");
                    WriteMap(sb, child, path, indent + 2, layers);
                    break;
                case Dictionary<string, object>:
                    sb.Append(pad).Append(name).Append(": {}").Append(Annotation(path, layers)).Append('\n');
                    break;
                case List<object> list when list.Count > 0:
                    sb.Append(pad).Append(name).Append(':').Append(Annotation(path, layers)).Append('\n');
                    WriteList(sb, list, entry.Key, indent + 2);
                    break;
                case List<object>:
                    sb.Append(pad).Append(name).Append(": []").Append(Annotation(path, layers)).Append('\n');
                    break;
                default:
                    sb.Append(pad).Append(name).Append(": ").Append(Scalar(entry.Key, Text(entry.Value))).Append(Annotation(path, layers)).Append('\n');
                    break;
            }
            path.RemoveAt(path.Count - 1);
        }
    }

    private static void WriteList(StringBuilder sb, List<object> list, string keyName, int indent)
    {
        var pad = new string(' ', indent);
        foreach (var item in list)
        {
            switch (item)
            {
                case Dictionary<string, object> map when map.Count > 0:
                    var inner = new StringBuilder();
                    WriteMap(inner, map, new List<string>(), indent + 2, null);
                    sb.Append(pad).Append("- ").Append(inner.ToString(indent + 2, inner.Length - (indent + 2)));
                    break;
                case Dictionary<string, object>:
                    sb.Append(pad).Append("- {}\n");
                    break;
                case List<object>:
                    sb.Append(pad).Append("- [...]\n");
                    break;
                default:
                    sb.Append(pad).Append("- ").Append(Scalar(keyName, Text(item))).Append('\n');
                    break;
            }
        }
    }

    private static string Annotation(List<string> path, PolicyLayers? layers)
    {
        if (layers == null)
            return "";
        var layer = PolicyOrigins.Of(path, layers, out var locked);
        return $"  # {layer}{(locked ? " (locked)" : "")}";
    }

    private static string Text(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    /// <summary>A scalar as YAML: plain when that reads back as the same text, double-quoted otherwise. The value is passed through <see cref="PolicySecretMasker.Clean"/> first.</summary>
    private static string Scalar(string keyName, string value)
    {
        var text = PolicySecretMasker.Clean(keyName, value);
        if (text.Length > 0 && Plain.IsMatch(text) && !text.Equals("null", StringComparison.OrdinalIgnoreCase))
            return text;
        return "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
