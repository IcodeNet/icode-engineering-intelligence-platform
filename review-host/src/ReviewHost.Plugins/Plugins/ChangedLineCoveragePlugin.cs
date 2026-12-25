// The share of the pull request's changed executable lines that a coverage report marks as run. Delegates to ChangedLineCoverageSkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class ChangedLineCoveragePlugin : IReviewPlugin
{
    private readonly ChangedLineCoverageSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
