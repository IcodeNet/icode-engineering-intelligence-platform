# Baseline decisions

A reviewer can accept or dismiss one EIP finding from the pull request it appears on. The decision is written to a file in the repository by a pull request of its own, so every decision is explicit, has a reason and an author, and is reviewed like any other change.

The feature is opt-in. Nothing happens until you add the caller workflow below to your repository. The same workflow answers `/eip explain <finding-id>`, which anyone with read access can use to get a deterministic explanation of a finding; see [EIP commands](eip-commands.md).

## How it works

1. Every finding row has a **finding id**: the finding's v2 fingerprint, 32 lower-case hexadecimal characters. The findings table of the sticky pull request comment shows it in the `Id` column, and `report.md` shows it as `Finding id:` under each finding. The same value is `fingerprintV2` in `findings.json`.
2. A maintainer comments on the pull request, on a line of its own:
   - `/eip dismiss <finding-id> <reason>`: the finding is a false positive or an accepted risk. The reason is required. A secret finding (`SecretScan`, or a result of a secret scanner read through [ingest](wiki/Ingest-scanner-results.md#secret-scanners)), a Blocker, a pull-request-level finding (one with no file) and an out-of-scope finding (`PrHygiene-OutOfScope`, see [Changes in scope](wiki/Policy-cookbook.md#changes-in-scope)) cannot be dismissed; use a [policy suppression](wiki/Policy-cookbook.md#suppressions-with-expiry) with an expiry for those.
   - `/eip accept <finding-id>`: the finding is valid. It takes no reason.
3. The workflow checks the commenter and the finding id, then opens a pull request against the default branch that adds the decision to the decisions file (default `.github/eip/baseline-decisions.json`). It never pushes to the pull request branch and never writes to the default branch directly.
4. It replies on the pull request with a link to the decisions pull request. A command from an authorised commenter that cannot be carried out (a pull request from a fork, an unknown id, a missing reason, a finding that cannot be dismissed (including an out-of-scope finding), a closed pull request, no findings artefact) gets a reply that says why. Any other comment gets no reply.
5. The decision takes effect when a person reviews and merges the decisions pull request: later pull request runs read the file from their base commit (see [How a dismissal takes effect](#how-a-dismissal-takes-effect)).

## Caller template

Copy [`baseline-command-template.yml`](baseline-command-template.yml) to `.github/workflows/eip-baseline-command.yml` in your repository. Pin the full commit SHA of an EIP release tag, with the version in a comment, for both `uses:` and `eip-ref`, use the same `artifact-prefix` as the review workflow, and set `review-workflow` to the path of your review caller workflow when it is not `.github/workflows/eip-review.yml`.

```yaml
name: EIP Baseline Command

# Copy to .github/workflows/eip-baseline-command.yml in your repository. Pin the full commit SHA of an EIP release tag,
# with the version in a comment, for both uses: and eip-ref. See docs/baseline-decisions.md.
on:
  issue_comment:
    types: [created]

# The most the called workflow's jobs may use. Its reading job narrows this to actions: read, contents: read and
# pull-requests: read; only the job that opens the decisions pull request gets contents: write, and the reply jobs
# (including /eip explain) get pull-requests: write only.
permissions:
  actions: read
  contents: write
  pull-requests: write

# One group per comment, so two commands on the same pull request do not cancel each other and each gets one reply.
concurrency:
  group: eip-baseline-command-${{ github.event.comment.id }}

jobs:
  baseline-command:
    name: EIP baseline command
    if: ${{ github.event.issue.pull_request && startsWith(github.event.comment.body, '/eip ') }}
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-baseline-command.yml@0123456789abcdef0123456789abcdef01234567 # v1.11.0
    with:
      eip-ref: 0123456789abcdef0123456789abcdef01234567
      artifact-prefix: eip
      # The caller workflow that runs the EIP review (docs/workflow-template.yml). Only the findings artefact of a completed
      # pull_request run of this workflow on the pull request's head commit is read.
      review-workflow: .github/workflows/eip-review.yml
      decisions-path: .github/eip/baseline-decisions.json
    # Only when EIP is private or in another organisation that this repository's token cannot read:
    # secrets:
    #   eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}
```

An `issue_comment` workflow runs from the default branch of your repository, so it takes effect after the file is merged there.

The reusable workflow `.github/workflows/eip-baseline-command.yml` takes these inputs:

| Input | Default | Description |
|-------|---------|-------------|
| `eip-ref` | (required) | EIP ref that supplies the script: the full commit SHA of a release tag, the same as the review workflow's `eip-ref` |
| `artifact-prefix` | `eip` | The review workflow's `artifact-prefix`; the finding id is checked against `<artifact-prefix>-findings` |
| `review-workflow` | `.github/workflows/eip-review.yml` | Path of the caller workflow that runs the EIP review on pull requests (the name in [`workflow-template.yml`](workflow-template.yml)); only the findings artefact of a completed `pull_request` run of this workflow on the pull request's head commit is read |
| `decisions-path` | `.github/eip/baseline-decisions.json` | Path of the decisions file in the repository, relative to its root; a `.json` file, with no `..` |

and one optional secret, `eip-repo-token`, needed only when the caller's token cannot read EIP.

### Repository settings

- **Workflow permissions.** The workflow opens the decisions pull request with the run's token, so the repository (or its organisation) must allow GitHub Actions to create pull requests: Settings, Actions, General, "Allow GitHub Actions to create and approve pull requests".
- **Checks on the decisions pull request.** A pull request opened with the run's token does not start other workflows, so required checks do not run on it by themselves. A maintainer can close and reopen it, or push a commit to its branch, to start them.
- **Token.** The decisions pull request is opened with the run's own token; the reusable workflow takes no other token for it, so its checks do not start by themselves (see the item above).
- **Protect the file.** Add the decisions file to `CODEOWNERS`, for example under `.github/eip/`, so a decision needs a code owner's review.

## Who can run a command

The workflow acts on `/eip dismiss` and `/eip accept` only when all of these hold (`/eip explain` needs read access only; see [EIP commands](eip-commands.md#explain-who-and-when)):

- the comment is new (not an edit) and is on a pull request;
- the commenter is a user, not a bot or an app;
- the commenter's `permission` on the repository, read from the REST collaborators permission endpoint, is `write` or `admin` (the maintain role reports `write`); `role_name` is not read, and a pull request author from a fork without that permission is ignored;
- the comment is one line that matches `/eip dismiss <id> <reason>` or `/eip accept <id>` exactly;
- the pull request comes from a branch of this repository, not from a fork, and targets the default branch (otherwise the reply says it does not);
- the id is the v2 fingerprint of a finding in the `findings.json` artefact of a run that matches all of these: a run of the workflow at `review-workflow`, by exact path; started by a `pull_request` event; completed; on the pull request's current head commit; from a branch of this repository; and with this pull request, into the default branch, in the run's `pull_requests` list (a run with an empty list is no match). When no run matches, the command is refused with a reply that says so;
- the file at `review-workflow` has the same blob on the pull request's head commit, on the base commit that the matching run names, and on the default branch's current commit (resolved through `refs/heads/<default>`, so a tag of the same name cannot stand in for it). When it differs, or is missing on any side, the command is refused with a reply that says so.

Any workflow on the pull request's branch runs on its head commit and can upload an artefact named `<artifact-prefix>-findings`, so the artefact name alone proves nothing; an artefact of any other workflow, of another commit or of another event is never read. A `pull_request` run uses the pull request's own copy of the review workflow, before anyone reviews it, so the command acts only when that copy is the same file as on the default branch: a pull request that edits the review workflow cannot run `/eip` commands until the edit is merged. The merge ref of a `pull_request` run takes the base branch's copy, so the run's `pull_requests` list must name this pull request with the default branch as its base, and that base commit must hold the default branch's copy too; a run whose list names only another pull request or another base does not count. The list narrows which runs count, but it does not bind a run to one pull request (see the residual risk below). The jobs and actions that the review workflow calls are pinned in that file (`uses:` and `eip-ref` at a full commit SHA), so the same file runs the same review.

Residual risk: the runs API reports a run's pull requests as they are when it is read, not as they were when the run started, and it does not name the merge commit the run used, so `pull_requests` does not bind a run to one pull request. Two routes remain for a write collaborator who can push a branch with an edited review workflow:

- **Retarget.** A pull request is opened into the edited base, its review runs, and it is then retargeted to the default branch without a new push. The run on its head commit now lists the pull request with the default branch as its base.
- **Second pull request.** A second pull request from the same head branch into the edited base produces a run on the same head commit, and the runs API can list that run against this pull request too.

A push ruleset that restricts `.github/workflows/**` closes both routes, because no branch can then carry an edited review workflow; it is the recommended control, together with `CODEOWNERS` on the same path for the default branch. Full closure in the command itself would bind the run to its merge commit, which the runs API does not expose.

The id check means something only for a pull request from a branch of this repository. On a fork pull request, the review run's artefacts come from a workflow run whose files the fork controls, so the fork could plant any fingerprint or rule name. A command on a fork pull request is therefore refused with the reply "Decisions cannot be recorded from a fork pull request; record it from a branch of this repository, or add the entry to the decisions file in a pull request." Even on a pull request of this repository, the artefact shows what that run reported, not what is in the code: the decisions pull request is the review step.

## Trust boundary

`issue_comment` runs in the base repository with its token and secrets, whoever wrote the pull request. The workflow therefore:

- never checks out, builds or runs anything from the pull request; the only checkout is the EIP scripts at the pinned `eip-ref`;
- reads the comment through an environment variable and parses it with a strict pattern; the reason keeps only letters, digits, spaces and plain punctuation (no `_`, `@`, `&`, backticks, `<`, `>`, `|`, `#`, `[`, `]`, `$` or `::`), `//` becomes `/ /`, every `www.` becomes `www .` and `GH-` before a digit becomes `GH -` so no link or issue reference forms, it is cut to 200 characters and reaches later steps through job outputs and environment variables only;
- refuses a pull request from a fork, and for a pull request of this repository lists the runs of its head commit and keeps only completed `pull_request` runs of the `review-workflow` (exact path) from branches of this repository that name this pull request into the default branch, after it checks that the pull request targets the default branch and that the review workflow file on the head commit and on the run's base commit has the same blob as on the default branch's commit, then reads only the v2 fingerprints and rule names from the findings artefact of those runs, each in its exact form, from a size-capped zip that must hold only `findings.json` (for `/eip dismiss` it also reads the finding's source plugin, severity and file, only to refuse a dismissal; see below);
- runs the checks in a job with `actions: read`, `contents: read` and `pull-requests: read`; only the job that opens the decisions pull request has `contents: write` and `pull-requests: write`, and the reply jobs (the rejection reply and the `/eip explain` reply) have `pull-requests: write` only;
- changes the repository only through the contents API on a new branch named `eip-baseline/<decision>-<id>-<run>-<attempt>`, and opens a pull request from it; when writing the file or opening the pull request fails, it deletes that branch again;
- names the commenter in code spans, so no one is notified by the decisions pull request.

## Decisions file

The decisions file is JSON with one entry per finding id. A later decision on the same id replaces the earlier one, and the git history keeps both.

```json
{
  "schemaVersion": "1.1",
  "kind": "eip-baseline-decisions",
  "decisions": [
    {
      "fingerprint": "0123456789abcdef0123456789abcdef",
      "decision": "dismissed",
      "reason": "Synthetic key in a test fixture",
      "rule": "SecretScan",
      "decidedBy": "dev-user",
      "sourcePullRequest": 42,
      "sourceHeadSha": "1111111111111111111111111111111111111111",
      "recordedAt": "2030-01-02T03:04:05Z",
      "expires": "2030-12-31"
    }
  ]
}
```

| Property | Type | Description |
|----------|------|-------------|
| `schemaVersion` | string | `1.1`; the workflow edits, and the Review Host reads, a file of major version 1 only |
| `kind` | string | Always `eip-baseline-decisions` |
| `decisions[].fingerprint` | string | The finding id (v2 fingerprint) |
| `decisions[].decision` | string | `dismissed` or `accepted` |
| `decisions[].reason` | string or null | The sanitised reason of a dismissal; null for an acceptance |
| `decisions[].rule` | string or null | The finding's rule as the findings artefact of a pull request of this repository reports it, when it is a plain rule name; it is what the run wrote, not checked against the code |
| `decisions[].decidedBy` | string | Login of the commenter |
| `decisions[].sourcePullRequest` | number | The pull request the comment was on |
| `decisions[].sourceHeadSha` | string | The pull request's head commit whose findings artefact held the id |
| `decisions[].recordedAt` | string | UTC time the decision was recorded, ISO 8601 |
| `decisions[].expires` | string, optional | The last day (UTC) on which a dismissal applies, `YYYY-MM-DD`. A reviewer adds it in the decisions pull request; a new dismissal of the same finding keeps an `expires` that has not passed and drops one that has. Added in 1.1 |

Entries are sorted by `fingerprint`. Unknown properties are kept when the workflow edits the file. The schema of the file is [`schemas/baseline-decisions.schema.json`](../schemas/baseline-decisions.schema.json): the top level may carry other properties, but an entry may not, so a misspelt property in an entry (for example `expries`) makes that entry invalid, so the Review Host skips it with a note rather than applying it without its expiry.

## How a dismissal takes effect

A merged dismissal applies to every later pull request run of the reusable workflow and the composite action. A finding whose v2 fingerprint has a dismissal in force is suppressed:

- in `findings.json` it has `IsSuppressed: true`, `SuppressionSource: decision`, the reason in `SuppressionReason` and the reviewer in `decidedBy`;
- in `results.sarif` the result stays and carries a SARIF suppression of `kind` `external` and `status` `accepted`, with the sanitised reason as the `justification` and the reviewer in `properties["eip/decidedBy"]` (see [Suppressions in `results.sarif`](artefact-schemas.md#suppressions-in-resultssarif));
- it does not gate and does not count as active, like any suppressed finding;
- the findings table of the comment leaves it out, and the collapsed findings list of `report.md` shows it with `Dismissed by <login>: <reason>`, under a `Dismissed findings` count.

### What one dismissal covers

The finding id is a hash of the rule, the file path, the finding's normalised message and an occurrence index. The line number is not part of it, so a finding keeps its id, and its dismissal, when its line moves. One dismissal therefore covers "this rule and this message in this file", not one line. A different rule, a different file or a different message in the same file is not covered.

- **File.** The path is hashed as written, so `src\x.js` and `src/x.js` get different ids and a dismissal of one does not cover the other; only the occurrence count reads `\` as `/`. Case is kept.
- **Message.** In a `PrRisk-FunctionComplexity` finding (a function over its per-function limits), the normalised message replaces the line and column in the name of a function with no name of its own (`<anonymous>@L12:C17`, line 12 and column 17) with `<anonymous>@L_:C_`, so a moved or re-indented callback keeps its id; the message of any other finding, such as a custom rule's, keeps that text as it is. For every finding, the normalised message replaces GUIDs, standalone hexadecimal-looking words of 7 to 40 characters and standalone integers with `X`; collapses white space and trims it, and keeps at most the first 200 characters. Messages that differ only in such values, or only after the 200th character, are the same message.
- **Occurrence index.** Findings with the same rule, file and normalised message are numbered from zero, ordered by line (findings with no line first), then, for `PrRisk-FunctionComplexity` findings on one line that name unnamed functions (`<anonymous>@L12:C17`), by the column as a number, left to right, and any other ties in list order; each gets its own id from that number. So two unnamed callbacks on one line keep their ids when the line is re-indented or when one of them becomes less over its limits than the other. The index is positional: a dismissal follows the position among identical findings, not the finding itself. If an earlier identical finding is removed, the next one takes its index and inherits the dismissal. If a new identical finding appears above the dismissed one, the new one takes the index and inherits the dismissal, and the finding that was dismissed loses it. The same holds for unnamed callbacks with the same message in one file: a new one added above a dismissed one takes over its dismissal.

An acceptance has no effect on the run: the finding stays as it is and gates as before. AI findings, `EIP-Config` findings, findings that always gate (an incomplete scanner read) and findings that are already suppressed by a marker or the policy are never dismissed.

A dismissal never applies to a secret finding, a Blocker, a pull-request-level finding (one with no file, such as a missing test or a PR risk signal) or an out-of-scope finding (id `PrHygiene-OutOfScope`, rule `PrHygiene-Scope`). A secret finding is a `SecretScan` finding or a result of a dedicated secret scanner that SARIF ingest marks as a secret: a source with `secrets: true`, a known scanner (a source name or SARIF tool name of `gitleaks`, `trufflehog` or one that contains `secret`, such as `detect-secrets` or GitHub secret scanning), or a result whose SARIF rule or result tag contains `secret` (`secret: true` in `findings.json`, see [Artefact schemas](artefact-schemas.md#secret-findings)). This includes an ingested finding whose severity maps to Blocker through `severityMap`: it can never be dismissed. The finding id is the v2 fingerprint, which has no line and no content: a dismissal of one key in a file would also cover a different key of the same pattern that a later pull request adds there, and a pull-request-level finding has the same id on every pull request. When a dismissal in the file matches such a finding, the finding gates as usual and the run adds one Info note: `N dismissals match a secret, Blocker, pull-request-level or out-of-scope finding and are not applied; use a policy suppression`. `/eip dismiss` refuses these findings when the comment is made, with a reply that points to a [policy suppression](wiki/Policy-cookbook.md#suppressions-with-expiry); `/eip accept` is allowed.

An out-of-scope finding is refused for a different reason from the others: its fingerprint does cover the file, but the finding says that the file does not belong in the pull request, so a dismissal would hide the very thing the check exists to show, and it would still apply when the same file appears in a later pull request. The refusal does not depend on how the command is written. `/eip dismiss PrHygiene-OutOfScope <reason>` is refused too, whatever the letter case, spacing, punctuation or invisible characters in the id (`prhygiene-outofscope`, `PrHygiene_OutOfScope`, an id with a zero-width space inside), and so is the rule name `PrHygiene-Scope`. A finding is also refused when the fingerprint in the command belongs to a finding with that id or rule, and the Review Host ignores such an entry that is written into the decisions file by hand. Inline markers (`eip-ignore`, `eip-ignore-file`) in a changed file do not silence it either: the pull request's author writes that file, so only a policy suppression, which is read from the base commit, applies.

The file stays the source of truth. The Review Host reads it directly on every run instead of copying the dismissed fingerprints into the published `baseline.json`: one reviewed file is simpler to audit than a derived artefact, a dismissal applies whether or not the repository publishes a baseline, and removing an entry takes effect on the next run.

### Trust

The decisions file is read with the same trust path as the policy with `policy-source: base`:

- `resolve-decisions.sh` reads the file as data from the base commit of the pull request (`git cat-file blob`), writes it to `runner.temp/eip-decisions`, outside the checkout, and passes it to the Review Host as `EIP_DECISIONS_PATH`. The copy in the pull request is never read, so a pull request cannot dismiss its own findings, and a decisions pull request takes effect only after it merges. The base commit is the one the pull request event names, so a dismissal merged moments ago applies from the next run of the pull request that sees the new base, for example after a new push.
- The Review Host refuses a path inside the checkout, a path through a symbolic link and a file over 1 MB.
- With `policy-source: head` (or the advisory `head-fallback`) the pull request controls the policy, so the Review Host does not read the decisions file at all and adds one Info `EIP-Config` note; every finding gates as usual.
- The file is validated against `schemas/baseline-decisions.schema.json`, each entry on its own. An entry that does not match is skipped, and one Info note gives the count and the positions of the skipped entries (`$.decisions[i]`, never their values or property names). A file that is not valid JSON, has another major version or an invalid top level is ignored with one Info note that names where it fails, and no decision is applied. The file never fails the run.
- Only a `dismissed` entry with a 32-character lower-case hexadecimal `fingerprint`, a non-empty `reason` and a 40-character `sourceHeadSha` applies. Any other dismissal is skipped, and one Info note counts the skipped entries.

The workflow input `decisions-path` and the action input of the same name set the path (default `.github/eip/baseline-decisions.json`); an empty value reads no decisions.

### Expiry

A dismissal applies up to and including its `expires` day (UTC). From the next day it is not applied, the finding gates again, and the run adds one Info `EIP-Config` note with the number of expired dismissals, for example:

```text
Baseline decisions: 2 dismissals have passed their expires date and are not applied; the findings gate as usual until the decisions are renewed or removed
```

Renew a dismissal with a new `/eip dismiss` comment. The renewed entry keeps its `expires` only while that day has not passed; an `expires` in the past is dropped, so the renewed dismissal applies, and a reviewer adds a new `expires` date in the decisions pull request if the renewal needs one. Or remove the entry. An `expires` value that is not a real date skips the entry.

## Verification

The script and the workflow structure are covered by offline tests (`test_eip_baseline_command.py`, `test_eip_explain_command.py` and `test_baseline_command_workflow.py`). Reading the file is covered by `test-resolve-decisions.sh`, `BaselineDecisionsTests` and the golden case `case-50-dismissal-takes-effect`. The workflow has not run live yet; see [Verification status](verification-status.md).
