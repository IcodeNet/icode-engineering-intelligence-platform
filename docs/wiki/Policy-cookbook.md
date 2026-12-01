# Policy cookbook

Working policy sections to copy into `.github/eip/policy.yml`. Each snippet is complete and uses keys the Review Host reads.

[Wiki home](Home.md)

## How the overlay works

The effective policy is the EIP base policy ([review-host/policy/policy.yml](../../review-host/policy/policy.yml)) plus your repository policy. The merge works per top-level section:

- **A section in your file replaces the whole base section.** Keys are not merged. A key you leave out takes the default of the code that reads the section, not the value in the base policy.
- A section you leave out uses the base section.
- The sections are `gate`, `architecture`, `secretScan`, `testExpectation`, `prRisk`, `suppressions`, `inlineSuppressions`, `plugins`, `ai`, `persistence`, `crossRepo`, `businessContext` and `incidentFeedback`.
- `EIP_POLICY_OVERLAY=false` (or `no`, `off`, `0`) makes the host read only your file. See [Booleans](#booleans).

Defaults that matter when you write a section:

| Section | Key you must set | Default when the section is present and the key is absent |
|---------|------------------|-----------------------------------------------------------|
| `secretScan` | `patterns` | No patterns, so nothing is scanned |
| `testExpectation` | `enabled` | Off |
| `ai` | `enabled` | Off |
| `persistence` | `enabled` | Off |
| `crossRepo` | `enabled` | Off |
| `businessContext` | `enabled` | Off |
| `incidentFeedback` | `enabled` | Off |
| `businessContext` | `workItemRequireRef`, `fetchFullContext` | Off (both are opt-in) |
| `gate` | `advisoryOnly` | `true` (advisory) |

The run log lists which sections come from your repository and which from the base.

## Booleans

One parser reads every policy boolean, and the `EIP_POLICY_OVERLAY` environment variable.

- **Accepted spellings:** `true`/`false`, `yes`/`no`, `on`/`off` and `1`/`0`, in any case, with surrounding spaces ignored. `enabled: 0` therefore disables `secretScan` and `prRisk`, and `enabled: 1` enables a section.
- **An unrecognised value** (for example `fasle` or `maybe`) takes the fallback for its key group and produces one Info `EIP-Config` finding: `<key>: '<value>' is not a boolean; using <fallback>`. The finding never gates.

| Key group | Unrecognised value means |
|-----------|--------------------------|
| `gate.advisoryOnly`, `secretScan.enabled`, `prRisk.enabled`, `prRisk.dimensions.analyzers.<n>.enabled`, `plugins.<n>.enabled`, `businessContext.workItemLinkCheckEnabled` | `true` |
| `testExpectation`, `ai`, `persistence`, `crossRepo`, `incidentFeedback` and `businessContext` `enabled`; `businessContext.workItemRequireRef` and `fetchFullContext`; `plugins.<n>.advisoryOnly` | `false` |
| `inlineSuppressions.enabled` | `false`: inline markers are ignored |
| `EIP_POLICY_OVERLAY` | `true`: the overlay stays on, and the same Info `EIP-Config` finding names the variable |

A missing key, a key with no value (`enabled:`), and an unset or blank `EIP_POLICY_OVERLAY` take the documented default and produce no finding. The documented default for `inlineSuppressions.enabled` is `true`. The finding echoes at most 40 characters of the value, with control characters, newlines, bidirectional and zero-width characters and line separators shown as `?`, because the policy can come from a pull request.

## Validation and editor completion

The host checks the merged policy once per run against the list of sections and keys it reads. Each problem becomes one Info `EIP-Config` finding, never a failure, and the loaders read the policy as before:

- `Policy: unknown section 'secretScann'; ignored`
- `secretScan.enabeld: unknown key; ignored`
- `gate: expected a map, found a list; using the default`
- `prRisk.warnIfRiskScoreOver: 'high' is not a whole number; using the default`

Boolean text that is not a boolean is reported as described under [Booleans](#booleans). Echoed names and values are cut to 40 characters and stripped of control characters.

[review-host/policy/policy.schema.json](../../review-host/policy/policy.schema.json) is a JSON Schema (draft 2020-12) of the same sections and keys. With the YAML extension for VS Code (`redhat.vscode-yaml`), add a modeline as the first line of `.github/eip/policy.yml` for completion, hover text and underlining of unknown keys:

```yaml
# yaml-language-server: $schema=https://raw.githubusercontent.com/IcodeNet/icode-engineering-intelligence-platform/master/review-host/policy/policy.schema.json
```

Pin the URL to a release tag or commit SHA to match the `eip-ref` you run. A local copy works too: `# yaml-language-server: $schema=../../path/to/policy.schema.json`.

## Architecture boundaries

`fromPrefix` selects changed files by whole path segments, case-insensitively. `toPrefix` is plain text: a file is flagged when its content contains that exact, case-sensitive text. The check does not resolve imports.

```yaml
architecture:
  forbiddenDependencies:
    - fromPrefix: src/ui
      toPrefix: src/server/db
    - fromPrefix: packages/web/src
      toPrefix: 'from "node:'
    - fromPrefix: src/domain
      toPrefix: Microsoft.EntityFrameworkCore
```

Each violation is a `Major` finding with the rule `ArchitectureBoundary`. For boundaries that should only advise, use the `crossRepo` section, whose findings are `Minor`:

```yaml
crossRepo:
  enabled: true
  repositories: []
  forbiddenCrossings:
    - fromPrefix: src/ui
      toPrefix: acme-payments-internal
```

## Test expectations

When a changed file is under a `watchPathPrefixes` entry, at least one changed file must lie under a `testPathPrefixes` entry and match a `testFileNameRegexes` entry (a file name regex; with no regexes, any file under the test prefix counts). Otherwise EIP raises one `Minor` finding.

```yaml
testExpectation:
  enabled: true
  watchPathPrefixes: [src, packages/api/src]
  testPathPrefixes: [tests, packages/api/tests]
  testFileNameRegexes:
    - "\\.(test|spec)\\.(ts|tsx|js|jsx)$"
    - "Tests?\\.cs$"
```

## Secret scan

The scan matches each regex against added lines of the diff. The default severity is `Blocker`. Keep the built-in patterns and add your own, because the section replaces the base list, and the same list drives redaction before any AI call.

```yaml
secretScan:
  enabled: true
  severity: Blocker
  patterns:
    - id: aws-access-key
      regex: "AKIA[0-9A-Z]{16}"
    - id: github-pat
      regex: "ghp_[A-Za-z0-9]{36,}"
    - id: slack-token
      regex: "xox[baprs]-[A-Za-z0-9-]{10,}"
    - id: private-key
      regex: "-----BEGIN (RSA|EC|OPENSSH|PRIVATE) KEY-----"
    - id: acme-live-key
      regex: "acme_live_[A-Za-z0-9]{24}"
```

The scan is regex-based. It does not detect secrets by entropy.

## Suppressions with expiry

A policy suppression matches a finding by rule and, optionally, by file glob. The glob supports `**` (any path) and `*` (any characters except `/`). A suppression with `expires` stops matching after that date (the expiry day itself still matches). Always write `reason` and `expires` as a quoted ISO date: an unparseable date is read as no expiry.

```yaml
suppressions:
  - rule: SecretScan
    file: tests/fixtures/**
    reason: Synthetic credentials used by the fixture loader
    expires: "2027-06-30"
  - rule: ArchitectureBoundary
    file: src/ui/screens-pending/**
    reason: Screens awaiting migration to the API client
    expires: "2027-03-31"
  - rule: TestExpectation
    reason: Prototype folder has no test harness yet
    expires: "2027-01-31"
```

`rule` is the finding rule: `SecretScan`, `ArchitectureBoundary`, `TestExpectation`, `PrRisk`, `CrossRepo-BoundaryViolation`, `WorkItemLinkage` or `*` for any rule. A finding with no file (such as `TestExpectation`) cannot match a rule that has a `file` glob, so leave `file` out for those.

For one line of code, use an inline marker on the line or on the line above it:

```text
// eip-ignore:PrRisk
# eip-ignore:SecretScan
/* eip-ignore:* */
```

An inline marker matches a finding by file and line number, so it works only for findings that carry a line number. `ArchitectureBoundary` and `TestExpectation` findings have none: use a policy suppression for them. `SecretScan` reports the position among the added lines of the file, which equals the file line only for a new file; use a policy suppression with a `file` glob for secrets in modified files.

### Turn inline markers off for gating

A pull request can add `eip-ignore` markers to the files it changes, so in gating mode a pull request can silence its own findings. `inlineSuppressions.enabled: false` makes the host ignore every inline marker. Policy suppressions still apply, and they come from the policy file, which the workflow reads from the base commit by default.

```yaml
inlineSuppressions:
  enabled: false
```

- The setting is its own section because `suppressions` is a list, so a `suppressions.allowInline` key has no place in it.
- A missing section or key means `true`: inline markers suppress. A value that is not a boolean means `false`, so a misspelt switch never leaves markers active (see [Booleans](#booleans)).
- When markers are ignored, the report carries one Info `EIP-Config` finding with the number of ignored markers. It never gates.
- The base policy sets `enabled: true`. Set `false` in your repository policy when the gate blocks merges. Write the whole `inlineSuppressions` section, as shown above.
- `policy-source: head`, and the advisory `head-fallback` used when the base has no policy file, read the policy from the pull request, so a pull request can edit its own `inlineSuppressions` switch. Use the default `policy-source: base` for gating runs.

Suppressed findings are excluded from the gate and from the active counts. They stay in `findings.json` with `IsSuppressed`, `SuppressionReason` and `SuppressionSource` (`policy` or `inline`).

## Advisory versus gating

The gate fails when the worst active finding is at or above `failThreshold`. Both the policy and the workflow must be set to block (see [Adoption 2](Adoption-2-Enforce.md)).

Advisory rollout:

```yaml
gate:
  failThreshold: Blocker
  advisoryOnly: true
  pluginTimeoutSeconds: 30
```

Block on `Major` and above, keep two plugins advisory:

```yaml
gate:
  failThreshold: Major
  advisoryOnly: false
  pluginTimeoutSeconds: 30

plugins:
  PrRisk:
    enabled: true
    advisoryOnly: true
  TestExpectation:
    enabled: true
    advisoryOnly: true
```

Turn a plugin off:

```yaml
plugins:
  IncidentCorrelation:
    enabled: false
  WorkItemLinkage:
    enabled: false
```

Plugin names are `ArchitectureBoundary`, `SecretScan`, `TestExpectation`, `PrRisk`, `CrossRepoBoundary`, `WorkItemLinkage`, `IncidentCorrelation` (a stub that emits no findings), `AICodeReview` and `ReasoningStub`. AI plugins are always advisory; `advisoryOnly: false` on them is ignored.

## Risk thresholds and critical paths

Keys you leave out take the same defaults as the base policy.

```yaml
prRisk:
  enabled: true
  warnIfChangedFilesOver: 40
  warnIfDiffLinesOver: 1200
  warnIfDeletesUnderPaths: [src/payments]
  warnIfRiskScoreOver: 70
  criticalPathPrefixes: [src/payments, src/auth]
  apiPathIndicators: [api, client, controller, contract, openapi]
  dimensions:
    analyzers:
      BlastRadius: { enabled: true }
      HotspotChurn: { enabled: false }
  weights:
    componentComplexity: 0.12
    filesTouched: 0.16
    conditionalLogic: 0.12
    branchingLogic: 0.10
    cyclomaticComplexity: 0.14
    dataApiDependency: 0.12
    testImpact: 0.14
    riskUnknowns: 0.10
```

## Work-item references

Opt in to an `Info` finding when a pull request names no work item (`#123` or `AB#456`):

```yaml
businessContext:
  enabled: true
  workItemLinkCheckEnabled: true
  workItemRequireRef: true
  fetchFullContext: false
```

## Planned, not built

- Custom rules written in policy (a regex rule with a path scope, severity and suggestion). Use `architecture`, `crossRepo` and `secretScan.patterns` today.
- Organisation-level policy inheritance. Each repository carries its own sections today.
