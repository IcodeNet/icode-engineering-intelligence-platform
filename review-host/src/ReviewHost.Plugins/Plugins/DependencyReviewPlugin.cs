// The packages a pull request adds, removes or changes in its lockfiles, checked against licence and package lists. Delegates to DependencyReviewSkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class DependencyReviewPlugin : IReviewPlugin
{
    private readonly DependencyReviewSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
