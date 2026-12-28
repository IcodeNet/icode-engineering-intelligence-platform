using ReviewHost.Skills.AstMetrics;

namespace ReviewHost.Tests.Skills;

/// <summary>
/// How a switch counts in the AST metrics, per language. Cyclomatic complexity (the number of separate paths) counts each <c>case</c>
/// and never the default branch, which is the path taken when no case matches (issue 437). Cognitive complexity (how hard the code
/// is to read) counts the whole switch once, as 1 plus its nesting level, and the code inside it is one level deeper (issue 438).
/// </summary>
public class SwitchComplexityTests : IDisposable
{
    private readonly AstMetricsService _service = new();

    public void Dispose() => _service.Dispose();

    private FunctionMetrics ParseSingle(string path, string language, string code) =>
        Assert.Single(_service.ParseFile(path, code, language));

    // --- The same switch, with and without a default branch, in each language ---

    private const string CSharpWith = """
        class C {
            int M(int x) {
                switch (x) {
                    case 1: return 1;
                    case 2: return 2;
                    default: return 0;
                }
            }
        }
        """;

    private const string CSharpWithout = """
        class C {
            int M(int x) {
                switch (x) {
                    case 1: return 1;
                    case 2: return 2;
                }
                return 0;
            }
        }
        """;

    private const string JavaWith = """
        class C {
            int m(int x) {
                switch (x) {
                    case 1: return 1;
                    case 2: return 2;
                    default: return 0;
                }
            }
        }
        """;

    private const string JavaWithout = """
        class C {
            int m(int x) {
                switch (x) {
                    case 1: return 1;
                    case 2: return 2;
                }
                return 0;
            }
        }
        """;

    private const string JavaScriptWith = """
        function m(x) {
            switch (x) {
                case 1: return 1;
                case 2: return 2;
                default: return 0;
            }
        }
        """;

    private const string JavaScriptWithout = """
        function m(x) {
            switch (x) {
                case 1: return 1;
                case 2: return 2;
            }
            return 0;
        }
        """;

    private const string PythonWith = """
        def m(x):
            match x:
                case 1:
                    return 1
                case 2:
                    return 2
                case _:
                    return 0

        """;

    private const string PythonWithout = """
        def m(x):
            match x:
                case 1:
                    return 1
                case 2:
                    return 2
            return 0

        """;

    public static TheoryData<string, string, string, string> SwitchPairs => new()
    {
        { "src/C.cs", "c_sharp", CSharpWith, CSharpWithout },
        { "src/C.java", "java", JavaWith, JavaWithout },
        { "src/m.js", "javascript", JavaScriptWith, JavaScriptWithout },
        { "src/m.ts", "typescript", JavaScriptWith, JavaScriptWithout },
        { "src/m.py", "python", PythonWith, PythonWithout },
    };

    [Theory]
    [MemberData(nameof(SwitchPairs))]
    public void ADefaultBranch_AddsNothing_InAnyLanguage(string path, string language, string with, string without)
    {
        var withDefault = ParseSingle(path, language, with);
        var withoutDefault = ParseSingle(path, language, without);

        // Base 1 + 2 cases. The default branch is not a decision.
        Assert.Equal(3, withDefault.CyclomaticComplexity);
        Assert.Equal(2, withDefault.ConditionalCount);
        Assert.Equal(withoutDefault.CyclomaticComplexity, withDefault.CyclomaticComplexity);
        Assert.Equal(withoutDefault.ConditionalCount, withDefault.ConditionalCount);
        Assert.Equal(withoutDefault.CognitiveComplexity, withDefault.CognitiveComplexity);
    }

    [Theory]
    [InlineData("src/C.cs", "c_sharp", CSharpWith)]
    [InlineData("src/C.java", "java", JavaWith)]
    [InlineData("src/m.js", "javascript", JavaScriptWith)]
    [InlineData("src/m.ts", "typescript", JavaScriptWith)]
    public void ASwitch_AddsOneToCognitive_ForTheWholeSwitch(string path, string language, string code)
    {
        var m = ParseSingle(path, language, code);

        // The switch counts once at nesting level 0: 1 + 0. Its cases add nothing to cognitive complexity.
        Assert.Equal(1, m.CognitiveComplexity);
        Assert.Equal(1, m.MaxNestingDepth);
    }

    // --- C# switch expressions and Python match: the default arm is the bare wildcard only ---

    [Fact]
    public void CSharp_DiscardArm_AddsNothing_ButAGuardedDiscardCounts()
    {
        var plain = ParseSingle("src/C.cs", "c_sharp", """
            class C {
                int M(int x) => x switch { 1 => 10, 2 => 20, _ => 0 };
            }
            """);
        var guarded = ParseSingle("src/C.cs", "c_sharp", """
            class C {
                int M(int x) => x switch { 1 => 10, _ when x > 5 => 20, _ => 0 };
            }
            """);

        // Base 1 + 2 arms; the unguarded `_ =>` arm is the default.
        Assert.Equal(3, plain.CyclomaticComplexity);
        Assert.Equal(2, plain.ConditionalCount);
        // `_ when x > 5` can fail to match, so it is a decision: base 1 + 2 arms.
        Assert.Equal(3, guarded.CyclomaticComplexity);
        Assert.Equal(2, guarded.ConditionalCount);
    }

    [Fact]
    public void CSharp_SwitchExpression_IsNotCountedAsAJavaSwitch()
    {
        // The Java fix reads a switch_expression with a switch_block body; a C# switch expression has neither the body
        // nor a nesting entry, so its cognitive complexity is unchanged.
        var m = ParseSingle("src/C.cs", "c_sharp", """
            class C {
                int M(int x) => x switch { 1 => 10, _ => 0 };
            }
            """);
        Assert.Equal(0, m.CognitiveComplexity);
        Assert.Equal(0, m.MaxNestingDepth);
    }

    [Fact]
    public void Python_GuardedWildcard_Counts_ButTheBareWildcardDoesNot()
    {
        var m = ParseSingle("src/m.py", "python", """
            def m(x):
                match x:
                    case 1:
                        return 1
                    case _ if x > 5:
                        return 2
                    case _:
                        return 0

            """);

        // Base 1 + `case 1` + `case _ if x > 5`; the bare `case _:` is the default.
        Assert.Equal(3, m.CyclomaticComplexity);
        Assert.Equal(2, m.ConditionalCount);
    }

    // --- Java: the switch counts in cognitive complexity and nesting, as a statement and as an expression ---

    [Fact]
    public void Java_IfInsideACase_IsOneLevelDeeper()
    {
        var m = ParseSingle("src/C.java", "java", """
            class C {
                int m(int x, boolean y) {
                    switch (x) {
                        case 1:
                            if (y) return 1;
                            return 2;
                        default:
                            return 0;
                    }
                }
            }
            """);

        // switch 1 + 0, then the if inside the case at nesting level 1: 1 + 1. Total 3.
        Assert.Equal(3, m.CognitiveComplexity);
        Assert.Equal(2, m.MaxNestingDepth);
        // Base 1 + case 1 + if.
        Assert.Equal(3, m.CyclomaticComplexity);
    }

    [Fact]
    public void Java_SwitchInsideAnIf_AddsOnePlusItsNesting()
    {
        var m = ParseSingle("src/C.java", "java", """
            class C {
                int m(int x, boolean y) {
                    if (y) {
                        switch (x) {
                            case 1: return 1;
                            default: return 0;
                        }
                    }
                    return 2;
                }
            }
            """);

        // if 1 + 0, then the switch at nesting level 1: 1 + 1. Total 3.
        Assert.Equal(3, m.CognitiveComplexity);
        Assert.Equal(2, m.MaxNestingDepth);
    }

    [Fact]
    public void Java_SwitchExpression_AddsOneToCognitive()
    {
        var m = ParseSingle("src/C.java", "java", """
            class C {
                int m(int y) {
                    int x = switch (y) { case 1 -> 2; case 2 -> 4; default -> 3; };
                    return x;
                }
            }
            """);

        Assert.Equal(1, m.CognitiveComplexity);
        Assert.Equal(1, m.MaxNestingDepth);
        Assert.Equal(3, m.CyclomaticComplexity);
    }
}
