# EIP dashboard issue (design note)

> **Status: steps 1 to 3 delivered; step 4 is in progress (parts 1 and 2 of 4 built: rendering and tamper check of the controls issue, and the rebuild job that creates and edits it).** Step 1, the living status issue with the repo health section, step 2, the EIP dimensions (sections 3 to 10 and the "Needs you now" lines that depend on them), and step 3, version currency and setup checks (sections 11 and 12 and their "Needs you now" lines), are built: see [EIP dashboard issue](../dashboard-issue.md). The counts from the baseline decisions file in section 7, the setup checks "Records present", "Decisions file" and "Required check" of the table below, and most of step 4 (the controls issue) are not built: part 1, the logic that renders the controls issue and checks an edit against it, is built in `.github/scripts/eip_dashboard_controls.py`, and part 2, the rebuild job, creates and edits the controls issue when a caller sets `controls: true` (see [Controls issue](../dashboard-issue.md#controls-issue)), but no workflow acts on a tick yet. The page describes how the capability fits the existing architecture, so that the maintainer can decide on the later steps before their code is written.

Each adopting repository would get one living GitHub issue, the **EIP dashboard**, that EIP edits in place instead of opening a new repo-health issue every week, in the way a dependency dashboard issue works. This **status issue** would carry the repo health scores of today and, beside them, the EIP dimensions of the repository: the gate trend, risk, findings, baseline debt, decisions, AI usage and cost, review effort, open pull requests, EIP version currency and setup checks. It is rebuilt on every scheduled or dispatched run and carries no checkboxes. A later step would add a second, optional **controls issue** with checkboxes that start existing workflows; it exists only in a repository that enables controls.

The two issues are split by purpose. A tick on a checkbox saves an edit against the body that the person loaded. When the issue is rebuilt between the load and the tick, GitHub refuses the edit with "unable to update the issue" and the tick is lost. So checkboxes stay off anything that refreshes often: the controls issue body changes only when its inputs change.

## Where it fits

| Existing part | What the dashboard issue takes from it |
|---------------|----------------------------------------|
| `eip-repo-health.yml` and `publish-repo-health.sh` ([Weekly repo health report](../../reporting/repo-health/README.md)) | The pattern, not the workflow itself: the caller on `schedule` and `workflow_dispatch`, publishing only from those events, the label created when missing, EIP checked out outside the caller's checkout, the 60,000-byte budget under the GitHub limit of 65,536 characters, and `close-previous`, which touches only issues the github-actions app opened |
| `default_report.py` | The Documentation, CI, Testing and Hygiene scores and their checks, unchanged |
| `dashboard-record.json` ([Dashboard record](../dashboard-record.md), `schemas/dashboard-record.schema.json`) | Gate result, risk tier and score, finding counts by severity, plugin and category, new and existing findings, suppressed and dismissed counts, the AI audit and the review effort of each run |
| The dashboard aggregate ([Records are untrusted](../dashboard-aggregate.md#records-are-untrusted)) | Strict validation of a record and its binding to the run the Actions API reports, the normalisation of strings and maps, and the run kinds `merge-queue` and `pull-request` |
| The `/eip` commands ([Who can run a command](../baseline-decisions.md#who-can-run-a-command)) | The bot refusal and the REST collaborators permission check, for the controls, and the command path that records a dismissal or an acceptance |
| The baseline decisions file ([Baseline decisions](../baseline-decisions.md#decisions-file)) | Counts of dismissed and accepted entries, and of dismissals that have expired or expire soon |

## Sections of the issue

The status issue body would be rebuilt in full on every publishing run, in this order. Every section would show counts, scores and links only. GitHub issues have no tabs, so the body is folded to stay readable on a phone: section 1 is always open and short, and sections 2 to 12 each sit in a closed `<details>` block whose summary line holds the section's headline state.

1. **Needs you now.** Always open. One line each, with a link, for what needs a person: the newest gate of the source set failing (see [Which records count](#which-records-count)), an outdated EIP pin, failing setup checks, and the counts of expired dismissals and of open pull requests whose gate fails. When nothing needs attention it says so in one line. It ends with the time of the build, a link to the run that built it and, when controls are enabled, a link to the controls issue.
2. **Repo health.** The overall score and the category table that the weekly issue shows today. The per-check tables would stay in a nested `<details>` block when they fit, and otherwise go to the job summary (see the size rule under [Data flow](#data-flow)).
3. **Gate trend.** Pass, fail and advisory over the last 20 runs of the source set, oldest first, with the source named in the section heading.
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

**Workflow.** A new reusable workflow, `eip-dashboard-issue.yml`, with its own caller template, would build the issues. `eip-repo-health.yml` keeps its own weekly issue and its own template. The permissions of a called workflow's jobs are fixed: a job that asks for more than the caller grants fails the run at startup, even when an input would skip it. So the extra permissions cannot hang on an input of `eip-repo-health.yml`; a second job there breaks every caller that does not grant them. The repo health workflow's read-only `flow` job, which reads its delivery data, is such a job: it asks for `pull-requests: read` and `actions: read`, and its callers grant them (a breaking change listed in the changelog). The new workflow's rebuild job would ask for `contents: read`, `issues: write`, `actions: read` to list runs and download artefacts, and `pull-requests: read` to list open pull requests, and its template would grant exactly these. It would run `default_report.py` from the EIP checkout for the repo health section. Only `schedule` and `workflow_dispatch` runs would publish; every other event would write the body to the job summary and upload it as an artefact. The rebuild job would use a concurrency group per repository, so two rebuilds never edit the issues at the same time; a pending rebuild that a newer one replaces loses nothing, because the newer one reads the same data or fresher. A repository that adopts the dashboard issue would remove its repo health caller, or keep both while it compares them.

**Owning the issues.** The bot owns both issues. The status issue would carry a label (default `eip-dashboard`) and a hidden first line, `<!-- eip-dashboard v1 -->`; the controls issue the label `eip-dashboard-controls` and the line `<!-- eip-dashboard-controls v1 -->`. The job would list the issues in every state that `github-actions[bot]` created, and an issue would count only when that app created it and its body starts with the marker, or, as a fallback when the marker is missing, its title is exactly the default title. An issue that a person or another app opened with the same label or title is ignored and never edited. With no issue, the job would create one once; with one, it would use it; with more than one, it would use the oldest and add one comment to the others that links it, without closing them. A missing label is added again. A closed issue is reopened, never duplicated, so the issue keeps its history and its link. The body is edited only when its content, apart from the build time, differs from the body on the issue, so a run with nothing new makes no edit and sends no notification.

**Pinning.** The job would pin the status issue with the GraphQL `pinIssue` mutation, which the run's token may call from inside the workflow with `issues: write`. When the call fails, for example because the repository already has the most pinned issues GitHub allows, the job would note it in the job summary, and the setup page would ask a maintainer to pin the issue by hand once.

**Size.** The body budget would be the 60,000 bytes that `publish-repo-health.sh` uses, under the GitHub limit of 65,536 characters. Sections would be dropped from the end of the order above, longest tables first, each replaced by one line that points to the job summary of the run; the summary and an uploaded artefact would always hold the full text. Truncation never cuts through a link, a code span or bold text: it cuts only at the end of a line outside them. Overflow into comments is an option (see [Defaults and options](#defaults-and-options)), because comments pile up on a living issue.

**Body hygiene.** A relative link in a body becomes an absolute link, `https://github.com/<org>/<repo>/blob/<branch>/<path>`, because a relative link in an issue does not resolve against the repository. Every `- [ ]` and `- [x]` outside the controls block is escaped, so no stray checkbox appears in the status issue, which has no controls block at all, or in the text around the controls.

**Reading records.** For each run in a lookback window (default 30 days), the job would list the completed runs of the review caller workflow, matched by its exact path (`review-workflow`, default `.github/workflows/eip-review.yml`), download only the `<artifact-prefix>-dashboard-record` artefact, and apply the validation and the run binding of the dashboard aggregate: the same repository, run id, event, head commit and a timestamp inside the run. A `pull_request_target` run would be refused, as the aggregate refuses it. The aggregate keeps a fork run apart as the kind `fork`; this design would refuse it instead, because the issue has no place to show it apart. Each refusal would be listed with its reason in the job summary, not in the issue.

**Retention.** Artefacts of a review run live for `artifact-retention-days` of the review caller, 14 days by default. With the default, the 30-day lookback finds only the last 14 days of records. The setup page would recommend 30 or more, as the trend report does, and the "Needs you now" block would state the days actually covered.

### Which records count

The review job of `eip-pr-review.yml` runs only for pull request events (`pull_request`, and `pull_request_target`, whose runs are refused as above) and `merge_group` events. A push to the default branch runs only the `publish-baseline` job, which uploads `<artifact-prefix>-baseline` and no dashboard record. So no default-branch record exists to read, and the rule is:

- **With a merge queue,** the source set is the `merge-queue` runs. They are the trusted data: each reviews the commit that lands on the default branch. A merge group run executes the queued pull request's own copy of the review workflow file, so "trusted" assumes branch protection or a push ruleset on `.github/workflows/**`, the same assumption as the dashboard aggregate.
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
| Review permissions | The review caller grants exactly `contents: read`, `pull-requests: write`, `issues: write` and `security-events: write`, no less and no more (an extra scope fails), as the [workflow template](../workflow-template.yml) does |
| Records present | The newest run of the source set uploaded a valid dashboard record |
| Baseline present | With `use-baseline` set, the newest default-branch run uploaded a baseline; otherwise "not used" |
| Decisions file | The decisions file, when present, parses against its schema |
| Required check | A ruleset on the default branch requires the EIP check (`GET /repos/<org>/<repo>/rules/branches/<default>`). Classic branch protection may require it instead, and the run's token cannot read classic protection, so with no ruleset match the check shows "unknown", not "fail" |
| Workflow files protected | A push ruleset restricts `.github/workflows/**`, the control recommended for the `/eip` commands (`GET /repos/<org>/<repo>/rulesets?targets=push`, then `GET /repos/<org>/<repo>/rulesets/<id>` for its file path rules) |

A check that the run's token cannot read would show "unknown" with the reason, never "fail".

## Controls (later step)

A later step would add the **controls issue**, created only when the caller enables controls (`controls: true`, default false). Its body is a short controls block of checkboxes, each with a fixed id in a hidden marker, and a link back to the status issue. The rebuild job renders it from data on every run but edits it only when the rendered controls change, for example when a new EIP release appears or a box becomes available, so a tick is almost never made against a stale body. The fixed list:

- `rerun-health`: re-run the dashboard build (dispatch of the dashboard issue caller);
- `refresh-baseline`: dispatch the review caller on the default branch, so its `publish-baseline` job reviews the current head and publishes a new baseline. A re-run is not used: it reuses the original commit, which gives a stale baseline, and runs older than 30 days cannot be re-run. The box would be shown only when the review caller declares `workflow_dispatch` and sets `publish-baseline: true`;
- `upgrade`: open a pull request that moves every EIP pin to the latest release, with the version read from the releases API, never from the issue text.

**Config controls.** The controls issue would also show the current policy of the default branch, read from the policy file there, as a short block of fixed choices, each stated in plain words with its effect, for example "AI review on, model X, at most 0.25 USD per run":

- `ai.enabled`: AI review on or off;
- `ai.provider`: one choice per provider in `ai.allowedProviders`;
- `ai.model` (also spelled `ai.deployment`): one choice per exact model name in `ai.allowedModels`; a pattern entry such as `gpt-4o*` or `*` is not offered, and with no list (no restriction) the block offers no model choice;
- `ai.maxCostPerRun`: a fixed list of presets for the hard cost stop of a run (`ai.costBudgetPerRun`, which cuts a large diff to fit one request's estimated input cost, is shown but not offered);
- advisory or gating (`gate.advisoryOnly`); the caller's `advisory-only` workflow input (default true) also keeps a run advisory, a tick cannot change it, and the block says so when it is set;
- `gate.newFindingsOnly`: gate only on findings that are new against the baseline;
- `dashboard.details`: finding details in the dashboard record on or off.

A tick opens a pull request that makes that one change to the policy file and nothing else. The pull request gets the usual review, CI and the EIP review; with `policy-source: base`, the default, a pull request run reads the policy from its base branch, so the change takes effect only after a person merges it; with `policy-source: head` or `head-fallback` the block offers no choices, because the pull request would review itself under its own change. The choices come only from the fixed list that the job renders from the default-branch policy and its allow-lists, never from free text; a key that the organisation policy lists under `locked:` is shown but never offered; and the tamper check and every rule of the controls below apply to them. Secrets, such as AI keys and endpoints, are never set from the issue: the block shows only whether each one is present, with a link to the repository's secrets settings.

A control that records a decision EIP already records, such as dismissing or accepting a finding, would go through the existing `/eip` command path and its decisions file, never through a path of its own.

**Safety rules.**

- **Who and what counts.** A separate reusable workflow, `eip-dashboard-controls.yml`, with its own caller, would listen to `issues: edited` only. Its act job would act only when the edited issue is the bot's controls issue (see [Owning the issues](#data-flow)), the event carries `changes.body` (a title edit is ignored), the sender's `type` is `User` (never a bot or an app), and the sender's `permission` from the REST collaborators permission endpoint is `write` or `admin` (the maintain role reports `write`). It would act only on boxes that went from unticked to ticked in that edit, found by comparing `changes.body.from` with the new body; a box that was already ticked, or that a person unticks, does nothing.
- **Untampered controls only.** The control lines of the edit's before and after bodies, with the tick state ignored, must match exactly the controls block that the current default-branch data renders. Otherwise the job refuses the whole edit and replies "The controls changed or do not match the current data; tick again after the refresh", and the next rebuild restores the block. This stops a person relabelling a control so that its text says one thing and its marker another, and stops a forged line for a box that the data does not show, such as `upgrade` without the App token.
- **Line splitting.** Every parser normalises CRLF to LF first and then splits on `\n` only. A generic line splitter is never used: Python's `str.splitlines` also splits on `\r`, `\x0b`, `\x0c`, `\x1c` to `\x1e`, `\x85`, U+2028 and U+2029, so a forged control hidden behind one of them would pass the tamper check in one parser and be read as a line by another.
- **A tick never acts directly.** A tick only dispatches an existing workflow or opens a pull request, and the job replies on the issue with who ticked which box and the run or pull request it started. Nothing from the issue is run, evaluated or passed as a parameter. A step that is destructive keeps its own environment approval in the workflow it starts. A release approval is never a checkbox: the issue links to the run's "Review deployments" page instead.
- **No concurrency group on the act job.** GitHub keeps one pending run per concurrency group and cancels an older pending run when a newer one queues. A tick exists only in the diff of its own `edited` event, so a cancelled run would lose it silently. Each act run therefore runs on its own; only the rebuild job is serialised.
- **Replay.** Each action is idempotent. No new pull request is opened while one for the same control and target is open, and the branch name carries the control, the target and the day (`eip-controls/<control>-<target>-<yyyy-mm-dd>`), so a branch of that name means the tick is already handled. A run of the same workflow that is already queued is linked rather than repeated.
- **No shared append point.** A control that writes a record writes one new file per tick, named by control, target and run id, never a line appended to a shared file, so two tick pull requests never conflict.
- **Account limit.** A permission check cannot tell a person from an agent or an automation that acts with that person's account. The setup page would tell adopters not to let automation edit the controls issue, or to give such automation a separate machine account without write access. Only a person merges a tick pull request.

**Platform facts.**

- Edits and comments made with the run's token start no workflow run, so a rebuild or a reply cannot start the act job or loop.
- A pull request opened with the run's token starts no `pull_request` workflows, so a tick pull request shows no checks. A reviewer starts them by closing and reopening it, or by pushing a commit to its branch, as for a decisions pull request; with the EIP check required, the pull request cannot merge until a person does so.
- A control that opens a pull request with the run's token needs the repository (or organisation) setting "Allow GitHub Actions to create and approve pull requests". Without it the job replies that the setting is off.

**Tokens.** The act job would ask for `issues: write` to reply, `actions: write` to dispatch, and `contents: write` and `pull-requests: write` only for a control that opens a pull request. The run's token cannot push a change under `.github/workflows/`, so the upgrade control would need a GitHub App token with the workflows permission, passed as an optional secret; without it the box would not be shown. A pull request opened with that App token starts its checks by itself.

## Steps

1. **Living status issue, repo health only.** (Delivered: [EIP dashboard issue](../dashboard-issue.md).) The new `eip-dashboard-issue.yml` and its caller template, granting only `contents: read` and `issues: write` at this step. It would find or create the status issue under the ownership rules, reopen it when closed, add a missing label, pin it, edit it only when the content changes, fold the sections, apply the body hygiene and never close issues. This step does not touch `eip-repo-health.yml`, which keeps its own weekly issue (its read-only `flow` job and the two permissions it needs are described under [Data flow](#data-flow)). Tests would cover create, edit, no edit when only the build time differs, duplicates, a closed issue, a missing label, a forged marker or the same title on a person's issue, relative links, an escaped stray checkbox, truncation next to a link, a code span and bold text, and the size budget.
2. **EIP dimensions.** (Delivered: [How the issue reads review records](../dashboard-issue.md#how-the-issue-reads-review-records). The record reader loads the dashboard aggregate script; the step-1 workflow's single job asks for the two extra scopes, because a called job's permissions are fixed and a second job would fail every caller that does not grant them all the same. The counts from the decisions file in section 7 are not built.) Record download, validation, binding and normalisation shared with the dashboard aggregate script rather than copied, sections 3 to 10, the extra permissions `actions: read` and `pull-requests: read` added to the template with an upgrade note, and the refusal list in the job summary.
3. **Version currency and setup checks.** (Delivered: [Version currency](../dashboard-issue.md#version-currency) and [Setup checks](../dashboard-issue.md#setup-checks). `collect` reads every workflow file on the default branch through the contents API, line by line with strict patterns, and EIP's releases and tags; the pinned release is the one whose tag points at the pinned commit. The built checks are the pins (full SHA, a version comment that names the commit's release, `eip-ref` and `eip-version` that agree), the same release in every caller, the review caller's permissions against the template, the baseline and the push ruleset on `.github/workflows/**`; a missing ruleset shows unknown, because classic branch protection is not readable with the run's token. No permission is added. "Records present" is covered by the "Needs you now" line for no valid record; "Decisions file" waits for the section 7 counts, and "Required check" is not built.) Sections 11 and 12, each check with a synthetic fixture, and the "Needs you now" lines that depend on them.
4. **Controls.** (In progress. Part 1, built: `.github/scripts/eip_dashboard_controls.py` renders the controls issue body from a set of checked facts (the fixed control list, the config choices from the default-branch policy and its allow-lists, locked keys shown but not offered (a lock on a section, such as `ai`, covers every key under it, and names match in any letter case, as the Review Host matches them), a key that no policy layer sets shown with the Review Host's default and marked "the default", no box that would change nothing, no choice unless `policy-source` is `base`, the provisional hard cost stop presets 0.10, 0.25, 0.50 and 1.00 in the policy's `ai.costCurrency` (USD when the policy does not set it, as in the Review Host), offered only when both token rates are set, and secrets shown as present or missing only), and holds the tamper check, the sender check, the tick transitions (the tamper check runs first, only boxes that the current data renders count, and at most one setting per edit) and the change detection, with tests. It acts on nothing. Part 2, built: with `controls: true`, the job of `eip-dashboard-issue.yml` runs `.github/scripts/eip-dashboard-controls-issue.py`, which reads the facts through the contents API at the head commit of the default branch (the review caller's hand start, inputs and mapped AI secrets; the effective policy of the EIP base, organisation and repository layers with `locked:` and `lockPresets:` applied and `ai.deployment` read as `ai.model`; the pinned and latest EIP releases from the version currency data), takes each AI secret only as true or false from optional secrets of the workflow, and creates and edits the controls issue under the ownership rules of the status issue (marker only, no title fallback), editing it only when the body changes in more than its ticks; no permission is added. Planned parts: 3, `eip-dashboard-controls.yml` and its caller, the act job without a concurrency group, for `rerun-health` and `refresh-baseline`, which skips an edit whose event has no `changes.body` (a title edit); 4, the one-change policy pull requests, one record file per tick, the replay rules, and the `upgrade` control with the optional App token.) The optional controls issue, `eip-dashboard-controls.yml` and its caller, the fixed control list, the sender, permission, transition and tamper checks, the act job without a concurrency group, the replay and record-file rules, the optional App token for upgrades, and the config controls (the policy block rendered from the default-branch policy and its allow-lists, one-change policy pull requests, secrets shown only as present or missing). Tests would cover a tick by a bot, an app and a reader, a box ticked before the edit, a relabelled control, a config choice that is not in the rendered list, a policy pull request that changes more than one value, a forged line behind CRLF, a lone `\r`, `\x85`, U+2028 and U+2029, two ticks in quick succession, and a repeated tick while its pull request is open.

## Defaults and options

| Decision | Options | Recommended default |
|----------|---------|---------------------|
| Where it runs | A new reusable workflow with its own caller template; or a new job in `eip-repo-health.yml` that every caller must grant the extra permissions | A new workflow, so a repository can adopt the dashboard issue and the weekly repo health issue separately |
| Issues | One issue with status and checkboxes; or a status issue and a separate controls issue | A status issue without checkboxes, and a controls issue only when controls are enabled |
| Controls | Enabled by default; or off until the caller sets `controls: true` | Off |
| Layout | Every section open; or "Needs you now" open and the rest in `<details>` blocks | "Needs you now" open, the rest folded |
| Overflow | Drop sections to the job summary; or post overflow as comments, edited in place | Job summary |
| Trend window | Last 20 runs of the source set; or the lookback window | Last 20, within 30 days |
| Source without a merge queue | Same-repository pull request runs, labelled; or no trend | Pull request runs, labelled as pull request data |
| Duplicate issues | Use the oldest and comment on the others; or close the others | Use the oldest, close nothing |
| Closed issue | Reopen it; or open a new one | Reopen it, never duplicate |
| Pinning | `pinIssue` from the workflow; or by hand | `pinIssue`, with pinning by hand as the fallback |
| Act job concurrency | A concurrency group; or none | None; only the rebuild job is serialised |
| Checks on tick pull requests | Started by a reviewer; or by an App token | Started by a reviewer, merged by a person |
| Open pull requests | Up to 30; or none | Up to 30, numbers and gates only |
| Upgrade control | Shown with an App token only; or never | Shown with an App token only |

## Open questions for the owner

- Which presets should `ai.maxCostPerRun` offer as config controls, and should the list be configurable per repository? Part 1 of step 4 uses 0.10, 0.25, 0.50 and 1.00 as provisional presets until this is answered.
- Should a config control pull request also need an approval from a code owner of the policy file, beyond the usual review?
- Should the dashboard issue replace the weekly repo health issue in a later minor release, with the weekly issue kept as an option?
- Should a push run on the default branch also write a dashboard record, so that repositories without a merge queue get trusted default-branch data? It would need a record writer in the `publish-baseline` job or a new job.
- Should the issue list the top rules by active count, which come from code and policy rather than from findings, or stay at severity, plugin and category?
- Without a merge queue, should the AI cost and effort totals use pull request runs, whose records are bound but not trusted, or be left out?
- Is a 30-day decisions expiry warning the right horizon?
- Should the controls issue offer dismissing and accepting findings through the existing `/eip` command path, or leave decisions to pull request comments?
- Should the controls workflow take an optional App token for every pull request it opens, so that tick pull requests start their checks by themselves?

## Non-goals

- No gate: the issue never blocks a merge and never fails the run on a bad score.
- No finding text, file paths, titles or people in the issue.
- No code or command taken from the issue body.
- No checkbox on the status issue, and no release approval as a checkbox.
- No GitHub App for the issue itself; the run's token is enough until the upgrade control.
- No fleet view; that stays with the aggregate.

## Relation to the dashboard aggregate

The [dashboard aggregate](../dashboard-aggregate.md) is the fleet view: an organisation's private dashboard repository, a GitHub App with Actions read on many repositories, a dataset and a static page. The dashboard issue is per repository: it runs in the repository it reports on, with that repository's own token, and needs no GitHub App, no dashboard repository and no stored dataset. Both would read the same records with the same validation, binding and normalisation. They differ on forks (the aggregate keeps them apart, the issue refuses them) and on the source set (the aggregate's index prefers default-branch and merge-queue runs).
