// When certain paths change, require at least one test file change. delegates to TestExpectationSkill.

using System.Collections.Generic;
using System.Linq;
using ReviewHost.Contracts;
using ReviewHost.Core;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class TestExpectationPlugin : IReviewPlugin
{
    private readonly TestExpectationSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(WithNamesAsText(context));

    /// <summary>
    /// The context with each changed name that is not valid UTF-8 in the form it reads as text, and each key made by <see cref="GitQuotedPath.KeyOfValidName"/>
    /// as its real name, without the <c>/</c> in front (<see cref="GitQuotedPath.DisplayForm"/>, which leaves every other name as it is): kept as written, such a
    /// name starts and ends with a quote, so no watch or test path prefix and no file name pattern would match it, and a marked key would match a prefix only
    /// by its <c>/</c>. The check reads no file and names none in its finding, so only its path matching sees this form.
    /// </summary>
    internal static ReviewContext WithNamesAsText(ReviewContext context) =>
        context.ChangedFiles.Any(HasAnotherForm) ? context with { ChangedFiles = context.ChangedFiles.Select(GitQuotedPath.DisplayForm).ToList() } : context;

    private static bool HasAnotherForm(string path) => GitQuotedPath.IsLossy(path) || GitQuotedPath.IsLookalike(path);
}
