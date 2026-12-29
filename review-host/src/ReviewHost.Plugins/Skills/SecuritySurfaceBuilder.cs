// Security surface: one rating from Low to High for how much of what guards the system the change touches, with one line per signal. Display and outputs
// only: it never changes a finding or the gate.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.DependencyReview;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills;

/// <summary>What the security surface reads: the changed files and diff of the whole pull request, the findings and the checks that ran.</summary>
/// <param name="ChangedFiles">Every changed file of the pull request, <c>paths.exclude</c> not applied, so an excluded file still counts.</param>
/// <param name="UnifiedDiff">The whole unified diff, <c>paths.exclude</c> not applied.</param>
/// <param name="Findings">Every finding of the run, suppressed ones included.</param>
/// <param name="DependencyReviewRan">True when the dependency review check ran and finished; its findings then decide the new dependency signal.</param>
/// <param name="RepositoryPolicyPath">The repository-relative path of the repository policy file, or null when there is none inside the checkout.</param>
/// <param name="AiOn">True when AI review is on, for the AI reading of the callers and operators line.</param>
/// <param name="RepoRoot">The checkout, or null, for the callers and operators line (<see cref="CallerImpactInput.RepoRoot"/>).</param>
/// <param name="Limits">The analysis limits of the run, or null, for the callers and operators line (<see cref="CallerImpactInput.Limits"/>).</param>
/// <param name="HeadSha">The head commit of the pull request, or null, for the callers and operators line (<see cref="CallerImpactInput.HeadSha"/>).</param>
public sealed record SecuritySurfaceInput(
    IReadOnlyList<string> ChangedFiles,
    string? UnifiedDiff,
    IReadOnlyList<Finding> Findings,
    bool DependencyReviewRan,
    string? RepositoryPolicyPath = null,
    bool AiOn = false,
    string? RepoRoot = null,
    AnalysisLimits? Limits = null,
    string? HeadSha = null);

/// <summary>
/// Works out the security surface of a change from fixed path and line rules and from the findings EIP already computes. Each signal gives a level on its own:
/// <list type="bullet">
/// <item><b>sensitive-paths (Medium):</b> a changed source or config file whose path has a word about auth, crypto, secrets or permissions.</item>
/// <item><b>workflow-access (High or Medium):</b> an added or removed <c>permissions:</c>, <c>secrets:</c>, <c>${{ secrets.X }}</c> or <c>pull_request_target</c>
/// line in a workflow file, a deleted workflow file included; High when an added line grants write access, passes every secret (<c>secrets: inherit</c>) or adds the
/// <c>pull_request_target</c> trigger, which runs with the base repository's token and secrets.</item>
/// <item><b>network-or-process (Medium):</b> an added line of a source file, not a test, that makes a network call or starts a process.</item>
/// <item><b>new-dependency (Medium):</b> each dependency manifest or lockfile with added lines, together with each lockfile that an active change finding of the
/// dependency review lists added packages for, counted once per file.</item>
/// <item><b>ownership-or-policy (High):</b> a changed CODEOWNERS file, the repository policy file, or any file under <c>.github/eip/</c>.</item>
/// <item><b>unpinned-actions (Medium):</b> active unpinned action findings of the action pinning check.</item>
/// </list>
/// The rating is High when a signal is High or three or more signals fire, Medium when one or two fire, and Low when none does. Under it the
/// callers and operators line (<see cref="CallerImpactBuilder"/>) says whether people who call or run the code need to change anything; it never moves the rating.
/// </summary>
public static class SecuritySurfaceBuilder
{
    /// <summary>The number of signals that gives High on its own, whatever their levels.</summary>
    public const int HighSignalCount = 3;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    // Path words about auth, crypto, secrets or permissions, matched whole.
    private static readonly HashSet<string> SensitiveWords = new(StringComparer.Ordinal)
    {
        "token", "tokens", "jwt", "jwks", "session", "sessions", "login", "logout", "signin", "oidc", "saml", "sso", "mfa", "otp", "rbac", "acl", "acls",
        "iam", "keystore", "keyvault", "vault", "kms", "cert", "certs", "certificate", "certificates", "tls", "ssl", "passwd", "cipher", "hmac", "csrf", "cors"
    };

    // Path word prefixes about auth, crypto, secrets or permissions. "auth" also matches "author", which is left out below.
    private static readonly string[] SensitivePrefixes = ["auth", "oauth", "crypt", "encrypt", "decrypt", "secret", "credential", "password", "permission", "privilege"];

    private static readonly Regex PathWords = new(@"[A-Z]?[a-z]+|[A-Z]+(?![a-z])|[0-9]+", RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex PermissionLine = new(
        @"^\s*-?\s*(permissions|actions|attestations|checks|contents|deployments|discussions|id-token|issues|models|packages|pages|pull-requests|repository-projects|security-events|statuses)\s*:\s*(read|write|none|read-all|write-all|\{|$)",
        RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex SecretLine = new(@"^\s*-?\s*secrets\s*:|\$\{\{\s*secrets\.", RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex GrantsWide = new(@":\s*write(-all)?\b|\bsecrets\s*:\s*inherit\b", RegexOptions.CultureInvariant, MatchTimeout);

    // The pull_request_target trigger, in either form: "on: pull_request_target", "on: [push, pull_request_target]" or the key "pull_request_target:".
    private static readonly Regex PullRequestTarget = new(@"(?<![A-Za-z0-9_-])pull_request_target(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex NetworkCall = new(
        @"\bfetch\s*\(|\baxios(\.[a-z]+)?\s*\(|\bnew\s+(HttpClient|WebClient|TcpClient|UdpClient|Socket|WebSocket|XMLHttpRequest)\b|\.(GetAsync|PostAsync|PutAsync|PatchAsync|DeleteAsync|SendAsync|GetStringAsync|GetFromJsonAsync|PostAsJsonAsync)\s*\(|\brequests\.(get|post|put|patch|delete|head|request)\s*\(|\burlopen\s*\(|\bhttpx\.|\baiohttp\.|\bsocket\.socket\s*\(|\bhttps?\.(get|request)\s*\(|\bhttp\.(Get|Post|NewRequest)\b|\bnet\.Dial|\bHttpURLConnection\b|\bHttpRequest\.newBuilder\b|(^|[\s;|&(])(curl|wget)\s",
        RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly Regex ProcessStart = new(
        @"\bProcess\.Start\s*\(|\bnew\s+ProcessStartInfo\b|\bsubprocess\.(run|call|Popen|check_call|check_output)\s*\(|\bos\.(system|popen|exec[a-z]*|spawn[a-z]*)\s*\(|\bchild_process\b|\b(execSync|spawnSync|execFile|execFileSync)\s*\(|\bexec\.Command\s*\(|\bRuntime\.getRuntime\(\)\.exec\s*\(|\bnew\s+ProcessBuilder\b",
        RegexOptions.CultureInvariant, MatchTimeout);

    private static readonly HashSet<string> ManifestNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "pyproject.toml", "Pipfile", "go.mod", "Cargo.toml", "Gemfile", "pom.xml", "build.gradle", "build.gradle.kts", "composer.json",
        "Directory.Packages.props", "packages.config", "yarn.lock", "pnpm-lock.yaml", "go.sum", "Cargo.lock", "Gemfile.lock", "composer.lock"
    };

    private static readonly string[] CodeownersPaths = [".github/CODEOWNERS", "CODEOWNERS", "docs/CODEOWNERS"];

    private sealed record LineCounts(int WorkflowLines, int WideGrants, int NetworkLines, int ProcessLines, HashSet<string> FilesWithAddedLines);

    /// <summary>Builds the security surface of a change.</summary>
    public static SecuritySurfaceSummary Build(SecuritySurfaceInput input)
    {
        var files = input.ChangedFiles.Select(Normalise).Distinct(StringComparer.Ordinal).ToList();
        var counts = CountLines(input.UnifiedDiff);
        var signals = new List<SecuritySurfaceSignal>();

        var sensitive = files.Count(IsSensitivePath);
        if (sensitive > 0)
            signals.Add(Signal(SecuritySurfaceCodes.SensitivePaths, SecuritySurfaceLevel.Medium, sensitive,
                Count(sensitive, "changed file has", "changed files have") + " a path about auth, crypto, secrets or permissions."));

        if (counts.WorkflowLines > 0)
            signals.Add(WorkflowSignal(counts));

        if (counts.NetworkLines + counts.ProcessLines > 0)
            signals.Add(NetworkSignal(counts));

        if (DependencySignal(input, counts) is { } dependency)
            signals.Add(dependency);

        var owned = files.Count(f => IsOwnershipOrPolicyFile(f, input.RepositoryPolicyPath));
        if (owned > 0)
            signals.Add(Signal(SecuritySurfaceCodes.OwnershipOrPolicy, SecuritySurfaceLevel.High, owned,
                Count(owned, "CODEOWNERS or policy file changes", "CODEOWNERS or policy files change") + ", so who reviews or what EIP checks may change."));

        var unpinned = input.Findings.Count(f => !f.IsSuppressed && f.Rule == ActionPinningSkill.RuleName && f.Id == ActionPinningSkill.UnpinnedId);
        if (unpinned > 0)
            signals.Add(Signal(SecuritySurfaceCodes.UnpinnedActions, SecuritySurfaceLevel.Medium, unpinned,
                Count(unpinned, "action reference is", "action references are") + " not pinned to a full commit SHA."));

        return new SecuritySurfaceSummary
        {
            Level = Rate(signals).ToString(),
            Signals = signals.OrderByDescending(s => s.Level == nameof(SecuritySurfaceLevel.High)).ToList(),
            CallerImpact = CallerImpactBuilder.Build(new CallerImpactInput(input.ChangedFiles, input.UnifiedDiff, input.AiOn, input.RepoRoot, input.RepositoryPolicyPath, input.Limits, input.HeadSha))
        };
    }

    /// <summary>High when a signal is High or <see cref="HighSignalCount"/> or more fire, Medium when one or two fire, and Low when none does.</summary>
    internal static SecuritySurfaceLevel Rate(IReadOnlyList<SecuritySurfaceSignal> signals)
    {
        if (signals.Count == 0)
            return SecuritySurfaceLevel.Low;
        if (signals.Count >= HighSignalCount || signals.Any(s => s.Level == nameof(SecuritySurfaceLevel.High)))
            return SecuritySurfaceLevel.High;
        return SecuritySurfaceLevel.Medium;
    }

    private static SecuritySurfaceSignal WorkflowSignal(LineCounts counts)
    {
        var level = counts.WideGrants > 0 ? SecuritySurfaceLevel.High : SecuritySurfaceLevel.Medium;
        var text = Count(counts.WorkflowLines, "workflow line adds or removes", "workflow lines add or remove") + " `permissions:`, `secrets:` or `pull_request_target`";
        text += counts.WideGrants > 0
            ? string.Create(CultureInfo.InvariantCulture,
                $", and {Count(counts.WideGrants, "added line grants", "added lines grant")} write access, passes every secret or adds the `pull_request_target` trigger.")
            : ".";
        return Signal(SecuritySurfaceCodes.WorkflowAccess, level, counts.WorkflowLines, text);
    }

    private static SecuritySurfaceSignal NetworkSignal(LineCounts counts)
    {
        var parts = new List<string>();
        if (counts.NetworkLines > 0)
            parts.Add(Count(counts.NetworkLines, "added source line makes a network call", "added source lines make a network call"));
        if (counts.ProcessLines > 0)
            parts.Add(Count(counts.ProcessLines, "added source line starts a process", "added source lines start a process"));
        return Signal(SecuritySurfaceCodes.NetworkOrProcess, SecuritySurfaceLevel.Medium, counts.NetworkLines + counts.ProcessLines, string.Join(", and ", parts) + ".");
    }

    /// <summary>
    /// The new dependency signal: each dependency manifest or lockfile with added lines, together with each lockfile that an active change finding of the
    /// dependency review (when it ran) lists added packages for. A file counts once, whichever rule names it; a finding with no file counts on its own.
    /// </summary>
    private static SecuritySurfaceSignal? DependencySignal(SecuritySurfaceInput input, LineCounts counts)
    {
        var files = new HashSet<string>(counts.FilesWithAddedLines.Where(IsDependencyFile), StringComparer.Ordinal);
        var reviewed = input.DependencyReviewRan
            ? input.Findings.Where(f => !f.IsSuppressed && f.Rule == DependencyReviewSkill.RuleName && f.Id == DependencyReviewSkill.ChangesId
                && f.Message.Contains(" Added: ", StringComparison.Ordinal)).ToList()
            : [];
        var unnamed = 0;
        foreach (var finding in reviewed)
        {
            if (string.IsNullOrEmpty(finding.File))
                unnamed++;
            else
                files.Add(Normalise(finding.File));
        }
        var total = files.Count + unnamed;
        if (total == 0)
            return null;
        var text = Count(total, "dependency manifest or lockfile has", "dependency manifests or lockfiles have") + " added lines or added packages, so the change may add a dependency";
        text += reviewed.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $"; the dependency review lists added packages in {Count(reviewed.Count, "lockfile", "lockfiles")}.") : ".";
        return Signal(SecuritySurfaceCodes.NewDependency, SecuritySurfaceLevel.Medium, total, text);
    }

    /// <summary>Counts the workflow access lines, the added network and process lines and the files with added lines, in one pass over the diff.</summary>
    private static LineCounts CountLines(string? diff)
    {
        var counts = new LineCounts(0, 0, 0, 0, new HashSet<string>(StringComparer.Ordinal));
        if (string.IsNullOrEmpty(diff))
            return counts;
        var walker = new DiffLineWalker();
        var oldFile = "";
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var kind = walker.Read(line);
            if (kind == DiffLineKind.Other && line.StartsWith("diff --git ", StringComparison.Ordinal))
                oldFile = GitQuotedPath.GitHeaderPaths(line["diff --git ".Length..]).Old ?? "";
            // A deleted file has "+++ /dev/null", so the walker names no file; its removed lines belong to the old path of its "diff --git" line.
            var file = Normalise(walker.File.Length > 0 ? walker.File : oldFile);
            if (file.Length > 0 && kind != DiffLineKind.FileHeader && kind != DiffLineKind.HunkHeader)
                counts = CountLine(counts, file, walker.AddedCode(line), walker.RemovedCode(line));
            if (kind == DiffLineKind.NewSide)
                walker.Advance();
        }
        return counts;
    }

    private static LineCounts CountLine(LineCounts counts, string file, string? added, string? removed)
    {
        if (added != null)
            counts.FilesWithAddedLines.Add(file);
        if (ActionPinningSkill.IsWorkflowFile(file))
            return CountWorkflowLine(counts, added, removed);
        if (added == null || !IsReviewedSource(file) || IsComment(added))
            return counts;
        return counts with
        {
            NetworkLines = counts.NetworkLines + (SafeMatch(NetworkCall, added) ? 1 : 0),
            ProcessLines = counts.ProcessLines + (SafeMatch(ProcessStart, added) ? 1 : 0)
        };
    }

    private static LineCounts CountWorkflowLine(LineCounts counts, string? added, string? removed)
    {
        var code = added ?? removed;
        if (code == null || IsComment(code) || !(SafeMatch(PermissionLine, code) || SafeMatch(SecretLine, code) || SafeMatch(PullRequestTarget, code)))
            return counts;
        var wide = added != null && (SafeMatch(GrantsWide, added) || SafeMatch(PullRequestTarget, added));
        return counts with { WorkflowLines = counts.WorkflowLines + 1, WideGrants = counts.WideGrants + (wide ? 1 : 0) };
    }

    /// <summary>True for a source file that is not a test: network and process lines in tests and in data files do not count.</summary>
    private static bool IsReviewedSource(string file) =>
        ChangedFileClassifier.Classify(file) == ChangedFileKind.Source && !ReviewEffortEstimator.IsTest(file);

    private static bool IsComment(string code)
    {
        var trimmed = code.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('#') || trimmed.StartsWith("/*", StringComparison.Ordinal) || trimmed.StartsWith('*');
    }

    /// <summary>True for a source or config file (not documentation or a binary) whose path has a word about auth, crypto, secrets or permissions.</summary>
    internal static bool IsSensitivePath(string path)
    {
        var kind = ChangedFileClassifier.Classify(path);
        if (kind is ChangedFileKind.Documentation or ChangedFileKind.Binary)
            return false;
        foreach (Match word in SafeMatches(PathWords, path))
        {
            var w = word.Value.ToLowerInvariant();
            if (SensitiveWords.Contains(w) || SensitivePrefixes.Any(p => w.StartsWith(p, StringComparison.Ordinal) && !IsAuthorWord(w)))
                return true;
        }
        return false;
    }

    // "author", "authors" and "authored" start with "auth" but are not about auth; "authorise" and "authorize" are.
    private static bool IsAuthorWord(string word) =>
        word.StartsWith("author", StringComparison.Ordinal) && !word.StartsWith("authoriz", StringComparison.Ordinal) && !word.StartsWith("authoris", StringComparison.Ordinal);

    /// <summary>True for a CODEOWNERS file, the repository policy file, or any file under <c>.github/eip/</c>.</summary>
    internal static bool IsOwnershipOrPolicyFile(string path, string? repositoryPolicyPath) =>
        CodeownersPaths.Contains(path, StringComparer.Ordinal)
        || path.StartsWith(".github/eip/", StringComparison.Ordinal)
        || (!string.IsNullOrEmpty(repositoryPolicyPath) && string.Equals(path, Normalise(repositoryPolicyPath), StringComparison.Ordinal));

    /// <summary>True for a dependency manifest (<c>package.json</c>, <c>requirements*.txt</c>, a project file and the rest) or a lockfile the dependency review reads.</summary>
    internal static bool IsDependencyFile(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return ManifestNames.Contains(name)
            || name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            || DependencyLockfiles.KindOf(path) != null;
    }

    private static string Normalise(string path)
    {
        var p = path.Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p;
    }

    private static bool SafeMatch(Regex regex, string text)
    {
        try
        {
            return regex.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static IEnumerable<Match> SafeMatches(Regex regex, string text)
    {
        try
        {
            return regex.Matches(text).ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    private static SecuritySurfaceSignal Signal(string code, SecuritySurfaceLevel level, int count, string text) => new(code, level.ToString(), count, text);

    private static string Count(int n, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{n} {(n == 1 ? one : many)}");
}
