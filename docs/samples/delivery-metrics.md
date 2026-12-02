# Delivery metrics

Repository: `acme-co/acme-orders-web`

Generated 2026-11-23T09:00:00Z from 6 closed pull requests (5 merged, 1 closed without merge) and 14 run summaries (the last 42 days).

## Flow

| Measure | Median | 90th percentile | Samples |
| --- | --- | --- | --- |
| Pull request lead time (hours, opened to merged) | 56 | 78 | 5 |
| Time to first review (hours) | 14.5 | 24 | 4 |
| Pull request size (lines changed) | 150 | 1200 | 5 |
| Pull request size (files) | 6 | 25 | 5 |
| Findings per pull request (active, last run) | 1 | 3 | 5 |

| Rate | Value | Basis |
| --- | --- | --- |
| Merge rate | 83.3% | 5 merged of 6 closed |
| Gate pass rate | 71.4% | 10 passed of 14 runs |
| Suppression rate | 22.2% | 2 suppressed of 9 findings in the last run of 5 pull requests |

Medians and 90th percentiles use the nearest-rank method. Time to first review covers pull requests that have a review by someone other than the author: 4 of 5 pull requests whose reviews were read. Findings and suppressions come from the last review run of each pull request.

## Pull request size

| Size | Up to (lines) | Pull requests |
| --- | --- | --- |
| XS | 10 | 1 |
| S | 50 | 1 |
| M | 250 | 1 |
| L | 1000 | 1 |
| XL | over 1000 | 1 |

## By week

| Week starting (Monday, UTC) | Merged | Closed unmerged | Merge rate | Lead time median (h) | Lead time p90 (h) | First review median (h) | Size median (lines) | Runs | Gate pass rate | Deployments |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-10-12 | 1 | 0 | 100.0% | 72 | 72 | 6 | 50 | 2 | 50.0% | 1 |
| 2026-10-19 | 1 | 1 | 50.0% | 24 | 24 | 2 | 79 | 2 | 50.0% | 1 |
| 2026-10-26 | 1 | 0 | 100.0% | 78 | 78 | 24 | 300 | 2 | 100.0% | 0 |
| 2026-11-02 | 1 | 0 | 100.0% | 56 | 56 | 23 | 1200 | 3 | 66.7% | 2 |
| 2026-11-09 | 0 | 0 | – | – | – | – | – | 2 | 50.0% | 2 |
| 2026-11-16 | 1 | 0 | 100.0% | 48 | 48 | – | – | 3 | 100.0% | 0 |

Pull request measures belong to the week the pull request closed. Run measures belong to the week of the run.

## DORA keys

| Key | Status | Basis |
| --- | --- | --- |
| Deployment frequency | Covered | Successful deployments from the deployment events you supply. |
| Lead time for changes | Proxy only | Pull request lead time (opened to merged) is reported. The DORA measure runs from commit to running in production and is not measured. |
| Change failure rate | Covered | Deployments that failed or have a linked incident, over all deployments, from the events you supply. |
| Failed deployment recovery time | Not covered | Not measured, also when incident events are supplied. |

## Deployments and incidents

Environment: `production`

| Measure | Value |
| --- | --- |
| Deployments to the environment | 7 |
| Successful | 6 |
| Failed | 1 |
| Successful deployments per week | 1 |
| Entries left out as invalid | 0 |
| Deployments with a failure or a linked incident | 3 |
| Incidents in the window | 3 |
| Linked to a deployment in the window | 2 |
| Not linked | 1 |
| Incident entries left out as invalid | 0 |

Change failure rate: 42.9%

## Data quality

| Measure | Value |
| --- | --- |
| Pull requests analysed | 6 |
| With a size | 5 |
| With reviews read | 5 |
| Left out: pull request opened by a bot (user type Bot) | 1 |
| Left out: pull request that carries an EIP report label | 1 |
| Left out: pull request closed outside the reporting window | 1 |
| Runs without a matching pull request (kept in the gate pass rate) | 6 |
| Runs of left-out pull requests (not counted) | 0 |
| Runs skipped: no run-summary.json | 1 |
| Runs skipped: run-summary.json is not a readable JSON object | 1 |
| Runs skipped: run-summary.json has an unsupported schema version | 1 |
| Runs skipped: run-summary.json has no usable timestamp or gate result | 1 |
| Runs skipped: run is outside the reporting window | 1 |
