using System.Text.Json;
using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

/// <summary>Keeps review-host/policy/policy.schema.json (editor completion) in step with <see cref="PolicySchema"/>.</summary>
public class PolicySchemaFileTests
{
    private static JsonElement LoadSchema()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "policy", "policy.schema.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    private static string ExpectedType(PolicyKind kind) => kind switch
    {
        PolicyKind.Bool => "boolean",
        PolicyKind.Int => "integer",
        PolicyKind.Number => "number",
        PolicyKind.String => "string",
        PolicyKind.StringList or PolicyKind.ObjectList => "array",
        _ => "object"
    };

    private static void TablePaths(PolicyNode node, string path, Dictionary<string, string> paths)
    {
        if (node.Children == null)
            return;
        var childPrefix = node.Kind switch
        {
            PolicyKind.ObjectList => path + "[]",
            PolicyKind.NamedObjects => path + ".*",
            _ => path
        };
        foreach (var child in node.Children)
        {
            var childPath = Join(childPrefix, child.Name);
            paths[childPath] = ExpectedType(child.Kind);
            TablePaths(child, childPath, paths);
        }
    }

    private static void SchemaPaths(JsonElement schema, string path, Dictionary<string, HashSet<string>> paths, List<string> openObjects)
    {
        if (schema.TryGetProperty("properties", out var props))
        {
            if (!schema.TryGetProperty("additionalProperties", out var extra) || extra.ValueKind != JsonValueKind.False)
                openObjects.Add(path.Length == 0 ? "(root)" : path);
            foreach (var p in props.EnumerateObject())
            {
                var childPath = Join(path, p.Name);
                paths[childPath] = TypesOf(p.Value);
                SchemaPaths(p.Value, childPath, paths, openObjects);
            }
        }
        if (schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object && items.TryGetProperty("properties", out _))
            SchemaPaths(items, path + "[]", paths, openObjects);
        if (schema.TryGetProperty("additionalProperties", out var addl) && addl.ValueKind == JsonValueKind.Object && addl.TryGetProperty("properties", out _))
            SchemaPaths(addl, path + ".*", paths, openObjects);
    }

    private static HashSet<string> TypesOf(JsonElement schema)
    {
        var types = new HashSet<string>();
        if (!schema.TryGetProperty("type", out var type))
            return types;
        if (type.ValueKind == JsonValueKind.String)
            types.Add(type.GetString()!);
        else
            foreach (var t in type.EnumerateArray())
                types.Add(t.GetString()!);
        return types;
    }

    [Fact]
    public void EveryKeyInTheTable_IsInTheSchema_AndTheOtherWayRound()
    {
        var table = new Dictionary<string, string>();
        TablePaths(PolicySchema.Root, "", table);
        var schemaPaths = new Dictionary<string, HashSet<string>>();
        SchemaPaths(LoadSchema(), "", schemaPaths, new List<string>());

        Assert.Empty(table.Keys.Except(schemaPaths.Keys).OrderBy(k => k));
        Assert.Empty(schemaPaths.Keys.Except(table.Keys).OrderBy(k => k));
        Assert.True(table.Count > 60);
    }

    [Fact]
    public void SchemaTypes_MatchTheTable()
    {
        var table = new Dictionary<string, string>();
        TablePaths(PolicySchema.Root, "", table);
        var schemaPaths = new Dictionary<string, HashSet<string>>();
        SchemaPaths(LoadSchema(), "", schemaPaths, new List<string>());

        foreach (var (path, expected) in table)
        {
            Assert.True(schemaPaths.ContainsKey(path), path);
            Assert.Contains(expected, schemaPaths[path]);
        }
    }

    [Fact]
    public void SchemaObjectsAreClosed_SoEditorsFlagUnknownKeys()
    {
        var open = new List<string>();
        SchemaPaths(LoadSchema(), "", new Dictionary<string, HashSet<string>>(), open);
        Assert.Empty(open);
    }

    [Fact]
    public void SchemaDeclaresDraft202012()
    {
        var schema = LoadSchema();
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema.GetProperty("$schema").GetString());
    }

    [Fact]
    public void SectionNames_AreTheTopLevelKeysExceptSchemaVersion()
    {
        Assert.DoesNotContain("schemaVersion", PolicySchema.SectionNames);
        Assert.Equal(26, PolicySchema.SectionNames.Count);
        Assert.Contains("actionPinning", PolicySchema.SectionNames);
        Assert.Contains("changedLineCoverage", PolicySchema.SectionNames);
        Assert.Contains("dependencyReview", PolicySchema.SectionNames);
        Assert.Contains("aiInventory", PolicySchema.SectionNames);
        Assert.Contains("portability", PolicySchema.SectionNames);
        Assert.Contains("paths", PolicySchema.SectionNames);
        Assert.Contains("ingest", PolicySchema.SectionNames);
        Assert.Contains("customRules", PolicySchema.SectionNames);
        Assert.Contains("suppressions", PolicySchema.SectionNames);
        Assert.Contains("incidentFeedback", PolicySchema.SectionNames);
        Assert.Contains("review", PolicySchema.SectionNames);
        Assert.Contains("report", PolicySchema.SectionNames);
        Assert.Contains("prHygiene", PolicySchema.SectionNames);
        Assert.Contains("dashboard", PolicySchema.SectionNames);
    }

    [Fact]
    public void TestExpectationStacks_AcceptANameInAnyCase()
    {
        // The loader reads a stack name case-insensitively, so the schema lists the names as examples and does not restrict the items to lower-case values.
        var items = LoadSchema().GetProperty("properties").GetProperty("testExpectation").GetProperty("properties").GetProperty("stacks").GetProperty("items");
        Assert.Equal("string", items.GetProperty("type").GetString());
        Assert.False(items.TryGetProperty("enum", out _));
        Assert.Equal(TestExpectationStacks.All.Select(stack => stack.Name), items.GetProperty("examples").EnumerateArray().Select(e => e.GetString()));
    }
}
