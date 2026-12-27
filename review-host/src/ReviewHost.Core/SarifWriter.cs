using System.Text;
using System.Text.Json;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>
/// Writes SARIF 2.1.0 output for GitHub Code Scanning integration.
/// Maps EIP Finding fields to SARIF ruleId, level, physicalLocation, partialFingerprints and, for a suppressed finding, suppressions.
/// </summary>
public static class SarifWriter
{
    /// <summary>SARIF schema URI (2.1.0).</summary>
    private const string SchemaUri = "https://raw.githubusercontent.com/oasis-tcs/sarif-spec/main/sarif-2.1/schema/sarif-schema-2.1.0.json";

    /// <summary>
    /// Write a SARIF 2.1.0 JSON file from EIP findings. Every finding that is passed is written; <see cref="ArtifactWriter"/> applies the
    /// annotation budget (<see cref="AnnotationBudget"/>) first. When <paramref name="budget"/> is given, the run carries its minimum severity and the
    /// number of held-back findings as the run property <c>eip/annotationBudget</c>.
    /// </summary>
    public static void Write(string outputPath, IReadOnlyList<Finding> findings, string toolVersion, AnnotationSelection? budget = null)
    {
        var rules = BuildRuleDescriptors(findings);
        var results = findings.Select(f => BuildResult(f, rules)).ToList();

        var run = new Dictionary<string, object>
        {
            // Columns count UTF-16 code units, the unit that FindingFix.FinalLineLength and the fix regions use.
            ["columnKind"] = "utf16CodeUnits",
            ["tool"] = new
            {
                driver = new
                {
                    name = "EIP",
                    version = toolVersion,
                    informationUri = "https://github.com/IcodeNet/icode-engineering-intelligence-platform",
                    rules = rules.Values.OrderBy(r => r.Index).Select(r => new
                    {
                        id = r.RuleId,
                        shortDescription = new { text = r.ShortDescription },
                        defaultConfiguration = new { level = r.DefaultLevel },
                        // GitHub Code Scanning requires helpUri to be a string (URI); omit null.
                        helpUri = string.IsNullOrEmpty(r.HelpUri)
                            ? "https://github.com/IcodeNet/icode-engineering-intelligence-platform"
                            : r.HelpUri
                    }).ToList()
                }
            },
            ["results"] = results
        };

        if (budget != null)
        {
            run["properties"] = new Dictionary<string, object>
            {
                ["eip/annotationBudget"] = new Dictionary<string, object>
                {
                    ["minSeverity"] = budget.MinSeverity.ToString(),
                    ["heldBack"] = budget.HeldBack
                }
            };
        }

        var sarif = new
        {
            @__dollar__schema = SchemaUri,
            version = "2.1.0",
            runs = new object[] { run }
        };

        var json = JsonSerializer.Serialize(sarif, new JsonSerializerOptions { WriteIndented = true });

        // Fix the __dollar__schema key to $schema (JsonSerializer doesn't allow $ prefix directly)
        json = json.Replace("\"__dollar__schema\"", "\"$schema\"");

        File.WriteAllText(outputPath, json);
    }

    private static Dictionary<string, RuleDescriptor> BuildRuleDescriptors(IReadOnlyList<Finding> findings)
    {
        var rules = new Dictionary<string, RuleDescriptor>(StringComparer.Ordinal);
        var index = 0;
        foreach (var f in findings)
        {
            var ruleId = f.Rule;
            if (!rules.ContainsKey(ruleId))
            {
                rules[ruleId] = new RuleDescriptor
                {
                    Index = index++,
                    RuleId = ruleId,
                    ShortDescription = GetRuleDescription(ruleId),
                    DefaultLevel = SeverityToLevel(f.Severity),
                    HelpUri = f.RuleDocUrl
                };
            }
            else if (!string.IsNullOrEmpty(f.RuleDocUrl) && string.IsNullOrEmpty(rules[ruleId].HelpUri))
                rules[ruleId] = rules[ruleId] with { HelpUri = f.RuleDocUrl };
        }
        return rules;
    }

    private static object BuildResult(Finding f, Dictionary<string, RuleDescriptor> rules)
    {
        var ruleIndex = rules.TryGetValue(f.Rule, out var rd) ? rd.Index : 0;
        var level = SeverityToLevel(f.Severity);

        var result = new Dictionary<string, object>
        {
            ["ruleId"] = f.Rule,
            ["ruleIndex"] = ruleIndex,
            ["level"] = level,
            ["message"] = new { text = f.Message }
        };

        if (!string.IsNullOrEmpty(f.File))
        {
            var location = new Dictionary<string, object>
            {
                ["physicalLocation"] = BuildPhysicalLocation(f)
            };
            result["locations"] = new[] { location };
        }

        if (!string.IsNullOrEmpty(f.Fingerprint) || !string.IsNullOrEmpty(f.FingerprintV2))
        {
            var partial = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(f.Fingerprint))
                partial["eip/v1"] = f.Fingerprint;
            if (!string.IsNullOrEmpty(f.FingerprintV2))
                partial["eip/v2"] = f.FingerprintV2;
            result["partialFingerprints"] = partial;
        }

        var properties = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(f.SourcePlugin))
            properties["sourcePlugin"] = f.SourcePlugin;

        if (f.Fix is { } fix && !string.IsNullOrEmpty(f.File))
            result["fixes"] = new[] { BuildFix(f.File, fix) };

        if (!string.IsNullOrEmpty(f.Suggestion))
        {
            // Append suggestion to message text. The suggestion is human-readable advice; a machine-applicable
            // replacement is a finding Fix, written above as SARIF "fixes" with "artifactChanges".
            result["message"] = new { text = $"{f.Message}\n\nSuggestion: {f.Suggestion}" };
            properties["eip/suggestion"] = f.Suggestion;
        }

        if (properties.Count > 0)
            result["properties"] = properties;

        if (BuildSuppressions(f) is { } suppressions)
            result["suppressions"] = suppressions;

        return result;
    }

    /// <summary>The longest SARIF suppression justification, in characters.</summary>
    public const int MaxJustificationLength = 200;

    /// <summary>The longest <c>eip/decidedBy</c> value, in characters.</summary>
    private const int MaxLoginLength = 100;

    /// <summary>
    /// True when <paramref name="f"/> is written with a SARIF suppression: it is suppressed, it names a file, it is not a Blocker and it is not a secret finding (<see cref="SecretFindings.IsSecret"/>: the secret scan or an ingested secret-scanner result).
    /// A secret finding or a Blocker stays active for every SARIF consumer, whatever suppresses it in the run (a policy suppression, for example), so a consumer
    /// that honours SARIF suppressions never hides one.
    /// </summary>
    public static bool IsRecordedAsSuppressed(Finding f) =>
        f.IsSuppressed
        && !string.IsNullOrEmpty(f.File)
        && f.Severity != Severity.Blocker
        && !SecretFindings.IsSecret(f);

    /// <summary>
    /// The SARIF <c>suppressions</c> array of a suppressed finding, or null. One entry: <c>kind</c> is <c>inSource</c> for an inline <c>eip-ignore</c> marker and
    /// <c>external</c> for a policy rule or a baseline decision; <c>status</c> is <c>accepted</c>; <c>justification</c> is the reason, which is untrusted text,
    /// so it is passed through <see cref="PolicySecretMasker.Hide"/> (control and format characters removed, credential shapes hidden) and cut to
    /// <see cref="MaxJustificationLength"/> characters. The entry's properties name the EIP source (<c>eip/source</c>: policy, inline or decision) and the reviewer of a decision.
    /// </summary>
    private static object[]? BuildSuppressions(Finding f)
    {
        if (!IsRecordedAsSuppressed(f))
            return null;
        var inline = string.Equals(f.SuppressionSource, "inline", StringComparison.Ordinal);
        var suppression = new Dictionary<string, object>
        {
            ["kind"] = inline ? "inSource" : "external",
            ["status"] = "accepted"
        };
        var justification = Justification(f.SuppressionReason);
        if (justification.Length > 0)
            suppression["justification"] = justification;
        var properties = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(f.SuppressionSource))
            properties["eip/source"] = PolicyLoader.SanitiseForMessage(f.SuppressionSource);
        if (!string.IsNullOrWhiteSpace(f.DecidedBy))
        {
            var login = TextNormaliser.StripUnsafeCharacters(f.DecidedBy).Trim();
            properties["eip/decidedBy"] = login.Length <= MaxLoginLength ? login : login[..MaxLoginLength];
        }
        if (properties.Count > 0)
            suppression["properties"] = properties;
        return new object[] { suppression };
    }

    /// <summary>The longest reason text that <see cref="Justification"/> passes to the credential masker, in characters.</summary>
    internal const int MaxJustificationInput = MaxJustificationLength * 10;

    /// <summary>
    /// <paramref name="reason"/> cut to <see cref="MaxJustificationInput"/> characters for masking. A cut inside a word would leave the front of a credential that no pattern matches,
    /// so a cut text is taken back to the last whitespace, which drops the partial word at the end; a text with no whitespace in the bound gives an empty text.
    /// A text that ends at the bound, or whose next character is whitespace, is not cut inside a word.
    /// </summary>
    internal static string BoundInput(string reason) => BoundInput(reason, MaxJustificationInput);

    /// <summary><see cref="BoundInput(string)"/> for any bound: <paramref name="text"/> cut to <paramref name="max"/> characters at whitespace (any Unicode whitespace, including U+00A0 and U+3000), so a cut never leaves the front of a word.</summary>
    internal static string BoundInput(string text, int max)
    {
        var reason = text;
        if (reason.Length <= max)
            return reason;
        if (char.IsWhiteSpace(reason[max]))
            return reason[..max];
        var lastBreak = -1;
        for (var i = max - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(reason[i]))
            {
                lastBreak = i;
                break;
            }
        }
        return lastBreak < 0 ? "" : reason[..lastBreak];
    }

    /// <summary>
    /// A suppression reason as a SARIF justification: control characters removed and credential shapes hidden first (a text cut first could leave half a credential that no
    /// pattern matches; the input bound of <see cref="BoundInput"/> is applied to the text without control and format characters and cuts at whitespace for the same reason), then trimmed and cut to <see cref="MaxJustificationLength"/> characters at a text-element boundary, with <c>...</c> when cut. Empty when nothing is left.
    /// </summary>
    internal static string Justification(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return "";
        // The input is bounded before the credential patterns run, so a very long reason costs a bounded amount of matching.
        // Control and format characters go first: control characters become spaces and format characters vanish, so the bound is measured on the text that is masked and cut at a real break.
        var text = PolicySecretMasker.Hide(BoundInput(TextNormaliser.StripUnsafeCharacters(reason))).Trim();
        if (text.Length <= MaxJustificationLength)
            return text;
        var cut = 0;
        foreach (var start in System.Globalization.StringInfo.ParseCombiningCharacters(text))
        {
            if (start > MaxJustificationLength - 3)
                break;
            cut = start;
        }
        return text[..cut].TrimEnd() + "...";
    }

    /// <summary>
    /// A SARIF fix: one artifact change with one replacement. The deleted region covers the replaced lines with their line breaks
    /// (from column 1 of the first line to column 1 of the line after the last), so the inserted content is the replacement text
    /// followed by a line break, or nothing when the lines are removed. When the last replaced line is the last line of a file without a
    /// final line break (<see cref="FindingFix.FinalLineLength"/>), the region ends after the last character of that line and the inserted
    /// content has no line break, so no point lies past the end of the file.
    /// </summary>
    private static object BuildFix(string file, FindingFix fix)
    {
        var text = fix.ReplacementText.Replace("\r\n", "\n");
        object deletedRegion;
        string inserted;
        if (fix.FinalLineLength is { } finalLength and >= 0)
        {
            deletedRegion = new { startLine = fix.StartLine, startColumn = 1, endLine = fix.EndLine, endColumn = finalLength + 1 };
            inserted = text;
        }
        else
        {
            deletedRegion = new { startLine = fix.StartLine, startColumn = 1, endLine = fix.EndLine + 1, endColumn = 1 };
            inserted = text.Length == 0 ? "" : text + "\n";
        }
        var replacement = new Dictionary<string, object>
        {
            ["deletedRegion"] = deletedRegion,
            ["insertedContent"] = new { text = inserted }
        };
        var change = new Dictionary<string, object>
        {
            ["artifactLocation"] = new { uri = ArtifactUri(file) },
            ["replacements"] = new[] { replacement }
        };
        return new Dictionary<string, object>
        {
            ["description"] = new { text = string.IsNullOrWhiteSpace(fix.Description) ? "Apply the suggested replacement." : fix.Description },
            ["artifactChanges"] = new[] { change }
        };
    }

    /// <summary>
    /// The SARIF artifact URI of a finding's file: the bytes of its real name, with each byte outside the unreserved characters of RFC 3986 (<c>A-Z a-z 0-9 - . _ ~</c>)
    /// percent-encoded and the <c>/</c> between folder levels kept, so a name made only of those characters and <c>/</c> is written unchanged. A space, <c>%</c>,
    /// <c>#</c>, <c>?</c>, a quote or a backslash in a name is part of that name and is encoded (<c>src\a.cs</c> is <c>src%5Ca.cs</c>), and a letter outside ASCII is
    /// encoded as its UTF-8 bytes (<c>é</c> is <c>%C3%A9</c>). A name that is not valid UTF-8 (<see cref="GitQuotedPath.IsLossy"/>, such as <c>"\377"</c>) is written
    /// as its real bytes (<c>%FF</c>), and a key made by <see cref="GitQuotedPath.KeyOfValidName"/> (<c>/"\377"</c>) as its real name (<c>%22%5C377%22</c>), so
    /// neither reads as a path from the root nor with the backslash of an escape as a folder separator. SARIF ingest reads each of these back to the same key.
    /// </summary>
    internal static string ArtifactUri(string file)
    {
        var bytes = GitQuotedPath.IsLossy(file) ? GitQuotedPath.NameBytes(file) : Encoding.UTF8.GetBytes(GitQuotedPath.DisplayForm(file));
        var uri = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b == '/' || IsUnreserved(b))
                uri.Append((char)b);
            else
                uri.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
        }
        return uri.ToString();
    }

    // The unreserved characters of RFC 3986, section 2.3: they never need percent-encoding.
    private static bool IsUnreserved(byte b) => char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~';

    private static object BuildPhysicalLocation(Finding f)
    {
        var loc = new Dictionary<string, object>
        {
            ["artifactLocation"] = new { uri = ArtifactUri(f.File) }
        };

        if (f.Line.HasValue && f.Line.Value > 0)
        {
            loc["region"] = new { startLine = f.Line.Value };
        }

        return loc;
    }

    private static string SeverityToLevel(Severity severity) => severity switch
    {
        Severity.Blocker => "error",
        Severity.Major => "error",
        Severity.Minor => "warning",
        Severity.Info => "note",
        _ => "note"
    };

    private static string GetRuleDescription(string ruleId) => ruleId switch
    {
        "ArchitectureBoundary" => "Forbidden architectural dependency detected.",
        "SecretScan" => "Potential secret or credential detected.",
        "TestExpectation" => "Source changes without corresponding test changes.",
        "PrRisk" => "Pull request risk heuristic triggered.",
        "PluginFailure" => "A plugin failed during execution.",
        _ => $"EIP rule: {ruleId}"
    };

    private sealed record RuleDescriptor
    {
        public int Index { get; init; }
        public required string RuleId { get; init; }
        public required string ShortDescription { get; init; }
        public required string DefaultLevel { get; init; }
        public string? HelpUri { get; init; }
    }
}
