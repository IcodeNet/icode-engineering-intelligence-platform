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
    [InlineData("assets/icon.svg", "Documentation")]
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
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData("services/api/.github/workflows/build.yaml", true)]
    [InlineData("azure-pipelines.yml", true)]
    [InlineData("build/azure-pipelines-release.yml", true)]
    [InlineData(".gitlab-ci.yml", true)]
    [InlineData("docker-compose.yml", true)]
    [InlineData("docker-compose.override.yaml", true)]
    [InlineData("deploy/api.yaml", true)]
    [InlineData("k8s/base/deployment.yml", true)]
    [InlineData("charts/acme-orders-web/values.yaml", true)]
    [InlineData("package.json", true)]
    [InlineData("src/Acme.Orders/Acme.Orders.csproj", true)]
    [InlineData("config/app.yaml", false)]
    [InlineData(".github/dependabot.yml", false)]
    [InlineData("tsconfig.json", false)]
    [InlineData("README.md", false)]
    [InlineData("src/orders/checkout.ts", false)]
    public void PipelineAndDependencyFilesAreRecognised(string path, bool expected)
    {
        Assert.Equal(expected, ChangedFileClassifier.IsPipelineOrDependencyFile(path));
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", true, false)]
    [InlineData("package.json", true, false)]
    [InlineData("config/app.yaml", true, true)]
    [InlineData("README.md", true, true)]
    [InlineData("src/orders/checkout.ts", false, false)]
    public void HotspotChurnKeepsPipelineFilesThatBlastRadiusSkips(string path, bool skippedForBlastRadius, bool skippedForChurn)
    {
        Assert.Equal(skippedForBlastRadius, ChangedFileClassifier.IsSkipped(path));
        Assert.Equal(skippedForChurn, ChangedFileClassifier.IsSkippedForChurn(path));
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
