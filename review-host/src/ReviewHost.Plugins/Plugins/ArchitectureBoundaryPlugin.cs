// Enforce forbidden dependencies (path-based rules). delegates to ArchitectureBoundarySkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class ArchitectureBoundaryPlugin : IReviewPlugin
{
    private readonly ArchitectureBoundarySkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
