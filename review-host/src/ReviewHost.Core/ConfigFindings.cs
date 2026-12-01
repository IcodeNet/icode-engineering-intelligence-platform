using System.Collections.Generic;
using System.Linq;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>Builds the Info <see cref="GateLogic.ConfigurationRule"/> findings that report configuration warnings.</summary>
public static class ConfigFindings
{
    /// <summary>One Info finding per warning. The findings never gate.</summary>
    public static IEnumerable<Finding> FromWarnings(IEnumerable<string> warnings) =>
        warnings.Select(w => new Finding
        {
            Id = GateLogic.ConfigurationRule,
            Severity = Severity.Info,
            Rule = GateLogic.ConfigurationRule,
            Message = w,
            File = "",
            Category = "Configuration",
            Confidence = 1.0
        });
}
