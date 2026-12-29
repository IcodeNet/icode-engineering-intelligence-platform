// Callers and operators: one line under the security surface rating that says whether people who call or run the code need to change anything. Display
// and outputs only: it never changes a finding or the gate.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills.Dimensions;

namespace ReviewHost.Skills;

/// <summary>What the callers and operators line reads.</summary>
/// <param name="ChangedFiles">Every changed file of the pull request, <c>paths.exclude</c> not applied.</param>
/// <param name="UnifiedDiff">The whole unified diff, <c>paths.exclude</c> not applied.</param>
/// <param name="AiOn">True when AI review is on; the AI reading then says that the AI review does not read this line.</param>
/// <param name="RepoRoot">The checkout, or null: an action, workflow, policy or source file is read from it at head (at most <see cref="CallerImpactBuilder.MaxFilesRead"/> files) to place a hunk in its YAML section and to see whether a file still reads an environment variable.</param>
/// <param name="RepositoryPolicyPath">The repository-relative path of the repository policy file, or null.</param>
/// <param name="Limits">The analysis limits of the run, or null: the matches that ran past their time limit are recorded there in one entry (area <see cref="CallerImpactBuilder.LimitArea"/>).</param>
/// <param name="HeadSha">The head commit of the pull request (<c>EIP_HEAD_SHA</c>), or null. The string state of a source file is carried from line to line only for
/// the file as it is at this commit, read with <c>git cat-file blob</c> in the checkout, because the checkout itself can be a test merge with the target branch.</param>
public sealed record CallerImpactInput(
    IReadOnlyList<string> ChangedFiles,
    string? UnifiedDiff,
    bool AiOn,
    string? RepoRoot = null,
    string? RepositoryPolicyPath = null,
    AnalysisLimits? Limits = null,
    string? HeadSha = null);

/// <summary>
/// Matches the patterns of one callers and operators run. A pattern that runs past its time limit counts as no match and is counted in
/// <see cref="Count"/>, which <see cref="CallerImpactBuilder"/> records in one Analysis limits entry.
/// </summary>
internal sealed class CallerImpactTimeouts
{
    private int _count;

    /// <summary>One shared counter for the matches that no run records, such as the path rules called on their own.</summary>
    public static CallerImpactTimeouts Uncounted { get; } = new();

    /// <summary>How many matches ran past their time limit.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>The match, or null when the pattern does not match or runs past its time limit.</summary>
    public Match? Match(Regex regex, string text)
    {
        try
        {
            var match = regex.Match(text);
            return match.Success ? match : null;
        }
        catch (RegexMatchTimeoutException)
        {
            Interlocked.Increment(ref _count);
            return null;
        }
    }

    /// <summary>Every match, or none when the pattern runs past its time limit.</summary>
    public List<Match> Matches(Regex regex, string text)
    {
        try
        {
            return regex.Matches(text).ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            Interlocked.Increment(ref _count);
            return [];
        }
    }
}

/// <summary>
/// Works out whether callers and operators need to change anything, from the changed file list and the diff, with fixed rules and a fixed phrase per kind
/// of change. Test files (<see cref="InterfaceChangeRiskAnalyzer.IsTestFile"/>) and documentation never count. The kinds, in order:
/// <list type="bullet">
/// <item><b>public-signature:</b> added lines that change a public interface or signature, the interface change count of PR risk.</item>
/// <item><b>action-required-input, action-input-becomes-required, action-removed-input-or-output:</b> inputs and outputs of <c>action.yml</c> and of
/// reusable workflows (<c>on.workflow_call</c>): a new input with <c>required: true</c>, an input that gets <c>required: true</c>, and an input or output
/// name that is removed and not added back. A new optional input or a new output needs no change.</item>
/// <item><b>policy-key:</b> a key of a policy file or a JSON Schema file that is removed and not added back (a renamed key counts here); keys under a
/// removed key count once.</item>
/// <item><b>new-environment-variable, removed-environment-variable:</b> an environment variable name that the changed code starts or stops reading.</item>
/// <item><b>configuration, deployment, database-migration:</b> changed configuration files, deployment files and database migrations.</item>
/// </list>
/// </summary>
public static class CallerImpactBuilder
{
    /// <summary>Most files that are read from the checkout in one run, so a large change stays bounded; past it a hunk is placed from its header alone.</summary>
    public const int MaxFilesRead = 50;

    /// <summary>The area of the Analysis limits entry that counts the matches that ran past their time limit.</summary>
    public const string LimitArea = "Report.CallerImpact";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex FlywayName = new(@"^[VU]\d+(?:[._]\d+)*__.+\.sql$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);

    private static readonly HashSet<string> MigrationFolders = new(StringComparer.OrdinalIgnoreCase) { "migrations", "migration", "migrate" };

    private static readonly HashSet<string> DeploymentFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "deploy", "deployment", "deployments", "k8s", "kubernetes", "helm", "charts", "infra", "infrastructure", "terraform"
    };

    private static readonly HashSet<string> DeploymentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dockerfile", "Containerfile", "Chart.yaml", "kustomization.yaml", "kustomization.yml", "Procfile", "serverless.yml", "serverless.yaml",
        "app.yaml", "fly.toml", "vercel.json", "netlify.toml", "render.yaml", "skaffold.yaml", "azure.yaml", "azuredeploy.json"
    };

    private static readonly string[] DeploymentExtensions = [".tf", ".tfvars", ".bicep", ".bicepparam", ".dockerfile"];

    private static readonly HashSet<string> ConfigurationFolders = new(StringComparer.OrdinalIgnoreCase) { "config", "configs", "configuration", "settings" };

    private static readonly string[] ConfigurationExtensions = [".config", ".ini", ".cfg", ".conf", ".properties"];

    private static readonly string[] ExampleEnvironmentNames = [".env.example", ".env.sample", ".env.template", ".env.dist"];

    /// <summary>Builds the callers and operators line of a change.</summary>
    public static CallerImpactSummary Build(CallerImpactInput input)
    {
        var files = input.ChangedFiles.Select(Normalise).Distinct(StringComparer.Ordinal).Where(f => !IsExcluded(f)).ToList();
        var rules = new CallerImpactFileRules(input.RepoRoot, input.RepositoryPolicyPath, input.HeadSha);
        var scan = CallerImpactDiffScan.Run(input.UnifiedDiff, rules);
        var timeouts = rules.Timeouts;
        var changes = new List<CallerImpactChange>();
        Add(changes, CallerImpactCodes.PublicSignature, Signatures(input), "changed public interface or signature", "changed public interfaces or signatures");
        Add(changes, CallerImpactCodes.RequiredInput, scan.RequiredInputs, "new required input of an action or reusable workflow", "new required inputs of an action or reusable workflow");
        Add(changes, CallerImpactCodes.InputBecomesRequired, scan.InputsBecomeRequired, "input of an action or reusable workflow that becomes required", "inputs of an action or reusable workflow that become required");
        Add(changes, CallerImpactCodes.RemovedInputOrOutput, scan.RemovedInputsOrOutputs, "removed or renamed input or output of an action or reusable workflow", "removed or renamed inputs or outputs of an action or reusable workflow");
        Add(changes, CallerImpactCodes.PolicyKey, scan.RemovedPolicyKeys, "removed or renamed key of a policy file or schema", "removed or renamed keys of a policy file or schema");
        Add(changes, CallerImpactCodes.NewEnvironmentVariable, scan.NewEnvironmentVariables, "environment variable that the changed code starts to read", "environment variables that the changed code starts to read");
        Add(changes, CallerImpactCodes.RemovedEnvironmentVariable, scan.RemovedEnvironmentVariables, "environment variable that the changed code stops reading", "environment variables that the changed code stops reading");
        Add(changes, CallerImpactCodes.Configuration, files.Count(f => IsConfigurationFile(f, timeouts)), "changed configuration file", "changed configuration files");
        Add(changes, CallerImpactCodes.Deployment, files.Count(f => IsDeploymentFile(f, timeouts)), "changed deployment file", "changed deployment files");
        Add(changes, CallerImpactCodes.DatabaseMigration, files.Count(f => IsMigrationFile(f, timeouts)), "database migration", "database migrations");
        if (input.Limits != null)
            RecordTimeouts(timeouts.Count, input.Limits);
        return new CallerImpactSummary { Changes = changes, AiReading = input.AiOn ? CallerImpactMarkdown.AiNotBuilt : CallerImpactMarkdown.AiOff };
    }

    // The interface change count of PR risk over the whole diff; with a checkout, a Python name that the file's __all__ leaves out does not count.
    private static int Signatures(CallerImpactInput input)
    {
        var changes = InterfaceChangeRiskAnalyzer.FindInterfaceChanges(input.UnifiedDiff);
        return string.IsNullOrEmpty(input.RepoRoot) ? changes.Count : InterfaceChangeRiskAnalyzer.RespectAll(input.RepoRoot, changes).Count;
    }

    /// <summary>One Analysis limits entry for the matches that ran past their time limit; the detail never names a line's text, a key or a file.</summary>
    internal static void RecordTimeouts(int timeouts, AnalysisLimits limits)
    {
        if (timeouts == 0)
            return;
        limits.Record(
            LimitArea,
            AnalysisLimitKinds.Timeout,
            $"A callers and operators pattern ran past its time limit {timeouts} time(s) and was skipped there, so the callers and operators line may miss a change or count one too many.",
            timeouts);
    }

    private static void Add(List<CallerImpactChange> changes, string code, int count, string one, string many)
    {
        if (count > 0)
            changes.Add(new CallerImpactChange(code, count, string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}")));
    }

    /// <summary>True for a test file or a documentation file: neither changes what callers or operators do.</summary>
    internal static bool IsExcluded(string path) =>
        InterfaceChangeRiskAnalyzer.IsTestFile(path) || ChangedFileClassifier.Classify(path) is ChangedFileKind.Documentation or ChangedFileKind.Binary;

    /// <summary>True for <c>action.yml</c> or <c>action.yaml</c> in any folder.</summary>
    internal static bool IsActionFile(string path)
    {
        var name = FileName(path);
        return name.Equals("action.yml", StringComparison.OrdinalIgnoreCase) || name.Equals("action.yaml", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for a JSON Schema file (<c>*.schema.json</c>).</summary>
    internal static bool IsSchemaFile(string path) => path.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a YAML policy file: the repository policy file, a YAML file under <c>.github/eip/</c>, or a file named <c>policy.yml</c>, <c>*-policy.yml</c> or <c>*.policy.yml</c> (or <c>.yaml</c>).</summary>
    internal static bool IsPolicyFile(string path, string? repositoryPolicyPath)
    {
        if (!IsYaml(path))
            return false;
        if (!string.IsNullOrEmpty(repositoryPolicyPath) && string.Equals(path, Normalise(repositoryPolicyPath), StringComparison.Ordinal))
            return true;
        var stem = Path.GetFileNameWithoutExtension(FileName(path));
        return path.StartsWith(".github/eip/", StringComparison.Ordinal)
            || stem.Equals("policy", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("-policy", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith(".policy", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for an example environment file, such as <c>.env.example</c>, whose keys name the variables an operator sets.</summary>
    internal static bool IsExampleEnvironmentFile(string path) =>
        ExampleEnvironmentNames.Contains(FileName(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True for a database migration: a file under a <c>migrations</c>, <c>migration</c> or <c>migrate</c> folder (an Entity Framework designer or model
    /// snapshot file left out, so a migration counts once), a file under <c>alembic/versions/</c>, a Flyway script (<c>V1__init.sql</c>) or an
    /// <c>.up.sql</c> or <c>.down.sql</c> script.
    /// </summary>
    internal static bool IsMigrationFile(string path, CallerImpactTimeouts? timeouts = null)
    {
        var name = FileName(path);
        if (name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
            return false;
        if (Folders(path).Any(MigrationFolders.Contains) || path.Contains("alembic/versions/", StringComparison.OrdinalIgnoreCase))
            return true;
        return (timeouts ?? CallerImpactTimeouts.Uncounted).Match(FlywayName, name) != null
            || name.EndsWith(".up.sql", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".down.sql", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True for a deployment file: a Dockerfile or Containerfile (with any suffix), a Compose file, a Helm chart, a Kustomize, Terraform or Bicep file, a
    /// platform file such as <c>Procfile</c> or <c>fly.toml</c>, or a file under a deployment folder (<c>deploy/</c>, <c>k8s/</c>, <c>helm/</c>,
    /// <c>infra/</c> and the rest). Files under <c>.github/</c> and database migrations are not deployment files.
    /// </summary>
    internal static bool IsDeploymentFile(string path, CallerImpactTimeouts? timeouts = null)
    {
        if (path.StartsWith(".github/", StringComparison.Ordinal) || IsMigrationFile(path, timeouts))
            return false;
        var name = FileName(path);
        return DeploymentNames.Contains(name)
            || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
            || IsComposeFile(name)
            || DeploymentExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            || Folders(path).Any(DeploymentFolders.Contains);
    }

    /// <summary>
    /// True for a configuration file: <c>appsettings*.json</c>, <c>application*</c> and <c>settings*</c> data files, an example environment file,
    /// <c>*.config</c>, <c>*.ini</c>, <c>*.cfg</c>, <c>*.conf</c> and <c>*.properties</c> files, and data files under a <c>config</c> or
    /// <c>settings</c> folder. Files under <c>.github/</c>, action files, policy and schema files, dependency manifests, deployment files and
    /// database migrations are not counted here.
    /// </summary>
    internal static bool IsConfigurationFile(string path, CallerImpactTimeouts? timeouts = null)
    {
        if (path.StartsWith(".github/", StringComparison.Ordinal) || IsActionFile(path) || IsSchemaFile(path) || IsPolicyFile(path, null)
            || SecuritySurfaceBuilder.IsDependencyFile(path) || IsDeploymentFile(path, timeouts) || IsMigrationFile(path, timeouts))
            return false;
        var name = FileName(path);
        if (IsExampleEnvironmentFile(path) || ConfigurationExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (ChangedFileClassifier.Classify(path) != ChangedFileKind.Config)
            return false;
        return name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("application", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("settings", StringComparison.OrdinalIgnoreCase)
            || Folders(path).Any(ConfigurationFolders.Contains);
    }

    private static bool IsComposeFile(string name) =>
        IsYaml(name) && (name.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase) || name.StartsWith("compose.", StringComparison.OrdinalIgnoreCase));

    internal static bool IsYaml(string path) =>
        path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase);

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static IEnumerable<string> Folders(string path) => path.Split('/').SkipLast(1);

    internal static string Normalise(string path)
    {
        var p = path.Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        return p;
    }
}
