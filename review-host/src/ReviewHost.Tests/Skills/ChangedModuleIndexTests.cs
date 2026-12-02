using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class ChangedModuleIndexTests
{
    private static string Resolve(string importerPath, string text, params string[] changed)
    {
        var index = new ChangedModuleIndex();
        foreach (var file in changed)
            index.Add(file);
        return index.Resolve(importerPath, text).ToString();
    }

    // ---- TypeScript and JavaScript ----

    [Theory]
    [InlineData("src/checkout.ts", "import { a } from './lib/utils';", "High")]
    [InlineData("src/checkout.ts", "import { a } from './lib/utils.js';", "High")]
    [InlineData("src/checkout.ts", "import { a } from './lib/utils.ts';", "High")]
    [InlineData("src/lib/consumer.ts", "import { a } from './utils';", "High")]
    [InlineData("src/lib/consumer.ts", "import { a } from '../lib/utils';", "High")]
    [InlineData("src/deep/er/consumer.ts", "const a = require('../../lib/utils');", "High")]
    [InlineData("app/consumer.ts", "import { a } from '../src/lib/utils';", "High")]
    [InlineData("src/checkout.ts", "import './lib/utils';", "High")]
    [InlineData("src/checkout.ts", "const a = await import('./lib/utils');", "High")]
    [InlineData("src/checkout.ts", "export * from './lib/utils';", "High")]
    [InlineData("web/page.tsx", "import { a } from 'src/lib/utils';", "High")]
    [InlineData("web/page.tsx", "import { a } from 'lib/utils';", "Medium")]
    [InlineData("web/page.tsx", "import { a } from '@/lib/utils';", "Medium")]
    [InlineData("src/other/consumer.ts", "import { a } from './utils';", "None")]
    [InlineData("src/other/consumer.ts", "import { a } from '../utils';", "None")]
    [InlineData("src/other/consumer.ts", "import { a } from 'utils';", "None")]
    [InlineData("src/other/consumer.ts", "import { a } from 'other/utils';", "None")]
    [InlineData("src/other/consumer.ts", "// utils is imported elsewhere", "None")]
    [InlineData("src/other/consumer.ts", "const utils = 'src/lib/utils';", "None")]
    public void ATypeScriptSpecifierMatchesTheModulePathItResolvesTo(string importer, string text, string expected)
    {
        Assert.Equal(expected, Resolve(importer, text, "src/lib/utils.ts"));
    }

    [Theory]
    [InlineData("src/checkout.ts", "import { a } from './lib';", "High")]
    [InlineData("src/checkout.ts", "import { a } from './lib/index';", "High")]
    [InlineData("src/checkout.ts", "import { a } from './lib/index.js';", "High")]
    [InlineData("src/deep/consumer.ts", "import { a } from '../lib';", "High")]
    [InlineData("src/other/consumer.ts", "import { a } from '../other/index';", "None")]
    [InlineData("src/other/consumer.ts", "import { a } from './index';", "None")]
    [InlineData("src/other/consumer.ts", "import { a } from 'index';", "None")]
    [InlineData("src/other/consumer.ts", "import { a } from '../billing';", "None")]
    public void AnIndexFileIsTheModuleOfItsDirectory(string importer, string text, string expected)
    {
        Assert.Equal(expected, Resolve(importer, text, "src/lib/index.ts"));
    }

    [Fact]
    public void ABaseNameThatIsNotCommonMatchesAtLowConfidenceOnly()
    {
        Assert.Equal("Low", Resolve("src/x.ts", "import a from 'acme-orders-web';", "src/acme-orders-web.ts"));
        Assert.Equal("None", Resolve("src/x.ts", "import a from './acme-orders';", "src/acme-orders-web.ts"));
        Assert.Equal("High", Resolve("src/x.ts", "import a from './acme-orders-web';", "src/acme-orders-web.ts"));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("utils")]
    [InlineData("util")]
    [InlineData("types")]
    [InlineData("helpers")]
    [InlineData("helper")]
    [InlineData("common")]
    [InlineData("constants")]
    public void ACommonBaseNameNeverMatchesOnTheBaseNameAlone(string name)
    {
        var changed = $"src/lib/{name}.ts";

        Assert.Equal("None", Resolve("src/other/a.ts", $"import a from '{name}';", changed));
        Assert.Equal("None", Resolve("src/other/a.ts", $"import a from './{name}';", changed));
        Assert.Equal("High", Resolve("src/lib/a.ts", $"import a from './{name}';", changed));
    }

    [Fact]
    public void ASpecifierThatClimbsAboveTheRepositoryRootMatchesNothing()
    {
        Assert.Equal("None", Resolve("a.ts", "import x from '../../lib/utils';", "lib/utils.ts"));
    }

    [Fact]
    public void ARelativeSpecifierWithADifferentExtensionIsNotTheChangedFile()
    {
        Assert.Equal("None", Resolve("src/a.ts", "import x from './lib/utils.json';", "src/lib/utils.ts"));
    }

    // ---- Python ----

    [Theory]
    [InlineData("app/main.py", "import src.pkg.orders", "High")]
    [InlineData("app/main.py", "import src.pkg.orders as o", "High")]
    [InlineData("app/main.py", "import os, src.pkg.orders", "High")]
    [InlineData("app/main.py", "from src.pkg.orders import place", "High")]
    [InlineData("app/main.py", "from src.pkg import orders", "High")]
    [InlineData("app/main.py", "from src.pkg import (\n    orders,\n)", "High")]
    [InlineData("app/main.py", "from pkg.orders import place", "Medium")]
    [InlineData("app/main.py", "from pkg import orders", "Medium")]
    [InlineData("app/main.py", "import pkg.orders", "Medium")]
    [InlineData("src/pkg/service.py", "from .orders import place", "High")]
    [InlineData("src/pkg/service.py", "from . import orders", "High")]
    [InlineData("src/pkg/sub/service.py", "from ..orders import place", "High")]
    [InlineData("src/pkg/sub/service.py", "from .. import orders", "High")]
    [InlineData("src/other/service.py", "from .orders import place", "None")]
    [InlineData("src/other/service.py", "from ..other import orders", "None")]
    [InlineData("app/main.py", "from other.orders import place", "None")]
    [InlineData("app/main.py", "import orders_report", "None")]
    [InlineData("app/main.py", "# from src.pkg.orders import place", "None")]
    public void APythonImportMatchesTheDottedModulePathItResolvesTo(string importer, string text, string expected)
    {
        Assert.Equal(expected, Resolve(importer, text, "src/pkg/orders.py"));
    }

    [Fact]
    public void APackageInitFileIsTheModuleOfItsPackage()
    {
        Assert.Equal("High", Resolve("app/main.py", "import src.pkg", "src/pkg/__init__.py"));
        Assert.Equal("Medium", Resolve("app/main.py", "from acme.pkg import thing", "src/acme/pkg/__init__.py"));
        Assert.Equal("None", Resolve("app/main.py", "from __init__ import thing", "src/pkg/__init__.py"));
        Assert.Equal("None", Resolve("app/main.py", "import other", "src/pkg/__init__.py"));
    }

    [Theory]
    [InlineData("import types")]
    [InlineData("from types import SimpleNamespace")]
    [InlineData("import utils")]
    [InlineData("from utils import helper")]
    public void ACommonPythonModuleNameDoesNotMatchOnTheBaseName(string text)
    {
        Assert.Equal("None", Resolve("app/main.py", text, "src/pkg/types.py", "src/pkg/utils.py"));
    }

    [Fact]
    public void ACommonPythonModuleMatchesByItsQualifiedName()
    {
        Assert.Equal("Medium", Resolve("app/main.py", "from pkg.types import Money", "src/pkg/types.py"));
        Assert.Equal("High", Resolve("app/main.py", "from src.pkg.types import Money", "src/pkg/types.py"));
    }

    [Fact]
    public void APythonBaseNameThatIsNotCommonMatchesAtLowConfidenceOnly()
    {
        Assert.Equal("Low", Resolve("app/main.py", "import acme_orders", "src/acme_orders.py"));
    }

    // ---- Java ----

    [Theory]
    [InlineData("import com.acme.Orders;", "Medium")]
    [InlineData("import static com.acme.Orders.place;", "Medium")]
    [InlineData("import src.main.java.com.acme.Orders;", "High")]
    [InlineData("import com.other.Orders;", "None")]
    [InlineData("import java.util.List;", "None")]
    [InlineData("// import com.acme.Orders;", "None")]
    public void AJavaImportMatchesTheQualifiedClassName(string text, string expected)
    {
        Assert.Equal(expected, Resolve("src/main/java/com/acme/Checkout.java", text, "src/main/java/com/acme/Orders.java"));
    }

    // ---- C# ----

    private static string ResolveCSharp(string text, string? declaredNamespace, string changed = "src/Acme/Orders/Checkout.cs")
    {
        var index = new ChangedModuleIndex();
        index.Add(changed, declaredNamespace);
        return index.Resolve("src/Web/Page.cs", text).ToString();
    }

    [Theory]
    [InlineData("using static Acme.Orders.Checkout;", "High")]
    [InlineData("using Shipping = Acme.Orders.Checkout;", "High")]
    [InlineData("global using Acme.Orders.Checkout;", "High")]
    [InlineData("using Acme.Orders;", "None")]
    [InlineData("using Acme.Billing.Checkout;", "Low")]
    [InlineData("using Shop.Orders.Checkout;", "Low")]
    [InlineData("using Checkout;", "Low")]
    [InlineData("var page = new Checkout();", "None")]
    [InlineData("// using Acme.Orders.Checkout;", "None")]
    public void ACSharpUsingMatchesTheDeclaredNamespaceAndTypeName(string text, string expected)
    {
        Assert.Equal(expected, ResolveCSharp(text, "Acme.Orders"));
    }

    [Theory]
    [InlineData("using Acme.Orders.Checkout;", "Medium")]
    [InlineData("using Shop.Orders.Checkout;", "Medium")]
    [InlineData("using Acme.Billing.Checkout;", "Low")]
    public void ACSharpFileWithoutADeclaredNamespaceMatchesByItsDirectoryQualifiedName(string text, string expected)
    {
        Assert.Equal(expected, ResolveCSharp(text, null));
    }

    [Theory]
    [InlineData("using Acme.Orders.Utils;", "High")]
    [InlineData("using Other.Utils;", "None")]
    [InlineData("using Utils;", "None")]
    public void ACommonCSharpTypeNameNeverMatchesOnTheBaseName(string text, string expected)
    {
        Assert.Equal(expected, ResolveCSharp(text, "Acme.Orders", "src/Acme/Orders/Utils.cs"));
    }

    [Theory]
    [InlineData("namespace Acme.Orders;\n\npublic class Checkout { }\n", "Acme.Orders")]
    [InlineData("// header\nnamespace Acme.Orders\n{\n}\n", "Acme.Orders")]
    [InlineData("public class Checkout { }\n", null)]
    public void TheDeclaredNamespaceIsReadFromTheFile(string content, string? expected)
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-ns-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        try
        {
            File.WriteAllText(Path.Combine(root, "src", "Checkout.cs"), content);

            Assert.Equal(expected, ChangedModuleIndex.ReadDeclaredNamespace(root, "src/Checkout.cs"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AMissingFileHasNoDeclaredNamespace()
    {
        Assert.Null(ChangedModuleIndex.ReadDeclaredNamespace(Path.GetTempPath(), $"eip-missing-{Guid.NewGuid():N}.cs"));
    }

    // ---- Languages do not mix ----

    [Fact]
    public void AFileOfAnotherLanguageIsNotAnImporter()
    {
        Assert.Equal("None", Resolve("src/Page.cs", "import a from './lib/utils';", "src/lib/utils.ts"));
        Assert.Equal("None", Resolve("src/page.ts", "from lib.utils import a", "src/lib/utils.py"));
    }

    [Fact]
    public void AnIndexOfNoChangedFilesFindsNothing()
    {
        var index = new ChangedModuleIndex();

        Assert.Equal(0, index.Count);
        Assert.Equal("None", index.Resolve("src/a.ts", "import a from './b';").ToString());
    }
}
