# Trend report

The trend report shows how a repository's EIP runs change from week to week. It reads the run summaries and findings that the review workflow uploads, aggregates them and writes a Markdown report, a static HTML dashboard and a JSON file. It informs people and never blocks a pull request.

[Wiki home](Home.md)

## What it reports

| Section | Source | Content |
|---------|--------|---------|
| Gate result by week | `GatePassed`, `Timestamp` | Runs, passed, failed and pass rate for each week (Monday to Sunday, UTC), with empty weeks shown |
| Risk tiers | `PrRiskMetrics`, `Trend` | Runs and average risk score for each tier |
| Top rules | `findings.json`, else `CountsByRule` | Active findings and runs affected for the busiest rules |
| Top files | `findings.json`, else `Trend.TopFilesByFindings` | Active findings and runs affected for the busiest files |
| Suppressions and advisory findings | `findings.json`, `SuppressedFindings` | Suppressed findings by source, advisory and gating active findings |
| AI review | `Ai` block | Runs by status (`completed`, `skipped`, `failed`, `disabled`, `unrecorded`), skip and failure reasons, token totals and estimated cost per currency |
| Baseline comparison | `Baseline` block | New, existing and resolved findings over the runs that compared against a baseline |
| Data quality | the reader | Runs that were skipped and why, and runs read from the run summary alone |

A run counts when its `run-summary.json` has a supported schema (major version 1), a timestamp and a gate result. Older schema versions are read for the fields they have. A `findings.json` that is missing, too large, unreadable or of an unsupported schema leaves the run in the report with rule and file counts taken from its run summary, and the run appears under data quality. Files that come from a run summary's own top-file list cover only the ten busiest files of each run, and the report says how many runs that affects.

## Run it from a workflow

`eip-trend-report.yml` is a reusable workflow. Call it on a schedule from the repository that runs the review:

```yaml
name: EIP trend report
on:
  schedule:
    - cron: "0 9 * * 1"
  workflow_dispatch:

jobs:
  trend:
    uses: <org>/<eip-repo>/.github/workflows/eip-trend-report.yml@<ref>
    with:
      eip-ref: <ref>
      days: 28
      artifact-prefix: eip
      create-issue: false
    permissions:
      contents: read
      actions: read
      issues: write
```

| Input | Default | Meaning |
|-------|---------|---------|
| `days` | `28` | Days of runs to report on (1 to 90) |
| `artifact-prefix` | `eip` | The `artifact-prefix` of the review workflow; the report reads `<prefix>-run-summary` and `<prefix>-findings` |
| `create-issue` | `false` | Open an issue with the Markdown report |
| `eip-ref` | empty | Tag or commit SHA that the report scripts are taken from; use the same value as in `uses:` |

Without `create-issue`, the Markdown report goes to the job summary and the workflow uploads the `<prefix>-trend-report` artefact with `trend-report.md`, `trend-report.html` and `trend-report.json` for 30 days. Download it and open the HTML file in a browser.

### Permissions

| Permission | Why |
|------------|-----|
| `actions: read` | Lists and downloads the artefacts of the repository's earlier runs. It is the only scope the `report` job needs besides `contents: read`. |
| `contents: read` | Checks out the report scripts. |
| `issues: write` | Declared by the optional `issue` job that opens the issue. GitHub checks the permissions that a called workflow requests when it starts, so the calling job grants `issues: write` even while `create-issue` is `false`. A repository that cannot grant it can leave `create-issue` off and read the job summary and artefact only. |

The `report` job holds no write scope. The `issue` job holds `issues: write` only.

### Retention

The review workflow keeps `findings.json` and `run-summary.json` for 14 days. A window longer than the retention reports the runs that remain. Run the report at least weekly, and keep the JSON artefact if you want a longer record.

## Run it by hand

The scripts need Python 3 and, to download artefacts, the GitHub CLI with a token that has `actions: read`. They use only the standard library.

```bash
python3 -I reporting/trend/trend_report.py fetch \
  --repo <org>/<repo> --prefix eip --days 28 --dest "$RUNNER_TEMP/eip-runs"
python3 -I reporting/trend/trend_report.py build \
  --runs "$RUNNER_TEMP/eip-runs" --out "$RUNNER_TEMP/eip-trend" --days 28 --repository <org>/<repo>
```

`build` also reads a folder of runs that you collected yourself, for example from Azure Blob Storage, if each run sits in its own folder with `run-summary.json` and `findings.json`. Pass `--now` to fix the clock when you need reproducible output.

## Safety

- **Untrusted input.** Rule ids, file paths and other text in the artefacts can come from a fork's pull request. The reader caps file sizes, never follows symbolic links, skips what it cannot parse and counts each skip.
- **Download limits.** `fetch` extracts only `run-summary.json` (1 MB) and `findings.json` (5 MB) from each artefact into a folder outside the checkout. An archive with any other member, a symbolic-link member or an oversize member is refused.
- **Markdown.** Every value from an artefact appears inside an inline code span after control and format characters are removed and the text is shortened, so it cannot add Markdown, HTML, `@` mentions, issue references or links.
- **HTML.** The page has no script, no external resource and no inline style attribute. Its Content-Security-Policy allows only its own style block by hash, and every value from an artefact is HTML-escaped.

## Sample

[docs/samples](../samples) holds a report generated from synthetic runs of the app `acme-orders-web`: [Markdown](../samples/trend-report.md), [HTML](../samples/trend-report.html) and [JSON](../samples/trend-report.json). A unit test rebuilds it with a fixed clock and fails when the committed copy differs.

## Extending it

Each report section is one function in `reporting/trend/aggregate.py` plus one function in each renderer. The JSON file carries every section under its own key, so a further source of per-run data adds a section without changing the others.
