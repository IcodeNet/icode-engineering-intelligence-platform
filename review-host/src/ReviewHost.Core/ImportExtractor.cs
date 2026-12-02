using System.Text;

namespace ReviewHost.Core;

/// <summary>The languages whose import statements <see cref="ImportExtractor"/> reads.</summary>
public enum ImportLanguage
{
    /// <summary>No extractor: the file is checked as text.</summary>
    None,
    CSharp,
    /// <summary>TypeScript and JavaScript, including JSX and the module-specific extensions.</summary>
    Script,
    Python,
    Java
}

/// <summary>The statement an import came from.</summary>
public enum ImportForm
{
    /// <summary>C# <c>using X;</c> and <c>global using X;</c>.</summary>
    Using,
    /// <summary>C# <c>using static X;</c>.</summary>
    UsingStatic,
    /// <summary>C# <c>using A = X.Y;</c>. <see cref="ImportReference.Alias"/> is <c>A</c>.</summary>
    UsingAlias,
    /// <summary>TypeScript and JavaScript <c>import</c>, Python <c>import</c> and <c>from ... import</c>, Java <c>import</c>.</summary>
    Import,
    /// <summary>Java <c>import static</c>.</summary>
    ImportStatic,
    /// <summary>TypeScript and JavaScript <c>export ... from '...'</c>.</summary>
    ExportFrom,
    /// <summary>TypeScript and JavaScript <c>require('...')</c>.</summary>
    Require,
    /// <summary>TypeScript and JavaScript <c>import('...')</c>.</summary>
    DynamicImport
}

/// <summary>
/// One import: the module or namespace as written, the name that stands for it when the statement gives one, the statement form
/// and the first and last line (1-based) of the statement. A Python <c>from a import b</c> gives the specifier <c>a.b</c>; a Python
/// relative import keeps its leading dots (<c>from ..db import x</c> gives <c>..db.x</c>).
/// </summary>
public sealed record ImportReference(string Specifier, string? Alias, ImportForm Form, int Line, int EndLine);

/// <summary>
/// Reads the import statements of a source file without a compiler: a lexer drops comments and keeps string literals whole, so a
/// path in a comment or a string is never an import. Supports C# (<c>using</c>, <c>global using</c>, <c>using static</c>, alias
/// <c>using</c>), TypeScript and JavaScript (<c>import</c>, <c>export ... from</c>, <c>require()</c>, <c>import()</c>), Python
/// (<c>import</c>, <c>from ... import</c>, relative imports) and Java (<c>import</c>, <c>import static</c>).
/// </summary>
public static class ImportExtractor
{
    /// <summary>The most tokens one import clause may span.</summary>
    private const int MaxClauseTokens = 100000;

    private static readonly ImportToken End = new(ImportTokenKind.Newline, "", 0);

    /// <summary>The language of a file by its extension, or <see cref="ImportLanguage.None"/>.</summary>
    public static ImportLanguage LanguageOf(string? path)
    {
        var ext = Path.GetExtension(path ?? "").ToLowerInvariant();
        return ext switch
        {
            ".cs" => ImportLanguage.CSharp,
            ".ts" or ".tsx" or ".mts" or ".cts" or ".js" or ".jsx" or ".mjs" or ".cjs" => ImportLanguage.Script,
            ".py" or ".pyi" => ImportLanguage.Python,
            ".java" => ImportLanguage.Java,
            _ => ImportLanguage.None
        };
    }

    /// <summary>Returns the imports of <paramref name="text"/> in source order.</summary>
    public static IReadOnlyList<ImportReference> Extract(ImportLanguage language, string text)
    {
        switch (language)
        {
            case ImportLanguage.CSharp:
                return ParseCSharp(ImportScanner.LexCSharp(text));
            case ImportLanguage.Script:
                return ParseScript(ImportScanner.LexScript(text));
            case ImportLanguage.Python:
                return ParsePython(ImportScanner.LexPython(text));
            case ImportLanguage.Java:
                return ParseJava(ImportScanner.LexJava(text));
            default:
                return new List<ImportReference>();
        }
    }

    private static ImportToken T(List<ImportToken> t, int i) => i >= 0 && i < t.Count ? t[i] : End;

    // ---- C# ----

    private static List<ImportReference> ParseCSharp(List<ImportToken> t)
    {
        var result = new List<ImportReference>();
        for (var i = 0; i < t.Count; i++)
        {
            if (!t[i].IsWord("using"))
                continue;
            var line = t[i].Line;
            var j = i + 1;
            var isStatic = false;
            if (T(t, j).IsWord("static"))
            {
                isStatic = true;
                j++;
            }
            if (!TryReadCSharpName(t, ref j, out var name))
                continue;

            var next = T(t, j);
            if (next.IsPunct(';'))
            {
                result.Add(new ImportReference(name, null, isStatic ? ImportForm.UsingStatic : ImportForm.Using, line, next.Line));
            }
            else if (next.IsPunct('=') && !isStatic && name.IndexOf('.') < 0)
            {
                // An alias directive. Every type name in the target counts, so a generic argument is an import too.
                var k = j + 1;
                var first = true;
                var steps = 0;
                while (k < t.Count && !t[k].IsPunct(';') && steps++ < 200)
                {
                    if (t[k].Kind == ImportTokenKind.Word)
                    {
                        var p = k;
                        if (TryReadCSharpName(t, ref p, out var target))
                        {
                            result.Add(new ImportReference(target, first ? name : null, ImportForm.UsingAlias, line, t[p - 1].Line));
                            first = false;
                            k = p;
                            continue;
                        }
                    }
                    k++;
                }
            }
        }
        return result;
    }

    /// <summary>Reads <c>A.B.C</c>, dropping an <c>alias::</c> or <c>global::</c> qualifier.</summary>
    private static bool TryReadCSharpName(List<ImportToken> t, ref int j, out string name)
    {
        name = "";
        if (T(t, j).Kind != ImportTokenKind.Word)
            return false;
        var sb = new StringBuilder(t[j].Text);
        j++;
        while (true)
        {
            if (T(t, j).IsPunct('.') && T(t, j + 1).Kind == ImportTokenKind.Word)
            {
                sb.Append('.').Append(t[j + 1].Text);
                j += 2;
            }
            else if (T(t, j).IsPunct(':') && T(t, j + 1).IsPunct(':') && T(t, j + 2).Kind == ImportTokenKind.Word)
            {
                sb.Clear();
                sb.Append(t[j + 2].Text);
                j += 3;
            }
            else
            {
                break;
            }
        }
        name = sb.ToString();
        return true;
    }

    // ---- TypeScript and JavaScript ----

    private static List<ImportReference> ParseScript(List<ImportToken> t)
    {
        var result = new List<ImportReference>();
        for (var i = 0; i < t.Count; i++)
        {
            var token = t[i];
            if (token.Kind != ImportTokenKind.Word)
                continue;
            // obj.import(...), obj.require(...) and the like are member accesses, not imports.
            if (i > 0 && t[i - 1].IsPunct('.'))
                continue;
            switch (token.Text)
            {
                case "import":
                    ParseScriptImport(t, i, result);
                    break;
                case "export":
                    ParseScriptExport(t, i, result);
                    break;
                case "require":
                    ParseScriptRequire(t, i, result);
                    break;
            }
        }
        return result;
    }

    private static void ParseScriptImport(List<ImportToken> t, int i, List<ImportReference> result)
    {
        var token = t[i];
        var next = T(t, i + 1);
        if (next.IsPunct('('))
        {
            var argument = T(t, i + 2);
            var after = T(t, i + 3);
            if (argument.Kind == ImportTokenKind.Text && !argument.Dynamic && (after.IsPunct(')') || after.IsPunct(',')))
                result.Add(new ImportReference(argument.Text, null, ImportForm.DynamicImport, token.Line, argument.Line));
            return;
        }
        if (next.Kind == ImportTokenKind.Text)
        {
            if (!next.Dynamic)
                result.Add(new ImportReference(next.Text, null, ImportForm.Import, token.Line, next.Line));
            return;
        }
        if (next.Kind != ImportTokenKind.Word && !next.IsPunct('{') && !next.IsPunct('*'))
            return;

        var depth = 0;
        var limit = Math.Min(t.Count, i + 1 + MaxClauseTokens);
        for (var j = i + 1; j < limit; j++)
        {
            var x = t[j];
            if (x.IsPunct('{'))
            {
                depth++;
            }
            else if (x.IsPunct('}'))
            {
                if (depth == 0)
                    return;
                depth--;
            }
            else if (x.IsPunct(';') || x.IsWord("import") || x.IsWord("export"))
            {
                // A clause never holds these, so the scan ends at the next statement and its total work stays linear.
                return;
            }
            else if (depth == 0)
            {
                if (x.IsPunct(')') || x.IsPunct('='))
                    return;
                if (x.IsWord("from") && T(t, j + 1).Kind == ImportTokenKind.Text)
                {
                    var specifier = t[j + 1];
                    if (!specifier.Dynamic)
                        result.Add(new ImportReference(specifier.Text, ScriptImportAlias(t, i, j), ImportForm.Import, token.Line, specifier.Line));
                    return;
                }
            }
        }
    }

    /// <summary>The name a script import binds: the <c>* as name</c> namespace, else the default import. Null when it binds neither.</summary>
    private static string? ScriptImportAlias(List<ImportToken> t, int importAt, int fromAt)
    {
        for (var k = importAt + 1; k + 2 < fromAt; k++)
        {
            if (t[k].IsPunct('*') && t[k + 1].IsWord("as") && t[k + 2].Kind == ImportTokenKind.Word)
                return t[k + 2].Text;
        }
        var d = importAt + 1;
        if (T(t, d).IsWord("type")
            && ((T(t, d + 1).Kind == ImportTokenKind.Word && !T(t, d + 1).IsWord("from")) || T(t, d + 1).IsPunct('{') || T(t, d + 1).IsPunct('*')))
            d++;
        return d < fromAt && t[d].Kind == ImportTokenKind.Word ? t[d].Text : null;
    }

    private static void ParseScriptExport(List<ImportToken> t, int i, List<ImportReference> result)
    {
        var token = t[i];
        var j = i + 1;
        if (T(t, j).IsWord("type") && (T(t, j + 1).IsPunct('{') || T(t, j + 1).IsPunct('*')))
            j++;
        var head = T(t, j);
        if (head.IsPunct('{'))
        {
            var depth = 0;
            var limit = Math.Min(t.Count, j + MaxClauseTokens);
            for (; j < limit; j++)
            {
                if (t[j].IsPunct('{'))
                {
                    depth++;
                }
                else if (t[j].IsPunct('}'))
                {
                    depth--;
                    if (depth == 0)
                    {
                        j++;
                        break;
                    }
                }
                else if (t[j].IsPunct(';') || t[j].IsWord("import") || t[j].IsWord("export"))
                {
                    return;
                }
            }
            if (depth != 0)
                return;
        }
        else if (head.IsPunct('*'))
        {
            j++;
            if (T(t, j).IsWord("as") && T(t, j + 1).Kind == ImportTokenKind.Word)
                j += 2;
        }
        else
        {
            return;
        }

        var specifier = T(t, j + 1);
        if (T(t, j).IsWord("from") && specifier.Kind == ImportTokenKind.Text && !specifier.Dynamic)
            result.Add(new ImportReference(specifier.Text, null, ImportForm.ExportFrom, token.Line, specifier.Line));
    }

    private static void ParseScriptRequire(List<ImportToken> t, int i, List<ImportReference> result)
    {
        var argument = T(t, i + 2);
        var after = T(t, i + 3);
        if (T(t, i + 1).IsPunct('(') && argument.Kind == ImportTokenKind.Text && !argument.Dynamic && (after.IsPunct(')') || after.IsPunct(',')))
            result.Add(new ImportReference(argument.Text, null, ImportForm.Require, t[i].Line, argument.Line));
    }

    // ---- Python ----

    private static List<ImportReference> ParsePython(List<ImportToken> t)
    {
        var result = new List<ImportReference>();
        for (var i = 0; i < t.Count; i++)
        {
            var token = t[i];
            if (token.Kind != ImportTokenKind.Word || (token.Text != "import" && token.Text != "from"))
                continue;
            // Only a statement starts with these words; "raise X from e" and "yield from x" do not.
            if (i > 0 && t[i - 1].Kind != ImportTokenKind.Newline && !t[i - 1].IsPunct(';') && !t[i - 1].IsPunct(':'))
                continue;
            if (token.Text == "import")
                ParsePythonImport(t, i, result);
            else
                ParsePythonFrom(t, i, result);
        }
        return result;
    }

    private static bool TryReadDotted(List<ImportToken> t, ref int j, out string name)
    {
        name = "";
        if (T(t, j).Kind != ImportTokenKind.Word)
            return false;
        var sb = new StringBuilder(t[j].Text);
        j++;
        while (T(t, j).IsPunct('.') && T(t, j + 1).Kind == ImportTokenKind.Word)
        {
            sb.Append('.').Append(t[j + 1].Text);
            j += 2;
        }
        name = sb.ToString();
        return true;
    }

    private static void ParsePythonImport(List<ImportToken> t, int i, List<ImportReference> result)
    {
        var line = t[i].Line;
        var j = i + 1;
        while (true)
        {
            if (!TryReadDotted(t, ref j, out var module))
                return;
            string? alias = null;
            if (T(t, j).IsWord("as") && T(t, j + 1).Kind == ImportTokenKind.Word)
            {
                alias = t[j + 1].Text;
                j += 2;
            }
            result.Add(new ImportReference(module, alias, ImportForm.Import, line, t[j - 1].Line));
            if (!T(t, j).IsPunct(','))
                return;
            j++;
        }
    }

    private static void ParsePythonFrom(List<ImportToken> t, int i, List<ImportReference> result)
    {
        var line = t[i].Line;
        var j = i + 1;
        var dots = new StringBuilder();
        while (T(t, j).IsPunct('.'))
        {
            dots.Append('.');
            j++;
        }
        var module = "";
        if (T(t, j).Kind == ImportTokenKind.Word && !T(t, j).IsWord("import") && !TryReadDotted(t, ref j, out module))
            return;
        if (!T(t, j).IsWord("import"))
            return;
        j++;
        if (T(t, j).IsPunct('('))
            j++;

        var prefix = dots.ToString() + module;
        if (T(t, j).IsPunct('*'))
        {
            if (prefix.Length > 0)
                result.Add(new ImportReference(prefix, null, ImportForm.Import, line, T(t, j).Line));
            return;
        }
        while (T(t, j).Kind == ImportTokenKind.Word)
        {
            var name = t[j].Text;
            j++;
            string? alias = null;
            if (T(t, j).IsWord("as") && T(t, j + 1).Kind == ImportTokenKind.Word)
            {
                alias = t[j + 1].Text;
                j += 2;
            }
            var specifier = module.Length == 0 ? prefix + name : prefix + "." + name;
            result.Add(new ImportReference(specifier, alias, ImportForm.Import, line, t[j - 1].Line));
            if (!T(t, j).IsPunct(','))
                return;
            j++;
        }
    }

    // ---- Java ----

    private static List<ImportReference> ParseJava(List<ImportToken> t)
    {
        var result = new List<ImportReference>();
        for (var i = 0; i < t.Count; i++)
        {
            if (!t[i].IsWord("import"))
                continue;
            var j = i + 1;
            var isStatic = false;
            if (T(t, j).IsWord("static"))
            {
                isStatic = true;
                j++;
            }
            if (T(t, j).Kind != ImportTokenKind.Word)
                continue;
            var sb = new StringBuilder(t[j].Text);
            j++;
            while (T(t, j).IsPunct('.'))
            {
                var part = T(t, j + 1);
                if (part.Kind == ImportTokenKind.Word)
                {
                    sb.Append('.').Append(part.Text);
                    j += 2;
                }
                else
                {
                    if (part.IsPunct('*'))
                        j += 2;
                    break;
                }
            }
            if (T(t, j).IsPunct(';'))
                result.Add(new ImportReference(sb.ToString(), null, isStatic ? ImportForm.ImportStatic : ImportForm.Import, t[i].Line, T(t, j).Line));
        }
        return result;
    }
}
