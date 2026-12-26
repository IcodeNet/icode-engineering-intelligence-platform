// An inventory of the AI use a pull request adds (provider SDKs, model names, MCP server configuration). Info only. Delegates to AiInventorySkill.

using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class AiInventoryPlugin : IReviewPlugin
{
    private readonly AiInventorySkill _skill = new();

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
