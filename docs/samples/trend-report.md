# EIP trend report

Repository: `acme-co/acme-orders-web`

Generated 2026-11-23T09:00:00Z from 14 of 19 runs (the last 42 days).

| Measure | Value |
| --- | --- |
| Runs analysed | 14 |
| Gate passed | 10 |
| Gate failed | 4 |
| Gate pass rate | 71.4% |
| Active findings | 21 |
| Suppressed findings | 2 |

## Gate result by week

| Week starting (Monday, UTC) | Runs | Passed | Failed | Pass rate | Active findings |
| --- | --- | --- | --- | --- | --- |
| 2026-10-12 | 2 | 1 | 1 | 50.0% | 5 |
| 2026-10-19 | 2 | 1 | 1 | 50.0% | 4 |
| 2026-10-26 | 2 | 2 | 0 | 100.0% | 2 |
| 2026-11-02 | 3 | 2 | 1 | 66.7% | 3 |
| 2026-11-09 | 2 | 1 | 1 | 50.0% | 4 |
| 2026-11-16 | 3 | 3 | 0 | 100.0% | 3 |

## Risk tiers

| Tier | Runs | Average score |
| --- | --- | --- |
| `Low` | 9 | 14.3 |
| `Medium` | 3 | 65.0 |
| `High` | 2 | 89.0 |

## Active findings by severity

| Severity | Findings |
| --- | --- |
| `Blocker` | 3 |
| `Major` | 4 |
| `Minor` | 11 |
| `Info` | 3 |

## Top rules

7 distinct rules, 21 active findings.

| Rule | Findings | Runs affected |
| --- | --- | --- |
| `TestExpectation` | 10 | 9 |
| `ArchitectureBoundary` | 4 | 3 |
| `SecretScan` | 3 | 2 |
| `AI-General` | 1 | 1 |
| `Custom-no-console-log` | 1 | 1 |
| `PrRisk` | 1 | 1 |
| `WorkItemLinkage` | 1 | 1 |

## Top files

6 distinct files, 21 active findings.
3 runs have no findings detail, so their files come from the run summary's own top-file list.

| File | Findings | Runs affected |
| --- | --- | --- |
| `src/ui/cart.tsx` | 7 | 6 |
| `src/api/orders.ts` | 6 | 4 |
| `src/ui/checkout.tsx` | 3 | 3 |
| `src/api/payments.ts` | 2 | 2 |
| `src/config/settings.ts` | 2 | 2 |
| `src/config/secrets.ts` | 1 | 1 |

## Suppressions and advisory findings

| Measure | Value |
| --- | --- |
| Suppressed findings | 2 |
| Advisory active findings | 4 |
| Gating active findings | 13 |
| Runs with findings detail | 11 |

Advisory and gating counts cover the runs with findings detail only.

| Suppression source | Findings |
| --- | --- |
| `inline` | 1 |
| `policy` | 1 |

## AI review

| Status | Runs |
| --- | --- |
| `completed` | 7 |
| `skipped` | 2 |
| `failed` | 1 |
| `disabled` | 3 |
| `unrecorded` | 1 |

| Status | Reason | Runs |
| --- | --- | --- |
| `failed` | `http-429` | 1 |
| `skipped` | `no-credentials` | 1 |
| `skipped` | `no-diff` | 1 |

| Currency | Estimated cost | Runs with a cost |
| --- | --- | --- |
| `USD` | 0.1317 | 7 |

Tokens: 31900 in, 5050 out.

## Baseline comparison

| Measure | Findings |
| --- | --- |
| New | 4 |
| Existing | 1 |

Totals over 3 runs that compared against a baseline (the findings already on the default branch). Each run counts the findings in the files its pull request touched, and a pull request with several runs counts once per run. New: findings in those files that are not on the baseline. Existing: findings that are. No EIP report counts the baseline findings that pull requests fixed. Per-finding outcomes shows what happened to findings that pull requests raised; it leaves out findings already on the baseline.

## Per-finding outcomes

| Measure | Value |
| --- | --- |
| Pull requests with outcomes | 6 |
| Merged | 4 |
| Closed without merge | 1 |
| Open | 1 |
| State unknown | 0 |
| Findings tracked | 18 |
| Fixed | 5 |
| Suppressed | 2 |
| Present at merge | 4 |
| Present at close | 3 |
| In open or unknown pull requests | 4 |
| Advisory (included above) | 3 |
| Already on the baseline (not tracked) | 0 |
| Fix rate | 35.7% |
| Suppression rate | 14.3% |
| Present-at-merge rate | 28.6% |

Rates cover the 14 findings of merged and closed pull requests. The fix rate is the share that was absent from the last review. It is a proxy, not precision: a finding also disappears when its code is removed or a rule is changed. A rate marked (few) rests on fewer than 5 findings.

Pull requests matched by the line-dependent fingerprint: 1. Pull requests with a single run: 2.

| Rule | Raised | Fixed | Suppressed | At merge | At close | Open or unknown | Advisory | Fix rate | Suppression rate |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `TestExpectation` | 9 | 2 | 1 | 3 | 0 | 3 | 0 | 33.3% | 16.7% |
| `ArchitectureBoundary` | 4 | 1 | 0 | 0 | 2 | 1 | 0 | 33.3% (few) | 0.0% (few) |
| `SecretScan` | 2 | 1 | 1 | 0 | 0 | 0 | 0 | 50.0% (few) | 50.0% (few) |
| `AI-General` | 1 | 0 | 0 | 0 | 1 | 0 | 1 | 0.0% (few) | 0.0% (few) |
| `Custom-no-console-log` | 1 | 0 | 0 | 1 | 0 | 0 | 1 | 0.0% (few) | 0.0% (few) |
| `PrRisk` | 1 | 1 | 0 | 0 | 0 | 0 | 1 | 100.0% (few) | 0.0% (few) |

| Reason | Pull requests |
| --- | --- |
| the last run of the pull request has no usable findings.json (missing, over the limit, a plugin failed or timed out, or its counts disagree with the run summary) | 1 |

## Data quality

| Reason | Effect | Runs |
| --- | --- | --- |
| no run-summary.json | skipped | 1 |
| run-summary.json is not a readable JSON object | skipped | 1 |
| run-summary.json has an unsupported schema version | skipped | 1 |
| run-summary.json has no usable timestamp or gate result | skipped | 1 |
| run is outside the reporting window | skipped | 1 |
| no findings.json; rule and file counts come from the run summary | summary only | 2 |
| findings.json is not a readable JSON object | summary only | 1 |

## Rule health

| Rule | Findings | Pull requests | Suppressed | Fixed | Present at merge | Hint |
| --- | --- | --- | --- | --- | --- | --- |
| `TestExpectation` | 6 | 3 | 16.7% | 33.3% | 50.0% | too little data |
| `ArchitectureBoundary` | 3 | 2 | 0.0% | 33.3% | 0.0% | too little data |
| `SecretScan` | 2 | 2 | 50.0% | 50.0% | 0.0% | too little data |
| `AI-General` | 1 | 1 | 0.0% | 0.0% | 0.0% | too little data |
| `Custom-no-console-log` | 1 | 1 | 0.0% | 0.0% | 100.0% | too little data |
| `PrRisk` | 1 | 1 | 0.0% | 100.0% | 0.0% | too little data |

Findings are those of merged and closed pull requests. The shares are of those findings. A hint needs at least 10 findings of a rule from at least 3 pull requests; a rule with less reads "too little data".
