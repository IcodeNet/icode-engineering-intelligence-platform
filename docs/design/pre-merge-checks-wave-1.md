# Pre-merge checks, wave 1 (design note)

> **Status: wave 1 complete.** All eight items are built. They are: `mode` (`off`, `warning`, `error`) for the three existing rules, `blocksAtAnySeverity` and its gate rule ([Modes](../wiki/Policy-cookbook.md#modes)); `PreMergeChecks` in `run-summary.json` with `CheckRunsEnabled` and the check list, and the key `report.checkRuns.enabled` that it records ([Pre-merge checks](../artefact-schemas.md#pre-merge-checks)); item 1, the linked issue state check, its provider and the `issues-token` secret and input ([Linked issue state](../wiki/Policy-cookbook.md#linked-issue-state)); item 5, the [merge risk line](#5-merge-risk-line), `report.mergeRisk.enabled`, the outputs `merge-risk` and `merge-risk-sha`, and `MergeRisk` in the records ([Merge risk](../wiki/Policy-cookbook.md#merge-risk)); and from item 3, the `templates` policy section with its layering and locks, the base-commit read of a repository's own template (`source: repo-file`) and `ReviewHost --render-templates` ([Templates](../wiki/Policy-cookbook.md#templates)), and the [drift check](#drift-check) with `Templates` in the records, the findings `Templates-Drift` and `Templates-Missing` and the `base-unavailable` Analysis limits entry ([Template drift](../wiki/Policy-cookbook.md#template-drift)); `onboard.sh --templates-from` ([Add the pull request template and issue forms](../wiki/Organisation-policy.md#add-the-pull-request-template-and-issue-forms)); item 2, the [template-aware description check](#2-template-aware-description-check) ([Template-aware description check](../wiki/Policy-cookbook.md#template-aware-description-check)); item 7, [`/eip recheck`](#eip-recheck) (the opt-in `eip-recheck-command.yml` and the rerun step of the review workflow) ([Run the review again with `/eip recheck`](../eip-commands.md#run-the-review-again-with-eip-recheck)) and the [rule dry run](#rule-dry-run), `ReviewHost --dry-run-pr-hygiene` ([Try a rule before you commit it](../wiki/Policy-cookbook.md#try-a-rule-before-you-commit-it)); item 4, the [deterministic out-of-scope check](#4-deterministic-out-of-scope-check) with `/eip dismiss` refusing `PrHygiene-OutOfScope` ([Changes in scope](../wiki/Policy-cookbook.md#changes-in-scope)); from item 3 also the dashboard setup check "PR template and issue forms match the policy", the `templates-sync` box of the controls issue and the optional `eip-version` input of the controls workflow ([Write the PR template and issue forms](../dashboard-controls.md#write-the-pr-template-and-issue-forms)).; and the [one-pull-request override](#the-override-command) of item 6, `/eip override` and `/eip override-clear`, the review-side check and `Overrides` in `run-summary.json` ([Override a check for one pull request](../wiki/Policy-cookbook.md#override-a-check-for-one-pull-request)). Item 8, [one GitHub check run per pre-merge check](#8-one-github-check-run-per-pre-merge-check), is built too: the opt-in `eip-check-runs.yml` and its caller job ([One check run per pre-merge check](../cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml)). The page describes eight additions to the [PR hygiene](../wiki/Policy-cookbook.md#pr-hygiene) rules and the [Pre-merge checks](../wiki/Policy-cookbook.md#pre-merge-checks) table, that were decided one by one before their code was written. Where a section below still reads as a plan, its **As built** paragraph, when it has one, says what was built and how it differs.

Wave 1 is the first group of these additions, agreed as one set. Its eight items are:

1. [Linked issue state check](#1-linked-issue-state-check)
2. [Template-aware description check](#2-template-aware-description-check)
3. [Default PR template and issue forms](#3-default-pr-template-and-issue-forms)
4. [Deterministic out-of-scope check](#4-deterministic-out-of-scope-check)
5. [Merge risk line](#5-merge-risk-line)
6. [Per-check modes and the one-PR override](#6-per-check-modes-and-the-one-pr-override)
7. [`/eip recheck` and the rule dry run](#7-eip-recheck-and-the-rule-dry-run)
8. [One GitHub check run per pre-merge check](#8-one-github-check-run-per-pre-merge-check)

All of them stay deterministic: no AI decides any result on this page, and each result can be worked out again from the same inputs.

## Words used on this page

| Term | Meaning |
|------|---------|
| Pre-merge check | One row of the "Pre-merge checks" table in `report.md` and the sticky pull request comment. There are four: `PR title`, `PR description`, `Linked work item` and `Linked issue state`, one per rule of the `prHygiene` policy section. |
| Check id | The short, fixed name of a pre-merge check that people type in a command and that policy keys use: `title`, `description`, `linked-work-item`, `linked-issue` and `scope`. Each is listed with its title in [Check ids](#check-ids). |
| Finding id | The fixed id of one kind of problem, for example `PrHygiene-TitleTooShort`, which means "the title is shorter than the policy minimum". Every new finding id on this page is listed with its message. |
| Run token | The `GITHUB_TOKEN` that GitHub gives each workflow run. Its scopes (what it may read or write) come from the `permissions:` of the workflow and of its caller. |
| Base commit | The commit of the target branch that the pull request is compared with. EIP reads the policy from it by default (`policy-source: base`), so a pull request cannot change the rules it is judged by. |
| Fork pull request | A pull request from a copy of the repository owned by someone else. Its run token is read-only and it gets no secrets. |
| Merge queue run | A run on a `merge_group` event: GitHub tests the pull request merged with the others ahead of it in the queue before merging. It carries no pull request title or description. |
| Analysis limits | The section of `report.md` (and the `Limits` array of `run-summary.json`) that lists what a run could not do, with the reason ([Troubleshooting](../wiki/Troubleshooting.md#why-does-my-report-say-analysis-was-limited)). |
| Gating run | A review run that can block a merge: `gate.advisoryOnly` is `false` (the workflow input `advisory-only: false`). An advisory run reports the same results but never blocks. |
| Severity | `Info`, `Minor`, `Major` or `Blocker`, lowest first. The gate fails when an active finding is at or above `gate.failThreshold` ([Advisory versus gating](../wiki/Policy-cookbook.md#advisory-versus-gating)). |
| `EIP-Config` | The rule id of EIP's notes about its own setup, for example a policy value it cannot use. These findings are `Info` and never block a merge. |
| `EIP-Policy-Lock` | The rule id of the `Major` finding a run adds when the repository policy sets a key the organisation has locked, and the organisation policy sets `lockViolation: block`. With the default `lockViolation: warn` the run adds an `EIP-Config` note instead ([What a violation causes](../wiki/Organisation-policy.md#what-a-violation-causes)). |
| `GateLogic.Blocks` | The one test, in `review-host/src/ReviewHost.Core/GateLogic.cs`, that decides whether a single finding fails the gate: the gate is not advisory, the finding is not suppressed, it comes from a check that may gate, the "new findings only" setting does not exempt it, and its severity is at or above `gate.failThreshold`. A finding marked `blocksAtAnySeverity` (from a check in `error` mode, [item 6](#6-per-check-modes-and-the-one-pr-override)) skips the last two tests: it blocks at any severity, and "new findings only" does not exempt it. The gate result and the Pre-merge checks table both use it. |
| `is_review_run` | The function in `.github/scripts/eip-baseline-command.py` that decides whether a workflow run, as the Actions API reports it, is a trusted review run of this pull request's head commit (the right workflow file, event, head commit, repository and pull request). |

### Check ids

| Check id | Title in the table | Policy key | Built today |
|----------|--------------------|------------|-------------|
| `title` | PR title | `prHygiene.title` | Yes |
| `description` | PR description | `prHygiene.description` | Yes; item 2 extends it (built) |
| `linked-work-item` | Linked work item | `prHygiene.linkedWorkItem` | Yes |
| `linked-issue` | Linked issue state | `prHygiene.linkedIssue` | Yes; item 1 |
| `scope` | Changes in scope | `prHygiene.scope` | Yes; item 4 |

## Where it fits

| Existing part | What wave 1 takes from it |
|---------------|---------------------------|
| `PrHygieneSkill` and `PrHygienePlugin` (`review-host/src/ReviewHost.Plugins/Skills/PrHygieneSkill.cs`) | The rules, the fixed finding messages that never repeat the pull request text, the removal of HTML comments (`<!-- ... -->`) before every check, and the skip with an Analysis limits entry when the run has no pull request title |
| `PreMergeChecksBuilder` and `PreMergeChecksMarkdown` | One row per enabled rule, the results pass, fail, warning and not run, and a fixed "Why" sentence per row; fail and warning use `GateLogic.Blocks`, the same test as the gate |
| `PrHygieneConfig` and `PolicyLoader.LoadPrHygiene` | Bounded values (the policy can come from a pull request), and Info `EIP-Config` findings for values that cannot be used |
| The PR risk tier (`RiskAggregator.DeriveTier`: `Low` below a score of 60, `Medium` from 60, `High` from 85) and the workflow outputs `gate-passed`, `risk-tier` and `active-findings` | The input of the [merge risk line](#5-merge-risk-line) and the pattern of its output |
| The organisation policy ([Organisation policy](../wiki/Organisation-policy.md)) | The three layers (EIP base, organisation, repository), the key-by-key merge and `locked:` keys a repository cannot change |
| The baseline command workflow (`eip-baseline-command.yml`, [EIP commands](../eip-commands.md)) | The `issue_comment` trigger, one command alone on one line, refusal of bots, of edited comments and of fork pull requests, a read-only `check` job and a separate job that writes |
| The dashboard controls ([Setting boxes](../dashboard-controls.md#setting-boxes)) and `tools/rollout/onboard.sh` | Pull requests that EIP opens and a person merges, one record file per tick, and the onboarding pull request |
| The dashboard issue setup checks ([Setup checks](../dashboard-issue.md#setup-checks)) | Pass, fail, unknown or not used, with only a failed check in "Needs you now" |
| `CodeownersParser` in `ReviewHost.Core` | Parsing `CODEOWNERS` for the override's permission check, fed the base commit's copy |
| `AzureDevOpsApiWorkItemProvider` | A network read from the Review Host with a token from the environment, a time limit and failing open |

## 1. Linked issue state check

### What it does

The check reads each GitHub issue that the pull request says it closes, and passes when every one of them:

- **exists** and is an issue, not a pull request (GitHub numbers both in one sequence, so `#12` can name either);
- **is open** (including an issue that was closed and opened again), or, only when `allowClosedCompleted` is true, is closed as completed;
- **is in this repository or in a repository of `allowedRepositories`**;
- **carries `requiredLabel`**, when the policy sets one.

The issues it reads are those after a closing keyword (`Closes`, `Fixes` or `Resolves`, and their other forms such as `closed` or `fixes`) in the title or the description, in the forms `#123`, `<org>/<repo>#123` and a full issue URL. A mention without a closing keyword, such as "see #12", is not read, because a mention does not mean the pull request delivers that issue. The existing `linked-work-item` check stays as it is: it only asks whether any reference is there.

### How it reads the issues

The Review Host reads the issues through the GitHub REST API with a new provider beside `AzureDevOpsApiWorkItemProvider`:

- `GET /repos/<org>/<repo>/issues/<number>`, one call per issue, for the state, the close reason, the labels and whether the number is a pull request (the `pull_request` field is present). No other endpoint is called.

**The close reason.** GitHub's `state_reason` field says why an issue is in its state: `completed` (done), `not_planned` (will not be done), `duplicate`, or `reopened` (closed once and opened again, now open). Two cases need care:

- An issue closed before GitHub recorded reasons has `state_reason: null`. EIP reads it as "closed, reason unknown", which never counts as completed.
- Older GitHub Enterprise Server versions do not have `duplicate`; they report such an issue as `not_planned`, and EIP takes the answer as it is.

**Answers that are not a plain issue.**

| HTTP status | What GitHub means | What EIP does |
|-------------|-------------------|---------------|
| 200 (OK) | The issue, or a pull request with that number | Checks it as above |
| 301 (moved permanently) | The issue was transferred to another repository | Does not follow the redirect; adds `PrHygiene-LinkedIssueMoved` |
| 404 (not found) | No such issue, or a private repository the token cannot see | A finding in this repository; `no-access` under Analysis limits in another repository |
| 410 (gone) | Issues are turned off in that repository | Adds `PrHygiene-LinkedIssueDisabled` |
| 403 or 429 with a rate-limit header, 500 or more, a time-out, a network failure | GitHub could not answer now | No finding; Analysis limits |

**The token.**

- **Reusable workflow:** the Review Host step receives `github.token`, the run token, as `EIP_ISSUES_TOKEN`. The workflow already grants `issues: write`, which includes `issues: read`, so callers need **no new permission**.
- **Composite action:** a composite action has no permissions of its own; it uses the token and scopes of the caller's job. The action passes `github.token` by default, so **the caller's job needs `issues: read`**. Without it GitHub answers 403 (forbidden), and the reference goes under Analysis limits as `no-access`, or 404 (not found), which for an issue in this repository is the finding `PrHygiene-LinkedIssueNotFound`.
- **Other private repositories:** an optional new secret of the workflow and input of the action, `issues-token`, with `issues: read` on those repositories; without it such issues are listed under Analysis limits.
- **Where the token goes:** only to the issue provider, as an `Authorization` header. It is never logged, never written to an artefact, never passed to a plugin and never sent to an AI provider.

Limits: at most 5 issues per run (the first 5 by their place in the text), a 10-second time limit for all calls together, and at most 2 MB read per response. Nothing from the issue (its title, body or labels) is written to a finding message; the message names only the reference, as `#123` or `<org>/<repo>#123`.

### Policy keys

```yaml
prHygiene:
  linkedIssue:
    mode: off                  # off (default), warning or error; see item 6
    allowedRepositories: []    # more repositories whose issues count, as <org>/<repo>; this repository always counts
    requiredLabel: null        # a label every linked issue must carry, for example "ready"; null checks no label
    allowClosedCompleted: false  # true: an issue closed as completed also passes
    requireClosingReference: true  # true: no closing reference is a finding; false: no closing reference passes
    severity: Minor
```

| Key | Meaning | Limits |
|-----|---------|--------|
| `mode` | Whether the check runs and whether it can block a merge ([item 6](#6-per-check-modes-and-the-one-pr-override)) | `off`, `warning` or `error` |
| `allowedRepositories` | Repositories besides this one whose issues count | At most 20 entries of the form `<org>/<repo>` |
| `requiredLabel` | One label name, matched without regard to case | At most 50 characters |
| `allowClosedCompleted` | Accept an issue closed as completed (`state_reason: completed`). Off by default, because a pull request rarely delivers work that is already done | Boolean |
| `requireClosingReference` | Report a pull request that closes no issue | Boolean |
| `severity` | The severity of the findings | As `prHygiene.title.severity` |

### Findings

Every finding has rule `PrHygiene-LinkedIssue`, no file, and a fixed message:

| Finding id | When | Message |
|------------|------|---------|
| `PrHygiene-LinkedIssueMissing` | `requireClosingReference` is true and no closing reference is found | The pull request closes no issue. Add a closing reference such as 'Closes #123'. |
| `PrHygiene-LinkedIssueNotFound` | The API answers 404 (not found) for the reference | Linked issue `#123` does not exist or the run token cannot see it. |
| `PrHygiene-LinkedIssueIsPullRequest` | The number is a pull request | `#123` is a pull request, not an issue. |
| `PrHygiene-LinkedIssueClosed` | The issue is closed and not accepted by the rule above; the message gives GitHub's close reason in words: completed, not planned, duplicate, or reason unknown | Linked issue `#123` is closed (not planned). |
| `PrHygiene-LinkedIssueMoved` | GitHub answers 301: the issue was transferred | Linked issue `#123` has moved to another repository. Reference it at its new place. |
| `PrHygiene-LinkedIssueDisabled` | GitHub answers 410: issues are turned off in that repository | Issues are turned off in the repository of `<org>/<repo>#123`, so it cannot be a linked issue. |
| `PrHygiene-LinkedIssueRepository` | The issue is in a repository outside this one and `allowedRepositories` | Linked issue `<org>/<repo>#123` is in a repository the policy does not allow (`prHygiene.linkedIssue.allowedRepositories`). |
| `PrHygiene-LinkedIssueLabel` | The issue lacks `requiredLabel` | Linked issue `#123` lacks the label 'ready' that the policy requires (`prHygiene.linkedIssue.requiredLabel`). |

### When the API is unavailable

An API error (an HTTP status of 500 or more, a rate limit, a time-out or a network failure), a missing token, or an issue the token cannot read in another private repository, gives **no finding**. The reference is listed under Analysis limits with a reason code, for example `linked-issue: #123 not checked (api-unavailable)`, and the row of the table shows `not run` with the sentence "The issue could not be read, so the check did not decide." The check never fails a merge because GitHub could not answer. Reason codes: `api-unavailable`, `rate-limited`, `timeout`, `no-token`, `no-access` and `cap-reached` (more than 5 references).

A 404 answer is different: GitHub answered that the issue does not exist for this token. In this repository that is a finding; in another repository without `issues-token` it is `no-access`, because a 404 is also GitHub's answer for a private repository the token cannot see.

### Edge cases

- **Fork pull requests.** The run token of a fork pull request is read-only, which is enough to read issues of the base repository. The check runs unchanged.
- **Merge queue runs.** No title or description, so the check does not run and the skip is listed under Analysis limits, as for the other `prHygiene` rules today. The pull request run already decided.
- **Edited description.** The result changes only when the review runs again; add `edited` to the caller's `pull_request` types, or use [`/eip recheck`](#7-eip-recheck-and-the-rule-dry-run).
- **Issue changes after the run.** A label added or an issue closed later is seen at the next run only.
- **Description longer than 8,192 characters.** References after that point are not seen, as for the other rules.
- **GitHub Enterprise Server.** The provider uses the API base URL of the run (`GITHUB_API_URL`).

### Workflow and permission impact

- Reusable workflow: none for the caller, because `issues: read` is already inside `issues: write`.
- Composite action: the caller's job needs `issues: read`.
- One optional new secret of the workflow and input of the action, `issues-token`, for issues in other private repositories.

### How to test it

- Unit tests of the reference parser: closing keywords in every form, mentions ignored, the URL form, other repositories, references inside HTML comments ignored, the cap of 5.
- Provider tests against a stub HTTP handler: each finding id, each reason code, each HTTP status of the table, `state_reason` null and `reopened`, a 404 in this and in another repository, the 2 MB response cap, and a check that the token appears in no log line or artefact.
- Pre-merge table tests: pass, fail, warning and `not run` with the API-unavailable sentence.
- Golden cases with recorded API answers; `check-doc-facts.py` covers the new reason codes.

## 2. Template-aware description check

### What it does

Today `description.requiredLines` checks that each listed line, such as a heading or a checkbox, appears as a line of the description. A template heading with nothing under it, or with the template's own example text left unchanged, passes. The check adds two tests, for each required section of the **effective PR template** ([item 3](#3-default-pr-template-and-issue-forms)):

- **Empty section.** The heading is there, but between it and the next heading of the same or a higher level there is no text once HTML comments, blank lines and unticked checkboxes copied from the template are removed.
- **Placeholder left unchanged.** The section's text equals the template's placeholder text for that section, after the same normalisation: HTML comments removed, white space folded to one space, case ignored. A section that keeps the placeholder and adds text passes only when the added text is at least `minSectionLength` characters.

The required headings come from the effective template. `description.requiredLines` still works and adds to them, so a repository without a template keeps today's behaviour.

### Policy keys

```yaml
prHygiene:
  description:
    mode: warning
    minLength: 40
    requiredLines: []            # extra lines, as today
    template:
      enabled: true              # take required sections from the effective template (item 3)
      minSectionLength: 10       # fewest characters a required section needs beyond its placeholder
      placeholders: []           # extra texts that count as placeholders in any section, for example "TBD"
    severity: Minor
```

| Key | Meaning | Limits |
|-----|---------|--------|
| `template.enabled` | Use the effective template's required sections | Boolean, default `false` |
| `template.minSectionLength` | Characters a required section needs, not counting placeholder text | 0 to 2000, default 10 |
| `template.placeholders` | Texts that count as placeholders wherever they appear alone in a section | At most 20 of 200 characters |

### Findings

Rule `PrHygiene-Description`, no file:

| Finding id | When | Message |
|------------|------|---------|
| `PrHygiene-DescriptionSectionEmpty` | A required section has its heading but no text | The section 'Testing' of the pull request template is empty. |
| `PrHygiene-DescriptionPlaceholder` | A required section holds only the template's placeholder text, a text of `template.placeholders`, or less than `minSectionLength` new characters | The section 'Testing' still holds the template's example text. |
| `PrHygiene-DescriptionMissingLine` | Unchanged: a required heading is missing | As today |

The message names the section heading from the template (trusted, from the base commit), never text from the description. One finding per section, at most 20.

### Edge cases

- **No effective template** (no `templates` section and no repository file): the two new tests do not run, and the row keeps today's reasons.
- **Template has no placeholder for a section:** only the empty test applies.
- **Headings at another level** (`### Testing` for a `## Testing` template heading) do not match, as `requiredLines` today.
- **Fork and merge queue runs:** as the existing description rule.
- **Template changed in the same pull request:** the template is read from the base commit, so the pull request is judged by the template it started from.

### Workflow and permission impact

None.

**As built** (pull request 9; [Template-aware description check](../wiki/Policy-cookbook.md#template-aware-description-check)): the keys are `prHygiene.description.template.enabled`, `minSectionLength` (0 to 2000, default 10) and `placeholders` (at most 20 of 200 characters), read by `PolicyLoader.LoadPrHygiene`. The skill resolves the template itself with `EffectiveTemplate.Resolve`, reading the repository's file with `git show` at `ReviewContext.BaseSha` (set from `EIP_BASE_SHA`). Deviations and details:

- A required heading of the template is asked for as a missing line only when the description has no level-2 heading of that text. The test is the section reader, not the exact-line test of `requiredLines`, so `## Testing ##` matches and a heading inside a code fence does not. The message says the line is one that "the pull request template requires", and a heading that `requiredLines` already names is asked for once.
- "No effective template" means the policy has no `templates` section. The tests do not run and an Info `EIP-Config` note says so. A `repo-file` template that is missing or larger than 512 KB keeps the note that pull request 5 added; a base commit that is not in the checkout adds one `skip` entry under the area `PrHygiene.DescriptionTemplate` with the reason code `base-unavailable`.
- A section that keeps the template's example text is compared as a whole: text equal to the example, or containing it with fewer than `minSectionLength` characters beside it, is `PrHygiene-DescriptionPlaceholder`. Extra `placeholders` apply only when a section holds nothing else.
- Only unticked checkboxes whose text is one of the template section's own checkboxes are removed before the empty test; a ticked box, or an unticked box that is not in the template, is text.
- The Pre-merge checks row says that the required sections were filled in only when the template was found (`PreMergeChecksBuilder.Build` takes `descriptionTemplateChecked`); otherwise it keeps its other reasons. No artefact field changes, so the schemas keep their versions.

### How to test it

Unit tests for each finding with a template defined in the policy and one read from a file: an empty section, a section of only a comment, only unticked template boxes, the placeholder with different white space and case, the placeholder plus a short addition and a long one, extra `placeholders`, no template. Pre-merge table "Why" sentences for each case.

## 3. Default PR template and issue forms

### What it does

A new top-level policy section, `templates`, defines a pull request template and three issue forms (bug, feature and chore). It is layered like every other section: the EIP base policy, then the organisation policy, then the repository policy, merged key by key when an organisation policy is in use, with `locked:` keys a repository cannot change.

**Owner decision: EIP writes the files into the repository.** The files are `.github/pull_request_template.md` and `.github/ISSUE_TEMPLATE/bug.yml`, `feature.yml` and `chore.yml`. EIP never pushes them to the default branch: it opens a pull request that a person merges, by two routes:

- `tools/rollout/onboard.sh` adds them to the onboarding pull request with a new option `--templates-from <dir>`, a directory written by a new Review Host command, `ReviewHost --render-templates <dir>`, which makes no network call (like `--init-policy`).
- A new box of the [controls issue](../dashboard-controls.md), **Write the PR template and issue forms** (`templates-sync`), offered when the drift check below fails. A tick opens one pull request with the rendered files and one record file, under the same rules as the setting boxes: branch `eip-controls/templates-sync-<yyyy-mm-dd>`, a link to an open pull request instead of a second one, and only a person merges. The branch name has no `<target>` part, unlike the setting boxes, on purpose: the box has one action and no value to choose.

**Owner decision: the repository can override the templates,** in two ways:

- **Through its policy.** The repository policy sets keys of `templates`, merged over the organisation and base layers, unless a key is locked.
- **By its own file.** `source: repo-file` makes the repository's own file the definition. EIP then never writes that file, reads it at the base commit, and takes the required sections and placeholders from it. An organisation can stop this with `locked: [templates.pullRequest.source]`.

### Policy keys

```yaml
templates:
  pullRequest:
    source: policy                 # policy (default): EIP renders the file from these keys; repo-file: the repository's file is the definition
    path: .github/pull_request_template.md
    sections:
      - heading: Summary
        required: true
        hint: What does the change do, and why?       # written as an HTML comment, so it never counts as text
      - heading: Scope
        required: true
        hint: Name the affected areas, one per line, from the list in the policy (templates.areas).
      - heading: Testing
        required: true
        placeholder: Describe how you tested the change.   # written as text; a section left with only this is a finding (item 2)
      - heading: Checklist
        required: false
        checkboxes:
          - No secrets or personal data in the diff
  issueForms:
    enabled: true
    directory: .github/ISSUE_TEMPLATE
    forms: [bug, feature, chore]   # the three built-in forms; leave one out to not write it
  areas:                           # shared by the forms' "Affected areas" field and the scope check (item 4)
    web: ['src/web/**']
    api: ['src/api/**']
    docs: ['docs/**']
```

With `source: repo-file`, `sections` is ignored; every level-2 heading (`## ...`) of the file is a required section unless the line after it is `<!-- eip: optional -->`, and the text under a heading that is not an HTML comment is its placeholder.

| Key | Meaning | Limits |
|-----|---------|--------|
| `pullRequest.source` | `policy` or `repo-file` | Default `policy` |
| `pullRequest.path` | Where the template lives. GitHub also reads a template from the repository root and from `docs/`; EIP uses only this path | A relative path inside the repository |
| `pullRequest.sections` | The sections, in order | At most 20; heading at most 80 characters; hint and placeholder at most 300 |
| `issueForms.enabled` | Write and check the issue forms | Boolean, default `false` |
| `issueForms.forms` | Which built-in forms | Any of `bug`, `feature`, `chore` |
| `areas` | Area name to path globs, with the glob syntax of [custom rules](../wiki/Policy-cookbook.md#custom-rules) | At most 50 areas of 20 globs each; a name has 1 to 40 letters, digits and hyphens and starts with a letter or digit |

### How the base copies are read

The template file, with `source: repo-file`, and `CODEOWNERS`, for the override ([item 6](#6-per-check-modes-and-the-one-pr-override)), are read from the base commit, never from the pull request: the Review Host runs `git show "$EIP_BASE_SHA:<path>"` in the checkout. `CodeownersParser` reads `CODEOWNERS` from the checkout for reviewer routing (`review-host/src/ReviewHost/Program.cs`). When the workflow input `request-reviewers` is true, the step "Use base CODEOWNERS for reviewer routing" of `eip-pr-review.yml` has already replaced the checkout's copies with the base commit's; when it is false, the checkout holds the merge ref's copy. The override never depends on that step: it always reads the base copy with `git show`, trying GitHub's locations in GitHub's order, `.github/CODEOWNERS`, then `CODEOWNERS`, then `docs/CODEOWNERS`, and using the first that exists. The template path comes from the policy, so before any `git show` it is refused, with an Info `EIP-Config` note, unless it is one of the places GitHub reads a pull request template (`.github/pull_request_template.md`, `docs/pull_request_template.md` or `pull_request_template.md` in the root) and none of the refused forms listed in [Templates](../wiki/Policy-cookbook.md#templates) (for example a path that starts with `-`, which git could read as an option, contains `..` or is absolute). The reusable workflow already fetches the base commit into its shallow checkout (the fetch step of `eip-pr-review.yml` before the policy is resolved), so reading the base copies needs no workflow change (the one change pull request 6 made is the `EIP_DEFAULT_BRANCH` setting described under its As built paragraph). A caller of the composite action must have the base commit in its checkout (`fetch-depth: 0`, or a fetch of the base commit); when `git show` cannot find it, the template-based checks and code owner overrides do not run, and Analysis limits says `base-unavailable` (built for the drift check, pull request 6 in [the order below](#order-of-small-pull-requests); planned for the template-aware description check and the override, pull requests 9 and 12; pull request 5 reads the template but adds no entry).

`areas` lives in `templates` because the issue forms are rendered from it; the scope check reads the same map.

### The issue forms

Each form is a GitHub issue form (a YAML file that GitHub shows as a web form). All three carry an **Affected areas** field:

```yaml
- type: dropdown
  id: affected-areas
  attributes:
    label: Affected areas
    description: The parts of the code this issue touches, from the list of areas in the EIP policy. Pick one or more.
    multiple: true
    options: [web, api, docs]      # rendered from templates.areas
  validations:
    required: true
```

When `templates.areas` defines no area, the field is a required text box (`type: textarea`) with the same label, because GitHub refuses a drop-down list without options. An area cannot be called `none`, as a precaution: GitHub writes "None" into the issue body for a field that nobody answered, so an area called none could not be told apart from no answer.

- **bug:** what happened, what was expected, steps to reproduce, affected areas.
- **feature:** the problem, the proposed change, affected areas.
- **chore:** what needs doing and why, affected areas.

GitHub writes a submitted form into the issue body as Markdown, with each field under a `### <label>` heading, so the scope check reads the areas from the `### Affected areas` section of the issue body.

### Drift check

Drift means the files in the repository differ from what the effective policy renders. The Review Host compares them on every run:

- each file EIP manages (`source: policy`) at the base commit, against its rendering, after line endings are made the same and trailing white space is removed;
- with `source: repo-file`, only that the file exists and has at least one required section.

The result goes to `run-summary.json` and `dashboard-record.json` as `Templates` (`InSync`, `Drifted`, `Missing` or `NotUsed`, with the paths; pull request 6 added `Unknown`, see As built), and the dashboard issue shows a new setup check, **PR template and issue forms match the policy**, from the newest trusted record. A failed check appears in "Needs you now" with a link to the `templates-sync` box.

On a pull request that changes a managed file, the run also adds one Info finding at that file:

| Finding id | Rule | Message |
|------------|------|---------|
| `Templates-Drift` | `Templates` | This file is written by EIP from the `templates` policy section; change the policy instead, or set `templates.pullRequest.source: repo-file`. |
| `Templates-Missing` | `Templates` | The file `.github/ISSUE_TEMPLATE/bug.yml`, which the `templates` policy section manages, is missing. Tick "Write the PR template and issue forms" in the controls issue to add it, or, without a controls issue, run ReviewHost --render-templates and add the file through a pull request. |

`Templates-Missing` is added only on runs on the default branch, at the missing path.

**As built** (pull request 6; [Template drift](../wiki/Policy-cookbook.md#template-drift) and [the record fields](../artefact-schemas.md#template-drift)): a fifth status, `Unknown`, with the reason code `base-unavailable` when the base commit is not in the checkout, because none of the four can be claimed without reading the files; the setup check of pull request 8 can show it as unknown. Both findings are advisory, so they never block whatever `gate.failThreshold` says. The `Templates-Missing` message points at the `templates-sync` box, and the `Templates-Drift` message for an issue form ends "or leave this form out of templates.issueForms.forms", because `source: repo-file` applies only to the pull request template; the `Templates-Missing` message of the table above is the one the Review Host writes. A run of the default branch is one that is not for a pull request or a merge queue on the branch that `EIP_DEFAULT_BRANCH` names; the reusable workflow sets it in the whole-tree baseline job, whose base is the empty tree, so that run reads the files at the default branch's own commit. The finding messages are plain text without the backticks the table above shows, matching the other pull request hygiene findings. EIP writes the pull request template at GitHub's own spelling (`.github/pull_request_template.md` and the other two allowed places), whatever letter case the policy uses, and matches the written file at that spelling.

**As built** (pull request 7; [Add the pull request template and issue forms](../wiki/Organisation-policy.md#add-the-pull-request-template-and-issue-forms)): `onboard.sh --templates-from <dir>` accepts only the files that `ReviewHost --render-templates` writes, at exactly those paths, and checks the whole folder before it reads any repository (a refusal writes nothing and exits with status 2, the status that the script gives to every option error). A file that the repository already has on its default branch is skipped with the reason, so the repository's own template wins; for the pull request template, any of its three places counts, because GitHub reads only one. A repository that is already onboarded (both of the two files on its default branch) is skipped as before and gets no template, so the onboarding pull request keeps its one purpose; the controls box `templates-sync` of pull request 8 is the way to add templates to a repository that is already onboarded. The names are limited to ASCII letters, digits and `. _ - /`, which is stricter than "ASCII" and refuses spaces and control characters too.

**As built** (pull request 8; [Write the PR template and issue forms](../dashboard-controls.md#write-the-pr-template-and-issue-forms) and [Setup checks](../dashboard-issue.md#setup-checks)): three differences from the plan above, each for a reason.

- *The check reads the review records.* `Templates-Missing` appears only on runs of the default branch, so the setup check reads the `templates` record (`dashboard-record.json` 1.2) of the newest merge queue run, or else of the newest pull request run, and shows `unknown` when no record has it or a file could not be read. The check fails, and appears in "Needs you now", when a file has drifted or is missing, with the box or, without `eip-version`, the input that offers it.
- *Two lists of boxes are accepted by the tamper check.* The controls workflow's `check` job has no review records, so it cannot know whether the dashboard drew the `templates-sync` line. The tamper check therefore accepts the list with or without that line, the line only when the caller passes a valid `eip-version`; the `act` job then compares the files themselves, so a box ticked with no drift is refused with `templates-in-sync` and nothing is written.
- *The box is offered on any drift, including the repository's own template.* When the only file that differs is the repository's own pull request template (`source: repo-file`), the tick is refused with `templates-repo-file` and a plain explanation; when a form also differs, the forms are written and the pull request body names the file that is left alone.

The controls record is version 1.1: the setting `templates` requires a `files` array (the paths written), and the same record fields are kept for it (`target` is `templates`, `value` the number of files). The Review Host is fetched only for the release in `eip-version`, with the checksum and attestation checks of `fetch-review-host.sh` and the upstream repository as signer (never the caller's own repository), after a check that `eip-ref` is the commit of that tag. It runs with an empty environment, and its base policy is the one in the EIP checkout at that tag. No permission is added: the `act` job keeps `contents: write` and `pull-requests: write`, which the setting boxes already use, and there is no `workflows` permission.

Each rendered file starts with a comment that says so: `<!-- Written by EIP from the templates policy section. Change the policy, not this file. -->` for the Markdown file, and the same text as a `#` comment in YAML.

### Edge cases

- **A template under another path** (`docs/pull_request_template.md`, or several templates under `.github/PULL_REQUEST_TEMPLATE/`): EIP manages only `path`; the drift check reports `Missing` at `path` and the setup check says which other path holds a template.
- **Repository has its own forms with other names:** EIP writes only its three names and never deletes other files.
- **Fork pull requests:** the drift finding is computed as for any run; nothing is written.
- **Merge queue runs:** no drift finding; records only.
- **Rendering differs between EIP versions:** the drift check compares with the pinned version's rendering, so an upgrade can show drift; the `templates-sync` box then offers the new files.

### Workflow and permission impact

- Review workflow: none. Rendering and the comparison run in the Review Host, and the base commit is already fetched (see [How the base copies are read](#how-the-base-copies-are-read)).
- Composite action: the caller's checkout must hold the base commit.
- Controls workflow: the `act` job already has `contents: write` and `pull-requests: write`. It does not fetch a Review Host today. To render the files it needs one: a new optional input, `eip-version` (the release tag of `eip-ref`), lets the `act` job fetch the prebuilt Review Host of that release with `fetch-review-host.sh` and its checksum and attestation checks. Without the input the box is not offered. The files are outside `.github/workflows/`, so no `workflows` permission is needed.
- `onboard.sh`: the token already needs contents and pull requests write.

### How to test it

Renderer tests against golden files for each form and the template; layering and lock tests (`templates.areas` merged key by key, a locked `source`); drift tests for each status; `onboard.sh` tests with the `gh` stub (files added, dry run); controls tests for the new box: offered only on drift; refused with the reason code `templates-repo-file` (meaning: the repository's own file is the PR template definition, `source: repo-file`, so EIP does not write it) when that file is the only drift; and a link to an open pull request instead of a second one.

## 4. Deterministic out-of-scope check

### What it does

The check compares the changed paths with the declared scope of the pull request and reports files outside it. The declared scope is the set of area names found in:

- the **Scope** section of the description (its heading from `scope.heading`), one area per line or separated by commas, with list bullets ignored; and
- the **Affected areas** field of each linked issue read by [item 1](#1-linked-issue-state-check).

Each area name maps to path globs through `templates.areas`. A changed file is in scope when a glob of a declared area, or of `alwaysInScope`, matches it. The check uses no AI and no guess: an area name that is not in the map is reported, never matched loosely.

### Policy keys

```yaml
prHygiene:
  scope:
    mode: off                 # off (default), warning or error
    heading: Scope            # the description section that lists areas
    sources: [description, linkedIssue]
    alwaysInScope: ['**/*.md', '**/packages.lock.json', '**/package-lock.json']
    requireDeclared: false    # true: no declared area at all is a finding
    maxFiles: 10              # most out-of-scope files reported one by one
    severity: Minor
```

### Findings

Rule `PrHygiene-Scope`:

| Finding id | File | When | Message |
|------------|------|------|---------|
| `PrHygiene-OutOfScope` | The changed file | The file matches no declared area | This file is outside the declared scope (web, api). Add its area to the Scope section, or move the change to another pull request. |
| `PrHygiene-ScopeUnknownArea` | None | A declared name is not in `templates.areas` | The Scope names 'payments', which is not an area of the policy (`templates.areas`). |
| `PrHygiene-ScopeMissing` | None | `requireDeclared` is true and no area is declared | The pull request declares no scope. List the affected areas under 'Scope'. |

`PrHygiene-OutOfScope` names a file, but it **cannot be dismissed**: a dismissal applies to findings that are in the baseline and covers the rule in that file for every later pull request, so it would silence the check for that file for good. `/eip dismiss` refuses it with a reply, and the decisions reader ignores any entry for it. Its escape is the [one-PR override](#6-per-check-modes-and-the-one-pr-override) of the `scope` check once that is built. After `maxFiles` files the run adds the count of the rest to Analysis limits. Area names in the message come from the policy, not from the pull request.

### Edge cases

- **No area map** (`templates.areas` empty): the check does not run; the row shows `not run` with "The policy defines no areas."
- **No declared scope and `requireDeclared: false`:** `not run`, with "The pull request declares no scope."
- **Linked issue cannot be read:** only the description counts, and the Analysis limits entry of item 1 explains why.
- **Renamed files:** the new path counts; **deleted files** count by their old path.
- **Files removed by `paths.exclude`** are not checked.
- **Fork pull requests:** runs as usual. **Merge queue runs:** no description, so the check does not run.

### Workflow and permission impact

None beyond item 1.

### How to test it

Unit tests for parsing the Scope section (bullets, commas, case, unknown names), the Affected areas section of an issue body, glob matching with `alwaysInScope`, renames and deletions, the `maxFiles` cap, and a golden case with a recorded issue body.

**As built** (pull request 10; [Changes in scope](../wiki/Policy-cookbook.md#changes-in-scope)): the keys, findings and edge cases are as above, with these deviations and details:

- **Message wording.** The unknown-area message reads "The pull request's scope names 'payments', which is not an area of the policy (templates.areas)." and the pull request text appears in it only when the name is a plain area name (letters, digits and hyphens, at most 40 characters); any other entry gets the fixed sentence "The pull request's scope names an entry that is not a plain area name (letters, digits and hyphens), so it is not an area of the policy (templates.areas)." This keeps links, mentions and other untrusted text out of the report. The out-of-scope message names the areas of the policy that are declared, in the policy's order.
- **Unknown names stop the file check.** When names are declared but none is an area of the policy, only the `PrHygiene-ScopeUnknownArea` findings are reported and the files are not judged, because every file would otherwise be reported for a mistake that one finding already explains.
- **Matching and reading.** Names match `templates.areas` case-insensitively and whole. The description section is read at level 2 only (`## Scope`); the issue section is the level-3 `### Affected areas` heading that the issue forms write. List bullets and backticks around a name are stripped. Invisible characters are removed first, the description is read to 8,192 characters, and at most 100 names, 10 unknown-name findings and 5,000 files are handled, with a 5-second limit on the comparison; each cut is an Analysis limits entry under the area `PrHygiene.Scope`. `maxFiles` is limited to 1 to 100.
- **Which paths.** `ReviewContext.PullRequestPaths` is new: every path that git reports for the pull request before the file filter and `paths.exclude`, because the filter drops deleted, binary and very large files, and the plan says deleted files count by their old path. `paths.exclude` is applied by the check itself.
- **The issue lookup.** `GitHubIssueProvider` now keeps the `### Affected areas` part of the issue body (`LinkedIssueFacts.AffectedAreas`, at most 2,000 characters and 50 lines); the rest of the body is still dropped. The lookup runs when `prHygiene.linkedIssue` is off but the scope check is on with `linkedIssue` as a source; in that case the scope check lists the issues it could not read under Analysis limits itself, so the entry is not doubled when both rules are on.
- **Not-run rows.** The `Changes in scope` row says `not run` with "The policy defines no areas." or "The pull request declares no scope." only when it would otherwise pass. A `not run` row raises the merge risk to Moderate through the existing rule for checks that did not run.
- **Counts.** The number of out-of-scope files in the Why sentence is the number of findings reported, at most `maxFiles`.
- **Escape.** A file that is out of scope on purpose is handled by naming its area, adding a glob to `alwaysInScope`, a policy suppression of `PrHygiene-Scope`, or, for one pull request and one commit, the [override of item 6](#6-per-check-modes-and-the-one-pr-override) (built).
- **The refusal.** `/eip dismiss` also reads `/eip dismiss PrHygiene-OutOfScope <reason>` (and `PrHygiene-Scope`), in any letter case, spacing, punctuation or invisible-character spelling, and refuses it with the reply code `out-of-scope`; a fingerprint of a finding with that id or rule is refused the same way, and `BaselineDecisions` ignores such an entry and counts it in the existing Info note. The id is compared after removing everything but letters and digits (Python `id_key`, C# `PrHygieneScopeIds`).
- **Records.** `run-summary.json` `PreMergeChecks.Checks` gains a fifth entry, `scope`, so the schema version rises from 1.11 to 1.12 (additive); `dashboard-record.json` does not change. The golden set gains case 57 (a recorded issue body).
- **Explain.** The catalogue has entries for `PrHygiene-Scope` and the three finding ids. The explain reply leaves out the sentence about recording a dismissal for every finding that `/eip dismiss` refuses (out-of-scope, secrets, Blockers and findings with no file), through a new `dismissable` value passed from the reading job to the reply job.
- **No inline markers.** Scope findings set `NoInlineSuppression`, so `eip-ignore` and `eip-ignore-file` markers in a changed file do not apply; only policy suppressions do.

## 5. Merge risk line

> **Built**, as [Merge risk](../wiki/Policy-cookbook.md#merge-risk) describes, with three details settled in the code: a PR hygiene finding counts only through its pre-merge check (a failed check gives High whatever its mode, so a finding that blocks the gate is not counted twice), every other finding counts once under the first rule that applies, and the rule and reason for an overridden check come with the override of [item 6](#6-per-check-modes-and-the-one-pr-override), which is not built yet. The line also gives the plain meaning of the level in brackets.

### What it does

`report.md` and the sticky comment get one line near the top, above the pre-merge checks table:

```text
Merge risk: Moderate, for commit 1a2b3c4 (full SHA in the link). Why: 1. PR risk tier is Medium (score 64 of 100). 2. 2 active Major findings. 3. The PR description check gave a warning.
```

It answers "how careful should the merge be?" in one word, and names the commit it covers so that nobody reads it for a later push.

### Levels

The level is the highest that any rule below gives. A rule that applies adds its reason.

| Level | Plain meaning | Rules that give it |
|-------|---------------|--------------------|
| Critical | Do not merge | An active secret finding; an active `Blocker` finding; an active `EIP-Policy-Lock` finding (only present when the organisation policy sets `lockViolation: block`; with `warn` the lock note is an `EIP-Config` finding and does not count); as built, also a gating run that fails for a policy reason that is not a finding (a refused repository policy file, an unusable organisation policy, a lock violation under `block`) |
| High | Merge only after a careful review | PR risk tier `High`; any active finding that blocks the gate; a pre-merge check that failed, in any mode (as built); a gate that fails for any other reason (as built) |
| Moderate | A normal review is needed | PR risk tier `Medium`; an active `Major` finding that does not block; a pre-merge check that gave a warning; a pre-merge check that is on but did not run (`not run`), because nothing was checked |
| Low | A light review is enough | Active `Minor` findings, with PR risk tier `Low` or not measured |
| Minimal | Nothing found | PR risk tier `Low` or not measured, no active finding above `Info`, and every pre-merge check passed or is off |

- **Not counted:** suppressed and dismissed findings, AI findings (advisory only), `EIP-Config` findings and overridden checks ([item 6](#6-per-check-modes-and-the-one-pr-override)); an overridden check adds the reason "The 'scope' check was overridden by `<login>`".
- **Where the tier comes from.** The PR risk tier has two sources (`PrRiskMetricsBuilder` in `ReviewHost.Core`). With a risk score from 0 to 100 it is `High` from 85, `Medium` from 60 and `Low` below. Without a score it comes from the count of active PR risk findings: `High` from 4, `Medium` from 2 and `Low` below. The reason sentence names the source: "PR risk tier is Medium (score 64 of 100)" or "PR risk tier is Medium (2 PR risk findings; no score)".
- **PR risk check off:** the level comes from findings and checks only, and the line says "PR risk was not measured".
- **A check that did not run** gives the reason "The PR description check did not run, so it decided nothing".
- **Top 3 reasons:** highest level first, then in the order of the table. Each reason is a fixed sentence with counts, never pull request text. More reasons go in `run-summary.json` only.

### Outputs and records

- **Workflow outputs** of the reusable workflow and the composite action: `merge-risk` (one of the five levels, or empty when `run-summary.json` cannot be read) and `merge-risk-sha` (the 40-character commit SHA the level covers: the pull request head, or the merge group head in a merge queue run).
- **`run-summary.json`:** `MergeRisk` with `Level`, `Sha` and `Reasons` (each a `Code`, such as `risk-tier-medium`, and its `Text`). A new property raises the minor version of `schemas/run-summary.schema.json`.
- **`dashboard-record.json`:** `mergeRisk` with `level` and `sha`; the dashboard issue can show it beside the risk tier later.
- **Policy:** `report.mergeRisk.enabled`, on by default, like the other report blocks.

```yaml
report:
  mergeRisk:
    enabled: true
```

### Recipe: merge automatically only at low risk

A documented caller job, not part of the reusable workflow, merges only when the level is `Minimal` or `Low` **for the commit that is still the head**. As built, with every protection it needs, it is in [Merge automatically only at low risk](../wiki/Adoption-2-Enforce.md#merge-automatically-only-at-low-risk):

```yaml
on:
  pull_request:
    types: [opened, synchronize, reopened, ready_for_review, edited, labeled]

jobs:
  # review: the existing job that calls eip-pr-review.yml
  auto-merge:
    needs: review
    if: >-
      github.event_name == 'pull_request' &&
      github.event.pull_request.head.repo.full_name == github.repository &&
      contains(github.event.pull_request.labels.*.name, 'eip-auto-merge') &&
      (needs.review.outputs.merge-risk == 'Minimal' || needs.review.outputs.merge-risk == 'Low') &&
      needs.review.outputs.merge-risk-sha == github.event.pull_request.head.sha
    runs-on: ubuntu-latest
    permissions:
      contents: write       # the merge: the REST call "Merge a pull request" needs Contents: write
      pull-requests: read   # read the labels again just before the merge
    steps:
      - env:
          GH_TOKEN: ${{ github.token }}
          SHA: ${{ needs.review.outputs.merge-risk-sha }}
          PR: ${{ github.event.pull_request.number }}
        run: |
          # The label may have been removed while the review ran, so read it again now.
          if ! gh api "repos/${GITHUB_REPOSITORY}/pulls/${PR}" --jq '.labels[].name' | grep -qx 'eip-auto-merge'; then
            echo "The eip-auto-merge label is no longer on the pull request; not merging."
            exit 0
          fi
          # sha= is the guard: GitHub refuses the merge (HTTP 409, conflict) when the head is no longer the reviewed commit.
          gh api -X PUT "repos/${GITHUB_REPOSITORY}/pulls/${PR}/merge" -f sha="${SHA}" -f merge_method=squash
```

- The `sha` field is the guard: GitHub refuses the merge (HTTP 409, conflict) when the head moved after the review. The `merge-risk-sha` comparison in the `if:` is only a sanity check, because both values come from the same event.
- The job needs only `contents: write` for the merge (the REST call "Merge a pull request" asks for Contents: write) and `pull-requests: read` to read the labels again just before the merge.
- A person opts in per pull request with the `eip-auto-merge` label. The label is a signal, not a control, and it stays on through later pushes, so each later push rated `Minimal` or `Low` merges.
- **The real protection is in the ruleset:** required approvals; "Require approval of the most recent reviewable push" or at least "Dismiss stale pull request approvals when new commits are pushed", because an approval otherwise survives later pushes; "Require branches to be up to date before merging" or a merge queue, because the review reads the test merge as it was at the start of the run; and a push ruleset on `.github/workflows/**` with `CODEOWNERS`, because a `pull_request` run, also on a `labeled` event, uses the pull request's own copy of the caller workflow ([caller workflow](../wiki/Organisation-policy.md#protect-the-caller-workflow)).
- Adding any label runs the whole review again, AI review included. Fork pull requests never auto-merge. A merge made with the run token starts no workflow on the default branch.

### Edge cases

- **Merge queue runs:** the level is computed on the merge group head; the recipe does not run there.
- **Missing data:** no `run-summary.json` gives empty outputs and the recipe does nothing.
- **Advisory gate:** the level is the same; "blocks the gate" uses `GateLogic.Blocks`, which is never true under an advisory gate, so those findings count by severity instead.

### How to test it

A table-driven unit test for every rule and level and the reason order; report and comment snapshot tests; schema tests and a `review-host/VERIFICATION.md` entry; the workflow self-test asserts the two outputs; `check-doc-facts.py` covers the outputs.

## 6. Per-check modes and the one-PR override

### Modes

Each pre-merge check gets `mode`:

| Mode | Meaning |
|------|---------|
| `off` | The check does not run and has no row. |
| `warning` | The check runs; its findings are advisory and never block a merge. The row shows `warning` or `pass`. |
| `error` | The check runs; its findings block a gating run whatever `gate.failThreshold` is. Under an advisory gate (`gate.advisoryOnly: true` or the workflow's `advisory-only: true`) nothing blocks. |

```yaml
prHygiene:
  title:            { mode: error }
  description:      { mode: warning }
  linkedWorkItem:   { mode: off }
  linkedIssue:      { mode: warning }
  scope:            { mode: warning }
  overrides:
    enabled: false            # allow /eip override for this repository
    checks: [scope, description]   # check ids that can be overridden; an empty list allows none
    allowedUsers: []          # GitHub logins that may override besides approvers and code owners; at most 20
```

**A new gate rule for `error` mode.** No existing marker does this: `Finding.AlwaysGates` only stops `gate.newFindingsOnly` from exempting a finding, and the severity test against `gate.failThreshold` still applies. So pull request 1 changes `GateLogic.Blocks`:

- A finding gets a new property, `BlocksAtAnySeverity`, set only by the PrHygiene check for a check in `error` mode (written as `blocksAtAnySeverity` in `findings.json`, a new property that raises the schema's minor version).
- `GateLogic.Blocks` returns true for such a finding when the gate is not advisory, the finding is not suppressed (an override suppresses it), and `IsGating` holds (so `plugins.PrHygiene.advisoryOnly: true` still keeps it out); the severity test and the "new findings only" exemption are skipped for it. Every other finding is judged exactly as today.
- `warning` mode sets the existing `Finding.Advisory`, so `IsGating` is false and the finding never blocks.
- The Pre-merge checks table and the merge risk line use the same `GateLogic.Blocks`, so they cannot disagree with the gate.

**Backward compatibility.** Without `mode`, today's keys apply: `enabled: true` with the finding gating by `severity`, and `enabled: false` as `off`. When both are set, `mode` wins and an Info `EIP-Config` finding names the conflict. An organisation can lock `prHygiene.<rule>.mode`.

### The override command

```text
/eip override scope@1a2b3c4d5e6f The change to docs/ was agreed in the design review
```

`/eip override <check-id>@<commit> <reason>` tells EIP to treat one check as passed for **this pull request, on that commit only**. `<commit>` is the head commit the person looked at, as a short SHA of at least 12 hexadecimal characters (48 bits, too many to match by trying commits until one fits) or the full 40-character SHA, so the override names exactly what was reviewed. It is meant for the rare case where the rule is right in general and wrong here.

- **Who can use it:** one of
  - a person whose **approved** review is on the current head commit (the newest review of that person has state `APPROVED` and its `commit_id` is the head SHA); a review that only comments, or being a requested reviewer, does not count;
  - a person named for a changed file in `CODEOWNERS`, read at the base commit ([How the base copies are read](#how-the-base-copies-are-read));
  - a login in `prHygiene.overrides.allowedUsers`.

  **Never the pull request's author**, whatever else applies.
- **Teams in `CODEOWNERS`:** the run token cannot read team membership, so a person named only through a team counts only when the caller passes an optional `org-read-token` secret with organisation members read access; otherwise the override is refused with `team-unresolved`.
- **Bound to the commit the person saw:** the command names the commit, and the command workflow refuses it (`not-head`) when that commit is not the pull request's head when the command runs. An override applies only to that commit; a new push ends it, and the person must comment again with the new head. For an approver the approval itself must also be on that commit (its `commit_id`).
- **What it changes:** the check's findings are marked suppressed with `SuppressionSource: override`, the row shows `pass (overridden)` with "Overridden by `<login>` on commit `<short SHA>`: see the comment", and the merge risk line names the override.
- **Reason:** required, 10 to 300 characters, sanitised as a dismissal reason is ([Baseline decisions](../baseline-decisions.md)), never shown in a table cell.
- **Undo:** `/eip override-clear <check-id>` by the same set of people; it ends the override of that check on every commit.
- **Not allowed:** a check not in `overrides.checks`, a check in `off` mode, any check when `overrides.enabled` is false.

### How it works

It follows the baseline command workflow pattern, but nothing is committed, because the override belongs to one pull request and one commit:

1. **Command workflow.** `eip-baseline-command.yml` learns the `override` and `override-clear` verbs, with no new permission. Its read-only `check` job refuses bots, edited comments, fork pull requests, people who are not allowed and a named commit that is not the current head, with a reply that says why. When allowed, the reply job posts a confirmation that shows the short SHA to the person, for example "Override of the `scope` check recorded for commit `1a2b3c4d5e6f`", and carries a hidden line, `<!-- eip-override v1 check=<check-id> comment=<comment id> head=<40-character SHA> -->`, naming the command comment and the full SHA of the commit it names.

   **The command starts no review run**, and a push would end the override. The override takes effect in the next review run of the same commit, started by one of:
   - an edit of the title or description, when the caller lists `edited` in its `pull_request` types;
   - [`/eip recheck`](#7-eip-recheck-and-the-rule-dry-run), when the repository has added that opt-in workflow;
   - a person choosing "Re-run all jobs" on the review run in the Actions tab.
2. **Review run decides.** The Review Host's override step:
   - reads the pull request's comments with `GET /repos/<org>/<repo>/issues/<n>/comments?per_page=100`, at most 10 pages (1,000 comments), and the reviews with `GET /repos/<org>/<repo>/pulls/<n>/reviews?per_page=100`, at most 5 pages (500 reviews); past those caps it stops and lists `override-comments-capped` under Analysis limits, which means "the pull request has more comments or reviews than the run reads, so a later override may not have been seen";
   - takes each `/eip override` comment that was never edited (its `created_at` equals its `updated_at`), checks its author again with the rules above, and checks that the commit it names is the head commit of this run (a short SHA, at least 12 hexadecimal characters, must be the start of the head SHA);
   - finds a confirmation for that comment, which counts only when all of these hold: it was posted by `github-actions[bot]`; it was never edited (`created_at` equals `updated_at`); its hidden line matches the marker form above exactly, with that comment id, and its `head=` equal to this run's full 40-character head SHA, which must also start with the commit the comment names; and it is newer than the override comment;
   - applies the override only when the comment and its confirmation both pass.

   The authority and the commit come from the person's own comment, checked by the review run itself; the confirmation shows that the command workflow accepted it while that commit was the head. **Residual risk:** any workflow on the default branch that posts text a user supplies, with the run token, posts as `github-actions[bot]` and could therefore forge a confirmation. A forged confirmation can only make a real override, written by an allowed person and naming a commit, count where the command workflow refused it or never ran (for example when that commit was not the head at the time of the comment and later became the head again). It cannot create an override that no allowed person wrote, and it cannot apply one to a commit the comment does not name: the comment's short SHA has at least 12 hexadecimal characters, so an author cannot make a second commit that starts with the same characters by trying commits until one fits. Keep such workflows from echoing user text, and protect `.github/workflows/**` with a push ruleset.
3. **Record.** `run-summary.json` gets `Overrides`: one entry per override applied or refused, with `Check`, `By` (login), `CommentId`, `CommentUrl`, `HeadSha`, `Status` (`applied` or `refused`) and a reason code: `not-approver` (no approved review on the head, not a code owner and not allowed by the policy), `is-author` (the person wrote the pull request), `not-overridable` (not in `overrides.checks`), `check-off` (the check's mode is `off`), `edited` (the comment was edited), `team-unresolved` (the person is a code owner only through a team that the run cannot resolve), `stale-head` (the override names another commit than the head of this run), `no-confirmation` (no valid confirmation from the command workflow was found for the comment, so the command workflow did not accept it, is not installed, or its reply was edited) and `fork` (the pull request comes from a fork, where overrides never apply). The reason text stays in the comment and is not copied to the artefact.

### Edge cases

- **Fork pull requests:** the command workflow refuses the command, as for dismissals, and the review side refuses too: on a run whose head repository is not this repository, every override is recorded as `fork` and none is applied.
- **Merge queue runs:** the merge group's branch name has the form `gh-readonly-queue/<base>/pr-<number>-<sha>`. The base branch name can itself contain `/`, so the run reads the name from the end, with the pattern `pr-([0-9]+)-[0-9a-f]{40}$`, and takes **only the pull request number** from it. The `<sha>` at the end is the queue's own commit, not the pull request's head, so it is not used (an earlier version of this note compared it with the comment's commit, which would have refused every override as `stale-head` in the queue). The head commit is read from `GET /repos/<org>/<repo>/pulls/<number>` (`head.sha`), the call that also reads the author and the head repository, and the override is judged against it. When the name does not match, overrides are not applied and the skip is listed under Analysis limits; since merge queue runs do not run the pull request text checks, this matters only for the `scope` check.
- **New pushes:** a push ends every override (`stale-head`); the person comments again, naming the new head.
- **API unavailable:** no override is applied; the run lists it under Analysis limits. A check in `error` mode then blocks, which is the safe side.

### Workflow and permission impact

- Review workflow: no new permission. Listing comments and reviews needs `issues: read` and `pull-requests: read`, already inside the granted write scopes, and the base commit for `CODEOWNERS` is already fetched.
- Composite action: the caller's job needs `issues: read` and `pull-requests: read`, and the base commit in its checkout.
- Command workflow (`eip-baseline-command.yml`): no new permission; its reply job already posts comments.
- One optional secret, `org-read-token`, for team owners.

### How to test it

Policy tests for each mode, the legacy keys and their conflict; gate tests that `error` blocks whatever the threshold and nothing blocks under an advisory gate; command parser tests; command parser tests for `<check-id>@<commit>` with a short and a full SHA, and the `not-head` refusal; eligibility tests with stubbed API answers (approved on the head, approved on an earlier commit, comment-only review, requested reviewer, code owner at the base commit, allow-list, team, author, edited comment, missing, edited, older or mismatched confirmation, a confirmation by another account, fork, paging caps, a merge queue name whose base holds `/`); workflow structure tests that the `check` job stays read-only; schema tests for `Overrides`.

**As built** (pull request 12; [Override a check for one pull request](../wiki/Policy-cookbook.md#override-a-check-for-one-pull-request), [the command](../eip-commands.md#override-a-check-for-one-pull-request) and [`Overrides`](../artefact-schemas.md#overrides)): the keys, the command, the two-step check, the record and the edge cases are as above, with these deviations and details:

- **Run summary 1.13.** `Overrides` is a new array on every run (empty when nothing was commented), so the schema version rises from 1.12 to 1.13 (additive). `MergeRisk.Reasons` gains the code `check-overridden`.
- **Write access is required as well.** The plan lists three ways to be allowed (an approving review of the head, a code owner, `allowedUsers`). On a public repository anybody can leave an approving review, so the review run also requires that the commenter has write, maintain or admin permission (`GET /repos/<repo>/collaborators/<login>/permission`, the same read the command workflow uses), and refuses with the new code `no-write-access` when the person has less or the run cannot read it. A person listed in `allowedUsers` also needs write access.
- **Never a secret, a Blocker or the organisation lock.** The plan limits what can be overridden to `overrides.checks`, which can hold only the five check ids. As built the review run also refuses the override of a check that has an active finding of `Blocker` severity or a secret finding (`not-overridable`, and the findings stay active), and a finding that belongs to no pre-merge check (a secret, an `EIP-Policy-Lock` finding under `lockViolation: block`, an AI finding, a configuration note) is never suppressed by an override, whatever name the comment uses. The name is folded like an area id (`PrHygieneScopeIds.Key`: invisible characters removed, compatibility forms such as full-width letters folded, letters and digits only, lower case) and must then be one of the five ids; the command workflow folds it the same way with `id_key`.
- **More reason codes.** `bad-commit` (not 12 to 40 hexadecimal characters; the command workflow refuses it with a reply too), `no-write-access` and `cleared` (a later `/eip override-clear` by an eligible person ended it), besides the codes listed above. The command workflow's own refusals are `override-author`, `override-reason`, `bad-commit`, `unknown-check`, `not-head`, `fork-pr` and `not-open`, each with a fixed reply.
- **A clear is read by the review run too.** The command workflow replies to `/eip override-clear` (no hidden line), but the review run does not need that reply: it reads the clear comment itself and judges its author with the same rules, so a clear by someone who may not override does nothing. A clear ends the overrides of that check that were commented before it; a later override applies.
- **The reason.** 10 to 300 characters on one line, in the comment only. The command workflow checks the length and that the reason is still readable after `sanitise_reason` (now with a configurable limit, 200 by default as for dismissals, 300 here) and then repeats none of it: neither the confirmation, the table, the merge risk nor the record holds any text of the comment.
- **Other details.** The comment's two timestamps decide "edited"; a missing one counts as edited. A comment that is not from a `User` account is never read as a command. The review run judges the newest 5 commands of each person and the newest 50 in all, and counts the others under Analysis limits. Analysis limits areas and codes: `PrHygiene.Overrides` with `override-unavailable` (the comments, the pull request or the reviews could not be read), `override-comments-capped`, `override-entries-capped` and `override-permission-unavailable`. The merge risk reason reads "The `<check name>` check was overridden by `<login>`." with the name of the table row. The `org-read-token` is read only for team owners, and the run's own token is passed to the host on merge queue runs as well, so a queued pull request's override is read from its comments, and the organisation token is passed there too.
- **Permissions.** As planned, no new permission: the review workflow's existing scopes include read on comments, reviews and permissions, the command workflow's new job has `pull-requests: write` only (the same as its other reply jobs) and its `check` job stays read-only. The command starts no run; the three routes are as above.
- **Code owners are read the way GitHub reads them.** The override has its own matcher (`CodeownersOwnership`), not the reviewer-suggestion one: the last matching rule wins, a rule with no owner is kept and clears ownership, a pattern without a slash matches at any depth, a directory name matches its whole subtree, matching is case-sensitive and a `#` that starts a word begins a comment. A line the matcher cannot read with certainty (a negation, a `[ ]` range, a backslash, an owner that is not `@user`, `@org/team` or an email) makes the whole file count as "no code owners": a permission fails closed.
- **A clear is stricter than an override.** `/eip override-clear` is honoured when its author is not the pull request's author and has write access, or when that permission cannot be read, and it does not need the person to be an approver, so a withdrawn approval cannot bring a cleared override back. An edited clear counts too.
- **The caps fail closed.** When the comments were capped (over 1,000), no override is applied and every entry is refused with `comments-capped`, because a later clear may be unseen. When the reviews were capped, no approval counts. The newest 5 commands of each person and the newest 50 in all are judged, so people who cannot override cannot push a real one out; older ones are counted under `override-entries-capped`. The reads share a 30-second limit.
- **Merge risk.** `check-overridden` is a Moderate reason, not Minimal, so an override never lets the auto-merge recipe (which merges at Minimal or Low) merge unattended. The confirmation must be from an account of type `Bot` and at most 4,000 characters.
- **Residual risks.** An override of `title`, `description` or `linked-issue` is bound to the head commit only, so a later edit of that text, which starts no new commit, keeps the override. Only the person who opened the pull request is excluded, not the person who pushed the last commit.
- **Tokens.** `EIP_OVERRIDE_TOKEN` and `EIP_ORG_READ_TOKEN` reach the host on `pull_request` and `merge_group` events only (a merge queue run still holds the code of a queued fork pull request, so what protects it is that the host runs from the pinned EIP ref and not from the pull request, both variables are removed from its environment before any check runs, and every override of a fork pull request is refused).
- **No permission reply.** The command workflow stays silent for a commenter without write access, as `/eip dismiss` does, so the command cannot make EIP post on a pull request for a stranger.
- **One pull request.** The command side and the review side are built together, because the review side alone would refuse every override with `no-confirmation`.

## 7. `/eip recheck` and the rule dry run

### `/eip recheck`

`/eip recheck` runs the review again for the pull request's current head, so a person who edits the description or a linked issue does not need to push a commit.

- **Who:** a person with write, maintain or admin permission.
- **Where:** a new opt-in reusable workflow, `eip-recheck-command.yml`, with its own caller template, `docs/recheck-command-template.yml`, started by `issue_comment`. It is separate from `eip-baseline-command.yml` on purpose: starting a rerun needs `actions: write`, and GitHub checks every job of a called workflow against the caller's permissions when the run starts, so adding that scope to the baseline command workflow would fail every existing caller of it. Only repositories that add the new caller get the command.
- **How:** the workflow finds the newest review run of the head commit with the run matching of the existing commands (`is_review_run`), and asks GitHub to run it again (`POST /repos/<org>/<repo>/actions/runs/<run-id>/rerun`). A rerun reads the pull request event again, so the title and description would be those of the original event. To see an edited description, the review workflow gains a step that, on a rerun (`github.run_attempt` above 1), reads the current title and body from `GET /repos/<org>/<repo>/pulls/<n>` and hands them to the Review Host. They are untrusted text, so they never pass through `$GITHUB_ENV` with a fixed delimiter (a body that holds the delimiter could set other variables): the step writes them to two files outside the checkout under `runner.temp`, and the Review Host step reads them from there (or a single step fetches them and sets `EIP_PR_TITLE` and `EIP_PR_BODY` in its own `env:`). The body is cut to its first 8,192 characters, as for the event's body.
- **Permissions of the new caller:** `actions: write` and `pull-requests: write` on the job that starts the rerun and replies, `actions: read`, `contents: read` and `pull-requests: read` on the read-only `check` job, and nothing at the top level.
- **Limits:** one recheck per pull request at a time (a concurrency group); a run still in progress is not started again. GitHub refuses to re-run a run older than 30 days; the reply then says to push a commit instead.
- **Fork pull requests:** refused, as the other commands.

**As built** (pull request 11; [Run the review again with `/eip recheck`](../eip-commands.md#run-the-review-again-with-eip-recheck)): the command, the workflow and the rerun step are as above, with these deviations and details:

- **Permissions.** The `check` job has `actions: read` and `pull-requests: read`, without the `contents: read` that the plan lists, because it reads no repository file; the `rerun` job has `actions: write` and `pull-requests: write` and the reply job `pull-requests: write` only. The caller template grants `actions: write` and `pull-requests: write` and no contents scope. A test asserts that `actions: write` is on the one job that starts the rerun and that `eip-baseline-command.yml` has no `actions` write scope and no rerun call.
- **Three jobs.** `check` (reads), `rerun` (starts the run and replies) and `reply-rejected` (replies to a refused command). The `rerun` job reads the pull request and the run list again and starts the run only when the head commit and the run id are those that `check` found; otherwise it replies "changed".
- **Run matching.** The run is matched by `is_review_run` of `eip-baseline-command.py`, called with the status forced to `completed` so that a run in progress is found and reported as such, and with the pull request's own base branch in place of the default branch, so a pull request into another branch can be run again. The newest matching run (highest run id) is used. The plan's two-way check that the review workflow file is the same as on the default branch is not made: a rerun runs the file as it was on the original run, so a person with write access gains nothing that "Re-run all jobs" does not already give.
- **Concurrency.** The group `eip-recheck-<repository>-<pull request number>` is on the `rerun` job, not on the caller, with `cancel-in-progress: false`. GitHub keeps one waiting job per group, so a burst of three or more commands starts one rerun and drops the commands in between without a reply. The caller's own group is per comment, as for the other commands.
- **Replies.** One fixed reply per command, with a link to the run on success: "extra-text", "not-open", "fork-pr", "no-review-run", "in-progress", "too-old", "changed" and "rerun-failed" are the refusal codes, each with its meaning in the [Replies table](../eip-commands.md#replies). The 30-day limit is checked from the run's `created_at` before the request, and a refusal from GitHub is the `rerun-failed` reply and fails the job.
- **Rerun step.** The step "Read the current title and description on a rerun" runs from attempt 2 on, reads `GET /repos/<repo>/pulls/<n>` through `eip-current-pr-text.py`, and writes `title.txt` (cut to 1,024 characters) and `body.txt` (cut to 8,192) under `runner.temp/eip-pr-text`. The Review Host step reads them into its own `EIP_PR_TITLE` and `EIP_PR_BODY`. When the pull request cannot be read, or its head commit is not the run's, the event's text is kept and an annotation says so. The composite action has no such step; its rerun keeps the text of the first attempt, which the docs state.
- **Not covered by a live run.** That GitHub accepts the rerun request made with the run's own token, and that the review's artefact uploads succeed on a second attempt, rest on the documented API and are listed in [Verification status](../verification-status.md).

### Rule dry run

A person tries a `prHygiene` rule on a real pull request before saving it in the policy:

```text
ReviewHost --dry-run-pr-hygiene <rule.yml> --title-file <file> --body-file <file>
```

The command reads a YAML file that holds a `prHygiene` section, runs only the `PrHygiene` checks on the given title and description, and prints the pre-merge table and the findings. It makes no network call (the linked issue check is listed as `not run` unless `--issue-file` gives an issue body) and writes no artefact. Nothing is saved: the policy file is not touched.

A comment form, `/eip dry-run` with the rule in a fenced YAML block, is left out of wave 1: it would run a rule written by any commenter inside a workflow with write scopes. See the [open questions](#open-questions).

**As built** (pull request 13; [Try a rule before you commit it](../wiki/Policy-cookbook.md#try-a-rule-before-you-commit-it) and [the Review Host README](../../review-host/README.md#try-a-rule-before-you-commit-it)): the command, the reuse of the real check code and the offline rules are as above, with these deviations and details:

- **No `--issue-file`.** The plan allows an issue body from a file to stand in for the linked issue lookup. It is not built: the linked issue check is always `not run` when the text closes an issue, which keeps the command to the three files of its usage line. A text that closes no issue is decided offline.
- **Exit code 3.** Besides 0 (done), 1 (refused) and 2 (invalid arguments) of the other local commands, 3 means the dry run worked and at least one check fails, so that a script can test a rule. Warnings and `not run` rows give 0.
- **Gate.** The table follows the `gate` section of the rule file with `advisoryOnly` treated as `false`, because a dry run answers "what would this rule do when a repository gates on it". The output says so.
- **One file, no layers.** The command reads the rule file alone and does not merge the EIP base policy or an organisation policy, so it writes no temporary merged file and no lock is applied.
- **Scope.** The declared-area findings (`PrHygiene-ScopeUnknownArea`, and `PrHygiene-ScopeMissing` when `requireDeclared` is true) run offline. The changed files come from git, so the row is `not run` when the declared areas are known. When the description declares no area but the text closes an issue, the areas may be in that issue, so `PrHygiene-ScopeMissing` is not raised and the row is `not run`.
- **Repository template.** With `templates.pullRequest.source: repo-file` the other description rules run and the row says the template sections were not checked, because the file is read at the base commit with git.
- **Inputs.** The files go through `SafeFileReader` (no symbolic link, regular file only, 256 KB at most). The title file is one line; the description is cut to 8,192 characters as in a run.
- **Code.** The command is in `PrHygieneDryRunCommand.cs`; `PolicyCommandLine.cs` and `PolicyCommands.cs` gain the new kind and its dispatch. `PrHygieneSkill` and the table builder are not changed.

### How to test it

Command parser and refusal tests; structure tests of `eip-recheck-command.yml` (empty top-level permissions, `actions: write` only on the job that starts the rerun) and a test that `eip-baseline-command.yml` gains no scope; a test of the reply for a run older than 30 days; a test that a rerun reads the current title and body; CLI tests for the dry run with sample files and a check that it writes nothing.

## 8. One GitHub check run per pre-merge check

### What it does

Besides the one EIP check, each pre-merge check can appear as its own entry in the pull request's checks list, for example **EIP pre-merge: Linked issue state**, with the conclusion `success` (pass), `failure` (fail), `neutral` (warning, or overridden) or `skipped` (not run or off), and the "Why" sentence as its summary. A ruleset can then require a single check, such as only the title check.

### Owner decision: opt-in, off by default

A repository turns it on by doing **both**:

1. adding a job with `checks: write` to its caller workflow (below); and
2. setting `report.checkRuns.enabled: true` in its policy.

Without both, nothing changes: no check run is created and no caller needs a new permission.

```yaml
report:
  checkRuns:
    enabled: false    # default; true creates one check run per pre-merge check
```

### Why a separate workflow and not a job in the review workflow

GitHub checks every job of a called workflow against the caller's `permissions:` when the run starts. If any job of `eip-pr-review.yml`, even one that would be skipped, asked for `checks: write`, every caller that does not grant it would fail at startup, and every existing adopter would break on upgrade. So the check runs come from a **new reusable workflow**, `eip-check-runs.yml`, which a caller adds as a second job:

```yaml
  pre-merge-check-runs:
    needs: review
    if: ${{ always() && needs.review.result != 'cancelled' }}
    permissions:
      checks: write
      contents: read
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-check-runs.yml@<sha> # <version>
    with:
      eip-ref: <sha>
      artifact-prefix: eip
```

The job downloads the review job's `run-summary.json` from the same run (the runner's own artefact credential, so no `actions: read`), reads a new `PreMergeChecks` object there, which holds `CheckRunsEnabled` (the value of `report.checkRuns.enabled` in the effective policy; `run-summary.json` records only hashes of the policy, so the switch must be written out) and `Checks` (check id, title, mode, result and "Why" per check, as `Id`, `Title`, `Mode`, `Result` and `Reason`, off checks included), checks that `CheckRunsEnabled` is true, and creates one check run per check with `POST /repos/<org>/<repo>/check-runs` on the head SHA. When the switch is off it does nothing and says so in the job summary.

Other routes considered:

| Route | Why not |
|-------|---------|
| An optional job inside `eip-pr-review.yml` | Fails every caller without `checks: write` at startup |
| An input of `eip-pr-review.yml` that adds the permission | Permissions cannot depend on inputs |
| Commit statuses (`statuses: write`) instead of check runs | Same startup problem, and statuses cannot carry a summary |
| A `workflow_run` workflow, as the fork comment publisher | Works for forks, but runs after the review workflow ends, so a required check could be missing while it waits; kept as a later option for forks |

### Edge cases

- **Fork pull requests:** the run token is read-only, so check runs cannot be created; the job skips and the review's single check still gates. Do not make a per-check check run required in a repository that takes fork pull requests until the `workflow_run` route exists.
- **Merge queue runs:** the pull request text checks do not run there, so each check run is created as `skipped` on the merge group head. GitHub counts a `skipped` check run as passing for a required check, so the queue is not held up, and the pull request run has already decided.
- **Checks that are off:** a check run with `skipped`, so a required one never waits for ever.
- **Missing data:** no readable `run-summary.json` gives one check run, **EIP pre-merge**, with `failure` and "The review produced no summary", so a required check does not pass by mistake.
- **Names:** check run names are fixed (`EIP pre-merge: <title>`), never from the pull request.

### How to test it

Structure tests of the new workflow (only `checks: write` and `contents: read`, no secrets); script tests with a stubbed API for each result and the missing summary; a self-test caller job on EIP's own pull requests with the switch on; schema tests for `PreMergeChecks`, with `CheckRunsEnabled`, in `run-summary.json`.

**As built** (pull request 14; [One check run per pre-merge check](../cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml), [Require a single pre-merge check](../wiki/Adoption-2-Enforce.md#require-a-single-pre-merge-check) and [Per-check check runs](../wiki/Fork-pull-requests.md#per-check-check-runs)): the opt-in, the separate reusable workflow, the same-run artefact download without `actions: read`, the check run names and the fork and merge queue behaviour are as above, with these deviations and details:

- **The script and the permissions.** The job has `checks: write` and `contents: read` and no other scope; `contents: read` is for the checkout of the script `.github/scripts/eip-check-runs.py` at `eip-ref`, the one checkout. Nothing of the pull request is checked out, built or run. A test asserts that no other workflow has `checks: write` and that the review workflow gains none.
- **The commit comes from the event.** The script posts on `github.event.pull_request.head.sha` (or `github.event.merge_group.head_sha`), passed through `env:`, never on a commit named in the record. A pull request from a fork is skipped by the job's `if` and again by the script (the head repository is compared with the repository), and a refusal of the run token with HTTP 403 ends the run with a notice.
- **The record is untrusted data.** The artefact folder must hold exactly one regular file, `run-summary.json`, of at most 256 KB (kilobytes; a real file is a few kilobytes, and the fork comment publisher uses the same cap), opened without following a symbolic link. The script parses it with no duplicate keys and no `NaN`, accepts a `SchemaVersion` (the version field of `run-summary.json`) of `1.9` or a later `1.x`, and validates `PreMergeChecks` (`CheckRunsEnabled` a boolean, at most 20 `Checks` (five exist; 20 leaves room for later checks and bounds the work), each with a lower-case `Id` and text fields of at most 2,000 characters (a real reason is under 200)) and `Overrides` (at most 50, the schema's limit). Properties it does not know are ignored.
- **The record is bound to the run.** The checkout of a pull request is the pull request's own, so it can hold a file named `run-summary.json`, and the upload steps of the review workflow read the workspace root, so the workflow now removes any file of the same name there before it copies the host's files, and the record must still prove it belongs to the run. The record is therefore usable only when its `HeadSha` is the head commit that GitHub reports for the run and its `RunId` is the run's id; a committed file cannot name its own commit. `run-summary.json` has no run attempt field, so the attempt is not checked (adding one is a change of the Review Host and the schema). The review workflow also writes the host's files to `runner.temp/eip-out`, removes any file of the same name from the workspace root before it copies the host's files there for the upload steps, and reads the workflow outputs only from the host's folder; the bootstrap engine run removes the report files it does not write.
- **An unusable record fails closed, and an earlier success does not stay.** The plan gives one failing check run, **EIP pre-merge**, for a missing summary. The script gives the same for a record that is too large, not JSON, of a version it does not read, of the wrong shape or not for this run, each with a fixed sentence that names the cause and repeats nothing of the record, and sets every per-check check run of the script that is already on the commit (found by name, `external_id` and the `github-actions` app) to `failure`. The title, the description and the linked issue change without a new commit, so an earlier success on the commit would otherwise stay. A usable record sets an `EIP pre-merge` failure of an earlier run to `success`. The caller job runs when the review was cancelled (`always()`, not skipped) and treats the missing record as unusable. **EIP pre-merge** is not a check to require: it exists only when a run could not decide, and the docs say to require a per-check name. An id the script does not know gets no check run.
- **Results that could not decide fail.** `not-run` is `failure` on a pull request run and `skipped` only on a merge queue run, where the pull request text checks never run; a required check must not pass when it could not run. A result the script does not know is `failure`, with a summary that says to use the same `eip-ref` for the review and for this workflow. This differs from the plan, which lists `skipped` for not run and does not say what an unknown result is.
- **Overridden.** The record has no flag for an override; a check shows `pass (overridden)`, as `neutral`, when its result is `pass`, `Overrides` holds an `applied` entry for its id and its reason is the host's own sentence "Overridden by ...". The plan lists `neutral` for an override too.
- **Read-only tokens.** A pull request from a fork is skipped by the job's `if` and again by the script. Dependabot's token is read-only too, so the write is refused with HTTP 403; the run then ends with a warning and a job summary, and the docs say that a required per-check check run waits for ever there, as for forks. A 403 that GitHub sends for a rate limit is an error.
- **The reason is escaped.** The one sentence of the record that is shown is folded to one line, cut to 500 characters, and has its HTML, Markdown, mentions and links neutralised; the rest of each summary is fixed text. A summary is far below GitHub's limit of 65,535 characters and is cut at it as a backstop.
- **A rerun updates.** The script looks for a check run of the same name, a fixed `external_id` and the `github-actions` app on the commit and updates the newest, so a rerun or `/eip recheck` changes the entries instead of adding new ones.
- **The merge queue is not forced to `skipped`.** The plan creates every check run as `skipped` on a merge group. The script maps the record exactly; the pull request text checks do not run there, so their entries are `not-run`, which is `skipped` on a merge queue run.
- **The self-test.** The self-test calls the workflow after the first review. The fixture policy keeps the switch off, because the policy is read from the base commit, so the call checks the download, the validation and the permissions and makes no check run. Making check runs on a real pull request is listed in [Verification status](../verification-status.md).

## Order of small pull requests

Each pull request ships on its own, keeps the existing inputs, outputs and permissions working, and updates the docs and wiki pages it changes, as the table says. Each adds an entry to `review-host/VERIFICATION.md` when it changes an artefact, and moves its item from the roadmap's candidates into Phase 4 when the item is delivered.

| # | Pull request | Item | Docs and wiki pages to update |
|---|--------------|------|-------------------------------|
| 1 | `mode` for the three existing checks, the legacy mapping, `BlocksAtAnySeverity` and the new `GateLogic.Blocks` rule for `error` mode | 6 | `docs/wiki/Policy-cookbook.md` (PR hygiene, Pre-merge checks, Advisory versus gating), `docs/wiki/Organisation-policy.md` (locking a mode), `docs/artefact-schemas.md`, `schemas/findings.schema.json`, `review-host/policy/policy.schema.json`, `docs/roadmap.md` |
| 2 | `PreMergeChecks` in `run-summary.json`, with `CheckRunsEnabled` and the check list, and the policy key `report.checkRuns.enabled` that it records | 5, 8 | `docs/artefact-schemas.md`, `schemas/run-summary.schema.json`, `review-host/VERIFICATION.md`, `review-host/policy/policy.schema.json`, `docs/wiki/Policy-cookbook.md` (Pre-merge checks) |
| 3 | Merge risk line, `report.mergeRisk`, the outputs `merge-risk` and `merge-risk-sha`, `MergeRisk` in the records | 5 | `docs/wiki/Policy-cookbook.md` (new Merge risk section), `docs/cross-repo-consumption.md` (outputs), `docs/workflow-template.yml`, `docs/artefact-schemas.md`, `schemas/run-summary.schema.json`, `docs/dashboard-record.md`, `schemas/dashboard-record.schema.json`, `docs/wiki/Adoption-2-Enforce.md` (auto-merge recipe), `docs/wiki/FAQ.md` |
| 4 | Linked issue provider and the `linked-issue` check, the `issues-token` secret and input | 1 | `docs/wiki/Policy-cookbook.md` (PR hygiene), `docs/wiki/Troubleshooting.md` (reason codes), `docs/wiki/Fork-pull-requests.md`, `docs/cross-repo-consumption.md` (secret, and `issues: read` for the composite action), `docs/integrations.md` |
| 5 | `templates` section: keys, layering, locks, the base-commit reads and `ReviewHost --render-templates` | 3 | `docs/wiki/Policy-cookbook.md` (new Templates section), `docs/wiki/Organisation-policy.md` (locks, `source`), `docs/quickstart.md`, `review-host/README.md` (new command), `docs/cross-repo-consumption.md` (base commit in the action's checkout) |
| 6 | Template drift: `Templates` in the records, `Templates-Drift` and `Templates-Missing` | 3 | `docs/wiki/Policy-cookbook.md` (Templates), `docs/artefact-schemas.md`, `schemas/run-summary.schema.json`, `docs/dashboard-record.md`, `schemas/dashboard-record.schema.json`, `docs/schema-versioning.md`, `review-host/VERIFICATION.md`, `.github/workflows/eip-pr-review.yml` (`EIP_DEFAULT_BRANCH` in the baseline job) |
| 7 | `onboard.sh --templates-from` (built) | 3 | `docs/wiki/Organisation-policy.md` (Rollout kit), `docs/add-eip-to-your-repo.md`, `docs/wiki/Adoption-3-Organisation.md` |
| 8 | Dashboard setup check, the `templates-sync` controls box and the controls `eip-version` input (built) | 3 | `docs/dashboard-issue.md` (Setup checks), `docs/dashboard-controls.md`, `docs/dashboard-controls-template.yml`, `schemas/controls-record.schema.json` if the record changes |
| 9 | Template-aware description check (built) | 2 | `docs/wiki/Policy-cookbook.md` (PR hygiene, Pre-merge checks) |
| 10 | Out-of-scope check, and `/eip dismiss` refusing `PrHygiene-OutOfScope` (built) | 4 | `docs/wiki/Policy-cookbook.md` (PR hygiene), `docs/baseline-decisions.md` (list `PrHygiene-OutOfScope` among the findings that cannot be dismissed), `docs/eip-commands.md` |
| 11 | `/eip recheck` in the new `eip-recheck-command.yml`, its template, and the rerun title and body step of the review workflow (separate so that `eip-baseline-command.yml` gains no `actions: write`) (built) | 7 | `docs/eip-commands.md`, `docs/recheck-command-template.yml` (new), `docs/cross-repo-consumption.md`, `docs/wiki/Troubleshooting.md`, `AGENTS.md` (workflow list) |
| 12 | `/eip override` and `override-clear`, the review-side check and the `Overrides` record (built) | 6 | `docs/eip-commands.md` (the command with its commit, and the three ways an override takes effect: an edit with `edited` in the types, `/eip recheck`, or "Re-run all jobs"), `docs/wiki/Policy-cookbook.md` (overrides, with the same three routes), `docs/artefact-schemas.md`, `schemas/run-summary.schema.json`, `docs/cross-repo-consumption.md` (`org-read-token`, the action's permissions), `docs/wiki/Fork-pull-requests.md` |
| 13 | `ReviewHost --dry-run-pr-hygiene` (built) | 7 | `review-host/README.md`, `docs/wiki/Policy-cookbook.md` (PR hygiene) |
| 14 | `eip-check-runs.yml` and the caller job (built) | 8 | `docs/cross-repo-consumption.md`, `docs/workflow-template.yml` (commented job), `docs/wiki/Adoption-2-Enforce.md` (requiring one check), `docs/wiki/Fork-pull-requests.md`, `AGENTS.md` (workflow list) |

Pull requests 1 and 2 come first because the others build on modes and on the recorded check list. Pull request 4 comes before 10, because the scope check reads issue bodies through the provider. Pull request 5 comes before 6, 8, 9 and 10, because they read the effective template and the area map. Pull request 11 comes before 12, so that an override can be applied without a push.

## Decisions

| Question | Decision |
|----------|----------|
| Does EIP write the template files into repositories? | Yes, through a pull request from `onboard.sh` or the controls issue, merged by a person |
| Can a repository override the templates? | Yes, through its policy, or with `source: repo-file` so its own file is the definition, read at the base commit |
| Is a separate check run per pre-merge check on by default? | No: opt-in and off by default. A repository needs both `checks: write` on a caller job and `report.checkRuns.enabled: true` |
| What happens when the issues API is unavailable? | No finding; the reference is listed under Analysis limits and the row shows `not run` |
| Where does `/eip recheck` live? | In a separate opt-in workflow, `eip-recheck-command.yml`, with its own template; `eip-baseline-command.yml` gains no `actions: write`. An override starts no recheck; the next review run reads it |
| How long does an override last? | Only for the commit the command names (`/eip override <check-id>@<commit> <reason>`), which must be the head when the command runs; a new push ends it. An approver's approval must be on that commit too |
| Who may override? | A person whose approved review is on the current head, a code owner of a changed file by `CODEOWNERS` at the base commit, or a login in `prHygiene.overrides.allowedUsers`; never the author. A comment-only review or a review request does not count |
| Can `PrHygiene-OutOfScope` be dismissed? | No; the one-PR override is its only escape |

## Open questions

| Question | Recommended default |
|----------|---------------------|
| Should `onboard.sh` add the templates by default? | No in the first release: only with `--templates-from`, so the onboarding pull request stays two files unless asked |
| Should the linked issue check also read mentions without a closing keyword? | No; a mention does not say the pull request delivers the issue |
| Should merge risk count AI findings? | No; AI is advisory and never changes a level |
| Should `/eip dry-run` exist as a comment command? | No in wave 1; offer only the local `ReviewHost --dry-run-pr-hygiene`, because a comment rule would run text from any commenter inside a workflow with write scopes |
| Should the per-check check runs support fork pull requests through a `workflow_run` publisher? | Later, after the same-repository route has been used |
| Should auto-merge be allowed at Moderate? | No; `Minimal` and `Low` only |
| Should `/eip override-clear` also name a commit? | No; clearing ends the override on every commit, so it needs no commit |
