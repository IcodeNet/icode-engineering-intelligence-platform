# Adoption 1: Observe

Run EIP on one repository in advisory mode. Nothing blocks a merge. The goal is to learn which rules are accurate for your code before anyone depends on them.

[Wiki home](Home.md) | Next: [Adoption 2: Enforce](Adoption-2-Enforce.md)

## Entry criteria

- One repository and a named owner who reads the findings.
- The caller workflow has all four permissions: `contents: read`, `pull-requests: write`, `issues: write`, `security-events: write`.
- The workflow input `advisory-only` is `true` and the EIP ref is a pinned tag or commit SHA.
- A team that prefers a step to a reusable workflow can run the composite action instead, with `advisory-only: "true"` and a pinned `eip-version`; see [Use as a step](../cross-repo-consumption.md#13-use-as-a-step). The caller then grants only the permissions of the steps it writes.

## Policy to switch on

Create `.github/eip/policy.yml`. Each section below is complete, because a section in your file replaces the whole base section.

```yaml
schemaVersion: "1.0"

gate:
  failThreshold: Blocker
  advisoryOnly: true
  pluginTimeoutSeconds: 30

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

architecture:
  forbiddenDependencies:
    - fromPrefix: src/ui
      toPrefix: src/server/db

testExpectation:
  enabled: true
  watchPathPrefixes: [src]
  testPathPrefixes: [tests]
  testFileNameRegexes: ["\\.(test|spec)\\.(ts|tsx)$"]

prRisk:
  enabled: true

ai:
  enabled: false

persistence:
  enabled: false

businessContext:
  enabled: false

incidentFeedback:
  enabled: false
```

Replace the example paths (`src/ui`, `src/server/db`, `src`, `tests`) with yours before you commit.

What each section does:

- `gate.advisoryOnly: true` means the gate always passes. Findings are still reported.
- `secretScan` matches the patterns against added lines. Keep the `patterns` list: without it the scan finds nothing.
- `architecture` flags a changed file under `fromPrefix` whose content contains the text `toPrefix`, or, with `matchMode: imports`, an added import that names `toPrefix`. Start with one or two rules.
- `testExpectation` raises a `Minor` finding when a change under a watched path has no matching test file change.
- `prRisk` scores the pull request on 14 deterministic dimensions and adds a risk label.
- AI, persistence, work-item checks and incident feedback stay off.

## What to measure

Download the `eip-run-summary` artefact from each run (`gh run download <run-id> -n eip-run-summary`) and read these fields in `run-summary.json`:

| Question | Field |
|----------|-------|
| Did the run succeed and how long did it take? | `PluginOutcomes[].Status`, `ExecutionDurationMs` |
| How many findings per pull request? | `ActiveFindings`, `CountsBySeverity` |
| Which rules produce them? | `CountsByRule`, `Trend.TopRecurringRules` |
| Which files attract them? | `Trend.TopFilesByFindings` |
| How many files were reviewed? | `ChangedFileCount` (every changed file) and `AnalysedFileCount` (that count less the files `paths.exclude` removed) |
| How much is suppressed? | `SuppressedFindings` |

Each `PluginOutcomes` entry has `Name`, `Status` (`success`, `failure` or `timeout`), `FindingCount` and `DurationMs`. In `findings.json`, read `findings[].SuppressionReason` for every suppressed finding.

```bash
jq '{pr: .PullRequestNumber, active: .ActiveFindings, suppressed: .SuppressedFindings, ms: .ExecutionDurationMs, rules: .CountsByRule}' run-summary.json
```

## Tune the noise

1. Review each rule's findings once with the code owners.
2. If a rule is accurate, keep it.
3. If a finding is a false positive in one place, suppress it with a reason and an expiry date. See [Policy cookbook: suppressions](Policy-cookbook.md#suppressions-with-expiry).
4. If a rule is wrong for the repository, change its threshold or turn the plugin off under `plugins`.

## Exit criteria

- About 20 pull requests (a rule of thumb) have run with all plugins reporting `success`.
- Each rule's findings have been reviewed once.
- Noisy rules are tuned, or suppressed with a reason and an expiry date.
- The team agrees that `Blocker` findings (leaked secrets by default) are trustworthy.

The [trend report](Trend-report.md) shows rule hits, files and gate results across runs and helps with the rule review.

Move on to [Adoption 2: Enforce](Adoption-2-Enforce.md).
