# Tracking dismiss and accept rates

To tune EIP thresholds and measure whether findings lead to changes, you can log **outcomes** when a PR is closed: whether it was merged and how many findings the last EIP run had.

For a per-finding view (fixed, suppressed, present at merge or close, with a fix rate per rule) the [trend report](wiki/Trend-report.md) derives outcomes from the run artefacts without a close-time job; the per-pull-request payload below is the lighter, separate path.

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

Add a job that runs when a PR is **closed**, downloads the last EIP run’s **run-summary** artifact for that PR, runs the outcome script, and uploads **eip-outcome.json** (or sends it to a dashboard, issue tracker or optional n8n webhook).

### Option A: Job in the caller repository

1. In the repository that runs EIP (for example **acme-orders-web**), add a workflow or job that triggers on `pull_request: closed`.
2. In that job:
   - **Download** the last EIP run’s run-summary artifact for this PR. Use [dawidd6/action-download-artifact](https://github.com/dawidd6/action-download-artifact) with `pr: ${{ github.event.pull_request.number }}` and the same artifact name your EIP job uses (e.g. `eip-run-summary`). If no artifact exists (e.g. PR was closed without a run), skip or exit 0.
   - **Checkout EIP** (e.g. to `.eip-repo`) so you have `.github/scripts/build-outcome-payload.sh`. Pass `token: ${{ secrets.EIP_REPO_READ_TOKEN }}` only when the caller's token cannot read EIP (private or another organisation); otherwise omit `token`.
   - **Run** the script with `MERGED=${{ github.event.pull_request.merged }}` and `EIP_RUN_SUMMARY_PATH` pointing to the downloaded run-summary (e.g. `run-summary.json` in the workspace).
   - **Upload** `eip-outcome.json` as an artifact (e.g. `eip-outcome`) or send it to your analytics pipeline.

Example (pseudo). Pin each third-party action to a full commit SHA with its version as a comment, and `ref:` to the full commit SHA of the latest release tag:

```yaml
on:
  pull_request:
    types: [closed]
jobs:
  record-outcome:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@<full-sha>  # v4.x
        with:
          persist-credentials: false
      - name: Download last EIP run-summary for this PR
        uses: dawidd6/action-download-artifact@<full-sha>  # v3.x
        with:
          name: eip-run-summary
          pr: ${{ github.event.pull_request.number }}
      - name: Checkout EIP (script)
        uses: actions/checkout@<full-sha>  # v4.x
        with:
          repository: IcodeNet/icode-engineering-intelligence-platform
          ref: <tag-commit-sha>  # the latest release tag, for example v1.2.0
          path: .eip-repo
          token: ${{ secrets.EIP_REPO_READ_TOKEN }}   # optional: only when the caller's token cannot read EIP
          persist-credentials: false
      - name: Build outcome payload
        env:
          MERGED: ${{ github.event.pull_request.merged }}
          EIP_RUN_SUMMARY_PATH: run-summary.json
        run: bash .eip-repo/.github/scripts/build-outcome-payload.sh
      - name: Upload outcome
        uses: actions/upload-artifact@<full-sha>  # v4.x
        with:
          name: eip-outcome-${{ github.event.pull_request.number }}
          path: eip-outcome.json
```

### Option B: Reusable workflow (EIP)

EIP provides **eip-record-pr-outcome.yml**. Use two jobs:

1. **Job 1 (on PR closed):** Download the last EIP run’s run-summary for this PR using [dawidd6/action-download-artifact](https://github.com/dawidd6/action-download-artifact) with `pr: ${{ github.event.pull_request.number }}` and your run-summary artifact name (e.g. `eip-run-summary`). Upload it as a new artifact (e.g. `run-summary-for-outcome`) so the next job can pass it.

2. **Job 2:** `uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-record-pr-outcome.yml@<ref>` with inputs `run_summary_artifact_name: run-summary-for-outcome`, `merged: ${{ github.event.pull_request.merged }}`, and, only when the caller's token cannot read EIP, the secret `eip-repo-token`. The reusable workflow downloads that artifact, runs the outcome script, and uploads **eip-outcome** (retention 90 days).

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
