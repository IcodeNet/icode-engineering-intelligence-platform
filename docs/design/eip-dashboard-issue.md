# EIP dashboard issue (design note)

> **Status: plan. Not implemented.** Nothing on this page exists in EIP. No workflow input, script, label, marker or control named here is built. The page describes how the capability would fit the existing architecture, so that the maintainer can decide on it before any code is written.

Each adopting repository would get one living GitHub issue, the **EIP dashboard**, that EIP edits in place instead of opening a new repo-health issue every week, in the way a dependency dashboard issue works. The issue would carry the repo health scores of today and, beside them, the EIP dimensions of the repository: the gate trend, risk, findings, baseline debt, decisions, AI usage and cost, review effort, open pull requests, EIP version currency and setup checks. A later step would add checkboxes that start existing workflows.

## Where it fits

| Existing part | What the dashboard issue takes from it |
|---------------|----------------------------------------|
| `eip-repo-health.yml` and `publish-repo-health.sh` ([Weekly repo health report](../../reporting/repo-health/README.md)) | The pattern, not the workflow itself: the caller on `schedule` and `workflow_dispatch`, publishing only from those events, the label created when missing, EIP checked out outside the caller's checkout, the 60,000-byte budget under the GitHub limit of 65,536 characters, and `close-previous`, which touches only issues the github-actions app opened |
| `default_report.py` | The Documentation, CI, Testing and Hygiene scores and their checks, unchanged |
| `dashboard-record.json` ([Dashboard record](../dashboard-record.md), `schemas/dashboard-record.schema.json`) | Gate result, risk tier and score, finding counts by severity, plugin and category, new and existing findings, suppressed and dismissed counts, the AI audit and the review effort of each run |
| The dashboard aggregate ([Records are untrusted](../dashboard-aggregate.md#records-are-untrusted)) | Strict validation of a record and its binding to the run the Actions API reports, the normalisation of strings and maps, and the run kinds `merge-queue` and `pull-request` |
| The `/eip` commands ([Who can run a command](../baseline-decisions.md#who-can-run-a-command)) | The bot refusal and the REST collaborators permission check, for the controls |
| The baseline decisions file ([Baseline decisions](../baseline-decisions.md#decisions-file)) | Counts of dismissed and accepted entries, and of dismissals that have expired or expire soon |

## Sections of the issue

The body would be rebuilt in full on every publishing run, in this order. Every section would show counts, scores and links only.

1. **Summary.** One line per dimension with its state, the time of the build and a link to the run that built it.
2. **Repo health.** The overall score and the category table that the weekly issue shows today. The per-check tables would stay in a collapsed block when they fit, and otherwise go to the job summary (see the size rule under [Data flow](#data-flow)).
3. **Gate trend.** Pass, fail and advisory over the last 20 runs of the source set (see [Which records count](#which-records-count)), oldest first, with the source named in the section heading.
4. **Risk.** The risk tier and score of the newest run in the source set, and the count of runs per tier in the window.
5. **Active findings.** From the newest run in the source set: active findings by severity, by plugin and by category, as three small tables.
6. **Baseline debt.** `newFindings` and `existingFindings` of the newest run in the source set, or "no baseline" when `baselineProvided` is false.
7. **Suppressions and decisions.** `suppressedFindings` and `dismissedFindings` from the record, and from the decisions file on the default branch: dismissed and accepted entries, expired dismissals, and dismissals that expire in the next 30 days, with a link to the file.
8. **AI usage and cost.** Over the window, from the source set: runs with AI enabled, runs by AI status, input and output tokens and the summed `estimatedCost` per `currency`, never mixed across currencies.
9. **Review effort.** The median and the highest review effort score and minutes of the same-repository pull request runs in the window, labelled as pull request data.
10. **Open pull requests.** Up to 30 open pull requests, newest first: number, a link, and the gate of the newest review run on its current head commit (`pass`, `fail`, `advisory`, `running` or `no run`). No title or author: titles are untrusted text and the record carries no people.
11. **EIP version currency.** The EIP version of the caller's pins against the latest EIP release (see [Version currency and setup checks](#version-currency-and-setup-checks)).
12. **Setup checks.** A pass or fail table with a link to the page that explains each check.

## Data flow

**Workflow.** A new reusable workflow, `eip-dashboard-issue.yml`, with its own caller template, would build the issue. `eip-repo-health.yml` and its template would stay unchanged, so existing callers keep working on upgrade. The permissions of a called workflow's jobs are fixed: a job that asks for more than the caller grants fails the run at startup, even when an input would skip it. So the extra permissions cannot hang on an input of `eip-repo-health.yml`; a second job there would break every existing caller that does not grant them. The new workflow's job would ask for `contents: read`, `issues: write`, `actions: read` to list runs and download artefacts, and `pull-requests: read` to list open pull requests, and its template would grant exactly these. It would run `default_report.py` from the EIP checkout for the repo health section. Only `schedule` and `workflow_dispatch` runs would publish; every other event would write the body to the job summary and upload it as an artefact. A repository that adopts the dashboard issue would remove its repo health caller, or keep both while it compares them.

**Finding the issue.** The issue would carry a label (default `eip-dashboard`, created when missing) and a hidden first line, `<!-- eip-dashboard v1 -->`. The job would list open issues with the label and keep only those that the github-actions app opened and whose body starts with the marker. With none, it would create the issue once; with one, it would edit it; with more than one, it would edit the oldest and add one comment to the others that links it, without closing them. An issue that a person closed would be left closed and a new one opened, so closing it is never undone silently.

**Pinning.** Pinning an issue has no REST endpoint, and the GraphQL mutation is not used. The setup page would ask a maintainer to pin the issue by hand once.

**Size.** The body budget would be the 60,000 bytes that `publish-repo-health.sh` uses. Sections would be dropped from the end of the order above, longest tables first, each replaced by one line that points to the job summary of the run; the summary and an uploaded artefact would always hold the full text. Overflow into comments is an option (see [Defaults and options](#defaults-and-options)), because comments pile up on a living issue.

**Reading records.** For each run in a lookback window (default 30 days), the job would list the completed runs of the review caller workflow, matched by its exact path (`review-workflow`, default `.github/workflows/eip-review.yml`), download only the `<artifact-prefix>-dashboard-record` artefact, and apply the validation and the run binding of the dashboard aggregate: the same repository, run id, event, head commit and a timestamp inside the run. A `pull_request_target` run would be refused, as the aggregate refuses it. The aggregate keeps a fork run apart as the kind `fork`; this design would refuse it instead, because the issue has no place to show it apart. Each refusal would be listed with its reason in the job summary, not in the issue.

**Retention.** Artefacts of a review run live for `artifact-retention-days` of the review caller, 14 days by default. With the default, the 30-day lookback finds only the last 14 days of records. The setup page would recommend 30 or more, as the trend report does, and the summary line would state the days actually covered.

### Which records count

The review job of `eip-pr-review.yml` runs only for pull request events (`pull_request`, and `pull_request_target`, whose runs are refused as above) and `merge_group` events. A push to the default branch runs only the `publish-baseline` job, which uploads `<artifact-prefix>-baseline` and no dashboard record. So no default-branch record exists to read, and the rule is:

- **With a merge queue,** the source set is the `merge-queue` runs. They are the trusted data: each reviews the commit that lands on the default branch.
- **Without a merge queue,** the source set is the newest same-repository `pull_request` runs, bound as the aggregate binds them. The issue would label these sections as pull request data, which reviews proposed commits, not the default branch.

Fully trusted default-branch data needs a merge queue. A later step could make a push run on the default branch write a dashboard record too; it is listed under [Open questions for the owner](#open-questions-for-the-owner). The kind comes from the Actions API, never from the record.

**Redaction.** The issue would hold counts only. It would never copy `details`, a finding message, a file path, a pull request title or a login from a record. The record schema has no pattern for the keys of `countsByPlugin` and `countsByCategory`, so the controls would be those of the aggregate, applied here too: its normalisation, which removes invisible, bidirectional and control characters, and its cap of at most 500 keys per map. Every string in the issue would then be escaped for Markdown. Links would be built only from validated repository names, run ids and pull request numbers.

## Version currency and setup checks

**Version currency.** The job would read the caller review workflow on the default branch, take the commit SHA of its `uses:` line and its `eip-ref`, and compare it with the commit of the latest EIP release (`GET /repos/<eip-repository>/releases/latest`, then the tag's commit). When `eip-repository` names a private mirror whose releases the run's token cannot read, the currency would show "unknown". It would show the pinned release, the latest release and how many minor versions lie between them, with a link to the matching upgrade page. A SHA that matches no release tag would be shown as "not a release".

**Setup checks.**

| Check | Passes when |
|-------|-------------|
| Pins are SHAs | Every EIP `uses:` line and `eip-ref` in the review, baseline command and repo health callers is a 40-character SHA, and each `uses:` SHA equals its `eip-ref` |
| Same release everywhere | The EIP callers pin the same release |
| Review permissions | The review caller grants `contents: read`, `pull-requests: write`, `issues: write` and `security-events: write`, as the [workflow template](../workflow-template.yml) does |
| Records present | The newest run of the source set uploaded a valid dashboard record |
| Baseline present | With `use-baseline` set, the newest default-branch run uploaded a baseline; otherwise "not used" |
| Decisions file | The decisions file, when present, parses against its schema |
| Required check | A ruleset on the default branch requires the EIP check (`GET /repos/<org>/<repo>/rules/branches/<default>`). Classic branch protection may require it instead, and the run's token cannot read classic protection, so with no ruleset match the check shows "unknown", not "fail" |
| Workflow files protected | A push ruleset restricts `.github/workflows/**`, the control recommended for the `/eip` commands (`GET /repos/<org>/<repo>/rulesets?targets=push`, then `GET /repos/<org>/<repo>/rulesets/<id>` for its file path rules) |

A check that the run's token cannot read would show "unknown" with the reason, never "fail".

## Controls (later step)

A later step would add a **Controls** section of checkboxes, each with a fixed id in a hidden marker:

- `rerun-health`: re-run this dashboard build (dispatch of the dashboard issue caller);
- `refresh-baseline`: dispatch the review caller on the default branch, so its `publish-baseline` job reviews the current head and publishes a new baseline. A re-run is not used: it reuses the original commit, which gives a stale baseline, and runs older than 30 days cannot be re-run. The box would be shown only when the review caller declares `workflow_dispatch` and sets `publish-baseline: true`;
- `upgrade`: open a pull request that moves every EIP pin to the latest release, with the version read from the releases API, never from the issue text.

**Safety rules.**

- A separate reusable workflow, `eip-dashboard-controls.yml`, with its own caller, would listen to `issues: edited` only, and act only on the issue with the label and the marker that the github-actions app opened. Its job would use a concurrency group per repository and issue, without cancelling a running job, so two edits are handled one after the other. GitHub keeps one running and one pending job per group, and a newer pending run replaces the older one, so the job re-reads the issue just before it rebuilds the body and acts on every box ticked at that moment; a tick from a replaced run is not lost.
- An `edited` event without `changes.body` (a title edit) would be ignored.
- The sender must be a user, not a bot or an app, with `permission` `write` or `admin` from the REST collaborators permission endpoint (the maintain role reports `write`).
- The job would rebuild the body from data, with every box unticked, and compare the new body with it, not with `changes.body.from`, which an earlier forged edit may have written. It would act only on a box that is ticked in the edited body, whose id is in the fixed list and that the rebuilt body itself shows, so a forged line cannot tick a box that is hidden, such as `upgrade` without the App token or `refresh-baseline` without `workflow_dispatch`. Any other edit would be ignored.
- A tick would only dispatch an existing workflow or open a pull request. Nothing from the issue would be run, evaluated or passed as a parameter.
- Each action would be idempotent: an open upgrade pull request for the same release, or a run of the same workflow already queued, would be linked rather than repeated.
- After acting, the job would rebuild the body from data, so every box is unticked and forged edits do not stick, and add one comment naming who ticked which box, when, and the run or pull request it started. Edits made with the run's token start no new workflow run, so the rebuild cannot loop.

**Tokens.** Dispatch needs `actions: write`. The run's token cannot push a change under `.github/workflows/`, and a pull request it opens starts no workflow runs, so the upgrade control would need a GitHub App token with the workflows permission, passed as an optional secret; without it the box would not be shown.

## Steps

1. **Living issue, repo health only.** The new `eip-dashboard-issue.yml` and its caller template, granting only `contents: read` and `issues: write` at this step. It would find or create the issue, edit it in place, keep the detail tables in collapsed blocks and never close issues. `eip-repo-health.yml` stays unchanged. Tests would cover create, edit, duplicates, a closed issue, a forged marker on a person's issue and the size budget.
2. **EIP dimensions.** Record download, validation, binding and normalisation shared with the dashboard aggregate script rather than copied, sections 3 to 10, the extra permissions `actions: read` and `pull-requests: read` added to the template with an upgrade note, and the refusal list in the job summary.
3. **Version currency and setup checks.** Sections 11 and 12, each check with a synthetic fixture.
4. **Controls.** `eip-dashboard-controls.yml` and its caller, the fixed control list, the permission and diff checks, and the optional App token for upgrades.

## Defaults and options

| Decision | Options | Recommended default |
|----------|---------|---------------------|
| Where it runs | A new reusable workflow with its own caller template; or a new job in `eip-repo-health.yml` that every caller must grant the extra permissions | A new workflow, so existing repo health callers keep working unchanged |
| Overflow | Drop sections to the job summary; or post overflow as comments, edited in place | Job summary |
| Trend window | Last 20 runs of the source set; or the lookback window | Last 20, within 30 days |
| Source without a merge queue | Same-repository pull request runs, labelled; or no trend | Pull request runs, labelled as pull request data |
| Duplicate issues | Edit the oldest and comment on the others; or close the others | Edit the oldest, close nothing |
| Closed issue | Open a new one; or reopen it | Open a new one |
| Open pull requests | Up to 30; or none | Up to 30, numbers and gates only |
| Upgrade control | Shown with an App token only; or never | Shown with an App token only |

## Open questions for the owner

- Should the dashboard issue replace the weekly repo health issue in a later minor release, with the weekly issue kept as an option?
- Should a push run on the default branch also write a dashboard record, so that repositories without a merge queue get trusted default-branch data? It would need a record writer in the `publish-baseline` job or a new job.
- Should the issue list the top rules by active count, which come from code and policy rather than from findings, or stay at severity, plugin and category?
- Without a merge queue, should the AI cost and effort totals use pull request runs, whose records are bound but not trusted, or be left out?
- Is a 30-day decisions expiry warning the right horizon?

## Non-goals

- No gate: the issue never blocks a merge and never fails the run on a bad score.
- No finding text, file paths, titles or people in the issue.
- No code or command taken from the issue body.
- No GitHub App for the issue itself; the run's token is enough until the upgrade control.
- No fleet view; that stays with the aggregate.

## Relation to the dashboard aggregate

The [dashboard aggregate](../dashboard-aggregate.md) is the fleet view: an organisation's private dashboard repository, a GitHub App with Actions read on many repositories, a dataset and a static page. The dashboard issue is per repository: it runs in the repository it reports on, with that repository's own token, and needs no GitHub App, no dashboard repository and no stored dataset. Both would read the same records with the same validation, binding and normalisation. They differ on forks (the aggregate keeps them apart, the issue refuses them) and on the source set (the aggregate's index prefers default-branch and merge-queue runs).
