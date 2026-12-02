using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Tests.Skills;

public class ChangedFileClassifierTests
{
    [Theory]
    [InlineData("README.md", "Documentation")]
    [InlineData("readme.MD", "Documentation")]
    [InlineData("CHANGELOG.md", "Documentation")]
    [InlineData("LICENSE", "Documentation")]
    [InlineData("NOTICE", "Documentation")]
    [InlineData("notes/todo.txt", "Documentation")]
    [InlineData("guide/index.rst", "Documentation")]
    [InlineData("docs/architecture/overview.png", "Documentation")]
    [InlineData("packages/web/docs/setup.html", "Documentation")]
    [InlineData("docs\\guide.md", "Documentation")]
    [InlineData("src/logo.png", "Binary")]
    [InlineData("assets/Photo.JPG", "Binary")]
    [InlineData("assets/icon.svg", "Binary")]
    [InlineData("fonts/body.woff2", "Binary")]
    [InlineData("release/acme-orders-web.zip", "Binary")]
    [InlineData("lib/Acme.Orders.dll", "Binary")]
    [InlineData("package.json", "Config")]
    [InlineData("src/tsconfig.json", "Config")]
    [InlineData(".github/workflows/ci.yml", "Config")]
    [InlineData("config/app.yaml", "Config")]
    [InlineData("pyproject.toml", "Config")]
    [InlineData("settings.ini", "Config")]
    [InlineData("yarn.lock", "Config")]
    [InlineData("Cargo.lock", "Config")]
    [InlineData("go.sum", "Config")]
    [InlineData(".editorconfig", "Config")]
    [InlineData("src/orders/checkout.ts", "Source")]
    [InlineData("src/Orders/Checkout.cs", "Source")]
    [InlineData("app/main.py", "Source")]
    [InlineData("src/main/java/com/acme/Orders.java", "Source")]
    [InlineData("src/readme.cs", "Source")]
    [InlineData("src/docsify/runner.ts", "Source")]
    [InlineData("Makefile", "Source")]
    [InlineData("scripts/build.sh", "Source")]
    [InlineData("src/orders/index.ts", "Source")]
    public void ClassifiesByPathOnly(string path, string expected)
    {
        Assert.Equal(expected, ChangedFileClassifier.Classify(path).ToString());
    }

    [Theory]
    [InlineData("README.md", true)]
    [InlineData("package.json", true)]
    [InlineData("logo.png", true)]
    [InlineData("src/orders/checkout.ts", false)]
    [InlineData("scripts/build.sh", false)]
    public void OnlySourceFilesAreNotSkipped(string path, bool skipped)
    {
        Assert.Equal(skipped, ChangedFileClassifier.IsSkipped(path));
    }
}
