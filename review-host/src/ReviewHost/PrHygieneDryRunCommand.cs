using System.Text;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost;

/// <summary>
/// <c>ReviewHost --dry-run-pr-hygiene &lt;rule.yml&gt; --title-file &lt;file&gt; --body-file &lt;file&gt;</c>: tries the <c>prHygiene</c> rules of a policy file on a pull request
/// title and description that a person saved in two text files, so that a rule can be tested before it is committed.
/// <para>
/// The checks are the real ones: <see cref="PrHygieneSkill.Evaluate"/> runs on a <see cref="ReviewContext"/> that holds the two texts, and the table is built by
/// <see cref="PreMergeChecksBuilder.Build"/> with the gate of the rule file. The description is cut and normalised by the same code as in a run, so the findings are the
/// ones that a review run reports for the same text. The command makes no network call, runs no git command, reads no credential and writes only to the output and error
/// streams; the rule file is not changed.
/// </para>
/// <para>
/// What a dry run cannot decide is reported as "not run" with the reason, never guessed: the linked issue state (the GitHub API), the comparison of the changed files with the
/// declared scope (git), the areas that only a linked issue declares (the GitHub API), the sections of the repository's own pull request template (the base commit, read with git)
/// and the docstring coverage of the changed functions (the diff, from git).
/// </para>
/// </summary>
public static class PrHygieneDryRunCommand
{
    /// <summary>The largest title, description or rule file the command reads, in bytes (256 KB). A real description is at most 65,536 characters, which fits.</summary>
    public const long MaxTextFileBytes = 256 * 1024;

    /// <summary>The most characters of the title that are judged (1,024), as the rerun step of the review workflow cuts it; a pull request title on GitHub is shorter.</summary>
    public const int MaxTitleCharacters = 1024;

    /// <summary>The most characters of the description that are judged (8,192): the review workflow and the composite action cut the description to this length before the Review Host reads it.</summary>
    public const int MaxDescriptionCharacters = PrHygieneLimits.MaxDescriptionChars;

    /// <summary>The "Why" of the linked issue row when a closing reference was found: reading an issue needs the GitHub API.</summary>
    public const string LinkedIssueNotRunWhy = "A dry run reads no issue, because that needs the GitHub API.";

    /// <summary>The "Why" of the scope row when the declared areas are known to the policy: the changed files come from git.</summary>
    public const string ScopeFilesNotRunWhy = "A dry run has no list of changed files, because that needs git, so it could not compare them with the declared areas.";

    /// <summary>The "Why" of the scope row when the description declares no area, but a linked issue may.</summary>
    public const string ScopeIssueNotRunWhy = "The areas may be declared in a linked issue, which a dry run cannot read because that needs the GitHub API.";

    /// <summary>The "Why" of the docstrings row: the changed functions come from the diff, which needs git.</summary>
    public const string DocstringsNotRunWhy = "A dry run has no diff, because that needs git, so it could not find the changed functions and their doc comments.";

    /// <summary>The sentence added to the description row when the repository's own pull request template was not read.</summary>
    public const string TemplateNotRunWhy = "The sections of the repository's own pull request template were not checked, because that file is read at the base commit with git.";

    /// <summary>The result of one dry run.</summary>
    /// <param name="Config">The <c>prHygiene</c> section of the rule file.</param>
    /// <param name="Gate">The gate that decided "fail" and "warning": the <c>gate</c> section of the rule file with <c>advisoryOnly</c> set to false.</param>
    /// <param name="Findings">Every finding of the PrHygiene check, the configuration notes included.</param>
    /// <param name="Checks">The rows of the "Pre-merge checks" table, one per rule that is on, "not run" where the rule could not be decided offline.</param>
    /// <param name="NotRun">One sentence for each part that could not run offline, with its reason.</param>
    /// <param name="Limits">Other limits of the analysis that the check recorded, one sentence each.</param>
    internal sealed record DryRunResult(
        PrHygieneConfig Config,
        GateConfig Gate,
        IReadOnlyList<Finding> Findings,
        PreMergeCheckList Checks,
        IReadOnlyList<string> NotRun,
        IReadOnlyList<string> Limits)
    {
        /// <summary>True when at least one row fails, which means a review run that gates would block the merge.</summary>
        public bool AnyFail => Checks.Checks.Any(c => c.Result == PreMergeCheckResult.Fail);
    }

    /// <summary>Runs the command. Returns <see cref="PolicyCommands.ExitOk"/>, <see cref="PolicyCommands.ExitRefused"/> or <see cref="PolicyCommands.ExitWouldBlock"/>.</summary>
    public static int Run(PolicyCommandArguments arguments, TextWriter output, TextWriter error, string currentDirectory)
    {
        var cwd = Path.GetFullPath(currentDirectory);
        var ruleText = ReadInput(arguments.RuleFile!, "the rule file", RepositoryPolicyGuard.MaxBytes, cwd, error, out var rulePath, out var ruleYaml);
        if (!ruleText)
            return PolicyCommands.ExitRefused;
        if (!ReadInput(arguments.TitleFile!, "the title file", MaxTextFileBytes, cwd, error, out _, out var titleText)
            || !ReadInput(arguments.BodyFile!, "the description file", MaxTextFileBytes, cwd, error, out _, out var bodyText))
            return PolicyCommands.ExitRefused;

        if (PolicyYamlBudget.IsTooComplex(ruleYaml))
        {
            error.WriteLine($"ReviewHost: the rule file is refused: {PolicyYamlBudget.Reason}");
            return PolicyCommands.ExitRefused;
        }

        var notes = new List<string>();
        var title = titleText.TrimEnd('\r', '\n');
        if (title.IndexOfAny(new[] { '\r', '\n' }) >= 0)
        {
            error.WriteLine("ReviewHost: the title file holds more than one line; a pull request title is one line. Nothing was checked.");
            return PolicyCommands.ExitRefused;
        }
        if (string.IsNullOrWhiteSpace(title))
        {
            error.WriteLine("ReviewHost: the title file is empty, and a pull request always has a title. Nothing was checked.");
            return PolicyCommands.ExitRefused;
        }
        if (title.Length > MaxTitleCharacters)
        {
            title = Cut(title, MaxTitleCharacters);
            notes.Add($"The title was cut to its first {MaxTitleCharacters:N0} characters, as the review workflow cuts a title it reads again.");
        }
        var body = bodyText;
        if (body.Length > MaxDescriptionCharacters)
        {
            body = Cut(body, MaxDescriptionCharacters);
            notes.Add($"The description was cut to its first {MaxDescriptionCharacters:N0} characters, as the review workflow cuts it before the Review Host reads it.");
        }

        DryRunResult? result;
        try
        {
            result = Evaluate(rulePath, title, body, cwd);
        }
        catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or InvalidCastException or PolicyYamlTooComplexException)
        {
            error.WriteLine("ReviewHost: the rule file could not be read as a YAML map; fix the file and run the command again");
            return PolicyCommands.ExitRefused;
        }
        if (result == null)
        {
            error.WriteLine("ReviewHost: the rule file turns on no prHygiene rule, so there is nothing to try. A rule is on when its mode is warning or error, or, without a mode, when its enabled key is true.");
            return PolicyCommands.ExitRefused;
        }

        Print(result, arguments, notes, output);
        return result.AnyFail ? PolicyCommands.ExitWouldBlock : PolicyCommands.ExitOk;
    }

    /// <summary>
    /// Runs the PrHygiene check on <paramref name="title"/> and <paramref name="body"/> with the rules of the file at <paramref name="rulePath"/>, and builds the rows of the
    /// table. Returns null when the file turns no rule on. The linked issues are the references of the text with no issue read, which is what a run without a token holds, so
    /// the check never decides on an issue it did not read.
    /// </summary>
    internal static DryRunResult? Evaluate(string rulePath, string title, string body, string currentDirectory)
    {
        var config = PolicyLoader.LoadPrHygiene(rulePath);
        if (!config.AnyEnabled)
            return null;

        // A gating run decides "fail": the rule file's own advisoryOnly is set aside so that the table shows what the rule does when a repository gates on it.
        var gate = PolicyLoader.LoadGate(rulePath) with { AdvisoryOnly = false };
        var limits = new AnalysisLimits();
        var lookup = LinkedIssueLookupRunner.Unread(title, body);
        var context = new ReviewContext
        {
            RepoRoot = currentDirectory,
            PolicyPath = rulePath,
            PrTitle = title,
            PrBody = body,
            BaseSha = null,
            Limits = limits,
            LinkedIssues = lookup
        };
        var findings = new PrHygieneSkill().Evaluate(context)
            .Select(f => f.SourcePlugin == null ? f with { SourcePlugin = PrHygieneSkill.PluginName } : f)
            .ToList();

        var notRun = new List<string>();
        var templates = PolicyLoader.LoadTemplates(rulePath);

        // Scope: the declared names come from the description, and from the linked issues, which a dry run cannot read. A pull request that declares nothing in its
        // description may declare its areas in an issue, so the "declares no scope" finding is not raised.
        PrScopeDeclaration? declaration = config.Scope.Enabled
            ? PrScopeCheck.Declare(config.Scope, templates, PrHygieneSkill.NormaliseBody(body), lookup)
            : null;
        var scopeMayBeInIssue = declaration is { State: PrScopeState.NoneDeclared } && config.Scope.UseLinkedIssue && lookup.TotalReferences > 0;
        if (scopeMayBeInIssue)
            findings.RemoveAll(f => f.Id == PrHygieneScopeIds.MissingId);

        // The repository's own pull request template is read at the base commit with git; a dry run has neither.
        var template = PrHygieneSkill.ResolveDescriptionTemplate(config.Description, rulePath, null);
        var templateChecked = template is { Status: EffectiveTemplateStatus.Ready } && template.Sections.Any(s => s.Required);
        var templateNeedsGit = template is { Source: TemplateSource.RepoFile, Status: EffectiveTemplateStatus.BaseUnavailable };

        var table = PreMergeChecksBuilder.Build(config, findings, title, "success", gate, null, lookup, templateChecked, declaration?.State)
            ?? new PreMergeCheckList([]);
        var rows = DryRunRows(table, lookup, declaration, scopeMayBeInIssue, templateNeedsGit, notRun);

        MarkDocstringsNotRun(rows, notRun);

        // The limits that the check records for the parts above are explained in notRun; any other limit is shown as it is.
        var other = limits.Snapshot()
            .Where(l => l.Area is not (PrHygieneSkill.LinkedIssueLimitArea or PrHygieneSkill.ScopeLimitArea or PrHygieneSkill.DescriptionTemplateLimitArea))
            .Select(l => $"{l.Area}: {l.Detail}")
            .ToList();
        return new DryRunResult(config, gate, findings, new PreMergeCheckList(rows), notRun, other);
    }

    /// <summary>
    /// The rows of the table as a dry run shows them: a row that needs what a dry run does not have (a linked issue it did not read, the changed files, the
    /// repository's own pull request template) says so, and each such row adds its explanation to <paramref name="notRun"/>.
    /// </summary>
    private static List<PreMergeCheck> DryRunRows(PreMergeCheckList table, LinkedIssueLookup lookup, PrScopeDeclaration? declaration, bool scopeMayBeInIssue,
        bool templateNeedsGit, List<string> notRun)
    {
        var rows = new List<PreMergeCheck>();
        foreach (var row in table.Checks)
        {
            switch (row.Name)
            {
                case PreMergeChecksBuilder.LinkedIssueStateCheck when row.Result == PreMergeCheckResult.NotRun && row.Why == PreMergeChecksBuilder.LinkedIssueUndecidedWhy:
                    rows.Add(row with { Why = LinkedIssueNotRunWhy });
                    notRun.Add($"{row.Name}: {LinkedIssueNotRunWhy} The title and description refer to {ReferenceList(lookup)}.");
                    break;
                case PreMergeChecksBuilder.ScopeCheck when scopeMayBeInIssue:
                    rows.Add(row with { Result = PreMergeCheckResult.NotRun, Why = ScopeIssueNotRunWhy });
                    notRun.Add($"{row.Name}: {ScopeIssueNotRunWhy}");
                    break;
                case PreMergeChecksBuilder.ScopeCheck:
                    if (declaration is { State: PrScopeState.Declared })
                        notRun.Add($"{row.Name}: {ScopeFilesNotRunWhy}");
                    rows.Add(row.Result == PreMergeCheckResult.Pass ? row with { Result = PreMergeCheckResult.NotRun, Why = ScopeFilesNotRunWhy } : row);
                    break;
                case PreMergeChecksBuilder.DescriptionCheck when templateNeedsGit:
                    rows.Add(row with { Why = row.Why + " " + TemplateNotRunWhy });
                    notRun.Add($"{row.Name}: {TemplateNotRunWhy} The other description rules ran.");
                    break;
                default:
                    rows.Add(row);
                    break;
            }
        }
        return rows;
    }

    // The docstring check reads the changed functions from the diff, which a dry run does not have, so its row is not run whatever the check found.
    private static void MarkDocstringsNotRun(List<PreMergeCheck> rows, List<string> notRun)
    {
        var index = rows.FindIndex(r => r.Name == PreMergeChecksBuilder.DocstringsCheck);
        if (index < 0)
            return;
        rows[index] = rows[index] with { Result = PreMergeCheckResult.NotRun, Why = DocstringsNotRunWhy };
        notRun.Add($"{rows[index].Name}: {DocstringsNotRunWhy}");
    }

    private static string ReferenceList(LinkedIssueLookup lookup)
    {
        var names = lookup.References.Select(r => r.Reference).ToList();
        var text = string.Join(", ", names.Take(5));
        return lookup.ReferencesBeyondCap > 0 || names.Count > 5 ? text + " and more" : text;
    }

    private static void Print(DryRunResult result, PolicyCommandArguments arguments, IReadOnlyList<string> notes, TextWriter output)
    {
        string Show(string? text) => TextNormaliser.StripUnsafeCharacters(TextNormaliser.StripInvisibleCharacters(text));

        output.WriteLine("EIP pull request hygiene dry run");
        output.WriteLine($"Rule file:        {Show(arguments.RuleFile)} (the only policy file read)");
        output.WriteLine($"Title file:       {Show(arguments.TitleFile)}");
        output.WriteLine($"Description file: {Show(arguments.BodyFile)}");
        output.WriteLine("Nothing was saved, and no network call or git command was made. The title and the description were read like a review run reads them.");
        foreach (var note in notes)
            output.WriteLine($"Note: {note}");
        output.WriteLine();

        output.WriteLine(PreMergeChecksMarkdown.Summary(result.Checks));
        var nameWidth = Math.Max("Check".Length, result.Checks.Checks.Max(c => c.Name.Length));
        var resultWidth = Math.Max("Result".Length, result.Checks.Checks.Max(c => PreMergeChecksMarkdown.ResultText(c.Result).Length));
        output.WriteLine($"  {"Check".PadRight(nameWidth)}  {"Result".PadRight(resultWidth)}  Why");
        foreach (var check in result.Checks.Checks)
            output.WriteLine($"  {Show(check.Name).PadRight(nameWidth)}  {PreMergeChecksMarkdown.ResultText(check.Result).PadRight(resultWidth)}  {Show(check.Why)}");
        output.WriteLine();

        var off = OffRules(result.Config);
        if (off.Count > 0)
            output.WriteLine($"Rules that are off in this file, so they were not tried: {string.Join(", ", off)}.");

        output.WriteLine($"Findings ({result.Findings.Count}):");
        if (result.Findings.Count == 0)
            output.WriteLine("  none");
        foreach (var finding in result.Findings)
        {
            var effect = finding.Rule == GateLogic.ConfigurationRule
                ? "a note about the rule file, never gates"
                : GateLogic.Blocks(finding, result.Gate) ? "blocks the merge" : "does not block the merge";
            output.WriteLine($"  {finding.Severity} {Show(finding.Id)} ({effect})");
            output.WriteLine($"    {Show(finding.Message)}");
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
                output.WriteLine($"    Fix: {Show(finding.Suggestion)}");
        }
        output.WriteLine();

        if (result.NotRun.Count > 0)
        {
            output.WriteLine("Not run in a dry run:");
            foreach (var line in result.NotRun)
                output.WriteLine($"  {Show(line)}");
            output.WriteLine();
        }
        foreach (var limit in result.Limits)
            output.WriteLine($"Limit: {Show(limit)}");

        output.WriteLine("Only this rule file was read. The EIP base policy and the organisation policy were not applied, so a rule they set or lock may give a different result in a real run.");
        output.WriteLine($"Gate used for the table: the gate section of the rule file. failThreshold {result.Gate.FailThreshold} means findings at or above that severity count. newFindingsOnly {(result.Gate.NewFindingsOnly ? "true" : "false")} means {(result.Gate.NewFindingsOnly ? "only findings that are new since the baseline count" : "every finding counts, whether or not it is new since the baseline")}. advisoryOnly is set to false so that the table shows what a gating run decides, and plugins.PrHygiene.advisoryOnly in the file is ignored. A repository whose gate is advisory never blocks a merge, whatever the table says.");
        output.WriteLine(result.AnyFail
            ? $"Result: at least one check fails, so a review run that gates would block the merge. Exit code {PolicyCommands.ExitWouldBlock} (the dry run worked; at least one check fails)."
            : $"Result: no check fails. Exit code {PolicyCommands.ExitOk} (done).");
    }

    private static List<string> OffRules(PrHygieneConfig config)
    {
        var off = new List<string>();
        if (!config.Title.Enabled) off.Add("prHygiene.title");
        if (!config.Description.Enabled) off.Add("prHygiene.description");
        if (!config.LinkedWorkItem.Enabled) off.Add("prHygiene.linkedWorkItem");
        if (!config.LinkedIssue.Enabled) off.Add("prHygiene.linkedIssue");
        if (!config.Scope.Enabled) off.Add("prHygiene.scope");
        if (!config.Docstrings.Enabled) off.Add("prHygiene.docstrings");
        return off;
    }

    /// <summary>The first <paramref name="length"/> characters of <paramref name="text"/>, without half of a character that needs two (a surrogate pair).</summary>
    private static string Cut(string text, int length)
    {
        if (text.Length <= length)
            return text;
        var end = char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
        return text[..end];
    }

    /// <summary>
    /// Reads one input file. The file itself must not be a symbolic link and must be a regular file of at most <paramref name="maxBytes"/> bytes
    /// (<see cref="SafeFileReader"/>, the reader that every other file of a pull request goes through). Prints why and returns false when it is not read.
    /// </summary>
    private static bool ReadInput(string given, string what, long maxBytes, string cwd, TextWriter error, out string fullPath, out string text)
    {
        text = "";
        fullPath = "";
        var shown = TextNormaliser.StripUnsafeCharacters(TextNormaliser.StripInvisibleCharacters(given));
        string full;
        try
        {
            full = Path.GetFullPath(given, cwd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error.WriteLine($"ReviewHost: {what} is not a usable path: {shown}");
            return false;
        }

        var directory = Path.GetDirectoryName(full);
        var name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name))
        {
            error.WriteLine($"ReviewHost: {what} is not a file: {shown}");
            return false;
        }

        var reason = SafeFileReader.Check(directory, name, out _, maxBytes) switch
        {
            SafeReadStatus.Ok => null,
            SafeReadStatus.Missing => "it was not found",
            SafeReadStatus.SymbolicLink => "it is a symbolic link (a shortcut to another file), which the command does not follow",
            SafeReadStatus.NotRegularFile => "it is not a regular file (it is a folder or a device)",
            SafeReadStatus.TooLarge => $"it is larger than {maxBytes / 1024:N0} KB, the most the command reads",
            _ => "it cannot be read safely"
        };
        if (reason != null)
        {
            error.WriteLine($"ReviewHost: {what} is not read: {reason}: {shown}");
            return false;
        }

        var read = SafeFileReader.ReadText(directory, name);
        if (read.Status != SafeReadStatus.Ok)
        {
            error.WriteLine($"ReviewHost: {what} could not be read: {shown}");
            return false;
        }
        fullPath = full;
        text = read.Text;
        return true;
    }
}
