# Tracking dismiss and accept rates

**Deprecated.** The [trend report](wiki/Trend-report.md#per-finding-outcomes) derives per-finding outcomes (fixed, suppressed, present at merge or close, with a fix rate per rule) from the run artefacts, with no close-time job. Use it for new set-ups. The per-pull-request outcome workflow below (`eip-record-pr-outcome.yml`) is kept for callers that already use it. It has not been verified in a live run ([Verification status](verification-status.md)).

The path records one **outcome** per closed pull request: whether it was merged and how many findings the last EIP run had.

## Data model

- **Per run:** EIP already writes `run-summary.json` (finding counts, gate result, run id, PR number, repo). This is the “pre-merge” snapshot.
- **Outcome:** When a PR is **closed** (merged or not), you can record an **eip-outcome** payload that combines the last run’s summary with the merge result. That gives you: “PR had N findings, merged yes/no,” which you can aggregate later to compute accept/dismiss rates and tune thresholds.

## Outcome payload schema

The script `.github/scripts/build-outcome-payload.sh` produces **eip-outcome.json** with:

| Field | Type | Description |
|-------|------|-------------|
| schemaVersion | string | "1.0" |
| repository | string | From run-summary (e.g. owner/repo) |
| pullRequestNumber | number | PR number |
| merged | boolean | Whether the PR was merged (true) or closed without merge (false) |
| headSha | string | PR head SHA at last run |
| runId | string | EIP run id |
| timestamp | string | ISO8601 from run-summary |
| recordedAt | string | ISO8601 when outcome was recorded |
| activeFindings | number | Count of non-suppressed findings at last run |
| gatePassed | boolean | Gate result at last run |
| countsBySeverity | object | e.g. { "Info": 2, "Minor": 1 } |
| countsByRule | object | e.g. { "PrRisk-RiskScore": 1 } |

## How to enable outcome recording

### Reusable workflow

The workflow `eip-record-pr-outcome.yml` runs when a PR is **closed**, takes the last EIP run’s run-summary artefact for that PR, runs the outcome script and uploads **eip-outcome.json**. A caller uses two jobs:

1. **Job 1 (on PR closed):** Download the last EIP run’s run-summary for this PR using [dawidd6/action-download-artifact](https://github.com/dawidd6/action-download-artifact), pinned to a full commit SHA, with `pr: ${{ github.event.pull_request.number }}` and your run-summary artifact name (e.g. `eip-run-summary`). Upload it as a new artifact (e.g. `run-summary-for-outcome`) so the next job can pass it.

2. **Job 2:** `uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-record-pr-outcome.yml@<ref>` with `<ref>` set to the full commit SHA of a release tag and inputs `run_summary_artifact_name: run-summary-for-outcome`, `merged: ${{ github.event.pull_request.merged }}`, `eip-ref` (the EIP ref that supplies the outcome script: pass the same commit SHA as the `<ref>` of the `uses:` line; empty takes the script from the EIP default branch, which is not pinned), and, only when the caller's token cannot read EIP, the secret `eip-repo-token`. The reusable workflow downloads that artifact, runs the outcome script, and uploads **eip-outcome** (retention 90 days).

## Using the data

- **Artifacts:** Download eip-outcome artifacts periodically and aggregate (e.g. merged vs not merged by activeFindings bucket, or by rule).
- **Dashboards:** load eip-outcome.json into a dashboard, or post it to an HTTP endpoint (an n8n webhook is an optional extra).
- **Threshold tuning:** Use “PRs with N+ findings merged” vs “PRs with N+ findings closed unmerged” to adjust policy thresholds (e.g. `warnIfRiskScoreOver`).

## Script usage

From the repo root (where run-summary.json is or will be):

```bash
export MERGED=true   # or false
export EIP_RUN_SUMMARY_PATH=run-summary.json   # optional, default run-summary.json
export EIP_OUTCOME_OUTPUT=eip-outcome.json      # optional
bash .github/scripts/build-outcome-payload.sh   # or path to EIP repo script
```

If run-summary.json is missing or Python is not available, the script exits 0 and does not write an output file.
