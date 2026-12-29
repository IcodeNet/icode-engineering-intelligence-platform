# Artefact schemas

EIP's runs and reports write JSON artefacts that dashboards, follow-on workflows and the reporting module read. Six of them have a published JSON Schema (draft 2020-12) in the [`schemas/`](../schemas/findings.schema.json) folder of this repository. A consumer can validate what it reads, generate types from the schema, or read the schema as the field reference.

| Artefact | What it is | Schema file | Schema version |
|----------|------------|-------------|----------------|
| `findings.json` | Run metadata and every finding of the run, suppressed ones included | [`schemas/findings.schema.json`](../schemas/findings.schema.json) | 1.8 |
| `run-summary.json` | Digest of one run: gate result, counts, PR risk, trend aggregates, AI audit, baseline comparison, organisation policy, analysis limits, run cost, review effort, pre-merge checks, merge risk, template drift, overrides, security surface with the callers and operators line | [`schemas/run-summary.schema.json`](../schemas/run-summary.schema.json) | 1.17 |
| `routing.json` | Reviewers suggested from CODEOWNERS; written on every run, with an empty `suggestedReviewers` when CODEOWNERS yields no match | [`schemas/routing.schema.json`](../schemas/routing.schema.json) | 1.8 |
| `baseline.json` | The v2 fingerprints of the active findings, published from the default branch and read as `EIP_BASELINE_PATH` | [`schemas/baseline.schema.json`](../schemas/baseline.schema.json) | 1.0 |
| `dashboard-record.json` | One compact record of the run for a dashboard: counts, gate, risk, AI usage and, unless `dashboard.details` is false, one entry per finding ([Dashboard record](dashboard-record.md)) | [`schemas/dashboard-record.schema.json`](../schemas/dashboard-record.schema.json) | 1.2 |
| `repo-health-week.json` | The numbers of one weekly repo health report (scores, recommended actions, delivery flow, blockages, quality and stability, repeated issues and hotspots, file checks, and the earlier weeks the trends were read from), uploaded as the `repo-health-week` artefact of the repo health workflow and kept in the issue as a hidden block ([The repo health week document](repo-health-week.md)) | [`schemas/repo-health-week.schema.json`](../schemas/repo-health-week.schema.json) | 1.5 |

`ReviewHost --fix` (the fix proposal command: the host entry, part 3a of step 3 of [AI autofix](design/ai-autofix.md#rollout-steps), which is delivered as the opt-in [AI fix command](fix-command.md)) writes two files of its own, not part of a review run: `fix-proposals.json` ([`schemas/fix-proposals.schema.json`](../schemas/fix-proposals.schema.json)) and `fix-summary.json` ([`schemas/fix-summary.schema.json`](../schemas/fix-summary.schema.json)), both at version 1.0 with PascalCase property names ([Fix proposal command](../review-host/README.md#fix-proposal-command)).

The baseline decisions file that `/eip dismiss` and `/eip accept` write is an input, not a run artefact; its schema is [`schemas/baseline-decisions.schema.json`](../schemas/baseline-decisions.schema.json) (version 1.1), and the Review Host validates the file against it ([Baseline decisions](baseline-decisions.md)). The record file of one tick on a setting box of the dashboard controls issue is not a run artefact either; its schema is [`schemas/controls-record.schema.json`](../schemas/controls-record.schema.json) (version 1.1, [Setting boxes](dashboard-controls.md#setting-boxes)).

`setup-status.json` (the Setup status rows, `schemaVersion` 1.0) has no published schema and is for people and dashboards, not a stable contract. `routing.json` carries the same version constant as `findings.json`. `results.sarif` follows SARIF 2.1.0 and `report.md` is for people, so neither has a schema file here. The sections of `report.md` that no JSON artefact carries, such as the [change type](wiki/Policy-cookbook.md#change-type) line and the [related issues](wiki/Policy-cookbook.md#related-issues) list, change no schema version. The reporting module also writes `outcomes.json` and `trend-report.json`; they are described in [Trend report](wiki/Trend-report.md) and have no schema file. `trend-report.json` is schema 1.2 and has a `ruleHealth` section (a reader of 1.x ignores a section it does not know), and the docs facts guard checks the version against `reporting/trend/aggregate.py`. [Schema versioning](schema-versioning.md) lists the version of every artefact and the compatibility rules. The policy file has its own schema, [`review-host/policy/policy.schema.json`](../review-host/policy/policy.schema.json).

Each schema carries its version in `x-eip-schemaVersion`, repeats it in the description, and names itself in `$id`, for example `https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/schemas/findings.schema.json`. The `master` copy is the unreleased head. To validate against the schema of a release, read the file from the release tag instead.

The sets of values that the descriptions list (severities, statuses, reason codes) are documentation. The schemas do not validate them with `enum`, so that a later minor version can add a value.

## Property names

The schemas describe the files exactly as the Review Host writes them, so the casing differs between files and, inside `findings.json`, between properties.

- `findings.json`: the run metadata is lower camel case (`schemaVersion`, `runId`, `pullRequest`, `prRiskMetrics`). A finding mixes both: `Id`, `Rule`, `Message`, `File`, `Category`, `Line`, `Suggestion`, `Confidence`, `Fingerprint`, `RuleDocUrl`, `IsSuppressed`, `SuppressionReason` and `SuppressionSource` are PascalCase; `severity`, `fingerprintV2`, `status`, `sourcePlugin`, `advisoryOnly`, `fix`, `decidedBy`, `secret`, `blocksAtAnySeverity`, `standardCategory` and `fixEffort` are lower camel case. The nested blocks `pluginOutcomes` and `prRiskMetrics` use PascalCase property names; `policy`, `eip` and `suggestions` use lower camel case.
- `run-summary.json`: every property is PascalCase, at every level.
- `routing.json`, `baseline.json` and `dashboard-record.json`: lower camel case.

Property names are case-sensitive in the schemas. A property that does not apply is written as `null`, not left out, except `fix` (only when a finding has a fix), `decidedBy`, `secret` and `blocksAtAnySeverity` (only when they apply, as their sections below say) and `suggestions` (only when the policy sets `review.suggestions.enabled`). The schemas allow `null` where the writer can write it and list as `required` only what every run writes.

## Versioning

The full rules, with the version of every artefact, the previous-major promise and the deprecation notice, are in [Schema versioning](schema-versioning.md). In short:

Each artefact has a version `<major>.<minor>` in its `schemaVersion` (`SchemaVersion` in `run-summary.json`).

- **A minor version adds.** It adds optional properties, or a new optional block, and changes nothing that exists: names, types and meanings stay as they are.
- **A major version breaks.** It removes or renames a property, changes a type or the meaning of a value, or changes casing.
- **The schema of a version describes that version.** A schema file lists every property the writer emits at that version, and the top level of each schema sets `additionalProperties: true`, so a file from a later minor version of the same major still validates.

How a consumer matches versions:

1. Read the major part of the version and accept the majors you support. Do not compare the whole string: a reader that requires `1.3` rejects `1.4` for no reason.
2. Ignore properties you do not know, and read a value you do not know from a documented set (a `Status`, a reason code, a rule id) as unknown instead of failing.
3. Treat a property that you need but that the file lacks as absent. Only the properties that a schema lists as `required` are always there. Where a property is not in the first version of its artefact, its description in the schema names the version (for example `AnalysedFileCount`, since 1.4, and `Limits`, since 1.5).

The reporting module follows these rules. The trend report reads `findings.json` and `run-summary.json` of major 1 and counts a run with any other major as degraded (`findings-schema-unsupported`, `summary-schema-unsupported`) instead of reading it. A shell check on the major looks like this:

```bash
jq -e '(.schemaVersion | split(".")[0]) == "1"' findings.json
```

## Dismissed findings

A finding that a recorded dismissal suppresses (since `findings.json` 1.5) has `IsSuppressed` true, `SuppressionSource` `decision`, the reason of the dismissal in `SuppressionReason` and the reviewer's login in `decidedBy`. `decidedBy` is present only on such a finding. A dismissed finding does not gate and does not count as active, like any suppressed finding; `status` still says whether it is `new` or `existing` against the baseline. A reader of 1.4 sees it as a suppressed finding with an unknown source. See [Baseline decisions](baseline-decisions.md).

## Secret findings

A finding from a dedicated secret scanner that is read through [SARIF ingest](wiki/Ingest-scanner-results.md#secret-scanners) has `secret` true in `findings.json` (since 1.6). `secret` is present only when it is true and is a boolean. The built-in `SecretScan` check does not write it; a reader identifies those findings by `Rule` and `sourcePlugin` `SecretScan`. A secret finding is treated alike whichever way it is marked:

- no recorded dismissal applies to it, and `/eip dismiss` refuses it;
- `results.sarif` never records a suppression for it, whatever suppressed it in the run;
- an `eip-ignore-file` marker does not suppress it (a policy suppression, read from the base commit, can);
- `gate.newFindingsOnly` does not exempt it when it is in the baseline;
- no fix is written on its line, and no suggestion is posted for it.

A reader of 1.5 or earlier does not see `secret` and treats the finding as an ordinary ingested finding.

## Findings that block at any severity

A finding of a pull request rule in `error` mode has `blocksAtAnySeverity` true in `findings.json` (since 1.7). The pull request rules are the `prHygiene` rules `title`, `description`, `linkedWorkItem` and `linkedIssue` ([PR hygiene](wiki/Policy-cookbook.md#pr-hygiene)); `error` mode means the policy sets `prHygiene.<rule>.mode: error`. `blocksAtAnySeverity` is present only when it is true and is a boolean.

Such a finding fails a gating run whatever its severity: the severity test against `gate.failThreshold` (the lowest severity that fails the run) and the `gate.newFindingsOnly` exemption (which lets a finding already in the baseline pass) do not apply to it. It still does not block when the gate is advisory, when the finding is suppressed, or when `advisoryOnly` is true (for example `plugins.PrHygiene.advisoryOnly: true`). A finding of a rule in `warning` mode has `advisoryOnly` true instead and never blocks.

A reader of 1.6 or earlier does not see `blocksAtAnySeverity`. To tell whether a finding blocked the run, read `run-summary.json` (the gate result) rather than comparing `severity` with the threshold.

## Finding category and fix effort

Every finding in `findings.json` (since 1.8) has a `standardCategory`, what kind of problem it is, and a `fixEffort`, how much work the fix is. Both come from fixed lists and fixed rules in `FindingTaxonomy` (`review-host/src/ReviewHost.Core/FindingTaxonomy.cs`), never from AI. The free-text `Category` that each check sets stays as it is, next to them. `report.md` shows both on a line under the message of each finding, for example `Category: Maintainability · Fix effort: Moderate`, and the [Prompt for AI agents](wiki/Policy-cookbook.md#prompt-for-ai-agents) shows them after the severity, for example `Minor · Maintainability · Moderate | PrRisk: ...`. The findings table at the top of the pull request comment does not show them yet; the Findings list of the comment, which is the list of `report.md`, does.

The categories are:

| Category | What it covers |
|----------|----------------|
| Functional correctness | The code may not do what it should: a changed contract, its callers, a deleted path, a likely bug |
| Security | A secret, a dependency, an unpinned action or another way into the system |
| Maintainability | Code that is harder to read, change or own: complexity, size, layering |
| Performance | Code that may be slow or use too much |
| Tests | A missing test or missing test coverage for the change |
| Documentation | Missing documentation, such as doc comments |
| Configuration | The EIP policy, the scanner set-up or a run of EIP itself |
| Governance | A team or organisation rule: pull request text, work items, ownership, templates, custom rules, the AI use inventory |
| Not checked | EIP has no entry for the rule: a scanner rule read through SARIF ingest, or an AI rule that names no category |

The fix efforts are `Quick win` (a fix of a few lines, or one that EIP proposes as a patch), `Moderate` (a focused change, such as a test to write or a function to split) and `Larger change` (a change across a design or a large function, such as splitting a pull request).

### The rule table

A finding is looked up by its key: the rule id, except for these cases. A `PrRisk` or `DependencyReview` finding is looked up by its finding id, such as `PrRisk-BlastRadius` or `DependencyReview-DeniedLicence`, because one rule holds findings of different kinds. A custom rule (`Custom-<id>`) uses the key `Custom-*`. An AI review finding (id `AICodeReview-<n>`) uses its rule when the rule starts with `AI-` and is in the table, else `AI-*`. An ingested scanner result (id `SarifIngest-...`) uses `SarifIngest:incomplete` when it says the results were not fully read (its rule ends with `.ingest-incomplete` and it always gates, so a scanner rule of that name does not count), `SarifIngest:secret` for a secret, else `SarifIngest:other`. A key that is not in the table gives `Not checked` and `Moderate`.

| Key | Category | Fix effort in the table |
|-----|----------|-------------------------|
| `SecretScan` | Security | Moderate (remove the value and rotate it) |
| `ActionPinning` | Security | Quick win |
| `DependencyReview-Changes`, `DependencyReview-DeniedPackage` | Security | Moderate |
| `DependencyReview-DeniedLicence`, `DependencyReview-LicenceNotAllowed` | Governance | Moderate (a licence policy decision) |
| `DependencyReview-UnknownLicence` | Governance | Quick win |
| `ArchitectureBoundary`, `CrossRepo-BoundaryViolation` | Maintainability | Moderate |
| `Portability` | Functional correctness | Quick win |
| `TestExpectation`, `ChangedLineCoverage` | Tests | Moderate |
| `WorkItemLinkage` | Governance | Quick win |
| `WorkItemContext` (EIP cut the work item context short) | Configuration | Quick win |
| `PrHygiene-Title`, `PrHygiene-Description`, `PrHygiene-WorkItem`, `PrHygiene-LinkedIssue` | Governance | Quick win |
| `PrHygiene-Scope` | Governance | Moderate |
| `PrHygiene-Docstrings` | Documentation | Moderate |
| `AiInventory`, `Templates`, `EIP-Policy-Lock` | Governance | Quick win |
| `EIP-Config` | Configuration | Quick win |
| `PluginFailure` | Configuration | Moderate |
| `Custom-*` | Governance | Quick win |
| `PrRisk-FunctionComplexity` | Maintainability | Moderate, or Larger change by the effort rules below |
| `PrRisk-CyclomaticComplexity`, `PrRisk-CognitiveComplexity`, `PrRisk-ConditionalLogic`, `PrRisk-BranchingLogic`, `PrRisk-NestingDepth`, `PrRisk-ComponentComplexity`, `PrRisk-HotspotChurn` | Maintainability | Moderate |
| `PrRisk-ChangedFilesOver`, `PrRisk-DiffLinesOver` | Maintainability | Larger change (split the pull request) |
| `PrRisk-BlastRadius`, `PrRisk-InterfaceChangeRisk`, `PrRisk-DataApiDependency`, `PrRisk-DeletesUnderPath`, `PrRisk-RiskUnknowns`, `PrRisk-RiskScore` | Functional correctness | Moderate |
| `PrRisk-TestImpactGap` | Tests | Moderate |
| `PrRisk-OwnershipDispersion` | Governance | Moderate |
| `PrRisk-DimensionSkipped` | Configuration | Quick win |
| `AI-Security` | Security | Moderate |
| `AI-BugRisk` | Functional correctness | Moderate |
| `AI-Performance` | Performance | Moderate |
| `AI-Maintainability` | Maintainability | Moderate |
| `AI-Style` | Maintainability | Quick win |
| `AI-*` | Not checked | Moderate |
| `SarifIngest:incomplete` | Configuration | Moderate |
| `SarifIngest:secret` | Security | Moderate |
| `SarifIngest:other` | Not checked | Moderate |

The `AI-` rule ids are the ones the built-in AI review prompt asks the model to use. AI review stays advisory whatever its category.

### The effort rules

The fix effort in the table then gives way to two rules, in this order:

1. A finding with a deterministic patch (`fix` in `findings.json`, such as a custom rule with a `replacement`) is a `Quick win`, whatever the table says.
2. A function over its per-function limits (`PrRisk-FunctionComplexity`) is a `Larger change` when its worst metric is more than 1.5 times its limit, and `Moderate` otherwise. At half as much again as the limit, one extracted helper can no longer bring the function under it, so the fix is a redesign of the function rather than one step. The worst metric is the one with the highest value divided by its limit, among cyclomatic complexity, cognitive complexity, conditionals, branches and nesting depth. With the default limit of 15, a cyclomatic complexity of 22 is `Moderate` and 23 is a `Larger change`; with the nesting limit of 5, a depth of 7 is `Moderate` and 8 is a `Larger change`.

A test (`FindingTaxonomyTests.EveryRuleInTheSource_HasATableEntry`) reads the Review Host source and fails when a rule has no entry. It reads every `Rule =` assignment and the rule argument of every call to `PrHygieneSkill.Make` (the helper that takes the rule as a parameter; also a call that names the type with its namespace, a call without the type in a file that imports it with `using static`, a call through a type alias (a second name for the type, such as `using PH = ReviewHost.Skills.PrHygieneSkill;` then `PH.Make(...)`, also a `global using` alias from another file), and a call with type arguments, such as `Make<T>(...)`), resolving a string literal or a string constant, every constant whose name holds `Rule`, and every literal `PrRisk-` and `DependencyReview-` finding id. A string constant is a bare name declared in the same file or `TypeName.Const`, where `TypeName` is the type that declares it; a member of an instance, such as `x.Rule`, is never read as a constant. It also fails on a `Rule =` value it cannot resolve and on an interpolated `PrRisk-` or `DependencyReview-` id, except for a short list of expressions, each allowed only in its own file: the `rule` parameter inside `PrHygieneSkill.Make`, whose callers are checked instead, and expressions where the rule comes from the policy, a scanner or the AI model, so a new rule cannot ship without a category. A call inside a comment or a string is not read, and in a file with `using static` that declares a `Make` method of its own, a call without the type names that method and is not read. A keyword before `Make`, such as `return` or a query keyword such as `select` or `where`, is not read as the return type of a declaration. It also counts the `PrHygieneSkill.Make(` calls of each file and fails, naming the file and the likely causes, when it could read fewer of them, for example a call whose first argument holds brackets. A constant declared after a nested type is read as a member of the nested type, so naming it with the outer type is reported as unresolved: the scan fails rather than reading a wrong id.

A reader of 1.7 or earlier does not see `standardCategory` or `fixEffort`.

## Code Scanning annotations

`results.sarif` has no schema file here, but its run carries the annotation budget (`report.annotations.minSeverity`) in the run property `eip/annotationBudget`:

```json
"properties": { "eip/annotationBudget": { "minSeverity": "Minor", "heldBack": 3 } }
```

`minSeverity` is the lowest severity that `results.sarif` carries (`Info`, `Minor`, `Major` or `Blocker`; the default is `Minor`) and `heldBack` is the number of findings of the run that it leaves out: those below `minSeverity` and those with no file. They stay in `findings.json`, `report.md` and the comment, so a consumer that needs every finding reads `findings.json`. The count is in the SARIF run and not in `run-summary.json`, so the version of `run-summary.json` does not change.

### File locations in `results.sarif`

The `artifactLocation.uri` of a result, and of its fix, is the file's path from the root of the repository, with `/` between folders. Each byte of the name outside the unreserved characters of RFC 3986 (the letters A to Z and a to z, the digits, `-`, `.`, `_` and `~`) is written as `%` and two hex digits, so a path made only of those characters is written as it is:

| File | `artifactLocation.uri` |
|---|---|
| `src/app.ts` | `src/app.ts` |
| `src/a b.cs` | `src/a%20b.cs` |
| `src/café.cs` | `src/caf%C3%A9.cs` |
| `src\a.cs` (a backslash in the name) | `src%5Ca.cs` |
| a name that is not valid UTF-8, with the byte 0xFF (git writes it `"src/bad\377.js"`) | `src/bad%FF.js` |

A reader that decodes the URI gets the file's real name, bytes included. SARIF ingest reads each of these back to the same file, also a name that is not valid UTF-8 and holds a literal `%` and two hex digits (`src/a%2541%FF.js`). A name with a control character, such as a tab, is written too (`%09`), but ingest refuses a location with a control character and counts it as refused, so such a result is not read back. When two changed files give locations that decode to the same text (that lossy name and a file literally named `src/a%41%FF.js`), a result there is reported under both, and no `eip-ignore` marker applies to it.

### Suppressions in `results.sarif`

A finding that is suppressed stays in `results.sarif` and carries the SARIF 2.1.0 `suppressions` array, so a SARIF consumer that reads suppressions can tell it from an active finding. The array has one entry:

```json
"suppressions": [
  {
    "kind": "external",
    "status": "accepted",
    "justification": "Synthetic value in a test fixture",
    "properties": { "eip/source": "decision", "eip/decidedBy": "acme-reviewer" }
  }
]
```

| `SuppressionSource` (`findings.json`) | `kind` | Origin |
|---|---|---|
| `policy` | `external` | A `suppressions` rule of the policy |
| `decision` | `external` | A recorded dismissal in the [baseline decisions file](baseline-decisions.md) |
| `override` | `external` | A person [overrode a pre-merge check](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request) for one commit with `/eip override`; the reason holds the login and the short commit |
| `inline` | `inSource` | An `eip-ignore` or `eip-ignore-file` marker in the changed file |

- `status` is always `accepted`.
- `justification` is the suppression reason, which is untrusted text. It has control, bidirectional and zero-width characters removed, credential shapes replaced by `***` (`PolicySecretMasker.Hide`), and is cut to 200 characters (`...` marks a cut). It is absent when no text is left.
- `properties["eip/source"]` is the `SuppressionSource` and `properties["eip/decidedBy"]` is the login of the reviewer of a `decision` (control characters removed, at most 100 characters). Both are present only when they apply.
- A secret finding (a `SecretScan` finding or an ingested secret-scanner result, see [Secret findings](#secret-findings)) and a `Blocker` finding never carry `suppressions`, whatever suppressed them in the run; they stay active for every SARIF consumer. A finding with no file is not in `results.sarif`.
- A suppressed result keeps its `level` and location and stays in the run. The annotation budget applies to it like any other result.

GitHub's [SARIF support for code scanning](https://docs.github.com/en/code-security/code-scanning/integrating-with-code-scanning/sarif-support-for-code-scanning) page does not list `suppressions` among the supported `result` properties, so Code Scanning accepts the property and shows the result as it shows any other. The gate, `run-summary.json` and the comment do not count a suppressed finding as active; a repository that wants a suppressed finding closed in Code Scanning dismisses the alert there. `findings.json` is the record of every suppression.

## Analysis limits

`run-summary.json` has a `Limits` array (since 1.5) that lists where the analysis of the run was limited. It is always written, and is an empty array when nothing was limited. Each entry has `Area` (the part of the analysis, for example `PrRisk.BlastRadius`, `PrRisk.HotspotChurn`, `SarifIngest`, `SafeFileReader`, `AI`, `CustomRules`, `Paths`, `Diff`, `Report.CallView` or `Report.CallerImpact`), `Kind`, `Detail` (one sentence) and `Count` (how many files, results or commits were affected, or `null`). `Kind` is one of:

| Kind | Meaning |
|------|---------|
| `cap` | A fixed limit stopped further work: the count or the sample that was read is a lower bound. |
| `skip` | A part of the analysis, or some files, were not analysed at all (a dimension left out of the time budget, a file too large to read). |
| `timeout` | A time limit stopped the work. |
| `truncated` | An input or an output was cut to fit a length limit (the diff sent to the AI review, a scanner file with more results than are read, a shallow history). |
| `excluded` | Files were left out on purpose by the policy (`paths.exclude`). |

A consumer reads a `Kind` it does not know as unknown. The array holds at most 50 entries, the last one included, sorted by `Area`, `Kind` and `Detail`; when more than 50 distinct entries were recorded, the first 49 in that order are listed and the last entry (`Area` is `Limits`) says how many were not listed. `report.md`, the pull request comment and the job summary list the same entries under "Analysis limits", and show nothing when the array is empty. See [Why does my report say analysis was limited?](wiki/Troubleshooting.md#why-does-my-report-say-analysis-was-limited).

## AI redactions

`Ai.Redactions` counts the replacements made before an AI call by the text they came from: `Diff`, `PrTitle`, `PrBody`, `WorkItems` and, since 1.8, `PathNotes` (the `ai.pathNotes` sent with the prompt and the file names listed with them). `Timeouts` counts texts replaced whole by `[REDACTED:timeout]`. A reader of an earlier minor version ignores `PathNotes`.

## Run cost

`run-summary.json` has a `Cost` object (since 1.6) that is always written. It records what the run cost in time and bytes, so a trend or a dashboard can show how long the review takes and how large its artefacts are.

| Property | Meaning |
|----------|---------|
| `HostDurationMs` | The Review Host's own wall clock in milliseconds, from the start of the run to the end of the artefact writing (before `run-summary.json` is written). It is not the job duration: it leaves out the steps before and after the host (checkout, build, upload, comment). The time of each plugin is `PluginOutcomes[].DurationMs`. |
| `JobStartedAt` | When the job started, as an ISO 8601 UTC string such as `2030-01-01T09:58:00Z`. The first step of the reusable workflow sets `EIP_JOB_STARTED_AT` and the host reads it. `null` when the variable is unset (a host run outside the workflow, the composite action), is not a UTC timestamp ending in `Z`, or is more than a minute in the future. The time before the first step (runner start-up and the wait for a runner) is not included. |
| `JobElapsedMsAtHostEnd` | Milliseconds from `JobStartedAt` to the end of the host's artefact writing; `null` when `JobStartedAt` is `null`. The job duration is longer, because the steps after the host still run. |
| `ArtefactBytes` | Total size in bytes of the files in the host's output directory when the host built the summary, `run-summary.json` itself not counted. It is known before the upload. The size of the uploaded artefacts can differ: the upload compresses, and the workflow copies files and adds others. |

A reader that needs the whole job duration takes it from the workflow run (the GitHub API reports the start and end of the run and of each job). A reader of version 1.5 or earlier finds no `Cost` and treats it as absent.

## Review effort

`run-summary.json` has a `ReviewEffort` object (since 1.7): a score from 1 to 5 and an estimated review time in minutes, so a reviewer can plan the review before opening the diff. It is deterministic and never gates a merge. It is `null` when `report.reviewEffort.enabled` is `false` (see [Review effort](wiki/Policy-cookbook.md#review-effort)) or the run had no diff (no base or head commit). The pull request comment shows it in its header line after the risk, for example `**Effort:** 2/5 (~35 min)`, and leaves it out when the object is missing or `null`.

The estimate reads the analysed files (after `paths.exclude`) and the diff. Documentation, binary and config-only files, lock files and generated files (`*.Designer.*`, `*.g.*`, `*.generated.*`, protobuf output, minified scripts and styles, source maps) do not count, so their lines count as zero: a large documentation or config change scores 1. Deleted files and files over the size limit are not analysed and add nothing. CI definitions and dependency manifests count, as in hotspot churn. Each signal adds points:

| Signal | Points |
|--------|--------|
| `Lines`: weighted lines (below) | 1 over 50, 2 over 200, 3 over 500, 4 over 1000, 5 over 2000 |
| `Files`: counted files | 1 over 15, 2 over 30 |
| `Modules`: distinct first two directory levels of the counted files (`src/orders`; the root is one module) | 1 over 3, 2 over 5 |
| `Hotspot`: the PR risk hotspot churn dimension reached its threshold and a counted file changed | 1 |
| `NoTests`: a file with a source code extension changed and no test file did (a dependency or CI-only change does not earn it) | 1 |

The weighted lines (since 1.16) are the source lines, plus a quarter (0.25) per test line, plus a fifth (0.2) per moved line. Most test lines are arrange and assert lines that repeat one pattern, so a reviewer reads them much faster than new logic. A moved line needs only a check that it arrived unchanged. A moved line is a removed line whose text, after trimming white space, is added again in a counted file of the same change (the same file or another one), and that added copy: one moved pair is two moved lines. A line that only changed its indentation counts as moved too; in Python, and in YAML files the estimate counts, such as CI workflow files, indentation changes what a line means, so a re-indented line there can change behaviour and still weighs only a fifth. Blank lines and lines of fewer than 3 characters or with no letter or digit, such as `}` or `});`, never count as moved. When a text is removed more often than it is added, or the other way round, only as many copies as are on the smaller side are moved: the copies in source files first, then those in test files, and among files of one kind the first in the order of the changed file list and the diff. Lines of files that do not count are not matched. A deleted file is not analysed, so code moved out of a deleted file into another file, such as a new one, is not matched either: its added copies weigh 1 (or a quarter in a test file), which errs towards more minutes, not fewer. A moved line of a test file weighs a fifth, not a quarter. Before 1.16 every changed line weighed 1.

The score is 1 for 0 points, 2 for 1 to 2, 3 for 3 to 4, 4 for 5 to 6 and 5 for 7 or more. The minutes are 5, plus 0.1 per weighted line, plus 1 per counted file, rounded up to a multiple of 5 and at most 240; an exact multiple of 5 stays as it is. For example, 304 source lines and 566 test lines in 3 files are 304 + 0.25 × 566 = 445.5 weighted lines and 5 + 44.55 + 3 = 52.55 minutes, which is shown as 55. The minutes follow the lines and files, not the score, so a high score that comes from modules, a hotspot or a missing test can come with few minutes, and a long change with tests can score 3 with a long estimate. A test file is one that a stack of `testExpectation.stacks` recognises, or a file under a `test`, `tests`, `__tests__` or `spec` directory, or named `test_*`, `test-*`, `*.test.*` or `*.spec.*`. The weights are in `ReviewEffortWeights` in the Review Host.

| Property | Meaning |
|----------|---------|
| `Score` | 1 to 5. |
| `Minutes` | The estimated review time, a multiple of 5 from 5 to 240. |
| `Points` | The sum of the points of `Drivers`. |
| `LinesAdded`, `LinesRemoved` | The lines of the counted files. |
| `SourceLines`, `TestLines`, `MovedLines` | The same lines split by kind (since 1.16): source lines weigh 1, test lines 0.25 and moved lines 0.2. The three add up to `LinesAdded + LinesRemoved`. |
| `WeightedLines` | `SourceLines + 0.25 × TestLines + 0.2 × MovedLines`, a number with at most two decimals (since 1.16). The minutes and the `Lines` band read it. |
| `Files`, `SkippedFiles` | The analysed files that count, and those that do not. |
| `Modules` | The distinct modules of the counted files. |
| `TestsChanged`, `Hotspot` | The two yes-or-no signals. `Hotspot` is `false` when PR risk did not run. |
| `Drivers` | The signals that added points, most points first: `Signal` (`Lines`, `Files`, `Modules`, `Hotspot` or `NoTests`; a reader treats another value as unknown), `Points` and `Detail` (one sentence). With test or moved lines, the `Lines` sentence names the weighted lines and the split, for example "445.5 weighted lines from 870 changed lines (+767 -103): 304 source lines, 566 test lines at a quarter." Empty when no signal added a point. |

A reader of version 1.6 or earlier finds no `ReviewEffort` and treats it as absent. A reader of version 1.15 or earlier finds no `SourceLines`, `TestLines`, `MovedLines` or `WeightedLines`, and treats them as absent.

## Pre-merge checks

`run-summary.json` has a `PreMergeChecks` object (since 1.9), always written by the Review Host. It lists every pre-merge check, the rows of the [pre-merge checks](wiki/Policy-cookbook.md#pre-merge-checks) table, with the result of this run, so that a follow-on workflow can act on each check without reading `report.md`. It is written whatever `report.preMergeChecks.enabled` says, because that key only controls the table in `report.md`. It never adds a finding and never affects the gate.

| Property | Meaning |
|----------|---------|
| `CheckRunsEnabled` | `true` when the effective policy sets `report.checkRuns.enabled: true`, which asks for one GitHub check run per pre-merge check; `false` by default. It is written out because `run-summary.json` records only hashes of the policy (`Policy.Sha256`), not its values. The Review Host creates no check run itself; the opt-in workflow [`eip-check-runs.yml`](cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml) reads this object and makes them, one for each check it names. That includes `docstrings` (the `Docstring coverage` check, which counts the changed functions that have a doc comment), whose check run is **EIP pre-merge: Docstring coverage**. |
| `Checks` | One entry per pre-merge check, in the order `title`, `description`, `linked-work-item`, `linked-issue`, `scope` (since 1.12), `docstrings` (since 1.15), including the checks that are off. |

Each entry of `Checks` has five properties. None of them holds the pull request title, the description or a finding message.

| Property | Meaning |
|----------|---------|
| `Id` | The check id, the short fixed name of the check: `title` (the policy rule `prHygiene.title`), `description` (`prHygiene.description`), `linked-work-item` (`prHygiene.linkedWorkItem`), `linked-issue` (`prHygiene.linkedIssue`, [Linked issue state](wiki/Policy-cookbook.md#linked-issue-state)), `scope` (`prHygiene.scope`, [Changes in scope](wiki/Policy-cookbook.md#changes-in-scope); since 1.12) or `docstrings` (`prHygiene.docstrings`, [Docstring coverage](wiki/Policy-cookbook.md#docstring-coverage); since 1.15). Lower-case letters, digits and hyphens. |
| `Title` | The name of the check in the table: `PR title`, `PR description`, `Linked work item`, `Linked issue state`, `Changes in scope` or `Docstring coverage`. |
| `Mode` | How the check treats its findings ([Modes](wiki/Policy-cookbook.md#modes)): `off` (the check does not run), `warning` (its findings never block a merge), `error` (its findings block a gating run at any severity) or `severity` (the check is on through `enabled: true` without `mode`, so a finding blocks only at or above `gate.failThreshold`). |
| `Result` | `pass` (the check ran and found nothing), `fail` (a finding of the check blocks the merge), `warning` (the check found a problem that does not block the merge), `not-run` (the check is on but did not run, for example because the run had no pull request title, the linked issue check could not read an issue, the scope check has no areas or no declared scope to judge, or the docstring check could not parse the changed source or, with no finding, read only the first 200 of the changed files) or `off` (the mode is `off`). |
| `Reason` | One fixed sentence that says why, the same as the Why column of the table; for a check that is off, "The check is off in the policy, so it did not run." |

`fail` and `warning` use the same test as the gate (`GateLogic.Blocks` in `review-host/src/ReviewHost.Core/GateLogic.cs`), so the results cannot disagree with the gate. Later minor versions can add checks and values: read an `Id`, `Mode` or `Result` you do not know as unknown. A reader of version 1.8 or earlier finds no `PreMergeChecks` and treats it as absent; a reader of version 1.11 or earlier finds four checks, with no `scope` entry, and a reader of version 1.14 or earlier finds no `docstrings` entry. The `Reason` of the `docstrings` entry holds counts, such as "Doc comments on 4 of 5 changed functions (80%), which meets the policy minimum of 80%.", and never a function name.

```json
"PreMergeChecks": {
  "CheckRunsEnabled": false,
  "Checks": [
    { "Id": "title", "Title": "PR title", "Mode": "error", "Result": "fail", "Reason": "The title is shorter than the policy minimum, so it blocks the merge." },
    { "Id": "description", "Title": "PR description", "Mode": "warning", "Result": "pass", "Reason": "The description meets the policy minimum length." },
    { "Id": "linked-work-item", "Title": "Linked work item", "Mode": "off", "Result": "off", "Reason": "The check is off in the policy, so it did not run." },
    { "Id": "linked-issue", "Title": "Linked issue state", "Mode": "warning", "Result": "not-run", "Reason": "The issue could not be read, so the check did not decide." },
    { "Id": "scope", "Title": "Changes in scope", "Mode": "off", "Result": "off", "Reason": "The check is off in the policy, so it did not run." },
    { "Id": "docstrings", "Title": "Docstring coverage", "Mode": "warning", "Result": "warning", "Reason": "Doc comments on 1 of 2 changed functions (50%), below the policy minimum of 80%, but it does not block the merge." }
  ]
}
```

## Merge risk

`run-summary.json` has a `MergeRisk` object (since 1.10): the [merge risk](wiki/Policy-cookbook.md#merge-risk) of the run, one level that says how careful the merge of the reviewed commit should be, with every reason. It is `null` when the policy sets `report.mergeRisk.enabled: false`. It never adds a finding and never affects the gate. `dashboard-record.json` carries the level and the commit as `mergeRisk` (since 1.1), and the reusable workflow and the composite action expose them as the outputs `merge-risk` and `merge-risk-sha`.

| Property | Meaning |
|----------|---------|
| `Level` | `Critical` (do not merge), `High` (merge only after a careful review), `Moderate` (a normal review is needed), `Low` (a light review is enough) or `Minimal` (nothing found). The rules of each level are in [Levels](wiki/Policy-cookbook.md#levels). |
| `Sha` | The 40-character commit SHA (the full hexadecimal id of the commit) that the level covers: the pull request head commit, or the merge group head commit in a merge queue run. `null` when the run had no valid head commit SHA. |
| `Reasons` | Every reason, highest level first and then in the order of the rules. Each has a `Code` and a `Text`, a fixed sentence with counts that never holds the pull request title, the description or a finding message. `report.md` shows the first 3. |

| Code | Level | Text, for example |
|------|-------|-------------------|
| `gate-failed-policy` | Critical | The merge gate fails because the repository policy file was refused. (It names each policy reason that applies: a refused repository policy file, an organisation policy that could not be used, or a lock violation under `lockViolation: block`.) |
| `secret-findings` | Critical | 1 active secret finding. |
| `blocker-findings` | Critical | 2 active Blocker findings. |
| `policy-lock-findings` | Critical | 1 active EIP-Policy-Lock finding: the repository policy changes a setting that the organisation policy locks. |
| `risk-tier-high` | High | PR risk tier is High (score 90 of 100). |
| `blocking-findings` | High | 1 active finding blocks the merge gate. |
| `check-failed` | High | The PR title check failed, so it blocks the merge. |
| `gate-failed` | High | The merge gate fails. (Only when the gate fails and no other rule gives High or Critical, so the level never says less than `GatePassed`.) |
| `risk-tier-medium` | Moderate | PR risk tier is Medium (2 PR risk findings; no score). |
| `major-findings` | Moderate | 2 active Major findings do not block the merge gate. |
| `check-warning` | Moderate | The PR description check gave a warning. (Not for a check whose only findings are suppressed: that counts as a pass.) |
| `check-not-run` | Moderate | The linked work item check did not run, so it decided nothing. |
| `minor-findings` | Low | 3 active Minor findings. |
| `risk-tier-low` | Minimal | PR risk tier is Low (score 20 of 100). |
| `check-overridden` | Moderate | The scope check was overridden by rita-reviewer. (One reason for each check that a person [overrode for this pull request](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request); it is never lower than Moderate, so the [auto-merge recipe](wiki/Adoption-2-Enforce.md), which merges at Minimal or Low only, does not merge a pull request with an override on its own: a person decided that the check may pass.) |
| `nothing-found` | Minimal | No active finding above Info, and every pre-merge check passed or is off. |
| `risk-not-measured` | none | PR risk was not measured, because the PR risk check is off or did not finish. Always last; the line in `report.md` shows it as its own sentence, "PR risk was not measured." |

A `risk-tier-*` reason names where the tier comes from: the risk score from 0 to 100, or, without a score, the count of active PR risk findings. Later minor versions can add codes: read a `Code` you do not know as unknown. A reader of version 1.9 or earlier finds no `MergeRisk` and treats it as absent.

```json
"MergeRisk": {
  "Level": "Moderate",
  "Sha": "1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b",
  "Reasons": [
    { "Code": "risk-tier-medium", "Text": "PR risk tier is Medium (score 64 of 100)." },
    { "Code": "major-findings", "Text": "2 active Major findings do not block the merge gate." },
    { "Code": "check-warning", "Text": "The PR description check gave a warning." }
  ]
}
```


## Security surface

`run-summary.json` has a `SecuritySurface` object (since 1.14): the [security surface](wiki/Policy-cookbook.md#security-surface) of the change, a rating of `Low`, `Medium` or `High` for how much of what guards the system the change touches, with every signal that fired. It is `null` when the policy sets `report.securitySurface.enabled: false`. It never adds a finding and never affects the gate. A reader of 1.13 or earlier finds no `SecuritySurface` and treats it as absent.

| Property | Meaning |
|----------|---------|
| `Level` | `High` (a High signal, or three or more signals of any level), `Medium` (one or two signals, none High) or `Low` (no signal). |
| `Signals` | Every signal that fired, High signals first and then in the order of the table below. Each has a `Code`, the `Level` it gives on its own (`High` or `Medium`), a `Count` of the files, lines or findings it counts, and a `Text`, a fixed sentence with that count that never holds a file name, pull request text or a finding message. An empty array means `Low`. |
| `CallerImpact` | Whether callers and operators need to change anything (since 1.17); see [Callers and operators](#callers-and-operators). |

| Code | Level | What it counts | Text, for example |
|------|-------|----------------|-------------------|
| `sensitive-paths` | Medium | Changed source or config files whose path has a word about auth, crypto, secrets or permissions | 2 changed files have a path about auth, crypto, secrets or permissions. |
| `workflow-access` | High or Medium | Added or removed `permissions:`, `secrets:`, `${{ secrets.X }}` or `pull_request_target` lines in a workflow file, a deleted workflow file included; High when an added line grants write access, passes every secret (`secrets: inherit`) or adds the `pull_request_target` trigger | 2 workflow lines add or remove `permissions:`, `secrets:` or `pull_request_target`, and 1 added line grants write access, passes every secret or adds the `pull_request_target` trigger. |
| `network-or-process` | Medium | Added lines of source files, not tests, that make a network call or start a process | 1 added source line makes a network call. |
| `new-dependency` | Medium | Dependency manifests and lockfiles with added lines, together with the lockfiles that the dependency review (when it ran) lists added packages for, once per file | 1 dependency manifest or lockfile has added lines or added packages, so the change may add a dependency. |
| `ownership-or-policy` | High | Changed CODEOWNERS files, the repository policy file and files under `.github/eip/` | 1 CODEOWNERS or policy file changes, so who reviews or what EIP checks may change. |
| `unpinned-actions` | Medium | Active `ActionPinning-Unpinned` findings of the [action pinning check](wiki/Policy-cookbook.md#action-pinning) | 1 action reference is not pinned to a full commit SHA. |

### Callers and operators

`SecuritySurface.CallerImpact` (since 1.17) says whether the people who call or run the code need to change anything: the [callers and operators](wiki/Policy-cookbook.md#callers-and-operators) line under the security surface block of `report.md`. It is never `null` when `SecuritySurface` is set. It never moves the rating and never affects the gate. A reader of 1.16 or earlier finds no `CallerImpact` and treats it as absent. The schema states the bounds with `minimum`: 1 for each `Count` and 0 for `Total`.

| Property | Meaning |
|----------|---------|
| `Changes` | Every kind of change that was found, in the order of the table below. Each has a `Code`, a `Count` (at least 1) of the signatures, inputs, keys, names or files it counts, and a `Text`, a fixed phrase with that count that never holds a file name, key, variable name or line of the change. An empty array means "no change needed". |
| `Total` | The sum of the counts, as the line shows it ("2 changes"), never below `0`; `0` means no change needed. |
| `AiReading` | "AI reading: not checked (AI review is off)." or, with AI review on, "AI reading: not checked (the AI review does not read the impact on callers and operators)." |

| Code | What it counts | Text, for example |
|------|----------------|-------------------|
| `public-signature` | Added lines that change a public interface or signature, the interface change count of PR risk | 1 changed public interface or signature |
| `action-required-input` | New inputs of an action or reusable workflow (its secrets included) with `required: true` | 1 new required input of an action or reusable workflow |
| `action-input-becomes-required` | Inputs that were there and get `required: true` | 1 input of an action or reusable workflow that becomes required |
| `action-removed-input-or-output` | Input, output and secret names that are removed and not added back | 1 removed or renamed input or output of an action or reusable workflow |
| `policy-key` | Keys of a policy file and properties of a JSON Schema file that are removed and not added back, keys under a removed key counted with it | 1 removed or renamed key of a policy file or schema |
| `new-environment-variable` | Environment variable names that the changed code starts to read, and keys added to an example environment file | 1 environment variable that the changed code starts to read |
| `removed-environment-variable` | Environment variable names that the changed code stops reading, and keys removed from an example environment file | 1 environment variable that the changed code stops reading |
| `configuration` | Changed configuration files | 1 changed configuration file |
| `deployment` | Changed deployment files | 1 changed deployment file |
| `database-migration` | Changed database migrations | 1 database migration |

A reader treats a code it does not know as unknown, so a later minor version can add codes.
## Template drift

`run-summary.json` has a `Templates` object (since 1.11) on every run: the result of the [template drift check](wiki/Policy-cookbook.md#template-drift), which compares the files that the `templates` policy section manages (the pull request template and the issue forms) with the policy, as they are at the base commit. Without a `templates` section it is `{ "Status": "NotUsed", "Files": [] }`. It never affects the gate. `dashboard-record.json` carries the same values in lower camel case as `templates` (since 1.2). A reader of version 1.10 or earlier finds no `Templates` and treats it as absent.

| Property | Meaning |
|----------|---------|
| `Status` | `NotUsed` (no `templates` section, or every path in it was refused), otherwise the first of `Unknown`, `Missing` and `Drifted` that any file has, otherwise `InSync`. The statuses are explained in [Template drift](wiki/Policy-cookbook.md#template-drift). |
| `Files` | Each managed file: the pull request template first, then the issue forms in the order bug, feature, chore. Empty when `Status` is `NotUsed`. |
| `Files[].Path` | The path relative to the repository root, from `templates.pullRequest.path` or `templates.issueForms.directory`. |
| `Files[].Kind` | `pull-request-template` or `issue-form` (a GitHub issue form). |
| `Files[].Source` | `policy` when EIP writes the file from the policy, or `repo-file` when the repository's own template is the definition (`templates.pullRequest.source: repo-file`). |
| `Files[].Status` | `InSync`, `Drifted`, `Missing` or `Unknown`. |
| `Files[].Reason` | A reason code when the status alone does not say why, otherwise `null`: `base-unavailable` (the base commit is not in the checkout, so the file was not read; Analysis limits has a `Templates` entry), `too-large` (the file is over 512 KB, so it was not read: `Drifted` for a file EIP writes, `Unknown` for the repository's own template) or `no-required-section` (the repository's own template has no required section, so it is `Drifted`). Later minor versions can add codes: read a code you do not know as unknown. |

```json
"Templates": {
  "Status": "Missing",
  "Files": [
    { "Path": ".github/pull_request_template.md", "Kind": "pull-request-template", "Source": "policy", "Status": "InSync", "Reason": null },
    { "Path": ".github/ISSUE_TEMPLATE/bug.yml", "Kind": "issue-form", "Source": "policy", "Status": "Missing", "Reason": null }
  ]
}
```

## Overrides

`run-summary.json` has an `Overrides` array (since 1.13) on every run: one entry for each `/eip override` comment that the run judged, [applied or refused](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request), oldest comment first, at most 50. It is an empty array when the policy has not turned overrides on (`prHygiene.overrides.enabled`) or no comment held the command. An entry never holds the text of the comment: the reason that the person wrote stays in the comment, which the entry links to. A reader of version 1.12 or earlier finds no `Overrides` and treats it as an empty array.

| Property | Meaning |
|----------|---------|
| `Check` | The check id the comment names (`title`, `description`, `linked-work-item`, `linked-issue`, `scope` or `docstrings`), written in this canonical form whatever spelling the comment used. `unknown` when the comment names none of the six, for example a secret check or the organisation lock, which have no id and cannot be overridden. |
| `By` | The GitHub login of the person who commented. |
| `CommentId` | The number of the comment. |
| `CommentUrl` | The link to the comment on the run's GitHub server, or `null` when the run does not know the repository. |
| `HeadSha` | The 40-character commit SHA that the run judged the override against: the pull request's head commit. A merge queue run judges against the head of the queued pull request, read from GitHub, not against the queue's own commit. An override is valid only for the commit it names, so a new push gives a new run and a new value here. |
| `Status` | `applied` (the findings of the check are suppressed, with `SuppressionSource` `override` in `findings.json`) or `refused`. |
| `ReasonCode` | Why a refused override was refused, otherwise `null`. See the table below. |

| `ReasonCode` | Meaning |
|--------------|---------|
| `not-approver` | The person has write access but is not allowed: not in `allowedUsers`, no approving review of this commit, and not a code owner of a changed file. |
| `is-author` | The person opened the pull request. Nobody overrides their own pull request. |
| `no-write-access` | The person has no write access to the repository, or the run could not read it. An approving review does not make up for this, because anybody can leave one on a public repository. |
| `not-overridable` | The check is not in `prHygiene.overrides.checks`, the comment names no pre-merge check, or the check has a secret or a Blocker finding. |
| `check-off` | The check is off in the policy, so there is nothing to override. |
| `bad-commit` | The commit in the comment is not 12 to 40 hexadecimal characters. |
| `stale-head` | The commit in the comment is not the head commit of this run, so a push has happened since. |
| `edited` | The comment was edited after it was written. |
| `no-confirmation` | The command workflow did not confirm the comment for this commit (see [commands](eip-commands.md#override-a-check-for-one-pull-request)). |
| `team-unresolved` | A code owner is a team and the run could not read the team's members (no `org-read-token`), so it cannot tell whether the person is in it. |
| `fork` | The pull request comes from a fork. Overrides never apply there. |
| `cleared` | A later `/eip override-clear` ended the override. |
| `comments-capped` | The pull request has more than 1,000 comments, so a later `/eip override-clear` may not have been read; no override is applied. |

Later minor versions can add codes: read a `ReasonCode` you do not know as unknown. The run also lists a limit under [Analysis limits](#analysis-limits), in the area `PrHygiene.Overrides`, when it could not read the comments, the permission of a person or a team (`override-unavailable`, `override-permission-unavailable`, `override-comments-capped`, `override-entries-capped`), or when the 30-second limit for these reads ran out (`override-unavailable`). What is refused depends on the code: with `override-unavailable` no override is applied, with `override-comments-capped` none is applied for comments and no approval counts for reviews, with `override-permission-unavailable` only the override of the person whose permission could not be read is refused, and with `override-entries-capped` only the older comments that were not judged are left out. A check in `error` mode whose override was refused keeps blocking.

```json
"Overrides": [
  {
    "Check": "scope",
    "By": "rita-reviewer",
    "CommentId": 1001,
    "CommentUrl": "https://github.com/acme-co/acme-orders-web/pull/7#issuecomment-1001",
    "HeadSha": "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678",
    "Status": "applied",
    "ReasonCode": null
  }
]
```

## Validating an artefact

Any validator for draft 2020-12 reads the schema files. With the Python `jsonschema` package:

```python
import json
import jsonschema

schema = json.load(open("schemas/findings.schema.json"))
jsonschema.validate(json.load(open("findings.json")), schema)
```

A file that fails validation is not necessarily wrong: a writer from a later major version fails a schema of the earlier major. Check the major first.

## How the schemas are kept true

- `ArtefactSchemaTests` (in `review-host/src/ReviewHost.Tests`) writes artefacts with the host's writers, with every optional block present and with none, and checks that they validate against the schema files, that the schema lists every property the writer emits, and that every property the schema lists is emitted. A property added to a writer without a schema entry, or left in a schema after the writer drops it, fails the test.
- `.github/scripts/check-doc-facts.py` compares the `x-eip-schemaVersion` and the `$id` of each schema file with the version constant and the path in the repository, and the versions that the documentation states.
- `.github/scripts/tests/test_artefact_schemas.py` checks that every schema file is well formed and that every property has a description.

A writer change that adds a property raises the minor version of the artefact in the writer, in the schema file (`x-eip-schemaVersion`, the description of the new property) and in [`review-host/VERIFICATION.md`](../review-host/VERIFICATION.md). A change that breaks a consumer raises the major version.
