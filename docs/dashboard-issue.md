# EIP dashboard issue

The EIP dashboard issue is one living GitHub issue per repository that EIP keeps up to date, instead of opening a new issue on every run. A reusable workflow, `eip-dashboard-issue.yml`, rebuilds it on a schedule and edits it in place only when something changed, so a quiet day sends no notification. It is informational only: it never blocks a pull request and never fails on a bad score.

This page describes steps 1 to 3 of the [design note](design/eip-dashboard-issue.md): the issue carries the repo health scores, the EIP dimensions read from your EIP reviews (gate trend, risk, findings, baseline debt, suppressions, AI usage and cost, review effort and open pull requests), the EIP version you run against the latest release, and setup checks. It also describes the optional [controls issue](#controls-issue) that the same workflow keeps with `controls: true`; the [controls workflow](dashboard-controls.md) acts on its boxes that start a workflow. The counts from the baseline decisions file and the setting boxes that open a policy pull request are planned steps, listed in the design note.

## Set up

1. Copy [`docs/dashboard-issue-template.yml`](dashboard-issue-template.yml) into your repository as `.github/workflows/eip-dashboard-issue.yml`. It runs daily and by hand (`workflow_dispatch`), and grants exactly `contents: read`, `issues: write`, `actions: read` and `pull-requests: read`. If your review caller is not `.github/workflows/eip-review.yml`, or sets an `artifact-prefix` other than `eip`, pass `review-workflow` and `artifact-prefix` (see [Inputs](#inputs)).
2. Pin the release: replace both `<sha>` with the full commit SHA of the release tag in the `uses:` comment, `v1.9.0` (or of a later release tag, with the comment set to that tag). `eip-dashboard-issue.yml` ships in 1.8.0; the [controls issue](#controls-issue) (`controls: true`) and the version currency and setup checks need 1.9.0 or later. Pin it as for the [repo health workflow](../reporting/repo-health/README.md#set-up-in-two-minutes).
3. Commit and push to the default branch, then run it once: **Actions** tab → **EIP dashboard issue** → **Run workflow**.

A caller copied before the review sections existed grants only `contents: read` and `issues: write`. Add `actions: read` and `pull-requests: read` to it when you move its pin: the workflow's job asks for all four, and GitHub fails a run at startup when a called job asks for more than its caller grants.

For a full 30-day window, set `artifact-retention-days` of your review caller to 30 or more: the review keeps its artefacts 14 days by default, and the issue can read only the records that still exist.

GitHub Issues must be turned on, and the Actions policy of the repository and its organisation must allow reusable workflows from the EIP repository. The weekly [repo health report](../reporting/repo-health/README.md) keeps working unchanged; remove its caller when the dashboard issue replaces it, or keep both while you compare them.

## What the issue shows

The issue is titled **EIP dashboard** and carries the label `eip-dashboard`. GitHub issues have no tabs, so the body is folded to stay readable on a phone:

1. **Needs you now** is always open. It lists, one line each with a link, what needs a person:
   - the EIP gate failed on the newest merge queue run (trusted data, see [Which records count](#which-records-count)); without a merge queue, a failing pull request shows in the next line instead;
   - open pull requests whose gate fails on their current commit;
   - no valid review record in the lookback window, so the review sections are empty;
   - the review runs could not be listed;
   - the EIP version you run is a minor release or more behind the latest release, or a newer release fixes a security problem (see [Version currency](#version-currency));
   - each [setup check](#setup-checks) that fails, with what is wrong in plain words.

   When nothing needs attention it reads "Nothing needs you now.". A "Review data" line says how many records were read, how many days of the window they cover (with a retention hint when they cover less) and how many were refused; the job summary of the run lists each refusal with its reason. It ends with a "Built on" line: the time of the last content change and a link to the workflow run that made it. A run that finds nothing new leaves the issue as it is, so this is not the time of the latest run; the Actions tab lists every run. Expired dismissals join this list with a planned step.
2. **Repo health** is a closed `<details>` block whose summary line holds the overall score and each category score, for example **Repo health: 69/100** (Documentation 25/100, CI 50/100, Testing 100/100, Hygiene 100/100). Inside are a short explanation of the scores, a category table with the checks passed, and the per-check tables in a nested `<details>` block. Each repo health score runs from 0 to 100: a category score is the share of its checks that pass (a skipped or not applicable check does not count), and the overall score is the average of the category scores that have a check to count. The checks and the rules are those of the [weekly repo health report](../reporting/repo-health/README.md#what-the-issue-looks-like), run by the same `default_report.py`, so the repo health score here is the same number as Repo hygiene in the weekly issue for the same commit and the same `not-applicable` setting. A check that is [not applicable](../reporting/repo-health/README.md#not-applicable-checks) is still listed, with "not applicable" as its result, and a line under the category table names it with its check id and why: by default LICENSE (`license`) and CODEOWNERS (`codeowners`) when GitHub reports the repository as private, or the checks that the `not-applicable` [input](#inputs) lists. The workflow reads the private flag from the event that started the run (`repository.private`, the same event data that gives it the default branch), so it needs no extra API call or permission; when the event data has no flag, the run adds a warning and every check counts unless `not-applicable` lists it. These not applicable checks, the private-repository defaults included, need the first EIP release after 1.9.0 (listed under Unreleased in the [changelog](../CHANGELOG.md) until then); with 1.9.0 every check counts.
3. **Gate trend.** Pass, fail and advisory over the last 20 runs of the source set, oldest first, each linked to its workflow run. Pass means the deterministic checks found nothing that blocks a merge, fail that they did, and advisory that the run reports without blocking.
4. **Risk.** The risk tier (Low, Medium, High or Critical) and score (0 to 100) of the newest run, and the runs per tier in the window.
5. **Active findings.** From the newest run: active findings (not suppressed or dismissed) by severity, by plugin (the EIP check that reported them) and by category, at most 25 rows per table.
6. **Baseline debt.** New findings (not in the default branch's baseline) and existing findings (baseline debt) of the newest run, or "no baseline".
7. **Suppressions and dismissals.** Suppressed findings (by the policy, an inline `eip-ignore` or a recorded dismissal) and dismissed findings (by `/eip dismiss`) of the newest run.
8. **AI usage and cost.** Over the window: runs with AI review on, runs by AI status, input and output tokens, and the estimated cost summed per currency, never mixed across currencies. The cost is an estimate from the policy's token rates, not a bill.
9. **Review effort.** The median and highest review effort score (1 to 5) and minutes of the same-repository pull request runs in the window, labelled as pull request data.
10. **Open pull requests.** Up to 30, newest first: the number, a link and the gate of the newest review run on its current commit (pass, fail, advisory, still running, no run yet, older than the window, no valid record, or from a fork and not read). No title or author: anyone who opens a pull request writes them.
11. **EIP version.** The EIP release your review workflow pins, the latest release and how many releases lie between, for example "You run EIP 1.7.0 (in `.github/workflows/eip-review.yml`, commit 0123abc); 1.8.0 is out, 1 release newer (upgrade guide)". A table lists every workflow file on the default branch that calls an EIP workflow, the workflow it calls, the pinned commit (linked) and its release. See [Version currency](#version-currency).
12. **Setup checks.** A table of the [setup checks](#setup-checks), each with pass, fail, unknown or not used, and what it found in plain words.

Sections 2 to 12 are closed `<details>` blocks whose summary line holds the headline, for example **Gate trend: 18 pass, 1 fail, 1 advisory over the last 20 merge queue runs**. Every section shows counts, scores and links only, explains its terms in words, and names its source. Sections 3 to 8 appear once at least one valid record is read.

The issue has no checkboxes. A tick on a checkbox saves an edit against the body that the person loaded, and GitHub refuses it when the issue was rebuilt in between, so checkboxes stay off an issue that refreshes often.

## Inputs

Every input except `eip-ref` is optional.

| Input | Default | What it does |
|-------|---------|--------------|
| `eip-ref` | (required) | The full commit SHA of an EIP release tag, the same SHA as the `uses:` line. It supplies the report generator and the issue script. |
| `eip-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Where `eip-ref` is read from, for a mirror or a fork. |
| `issue-label` | `eip-dashboard` | The label of the issue: created when missing, and added to the issue again when someone removes it. One line of at most 50 characters, without a comma and not starting with `-`. |
| `pin` | `true` | Pin the issue when it is created or reopened. Best effort: when GitHub refuses, for example because the repository already has the most pinned issues GitHub allows, the run adds a notice and you pin the issue by hand once. Unpinning it by hand is respected. |
| `review-workflow` | `.github/workflows/eip-review.yml` | The path of your review caller workflow. A run counts only when its workflow path is exactly this path. |
| `artifact-prefix` | `eip` | The `artifact-prefix` input of your review caller; the records are read from its `<artifact-prefix>-dashboard-record` artefacts. |
| `lookback-days` | `30` | Days of review runs to read, a whole number from 1 to 90. Records older than the review caller's `artifact-retention-days` (14 by default) no longer exist. |
| `not-applicable` | `default` | Needs the first EIP release after 1.9.0 (listed under Unreleased in the [changelog](../CHANGELOG.md) until then). Which file checks are [not applicable](../reporting/repo-health/README.md#not-applicable-checks), so they neither count nor cost points in the repo health score. The same input, with the same values and the same fixed list of check ids, as the weekly repo health workflow: `default` (or empty) leaves out LICENSE and CODEOWNERS when the repository is private, `none` counts every check, and check ids separated by commas (from `readme`, `license`, `codeowners`, `security`, `workflows`, `pinned`, `tests`, `large-files` and `todos`), for example `license,codeowners`, leave out exactly those checks. Any other value stops the run at its first step with an error that names the allowed ids; the value itself is never printed. |
| `controls` | `false` | Also keep the [controls issue](#controls-issue), titled `EIP dashboard controls` with the label `eip-dashboard-controls`. A tick acts only once you add the [controls workflow](dashboard-controls.md). |
| `dry-run` | `false` | Build the body, write it to the job summary and upload it, and write nothing to the repository. Runs whose event is not `schedule` or `workflow_dispatch` are always dry runs. |

The workflow has three outputs: `issue-url` (empty in a dry run), `controls-issue-url` (empty in a dry run or without `controls: true`) and `dry-run`.

It takes six optional secrets, read only with `controls: true`: `azure-ai-endpoint`, `azure-ai-key`, `azure-ai-deployment`, `openai-api-key`, `ai-api-key` and `anthropic-api-key`, the AI secrets of the [review workflow](workflow-template.yml). Pass the same secrets as your review caller passes. The workflow turns each into `true` or `false` before any script runs, so no script sees a value; the controls issue uses them only to show each secret as present or missing.

## How it works

1. **Trigger and permissions.** Only `schedule` and `workflow_dispatch` runs write to the issue; a call from any other event, such as `pull_request` or `push`, builds the body as a dry run. The job requests `contents: read`, `issues: write`, `actions: read` (to list the review runs and download their records) and `pull-requests: read` (to list the open pull requests) and nothing else. A called job's permissions are fixed, so these cannot depend on an input. Publishing runs of one repository share a concurrency group, so two runs never edit the issue at the same time.
2. **Set-up.** EIP is checked out at `eip-ref` and moved to the runner's temporary folder before your repository is checked out with `persist-credentials: false`, so your repository's files cannot change the EIP code that runs. Every input reaches the scripts through environment variables.
3. **Read the records.** `.github/scripts/eip-dashboard-issue.py collect` reads the review records and the open pull requests, as described under [How the issue reads review records](#how-the-issue-reads-review-records), and the caller workflow files, EIP releases, baseline artefacts and push rulesets, as described under [Version currency](#version-currency) and [Setup checks](#setup-checks), and writes them to `records.json`. A failed listing is shown in the issue and does not fail the run.
4. **Build.** `default_report.py` scores the checkout and `.github/scripts/eip-dashboard-issue.py build` writes the body. Every value from the report is escaped for Markdown, every relative link becomes an absolute link to the file on your default branch (a relative link in an issue does not resolve against the repository), and every task list checkbox (`- [ ]`, `- [x]`) is escaped.
5. **Size.** GitHub refuses an issue body over 65,536 characters, so the body is kept under 60,000 bytes. When it would be larger, the per-check tables go first, then whole sections from the end of the order (open pull requests first, repo health last), each replaced by a line that points to the job summary of the run. A cut never splits a link, a code span or bold text. The job summary and the uploaded `eip-dashboard-issue` artefact always hold the full text; the artefact also holds `records.json`.
6. **Publish.** The script finds the issue, creates it when there is none, and edits it as described below.

### How the issue reads review records

Each EIP review uploads a [dashboard record](dashboard-record.md), `dashboard-record.json`, as the `<artifact-prefix>-dashboard-record` artefact. Records are untrusted: a workflow on a pull request's branch can upload an artefact of the same name. So the issue reads them with the same code as the [dashboard aggregate](dashboard-aggregate.md#records-are-untrusted), loaded from it rather than copied:

- It lists the completed runs of the review workflow created in the last `lookback-days` days, and keeps a run only when its workflow path is exactly `review-workflow`.
- It downloads only the newest `<artifact-prefix>-dashboard-record` artefact of each run, at most 200 runs (fork and `pull_request_target` runs, refused below, do not count toward the 200), and refuses an archive with any other file, a record over 2 MiB, invalid JSON and anything that does not match the record schema.
- It binds each record to its run as the Actions API reports it: the same repository, run id, run attempt, event and head commit, and a time inside the run.
- It refuses a `pull_request_target` run and a run from a fork without downloading the record: a fork controls its own artefacts, and the issue has no place to show fork data apart.
- It removes invisible, bidirectional and control characters from every string and map key, keeps at most 500 keys per map, and keeps counts and listed values only: never the finding details, a message, a file path, a pull request title or a login.

Every refusal is listed with its reason in plain words in the job summary of the run, and the issue shows only how many there were.

#### Which records count

The review job runs for pull requests and merge queue groups; a push to the default branch writes no dashboard record. So:

- **With a merge queue,** the sections read the merge queue runs. They are trusted data: each one reviews the commit that lands on the default branch. A merge queue run uses the queued pull request's own copy of the review workflow file, so this trust assumes that branch protection or a push ruleset on `.github/workflows/**` stops a pull request from changing its own reviewer, as for the dashboard aggregate.
- **Without a merge queue,** the sections read the same-repository pull request runs and say so: they are **pull request data**, which reviews proposed commits, not the default branch.

Review effort always reads pull request runs. The kind of a run comes from the Actions API, never from the record.

#### Open pull requests

The issue lists up to 30 open pull requests, newest first. For each one from a branch of this repository it looks up the runs of the review workflow (exact path, `pull_request` event, same head repository) on the pull request's current head commit and shows the gate of the newest: from its accepted record, "review still running" while it runs, "review older than the window, so its record was not read" when the run started before the lookback window, "review finished, but no valid record was read" when a run inside the window has no accepted record, or "no review run on this commit yet". A pull request from a fork shows "from a fork, not read".

Every value in the issue is a whole number, a listed value or escaped text, and links are built only from run ids and pull request numbers. The "Review data" line moves with the clock, so it is left out of the change check: a day with no new record makes no edit.

### Version currency

The issue reads every workflow file in `.github/workflows/` on your default branch through the contents API (at most 50 files of up to 256 KiB each) and finds each line that calls a workflow of `eip-repository`, such as:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<sha> # v1.9.0
    with:
      eip-ref: <sha>
      eip-version: v1.9.0
```

`<sha>` is the full 40-character commit SHA (the id of a commit) of the release tag, and `# v1.9.0` is the version comment that names the release. The files are read line by line, not with a YAML parser: only a `uses:` line of this form counts, with the `eip-ref`, `eip-version`, `publish-baseline` and `use-baseline` lines that follow it in the same job (before the next `uses:` line and before a line indented less than `uses:`), and each value must match a strict pattern (a 40-character SHA, a version such as `v1.8.0`, `true` or `false`). Lines inside a block scalar, such as the script of `run: |`, are data and never count. A `uses:` line that names `eip-repository` but is not of this form, for example because it holds a non-ASCII character (even in the comment) or is written in YAML flow style, is counted, and the checks it could change show unknown instead of pass. A value set by an expression is not read. No other text from a file reaches the issue: file names, versions and SHAs are shown only in those checked forms.

The pinned release is the release whose tag points at the pinned commit, from every tag of `eip-repository` (the matching-refs endpoint, which lists them all; an annotated tag is resolved to its commit, for at most 50 such tags), so a comment that names another release never decides it. The latest release is the highest version among the 30 newest releases that are neither drafts nor prereleases (a version with a suffix such as `-rc.1` never counts). When your review workflow calls `eip-pr-review.yml` from more than one file, the oldest release counts. The section says how far behind it is:

- **the latest release:** nothing to do;
- **a patch behind** (same minor version, for example 1.8.0 against 1.8.1): shown in the section only, unless a newer release's notes have a Security heading, which also puts it in "Needs you now";
- **a minor release or more behind** (for example 1.7.0 against 1.8.0): in "Needs you now", with a link to the upgrade guide of the latest release (`docs/upgrade-to-<major>.<minor>.md`) when that page exists.

When `eip-repository` names a private mirror whose releases or tags the run's token cannot read, the version shows "unknown"; a repository without releases shows "has no releases"; a pinned commit that matches no release tag shows "not a release".

### Setup checks

Each check shows pass, fail, unknown or not used. Unknown means that the run's token cannot read what the check needs, or that the files do not say; it is never shown as a failure. Only a failed check appears in "Needs you now".

| Check | Passes when |
|-------|-------------|
| Pins are full commit SHAs with a matching version comment | Every EIP `uses:` line pins a full 40-character commit SHA with a version comment, the comment names the release whose tag points at that commit, `eip-ref` (when set) is the same SHA, and `eip-version` (when set) is the same version as the comment. Unknown when the EIP tags cannot be read. |
| Every EIP workflow call pins the same release | Every workflow that calls EIP, including the review, the dashboard issue and any other caller, pins the same release. |
| The review caller grants the template's permissions | The caller of `eip-pr-review.yml` grants exactly `contents: read`, `pull-requests: write`, `issues: write` and `security-events: write`, as the [workflow template](workflow-template.yml) does: its job's `permissions` block, or the file's top-level block when the job has none. Missing scopes and scopes beyond the template fail, in words such as "grants `contents: write`; the template grants `contents: read`". A file without a `permissions` block is unknown, because the repository's default token permissions then apply and the run cannot read them. |
| A baseline is published | With `publish-baseline: true`, an unexpired `<artifact-prefix>-baseline` artefact from the last `lookback-days` days exists (an artefact without a valid time shows unknown). `use-baseline: true` without `publish-baseline` fails, because there is no baseline to use. Without either it shows "not used". |
| Workflow files are protected by a push ruleset | An active push ruleset (`GET /repos/<org>/<repo>/rulesets?targets=push`, then each ruleset's file path restrictions) restricts `.github/workflows/**`, `.github/**` or every path. Without one it shows unknown, never fail: classic branch protection or code owner review may protect the files, and the run's token cannot read those. |
| PR template and issue forms match the policy | The `templates` record of the newest merge queue run, or else of the newest pull request run, says `InSync`: the pull request template and the issue forms that the policy's `templates` section manages are what the policy renders ([Template drift](wiki/Policy-cookbook.md#template-drift)). It fails when a file has drifted or is missing, and says which, with the way out: tick the box "Write the PR template and issue forms" in the [controls issue](dashboard-controls.md#write-the-pr-template-and-issue-forms) (the controls caller must pass `eip-version`; without it the check says so), or, when the repository's own template (`templates.pullRequest.source: repo-file`) is the only file that differs, fix that file by a pull request of your own, because EIP never writes it. Unknown when the record has no `templates` state yet, or when a file could not be read (the reason is shown). Not used when the policy has no `templates` section. The check reads the review records, not the default branch, because the `Templates-Missing` finding appears only on runs of the default branch. |

The checks need no permission beyond the four the workflow already has (the template check reads the review records the dashboard already collects): the contents API reads the workflow files with `contents: read`, the baseline artefacts are listed with `actions: read`, and the rulesets and EIP's public releases and tags are readable with any token.

### Controls issue

With `controls: true` the same job keeps a second issue, **EIP dashboard controls**, after it has published the status issue. Its body is rendered by `.github/scripts/eip_dashboard_controls.py` and holds one list of checkboxes between two hidden markers, the current policy settings in plain words, each AI secret as present or missing, and a link back to the status issue. The boxes come from a fixed list: rebuild the dashboard, refresh the baseline (only when the review caller can be started by hand, that is, its `on:` lists `workflow_dispatch`, and sets `publish-baseline: true`), the box "Write the PR template and issue forms" (only when the controls caller passes `eip-version` and the pull request template or an issue form drifts from the policy), and one box per policy choice that the policy allows, such as turning AI review on or off or picking a model from `ai.allowedModels`. The design note lists the [whole control list and its rules](design/eip-dashboard-issue.md#controls-later-step). **A tick acts only with the [controls workflow](dashboard-controls.md)** (`eip-dashboard-controls.yml`), which starts the workflow of the rebuild and baseline boxes, opens a one-change policy pull request for every setting box ([Setting boxes](dashboard-controls.md#setting-boxes)), and replies on the issue. Until a workflow file on the default branch calls it, the issue says near its top that ticking a box does nothing; once one does (it is found among the callers listed for [Version currency](#version-currency), so the fact `actions.acting` is true), that warning goes. A provider or model box is offered only when EIP can check the pair ([Provider and model together](dashboard-controls.md#provider-and-model-together)); otherwise the current settings say why. The upgrade box is a planned part of [step 4](design/eip-dashboard-issue.md#steps); the upgrade box appears only with the GitHub App token of that part (a token of an app installed on your account or organisation that may change workflow files, which the run's own token may not).

`.github/scripts/eip-dashboard-controls-issue.py collect` reads the facts behind the boxes. Every file of your repository is read through the contents API at the head commit of the default branch, never from the checkout, and the facts are written to `controls-facts.json` under the runner's temporary folder:

- **The review caller** at `review-workflow`: whether its `on:` lists `workflow_dispatch`, and the `policy-path`, `policy-source`, `advisory-only`, `publish-baseline`, `org-policy-repo`, `org-policy-ref` and `org-policy-path` inputs and the AI secrets of the job that calls `eip-pr-review.yml`. These are read anywhere in that job, before or after its `uses:` line. It is read line by line with strict patterns, as for [Version currency](#version-currency); a value set by an expression is not read and counts on the safe side (for example, `advisory-only` counts as true).
- **The effective policy**, built as the Review Host builds it. The lowest layer is the EIP base policy (`review-host/policy/policy.yml`) of the release that the review caller pins: from the EIP checkout when the dashboard runs the same commit, otherwise read at the review caller's pinned commit; a review caller that pins no commit has no known base, so no setting is offered. Without an organisation policy, each top-level section that your policy file sets (such as `ai` or `gate`) replaces the base section whole, and a key it leaves out of that section takes the Review Host's built-in default. With an organisation policy (`org-policy-repo` at the commit `org-policy-ref`, file `org-policy-path`), the three layers merge key by key instead: the base, then the organisation policy, then your policy file. The keys that the organisation policy lists under `locked:`, and the keys of each built-in bundle it names under `lockPresets:` (`security` locks the gate, the AI allow-lists and the hard cost stop, among others), are removed from your policy file first, in any letter case, and are shown but never offered. `ai.deployment` counts as `ai.model` when `ai.model` is not set. A repository without a policy file has an empty layer, as in the Review Host. When any layer cannot be read (a private organisation policy repository that the run's token cannot read, a file that is not a YAML map or is over the Review Host's size limits of 50,000 nodes (every key, value and list item, counted again each time a YAML alias repeats it) and 64 levels of nesting, an empty organisation policy, an unknown preset, a `lockViolation` other than `warn` or `block`), the issue says the policy could not be read and offers no setting. The facts also record whether `ai.baseUrl` is set (`baseUrlSet`, never the address) and whether the review caller passes the `azure-ai-deployment` secret (`deploymentSecret`), for the [provider and model rules](dashboard-controls.md#provider-and-model-together), and whether an organisation policy is in use (`orgPolicy`), which decides whether a [setting box](dashboard-controls.md#setting-boxes) may add a section that your policy file lacks.
- **The AI secrets** that the review caller maps, by the repository secret name it uses, each with whether this run received it (see [Inputs](#inputs)). A secret that you do not pass to this workflow shows as "missing, or not passed to the dashboard workflow".
- **The pinned and the latest EIP release**, and whether a workflow file calls the controls workflow, from the [Version currency](#version-currency) data of the same run.

`publish` owns the controls issue under the rules of the status issue below, with its own hidden first line, `<!-- eip-dashboard-controls v1 -->`, and without a title fallback: only an issue that `github-actions[bot]` created with that first line counts. It creates the issue once, reopens a closed one, adds a removed label again, and comments once on any other copy without closing it. It edits the body only when the body changes in more than its ticks, for example when a new EIP release appears or a setting changes; a tick alone never causes an edit, so a person's tick is not lost to a rebuild. The issue is not pinned. A dry run writes the body to the job summary and the `controls.md` file of the uploaded artefact, and writes no issue.

### Which issue is the dashboard

The github-actions app owns the issue. The script lists the issues that `github-actions[bot]` created, in every state, and counts one only when its body starts with the hidden line `<!-- eip-dashboard v1 -->` or, when that line is missing, its title is exactly `EIP dashboard`. An issue that a person or another app opened with the same label, title or hidden line is ignored and never edited.

- With no such issue, it creates one.
- With more than one, it uses the oldest and adds one comment to each other that links it; it closes none.
- A closed issue is reopened, never duplicated, so the issue keeps its history and its link.
- A missing label is added again.
- The body is edited only when it differs from the one on the issue in more than the "Built on" line and the run links. A run with nothing new makes no edit and sends no notification.

Lines are compared after carriage return and line feed pairs become line feeds, and are split on line feeds only.

## Tests

`.github/scripts/tests/test_dashboard_issue.py` covers ownership, the edit plan, body hygiene, truncation and line splitting against a fake GitHub client; `.github/scripts/tests/test_dashboard_issue_records.py` covers record selection and run binding with hostile data, the open pull requests, the review sections, escaping, the "Needs you now" rules and the size budget; `.github/scripts/tests/test_dashboard_issue_setup.py` covers the version currency and the setup checks: hostile workflow lines, several callers, a missing or mismatched version comment, the permission comparison, the version comparison with prereleases left out, the reading against a fake GitHub client, the rendered sections and the "Needs you now" lines; `.github/scripts/tests/test_dashboard_controls_issue.py` covers the controls issue rebuild: the review caller (hand start, inputs, mapped secrets), the policy layers with locks and lock bundles, the facts read at the head commit against a fake GitHub client, unreadable layers, and the ownership and edit plan, where a tick alone makes no edit; `.github/scripts/tests/test_dashboard_issue_workflow.py` checks the workflow, the caller template and the self-test. `.github/workflows/eip-dashboard-issue-self-test.yml` calls the workflow from EIP's own pull requests in dry-run mode and checks the uploaded body.
