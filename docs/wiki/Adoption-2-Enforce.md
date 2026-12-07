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
      contents: write
      pull-requests: write
    steps:
      - env:
          GH_TOKEN: ${{ github.token }}
          SHA: ${{ needs.review.outputs.merge-risk-sha }}
          PR: ${{ github.event.pull_request.number }}
        run: gh api -X PUT "repos/${GITHUB_REPOSITORY}/pulls/${PR}/merge" -f sha="${SHA}" -f merge_method=squash
```

`docs/workflow-template.yml` carries the same job, commented out, for its job name `eip`.

- **Only for the reviewed commit.** The REST merge endpoint (`PUT /repos/<org>/<repo>/pulls/<number>/merge`) takes `sha`: GitHub refuses the merge with HTTP 409 (conflict) when the head moved after the review, so the level always belongs to the commit that is merged.
- **Only `Minimal` and `Low`.** A pull request at `Moderate` or above waits for a person. `Minimal` can also mean that PR risk was not measured (the PR risk check is off or did not finish); the line says so, but the job reads only the two outputs. Keep the PR risk check on, and required, if the job must not merge without it.
- **A person opts in.** The `eip-auto-merge` label, set by a person, opts one pull request in. Anyone with triage access or more can add a label, so **the label is a signal, not a control**. The job reads the labels of the event that started it: removing the label while the review runs does not stop that run from merging. Reading the labels again with `gh api` just before the merge narrows that window but does not close it.
- **The real protection is the required approvals** of the branch's ruleset or branch protection, which the merge endpoint still enforces. Required reviews and required checks are never bypassed.
- **When an approval or a check is still missing.** GitHub refuses the merge, the job fails and the pull request stays open. No later approval or check starts the job again: a person removes and adds the `eip-auto-merge` label, or pushes a commit. A retry, or GitHub's own auto-merge, can replace this step if it keeps the `sha` guard.
- **The base can move.** `sha` pins the head commit only; the review compared it with the base commit of its event. Turn on "Require branches to be up to date before merging" in the ruleset or branch protection, or use a merge queue, whose required check reviews the real merge candidate, so that a merge never uses a result for an older base.
- **Protect `.github/workflows/**`.** The `if:` is not a security boundary for pull requests from branches of the same repository: on a `pull_request` run the caller workflow comes from the merge ref, so a pull request can edit the condition. Add a push ruleset that restricts changes to `.github/workflows/**`, and `CODEOWNERS` with required code owner review, as for the [caller workflow](Organisation-policy.md#protect-the-caller-workflow) (see [the caution above](#caution-a-pull-request-can-change-the-caller-workflow)).
- **Never for forks.** The condition skips pull requests from forks, whose run token is read-only anyway.
- **Merge queue.** A merge queue run has a level for the merge group head, but the job runs on `pull_request` events only.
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
