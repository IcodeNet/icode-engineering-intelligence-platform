using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Tests.Skills;

public class ArchitectureBoundarySkillTests : IDisposable
{
    private readonly string _repoRoot;
    private readonly List<string> _tempFiles = new();

    public ArchitectureBoundarySkillTests()
    {
        _repoRoot = Path.Combine(Path.GetTempPath(), $"eip-skill-arch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoRoot);
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles) try { File.Delete(f); } catch { }
        try { Directory.Delete(_repoRoot, true); } catch { }
    }

    private string WriteTempPolicy(string yaml)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eip-skill-policy-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, yaml);
        _tempFiles.Add(path);
        return path;
    }

    private void WriteRepoFile(string relativePath, string content)
    {
        var full = Path.Combine(_repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public void NoPolicyPath_ReturnsEmpty()
    {
        var skill = new ArchitectureBoundarySkill();
        var ctx = new ReviewContext { RepoRoot = _repoRoot, ChangedFiles = new[] { "src/app.ts" } };
        Assert.False(skill.IsApplicable(ctx));
        Assert.Empty(skill.Evaluate(ctx));
    }

    [Fact]
    public void ViolationDetected_ReturnsFindings()
    {
        var policy = WriteTempPolicy("""
            architecture:
              forbiddenDependencies:
                - fromPathPrefix: ui
                  forbiddenTextPattern: backend/internal
            """);
        WriteRepoFile("ui/component.ts", "import { service } from 'backend/internal/api';");

        var skill = new ArchitectureBoundarySkill();
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { "ui/component.ts" },
            PolicyPath = policy
        };
        Assert.True(skill.IsApplicable(ctx));
        var findings = skill.Evaluate(ctx);
        Assert.Single(findings);
        Assert.Equal("ArchitectureBoundary", findings[0].Rule);
        Assert.Equal(Severity.Major, findings[0].Severity);
    }

    [Theory]
    [InlineData("packages/web/src", "packages/web/src/a.ts", true)]
    [InlineData("packages/web/src", "packages/web/src/nested/a.ts", true)]
    [InlineData("packages/web/src", "packages/web/src", true)]
    [InlineData("packages/web/src", "packages/web/src-legacy/a.ts", false)]
    [InlineData("packages/web/src", "packages/web/srcs", false)]
    [InlineData("packages/web/src/", "packages/web/src/a.ts", true)]
    [InlineData("packages/web/src/", "packages/web/src-legacy/a.ts", false)]
    [InlineData("packages\\web\\src", "packages/web/src/a.ts", true)]
    [InlineData("packages\\web\\src\\", "packages/web/src-legacy/a.ts", false)]
    [InlineData("Packages/Web/SRC", "packages/web/src/a.ts", true)]
    [InlineData("packages/web/src", "PACKAGES/WEB/SRC-legacy/a.ts", false)]
    public void FromPrefix_MatchesOnWholePathSegments(string fromPrefix, string changedFile, bool expectFinding)
    {
        var policy = WriteTempPolicy($$"""
            architecture:
              forbiddenDependencies:
                - fromPrefix: '{{fromPrefix}}'
                  toPrefix: forbidden-module
            """);
        var repoFile = changedFile.Replace('\\', '/');
        WriteRepoFile(repoFile, "import x from 'forbidden-module';");

        var skill = new ArchitectureBoundarySkill();
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = new[] { changedFile },
            PolicyPath = policy
        };

        var findings = skill.Evaluate(ctx);
        Assert.Equal(expectFinding ? 1 : 0, findings.Count);
    }

    private static string Policy(string from, string to, string mode = "imports") =>
        $"architecture:\n  matchMode: {mode}\n  forbiddenDependencies:\n    - fromPrefix: {from}\n      toPrefix: {to}\n";

    private static string Diff(params string[] lines) => string.Join("\n", lines) + "\n";

    private IReadOnlyList<Finding> Run(string policy, string? diff, params string[] changedFiles)
    {
        var ctx = new ReviewContext
        {
            RepoRoot = _repoRoot,
            ChangedFiles = changedFiles,
            PolicyPath = WriteTempPolicy(policy),
            UnifiedDiff = diff
        };
        return new ArchitectureBoundarySkill().Evaluate(ctx);
    }

    [Fact]
    public void SubstringMode_IsTheDefault_AndFlagsACommentMention()
    {
        WriteRepoFile("src/ui/a.ts", "// do not import src/server/db here\nimport { x } from './x';\n");

        var findings = Run("architecture:\n  forbiddenDependencies:\n    - fromPrefix: src/ui\n      toPrefix: src/server/db\n", null, "src/ui/a.ts");

        var finding = Assert.Single(findings);
        Assert.Null(finding.Line);
    }

    [Fact]
    public void Imports_CommentAndStringMentions_AreClean()
    {
        WriteRepoFile("src/ui/a.ts", "// do not import src/server/db here\n/* src/server/db */\nconst note = 'src/server/db/orders';\nconst t = `src/server/db`;\nimport { x } from './x';\n");

        Assert.Empty(Run(Policy("src/ui", "src/server/db"), null, "src/ui/a.ts"));
    }

    [Fact]
    public void Imports_FindingCarriesTheLineAndTheResolvedImport()
    {
        WriteRepoFile("src/ui/a.ts", "import a from 'a';\nimport { f } from 'src/server/db/orders';\n");

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), null, "src/ui/a.ts"));

        Assert.Equal("ArchitectureBoundary-src/ui-src/server/db", finding.Id);
        Assert.Equal(2, finding.Line);
        Assert.Equal(Severity.Major, finding.Severity);
        Assert.Contains("'src/server/db/orders'", finding.Message);
    }

    [Fact]
    public void Imports_RelativeImport_IsResolvedBeforeMatching()
    {
        WriteRepoFile("src/ui/orders/View.ts", "import a from '../../server/db/orders';\n");
        WriteRepoFile("src/ui/orders/Other.ts", "import a from '../server/db/orders';\n");

        var findings = Run(Policy("src/ui", "src/server/db"), null, "src/ui/orders/View.ts", "src/ui/orders/Other.ts");

        var finding = Assert.Single(findings);
        Assert.Equal("src/ui/orders/View.ts", finding.File);
        Assert.Contains("written as '../../server/db/orders'", finding.Message);
    }

    [Fact]
    public void Imports_CSharpAliasDirective_IsCaught()
    {
        WriteRepoFile("src/ui/View.cs", "using System;\nusing Repo = Acme.Server.Db.OrdersRepository;\n// using Acme.Server.Db;\n");

        var finding = Assert.Single(Run(Policy("src/ui", "Acme.Server.Db"), null, "src/ui/View.cs"));

        Assert.Equal(2, finding.Line);
        Assert.Contains("alias 'Repo'", finding.Message);
    }

    [Fact]
    public void Imports_TsConfigPathAlias_IsCaught()
    {
        WriteRepoFile("tsconfig.json", "{ \"compilerOptions\": { \"baseUrl\": \".\", \"paths\": { \"@db/*\": [\"src/server/db/*\"] } } }");
        WriteRepoFile("src/ui/a.ts", "import { f } from '@db/orders';\n");
        WriteRepoFile("src/ui/b.ts", "import { f } from '@other/orders';\n");

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), null, "src/ui/a.ts", "src/ui/b.ts"));

        Assert.Equal("src/ui/a.ts", finding.File);
        Assert.Contains("written as '@db/orders'", finding.Message);
    }

    [Fact]
    public void Imports_OnlyAddedLinesAreChecked()
    {
        WriteRepoFile("src/ui/a.ts", "import { f } from 'src/server/db/orders';\nimport { g } from './g';\n");
        var diff = Diff(
            "diff --git a/src/ui/a.ts b/src/ui/a.ts",
            "--- a/src/ui/a.ts",
            "+++ b/src/ui/a.ts",
            "@@ -1,1 +1,2 @@",
            " import { f } from 'src/server/db/orders';",
            "+import { g } from './g';");

        Assert.Empty(Run(Policy("src/ui", "src/server/db"), diff, "src/ui/a.ts"));
    }

    [Fact]
    public void Imports_AddedImport_IsReportedAtItsLine()
    {
        WriteRepoFile("src/ui/a.ts", "const a = 1;\nimport { f } from 'src/server/db/orders';\n");
        var diff = Diff(
            "diff --git a/src/ui/a.ts b/src/ui/a.ts",
            "--- a/src/ui/a.ts",
            "+++ b/src/ui/a.ts",
            "@@ -1,1 +1,2 @@",
            " const a = 1;",
            "+import { f } from 'src/server/db/orders';");

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), diff, "src/ui/a.ts"));

        Assert.Equal(2, finding.Line);
    }

    [Fact]
    public void Imports_MultiLineImport_IsReportedAtItsFirstAddedLine()
    {
        WriteRepoFile("src/ui/a.ts", "import {\n  a,\n} from 'src/server/db/orders';\n");
        var diff = Diff(
            "diff --git a/src/ui/a.ts b/src/ui/a.ts",
            "--- a/src/ui/a.ts",
            "+++ b/src/ui/a.ts",
            "@@ -1,2 +1,3 @@",
            " import {",
            "   a,",
            "+} from 'src/server/db/orders';");

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), diff, "src/ui/a.ts"));

        Assert.Equal(3, finding.Line);
    }

    [Fact]
    public void Imports_UnsupportedLanguage_FallsBackToSubstring()
    {
        WriteRepoFile("src/ui/view.rb", "# uses src/server/db/orders\n");

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), null, "src/ui/view.rb"));

        Assert.Null(finding.Line);
        Assert.Contains("must not reference", finding.Message);
    }

    [Fact]
    public void UnknownMatchMode_IsReported_AndSubstringIsUsed()
    {
        WriteRepoFile("src/ui/a.ts", "// src/server/db\n");

        var findings = Run(Policy("src/ui", "src/server/db", "strict"), null, "src/ui/a.ts");

        Assert.Contains(findings, f => f.Rule == GateLogic.ConfigurationRule && f.Message.Contains("architecture.matchMode"));
        Assert.Contains(findings, f => f.Rule == "ArchitectureBoundary");
    }

    [Fact]
    public void Imports_CrLfFileAndDiff_ReportTheTrueLine()
    {
        WriteRepoFile("src/ui/a.ts", "import a from './a';\r\nimport { f } from 'src/server/db/orders';\r\n");
        var diff = string.Join("\r\n", new[]
        {
            "diff --git a/src/ui/a.ts b/src/ui/a.ts",
            "--- a/src/ui/a.ts",
            "+++ b/src/ui/a.ts",
            "@@ -1,1 +1,2 @@",
            " import a from './a';",
            "+import { f } from 'src/server/db/orders';"
        }) + "\r\n";

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), diff, "src/ui/a.ts"));

        Assert.Equal(2, finding.Line);
    }

    [Fact]
    public void Imports_ScriptTheLexerCannotFollow_FallsBackToSubstring()
    {
        WriteRepoFile("src/ui/a.ts", string.Concat(Enumerable.Repeat("`${", 10000)) + "\n// src/server/db\n");

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), null, "src/ui/a.ts"));

        Assert.Null(finding.Line);
        Assert.Contains("must not reference", finding.Message);
    }

    [SymlinkFact]
    public void Imports_TsConfigThatIsASymlink_IsNotRead_AndTheParentTsConfigApplies()
    {
        WriteRepoFile("tsconfig.json", "{ \"compilerOptions\": { \"baseUrl\": \".\", \"paths\": { \"@db/*\": [\"src/server/db/*\"] } } }");
        WriteRepoFile("config/other-tsconfig.json", "{ \"compilerOptions\": { \"baseUrl\": \".\", \"paths\": { \"@db/*\": [\"src/elsewhere/*\"] } } }");
        WriteRepoFile("src/ui/a.ts", "import { f } from '@db/orders';\n");
        File.CreateSymbolicLink(Path.Combine(_repoRoot, "src", "ui", "tsconfig.json"), Path.Combine(_repoRoot, "config", "other-tsconfig.json"));

        var finding = Assert.Single(Run(Policy("src/ui", "src/server/db"), null, "src/ui/a.ts"));

        Assert.Contains("written as '@db/orders'", finding.Message);
    }

    [Fact]
    public void Imports_MalformedTsConfig_OnlyTurnsAliasResolutionOff()
    {
        WriteRepoFile("tsconfig.json", "{ \"compilerOptions\": { \"baseUrl\": \"\\ud800\", \"paths\": { \"@db/*\": [\"src/server/db/*\"] } } }");
        WriteRepoFile("src/ui/a.ts", "import { f } from 'src/server/db/orders';\nimport { g } from '@db/orders';\n");

        var findings = Run(Policy("src/ui", "src/server/db"), null, "src/ui/a.ts");

        Assert.Contains(findings, f => f.Line == 1);
    }
}
