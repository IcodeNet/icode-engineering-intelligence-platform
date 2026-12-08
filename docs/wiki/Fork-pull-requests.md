# Fork pull requests

A pull request from a fork runs with a read-only token and no secrets, so the review job cannot post the sticky comment, apply the risk label, upload SARIF or request reviewers. The review still runs, gates through its check and writes the job summary and the artefacts. The optional workflow `eip-publish-fork-comment.yml` adds the sticky comment for fork pull requests, from a second workflow that runs in the base repository.

`pull_request_target` is not supported: it would run the review with write access and secrets in the same job as the fork's code. The publisher keeps the two apart. The review runs unprivileged on the fork's code; the publisher has a minimal token and reads two files from the review run as text.

## What the publisher does

1. A `workflow_run` workflow in your repository starts when the EIP review workflow completes.
2. The job runs only when the triggering run was a `pull_request` run whose head repository is not your repository. A pull request from your own repository gets its comment from the review job, so nothing is posted twice.
3. It finds the pull request from the trusted event, not from the artefacts.
4. It downloads the `<artifact-prefix>-report` and `<artifact-prefix>-run-summary` artefacts of that run, reads `report.md` and `run-summary.json` from them in memory, escapes the report and posts or updates the one sticky comment.

It reports no check and never gates.

## Checks that read GitHub during the review

The [linked issue state](Policy-cookbook.md#linked-issue-state) check (`prHygiene.linkedIssue`) reads the issues a pull request closes through the GitHub REST API. The read-only token of a fork pull request can read the issues of the base repository, so the check runs unchanged on a fork pull request. A fork pull request gets no secrets, so the optional `issues-token` secret does not reach it: an issue in another private repository is listed under Analysis limits as `no-access` (the token may not read it) instead of being checked, and the row of the Pre-merge checks table shows `not run` when no other problem was found ([Why does the linked issue check say not run?](Troubleshooting.md#why-does-the-linked-issue-check-say-not-run)).

The [one-pull-request override](Policy-cookbook.md#override-a-check-for-one-pull-request) (`prHygiene.overrides`, `/eip override`) never applies to a fork pull request. The run reads the comments with the read-only token, but it refuses every override of a pull request whose head branch is in another repository, with the code `fork`, so a check that blocks a fork pull request keeps blocking until the contributor fixes it or a maintainer deals with it in the repository itself. This is on purpose: the code of a fork pull request is not code that the repository's people wrote, so no comment may lower the bar for it.

## Per-check check runs

The opt-in workflow `eip-check-runs.yml` makes one check run per [pre-merge check](Policy-cookbook.md#pre-merge-checks) ([the details](../cross-repo-consumption.md#one-check-run-per-pre-merge-check-eip-check-runsyml)). Making a check run needs `checks: write`, which a fork pull request's read-only token does not have, and EIP does not use `pull_request_target` to get it. So for a fork pull request:

- the job does not run, and no check run is made (a Dependabot pull request is the same: its token is read-only, the job ends with a warning and no check run is made);
- the review's own check, **EIP deterministic review**, still runs and still gates;
- a ruleset that requires a per-check check run such as **EIP pre-merge: PR title** would wait for ever on a fork pull request. In a repository that takes fork pull requests, require the EIP check and do not require a per-check one.

A `workflow_run` workflow, like the fork comment publisher, could make them for forks, but it runs after the review ends and would have to trust files that the fork's own run uploaded, so it is not built. It stays a later option.

## Caller template

Add this file next to your review workflow, for example `.github/workflows/eip-fork-comment.yml`. Pin the full commit SHA of an EIP release tag, with the version in a comment, for both `uses:` and `eip-ref`, and use the same `artifact-prefix` as the review workflow. When the review workflow sets `comment-key`, set the same `comment-key` here, so the fork comment carries the review's marker. The script checks that `eip-ref` is a 40-character SHA or a release tag that starts with `v` and a digit. The checkout has already fetched the ref by then, so this is a consistency check on a trusted caller input, not a guard.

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
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-publish-fork-comment.yml@0123456789abcdef0123456789abcdef01234567 # v1.10.0
    with:
      eip-ref: 0123456789abcdef0123456789abcdef01234567
      artifact-prefix: eip
      # Only when the review workflow sets comment-key (the name of its sticky comment): the same key.
      # comment-key: <key>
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
| Existing comments | Only a comment written by `github-actions[bot]` that starts with the sticky marker of this review is updated: `<!-- REVIEW_HOST_REPORT -->`, or `<!-- REVIEW_HOST_REPORT:<key> -->` with `comment-key`. A comment of a person or another app that copies the marker is ignored |

**What the publisher does to the report.** It neutralises the active parts and leaves the rest as it is:

- control, bidirectional, zero-width, variation-selector and tag characters are removed;
- every `<` becomes `&lt;` (the `<details>` and `<summary>` lines of the report writer become plain text), so no tag, HTML comment or script survives, and the sticky marker cannot be spoofed or split;
- every `&` that does not start `&amp;`, `&lt;` or `&gt;` is escaped, so a character reference cannot spell out a mention, and every `@name` gets a zero-width space after the `@`, so nobody is notified;
- Markdown images are broken, so the fork cannot make GitHub load an image;
- the text is cut to fit the comment limit and an open code fence is closed;
- every line sits in one block quote below the trusted header, so the fork's text cannot imitate the header.

Not neutralised: headings, bold, tables, task lists, alerts and links render as written, and issue references (`#123`, `owner/repo#1`) still link. Treat a link in the comment as you treat a link in any comment from the pull request's author.

`run-summary.json` supplies one line only, the gate result as the run reported it, from `GatePassed` (a boolean), `ActiveFindings` (an integer from 0 to 1,000,000) and `PrRiskMetrics.RiskTier` (`Low`, `Medium` or `High`). A value of another type or outside the list is dropped, and no text of the file is copied into the comment. The line says it is reported by the run and not verified.

**What the publisher does not do.**

- It does not check out or run anything from the fork, does not run the Review Host and does not read any other artefact.
- It does not decide a gate or report a check.
- It cannot prove that the report is true. The fork's own workflow produced it, so its author can make it say "passed", and the comment says so.
- It does not delete comments.

## The required check and the fork's workflow file

A pull request run uses the caller workflow file of the pull request, so a fork can change the job that produces the EIP check: a body of `exit 0` under the same job name turns a required status check green. The comment is therefore no stronger than that check, and the check is trustworthy only when the caller workflow is protected:

- `CODEOWNERS` with required code owner review on `.github/workflows/` and `.github/eip/`, or an organisation ruleset with required workflows.

This holds for every pull request, not only for forks; see [Caution: a pull request can change the caller workflow](Adoption-2-Enforce.md#caution-a-pull-request-can-change-the-caller-workflow) and [How the reusable workflow stays safe across repositories](../cross-repo-consumption.md#4-how-the-reusable-workflow-stays-safe-across-repositories). The fork's workflow can also use the name that `workflows:` lists to start the publisher with artefacts of its choosing, which is why the publisher trusts nothing in them.

## Limits

- The comment appears after the review run completes, as the `workflow_run` workflow starts later than the review.
- A fork that renames or edits its review workflow so that it no longer matches `workflows:` gets no comment.
- Bare URLs and Markdown links in the report stay clickable, as in every EIP comment.
- The sanitiser shows `<` and `&` inside the "Prompt for AI agents" code block as `&lt;` and `&amp;`, because a code block shows character references literally; `report.md` is unaffected.
- A long Findings list is cut at a whole finding so the comment stays under 60,000 characters, and one line says how many findings are in the `report.md` artefact, `results.sarif` and Code Scanning.
- After a re-run of the review run, the artefact listing can hold more than one artefact of the same name. The publisher refuses that and posts nothing. This path has not been checked live.

## Verification

The publisher script, the pull request lookup, the sanitiser and the workflow structure are covered by CI tests with a stand-in for the GitHub API. The workflow has not run against a real fork pull request: see [Verification status](../verification-status.md).
