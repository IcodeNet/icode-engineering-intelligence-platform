using ReviewHost.Contracts;
using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

public class AstMetricsServiceTests : IDisposable
{
    private readonly AstMetricsService _service = new();

    public void Dispose() => _service.Dispose();

    [Fact]
    public void AFileOverTheCharacterLimit_IsNotParsed_AndIsRecordedAsASkippedFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eip-ast-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        try
        {
            File.WriteAllText(Path.Combine(root, "src", "Big.cs"), new string('/', AstMetricsService.MaxFileCharacters + 1));
            var limits = new AnalysisLimits();

            var results = _service.AnalyzeChangedFunctions(root, new[] { "src/Big.cs" }, null, null, limits);

            Assert.Empty(results);
            var limit = Assert.Single(limits.Snapshot());
            Assert.Equal("PrRisk.AstMetrics", limit.Area);
            Assert.Equal("skip", limit.Kind);
            Assert.Equal(1, limit.Count);
            Assert.Contains("500000 characters", limit.Detail);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ParseCSharp_FindsFunctionsAndComputesComplexity()
    {
        var code = """
            public class Foo {
                public int Bar(int x) {
                    if (x > 0) {
                        if (x > 10) {
                            return x * 2;
                        }
                        return x;
                    }
                    return -1;
                }
            }
            """;

        var results = _service.ParseFile("src/Foo.cs", code, "c_sharp");

        Assert.Single(results);
        var bar = results[0];
        Assert.Equal("src/Foo.cs", bar.File);
        Assert.Equal("Bar", bar.FunctionName);
        Assert.True(bar.CyclomaticComplexity >= 3, $"Expected CC >= 3, got {bar.CyclomaticComplexity}");
        Assert.True(bar.MaxNestingDepth >= 1, $"Expected nesting >= 1, got {bar.MaxNestingDepth}");
    }

    [Fact]
    public void ParseTypeScript_FindsArrowFunctions()
    {
        var code = """
            const handler = (req: Request) => {
                if (req.method === 'GET') {
                    return fetch(req.url);
                }
                throw new Error('unsupported');
            };
            """;

        var results = _service.ParseFile("src/handler.ts", code, "typescript");

        Assert.NotEmpty(results);
        var fn = results[0];
        Assert.Equal("src/handler.ts", fn.File);
        Assert.True(fn.CyclomaticComplexity >= 2, $"Expected CC >= 2, got {fn.CyclomaticComplexity}");
    }

    [Fact]
    public void ParseJavaScript_FindsFunctionDeclarations()
    {
        var code = """
            function calculate(a, b) {
                if (a > 0 && b > 0) {
                    for (let i = 0; i < a; i++) {
                        if (i % 2 === 0) {
                            console.log(i);
                        }
                    }
                }
                return a + b;
            }
            """;

        var results = _service.ParseFile("src/calc.js", code, "javascript");

        Assert.Single(results);
        var fn = results[0];
        Assert.Equal("calculate", fn.FunctionName);
        Assert.True(fn.CyclomaticComplexity >= 4, $"Expected CC >= 4, got {fn.CyclomaticComplexity}");
        Assert.True(fn.MaxNestingDepth >= 2, $"Expected nesting >= 2, got {fn.MaxNestingDepth}");
    }

    [Fact]
    public void ParsePython_FindsFunctionDefs()
    {
        var code = """
            def process(items):
                for item in items:
                    if item.is_valid():
                        if item.needs_update():
                            item.update()
                        else:
                            item.skip()
                    elif item.can_retry():
                        item.retry()
            """;

        var results = _service.ParseFile("src/process.py", code, "python");

        Assert.Single(results);
        var fn = results[0];
        Assert.Equal("process", fn.FunctionName);
        Assert.True(fn.CyclomaticComplexity >= 3, $"Expected CC >= 3, got {fn.CyclomaticComplexity}");
    }

    [Fact]
    public void UnsupportedLanguage_ReturnsEmpty()
    {
        Assert.Null(LanguageMap.GetLanguageId("readme.md"));
        Assert.False(LanguageMap.IsSupported("data.json"));
    }

    [Fact]
    public void EmptyOrNull_ReturnsEmpty()
    {
        var results = _service.ParseFile("empty.cs", "", "c_sharp");
        Assert.Empty(results);
    }

    [Fact]
    public void DiffHunkParser_ExtractsChangedRanges()
    {
        var diff = """
            diff --git a/src/Foo.cs b/src/Foo.cs
            --- a/src/Foo.cs
            +++ b/src/Foo.cs
            @@ -10,5 +10,8 @@ namespace Ns
             context line
            +added line 1
            +added line 2
             more context
            @@ -30,3 +33,5 @@ public class Bar
            +new method here
            """;

        var ranges = DiffHunkParser.Parse(diff);

        Assert.True(ranges.ContainsKey("src/Foo.cs"));
        Assert.Equal(2, ranges["src/Foo.cs"].Count);
    }

    [Fact]
    public void DiffHunkParser_IsTouched_OverlapDetection()
    {
        var ranges = new List<DiffHunkParser.ChangedRange>
        {
            new(10, 18),
            new(33, 37),
        };

        Assert.True(DiffHunkParser.IsTouched(5, 12, ranges));
        Assert.True(DiffHunkParser.IsTouched(15, 20, ranges));
        Assert.True(DiffHunkParser.IsTouched(35, 40, ranges));
        Assert.False(DiffHunkParser.IsTouched(20, 30, ranges));
        Assert.False(DiffHunkParser.IsTouched(1, 5, ranges));
    }

    // --- SonarSource cognitive complexity ---

    [Fact]
    public void CognitiveComplexity_Else_AddsFlatOne()
    {
        // SonarSource: else adds +1 cognitive without nesting. One if + one else => at least 2 cognitive from control flow.
        var code = """
            public class C {
                public int M(int x) {
                    if (x > 0)
                        return 1;
                    else
                        return 0;
                }
            }
            """;
        var results = _service.ParseFile("src/C.cs", code, "c_sharp");
        Assert.Single(results);
        var m = results[0];
        Assert.True(m.CognitiveComplexity >= 2, $"Else should add +1 flat; expected cognitive >= 2, got {m.CognitiveComplexity}");
    }

    [Fact]
    public void CognitiveComplexity_LogicalSameOperator_OneRun()
    {
        // SonarSource: (a && b && c) is one run of same operator => +1 cognitive for the chain (plus 2 cyclomatic for the two operators).
        var code = """
            function f(a, b, c) {
                if (a && b && c) return 1;
                return 0;
            }
            """;
        var results = _service.ParseFile("src/f.js", code, "javascript");
        Assert.Single(results);
        var fn = results[0];
        Assert.True(fn.CyclomaticComplexity >= 3, "Two && plus one if => CC >= 3");
        // Cognitive: 1 (if) + 1 (one run of &&) = 2
        Assert.True(fn.CognitiveComplexity >= 2 && fn.CognitiveComplexity <= 5, $"Cognitive should reflect one run; got {fn.CognitiveComplexity}");
    }

    [Fact]
    public void CognitiveComplexity_Switch_CountedOnce()
    {
        // SonarSource: switch adds +1 (or 1+nesting) once, not per case.
        var code = """
            public class C {
                public int M(int x) {
                    switch (x) {
                        case 1: return 1;
                        case 2: return 2;
                        case 3: return 3;
                        default: return 0;
                    }
                }
            }
            """;
        var results = _service.ParseFile("src/C.cs", code, "c_sharp");
        Assert.Single(results);
        var m = results[0];
        Assert.True(m.CyclomaticComplexity >= 4, "Base 1 + 3 cases (or 4) => CC >= 4");
        Assert.True(m.CognitiveComplexity < m.CyclomaticComplexity, "Cognitive: switch once; cyclomatic: per case. Cognitive should be lower.");
    }

    // --- Java switch: each case label is one decision; a default label is not ---

    private FunctionMetrics ParseSingleJava(string code)
    {
        var results = _service.ParseFile("src/C.java", code, "java");
        return Assert.Single(results);
    }

    [Fact]
    public void Java_ColonCase_CountsOncePerCase()
    {
        var m = ParseSingleJava("""
            class C {
                int m(int x) {
                    switch (x) {
                        case 1: return 1;
                        case 2: return 2;
                        default: return 0;
                    }
                }
            }
            """);
        // Base 1 + 2 cases; the default label adds nothing.
        Assert.Equal(3, m.CyclomaticComplexity);
        Assert.Equal(2, m.ConditionalCount);
    }

    [Fact]
    public void Java_ArrowCase_CountsOncePerRule()
    {
        var m = ParseSingleJava("""
            class C {
                int m(int x) {
                    switch (x) {
                        case 1 -> a();
                        case 2, 3 -> b();
                        default -> c();
                    }
                    return 0;
                }
            }
            """);
        // Base 1 + 2 arrow rules; "case 2, 3" is one label, so it counts once.
        Assert.Equal(3, m.CyclomaticComplexity);
        Assert.Equal(2, m.ConditionalCount);
    }

    [Fact]
    public void Java_DefaultOnly_AddsNothing()
    {
        var m = ParseSingleJava("""
            class C {
                int m(int x) {
                    switch (x) {
                        default: return 0;
                    }
                }
            }
            """);
        Assert.Equal(1, m.CyclomaticComplexity);
        Assert.Equal(0, m.ConditionalCount);
    }

    [Fact]
    public void Java_StackedLabels_CountOnceEach_AsInCSharp()
    {
        const string body = """
                    switch (x) {
                        case 1:
                        case 2: return 1;
                        case 3: return 2;
                    }
                    return 0;
            """;
        var java = ParseSingleJava("class C {\n    int m(int x) {\n" + body + "\n    }\n}\n");
        var csharp = Assert.Single(_service.ParseFile("src/C.cs", "class C {\n    int M(int x) {\n" + body + "\n    }\n}\n", "c_sharp"));
        // Base 1 + 3 case labels: each stacked label counts once, as each one is its own switch_section in C#.
        Assert.Equal(4, java.CyclomaticComplexity);
        Assert.Equal(3, java.ConditionalCount);
        Assert.Equal(csharp.CyclomaticComplexity, java.CyclomaticComplexity);
        Assert.Equal(csharp.ConditionalCount, java.ConditionalCount);
    }

    [Fact]
    public void Java_SwitchExpression_CountsCaseButNotDefault()
    {
        var m = ParseSingleJava("""
            class C {
                int m(int y) {
                    int x = switch (y) { case 1 -> 2; default -> 3; };
                    return x;
                }
            }
            """);
        Assert.Equal(2, m.CyclomaticComplexity);
        Assert.Equal(1, m.ConditionalCount);
    }
}
