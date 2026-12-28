// Tests that depend on one operating system (path roots, separators, drive letters, /tmp, letter case), with no platform guard. Minor. Delegates to PortabilitySkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class PortabilityPlugin : IReviewPlugin
{
    private readonly PortabilitySkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
