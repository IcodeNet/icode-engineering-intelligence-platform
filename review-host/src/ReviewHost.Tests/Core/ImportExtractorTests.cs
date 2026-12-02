using ReviewHost.Core;

namespace ReviewHost.Tests.Core;

public class ImportExtractorTests
{
    private static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

    private static string[] Specifiers(ImportLanguage language, string text) =>
        ImportExtractor.Extract(language, text).Select(r => r.Specifier).ToArray();

    [Theory]
    [InlineData("a.cs", ImportLanguage.CSharp)]
    [InlineData("A.CS", ImportLanguage.CSharp)]
    [InlineData("a.ts", ImportLanguage.Script)]
    [InlineData("a.tsx", ImportLanguage.Script)]
    [InlineData("a.mjs", ImportLanguage.Script)]
    [InlineData("a.jsx", ImportLanguage.Script)]
    [InlineData("a.py", ImportLanguage.Python)]
    [InlineData("a.java", ImportLanguage.Java)]
    [InlineData("a.rb", ImportLanguage.None)]
    [InlineData("Makefile", ImportLanguage.None)]
    public void LanguageOf_FollowsTheExtension(string path, ImportLanguage expected) =>
        Assert.Equal(expected, ImportExtractor.LanguageOf(path));

    [Fact]
    public void CSharp_ReadsEveryDirectiveForm()
    {
        var text = Lines(
            "using System;",
            "using Acme.Orders.Data;",
            "global using Acme.Shared;",
            "using static Acme.Util.Helpers;",
            "using Repo = Acme.Orders.Db.OrdersRepository;",
            "using global::Acme.Rooted;");

        var imports = ImportExtractor.Extract(ImportLanguage.CSharp, text);

        Assert.Equal(
            new[] { "System", "Acme.Orders.Data", "Acme.Shared", "Acme.Util.Helpers", "Acme.Orders.Db.OrdersRepository", "Acme.Rooted" },
            imports.Select(r => r.Specifier).ToArray());
        Assert.Equal(
            new[] { ImportForm.Using, ImportForm.Using, ImportForm.Using, ImportForm.UsingStatic, ImportForm.UsingAlias, ImportForm.Using },
            imports.Select(r => r.Form).ToArray());
        Assert.Equal("Repo", imports[4].Alias);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, imports.Select(r => r.Line).ToArray());
    }

    [Fact]
    public void CSharp_AliasTarget_CountsGenericArguments()
    {
        var text = Lines("using Orders = System.Collections.Generic.List<Acme.Db.Order>;");

        var imports = ImportExtractor.Extract(ImportLanguage.CSharp, text);

        Assert.Equal(new[] { "System.Collections.Generic.List", "Acme.Db.Order" }, imports.Select(r => r.Specifier).ToArray());
        Assert.Equal("Orders", imports[0].Alias);
        Assert.Null(imports[1].Alias);
    }

    [Fact]
    public void CSharp_UsingStatementsAndDeclarations_AreNotDirectives()
    {
        var text = Lines(
            "using System.Text;",
            "class C {",
            "  void M() {",
            "    using var stream = Open();",
            "    using (var other = Open()) { }",
            "    await using var last = Open();",
            "  }",
            "}");

        Assert.Equal(new[] { "System.Text" }, Specifiers(ImportLanguage.CSharp, text));
    }

    [Fact]
    public void CSharp_CommentsAndEveryStringKind_AreNotImports()
    {
        var text = Lines(
            "// using Acme.Forbidden.Comment;",
            "/* using Acme.Forbidden.Block;",
            "   using Acme.Forbidden.BlockTwo; */",
            "using Acme.Real;",
            "#region using Acme.Forbidden.Region;",
            "class C {",
            "  string a = \"using Acme.Forbidden.Regular;\";",
            "  string b = @\"",
            "using Acme.Forbidden.Verbatim;",
            "\";",
            "  string c = $\"{\"using Acme.Forbidden.Hole;\"} and {{ using Acme.Forbidden.Braces; }}\";",
            "  string d = \"\"\"",
            "using Acme.Forbidden.Raw;",
            "\"\"\";",
            "  char e = '\"';",
            "}");

        var imports = ImportExtractor.Extract(ImportLanguage.CSharp, text);

        Assert.Equal(new[] { "Acme.Real" }, imports.Select(r => r.Specifier).ToArray());
        Assert.Equal(4, imports[0].Line);
    }

    [Fact]
    public void CSharp_DirectiveSplitOverLines_ReportsTheFirstAndLastLine()
    {
        var text = Lines("using", "  Acme.Orders", "    .Data;");

        var import = Assert.Single(ImportExtractor.Extract(ImportLanguage.CSharp, text));

        Assert.Equal("Acme.Orders.Data", import.Specifier);
        Assert.Equal(1, import.Line);
        Assert.Equal(3, import.EndLine);
    }

    [Fact]
    public void Script_ReadsEveryImportForm()
    {
        var text = Lines(
            "import React from 'react';",
            "import * as db from \"src/server/db\";",
            "import { a,",
            "  b } from '../server/db/orders';",
            "import './side-effect.css';",
            "export * from 'src/server/db/all';",
            "export { x as y } from './local';",
            "const m = require('legacy-lib');",
            "const lazy = await import('./lazy');",
            "import type { T } from \"types-pkg\";");

        var imports = ImportExtractor.Extract(ImportLanguage.Script, text);

        Assert.Equal(
            new[] { "react", "src/server/db", "../server/db/orders", "./side-effect.css", "src/server/db/all", "./local", "legacy-lib", "./lazy", "types-pkg" },
            imports.Select(r => r.Specifier).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 5, 6, 7, 8, 9, 10 }, imports.Select(r => r.Line).ToArray());
        Assert.Equal(4, imports[2].EndLine);
        Assert.Equal("React", imports[0].Alias);
        Assert.Equal("db", imports[1].Alias);
        Assert.Equal(ImportForm.ExportFrom, imports[4].Form);
        Assert.Equal(ImportForm.Require, imports[6].Form);
        Assert.Equal(ImportForm.DynamicImport, imports[7].Form);
    }

    [Fact]
    public void Script_ImportClauseOfFiveThousandNames_IsStillRead()
    {
        var names = string.Join(", ", Enumerable.Range(1, 5000).Select(n => "name" + n));
        var text = Lines("import { " + names + " } from '../server/db';", "export { " + names + " } from '../server/other';");

        Assert.Equal(new[] { "../server/db", "../server/other" }, Specifiers(ImportLanguage.Script, text));
    }

    [Fact]
    public void Script_CommentsStringsAndTemplates_AreNotImports()
    {
        var text = Lines(
            "// import x from 'src/server/db/commented';",
            "/* import y from 'src/server/db/block'; */",
            "const note = \"import z from 'src/server/db/string'\";",
            "const tpl = `import w from 'src/server/db/template ${name}'`;",
            "import real from './real';");

        var imports = ImportExtractor.Extract(ImportLanguage.Script, text);

        var import = Assert.Single(imports);
        Assert.Equal("./real", import.Specifier);
        Assert.Equal(5, import.Line);
    }

    [Fact]
    public void Script_TemplateWithNestedTemplateAndBraces_KeepsTheLineCount()
    {
        var text = Lines(
            "const a = `outer ${ `inner ${ { k: 1 }.k }` } text",
            "more text`;",
            "import real from './real';");

        var import = Assert.Single(ImportExtractor.Extract(ImportLanguage.Script, text));

        Assert.Equal(3, import.Line);
    }

    [Fact]
    public void Script_RegexLiteralWithQuotes_DoesNotHideTheNextImport()
    {
        var text = Lines(
            "const re = /['\"]import x from 'src\\/server\\/db'/;",
            "import ok from './ok';");

        Assert.Equal(new[] { "./ok" }, Specifiers(ImportLanguage.Script, text));
    }

    [Fact]
    public void Script_ComputedAndMemberCalls_AreNotImports()
    {
        var text = Lines(
            "const a = import(name);",
            "const b = require(`./x/${y}`);",
            "const c = obj.require('member');",
            "const d = { import: 1, from: 'value' };",
            "const e = import.meta.url;");

        Assert.Empty(ImportExtractor.Extract(ImportLanguage.Script, text));
    }

    [Fact]
    public void Script_ImportEqualsRequire_AndNamesCalledFrom()
    {
        var text = Lines(
            "import legacy = require('legacy');",
            "import { from } from 'mod';",
            "import from from 'mod2';");

        Assert.Equal(new[] { "legacy", "mod", "mod2" }, Specifiers(ImportLanguage.Script, text));
    }

    [Fact]
    public void Script_StatementWithoutSemicolon_DoesNotRunIntoTheNext()
    {
        var text = Lines(
            "import a from './a'",
            "import b from './b'",
            "export const c = 1",
            "export { d }");

        Assert.Equal(new[] { "./a", "./b" }, Specifiers(ImportLanguage.Script, text));
    }

    [Fact]
    public void Python_ReadsEveryImportForm()
    {
        var text = Lines(
            "import os, sys as system",
            "import acme.server.db.orders as orders",
            "from acme.server.db import connection, pool as p",
            "from . import helpers",
            "from ..db.models import (",
            "    Order,",
            "    Line as L,",
            ")",
            "from acme.server import *",
            "def f():",
            "    from acme.lazy import thing",
            "    raise ValueError from err");

        var imports = ImportExtractor.Extract(ImportLanguage.Python, text);

        Assert.Equal(
            new[]
            {
                "os", "sys", "acme.server.db.orders", "acme.server.db.connection", "acme.server.db.pool",
                ".helpers", "..db.models.Order", "..db.models.Line", "acme.server", "acme.lazy.thing"
            },
            imports.Select(r => r.Specifier).ToArray());
        Assert.Equal("system", imports[1].Alias);
        Assert.Equal("orders", imports[2].Alias);
        Assert.Equal("p", imports[4].Alias);
        Assert.Equal(5, imports[6].Line);
        Assert.Equal(6, imports[6].EndLine);
    }

    [Fact]
    public void Python_CommentsStringsAndContinuations()
    {
        var text = Lines(
            "# import acme.server.db.commented",
            "text = \"import acme.server.db.string\"",
            "doc = '''",
            "import acme.server.db.docstring",
            "'''",
            "from acme.server.db import \\",
            "    connection");

        var import = Assert.Single(ImportExtractor.Extract(ImportLanguage.Python, text));

        Assert.Equal("acme.server.db.connection", import.Specifier);
        Assert.Equal(6, import.Line);
        Assert.Equal(7, import.EndLine);
    }

    [Fact]
    public void Java_ReadsImportsAndStaticImports()
    {
        var text = Lines(
            "package acme;",
            "import java.util.List;",
            "import static acme.server.db.Helper.connect;",
            "import acme.server.db.*;",
            "// import acme.forbidden.Comment;",
            "/* import acme.forbidden.Block; */",
            "class A { String s = \"import acme.forbidden.Str;\"; String t = \"\"\"",
            "import acme.forbidden.Text;",
            "\"\"\"; char c = '\"'; }");

        var imports = ImportExtractor.Extract(ImportLanguage.Java, text);

        Assert.Equal(new[] { "java.util.List", "acme.server.db.Helper.connect", "acme.server.db" }, imports.Select(r => r.Specifier).ToArray());
        Assert.Equal(ImportForm.ImportStatic, imports[1].Form);
    }

    [Fact]
    public void UnterminatedStringsAndEmptyInput_DoNotThrow()
    {
        foreach (var language in new[] { ImportLanguage.CSharp, ImportLanguage.Script, ImportLanguage.Python, ImportLanguage.Java })
        {
            Assert.Empty(ImportExtractor.Extract(language, ""));
            ImportExtractor.Extract(language, "\"unterminated\n'also\n/* open comment");
            ImportExtractor.Extract(language, "$@\"\"\"\"\"\"");
        }
    }

    [Theory]
    [InlineData("const a = `template ${ never closed")]
    [InlineData("const a = `template never closed")]
    public void Script_UnclosedTemplate_ThrowsSoTheCallerCanFallBack(string text) =>
        Assert.Throws<InvalidOperationException>(() => ImportExtractor.Extract(ImportLanguage.Script, text));

    [Fact]
    public void Script_DeepTemplateNesting_ThrowsInsteadOfOverflowingTheStack()
    {
        var text = string.Concat(Enumerable.Repeat("`${", 10000));

        Assert.Throws<InvalidOperationException>(() => ImportExtractor.Extract(ImportLanguage.Script, text));
    }

    [Fact]
    public void Script_ModerateTemplateNesting_IsRead()
    {
        var text = string.Concat(Enumerable.Repeat("`${", 8)) + "1" + string.Concat(Enumerable.Repeat("}`", 8)) + ";\nimport a from './a';\n";

        Assert.Equal(new[] { "./a" }, Specifiers(ImportLanguage.Script, text));
    }

    [Fact]
    public void Script_ManyUnfinishedClauses_AreScannedInLinearTime()
    {
        var text = string.Concat(Enumerable.Repeat("import{", 100000)) + "\nimport a from './a';\n";

        var imports = ImportExtractor.Extract(ImportLanguage.Script, text);

        Assert.Equal(new[] { "./a" }, imports.Select(r => r.Specifier).ToArray());
    }

    [Fact]
    public void Script_CrLfLineContinuationInAString_KeepsTheLineCount()
    {
        var text = "const a = 'one \\\r\ntwo';\r\nimport real from './real';\r\n";

        var import = Assert.Single(ImportExtractor.Extract(ImportLanguage.Script, text));

        Assert.Equal(3, import.Line);
    }

    [Fact]
    public void Python_OneLinersAfterSemicolonAndColon_AreRead()
    {
        var text = Lines(
            "import os; import acme.server.db.orders",
            "if True: import acme.server.db.pool",
            "try: from acme.server import db",
            "except ImportError: pass");

        Assert.Equal(new[] { "os", "acme.server.db.orders", "acme.server.db.pool", "acme.server.db" }, Specifiers(ImportLanguage.Python, text));
    }
}
