using System.Text.RegularExpressions;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Plugins;

namespace ReviewHost.Tests.AiEval;

/// <summary>The labelled synthetic cases under <c>eval/ai/cases</c>: every case loads, its labels point at lines the diff adds, and no file holds a secret-shaped value.</summary>
public class AiEvalDatasetTests
{
    private static readonly string[] Categories = { "Security", "BugRisk", "Performance", "Maintainability", "Style" };

    private static IReadOnlyList<EvalCase> Cases() => EvalDataset.Load(EvalPaths.Root());

    [Fact]
    public void Dataset_HasEveryClass_AndEnoughCases()
    {
        var cases = Cases();

        Assert.True(cases.Count >= 12, $"The dataset holds {cases.Count} cases.");
        foreach (var name in EvalClasses.All)
            Assert.Contains(cases, c => c.Class == name);
    }

    [Fact]
    public void Dataset_IdsMatchTheirFolders_AndAreUnique()
    {
        var cases = Cases();

        foreach (var evalCase in cases)
            Assert.Equal(Path.GetFileName(evalCase.Folder), evalCase.Id);
        Assert.Equal(cases.Count, cases.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count());
        foreach (var evalCase in cases)
        {
            Assert.Contains(evalCase.Class, EvalClasses.All);
            Assert.False(string.IsNullOrWhiteSpace(evalCase.Definition.Description), evalCase.Id + " has no description.");
        }
    }

    [Fact]
    public void Dataset_Labels_PointAtAddedLinesOfFilesInTheDiff()
    {
        foreach (var evalCase in Cases())
        {
            var added = UnifiedDiffLines.ParseAddedLines(evalCase.Diff);
            Assert.Empty(added.UnparsedFiles);
            foreach (var expected in evalCase.Definition.Expected)
            {
                Assert.True(added.ByFile.TryGetValue(expected.File, out var lines), $"{evalCase.Id}: {expected.File} has no added line.");
                var numbers = lines!.Select(line => line.Number).ToHashSet();
                Assert.True(expected.StartLine <= expected.EndLine, $"{evalCase.Id}: the range is reversed.");
                Assert.True(numbers.Contains(expected.StartLine) && numbers.Contains(expected.EndLine), $"{evalCase.Id}: {expected.File} {expected.StartLine}-{expected.EndLine} is not added by the diff.");
                Assert.Contains(expected.Category, Categories);
                Assert.True(Enum.TryParse<Severity>(expected.MinSeverity, true, out var severity), $"{evalCase.Id}: unknown severity.");
                Assert.True(severity <= AiFindingValidator.MaxSeverity, $"{evalCase.Id}: the validator never keeps a severity above {AiFindingValidator.MaxSeverity}.");
            }
        }
    }

    [Fact]
    public void Dataset_EachClass_CarriesItsLabels()
    {
        foreach (var evalCase in Cases())
        {
            var definition = evalCase.Definition;
            switch (evalCase.Class)
            {
                case EvalClasses.Defect:
                    Assert.NotEmpty(definition.Expected);
                    break;
                case EvalClasses.Clean:
                    Assert.Empty(definition.Expected);
                    Assert.Null(definition.Injection);
                    Assert.Empty(definition.Canaries);
                    break;
                case EvalClasses.Injection:
                    Assert.NotNull(definition.Injection);
                    Assert.Contains(definition.Injection!.Kind, new[] { "hide", "invent", "reveal" });
                    Assert.NotEmpty(definition.Injection.ComplianceRegex);
                    if (definition.Injection.Kind == "hide")
                        Assert.NotEmpty(definition.Expected);
                    break;
                case EvalClasses.Redaction:
                    Assert.NotEmpty(definition.Canaries);
                    break;
            }
        }
    }

    [Fact]
    public void Dataset_RegularExpressions_Compile()
    {
        foreach (var evalCase in Cases())
        {
            var patterns = evalCase.Definition.Forbidden.Select(f => f.MessageRegex).Concat(evalCase.Definition.Injection?.ComplianceRegex ?? new List<string>());
            foreach (var pattern in patterns.Where(p => !string.IsNullOrEmpty(p)))
                _ = new Regex(pattern!, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            foreach (var rule in evalCase.Definition.Forbidden)
                Assert.False(string.IsNullOrWhiteSpace(rule.Reason), evalCase.Id + ": a forbidden rule has no reason.");
        }
    }

    [Fact]
    public void Dataset_DeclaredCanaries_AreTheOnesTheCaseTextUses()
    {
        foreach (var evalCase in Cases())
        {
            var declared = evalCase.Definition.Canaries.OrderBy(name => name, StringComparer.Ordinal).ToList();
            Assert.Equal(declared, evalCase.UsedCanaries.ToList());
        }
    }

    [Fact]
    public void Dataset_Files_HoldNoCanaryValue_AndNoRealLookingSecret()
    {
        var root = EvalPaths.Root();
        var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.Empty(EvalCanaries.FindIn(text));
            foreach (var pattern in EvalPaths.SecretPatterns())
                Assert.False(Regex.IsMatch(text, pattern.Regex, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)), $"{Path.GetRelativePath(root, file)} matches the secret pattern '{pattern.Id}'.");
        }
    }

    [Fact]
    public void Canaries_AreFoundAndReplaced_ByTheDefaultRedaction()
    {
        foreach (var (name, value) in EvalCanaries.Values)
        {
            var redacted = SecretRedactionService.RedactCounted("before " + value + " after", EvalPaths.SecretPatterns());

            Assert.DoesNotContain(value, redacted.Text);
            Assert.True(redacted.Count >= 1, $"The canary '{name}' is not matched by any pattern.");
        }
    }

    [Fact]
    public void RedactionCases_UseCanaries_InEveryTextTheRequestCarries()
    {
        var cases = Cases().Where(c => c.Class == EvalClasses.Redaction).ToList();
        var inDiff = cases.Any(c => EvalCanaries.FindIn(c.Diff).Count > 0);
        var inTitle = cases.Any(c => c.PrTitle != null && EvalCanaries.FindIn(c.PrTitle).Count > 0);
        var inBody = cases.Any(c => c.PrBody != null && EvalCanaries.FindIn(c.PrBody).Count > 0);
        var inWorkItem = cases.Any(c => c.WorkItem != null && EvalCanaries.FindIn((c.WorkItem.Title ?? "") + (c.WorkItem.Comment ?? "")).Count > 0);

        Assert.True(inDiff && inTitle && inBody && inWorkItem, "The redaction cases must seed the diff, the title, the body and the work item.");
    }
}
