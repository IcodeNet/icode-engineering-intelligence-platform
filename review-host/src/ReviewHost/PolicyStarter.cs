using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;

namespace ReviewHost;

/// <summary>The starter policies that <c>ReviewHost --init-policy</c> writes.</summary>
public enum PolicyProfile
{
    /// <summary>Findings are reported and never fail the job or block a merge. AI review is off.</summary>
    Advisory,

    /// <summary>The gate fails the job at <c>Major</c> and above, and inline suppression markers in a pull request are ignored. AI review is off.</summary>
    Enforce
}

/// <summary>The outcome of <see cref="PolicyStarter.Write"/>: whether the file was written, where it is (or would be) and one line for the user.</summary>
public sealed record PolicyInitResult(bool Written, string Path, string Message);

/// <summary>
/// Writes a commented starter repository policy. The file is valid for the policy schema (no validator warning), each section carries a comment that says what it does and
/// where the documentation is, and the policy keys that need a decision are present as comments. The output path must stay inside the working directory and must not be, or lie under,
/// a symbolic link. An existing file is never overwritten unless the caller says so.
/// </summary>
public static class PolicyStarter
{
    /// <summary>The path written when none is given, relative to the working directory.</summary>
    public const string DefaultOutput = ".github/eip/policy.yml";

    private const string DocsBase = "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/";

    private const string Header = """
# yaml-language-server: $schema=https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/review-host/policy/policy.schema.json
#
# EIP repository policy, profile: @PROFILE@.
# Written by `ReviewHost --init-policy`. Keep the file at .github/eip/policy.yml.
#
# How this file combines with the EIP default policy:
#   - A section written here replaces the whole default section. A key left out of a written
#     section takes the default of the code that reads it, not the value in the default policy.
#   - A section left out uses the default section.
#   - With an organisation policy the layers merge key by key, and the organisation can lock keys.
#
# Print the effective policy and the layer that set each key with `ReviewHost --explain-policy`.
# Policy cookbook: @DOCS@docs/wiki/Policy-cookbook.md

schemaVersion: "1.0"

""";

    private const string AdvisoryGate = """
# Gate. Advisory: findings are reported on the pull request and never fail the job or block a merge.
# failThreshold is the lowest severity that fails the job when advisoryOnly is false: Info, Minor, Major or Blocker.
# The workflow input advisory-only must also be false before a merge can be blocked. See
# @DOCS@docs/wiki/Adoption-2-Enforce.md
gate:
  failThreshold: Blocker
  advisoryOnly: true
  pluginTimeoutSeconds: 30

""";

    private const string EnforceGate = """
# Gate. Enforce: the job fails when the worst active finding is Major or Blocker.
# newFindingsOnly: true limits the gate to findings that are not in a baseline. See
# @DOCS@docs/wiki/Policy-cookbook.md#advisory-versus-gating
# The workflow input advisory-only must be false too, and the EIP check must be a required check.
# Read this policy from the base branch (the workflow input policy-source: base, the default), so that
# a pull request cannot change its own gate. See @DOCS@docs/wiki/Adoption-2-Enforce.md
gate:
  failThreshold: Major
  advisoryOnly: false
  newFindingsOnly: false
  pluginTimeoutSeconds: 30

# Inline `eip-ignore` markers in a pull request can silence the findings of that pull request. They are
# ignored here, so only the suppressions in this file (which the pull request cannot change when the policy
# is read from the base branch) apply. Write the whole section, as shown.
inlineSuppressions:
  enabled: false

""";

    private const string AdvisoryInline = """
# Inline `eip-ignore` markers in changed files suppress findings (the default). Set enabled: false in an
# enforcing policy, so that a pull request cannot silence its own findings.
# inlineSuppressions:
#   enabled: false

""";

    private const string TestExpectationHeading = """
# Test expectation. On for the stacks named below: a changed source file of a stack without a changed test file of a stack is a Minor finding.
# Stacks: dotnet, node, python, java, go. Add watchPathPrefixes or testPathPrefixes to narrow the check to folders.
# @DOCS@docs/wiki/Policy-cookbook.md#test-expectations

""";

    private const string TestExpectationOff = """
# Test expectation. Off by default. When on, a change under a watched path without a change under a test path is a finding.
# Name the stacks of the repository (dotnet, node, python, java, go) and the check needs no path prefixes:
# a changed source file of a stack without a changed test file of a stack is the finding. Or run
# `ReviewHost --init-policy --stack dotnet,python` to write this section.
# @DOCS@docs/wiki/Policy-cookbook.md#test-expectations
# testExpectation:
#   enabled: true
#   stacks: [dotnet]
""";

    private const string TestExpectationPlaceholder = "@TESTEXPECTATION@";

    private const string Body = """
# Paths that no check analyses. Not set here, so the default list applies: node_modules, dist, vendor and
# generated folders, lock files, snapshots and minified scripts. A list written here replaces the default
# list, and [] excludes nothing. The secret scan and ingested scanner results still read excluded files.
# @DOCS@docs/wiki/Policy-cookbook.md#exclude-paths
# paths:
#   exclude:
#     - "**/node_modules/**"
#     - "**/dist/**"
#     - "**/vendor/**"
#     - "**/generated/**"
#     - "**/*.lock"
#     - "**/package-lock.json"
#     - "**/pnpm-lock.yaml"
#     - "**/*.snap"
#     - "**/*.min.js"

# Secret scan. Not set here, so the default patterns apply (cloud keys, tokens and private keys) and a match is a
# Blocker finding. A secretScan section written here needs its own patterns list.
# @DOCS@docs/wiki/Policy-cookbook.md#secret-scan

# Architecture boundaries. A file under fromPrefix must not reference toPrefix. matchMode: imports checks
# import statements on added lines (C#, TypeScript, JavaScript, Python and Java). Replace the paths.
# @DOCS@docs/wiki/Policy-cookbook.md#architecture-boundaries
# architecture:
#   matchMode: imports
#   forbiddenDependencies:
#     - { fromPrefix: "src/web", toPrefix: "src/data" }

@TESTEXPECTATION@

# AI review. Off. It is advisory and never gates a merge. To turn it on, set enabled: true, choose a provider
# and a model, and give the workflow the provider key as a secret: keys come from environment variables and
# never from this file. @DOCS@docs/ai-providers.md
ai:
  enabled: false

# More sections: suppressions with an expiry, custom rules, per-plugin settings, scanner ingest and PR risk
# thresholds. @DOCS@docs/wiki/Policy-cookbook.md
""";

    /// <summary>The starter policy text for <paramref name="profile"/>, with <c>\n</c> line endings and a final newline.</summary>
    public static string Render(PolicyProfile profile) => Render(profile, null);

    /// <summary>
    /// The starter policy text for <paramref name="profile"/>. With <paramref name="stacks"/> (names from <see cref="TestExpectationStacks"/>) the test expectation section is written
    /// with <c>enabled: true</c> and <c>stacks</c>; without, it is written as a comment.
    /// </summary>
    public static string Render(PolicyProfile profile, IReadOnlyList<string>? stacks)
    {
        var advisory = profile == PolicyProfile.Advisory;
        var text = string.Join("\n", advisory ? new[] { Header, AdvisoryGate, AdvisoryInline, Body } : new[] { Header, EnforceGate, Body });
        var selected = TestExpectationStacks.Resolve(stacks ?? Array.Empty<string>(), out _);
        var testExpectation = TestExpectationOff;
        if (selected.Count > 0)
            testExpectation = TestExpectationHeading + "testExpectation:\n  enabled: true\n  stacks: [" + string.Join(", ", selected.Select(stack => stack.Name)) + "]";
        text = text.Replace(TestExpectationPlaceholder, testExpectation.TrimEnd('\n'), StringComparison.Ordinal);

        return text
            .Replace("@PROFILE@", advisory ? "advisory" : "enforce", StringComparison.Ordinal)
            .Replace("@DOCS@", DocsBase, StringComparison.Ordinal)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            + "\n";
    }

    /// <summary>
    /// Writes the starter policy to <paramref name="output"/> (the default is <see cref="DefaultOutput"/>), relative to <paramref name="currentDirectory"/>. The result says why a write was refused:
    /// the path is outside the current directory (including <c>..</c> segments and absolute paths elsewhere), is or lies under a symbolic link, is a directory, or names an existing file while
    /// <paramref name="force"/> is false. Missing directories are created. It never follows a link and never throws for a path or an I/O problem.
    /// </summary>
    public static PolicyInitResult Write(string currentDirectory, PolicyProfile profile, string? output, bool force, IReadOnlyList<string>? stacks = null)
    {
        var shown = string.IsNullOrWhiteSpace(output) ? DefaultOutput : output.Trim();
        try
        {
            var cwd = Path.GetFullPath(currentDirectory);
            var full = Path.GetFullPath(Path.Combine(cwd, shown));
            var relative = Path.GetRelativePath(cwd, full);
            if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
                return Refused(shown, "the output path must be a file inside the current directory");

            switch (SafeFileReader.Check(cwd, relative, out _, long.MaxValue))
            {
                case SafeReadStatus.OutsideRepository:
                    return Refused(shown, "the output path must be a file inside the current directory");
                case SafeReadStatus.SymbolicLink:
                    return Refused(shown, "the output path is, or lies under, a symbolic link");
                case SafeReadStatus.NotRegularFile:
                    return Refused(shown, "the output path is a directory or not a regular file");
                case SafeReadStatus.Missing:
                    break;
                default:
                    if (!force)
                        return Refused(shown, "the file exists; pass --force to overwrite it");
                    break;
            }

            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using (var stream = new FileStream(full, force ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(Render(profile, stacks));

            return new PolicyInitResult(true, shown, $"Wrote the {(profile == PolicyProfile.Advisory ? "advisory" : "enforce")} starter policy to {shown}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Refused(shown, ex is IOException && !force ? "the file could not be created (it may already exist)" : "the file could not be written");
        }
    }

    private static PolicyInitResult Refused(string shown, string reason) =>
        new(false, shown, $"Nothing written: {reason}: {PolicyLoader.SanitiseForMessage(shown)}");
}
