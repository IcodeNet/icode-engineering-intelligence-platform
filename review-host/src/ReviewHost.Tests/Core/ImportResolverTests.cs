using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class ImportResolverTests
{
    private static ImportReference Ref(string specifier) => new(specifier, null, ImportForm.Import, 1, 1);

    [Fact]
    public void ScriptRelative_ResolvesAgainstTheImportingFile()
    {
        var names = ImportResolver.Candidates(ImportLanguage.Script, Ref("../../server/db/orders"), "src/ui/orders/Summary.ts", null);

        Assert.Equal(new[] { "src/server/db/orders" }, names);
        Assert.NotNull(ImportResolver.FindMatch(names, "src/server/db"));
    }

    [Fact]
    public void ScriptRelative_NearbyFolderWithTheSameTailIsNotTheTarget()
    {
        var names = ImportResolver.Candidates(ImportLanguage.Script, Ref("../server/db/orders"), "src/ui/orders/Summary.ts", null);

        Assert.Equal(new[] { "src/ui/server/db/orders" }, names);
        Assert.Null(ImportResolver.FindMatch(names, "src/server/db"));
    }

    [Fact]
    public void ScriptRelative_LeavingTheRepository_HasNoCandidates()
    {
        Assert.Empty(ImportResolver.Candidates(ImportLanguage.Script, Ref("../../../x"), "src/a.ts", null));
    }

    [Fact]
    public void PythonRelative_ResolvesByDotCount()
    {
        Assert.Equal(
            new[] { "acme/server/db/models/Order" },
            ImportResolver.Candidates(ImportLanguage.Python, Ref("..db.models.Order"), "acme/server/api/routes.py", null));
        Assert.Equal(
            new[] { "acme/server/api/helpers" },
            ImportResolver.Candidates(ImportLanguage.Python, Ref(".helpers"), "acme/server/api/routes.py", null));
        Assert.Empty(ImportResolver.Candidates(ImportLanguage.Python, Ref("...x"), "a/b.py", null));
    }

    [Theory]
    [InlineData("Acme.Server.Db.Orders", "Acme.Server.Db", true)]
    [InlineData("Acme.Server.Dbx", "Acme.Server.Db", false)]
    [InlineData("Acme.Server.Db", "Server.Db", true)]
    [InlineData("acme.server.db", "Acme.Server.Db", false)]
    [InlineData("src/server/db/orders", "src/server/db", true)]
    [InlineData("src/server/db/orders", "src\\server\\db", true)]
    [InlineData("src/server/db/orders", "src.server.db", true)]
    [InlineData("src/server/dbx/orders", "src/server/db", false)]
    [InlineData("forbidden-module", "forbidden-module", true)]
    [InlineData("react", "act", false)]
    [InlineData("a/b", "...", false)]
    public void FindMatch_ComparesWholeSegments(string name, string target, bool expected) =>
        Assert.Equal(expected, ImportResolver.FindMatch(new[] { name }, target) != null);

    [Fact]
    public void TsConfig_PathsAndBaseUrl_ResolveAliases()
    {
        var json = """
            {
              // comments and trailing commas are accepted
              "compilerOptions": {
                "baseUrl": ".",
                "paths": {
                  "@db/*": ["src/server/db/*"],
                  "@shared": ["src/shared/index.ts"],
                },
              },
            }
            """;

        var config = TsConfigPaths.Parse(json, "");

        Assert.NotNull(config);
        Assert.Contains("src/server/db/orders", config.Resolve("@db/orders"));
        Assert.Contains("src/shared/index.ts", config.Resolve("@shared"));
        Assert.Equal(new[] { "react" }, config.Resolve("react"));
        var names = ImportResolver.Candidates(ImportLanguage.Script, Ref("@db/orders"), "src/ui/a.ts", config);
        Assert.NotNull(ImportResolver.FindMatch(names, "src/server/db"));
    }

    [Fact]
    public void TsConfig_PathsWithoutBaseUrl_ResolveFromTheTsConfigDirectory()
    {
        var json = "{ \"compilerOptions\": { \"paths\": { \"@db/*\": [\"../api/db/*\"] } } }";

        var config = TsConfigPaths.Parse(json, "packages/web");

        Assert.NotNull(config);
        Assert.Equal(new[] { "packages/api/db/orders" }, config.Resolve("@db/orders"));
        Assert.Empty(config.Resolve("react"));
    }

    [Theory]
    [InlineData("{ \"compilerOptions\": { \"baseUrl\": \"\\ud800\" } }")]
    [InlineData("{ \"compilerOptions\": { \"paths\": { \"\\ud800\": [\"x\"], \"@a\": [\"\\ud800\"] } } }")]
    public void TsConfig_LoneSurrogate_NeverThrows(string json)
    {
        var error = Record.Exception(() => TsConfigPaths.Parse(json, "")?.Resolve("@a"));

        Assert.Null(error);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{ \"compilerOptions\": { \"strict\": true } }")]
    [InlineData("{ \"compilerOptions\": { \"paths\": { \"@x\": \"not-a-list\" } } }")]
    public void TsConfig_WithoutUsableOptions_IsNull(string json) =>
        Assert.Null(TsConfigPaths.Parse(json, ""));
}
