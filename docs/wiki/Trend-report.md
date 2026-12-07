# Trend report

The trend report shows how a repository's EIP runs change from week to week. It reads the run summaries and findings that the review workflow uploads, aggregates them and writes a Markdown report, a static HTML dashboard, a JSON file and a per-finding outcomes file. It informs people and never blocks a pull request.

[Wiki home](Home.md) | [Delivery metrics](Delivery-metrics.md)

## What it reports

| Section | Source | Content |
|---------|--------|---------|
| Gate result by week | `GatePassed`, `Timestamp` | Runs, passed, failed and pass rate for each week (Monday to Sunday, UTC), with empty weeks shown |
| Risk tiers | `PrRiskMetrics`, `Trend` | Runs and average risk score for each tier |
| Top rules | `findings.json`, else `CountsByRule` | Active findings and runs affected for the busiest rules |
| Top files | `findings.json`, else `Trend.TopFilesByFindings` | Active findings and runs affected for the busiest files |
| Suppressions and advisory findings | `findings.json`, `SuppressedFindings` | Suppressed findings by source, advisory and gating active findings |
| AI review | `Ai` block | Runs by status (`completed`, `skipped`, `failed`, `disabled`, `unrecorded`), skip and failure reasons, token totals and estimated cost per currency |
| Baseline comparison | `Baseline` block | New and existing findings over the runs that compared against a baseline (the findings already on the default branch); see [Baseline comparison](#baseline-comparison) |
| Per-finding outcomes | `findings.json` of every run of a pull request, `run-meta.json` | For each pull request, which findings were fixed, suppressed or still present when it merged or closed, and the fix and suppression rate per rule |
| Data quality | the reader | Runs that were skipped and why, and runs read from the run summary alone |
| Rule health | the same as per-finding outcomes | For each rule, findings, pull requests, suppressed, fixed and present-at-merge shares, and a plain hint; see [Rule health](#rule-health) |

A run counts when its `run-summary.json` has a supported schema (major version 1), a timestamp and a gate result. Older schema versions are read for the fields they have. A `findings.json` that is missing, too large, unreadable or of an unsupported schema leaves the run in the report with rule and file counts taken from its run summary, and the run appears under data quality. Files that come from a run summary's own top-file list cover only the ten busiest files of each run, and the report says how many runs that affects.

## Baseline comparison

In the reusable workflow, only the review runs of pull requests (including their merge queue runs) compare against a baseline; with the composite action, the runs you give `baseline-path` do. The baseline is the newest list of findings that a run on the default branch published (the `publish-baseline` and `use-baseline` inputs of the reusable workflow; see [Baseline for new findings only](../cross-repo-consumption.md#10-baseline-for-new-findings-only)). Each pull request run checks only the files its pull request touched, so its `NewFindings` and `ExistingFindings` (findings in those files that are not on the baseline, and that are) describe the change. The section adds them up over every such run, so a pull request with three runs counts three times.

The section does not show a count of findings fixed. A pull request run's `Baseline.ResolvedCount` is the number of baseline findings that the run did not report, and the run did not look at the files the pull request left alone, so the count includes every baseline finding in those files ([Reading the result](../cross-repo-consumption.md#10-baseline-for-new-findings-only)). No EIP report counts the baseline findings that a pull request fixed. [Per-finding outcomes](#per-finding-outcomes) shows what happened to findings that a pull request's own runs raised; findings already on the baseline are left out of it.

**Deprecated: `baseline.resolved` in `trend-report.json`.** The key is the sum of `Baseline.ResolvedCount` over the runs in the section. It is not a count of findings fixed: it also counts, once per run, every baseline finding in files that the run's pull request did not touch. It is still written in schema 1.x, so a reader of 1.x keeps working, and may be removed in a later major version ([Schema versioning](../schema-versioning.md#deprecation-notice)). It has no replacement: `outcomes` counts findings raised during a pull request that its last run no longer reports, not baseline findings.

## Per-finding outcomes

A pull request is the set of review runs for one head branch. `fetch` finds the pull request that holds the newest reviewed commit of each branch and writes `run-meta.json` beside the run's files (head branch, head repository id, pull request number and its merged, closed or open state). Only that file ties a run to a pull request, so a folder of runs that you collected yourself needs one in each run folder; runs without it take no part in the outcomes.

For every finding that any run of the pull request reported, the report compares it with the last run:

| Outcome | Meaning |
|---------|---------|
| `fixed` | An earlier run reported it and the last run does not |
| `suppressed` | The last run reports it as suppressed, or it was only ever reported as suppressed |
| present at merge | The last run reports it unsuppressed and the pull request is merged |
| present at close | The same, and the pull request is closed without merging |

Findings of a pull request that is still open, or whose state could not be read, are counted as open or unknown and stay out of every rate, so an unfinished pull request cannot move them. Findings are matched by `fingerprintV2`, which does not depend on line numbers, so a rebase that shifts lines keeps a finding the same finding. When any finding of a pull request has no `fingerprintV2` the whole pull request is matched by `fingerprint`, which does depend on line numbers, and the report counts such pull requests. A pull request with one run has no `fixed` outcome. A pull request whose last run has no usable `findings.json` is left out and counted. A `findings.json` is not usable when a plugin failed or timed out in that run, or when its finding counts disagree with the run summary, so a crashed run cannot turn every earlier finding into `fixed`. Findings with status `existing` (already on the baseline) are counted apart and take no part in the rates. Advisory findings (`advisoryOnly`) are counted in the figures and shown in their own column.

Per rule the report shows findings raised, fixed, suppressed, present at merge, present at close and open or unknown, with two rates over the settled findings (merged or closed pull requests):

- **Fix rate** is fixed divided by settled.
- **Suppression rate** is suppressed divided by settled.

The fix rate is a proxy for precision, not precision. A finding also disappears when its code or file is removed, when a pull request is split, or when a policy change stops a rule firing, and a finding that stays may be true and simply not worth the change. A high fix rate suggests that people act on a rule; a low rate with a high suppression rate suggests noise; neither proves a rule right or wrong. A rate that rests on fewer than five findings is marked `(few)`. A branch name that is reused for a second pull request counts as one pull request.

`trend-report.json` is schema 1.2; its `outcomes` section holds the summary and its `ruleHealth` section holds the [rule health](#rule-health) table. `outcomes.json` in the report artefact holds the full result (schema version `1.0`): the summary, every rule, one record per pull request and one record per finding (each with the head repository id and branch), with the per-finding and per-pull-request lists capped at 5,000 and 500 records and a `truncated` flag for each. It holds fingerprints and rule ids, never finding messages or code.

## Rule health

The rule-health table says, rule by rule, what happened to the findings of merged and closed pull requests, and adds a short hint where the numbers support one. It answers "which rules do people suppress, ignore or act on?" It uses the same outcomes as the section above, so the same matching and the same exclusions apply. The `ruleHealth` key of `trend-report.json` holds it.

| Column | Meaning |
|--------|---------|
| Rule | The rule id from `findings.json`. It is shown as text and escaped in the Markdown and HTML reports |
| Findings | Settled findings of the rule: those of pull requests that are merged or closed, counted once per pull request and fingerprint. Findings of open or unknown pull requests and findings already on the baseline are not counted |
| Pull requests | Merged or closed pull requests that have at least one such finding |
| Suppressed | Share of the findings that the last run of the pull request reports as suppressed |
| Fixed | Share of the findings that an earlier run reported and the last run does not |
| Present at merge | Share of the findings that the last run reports unsuppressed in a pull request that merged |

A finding that is still present in a pull request closed without merging counts in Findings and in no share, so the three shares can add up to less than 100%. A dash in the Hint column means no hint applies. The rows are sorted by findings, highest first, then by rule id, and the table shows at most 50 rows; when there are more rules, a note says how many. In the Markdown report the table is the last section, so that the 60,000-byte limit of the issue body cuts rule-health rows before it cuts Data quality.

### Hints

A hint is text only. It never changes a policy, a severity or a gate. Thresholds are constants in `reporting/trend/outcomes.py` and are also written to `ruleHealth.thresholds`, `ruleHealth.minFindings` and `ruleHealth.minPullRequests` in the JSON file. The first rule that holds applies:

| Hint | When | What to do |
|------|------|------------|
| too little data | Fewer than 10 findings (`HEALTH_MIN_FINDINGS`) or findings from fewer than 3 pull requests (`HEALTH_MIN_PULL_REQUESTS`) | Nothing. It is a note, not a judgement, and no other hint is given below this sample size: a few findings, or many findings from one or two pull requests, say little about a rule |
| often suppressed: review the rule or its threshold | Suppressed share is 50% or more (`HEALTH_SUPPRESSED_PERCENT`) | Read a few suppressions of the rule. If they are the same false positive, tighten the rule's pattern or raise its threshold in the [policy](Policy-cookbook.md); if the code is deliberate, lower the rule's severity or disable the rule |
| rarely acted on | Present-at-merge share is 80% or more (`HEALTH_PRESENT_PERCENT`) | People merge with the finding in place. Check whether the rule is advisory only, whether its severity is below the gate's fail threshold, or whether it is noise that nobody suppresses; then fix the cause or lower the severity |
| effective | Fixed share is 50% or more (`HEALTH_FIXED_PERCENT`) | Keep the rule. It leads to a change in at least half of its cases. This is a proxy, not precision |

The comparisons use whole counts, so exactly 50% or 80% meets a threshold. With 10 findings from 3 pull requests, 5 suppressed is "often suppressed", and 7 present at merge is no hint but 8 is "rarely acted on". The same 10 findings from 2 pull requests read "too little data".

Example with invented rules:

| Rule | Findings | Pull requests | Suppressed | Fixed | Present at merge | Hint |
|------|----------|---------------|------------|-------|------------------|------|
| `Example-NoisyRule` | 20 | 9 | 70.0% | 10.0% | 20.0% | often suppressed: review the rule or its threshold |
| `Example-IgnoredRule` | 15 | 7 | 0.0% | 6.7% | 86.7% | rarely acted on |
| `Example-UsefulRule` | 12 | 6 | 8.3% | 66.7% | 25.0% | effective |
| `Example-NewRule` | 4 | 2 | 25.0% | 50.0% | 25.0% | too little data |

### Limits

- The table reflects the runs in the report window that still have artefacts, and a run that expired is missing, so the shares can move as old runs drop out. With the default artefact retention the window can be shorter than the days you asked for (see [Retention](#retention)), so a rule can show "too little data" until the window fills or the retention is raised.
- A pull request counts only when `fetch` could record its state and its last run has a usable `findings.json`; the section above lists what was left out.
- The fixed share is a proxy for how often a rule leads to a change. A finding also disappears when its code is removed, a pull request is split, or a policy change stops the rule from firing.
- A suppressed share can come from a deliberate suppression in a policy or in code, from a baseline or from an inline comment; the table does not tell them apart. The suppression sources are in [Suppressions and advisory findings](#what-it-reports).
- Rules are matched by the id in the finding. A renamed rule appears as two rules.

## Run it from a workflow

`eip-trend-report.yml` is a reusable workflow. Call it on a schedule from the repository that runs the review.

**Report only.** The calling job needs no write scope.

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
    permissions:
      contents: read
      actions: read
```

**Report and issue.** `eip-trend-issue.yml` is a second, small reusable workflow. It downloads the report artefact of the same run and opens or updates one issue. Call it in a second job with `needs:`.

```yaml
jobs:
  trend:
    uses: <org>/<eip-repo>/.github/workflows/eip-trend-report.yml@<ref>
    with:
      eip-ref: <ref>
    permissions:
      contents: read
      actions: read

  issue:
    needs: trend
    uses: <org>/<eip-repo>/.github/workflows/eip-trend-issue.yml@<ref>
    with:
      artifact-prefix: eip
    permissions:
      issues: write
      actions: read
```

| Input of `eip-trend-report.yml` | Default | Meaning |
|---------------------------------|---------|---------|
| `days` | `28` | Days of runs to report on (1 to 90) |
| `artifact-prefix` | `eip` | The `artifact-prefix` of the review workflow; the report reads `<prefix>-run-summary` and `<prefix>-findings` |
| `eip-ref` | empty | Tag or commit SHA that the report scripts are taken from; use the same value as in `uses:` |

`eip-trend-report.yml` takes one optional secret, `eip-repo-token`: a token that can read the EIP repository, needed only when EIP is private or in another organisation that the run's own token cannot read. It has one output, `runs-analysed`, the number of review runs in the report.

The report workflow writes the Markdown report to the job summary and uploads the `<prefix>-trend-report` artefact with `trend-report.md`, `trend-report.html`, `trend-report.json` and `outcomes.json` for 30 days. Download it and open the HTML file in a browser.

`eip-trend-issue.yml` takes `artifact-prefix` (default `eip`, the same value as for the report). It edits the open issue titled `EIP trend report` that the `github-actions` app created and that carries the label `eip-trend-report`, or creates it when none is open, so the repository holds one current report. An issue with the same title from another author is never edited. The workflow creates the label when it is missing and carries on if that fails. A concurrency group stops two runs from creating two issues. The issue body is the file `trend-report.md` from the artefact and nothing else, and that file holds only escaped values. The workflow has one output, `issue-number`, the number of the issue it created or edited.

### Permissions

| Workflow | Permission | Why |
|----------|------------|-----|
| `eip-trend-report.yml` | `actions: read` | Lists and downloads the artefacts of the repository's earlier runs |
| `eip-trend-report.yml` | `contents: read` | Checks out the report scripts |
| `eip-trend-issue.yml` | `issues: write` | Opens or edits the issue |
| `eip-trend-issue.yml` | `actions: read` | Reads the report artefact |

The report workflow holds no write scope, so a repository that does not want issues grants nothing more. Pull request flow (lead time, time to first review, size, merge rate) needs `pull-requests: read` and lives in a separate workflow, [Delivery metrics](Delivery-metrics.md), so this one keeps its two permissions.

The merged, closed or open state of a pull request comes from a best-effort lookup (`GET /repos/<org>/<repo>/commits/<sha>/pulls`) that runs with the job's token. It is expected to work on public repositories. On a private repository the default `contents: read` token may be refused. The endpoint also lists only open pull requests for a commit that is not on the default branch, so squash or rebase merged pull requests, pull requests closed without merging and pull requests from forks can come back with no state. In every such case `fetch` logs a warning, the state is recorded as unknown, the report counts those pull requests, and their findings are shown as open or unknown and stay out of every rate. The rest of the report is unaffected. The lookup has not been exercised against a live repository; the tests use a stand-in for the API, so expect "unknown" to appear and read a rate that rests on few settled pull requests with care.

### Retention

The review workflow keeps `findings.json` and `run-summary.json` for `artifact-retention-days` days (default 14). The report reads 28 days by default, so a window longer than the retention reports the runs that remain: with the default retention the report covers about 14 days. Set `artifact-retention-days: 30` in the caller workflow to fill the default window; longer retention uses more artefact storage (see [Artefact retention](../cross-repo-consumption.md#artefact-retention)). Run the report at least weekly, and keep the JSON artefact if you want a longer record.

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
- **Pull request identity.** Only `run-meta.json`, which `fetch` writes from the Actions API, ties a run to a pull request; a branch name inside an artefact never does. Runs from forks are grouped by head repository id as well as branch name.
- **Not a trust boundary.** Runs from fork pull requests upload artefacts too, so the figures include them. Each run is identified by the artefact's workflow run, never by an id inside the file, so a file cannot displace another run. A run can still carry skewed counts of its own, so read the report as a trend and not as evidence.
- **Download limits.** `fetch` extracts only `run-summary.json` (1 MB) and `findings.json` (5 MB) from each artefact into a folder outside the checkout. An archive with any other member, a symbolic-link member or an oversize member is refused.
- **Markdown.** Every value from an artefact appears inside an inline code span after control and format characters are removed and the text is shortened, so it cannot add Markdown, HTML, `@` mentions, issue references or links.
- **HTML.** The page has no script, no external resource and no inline style attribute. Its Content-Security-Policy allows only its own style block by hash, and every value from an artefact is HTML-escaped.

## Sample

[docs/samples](../samples) holds a report generated from synthetic runs of the app `acme-orders-web`: [Markdown](../samples/trend-report.md), [HTML](../samples/trend-report.html), [JSON](../samples/trend-report.json) and [outcomes](../samples/outcomes.json). A unit test rebuilds it with a fixed clock and fails when the committed copy differs.

## Extending it

Each report section is one function in `reporting/trend/aggregate.py` plus one function in each renderer. The JSON file carries every section under its own key, so a further source of per-run data adds a section without changing the others.
