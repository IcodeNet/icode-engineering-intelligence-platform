using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewHost.Contracts;

namespace ReviewHost.Core;

/// <summary>One dismissal from the baseline decisions file that the run applies.</summary>
/// <param name="Fingerprint">The finding id (v2 fingerprint).</param>
/// <param name="Reason">The reason of the dismissal; never empty.</param>
/// <param name="DecidedBy">Login of the reviewer who recorded it.</param>
/// <param name="Expires">The last day on which it applies, or null when it does not expire.</param>
public sealed record BaselineDismissal(string Fingerprint, string Reason, string DecidedBy, DateTime? Expires);

/// <summary>What <see cref="BaselineDecisions.Load"/> read: the dismissals to apply and the Info notes for the run.</summary>
public sealed record BaselineDecisionsResult
{
    /// <summary>The dismissals in force, by fingerprint. Empty when the file was not read.</summary>
    public IReadOnlyDictionary<string, BaselineDismissal> Dismissals { get; init; } = new Dictionary<string, BaselineDismissal>(StringComparer.Ordinal);

    /// <summary>True when the file was read, validated and its dismissals are applied.</summary>
    public bool Read { get; init; }

    /// <summary>Dismissals whose <c>expires</c> date has passed.</summary>
    public int Expired { get; init; }

    /// <summary>Dismissals that lack a valid fingerprint, reason, <c>sourceHeadSha</c> or <c>expires</c> date.</summary>
    public int Skipped { get; init; }

    /// <summary>Entries that do not match the schema; each is skipped, and the file is still read.</summary>
    public int InvalidEntries { get; init; }

    /// <summary>Notes for Info <c>EIP-Config</c> findings: why the file was not read, how many dismissals expired or were skipped.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// Reads the baseline decisions file that <c>/eip dismiss</c> and <c>/eip accept</c> write by pull request, and applies its dismissals:
/// a finding whose v2 fingerprint has a dismissal in force is suppressed (<see cref="Finding.SuppressionSource"/> <see cref="SuppressionSource"/>),
/// with the reason and <see cref="Finding.DecidedBy"/>, so it does not gate and the report lists it as dismissed.
/// <para>
/// Trust: the workflow writes the file from the base commit to a path outside the checkout (<c>EIP_DECISIONS_PATH</c>); a path inside the checkout
/// is refused, and under a policy that the pull request controls (<c>EIP_POLICY_SOURCE</c> <c>head</c> or <c>head-fallback</c>) the file is not read.
/// Each entry is validated against <c>schemas/baseline-decisions.schema.json</c> on its own: an invalid entry is skipped and counted in one Info note,
/// and an invalid top level leaves every finding as it is with one Info note. The file never fails the run. Accepted entries have no effect, and a
/// dismissal never applies to a secret, a Blocker, a pull-request-level finding or an out-of-scope finding (<see cref="IsNeverDismissed"/>).
/// </para>
/// </summary>
public static class BaselineDecisions
{
    /// <summary>The <see cref="Finding.SuppressionSource"/> of a dismissed finding.</summary>
    public const string SuppressionSource = "decision";

    /// <summary>The environment variable that names the decisions file.</summary>
    public const string PathVariable = "EIP_DECISIONS_PATH";

    private const string SchemaResource = "ReviewHost.Core.baseline-decisions.schema.json";
    private const long MaxBytes = 1024 * 1024;
    private const string Prefix = "Baseline decisions: ";
    private static readonly Regex FingerprintPattern = new(@"^[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ShaPattern = new(@"^[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EntryPath = new(@"^\$\.decisions\[([0-9]{1,9})\]", RegexOptions.CultureInvariant);
    private const int MaxListedEntries = 10;
    private static readonly Lazy<string> SchemaText = new(() =>
    {
        using var stream = typeof(BaselineDecisions).Assembly.GetManifestResourceStream(SchemaResource)
            ?? throw new InvalidOperationException($"The embedded resource {SchemaResource} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>
    /// Reads the decisions file at <paramref name="path"/>. Returns an empty result without notes when <paramref name="path"/> is empty.
    /// <paramref name="today"/> is the UTC date that <c>expires</c> is compared with: a dismissal applies up to and including its <c>expires</c> day.
    /// It never throws.
    /// </summary>
    public static BaselineDecisionsResult Load(string? path, string? policySource, string repoRoot, DateTime today)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new BaselineDecisionsResult();
        if (RepositoryPolicyGuard.IsPullRequestControlled(policySource))
            return NotRead("the policy is read from the pull request (policy-source head), so the decisions file is not read and dismissed findings gate as usual");

        try
        {
            var full = Path.GetFullPath(path.Trim());
            var root = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.StartsWith(root, cmp) || PathContainment.IsInside(full, repoRoot))
                return NotRead("the file is inside the pull request checkout and is refused; it must be the copy of the base commit");
            if (!File.Exists(full))
                return NotRead("the file was not found");
            if (BaselineStore.HasLinkComponent(full))
                return NotRead("the path contains a symbolic link");
            if (new FileInfo(full).Length > MaxBytes)
                return NotRead("the file is larger than 1 MB");

            using var doc = JsonDocument.Parse(File.ReadAllText(full), new JsonDocumentOptions { MaxDepth = 16 });
            using var schemaDoc = JsonDocument.Parse(SchemaText.Value);
            // Each entry is validated on its own: an entry that does not match the schema is skipped and counted, and only an
            // error outside the entries (the top level, the version, the kind, the decisions array itself) voids the file.
            var errors = new MiniJsonSchema(schemaDoc.RootElement).Validate(doc.RootElement, false);
            var invalidEntries = new SortedSet<int>();
            foreach (var error in errors)
            {
                var match = EntryPath.Match(error);
                if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    return NotRead($"the file does not match schemas/baseline-decisions.schema.json ({ErrorLocation(error)}); no decision is applied");
                invalidEntries.Add(index);
            }

            var dismissals = new Dictionary<string, BaselineDismissal>(StringComparer.Ordinal);
            int expired = 0, skipped = 0, position = -1;
            foreach (var entry in doc.RootElement.GetProperty("decisions").EnumerateArray())
            {
                position++;
                if (invalidEntries.Contains(position))
                    continue;
                if (Text(entry, "decision") != "dismissed")
                    continue;
                var fingerprint = Text(entry, "fingerprint");
                var reason = Text(entry, "reason")?.Trim();
                var decidedBy = Text(entry, "decidedBy");
                var headSha = Text(entry, "sourceHeadSha");
                DateTime? expires = null;
                var expiresText = Text(entry, "expires");
                var expiresValid = true;
                if (expiresText != null)
                {
                    expiresValid = DateTime.TryParseExact(expiresText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed);
                    expires = expiresValid ? parsed : null;
                }
                if (fingerprint == null || !FingerprintPattern.IsMatch(fingerprint) || string.IsNullOrEmpty(reason) || reason.Contains('\n') || reason.Contains('\r')
                    || string.IsNullOrEmpty(decidedBy) || headSha == null || !ShaPattern.IsMatch(headSha) || !expiresValid)
                {
                    skipped++;
                    continue;
                }
                if (expires is { } last && last.Date < today.Date)
                {
                    expired++;
                    continue;
                }
                dismissals[fingerprint] = new BaselineDismissal(fingerprint, reason, decidedBy, expires);
            }

            var notes = new List<string>();
            if (invalidEntries.Count > 0)
            {
                var listed = string.Join(", ", invalidEntries.Take(MaxListedEntries).Select(i => $"$.decisions[{i}]"));
                var more = invalidEntries.Count > MaxListedEntries ? $" and {invalidEntries.Count - MaxListedEntries} more" : "";
                notes.Add(Prefix + (invalidEntries.Count == 1 ? "1 entry does" : $"{invalidEntries.Count} entries do")
                    + $" not match schemas/baseline-decisions.schema.json and " + (invalidEntries.Count == 1 ? "is" : "are") + $" skipped: {listed}{more}");
            }
            if (expired > 0)
                notes.Add(Prefix + (expired == 1
                    ? "1 dismissal has passed its expires date and is not applied; the finding gates as usual until the decision is renewed or removed"
                    : $"{expired} dismissals have passed their expires date and are not applied; the findings gate as usual until the decisions are renewed or removed"));
            if (skipped > 0)
                notes.Add(Prefix + (skipped == 1 ? "1 dismissal lacks" : $"{skipped} dismissals lack") + " a valid fingerprint, reason, sourceHeadSha or expires date and " + (skipped == 1 ? "is" : "are") + " not applied");
            return new BaselineDecisionsResult { Read = true, Dismissals = dismissals, Expired = expired, Skipped = skipped, InvalidEntries = invalidEntries.Count, Notes = notes };
        }
        catch (Exception ex)
        {
            return NotRead(ex is JsonException ? "the file is not valid JSON or is nested too deeply; no decision is applied" : "the file cannot be read; no decision is applied");
        }
    }

    /// <summary>
    /// Suppresses every finding whose v2 fingerprint has a dismissal in <paramref name="dismissals"/>. A finding that is already suppressed keeps its
    /// suppression; AI findings, <c>EIP-Config</c> findings and findings marked <see cref="Finding.AlwaysGates"/> are never dismissed.
    /// <para>
    /// A dismissal never applies to a secret finding (<see cref="SecretFindings.IsSecret"/>: <see cref="GateLogic.SecretScanPluginName"/> or an ingested secret-scanner result), a <see cref="Severity.Blocker"/> finding or a finding with
    /// no <see cref="Finding.File"/> (a pull-request-level finding), or an out-of-scope finding (<see cref="PrHygieneScopeIds.OutOfScopeId"/>). The v2 fingerprint has
    /// no line and no content, so a dismissal of one secret would cover a different secret of the same pattern in the same file, a pull-request-level
    /// fingerprint is the same on every pull request, and the fingerprint of an out-of-scope finding is the same for that file on every pull request.
    /// <paramref name="refused"/> counts the dismissals that matched such a finding; <see cref="RefusedNote"/> words the note for them.
    /// </para>
    /// </summary>
    public static IReadOnlyList<Finding> Apply(IReadOnlyList<Finding> findings, IReadOnlyDictionary<string, BaselineDismissal> dismissals, out int refused)
    {
        refused = 0;
        if (dismissals.Count == 0)
            return findings;
        var refusedFingerprints = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Finding>(findings.Count);
        foreach (var f in findings)
        {
            if (f.IsSuppressed || f.AlwaysGates || !BaselineStore.IsBaselined(f) || f.FingerprintV2 == null || !dismissals.TryGetValue(f.FingerprintV2, out var d))
            {
                result.Add(f);
                continue;
            }
            if (IsNeverDismissed(f))
            {
                refusedFingerprints.Add(f.FingerprintV2);
                result.Add(f);
                continue;
            }
            result.Add(f with { IsSuppressed = true, SuppressionSource = SuppressionSource, SuppressionReason = d.Reason, DecidedBy = d.DecidedBy });
        }
        refused = refusedFingerprints.Count;
        return result;
    }

    /// <summary>
    /// True for a finding that no recorded dismissal applies to: a secret, a Blocker, a finding with no file, or an out-of-scope finding
    /// (<see cref="PrHygieneScopeIds.OutOfScopeId"/>), whose dismissal would cover the rule in that file for every later pull request.
    /// </summary>
    public static bool IsNeverDismissed(Finding f) =>
        SecretFindings.IsSecret(f)
        || f.Severity == Severity.Blocker || string.IsNullOrWhiteSpace(f.File)
        || PrHygieneScopeIds.IsOutOfScope(f.Id, f.Rule);

    /// <summary>The Info note for <paramref name="refused"/> dismissals that match a finding no dismissal applies to, or null when there are none.</summary>
    public static string? RefusedNote(int refused) => refused <= 0
        ? null
        : Prefix + (refused == 1 ? "1 dismissal matches" : $"{refused} dismissals match")
          + " a secret, Blocker, pull-request-level or out-of-scope finding and " + (refused == 1 ? "is" : "are") + " not applied; use a policy suppression";

    private static BaselineDecisionsResult NotRead(string why) => new() { Notes = [Prefix + why] };

    private static string? Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The JSON path of the first schema error, without the value it found, cut to 80 characters.
    private static string ErrorLocation(string error)
    {
        var colon = error.IndexOf(": ", StringComparison.Ordinal);
        var location = colon > 0 ? error[..colon] : "$";
        // An unknown property's name comes from the file, so an error about one names only the object that holds it.
        if (error.EndsWith(": property is not allowed", StringComparison.Ordinal) && location.LastIndexOf('.') > 0)
            location = location[..location.LastIndexOf('.')];
        return "at " + (location.Length > 80 ? location[..80] : location);
    }
}
