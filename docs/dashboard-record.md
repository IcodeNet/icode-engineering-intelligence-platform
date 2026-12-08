# Dashboard record

Every Review Host run writes `dashboard-record.json` next to `run-summary.json`. It is one compact, versioned record of the run that a dashboard can collect across many repositories. It is a stable projection of [`run-summary.json` and `findings.json`](artefact-schemas.md): it reuses their field names in lower camel case and their definitions, and its counts agree with `findings.json`.

- **Schema:** [`schemas/dashboard-record.schema.json`](../schemas/dashboard-record.schema.json), version 1.2, the field reference. The [versioning rules](schema-versioning.md) apply: read the major part of `schemaVersion` and ignore properties you do not know.
- **Artefact:** the reusable workflow uploads it as `<artifact-prefix>-dashboard-record`, and the composite action does the same when `upload-artifacts` is true and exposes its path as the `dashboard-record-path` output.
- **It never gates** and adds no finding.

## What it holds

| Property | From |
|----------|------|
| `schemaVersion` | The record's own version, `1.2` |
| `event` | The kind of run, from `GITHUB_EVENT_NAME`: `pull_request` (also `pull_request_target`), `merge_group` for a merge queue run, or `other` |
| `repository`, `pullRequest`, `headSha` | The repository, pull request number and head commit of the run; `pullRequest` is `null` on a `merge_group` run |
| `baseRef`, `runAttempt` | The base branch (`GITHUB_BASE_REF`) and the attempt of the workflow run (`GITHUB_RUN_ATTEMPT`); `null` outside a pull request or CI; `baseRef` is `null` on a `merge_group` run |
| `eipVersion`, `runId`, `timestamp`, `policySource` | The EIP build, the CI run id, the time of the run and where the repository policy was read from |
| `gate` | `result` is `pass` or `fail`, or `advisory` when the run cannot block a merge (`gate.advisoryOnly` or the advisory-only input); `gatePassed` is the gate decision |
| `riskTier`, `riskScore` | The PR risk tier and score |
| `counts` | Total, active, suppressed and dismissed findings; `baselineProvided`, and `newFindings` and `existingFindings` as in `run-summary.json` `Baseline` (active findings, EIP-Config and AI findings not counted), both `null` when no baseline was given; active findings by severity, by plugin (`sourcePlugin`, `Host` for host and configuration findings) and by category |
| `ai` | `enabled`, `status`, `provider`, `model`, `inputTokens`, `outputTokens`, `estimatedCost` and `currency` from the `Ai` audit |
| `reviewEffort` | `score` and `minutes` of the review effort estimate, or `null` |
| `mergeRisk` | `level` and `sha` of the [merge risk](wiki/Policy-cookbook.md#merge-risk) (from `MergeRisk` of `run-summary.json`, which has it since schema 1.10; `mergeRisk` is in `dashboard-record.json` since schema 1.1): the level, `Critical`, `High`, `Moderate`, `Low` or `Minimal`, and the 40-character SHA of the commit it covers (`null` when the run had no valid head commit SHA). Its reasons stay in `run-summary.json`. `null` when `report.mergeRisk.enabled` is false. A reader of dashboard record 1.0 finds no `mergeRisk` and treats it as absent |
| `templates` | `status` and `files` of the [template drift check](wiki/Policy-cookbook.md#template-drift) (from `Templates` of `run-summary.json`, which has it since schema 1.11; `templates` is in `dashboard-record.json` since schema 1.2): `status` is `InSync`, `Drifted`, `Missing`, `NotUsed` (no `templates` section in the policy) or `Unknown` (a file could not be read); each entry of `files` has `path`, `kind` (`pull-request-template` or `issue-form`), `source` (`policy` or `repo-file`), `status` and `reason` (`base-unavailable`, `too-large`, `no-required-section` or `null`), as in [Template drift](artefact-schemas.md#template-drift). A reader of dashboard record 1.1 finds no `templates` and treats it as absent |
| `details` | One entry per finding, or `null` (see below) |

## Details

`details` lists every finding of the run, suppressed ones included: `id`, `fingerprint` (the v2 fingerprint), `rule`, `severity`, `file`, `line`, `status` (`new` or `existing`), `suppression` (`null` for an active finding, otherwise `policy`, `inline` or `decision`), `sourcePlugin` and `message`. The entries are sorted by file, line, rule, fingerprint and id, so the same run gives the same file.

The policy key `dashboard.details` turns the list off:

```yaml
dashboard:
  details: false   # default true: the record has counts only, and details is null
```

A value that is not a boolean is reported as an Info `EIP-Config` finding and the list stays on. See [Booleans](wiki/Policy-cookbook.md#booleans).

## What it never holds

- **No secret text.** A `SecretScan` finding and an ingested secret-scanner result ([Secret findings](artefact-schemas.md#secret-findings)) appear in `details` with `message` set to `null`.
- **Messages as in `findings.json`.** A message is the redacted text of `findings.json`, on one line.
- **No pull request text or people.** The record has no pull request title, description, author or reviewer login.
- **Normalised strings.** Every string has invisible, bidirectional and control characters removed and stays on one line.

The reusable [dashboard aggregate](dashboard-aggregate.md) workflow gathers these records across an organisation's repositories into one dataset in a private repository of the organisation.
