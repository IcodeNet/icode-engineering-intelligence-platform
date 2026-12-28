// The built-in pattern pack of the portability check: what in a test line gives a different result on Windows than on Linux or macOS, and what
// counts as a platform guard or a skip in a test. C#, Python, Java, JavaScript and TypeScript.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReviewHost.Skills.Portability;

/// <summary>The languages the pattern pack reads, by file extension.</summary>
internal enum PortabilityLanguage
{
    /// <summary>Not read.</summary>
    None,
    /// <summary><c>.cs</c></summary>
    CSharp,
    /// <summary><c>.py</c></summary>
    Python,
    /// <summary><c>.java</c></summary>
    Java,
    /// <summary>JavaScript and TypeScript: <c>.js</c>, <c>.jsx</c>, <c>.mjs</c>, <c>.cjs</c>, <c>.ts</c>, <c>.tsx</c>, <c>.mts</c>, <c>.cts</c>.</summary>
    Script,
}

/// <summary>
/// One pattern: a fixed name that the message shows, the regular expression, whether it is matched in string literals (a drive letter or a
/// <c>/tmp</c> path written as text) or in code with the strings blanked out (an API call), and the plain-English risk and fix.
/// </summary>
internal sealed record PortabilityPattern(string Name, Regex Regex, bool InStrings, string Risk, string Fix);

/// <summary>The pattern pack. Every regular expression has a time limit and no unbounded nested repeat.</summary>
internal static class PortabilityPatterns
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(100);

    private static Regex R(string pattern) => new(pattern, RegexOptions.CultureInvariant, Limit);

    /// <summary>The last sentence of every fix: how to guard or skip the test in <paramref name="language"/>.</summary>
    internal static string GuardSentence(PortabilityLanguage language) => language switch
    {
        PortabilityLanguage.CSharp => " Or guard the test with a platform check such as OperatingSystem.IsWindows(), or skip it on the platforms where it cannot hold.",
        PortabilityLanguage.Python => " Or skip the test where it cannot hold, for example with @pytest.mark.skipif(sys.platform == \"win32\", ...).",
        PortabilityLanguage.Java => " Or limit the test to the platforms where it holds with @EnabledOnOs or @DisabledOnOs.",
        _ => " Or guard the test with a check of process.platform, or skip it on the platforms where it cannot hold.",
    };

    /// <summary>A drive letter at the start of a string literal, such as <c>"C:\data"</c> or <c>'D:/logs'</c>.</summary>
    internal static readonly PortabilityPattern DriveLetter = new(
        "a drive letter in a string",
        R(@"[""'`][A-Za-z]:[\\/]"),
        InStrings: true,
        "A path that starts with a drive letter, such as C:\\, is an absolute path only on Windows; on Linux and macOS it is a relative file name.",
        "Build the path from the test's temporary folder or the repository root at run time instead of writing a drive letter.");

    /// <summary>A string literal that is or starts with <c>/tmp</c>.</summary>
    internal static readonly PortabilityPattern TmpPath = new(
        "a /tmp path in a string",
        R(@"[""'`]/tmp(?=[/""'`])"),
        InStrings: true,
        "The folder /tmp exists on Linux and macOS but not on Windows, where the temporary folder is under the user's profile.",
        "Use the platform's temporary folder at run time, such as Path.GetTempPath() in C#, tempfile in Python, Files.createTempDirectory in Java or os.tmpdir() in Node.js.");

    private static readonly PortabilityPattern[] CSharp =
    [
        new("Path.GetPathRoot", R(@"\bPath\s*\.\s*GetPathRoot\s*\("), false,
            "Path.GetPathRoot gives / on Linux and macOS but a drive such as C:\\ on Windows, so a test that expects one of them holds on one platform only.",
            "Compare with a value built from Path.GetPathRoot at run time rather than a fixed root."),
        new("Path.DirectorySeparatorChar", R(@"\bPath\s*\.\s*DirectorySeparatorChar\b"), false,
            "Path.DirectorySeparatorChar is / on Linux and macOS and \\ on Windows, so text built with it differs between them.",
            "Compare paths with Path.Combine or after normalising the separators on both sides, rather than with a fixed separator."),
    ];

    private static readonly PortabilityPattern[] Python =
    [
        new("os.path.sep", R(@"\bos\s*\.\s*path\s*\.\s*sep\b"), false,
            "os.path.sep is / on Linux and macOS and \\ on Windows, so text built with it differs between them.",
            "Compare pathlib.Path objects, or paths after os.path.normpath on both sides, rather than text with a fixed separator."),
        new("os.sep", R(@"\bos\s*\.\s*sep\b"), false,
            "os.sep is / on Linux and macOS and \\ on Windows, so text built with it differs between them.",
            "Compare pathlib.Path objects, or paths after os.path.normpath on both sides, rather than text with a fixed separator."),
        new("os.path.splitdrive", R(@"\bos\s*\.\s*path\s*\.\s*splitdrive\s*\("), false,
            "os.path.splitdrive finds a drive only on Windows; on Linux and macOS the drive part is always empty.",
            "Build the expected drive from the path at run time rather than a fixed value."),
    ];

    private static readonly PortabilityPattern[] Java =
    [
        new("File.separatorChar", R(@"\bFile\s*\.\s*separatorChar\b"), false,
            "File.separatorChar is / on Linux and macOS and \\ on Windows, so text built with it differs between them.",
            "Compare Path objects from Path.of or Paths.get rather than text with a fixed separator."),
        new("File.separator", R(@"\bFile\s*\.\s*separator\b"), false,
            "File.separator is / on Linux and macOS and \\ on Windows, so text built with it differs between them.",
            "Compare Path objects from Path.of or Paths.get rather than text with a fixed separator."),
        new("File.listRoots", R(@"\bFile\s*\.\s*listRoots\s*\("), false,
            "File.listRoots gives the one root / on Linux and macOS but one root per drive, such as C:\\, on Windows.",
            "Compare with the roots read at run time rather than a fixed root."),
    ];

    private static readonly PortabilityPattern[] Script =
    [
        new("path.sep", R(@"\bpath\s*\.\s*sep\b"), false,
            "path.sep is / on Linux and macOS and \\ on Windows, so text built with it differs between them.",
            "Compare paths after path.normalize on both sides, or use path.posix where the test needs / on every platform."),
        new("path.parse(...).root", R(@"\bpath\s*\.\s*parse\s*\([^()]{0,200}\)\s*\.\s*root\b"), false,
            "path.parse(...).root gives / on Linux and macOS but a drive such as C:\\ on Windows.",
            "Compare with a root read at run time, or use path.posix or path.win32 to fix the platform the test means."),
    ];

    /// <summary>The letter-case check: the risk and the fix of a file name that differs only in letter case from one earlier in the file.</summary>
    internal const string LetterCaseName = "a file name that differs only in letter case";
    internal const string LetterCaseRisk =
        "On Linux file names are case-sensitive, so the two names are two files; on Windows and macOS (by default) they are one file, so the test can behave differently.";
    internal const string LetterCaseFix =
        "Spell each file name the same way everywhere in the test, or give the files names that differ by more than letter case.";

    /// <summary>A string literal that looks like a file name: letters, digits, <c>_</c>, <c>-</c>, <c>.</c>, <c>/</c> and <c>\</c>, ending in an extension.</summary>
    internal static readonly Regex FileNameLiteral = R(@"^(?=[^\r\n]{0,200}$)[A-Za-z0-9_.\-/\\]*[A-Za-z][A-Za-z0-9_.\-/\\]*\.[A-Za-z0-9]{1,8}$");

    private static readonly Regex CSharpGuard = R(
        @"\bOperatingSystem\s*\.\s*Is(?:Windows|Linux|MacOS|OSX|FreeBSD|OSPlatform)\w*\s*\(|\bRuntimeInformation\s*\.\s*IsOSPlatform\s*\(|\bOSPlatform\s*\.\s*(?:Windows|Linux|OSX)\b|\bSkip\s*=|\bSkip\s*\.\s*(?:If|IfNot|Unless|When)\w*\s*\(|\[\s*(?:Platform|OSCondition|SupportedOSPlatform|UnsupportedOSPlatform|SkippableFact|SkippableTheory|Ignore)\b|\bEnvironment\s*\.\s*OSVersion\b|\bAssert\s*\.\s*Ignore\s*\(");

    private static readonly Regex PythonGuard = R(
        @"\bsys\s*\.\s*platform\b|\bos\s*\.\s*name\b|\bplatform\s*\.\s*system\s*\(|\bskip(?:if|If|Unless|unless|Test)?\b|\bpytest\s*\.\s*skip\s*\(");

    private static readonly Regex JavaGuard = R(
        @"@(?:EnabledOnOs|DisabledOnOs|Disabled|Ignore)\b|\bSystemUtils\s*\.\s*IS_OS_|\bSystem\s*\.\s*getProperty\s*\(\s*""os\.name""|\bOS\s*\.\s*(?:WINDOWS|LINUX|MAC)\b|\bassume(?:True|False|That)\s*\(");

    private static readonly Regex ScriptGuard = R(
        @"\bprocess\s*\.\s*platform\b|\bos\s*\.\s*(?:platform|type)\s*\(|\b(?:it|test|describe)\s*\.\s*(?:skip|skipIf|runIf|todo)\b|\bx(?:it|test|describe)\s*\(");

    private static readonly Regex CSharpTestStart = R(@"^\s*\[\s*(?:Fact|Theory|Test|TestMethod|TestCase|DataTestMethod|SkippableFact|SkippableTheory)\b");
    private static readonly Regex PythonTestStart = R(@"^\s*(?:async\s+)?def\s+test");
    private static readonly Regex JavaTestStart = R(@"^\s*@(?:Test|ParameterizedTest|RepeatedTest|TestFactory|TestTemplate)\b");
    private static readonly Regex ScriptTestStart = R(@"^\s*(?:it|test)(?:\s*\.\s*\w+)?\s*\(");

    // The lines that open a scope whose guard covers every test inside it: a class (C#, Java, Python) or a describe block (JavaScript, TypeScript).
    private static readonly Regex CSharpScope = R(@"^\s*(?:(?:public|internal|private|protected|static|sealed|abstract|partial|file|unsafe|record)\s+){0,6}(?:class|record|struct)\s+\w");
    private static readonly Regex JavaScope = R(@"^\s*(?:(?:public|protected|private|static|final|abstract|strictfp)\s+){0,6}class\s+\w");
    private static readonly Regex PythonScope = R(@"^\s*class\s+\w");
    private static readonly Regex ScriptScope = R(@"^\s*(?:x?describe|suite)\b");

    /// <summary>A Python <c>pytestmark</c> assignment, whose marks apply to every test of its module (or of its class, inside a class).</summary>
    internal static readonly Regex PytestMark = R(@"^\s*pytestmark\s*(?::[^=]{0,100})?=");

    /// <summary>An attribute or decorator line, which belongs to the test below it.</summary>
    private static readonly Regex AttributeLine = R(@"^\s*(?:\[|@)");

    /// <summary>The language of <paramref name="path"/> by its extension, letter case ignored.</summary>
    internal static PortabilityLanguage LanguageOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => PortabilityLanguage.CSharp,
        ".py" => PortabilityLanguage.Python,
        ".java" => PortabilityLanguage.Java,
        ".js" or ".jsx" or ".mjs" or ".cjs" or ".ts" or ".tsx" or ".mts" or ".cts" => PortabilityLanguage.Script,
        _ => PortabilityLanguage.None,
    };

    /// <summary>The API patterns of <paramref name="language"/>, matched in code with strings blanked out.</summary>
    internal static IReadOnlyList<PortabilityPattern> ApiPatterns(PortabilityLanguage language) => language switch
    {
        PortabilityLanguage.CSharp => CSharp,
        PortabilityLanguage.Python => Python,
        PortabilityLanguage.Java => Java,
        PortabilityLanguage.Script => Script,
        _ => [],
    };

    internal static Regex GuardOf(PortabilityLanguage language) => language switch
    {
        PortabilityLanguage.CSharp => CSharpGuard,
        PortabilityLanguage.Python => PythonGuard,
        PortabilityLanguage.Java => JavaGuard,
        _ => ScriptGuard,
    };

    internal static Regex TestStartOf(PortabilityLanguage language) => language switch
    {
        PortabilityLanguage.CSharp => CSharpTestStart,
        PortabilityLanguage.Python => PythonTestStart,
        PortabilityLanguage.Java => JavaTestStart,
        _ => ScriptTestStart,
    };

    /// <summary>The line that opens a class (C#, Java, Python) or a describe block (JavaScript, TypeScript) in <paramref name="language"/>.</summary>
    internal static Regex ScopeOf(PortabilityLanguage language) => language switch
    {
        PortabilityLanguage.CSharp => CSharpScope,
        PortabilityLanguage.Python => PythonScope,
        PortabilityLanguage.Java => JavaScope,
        _ => ScriptScope,
    };

    /// <summary>
    /// The part of a read line that the guard pattern is matched in: the code with strings blanked, so a guard word inside a string such as
    /// <c>log("do not skip")</c> is not a guard. Java keeps its strings, because one of its guards, <c>System.getProperty("os.name")</c>, is known
    /// by its string argument.
    /// </summary>
    internal static string GuardText(PortabilityLine read, PortabilityLanguage language) => language == PortabilityLanguage.Java ? read.Text : read.Code;

    /// <summary>True for an attribute or decorator line (<c>[Platform("Win")]</c>, <c>@pytest.mark.skipif(...)</c>).</summary>
    internal static bool IsAttributeLine(string text, PortabilityScan scan) => scan.IsMatch(AttributeLine, text);

    /// <summary>The comment marker that ends code on a line of <paramref name="language"/>.</summary>
    internal static string CommentMarker(PortabilityLanguage language) => language == PortabilityLanguage.Python ? "#" : "//";

    /// <summary>True when the line starts as a comment: <c>//</c>, <c>/*</c> or <c>*</c>, or <c>#</c> in Python.</summary>
    internal static bool IsCommentLine(string text, PortabilityLanguage language)
    {
        var trimmed = text.TrimStart();
        if (language == PortabilityLanguage.Python)
            return trimmed.StartsWith('#');
        return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("/*", StringComparison.Ordinal) || trimmed.StartsWith('*');
    }

    /// <summary>All the patterns of the pack, for the tests.</summary>
    internal static IEnumerable<PortabilityPattern> All =>
        new[] { DriveLetter, TmpPath }.Concat(CSharp).Concat(Python).Concat(Java).Concat(Script);
}
