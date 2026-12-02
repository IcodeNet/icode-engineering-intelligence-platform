# Fork pull requests

A pull request from a fork runs with a read-only token and no secrets, so the review job cannot post the sticky comment, apply the risk label, upload SARIF or request reviewers. The review still runs, gates through its check and writes the job summary and the artefacts. The optional workflow `eip-publish-fork-comment.yml` adds the sticky comment for fork pull requests, from a second workflow that runs in the base repository.

`pull_request_target` is not supported: it would run the review with write access and secrets in the same job as the fork's code. The publisher keeps the two apart. The review runs unprivileged on the fork's code; the publisher has a minimal token and reads two files from the review run as text.

## What the publisher does

1. A `workflow_run` workflow in your repository starts when the EIP review workflow completes.
2. The job runs only when the triggering run was a `pull_request` run whose head repository is not your repository. A pull request from your own repository gets its comment from the review job, so nothing is posted twice.
3. It finds the pull request from the trusted event, not from the artefacts.
4. It downloads the `<artifact-prefix>-report` and `<artifact-prefix>-run-summary` artefacts of that run, reads `report.md` and `run-summary.json` from them in memory, escapes the report and posts or updates the one sticky comment.

It reports no check and never gates. The gate is the check of the review job.

## Caller template

Add this file next to your review workflow, for example `.github/workflows/eip-fork-comment.yml`. Replace `EIP_REF` as in the [workflow template](../workflow-template.yml): use the same pinned `EIP_REF` for `uses:` and `eip-ref`, and the same `artifact-prefix` as the review workflow.

```yaml
name: EIP Fork Comment

on:
  workflow_run:
    workflows: [EIP Review]   # the name: of your EIP review workflow
    types: [completed]

# Exactly these two permissions. No contents write, no checks, no secrets.
permissions:
  actions: read           # list and download the artefacts of the triggering run
  pull-requests: write    # the sticky comment

concurrency:
  group: eip-fork-comment-${{ github.event.workflow_run.head_repository.full_name }}-${{ github.event.workflow_run.head_branch }}

jobs:
  publish:
    name: EIP publish fork comment
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-publish-fork-comment.yml@EIP_REF
    with:
      eip-ref: EIP_REF
      artifact-prefix: eip
    # Only when EIP is private or in another organisation that this repository's token cannot read:
    # secrets:
    #   eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}
```

A `workflow_run` workflow runs from the default branch of your repository, so it takes effect after the file is merged there.

## Trust boundary

**What a fork author controls.** The fork's own workflow run: its caller workflow file (a pull request run uses the workflow file of the pull request), so the name of that workflow, the artefacts it uploads, their names and every byte inside them. A fork can upload a report that says anything, or an archive built to attack the reader.

**What the publisher takes from the event.** Only fields that GitHub sets on the `workflow_run` event: the run id, the event name, the head commit, the head repository id, name and owner. Nothing from an artefact selects the pull request, the repository, the comment or the author.

**What the publisher refuses.** Each refusal logs a warning, posts nothing and ends the run without failing it.

| Check | Refused when |
|-------|--------------|
| Event | The triggering run is not a `pull_request` run, or the head repository is this repository |
| Pull request | No open pull request of this repository has head commit equal to the run's head commit and a head repository with the run's head repository id, or more than one has (the lookup is `GET /repos/<owner>/<repo>/commits/<sha>/pulls`, and the open pull requests of the fork's head branch). A pull request whose head moved on is a stale run and is refused |
| Artefact | The name is not exactly `<artifact-prefix>-report` or `<artifact-prefix>-run-summary` for the triggering run and commit, it has expired, or its zip is larger than 2 MB (checked before the download and again after it) |
| Zip content | The zip holds anything other than the one expected file: another name, a second entry, a directory, a path separator or `..`, an absolute path, a symbolic link or other special file, an encrypted entry, or a file over the cap (512 KB for the report, 256 KB for the summary). Nothing is extracted to disk and there is no `unzip` |
| Existing comments | Only a comment written by `github-actions[bot]` that carries the sticky marker is updated. A comment of a person or another app that copies the marker is ignored |

**What the publisher does to the report.** The text is shown as data, never as markup:

- control, bidirectional and zero-width characters are removed;
- every `<` becomes `&lt;`, so no tag, HTML comment or script survives, and the sticky marker cannot be spoofed or split;
- every `@name` and every entity form of `@` gets a zero-width space after the `@`, so nobody is notified;
- Markdown images are broken, so the fork cannot make GitHub load an image;
- the text is cut to fit the comment limit, and an open code fence is closed.

`run-summary.json` supplies one line only, the gate result, from `GatePassed` (a boolean), `ActiveFindings` (an integer from 0 to 1,000,000) and `PrRiskMetrics.RiskTier` (`Low`, `Medium` or `High`). A value of another type or outside the list is dropped, and no text of the file is copied into the comment.

**What the publisher does not do.**

- It does not check out or run anything from the fork, does not run the Review Host and does not read any other artefact.
- It does not decide a gate or report a check.
- It cannot prove that the report is true. The fork's own workflow produced it, so a fork author can make it say "passed". The comment says so, and the required EIP check, which runs the review from the policy on the base commit, is the gate. Treat the comment as a convenience for reviewers, not as evidence.
- It does not delete comments.

## Limits

- The comment appears after the review run completes, as the `workflow_run` workflow starts later than the review.
- A fork that renames or edits its review workflow so that it no longer matches `workflows:` gets no comment.
- Bare URLs and Markdown links in the report stay clickable, as in every EIP comment.

## Verification

The publisher script, the pull request lookup, the sanitiser and the workflow structure are covered by CI tests with a stand-in for the GitHub API. The workflow has not run against a real fork pull request: see [Verification status](../verification-status.md).
