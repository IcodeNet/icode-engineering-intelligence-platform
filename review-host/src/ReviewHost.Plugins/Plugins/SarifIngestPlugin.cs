// Scanner results in SARIF form from an ingest directory. delegates to SarifIngestSkill.

using System;
using System.Collections.Generic;
using ReviewHost.Contracts;
using ReviewHost.Skills;

namespace ReviewHost.Plugins;

public sealed class SarifIngestPlugin : IReviewPlugin
{
    private readonly SarifIngestSkill _skill;

    public SarifIngestPlugin() : this(null)
    {
    }

    /// <param name="ingestDir">The ingest directory; null reads <c>EIP_INGEST_DIR</c>.</param>
    public SarifIngestPlugin(Func<string?>? ingestDir)
    {
        _skill = new SarifIngestSkill(ingestDir);
    }

    public string Name => _skill.Name;

    public IReadOnlyList<Finding> Run(ReviewContext context) => _skill.Evaluate(context);
}
