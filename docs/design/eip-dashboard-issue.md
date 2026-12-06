# EIP dashboard issue (design note)

> **Status: plan. Not implemented.** Nothing on this page exists in EIP. No workflow input, script, label, marker or control named here is built. The page describes how the capability would fit the existing architecture, so that the maintainer can decide on it before any code is written.

Each adopting repository would get one living GitHub issue, the **EIP dashboard**, that EIP edits in place instead of opening a new repo-health issue every week, in the way a dependency dashboard issue works. The issue would carry the repo health scores of today and, beside them, the EIP dimensions of the repository: the gate trend, risk, findings, baseline debt, decisions, AI usage and cost, review effort, open pull requests, EIP version currency and setup checks. A later step would add checkboxes that start existing workflows.

## Where it fits

| Existing part | What the dashboard issue takes from it |
|---------------|----------------------------------------|
| `eip-repo-health.yml` and `publish-repo-health.sh` ([Weekly repo health report](../../reporting/repo-health/README.md)) | The caller on `schedule` and `workflow_dispatch`, publishing only from those events, the label created when missing, EIP checked out outside the caller's checkout, the 60,000-byte budget under the GitHub limit of 65,536 characters, and `close-previous`, which touches only issues the github-actions app opened |
| `default_report.py` | The Documentation, CI, Testing and Hygiene scores and their checks, unchanged |
| `dashboard-record.json` ([Dashboard record](../dashboard-record.md), `schemas/dashboard-record.schema.json`) | Gate result, risk tier and score, finding counts by severity, plugin and category, new and existing findings, suppressed and dismissed counts, the AI audit and the review effort of each run |
| The dashboard aggregate ([Records are untrusted](../dashboard-aggregate.md#records-are-untrusted)) | Strict validation of a record and its binding to the run the Actions API reports, and the run kinds `default-branch`, `merge-queue` and `pull-request` |
| The `/eip` commands ([Who can run a command](../baseline-decisions.md#who-can-run-a-command)) | The bot refusal and the REST collaborators permission check, for the controls |
| The baseline decisions file ([Baseline decisions](../baseline-decisions.md#decisions-file)) | Counts of dismissed and accepted entries, and of dismissals that have expired or expire soon |

## Sections of the issue

The body would be rebuilt in full on every publishing run, in this order. Every section would show counts, scores and links only.

1. **Summary.** One line per dimension with its state, the time of the build and a link to the run that built it.
2. **Repo health.** The overall score and the category table that the weekly issue shows today. The per-check tables would stay in a collapsed block when they fit, and otherwise go to the job summary (see the size rule under [Data flow](#data-flow)).
3. **Gate trend.** Pass, fail and advisory over the last 20 trusted runs, oldest first, read with the rules of the aggregate's index: `default-branch` and `merge-queue` runs, or same-repository `pull-request` runs when there are none. A run that pushes to the default branch reports `event: other` in its record and is classed by the Actions API, never by the record.
4. **Risk.** The risk tier and score of the newest trusted run, and the count of runs per tier in the window.
5. **Active findings.** From the newest trusted run: active findings by severity, by plugin and by category, as three small tables.
6. **Baseline debt.** `newFindings` and `existingFindings` of the newest trusted run, or "no baseline" when `baselineProvided` is false.
7. **Suppressions and decisions.** `suppressedFindings` and `dismissedFindings` from the record, and from the decisions file on the default branch: dismissed and accepted entries, expired dismissals, and dismissals that expire in the next 30 days, with a link to the file.
8. **AI usage and cost.** Over the window: runs with AI enabled, runs by AI status, input and output tokens and the summed `estimatedCost` per `currency`, never mixed across currencies.
9. **Review effort.** The median and the highest review effort score and minutes of the pull request runs in the window.
10. **Open pull requests.** Up to 30 open pull requests, newest first: number, a link, and the gate of the newest review run on its current head commit (`pass`, `fail`, `advisory`, `running` or `no run`). No title or author: titles are untrusted text and the record carries no people.
11. **EIP version currency.** The EIP version of the caller's pins against the latest EIP release (see [Version currency and setup checks](#version-currency-and-setup-checks)).
12. **Setup checks.** A pass or fail table with a link to the page that explains each check.

## Data flow

**Workflow.** `eip-repo-health.yml` would build the issue. Only `schedule` and `workflow_dispatch` runs would publish, as today; every other event would write the body to the job summary and upload it as an artefact. The publishing job would need, besides `contents: read` and `issues: write`, `actions: read` to list runs and download artefacts and `pull-requests: read` to list open pull requests; the caller template would grant them only in dashboard mode.

**Finding the issue.** The issue would carry a label (default `eip-dashboard`, created when missing) and a hidden first line, `<!-- eip-dashboard v1 -->`. The job would list open issues with the label and keep only those that the github-actions app opened and whose body starts with the marker. With none, it would create the issue once; with one, it would edit it; with more than one, it would edit the oldest and add one comment to the others that links it, without closing them. An issue that a person closed would be left closed and a new one opened, so closing it is never undone silently.

**Pinning.** Pinning an issue has no REST endpoint, and the GraphQL mutation is not used. The setup page would ask a maintainer to pin the issue by hand once.

**Size.** The body budget would be the 60,000 bytes that `publish-repo-health.sh` uses. Sections would be dropped from the end of the order above, longest tables first, each replaced by one line that points to the job summary of the run; the summary and an uploaded artefact would always hold the full text. Overflow into comments is an option (see [Defaults and options](#defaults-and-options)), because comments pile up on a living issue.

**Reading records.** For each run in a lookback window (default 30 days), the job would list the completed runs of the review caller workflow, matched by its exact path (`review-workflow`, default `.github/workflows/eip-review.yml`), download only the `<artifact-prefix>-dashboard-record` artefact, and apply the validation and the run binding of the dashboard aggregate: the same repository, run id, event, head commit and a timestamp inside the run. A `pull_request_target` run and a fork run would be refused. The gate trend, risk, findings and debt would come from trusted kinds only; pull request runs would feed only the open pull requests section and the AI and effort totals, marked as such. Each refusal would be listed with its reason in the job summary, not in the issue.

**Redaction.** The issue would hold counts only. It would never copy `details`, a finding message, a file path, a pull request title or a login from a record. Strings from records (plugin and category names) would pass through the record schema's patterns and be escaped for Markdown. Links would be built only from validated repository names, run ids and pull request numbers.

## Version currency and setup checks

**Version currency.** The job would read the caller review workflow on the default branch, take the commit SHA of its `uses:` line and its `eip-ref`, and compare it with the commit of the latest EIP release (`GET /repos/<eip-repository>/releases/latest`, then the tag's commit). It would show the pinned release, the latest release and how many minor versions lie between them, with a link to the matching upgrade page. A SHA that matches no release tag would be shown as "not a release".

**Setup checks.**

| Check | Passes when |
|-------|-------------|
| Pins are SHAs | Every EIP `uses:` line and `eip-ref` in the review, baseline command and repo health callers is a 40-character SHA, and each `uses:` SHA equals its `eip-ref` |
| Same release everywhere | The EIP callers pin the same release |
| Review permissions | The review caller grants `contents: read`, `pull-requests: write`, `issues: write` and `security-events: write`, as the [workflow template](../workflow-template.yml) does |
| Records present | The newest trusted run uploaded a valid dashboard record |
| Baseline present | With `use-baseline` set, the newest default-branch run uploaded a baseline; otherwise "not used" |
| Decisions file | The decisions file, when present, parses against its schema |
| Required check | A ruleset on the default branch requires the EIP check (`GET /repos/<org>/<repo>/rules/branches/<default>`) |
| Workflow files protected | A push ruleset restricts `.github/workflows/**`, the control recommended for the `/eip` commands |

A check that the run's token cannot read would show "unknown" with the reason, never "fail".

## Controls (later step)

A later step would add a **Controls** section of checkboxes, each with a fixed id in a hidden marker:

- `rerun-health`: re-run this dashboard build (dispatch of the repo health caller);
- `refresh-baseline`: re-run the newest default-branch review run, which publishes a new baseline;
- `upgrade`: open a pull request that moves every EIP pin to the latest release, with the version read from the releases API, never from the issue text.

**Safety rules.**

- A separate caller would listen to `issues: edited` only, and act only on the issue with the label and the marker that the github-actions app opened.
- The sender must be a user, not a bot or an app, with `permission` `write` or `admin` from the REST collaborators permission endpoint (the maintain role reports `write`).
- The job would compare `changes.body.from` with the new body and act only on a box that changed from unticked to ticked and whose id is in the fixed list. Any other edit would be ignored.
- A tick would only dispatch an existing workflow or open a pull request. Nothing from the issue would be run, evaluated or passed as a parameter.
- Each action would be idempotent: an open upgrade pull request for the same release, or a run of the same workflow already queued, would be linked rather than repeated.
- After acting, the job would rebuild the body from data, so every box is unticked and forged edits do not stick, and add one comment naming who ticked which box, when, and the run or pull request it started. Edits made with the run's token start no new workflow run, so the rebuild cannot loop.

**Tokens.** Dispatch and re-run need `actions: write`. The run's token cannot push a change under `.github/workflows/`, and a pull request it opens starts no workflow runs, so the upgrade control would need a GitHub App token with the workflows permission, passed as an optional secret; without it the box would not be shown.

## Steps

1. **Living issue, repo health only.** A new `eip-repo-health.yml` input, `mode`, with `issue` (the weekly issue, default) and `dashboard`. Dashboard mode would find or create the issue, edit it in place, keep the detail tables in collapsed blocks and never close issues. Tests would cover create, edit, duplicates, a closed issue, a forged marker on a person's issue and the size budget.
2. **EIP dimensions.** Record download, validation and binding shared with the dashboard aggregate script rather than copied, sections 3 to 10, the extra permissions and the refusal list in the job summary.
3. **Version currency and setup checks.** Sections 11 and 12, each check with a synthetic fixture.
4. **Controls.** The `issues: edited` caller, the fixed control list, the permission and diff checks, and the optional App token for upgrades.

## Defaults and options

| Decision | Options | Recommended default |
|----------|---------|---------------------|
| Mode | `issue` (weekly issue) or `dashboard` | `issue`, so no adopter changes without asking |
| Overflow | Drop sections to the job summary; or post overflow as comments, edited in place | Job summary |
| Trend window | Last 20 trusted runs; or the lookback window | Last 20, within 30 days |
| Duplicate issues | Edit the oldest and comment on the others; or close the others | Edit the oldest, close nothing |
| Closed issue | Open a new one; or reopen it | Open a new one |
| Open pull requests | Up to 30; or none | Up to 30, numbers and gates only |
| Upgrade control | Shown with an App token only; or never | Shown with an App token only |

## Open questions for the owner

- Should dashboard mode become the default in a later minor release, with the weekly issue kept as an option?
- Should the issue list the top rules by active count, which come from code and policy rather than from findings, or stay at severity, plugin and category?
- Should pull request runs count towards the AI cost and effort totals, given that their records cannot be verified, or should those totals use trusted runs only?
- Is a 30-day decisions expiry warning the right horizon?

## Non-goals

- No gate: the issue never blocks a merge and never fails the run on a bad score.
- No finding text, file paths, titles or people in the issue.
- No code or command taken from the issue body.
- No GitHub App for the issue itself; the run's token is enough until the upgrade control.
- No fleet view; that stays with the aggregate.

## Relation to the dashboard aggregate

The [dashboard aggregate](../dashboard-aggregate.md) is the fleet view: an organisation's private dashboard repository, a GitHub App with Actions read on many repositories, a dataset and a static page. The dashboard issue is per repository: it runs in the repository it reports on, with that repository's own token, and needs no GitHub App, no dashboard repository and no stored dataset. Both would read the same records with the same validation and binding, so one repository's issue and its row in the fleet view agree.
