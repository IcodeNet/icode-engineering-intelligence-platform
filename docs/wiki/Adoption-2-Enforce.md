# Adoption 2: Enforce

Turn the gate on in two steps, then require the check. Deterministic findings can block a merge. AI findings never can.

[Wiki home](Home.md) | Previous: [Adoption 1: Observe](Adoption-1-Observe.md) | Next: [Adoption 3: Organisation](Adoption-3-Organisation.md)

## Entry criteria

- The [Adoption 1](Adoption-1-Observe.md) exit criteria are met.
- Branch protection or a repository ruleset can require a status check.
- Changes to `.github/eip/` are owned in `CODEOWNERS` (see the caution below).

## How the gate works

The gate compares the worst active finding with `gate.failThreshold`. The order is `Info`, `Minor`, `Major`, `Blocker`. The run fails the gate when the worst severity is at or above the threshold.

These findings are not active and never count: suppressed findings, findings from AI plugins, findings from plugins marked `advisoryOnly: true`, and `EIP-Config` findings (EIP's own configuration warnings). A run with no active findings passes at every threshold, including `Info`.

A deterministic plugin that crashes or times out produces a `Major` `PluginFailure` finding, which gates. An AI plugin failure stays advisory.

Default severities of the built-in checks:

| Check | Severity |
|-------|----------|
| `SecretScan` | `Blocker` (set by `secretScan.severity`) |
| `ArchitectureBoundary` | `Major` |
| `PluginFailure` (a plugin crashed or timed out) | `Major` |
| `TestExpectation` | `Minor` |
| `CrossRepo-BoundaryViolation` | `Minor` |
| `PrRisk` findings | `Minor` or `Info` |

## One way to enforce

Enforcing means setting both switches off, in the policy and in the caller workflow, and requiring the review job under branch protection:

1. `gate.advisoryOnly: false` in the policy makes the Review Host exit with code 1 when the gate fails.
2. `advisory-only: false` in the caller workflow stops the job ignoring that exit code.
3. Add the job (`EIP deterministic review`) to the required status checks of the protected branch.

The two switches combine like this:

| Policy `gate.advisoryOnly` | Caller `advisory-only` | Gate fails the job? | `gate-passed` output |
|----------------------------|------------------------|---------------------|----------------------|
| `true` (default) | `true` (default) | No | `true` |
| `true` | `false` | No: the host exits 0 | `true` |
| `false` | `true` | No: the job ignores the host's exit code | `true` or `false` |
| `false` | `false` | Yes | `false` |

Only the last row blocks a merge. A gating run (`advisory-only: false`) also fails when the base commit has no policy file.

The workflow outputs `gate-passed`, `risk-tier` (`Low`, `Medium` or `High`) and `active-findings` come from `run-summary.json`, so a follow-on job can act on them without downloading an artefact. So do `merge-risk` and `merge-risk-sha`, the [merge risk](Policy-cookbook.md#merge-risk) level and the commit it covers ([Merge automatically only at low risk](#merge-automatically-only-at-low-risk)). They report the gate result whichever way the switches are set:

```yaml
jobs:
  review:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<eip-ref>
    with:
      eip-ref: <eip-ref>
  report:
    needs: review
    if: ${{ always() }}
    runs-on: ubuntu-latest
    steps:
      - run: echo "gate-passed=${{ needs.review.outputs.gate-passed }} risk-tier=${{ needs.review.outputs.risk-tier }} active-findings=${{ needs.review.outputs.active-findings }}"
```

## Step a: block at `Blocker`

Policy:

```yaml
gate:
  failThreshold: Blocker
  advisoryOnly: false
  pluginTimeoutSeconds: 30
```

Workflow, in the caller's `with:` block:

```yaml
    with:
      eip-ref: <eip-commit-sha>
      policy-path: .github/eip/policy.yml
      advisory-only: false
      artifact-prefix: eip
```

Only leaked secrets block at this level, with the default patterns.

## Step b: block at `Major`

After about two weeks at step a (a rule of thumb) with no false block left unresolved:

```yaml
gate:
  failThreshold: Major
  advisoryOnly: false
  pluginTimeoutSeconds: 30
```

Architecture violations and plugin failures now block as well. Keep exploratory plugins advisory:

```yaml
plugins:
  PrRisk:
    enabled: true
    advisoryOnly: true
  CrossRepoBoundary:
    enabled: true
    advisoryOnly: true
```

A plugin with `advisoryOnly: true` still reports findings in every artefact. They are excluded from the gate only.

## Block only new findings

A repository with existing findings can gate on the findings a pull request adds. Three settings work together:

1. In the caller workflow, add a `push` trigger for the default branch and set `publish-baseline: true` under `with:`. A merge then publishes `baseline.json` as the `eip-baseline` artefact. Without `publish-baseline: true` nothing is published. Keep the `push` and `pull_request` triggers in the same caller workflow file: the publishing run and the pull request runs must come from the same file, and a separate push-only workflow file publishes a baseline that pull request runs ignore.
2. Under `with:`, set `use-baseline: true`. A pull request run downloads the latest baseline from the default branch and marks findings already in it as `existing`. For a private repository, also pass the `baseline-token` secret (a token with Actions read access).
3. In the policy, set `gate.newFindingsOnly: true`.

`SecretScan` findings always gate. Until the first push has published a baseline, every finding is `new`. See [cross-repo consumption, section 10](../cross-repo-consumption.md#10-baseline-for-new-findings-only) for retention, permissions and trust.

## Require the check

1. Open a pull request so the workflow runs once.
2. In branch protection or a ruleset, require the status check from the EIP job. GitHub lists it after the first run, as the caller job followed by the called job `EIP deterministic review`.
3. Keep the required Code Scanning results optional until SARIF uploads work in your repository (see [Troubleshooting](Troubleshooting.md#sarif-upload-is-skipped-or-fails)).

## Require a single pre-merge check

The EIP check is one pass or fail for the whole review. A **check run** is one entry in the list of checks of a pull request, with its own name, result and summary. With the opt-in workflow `eip-check-runs.yml`, each [pre-merge check](Policy-cookbook.md#pre-merge-checks) gets its own check run, so a ruleset can require only the ones you choose, for example the title check and not the scope check. A **required check** is a check that the ruleset says must be green before the merge button works.

1. Set `report.checkRuns.enabled: true` in the policy, and add the job `pre-merge-check-runs` from [the caller template](../workflow-template.yml) to your review caller workflow. It needs `checks: write` and `contents: read` on that job. Both steps are needed; with only one, nothing is made ([the details](../cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml)).
2. Open a pull request so the workflow runs once. GitHub lists the check runs after the first run.
3. In the ruleset, require the check run you want, for example **EIP pre-merge: PR title**. The name is fixed, so it is the same in every repository.

How a result counts for a required check:

| The check run says | A required check |
|--------------------|------------------|
| `success` (pass) | passes |
| `neutral` (warning, or pass (overridden)) | passes |
| `skipped` (the check is off, or the merge queue run, where the pull request text checks never run) | passes, so a check you turned off never waits for ever |
| `failure` (fail, **not run** on a pull request, or an **unknown result**) | blocks the merge |
| `failure` named **EIP pre-merge** (the review produced no usable run summary) | blocks the merge, and every per-check check run of the commit is set to `failure` too |

- **Require a per-check name, never `EIP pre-merge`.** **EIP pre-merge** is made only when a run could not decide, so requiring it waits for ever on every healthy pull request. The per-check names are the ones to require. A required check that was never made (the review job did not run, or the token cannot write check runs) also blocks the merge. Keep `review-wrote-record` in the caller job as the template has it: it stops a rerun from reusing the run summary of an earlier attempt.
- **A check that did not run fails.** For example the linked issue check says `not run` when GitHub could not be read. A required check must not pass when it could not run, so the check run fails. Edit the pull request or comment `/eip recheck` when the cause is gone. On a merge queue run the same entry is `skipped`.
- **An unknown result fails.** A review and this workflow with different `eip-ref` values can disagree about what a result means. The summary says to use the same `eip-ref` for both.
- **An earlier pass does not stay.** The title, the description and the linked issue can change without a new commit. If a later run on the commit cannot decide, for example the review was cancelled, the per-check check runs that an earlier run made are set to `failure`.
- **Fork and Dependabot pull requests.** A fork's token is read-only, so no check run is made for it. Dependabot's token is read-only too, so the job ends with a warning and no check run. A required **EIP pre-merge: ...** check would wait for ever on both. Do not require a per-check check run in a repository that takes pull requests from forks or from Dependabot; keep requiring the EIP check ([Fork pull requests](Fork-pull-requests.md#per-check-check-runs)).
- **Protect the caller workflow.** A pull request that can change `.github/workflows/` can change the job that makes the check runs, as it can the EIP check. See [the caution below](#caution-a-pull-request-can-change-the-caller-workflow).
- **Not verified live yet.** The workflow has not been run on a real pull request with the switch on ([Verification status](../verification-status.md)). Try it in a sandbox repository before you require a per-check check run.

## When a pull request is blocked

1. Open the sticky comment. Each finding names the file, the line and a suggestion.
2. Fix the code, or
3. Suppress a confirmed false positive, in a separate reviewed change. A policy suppression takes a reason and an expiry date; an inline marker carries neither, so use the policy route when you need an expiry. In a gating run, the policy also carries `inlineSuppressions: { enabled: false }` as a complete section, so inline markers do not suppress. See [Policy cookbook: suppressions](Policy-cookbook.md#suppressions-with-expiry).

Suppressed findings stay in `findings.json` with `IsSuppressed`, `SuppressionReason` and `SuppressionSource`, so the audit trail keeps them.

## Caution: a pull request can change the caller workflow

With `policy-source: base` (the default) the policy is read from the base commit, so editing `.github/eip/policy.yml` does not change the policy for that pull request. That holds only while the caller workflow is out of the pull request's reach. On a `pull_request` trigger the caller workflow file comes from the merge ref, so a pull request can change `policy-source`, `advisory-only` or `policy-path` in it and still report the same check name. Before gating, protect the policy and the workflow with `CODEOWNERS` and a required code owner review under branch protection, or require the workflow through an organisation ruleset (required workflows). A gating run (`advisory-only: false`) fails when the base has no policy file, so merge the policy with an advisory run first.

```text
/.github/eip/  @acme-co/platform-owners
/.github/workflows/  @acme-co/platform-owners
```

### The caller workflow change notice

EIP tells reviewers when a pull request changes the workflow that runs it. The job reads `github.workflow_ref`, which names the caller workflow file, lists the files the pull request changes with `git diff` and compares them as data. When the pull request changes the caller workflow file, any file under `.github/workflows/` or `.github/eip/`, or the file named by `policy-path`, the sticky comment and the job summary open with a warning:

> This pull request changes the workflow that runs EIP (`.github/workflows/eip.yml`). The EIP result for this pull request comes from the pull request's own version of that workflow; review the workflow change before trusting the check.

The `caller-workflow-changed` output of the workflow and of the action is `true` or `false`, and empty when the changed files could not be listed. A job after the review can read it, for example to request an extra reviewer. When the changed files cannot be listed, the output is empty and the comment says that EIP could not check. The action reads the pull request commits that its policy step fetches, one commit deep when the checkout is shallow, and compares them directly; a checkout with `fetch-depth: 0` always lists them.

This notice is a signal for reviewers, not a control. A pull request that rewrites its own caller workflow can also remove the call to EIP, change `uses:` to another version or replace the job body with `exit 0`, and then no notice appears. The control is the pair above: `CODEOWNERS` with required code owner review on `.github/workflows/` and `.github/eip/`, or a workflow that your organisation requires through a ruleset. The notice makes a workflow change visible to the reviewer when the workflow does run. It adds no finding, so there is nothing to suppress and nothing that gates; the gate stays with deterministic findings. See [Verification status](../verification-status.md) for how this is tested.

## Merge automatically only at low risk

The [merge risk](Policy-cookbook.md#merge-risk) is one level, from `Minimal` (nothing found) to `Critical` (do not merge), for one commit. The reusable workflow exposes it as the outputs `merge-risk` and `merge-risk-sha`. A job in your caller workflow, after the review job, can merge a pull request on its own when the level is `Minimal` or `Low` **for the commit that is still the head**. EIP does not merge anything itself; this recipe is a job you add.

Add `labeled` to the `pull_request` types, so that adding the label starts a run, and `edited`, so that an edit of the title or description reviews the pull request again before it can merge:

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

`docs/workflow-template.yml` carries the same job, commented out, for its job name `eip`.

### What protects the merge

Set these in the ruleset (or branch protection) of the target branch before you use the recipe. The job only asks GitHub to merge; GitHub's rules decide whether it may.

- **Required approvals.** They are the real protection: the merge endpoint enforces them, and required checks too. Nothing in the recipe bypasses them.
- **"Require approval of the most recent reviewable push"**, or at least **"Dismiss stale pull request approvals when new commits are pushed"**. Without one of them an approval survives later pushes, so a commit that nobody has reviewed can merge on an approval given to an earlier commit. The first is the stronger of the two: it also needs the approval to come from someone other than the person who pushed last, so a reviewer cannot push a commit and then approve it themselves.
- **"Require branches to be up to date before merging"**, or a merge queue. The review reads the test merge of the pull request (GitHub's merge of the head into the base branch) as it was when the run started, and `sha` pins only the head commit. If the base branch moves during the review, the result is for an older base; an up-to-date branch, or a merge queue whose required check reviews the real merge candidate, stops that.
- **A push ruleset on `.github/workflows/**`**, and `CODEOWNERS` with required code owner review. A `pull_request` run uses the pull request's own copy of the caller workflow, from its merge ref (the test merge above), and so does a run started by a `labeled` event. A pull request from a branch of the same repository can therefore edit the `if:` of the job, which is not a security boundary. See the [caller workflow](Organisation-policy.md#protect-the-caller-workflow) and [the caution above](#caution-a-pull-request-can-change-the-caller-workflow).

### How the recipe behaves

- **The label is a signal, not a control.** A person opts one pull request in with the `eip-auto-merge` label. Anyone with triage access or more can add a label.
- **The label stays on through later pushes.** Every later push that the review rates `Minimal` or `Low` merges, as long as the label is there and the approvals above allow it. Remove the label to stop that.
- **The label is read again before the merge.** The job checks the event's labels, then reads them again from the API just before the merge, so removing the label during the review stops the merge. A label removed in the few seconds between that read and the merge call still merges.
- **Any label starts a full review.** With `labeled` in the types, adding any label to the pull request runs the whole review again, AI review included, with its cost.
- **`sha` is the guard.** The REST merge endpoint (`PUT /repos/<org>/<repo>/pulls/<number>/merge`) takes `sha`, the commit the head must still be: GitHub refuses the merge with HTTP 409 (conflict) when the head moved after the review, so the level always belongs to the commit that is merged. The comparison `merge-risk-sha == github.event.pull_request.head.sha` in the `if:` is only a sanity check: both values come from the same event, so it confirms that the level names this event's head commit but cannot see a later push.
- **Only `Minimal` and `Low`.** A pull request at `Moderate` or above waits for a person. `Minimal` can also mean that PR risk was not measured (the PR risk check is off or did not finish); the line in the comment says so, but the job reads only the two outputs. Keep the PR risk check on if the job must not merge without it.
- **When an approval or a check is still missing.** GitHub refuses the merge, the job fails and the pull request stays open. No later approval or check starts the job again: a person removes and adds the `eip-auto-merge` label, or pushes a commit. A retry, or GitHub's own auto-merge, can replace this step if it keeps the `sha` guard.
- **Never for forks.** The condition skips pull requests from forks, whose run token is read-only anyway.
- **Every target branch needs the ruleset.** `edited` also fires when someone changes the pull request's base branch, so the job can run for a pull request aimed at any branch, not only the default one. Either give every branch it may merge into the protections above, or limit the job to the default branch by adding `github.event.pull_request.base.ref == github.event.repository.default_branch &&` to its `if:`.
- **The commit message is GitHub's default.** The merge call passes no `commit_title` or `commit_message`, so GitHub writes the squash commit message from the repository's "Default commit message" setting for squash merging (Settings, General, Pull Requests). When that setting uses the pull request title and description, they are read when the merge call runs, not as the review saw them: an edit between the review and the merge starts a new review (`edited`), but the merge in progress uses the newer text. To fix the message, add `-f commit_title=...` and `-f commit_message=...` to the merge call.
- **An override never auto-merges.** A check passed with [`/eip override`](../eip-commands.md#override-a-check-for-one-pull-request) raises the level to at least `Moderate` (the merge risk reason `check-overridden`, see [Merge risk](Policy-cookbook.md#merge-risk)), so this job never merges a pull request whose checks were overridden; a person merges it.
- **Merge queue.** A merge queue run (a `merge_group` event) has a level for the merge group head, but the job runs on `pull_request` events only. A merge queue run carries no pull request title or description, so with any [PR hygiene](Policy-cookbook.md#pr-hygiene) rule on its checks do not run and its level is at least `Moderate`.
- **Missing data.** Without a readable `run-summary.json`, or with `report.mergeRisk.enabled: false`, both outputs are empty and the job does nothing.
- **Later workflows.** A merge made with the run token (`github.token`) starts no workflow on the default branch; use a GitHub App token if later workflows must run.

## What to measure

From `run-summary.json` across runs:

| Question | Field |
|----------|-------|
| Gate pass rate | `GatePassed` |
| Suppression rate | `SuppressedFindings` against `TotalFindings` |
| Which rules block most | `CountsByRule` on runs where `GatePassed` is false |
| Run time | `ExecutionDurationMs` |

Track time from a failed gate to the next passing run yourself, from the run timestamps (`Timestamp`) of the same pull request. Track findings found after merge in your own incident or bug tracker.

## Exit criteria

- About two weeks at each step (a rule of thumb) with no false block left unresolved.
- Every policy suppression carries a reason and an expiry date, and the policy sets `inlineSuppressions: { enabled: false }` as a complete section so inline markers do not suppress.
- Changes to the policy go through code owner review.

Move on to [Adoption 3: Organisation](Adoption-3-Organisation.md).
