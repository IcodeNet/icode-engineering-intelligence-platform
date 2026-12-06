using ReviewHost.Core;

namespace ReviewHost.Plugins.Autofix;

/// <summary>
/// Reason codes of the AI fix proposal contract (<c>docs/design/ai-autofix.md</c>, Records). A finding is refused before any prompt is built with a
/// <c>not-eligible-*</c> code, a path code or <see cref="RedactionFailed"/>; a proposed patch is rejected with one of the other codes.
/// </summary>
public static class FixReasons
{
    public const string NotEligibleSecret = "not-eligible-secret";
    public const string NotEligibleBlocker = "not-eligible-blocker";
    public const string NotEligibleSecurity = "not-eligible-security";
    public const string NotEligibleIngested = "not-eligible-ingested";

    /// <summary>A finding of an AI plugin: only rule-based findings are eligible.</summary>
    public const string NotEligibleAi = "not-eligible-ai";

    public const string NotEligibleSuppressed = "not-eligible-suppressed";

    /// <summary>A finding without a file or a line.</summary>
    public const string NotEligibleNoLocation = "not-eligible-no-location";

    /// <summary>A finding that already carries a deterministic fix, which goes through suggestions instead.</summary>
    public const string NotEligibleHasFix = "not-eligible-has-fix";

    /// <summary>The code excerpt could not be redacted in the time budget, or redaction changed its line count, so nothing is sent.</summary>
    public const string RedactionFailed = "redaction-failed";

    /// <summary>The patch touches a file other than the finding's file, or adds, deletes or renames a file, or changes a mode.</summary>
    public const string FileNotInPr = "file-not-in-pr";

    public const string PathDenied = "path-denied";
    public const string CiFileDenied = "ci-file-denied";
    public const string Binary = "binary";
    public const string Symlink = "symlink";
    public const string CapExceeded = "cap-exceeded";
    public const string ApplyCheckFailed = "apply-check-failed";
    public const string PathOutsideCheckout = "path-outside-checkout";
    public const string RedactionMarker = "redaction-marker";

    /// <summary>The reply is not the strict JSON object, holds no patch for the finding, or the patch is not a well-formed unified diff that changes something.</summary>
    public const string NoPatch = "no-patch";

    public const string OutsideFindingRange = "outside-finding-range";

    /// <summary>
    /// An added line holds a control character other than tab (NUL, carriage return, escape, the C1 controls among them), a line terminator (C# reads U+0085,
    /// U+2028 and U+2029 as line terminators and JavaScript reads U+2028 and U+2029), a Hangul filler, or an invisible or bidirectional control character.
    /// </summary>
    public const string UnsafeCharacter = "unsafe-character";

    /// <summary>Another finding of the same run already has an accepted fix in the file; one fix per file per run.</summary>
    public const string OneFixPerFile = "one-fix-per-file";

    /// <summary>The requested finding id is not in the <c>findings.json</c> of the run.</summary>
    public const string FindingNotFound = "finding-not-found";

    /// <summary>The finding's file in the checkout is not a regular file or is over the size limit, so it is not read.</summary>
    public const string FileUnreadable = "file-unreadable";

    /// <summary><c>ai.maxCostPerRun</c> would be exceeded by the call for this finding, so it and every later call are not made.</summary>
    public const string CostCap = "cost-cap";

    /// <summary>The call for this finding failed or timed out; the detail is the <c>AiAuditReasons</c> code.</summary>
    public const string CallFailed = "call-failed";

    /// <summary>No call was made for this finding: AI is off, the policy's governance refused the provider, the client could not be set up, or the run's deadline had passed.</summary>
    public const string NotCalled = "not-called";
}

/// <summary>The limits of one fix run. The defaults are those of the design note: a window of 3 lines, 5 files and 100 lines per run, 40 lines per finding.</summary>
public sealed record FixLimits
{
    /// <summary>The widest <see cref="LineWindow"/> that is honoured.</summary>
    public const int MaxLineWindow = 10;

    private readonly int _lineWindow = 3;

    /// <summary>Lines either side of the finding's line that its patch may change; clamped to 0..<see cref="MaxLineWindow"/>.</summary>
    public int LineWindow { get => _lineWindow; init => _lineWindow = Math.Clamp(value, 0, MaxLineWindow); }

    public int MaxFiles { get; init; } = 5;
    public int MaxChangedLines { get; init; } = 100;
    public int MaxChangedLinesPerFinding { get; init; } = 40;

    /// <summary>Unchanged lines sent beyond the window on each side, as context for the model.</summary>
    public int ContextLines { get; init; } = 3;

    /// <summary>Globs of files that run in CI. Null keeps <see cref="FixPaths.BuiltInCiFiles"/>; an empty list turns the denial off.</summary>
    public IReadOnlyList<string>? CiFiles { get; init; }
}

/// <summary>The path rules of a fix: containment by spelling, denied paths and files that run in CI.</summary>
public static class FixPaths
{
    /// <summary>Files a build, test or CI step executes or reads as build logic, and test files (the fallback test patterns).</summary>
    public static readonly IReadOnlyList<string> BuiltInCiFiles =
    [
        "**/package.json", "**/Makefile", "**/*.mk", "**/*.csproj", "**/*.fsproj", "**/*.vbproj", "**/*.props", "**/*.targets",
        "**/Directory.Build.*", "**/Directory.Packages.props", "**/NuGet.config", "**/global.json", "**/*.sh", "**/*.ps1", "**/*.bat", "**/*.cmd",
        "**/conftest.py", "**/setup.py", "**/setup.cfg", "**/pyproject.toml", "**/tox.ini", "**/noxfile.py", "**/pytest.ini",
        "**/Dockerfile", "**/*.dockerfile", "**/docker-compose*.yml", "**/build.gradle*", "**/settings.gradle*", "**/pom.xml", "**/Rakefile",
        "**/Gemfile", "**/Taskfile.yml", "**/justfile",
        "**/*.config.js", "**/*.config.ts", "**/*.config.mjs", "**/*.config.cjs", "**/*.config.mts", "**/*.config.cts",
        ".husky/**", "**/scripts/**", "**/tools/**",
        "**/test/**", "**/tests/**", "**/*.test.*", "**/*.spec.*", "**/*_test.*"
    ];

    /// <summary>Lockfiles, which a fix never changes.</summary>
    public static readonly IReadOnlyList<string> Lockfiles =
    [
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "packages.lock.json", "poetry.lock", "Cargo.lock", "go.sum"
    ];

    /// <summary>
    /// CI pipeline definitions outside <c>.github/</c>. They are always denied, like workflows, so no <c>ai.autofix.ciFiles</c> list can release them:
    /// a pipeline file decides what CI runs with the repository's secrets.
    /// </summary>
    public static readonly IReadOnlyList<string> CiPipelineFiles = [".gitlab-ci.yml", ".gitlab-ci.yaml", "bitbucket-pipelines.yml", ".travis.yml", "Jenkinsfile"];

    /// <summary>True for a CI pipeline definition by name or folder, compared without regard to case in any folder: <see cref="CiPipelineFiles"/>,
    /// <c>Jenkinsfile.*</c>, <c>azure-pipelines*.yml</c> and <c>azure-pipelines*.yaml</c>, and anything under a <c>.circleci</c> folder.</summary>
    public static bool IsCiPipelineFile(string path)
    {
        var parts = path.Split('/');
        var name = parts[^1];
        return CiPipelineFiles.Contains(name, StringComparer.OrdinalIgnoreCase)
            || name.StartsWith("Jenkinsfile.", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("azure-pipelines", StringComparison.OrdinalIgnoreCase)
                && (name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)))
            || parts[..^1].Any(part => string.Equals(part, ".circleci", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The reason a fix may not change <paramref name="path"/>, or null when it may.</summary>
    public static string? Check(string path, FixLimits limits)
    {
        path = path.Trim();
        if (!IsContained(path))
            return FixReasons.PathOutsideCheckout;
        if (IsDenied(path))
            return FixReasons.PathDenied;
        if ((limits.CiFiles ?? BuiltInCiFiles).Any(glob => CustomRuleGlob.Matches(glob, path)))
            return FixReasons.CiFileDenied;
        return null;
    }

    /// <summary>True when the path is relative, uses <c>/</c>, has no empty, <c>.</c> or <c>..</c> component and no control character.</summary>
    public static bool IsContained(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith('/') || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl))
            return false;
        return path.Split('/').All(part => part.Length > 0 && part != "." && part != "..");
    }

    /// <summary>True for anything under <c>.github/</c> (workflows and the policy), a <c>CODEOWNERS</c> file, a lockfile and a CI pipeline definition (<see cref="IsCiPipelineFile"/>).</summary>
    public static bool IsDenied(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return path.StartsWith(".github/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "CODEOWNERS", StringComparison.OrdinalIgnoreCase)
            || Lockfiles.Contains(name, StringComparer.OrdinalIgnoreCase)
            || IsCiPipelineFile(path);
    }
}
