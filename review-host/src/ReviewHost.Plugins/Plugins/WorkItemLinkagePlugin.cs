// Work-item linkage. Delegates to WorkItemLinkageSkill. Advisory-only by default.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class WorkItemLinkagePlugin : IReviewPlugin
{
    private readonly WorkItemLinkageSkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
