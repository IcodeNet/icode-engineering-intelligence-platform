using System.Text;
using ReviewHost.Core;

namespace ReviewHost;

/// <summary>
/// <c>ReviewHost --render-templates &lt;dir&gt;</c>: composes the policy layers with <see cref="PolicyComposer"/>, the code that a review run uses, reads the
/// <c>templates</c> section of the effective policy and writes the files that <see cref="TemplateRenderer"/> renders into <c>&lt;dir&gt;</c>, each at its path in
/// the repository. It makes no network call and reads no credential. The same policy always gives the same files, so <c>tools/rollout/onboard.sh</c> and the
/// controls issue can add them to a pull request that a person merges.
/// </summary>
public static class TemplateRenderCommand
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes the files and returns <see cref="PolicyCommands.ExitOk"/>, or <see cref="PolicyCommands.ExitRefused"/> when a policy layer is refused, an explicit policy
    /// file is missing, or a file cannot be written safely (a symbolic link on the way, or a directory where a file belongs).
    /// </summary>
    public static int Run(PolicyCommandArguments arguments, TextWriter output, TextWriter error, string currentDirectory, Func<string, string?> getVariable)
    {
        var cwd = Path.GetFullPath(currentDirectory);
        var repoRoot = NonBlank(getVariable("GITHUB_WORKSPACE")) ?? cwd;
        string policySetting;
        if (arguments.PolicyPath != null)
        {
            policySetting = Path.GetFullPath(arguments.PolicyPath, cwd);
            if (!File.Exists(policySetting))
            {
                error.WriteLine($"ReviewHost: the policy file was not found: {TextNormaliser.StripUnsafeCharacters(arguments.PolicyPath)}");
                return PolicyCommands.ExitRefused;
            }
        }
        else
        {
            policySetting = NonBlank(getVariable("EIP_POLICY_PATH")) ?? PolicyStarter.DefaultOutput;
        }
        var orgSetting = arguments.OrgPolicyPath != null ? Path.GetFullPath(arguments.OrgPolicyPath, cwd) : getVariable("EIP_ORG_POLICY_PATH");

        PolicyComposition? composition = null;
        try
        {
            composition = PolicyComposer.Compose(new PolicyCompositionRequest
            {
                RepoRoot = repoRoot,
                PolicyPath = policySetting,
                PolicySource = NonBlank(getVariable("EIP_POLICY_SOURCE")),
                AdvisoryRun = RepositoryPolicyGuard.ParseAdvisoryOnly(getVariable("EIP_ADVISORY_ONLY")),
                BasePolicyPath = NonBlank(getVariable("EIP_BASE_POLICY_PATH")),
                OverlaySetting = getVariable("EIP_POLICY_OVERLAY"),
                OrgPolicyPath = orgSetting,
                OrgPolicySource = getVariable("EIP_ORG_POLICY_SOURCE"),
                Log = _ => { }
            });
            if (composition.RepositoryPolicyNote != null || composition.OrgPolicyNote != null)
            {
                foreach (var note in new[] { composition.RepositoryPolicyNote, composition.OrgPolicyNote }.Where(n => n != null))
                    error.WriteLine($"ReviewHost: {note}");
                error.WriteLine("ReviewHost: no file was written, because a policy layer was refused");
                return PolicyCommands.ExitRefused;
            }

            var config = PolicyLoader.LoadTemplates(composition.EffectivePolicyPath);
            foreach (var violation in composition.OrgLockViolations)
                output.WriteLine($"Note: {OrgPolicyLayer.ViolationMessage(violation)}");
            foreach (var warning in config.Warnings)
                output.WriteLine($"Note: {warning}");
            return Write(config, Path.GetFullPath(arguments.TemplatesDirectory!, cwd), output, error);
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or InvalidCastException or PolicyYamlTooComplexException)
        {
            error.WriteLine("ReviewHost: a policy file could not be read as a YAML map; fix the file and run the command again");
            return PolicyCommands.ExitRefused;
        }
        finally
        {
            if (composition != null)
                PolicyExplainer.DeleteMergedFile(composition);
        }
    }

    /// <summary>Writes the rendered files under <paramref name="directory"/>. Every file is checked before the first one is written, so a refusal writes nothing.</summary>
    internal static int Write(TemplatesConfig config, string directory, TextWriter output, TextWriter error)
    {
        var files = TemplateRenderer.Render(config);
        if (config.PullRequest.Source == TemplateSource.RepoFile)
            output.WriteLine($"The pull request template is the repository's own file ({config.PullRequest.Path ?? "a refused path"}), because templates.pullRequest.source is repo-file; it is not written.");
        if (!config.IssueForms.Enabled)
            output.WriteLine("The issue forms are not written, because templates.issueForms.enabled is not true.");

        if (TemplatePaths.TargetProblem(files.Select(f => f.Path).ToList()) is { } placeProblem)
        {
            error.WriteLine($"ReviewHost: {TextNormaliser.StripUnsafeCharacters(placeProblem)}. No file was written.");
            return PolicyCommands.ExitRefused;
        }

        var targets = new List<(string Full, RenderedTemplateFile File)>();
        foreach (var file in files)
        {
            var full = Path.GetFullPath(Path.Combine(directory, file.Path));
            var problem = UnsafeTarget(directory, full);
            if (problem != null)
            {
                error.WriteLine($"ReviewHost: {TextNormaliser.StripUnsafeCharacters(file.Path)} is not written: {problem}. No file was written.");
                return PolicyCommands.ExitRefused;
            }
            targets.Add((full, file));
        }

        try
        {
            foreach (var (full, file) in targets)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, file.Content, Utf8NoBom);
                output.WriteLine($"Wrote {file.Path}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.WriteLine("ReviewHost: a file could not be written (the disk refused it or access was denied); the files listed above as written are complete, and the others were not written.");
            return PolicyCommands.ExitRefused;
        }
        if (targets.Count == 0)
            output.WriteLine("No file was written.");
        return PolicyCommands.ExitOk;
    }

    /// <summary>
    /// Why <paramref name="full"/> must not be written, or null. Every part of the path below <paramref name="directory"/> is checked from the top down: a
    /// symbolic link anywhere, a file where a folder is needed, or a folder where the file goes refuses it. A part that does not exist yet ends the check, because
    /// nothing can be below it.
    /// </summary>
    private static string? UnsafeTarget(string directory, string full)
    {
        var root = Path.GetFullPath(directory);
        if (!PathContainment.IsLexicallyInside(full, root) || string.Equals(full, root, StringComparison.Ordinal))
            return "the path leads outside the directory";
        if (File.Exists(root))
            return "the output directory is a file";
        var current = root;
        var parts = Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar);
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            var (problem, goOn) = PartProblem(current, i == parts.Length - 1);
            if (problem != null || !goOn)
                return problem;
        }
        return null;
    }

    /// <summary>The problem with one part of the target path, if any, and whether the parts below it still need checking (they do only below an existing folder).</summary>
    private static (string? Problem, bool GoOn) PartProblem(string part, bool last)
    {
        if (IsLink(part))
            return (last ? "a symbolic link has that name" : "a symbolic link is on the way", false);
        if (last)
            return (Directory.Exists(part) ? "a folder has that name" : null, false);
        if (File.Exists(part))
            return ("a file is in the way where a folder is needed", false);
        return (null, Directory.Exists(part));
    }

    /// <summary>True when <paramref name="path"/> is a symbolic link or reparse point; false when nothing is there. A path whose type cannot be read counts as a link, so the check fails closed.</summary>
    private static bool IsLink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget != null)
                return true;
            return (info.Exists || Directory.Exists(path)) && (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
