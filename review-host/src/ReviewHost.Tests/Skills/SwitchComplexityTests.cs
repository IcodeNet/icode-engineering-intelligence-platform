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
    [InlineData("src/m.py", "python", PythonWith)]
    [InlineData("src/C.cs", "c_sharp", CSharpSwitchExpression)]
    public void ASwitch_AddsOneToCognitive_ForTheWholeSwitch(string path, string language, string code)
    {
        var m = ParseSingle(path, language, code);

        // The switch counts once at nesting level 0: 1 + 0. Its cases add nothing to cognitive complexity.
        Assert.Equal(1, m.CognitiveComplexity);
        Assert.Equal(1, m.MaxNestingDepth);
    }

    private const string CSharpSwitchExpression = """
        class C {
            int M(int x) => x switch { 1 => 10, 2 => 20, _ => 0 };
        }
        """;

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

    // --- C# switch expressions and Python match count for cognitive complexity like a switch statement ---

    [Theory]
    [InlineData("src/C.cs", "c_sharp", """
        class C {
            int M(int x, bool y) {
                if (y) {
                    return x switch { 1 => 10, _ => 0 };
                }
                return 2;
            }
        }
        """)]
    [InlineData("src/m.py", "python", """
        def m(x, y):
            if y:
                match x:
                    case 1:
                        return 1
                    case _:
                        return 0
            return 2

        """)]
    public void ASwitchExpressionOrMatch_InsideAnIf_AddsOnePlusItsNesting(string path, string language, string code)
    {
        var m = ParseSingle(path, language, code);

        // if 1 + 0, then the switch expression or match at nesting level 1: 1 + 1. Total 3.
        Assert.Equal(3, m.CognitiveComplexity);
        Assert.Equal(2, m.MaxNestingDepth);
    }

    [Theory]
    [InlineData("src/C.cs", "c_sharp", """
        class C {
            int M(int x, bool y) => x switch { 1 => y ? 10 : 20, _ => 0 };
        }
        """)]
    [InlineData("src/m.py", "python", """
        def m(x, y):
            match x:
                case 1:
                    if y:
                        return 1
                    return 2
                case _:
                    return 0

        """)]
    public void CodeInAnArm_IsOneLevelDeeper(string path, string language, string code)
    {
        var m = ParseSingle(path, language, code);

        // The switch expression or match 1 + 0, then the condition inside the arm at nesting level 1: 1 + 1. Total 3.
        Assert.Equal(3, m.CognitiveComplexity);
        Assert.Equal(2, m.MaxNestingDepth);
    }

    // --- Patterns that always match are the default branch too, unless a guard (when, if) can make them fail ---

    [Theory]
    // C# switch statement: `case var _:` and `case var v:` always match; with a `when` guard they can fail.
    // A bare `case _:` is not valid C# (error CS0103: at the top level of a case label `_` is a name, not a discard), so the rows use `var _`.
    [InlineData("case var _: return 0;", 2)]
    [InlineData("case var v: return 0;", 2)]
    [InlineData("case var v when v > 5: return 0;", 3)]
    [InlineData("case var _ when x > 5: return 0;", 3)]
    [InlineData("case int i: return 0;", 3)]
    // A positional `var (a, b)`, a type pattern `object o` and an empty property pattern `{ }` stay decisions: only `_` and `var x` are left out.
    [InlineData("case var (a, b): return 0;", 3)]
    [InlineData("case object o: return 0;", 3)]
    [InlineData("case { }: return 0;", 3)]
    // An "or" pattern always matches when one of its alternatives does, also in brackets or inside another "or".
    // With a `when` guard it can fail, and an "or" of values that compare can fail too.
    [InlineData("case 2 or _: return 0;", 2)]
    [InlineData("case 2 or (_): return 0;", 2)]
    [InlineData("case (2 or 3) or _: return 0;", 2)]
    [InlineData("case 2 or _ when x > 5: return 0;", 3)]
    [InlineData("case 2 or 3: return 0;", 3)]
    // C# reads `not 2 or _` as `(not 2) or _`, which always matches, but the parser reads it as `not (2 or _)`, a `not` pattern and
    // not an "or" pattern, so it stays a decision: one path too many, the safe way.
    [InlineData("case not 2 or _: return 0;", 3)]
    public void CSharp_SwitchStatement_AlwaysMatchingCase_AddsNothing(string lastCase, int expectedCyclomatic)
    {
        var m = ParseSingle("src/C.cs", "c_sharp", $$"""
            class C {
                int M(int x) {
                    switch (x) {
                        case 1: return 1;
                        {{lastCase}}
                    }
                    return 2;
                }
            }
            """);

        // Base 1 + `case 1`, plus 1 only when the last case can fail to match.
        Assert.Equal(expectedCyclomatic, m.CyclomaticComplexity);
        Assert.Equal(expectedCyclomatic - 1, m.ConditionalCount);
    }

    [Theory]
    // C# switch expression: `var y =>` and the parenthesised discard `(_) =>` always match.
    [InlineData("var y => 0", 2)]
    [InlineData("(_) => 0", 2)]
    [InlineData("var y when y > 5 => 0", 3)]
    [InlineData("> 5 => 0", 3)]
    [InlineData("var (a, b) => 0", 3)]
    [InlineData("object o => 0", 3)]
    [InlineData("{ } => 0", 3)]
    // An "or" arm always matches when one of its alternatives does, unless a `when` guard can make it fail.
    [InlineData("2 or _ => 0", 2)]
    [InlineData("(2 or 3) or _ => 0", 2)]
    [InlineData("2 or _ when x > 5 => 0", 3)]
    [InlineData("2 or 3 => 0", 3)]
    public void CSharp_SwitchExpression_AlwaysMatchingArm_AddsNothing(string lastArm, int expectedCyclomatic)
    {
        var m = ParseSingle("src/C.cs", "c_sharp", $$"""
            class C {
                int M(int x) => x switch { 1 => 10, {{lastArm}} };
            }
            """);

        // Base 1 + the `1 =>` arm, plus 1 only when the last arm can fail to match.
        Assert.Equal(expectedCyclomatic, m.CyclomaticComplexity);
        Assert.Equal(expectedCyclomatic - 1, m.ConditionalCount);
    }

    [Theory]
    // Python: `_ as y` binds the wildcard to a name and `(_)` is the wildcard in brackets; both always match.
    // `(_,)` is a one-item tuple, which matches only a sequence of one item, and an `if` guard can fail.
    [InlineData("case _ as y:", 2)]
    [InlineData("case (_):", 2)]
    [InlineData("case ((_)):", 2)]
    [InlineData("case (_ as y):", 2)]
    [InlineData("case _ as y if y:", 3)]
    [InlineData("case (_) if x:", 3)]
    [InlineData("case (_,):", 3)]
    [InlineData("case 2 as y:", 3)]
    // A bare name captures any value, so it always matches too, also in brackets or bound again with `as`.
    // A dotted name is a value to compare with, a class pattern checks the type, and a literal compares: each can fail.
    [InlineData("case y:", 2)]
    [InlineData("case (y):", 2)]
    [InlineData("case y as z:", 2)]
    [InlineData("case y if y > 0:", 3)]
    [InlineData("case Color.RED:", 3)]
    [InlineData("case Point(x=0):", 3)]
    [InlineData("case \"a\":", 3)]
    [InlineData("case None:", 3)]
    // True and False are literals, not names to capture: each compares with one value, so each can fail.
    [InlineData("case True:", 3)]
    [InlineData("case False:", 3)]
    [InlineData("case (y,):", 3)]
    // An "or" (`2 | _`) always matches when one of its alternatives is a wildcard or a capture, also in brackets, bound with `as`
    // or inside another "or". With an `if` guard it can fail, and an "or" of values that compare, such as `2 | 3`, can fail too.
    [InlineData("case 2 | _:", 2)]
    [InlineData("case (2 as y) | y:", 2)]
    [InlineData("case (2 as y) | (_ as y):", 2)]
    [InlineData("case 2 | (3 | _):", 2)]
    [InlineData("case (2 | _):", 2)]
    [InlineData("case 2 | _ if x:", 3)]
    [InlineData("case (2 as y) | y if y:", 3)]
    [InlineData("case 2 | 3:", 3)]
    [InlineData("case 2 | Color.RED:", 3)]
    // An "or" inside a sequence pattern, such as the one-item tuple `(2 | _,)` or the list `[2 | _]`, matches only a sequence of one
    // item, so it can fail too.
    [InlineData("case (2 | _,):", 3)]
    [InlineData("case [2 | _]:", 3)]
    public void Python_AlwaysMatchingCase_AddsNothing(string lastCase, int expectedCyclomatic)
    {
        var m = ParseSingle("src/m.py", "python", $"""
            def m(x):
                match x:
                    case 1:
                        return 1
                    {lastCase}
                        return 0

            """);

        // Base 1 + `case 1`, plus 1 only when the last case can fail to match.
        Assert.Equal(expectedCyclomatic, m.CyclomaticComplexity);
        Assert.Equal(expectedCyclomatic - 1, m.ConditionalCount);
    }
}
