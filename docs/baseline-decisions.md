# Baseline decisions

A reviewer can accept or dismiss one EIP finding from the pull request it appears on. The decision is written to a file in the repository by a pull request of its own, so every decision is explicit, has a reason and an author, and is reviewed like any other change.

The feature is opt-in. Nothing happens until you add the caller workflow below to your repository. The same workflow answers `/eip explain <finding-id>`, which anyone with read access can use to get a deterministic explanation of a finding; see [EIP commands](eip-commands.md).

## How it works

1. Every finding row has a **finding id**: the finding's v2 fingerprint, 32 lower-case hexadecimal characters. The findings table of the sticky pull request comment shows it in the `Id` column, and `report.md` shows it as `Finding id:` under each finding. The same value is `fingerprintV2` in `findings.json`.
2. A maintainer comments on the pull request, on a line of its own:
   - `/eip dismiss <finding-id> <reason>`: the finding is a false positive or an accepted risk. The reason is required.
   - `/eip accept <finding-id>`: the finding is valid. It takes no reason.
3. The workflow checks the commenter and the finding id, then opens a pull request against the default branch that adds the decision to the decisions file (default `.github/eip/baseline-decisions.json`). It never pushes to the pull request branch and never writes to the default branch directly.
4. It replies on the pull request with a link to the decisions pull request. A command from an authorised commenter that cannot be carried out (a pull request from a fork, an unknown id, a missing reason, a closed pull request, no findings artefact) gets a reply that says why. Any other comment gets no reply.
5. The decision takes effect when a person reviews and merges the decisions pull request.

## Caller template

Copy [`baseline-command-template.yml`](baseline-command-template.yml) to `.github/workflows/eip-baseline-command.yml` in your repository. Pin the full commit SHA of an EIP release tag, with the version in a comment, for both `uses:` and `eip-ref`, and use the same `artifact-prefix` as the review workflow.

```yaml
name: EIP Baseline Command

# Copy to .github/workflows/eip-baseline-command.yml in your repository. Pin the full commit SHA of an EIP release tag,
# with the version in a comment, for both uses: and eip-ref. See docs/baseline-decisions.md.
on:
  issue_comment:
    types: [created]

# The most the called workflow's jobs may use. Its reading job narrows this to actions: read and pull-requests: read;
# only the job that opens the decisions pull request gets contents: write, and the reply jobs (including /eip explain)
# get pull-requests: write only.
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
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-baseline-command.yml@0123456789abcdef0123456789abcdef01234567 # v1.5.0
    with:
      eip-ref: 0123456789abcdef0123456789abcdef01234567
      artifact-prefix: eip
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
| `decisions-path` | `.github/eip/baseline-decisions.json` | Path of the decisions file in the repository, relative to its root; a `.json` file, with no `..` |

and one optional secret, `eip-repo-token`, needed only when the caller's token cannot read EIP.

### Repository settings

- **Workflow permissions.** The workflow opens the decisions pull request with the run's token, so the repository (or its organisation) must allow GitHub Actions to create pull requests: Settings, Actions, General, "Allow GitHub Actions to create and approve pull requests".
- **Checks on the decisions pull request.** A pull request opened with the run's token does not start other workflows, so required checks do not run on it by themselves. A maintainer can close and reopen it, or push a commit to its branch, to start them.
- **Token.** The decisions pull request is opened with the run's own token; the reusable workflow takes no other token for it. Planned: an optional GitHub App or fine-grained token for opening the decisions pull request, so that its checks start by themselves.
- **Protect the file.** Add the decisions file to `CODEOWNERS`, for example under `.github/eip/`, so a decision needs a code owner's review.

## Who can run a command

The workflow acts on `/eip dismiss` and `/eip accept` only when all of these hold (`/eip explain` needs read access only; see [EIP commands](eip-commands.md#explain-who-and-when)):

- the comment is new (not an edit) and is on a pull request;
- the commenter is a user, not a bot or an app;
- the commenter's `permission` on the repository, read from the REST collaborators permission endpoint, is `write` or `admin` (the maintain role reports `write`); `role_name` is not read, and a pull request author from a fork without that permission is ignored;
- the comment is one line that matches `/eip dismiss <id> <reason>` or `/eip accept <id>` exactly;
- the pull request comes from a branch of this repository, not from a fork;
- the id is the v2 fingerprint of a finding in the `findings.json` artefact of a run on the pull request's current head commit.

The id check means something only for a pull request from a branch of this repository. On a fork pull request, the review run's artefacts come from a workflow run whose files the fork controls, so the fork could plant any fingerprint or rule name. A command on a fork pull request is therefore refused with the reply "Decisions cannot be recorded from a fork pull request; record it from a branch of this repository, or add the entry to the decisions file in a pull request." Even on a pull request of this repository, the artefact shows what that run reported, not what is in the code: the decisions pull request is the review step.

## Trust boundary

`issue_comment` runs in the base repository with its token and secrets, whoever wrote the pull request. The workflow therefore:

- never checks out, builds or runs anything from the pull request; the only checkout is the EIP scripts at the pinned `eip-ref`;
- reads the comment through an environment variable and parses it with a strict pattern; the reason keeps only letters, digits, spaces and plain punctuation (no `_`, `@`, `&`, backticks, `<`, `>`, `|`, `#`, `[`, `]`, `$` or `::`), `//` becomes `/ /`, every `www.` becomes `www .` and `GH-` before a digit becomes `GH -` so no link or issue reference forms, it is cut to 200 characters and reaches later steps through job outputs and environment variables only;
- refuses a pull request from a fork, and for a pull request of this repository lists the runs of its head commit from branches of this repository and reads only the v2 fingerprints and rule names from the findings artefact of those runs, each in its exact form, from a size-capped zip that must hold only `findings.json`;
- runs the checks in a job with `actions: read` and `pull-requests: read`; only the job that opens the decisions pull request has `contents: write` and `pull-requests: write`, and the reply jobs (the rejection reply and the `/eip explain` reply) have `pull-requests: write` only;
- changes the repository only through the contents API on a new branch named `eip-baseline/<decision>-<id>-<run>-<attempt>`, and opens a pull request from it; when writing the file or opening the pull request fails, it deletes that branch again;
- names the commenter in code spans, so no one is notified by the decisions pull request.

## Decisions file

The decisions file is JSON with one entry per finding id. A later decision on the same id replaces the earlier one, and the git history keeps both.

```json
{
  "schemaVersion": "1.0",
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
      "recordedAt": "2030-01-02T03:04:05Z"
    }
  ]
}
```

| Property | Type | Description |
|----------|------|-------------|
| `schemaVersion` | string | `1.0`; the workflow edits a file of major version 1 only |
| `kind` | string | Always `eip-baseline-decisions` |
| `decisions[].fingerprint` | string | The finding id (v2 fingerprint) |
| `decisions[].decision` | string | `dismissed` or `accepted` |
| `decisions[].reason` | string or null | The sanitised reason of a dismissal; null for an acceptance |
| `decisions[].rule` | string or null | The finding's rule as the findings artefact of a pull request of this repository reports it, when it is a plain rule name; it is what the run wrote, not checked against the code |
| `decisions[].decidedBy` | string | Login of the commenter |
| `decisions[].sourcePullRequest` | number | The pull request the comment was on |
| `decisions[].sourceHeadSha` | string | The pull request's head commit whose findings artefact held the id |
| `decisions[].recordedAt` | string | UTC time the decision was recorded, ISO 8601 |

Entries are sorted by `fingerprint`. Unknown properties are kept when the workflow edits the file.

## What the file does today

The file is the reviewed record of decisions: the dismiss and accept counts per rule, with reasons, for tuning the policy. The Review Host does not read it, and a dismissed finding still appears and still gates as before. To stop a finding from gating, use a [policy suppression](wiki/Policy-cookbook.md#suppressions-with-expiry) or the baseline with `gate.newFindingsOnly`.

**Planned:** the `publish-baseline` job adds the dismissed fingerprints of the decisions file on the default branch to the published `baseline.json`, so a dismissed finding is `existing` in later pull request runs.

## Verification

The script and the workflow structure are covered by offline tests (`test_eip_baseline_command.py`, `test_eip_explain_command.py` and `test_baseline_command_workflow.py`). The workflow has not run live yet; see [Verification status](verification-status.md).
