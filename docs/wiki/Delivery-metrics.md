# Delivery metrics

Delivery metrics show how pull requests flow through a repository: how long they take to merge, how soon someone reviews them, how large they are, how many merge, and how the review runs of EIP fared on them. A scheduled workflow reads closed pull requests through the GitHub REST API, joins them with the run summaries that the review workflow uploads, and writes a Markdown report, a static HTML page and a JSON file. It informs people and never blocks a pull request.

[Wiki home](Home.md) | [Trend report](Trend-report.md)

## What it reports

| Measure | Definition | Source |
|---------|------------|--------|
| Pull request lead time | Opened to merged, in hours. Merged pull requests only | `created_at`, `merged_at` of `GET /repos/<org>/<repo>/pulls?state=closed` |
| Time to first review | Opened to the first review by someone other than the author, in hours. A review by a bot, a pending review and a review submitted after the pull request closed do not count. Pull requests with no such review are left out of the distribution and shown as a share | `GET /repos/<org>/<repo>/pulls/<number>/reviews` |
| Pull request size | Lines changed (additions plus deletions) and changed files, with five size classes (XS up to 10 lines, S up to 50, M up to 250, L up to 1000, XL above) | `GET /repos/<org>/<repo>/pulls/<number>` |
| Merge rate | Merged pull requests over merged plus closed without merge | the closed pull request list |
| Gate pass rate | Review runs whose gate passed, over all review runs in the window | `GatePassed` of `run-summary.json` |
| Suppression rate | Suppressed findings over all findings (active plus suppressed) in the last review run of each pull request | `ActiveFindings`, `SuppressedFindings` |
| Findings per pull request | Active findings in the last review run of each pull request | `ActiveFindings` |

Lead time, time to first review, size and findings per pull request show a median and a 90th percentile. Both use the nearest-rank method on the samples of the window: the 90th percentile of 5 samples is the largest, of 10 samples the 9th. Every measure also appears per week. A pull request belongs to the week (Monday to Sunday, UTC) in which it closed; a run belongs to the week of its timestamp.

A run is tied to a pull request by the head repository id and head branch that the pull request records, or by the pull request number that `fetch` records beside the run. Runs that match no pull request stay in the gate pass rate and are counted. The gate pass rate is per run (every review run in the window, including several for one pull request), while findings and suppression are per pull request (its last review run). A branch name that is reused counts as the newest pull request of that branch.

### What is left out

- Pull requests opened by a bot (the author's user type is `Bot`), and their review runs.
- Pull requests that carry the label `eip-trend-report`. EIP's workflows apply no label to a pull request; the label is for a repository that opens its report output as a pull request and wants it left out.
- Pull requests closed outside the window.

Each exclusion is counted under data quality.

### Limits

- **Draft time is included.** Lead time starts when the pull request is opened, also as a draft. The list endpoint does not say when a draft became ready for review, so a pull request that waited as a draft shows a long lead time and a long time to first review.
- **Opened to merged is not commit to production.** Lead time is the pull request's, not the DORA measure.
- **Size and reviews are read for the newest 200 pull requests** of the window (one request for the size and up to three pages of reviews, so up to four requests each). Older pull requests in the window count towards lead time and merge rate only, and the report says how many have a size and how many had their reviews read.
- **The list stops at 1,000 closed pull requests.** The report says when it does.
- **Run summaries are kept for the retention of the review workflow** (14 days by default). A window longer than the retention reports pull request measures for the whole window and run measures for the runs that remain. Set `artifact-retention-days` to cover the window.
- **Only reviews count.** A comment on the pull request that is not a review is not a first review. A review by the author is not either.
- **Small samples.** Read a median over a few pull requests as a note, not a trend. The report prints the sample count beside every figure.
- These are flow measures of a repository, not a score of people or teams. Do not use them to rank individuals.

## DORA keys

The four DORA keys and what this report does about each:

| Key | Status | Basis |
|-----|--------|-------|
| Deployment frequency | Covered only with deployment events | Successful deployments that you supply, counted per week |
| Lead time for changes | Proxy only | Pull request lead time (opened to merged) is reported. The DORA measure runs from commit to running in production and is not measured |
| Change failure rate | Covered only with deployment and incident events | Deployments that failed or have a linked incident, over all deployments |
| Failed deployment recovery time | Not covered | Not measured, also when incident events are supplied |

The report prints this table in all three outputs (`dora` in the JSON), with the status that applies to the run: without events, deployment frequency and change failure rate read "not covered".

### Deployment and incident events

EIP does not read deployments or incidents from GitHub, because teams record them in many places. If you supply them, the report adds deployment frequency and change failure rate. Each file is a JSON object with a `schemaVersion` whose major version is `1`.

`deployments.json`:

```json
{
  "schemaVersion": "1.0",
  "deployments": [
    { "id": "d-100", "deployedAt": "2026-11-05T18:00:00Z", "environment": "production", "status": "success" },
    { "id": "d-101", "deployedAt": "2026-11-06T10:00:00Z", "environment": "production", "status": "failure" }
  ]
}
```

`incidents.json`:

```json
{
  "schemaVersion": "1.0",
  "incidents": [
    { "id": "i-7", "startedAt": "2026-11-05T20:00:00Z", "deploymentId": "d-100" }
  ]
}
```

| Field | Required | Meaning |
|-------|----------|---------|
| `deployments[].id` | yes | Unique text (up to 64 characters). A repeated id is left out |
| `deployments[].deployedAt` | yes | ISO 8601 timestamp |
| `deployments[].status` | yes | `success` or `failure` |
| `deployments[].environment` | no | Defaults to `production`. Only the environment named by `deployment-environment` is counted |
| `incidents[].id` | yes | Unique text |
| `incidents[].startedAt` | yes | ISO 8601 timestamp |
| `incidents[].deploymentId` | no | The deployment that caused the incident. An incident without one is counted as not linked and does not enter the rate |

Deployment frequency is the successful deployments in the window and per week. Change failure rate is the deployments in the window whose `status` is `failure` or that an incident in the window links to, over all deployments in the window of that environment. Entries that cannot be read are counted and left out. Each file is limited to 5 MB and 20,000 entries.

## Run it from a workflow

`eip-delivery-metrics.yml` is a reusable workflow, separate from `eip-trend-report.yml`. Reading pull requests needs `pull-requests: read`. A reusable workflow cannot take more permission than the calling job grants, so adding that permission to the trend report would break every caller that does not grant it. The trend report stays read-only on `contents` and `actions`; a repository that wants delivery metrics calls this second workflow and grants the three reads.

**Delivery metrics only.**

```yaml
name: EIP delivery metrics
on:
  schedule:
    - cron: "0 9 * * 1"
  workflow_dispatch:

jobs:
  delivery:
    uses: <org>/<eip-repo>/.github/workflows/eip-delivery-metrics.yml@<ref>
    with:
      eip-ref: <ref>
      days: 28
    permissions:
      contents: read
      actions: read
      pull-requests: read
```

**Trend report and delivery metrics in one workflow.** Each job holds its own permissions, so the trend report job keeps its two.

```yaml
jobs:
  trend:
    uses: <org>/<eip-repo>/.github/workflows/eip-trend-report.yml@<ref>
    with:
      eip-ref: <ref>
    permissions:
      contents: read
      actions: read

  delivery:
    uses: <org>/<eip-repo>/.github/workflows/eip-delivery-metrics.yml@<ref>
    with:
      eip-ref: <ref>
      deployments-path: ops/deployments.json
      incidents-path: ops/incidents.json
    permissions:
      contents: read
      actions: read
      pull-requests: read
```

| Input | Default | Meaning |
|-------|---------|---------|
| `days` | `28` | Days to report on (1 to 90) |
| `artifact-prefix` | `eip` | The `artifact-prefix` of the review workflow; the report reads `<prefix>-run-summary` and `<prefix>-findings` |
| `eip-ref` | empty | Tag or commit SHA that the report scripts are taken from; use the same value as in `uses:` |
| `deployments-path` | empty | Path in the calling repository of `deployments.json`. Empty reports no deployment frequency |
| `incidents-path` | empty | Path of `incidents.json`. With `deployments-path` it adds the change failure rate |
| `deployment-environment` | `production` | The environment of the deployment events to count |

The workflow takes one optional secret, `eip-repo-token`: a token that can read the EIP repository, needed only when EIP is private or in another organisation that the run's own token cannot read. It has one output, `pull-requests-analysed`, the number of pull requests in the report.

The workflow writes the Markdown report to the job summary and uploads `<prefix>-delivery-metrics` with `delivery-metrics.md`, `delivery-metrics.html` and `delivery.json` for 30 days. The event files are read from the default branch of the calling repository, whichever ref triggered the caller, with a sparse checkout of just those two paths. A first step checks both paths before anything is checked out: a path must be relative, of letters, digits, `.`, `_`, `-` and `/`, without `..`, an empty part or a glob such as `*`, or the run fails early. A symbolic link is refused. Every input reaches the scripts through environment variables.

### Permissions

| Permission | Why |
|------------|-----|
| `pull-requests: read` | Lists closed pull requests and reads each one's size and reviews |
| `actions: read` | Lists and downloads the review artefacts |
| `contents: read` | Checks out the report scripts and the event files |

The workflow holds no write scope. On a private repository, `pull-requests: read` is needed; on a public repository the reads work without it.

## Run it by hand

```bash
python3 -I reporting/trend/trend_report.py fetch --repo <org>/<repo> --prefix eip --days 28 --dest "$RUNNER_TEMP/eip-runs"
python3 -I reporting/trend/delivery.py fetch-prs --repo <org>/<repo> --days 28 --dest "$RUNNER_TEMP/eip-prs.json"
python3 -I reporting/trend/delivery.py build --runs "$RUNNER_TEMP/eip-runs" --prs "$RUNNER_TEMP/eip-prs.json" \
  --out "$RUNNER_TEMP/eip-delivery" --days 28 --repository <org>/<repo> \
  --deployments deployments.json --incidents incidents.json --events-root .
```

`GH_TOKEN` needs `actions: read` for the first command and `pull-requests: read` for the second. `build` makes no network call; pass `--now` to fix the clock.

## Output

`delivery.json` is schema version `1.0`. It holds `pullRequests` (counts and exclusions), `leadTimeHours`, `firstReviewHours`, `size`, `mergeRate`, `gate`, `suppression`, `findingsPerPullRequest`, `weeks`, `deliveryEvents`, `dora` and `runs`. It holds numbers, timestamps and fixed labels; the intermediate pull request file holds the head branch name and label names for matching, and no title, body, login or comment text.

## Safety

- **Untrusted input.** Run summaries are read with the trend report's limits (sizes capped, links not followed, unknown schema versions skipped). The pull request fields that the report matches on are branch names, which are never rendered. Event files are size-limited, validated and counted when invalid.
- **Markdown and HTML.** The repository name and the environment from an event file appear in an inline code span in Markdown, and HTML-escaped in the page, which has no script, no external resource and no inline style attribute.
- **Not a trust boundary.** Pull requests and run summaries from forks are included, so a figure can be skewed by one author. Read the report as a trend.

## Sample

[docs/samples](../samples) holds a report generated from synthetic pull requests, runs, deployments and incidents of the app `acme-orders-web`: [Markdown](../samples/delivery-metrics.md), [HTML](../samples/delivery-metrics.html) and [JSON](../samples/delivery.json). A unit test rebuilds it with a fixed clock and fails when the committed copy differs.
