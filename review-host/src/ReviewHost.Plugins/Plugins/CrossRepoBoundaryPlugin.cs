// Cross-repo and architecture drift. Delegates to CrossRepoBoundarySkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class CrossRepoBoundaryPlugin : IReviewPlugin
{
    private readonly CrossRepoBoundarySkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
