# Cross-repo EIP consumption guide

This guide explains how any company's GitHub repository consumes the iCode Engineering Intelligence Platform (EIP) reusable workflow, and what to configure when the repository and EIP live in different organisations.

**First setup:** [Quickstart](quickstart.md). **Copy-paste workflow:** [workflow-template.yml](workflow-template.yml). This page is the reference for access, inputs, secrets and tokens.

The callee workflow is `IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml`. Examples use the invented repository `acme-co/acme-orders-web`.

---

## 1) Access and trust

| Situation | What to do |
|-----------|------------|
| EIP repo is public | Nothing in the EIP repo. The consumer organisation's Actions policy must allow reusable workflows from public repositories. |
| EIP repo is private, consumer in the same organisation | EIP repo owner: **Settings → Actions → General → Access** → allow repositories in the organisation. |
| EIP repo is private, consumer in another organisation of the same enterprise account | EIP repo owner: allow access from repositories in the enterprise. |
| EIP repo is private, consumer in an unrelated organisation | Use a fork or mirror of EIP that the consumer organisation controls, call its workflow by its own `uses:` path and name it in `eip-repository` (see [Mirrors and forks](#mirrors-and-forks)), or ask the owner to grant access. |
| Consumer organisation restricts actions | Add the EIP workflow, pinned to a tag or SHA, to the allow list. |

**PR comments:** EIP posts a sticky PR comment. If it does not appear, enable **Allow GitHub Actions to create and approve pull requests** under **Actions → General → Workflow permissions** in the consumer organisation or repository.

### Mirrors and forks

By default the review workflow and the action take EIP from the upstream repository: the checkout for `eip-ref`, the release download for `eip-version` and the build provenance check all name it. Two inputs change that.

| Input | Default | Effect |
|-------|---------|--------|
| `eip-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Repository (`owner/name`) that the workflow checks out for `eip-ref` and downloads the prebuilt Review Host from for `eip-version`. Use a mirror or a fork. The value is checked against `owner/name` before any checkout and reaches the scripts through the environment only. It is read with the run's token or the `eip-repo-token` secret. With a value other than the upstream repository, `eip-ref` must be a full 40-character lower-case commit SHA (the upstream repository keeps accepting a tag or branch). It does not change who must have signed the release. |
| `eip-signer-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Repository whose `.github/workflows/release.yml` must have built and attested the prebuilt Review Host. It is passed to `gh attestation verify` as `--repo` and as the repository of `--signer-workflow`. Used only with `eip-version`. It never defaults to `eip-repository`, so on the prebuilt binary path a mirror or fork that does not name its signer fails verification instead of vouching for itself. |

**Trust.** In the reusable workflow, `eip-repository` together with `eip-ref` chooses the code that runs with the job's token and secrets: the scripts (including the script that verifies the download), the comment and policy code and the default policy come from that checkout, and a source build runs it. Treat the pair like the `uses:` pin and name only a repository you control and have reviewed; full trust applies whatever `eip-signer-repository` says, because the signer check covers the prebuilt binary only. In the composite action the scripts come from the ref that `uses:` pins, so there the signer check does guard the binary that `eip-repository` supplies.

**The caller workflow decides these inputs.** A pull request from the same repository can edit its own caller workflow and set `eip-repository`, `eip-signer-repository` and `eip-ref`, and so run a binary or scripts of its choosing in its own run, with that run's token. That is what such a pull request can already do by adding a step or a job, so it is not a new capability, and a pull request from a fork gets a read-only token. Protect the caller workflow as described in [Adoption 2: Enforce](wiki/Adoption-2-Enforce.md) and in the caller workflow change notice.

Build provenance is always verified for a prebuilt binary. No input turns it off. Which attestations hold depends on who built the release you download:

| Situation | `eip-repository` | `eip-signer-repository` | What is verified |
|-----------|------------------|-------------------------|------------------|
| Upstream (default) | default | default | The archive was built by the upstream release workflow, from the release tag, at the tag's commit, on a GitHub-hosted runner. |
| (a) A mirror that copies the upstream release assets and git history unmodified | the mirror | default (upstream) | The checksum comes from the mirror's copy of the asset. The attestation is the upstream one, looked up for the archive's digest, so it still proves that the upstream release workflow built these bytes. The mirror needs no attestations of its own. The token that does the lookup (`eip-repo-token` or the run's token) must be able to read the attestations of the upstream repository; a fine-grained token scoped to the mirror alone is not confirmed to do that. The tag in the mirror must point at the upstream tag's commit, because the attestation is bound to that commit. |
| (b) A fork that builds and attests its own releases with its own `release.yml` | the fork | the fork | The archive was built by the fork's release workflow. The check proves that the fork built it, not that the fork's code equals upstream's: the fork is the trust anchor. |
| A mirror of the source only, without release assets | the mirror | not used | Build from source: leave `eip-version` empty and set `eip-ref`. No attestation applies, so the commit is the trust: pin `eip-ref` to a full 40-character SHA that you have reviewed. |

Rules that hold in every case:

- With `eip-version` set, `eip-ref` must be the commit that the tag points at in `eip-repository`; the workflow fetches the tag there and compares.
- The attestation lookup runs against the server that `gh` is pointed at. On GitHub.com that is GitHub.com, which serves the upstream attestations for case (a). On another server the lookup goes to that server; see [GitHub Enterprise Server](wiki/GitHub-Enterprise-Server.md).
- The download step pins `EIP_VERIFY_ATTESTATION` to `true` and `EIP_LOCAL_ASSET_DIR` to empty in its own environment, so a variable of the caller's job or of an earlier step cannot switch verification off.
- A failed verification stops the run before the archive is extracted. The error names the signer repository that was required.
- The other reusable workflows (`eip-record-pr-outcome.yml`, `eip-trend-report.yml`, `eip-delivery-metrics.yml`, `eip-findings-to-workitems.yml` and `eip-publish-fork-comment.yml`) check out the upstream repository for their scripts and take no `eip-repository` input. A mirror or fork that uses them names its own repository in the `repository:` of that checkout in its copy of the workflow. `tools/rollout/onboard.sh` names the upstream repository as a constant, so that a rollout cannot be redirected by an argument or the environment.

Caller example for a fork that builds its own releases:

```yaml
jobs:
  eip:
    uses: acme-co/eip-fork/.github/workflows/eip-pr-review.yml@0123456789abcdef0123456789abcdef01234567 # v1.11.0
    with:
      eip-repository: acme-co/eip-fork
      eip-signer-repository: acme-co/eip-fork
      eip-ref: 0123456789abcdef0123456789abcdef01234567
      eip-version: v1.11.0
    secrets:
      eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}
```

---

## 2) Prerequisites

- Actions enabled in the consumer repository.
- Caller workflow permissions. A called workflow gets at most the permissions its caller grants, so the caller grants all four:

  | Permission | Why EIP needs it |
  |------------|------------------|
  | `contents: read` | Check out the PR merge ref. |
  | `pull-requests: write` | Post the sticky PR comment and, when `request-reviewers` is on, request reviewers. |
  | `issues: write` | Create and apply the `eip-risk-*` label; GitHub manages PR labels through the issues API. It includes `issues: read`, which the [linked issue state](wiki/Policy-cookbook.md#linked-issue-state) check uses to read the issues a pull request closes, so that check needs no further permission. |
  | `security-events: write` | Upload `results.sarif` to Code Scanning. The upload step continues on error when Code Scanning is off for the repository. |

---

## 3) Caller workflow example

The caller workflow is `.github/workflows/eip-review.yml` in the consumer repository. [Quickstart step 2](quickstart.md#2-add-the-caller-workflow-two-minutes) shows the smallest working file and [workflow-template.yml](workflow-template.yml) is the complete copy-paste version, with the `concurrency` group, the optional `merge_group` trigger and the optional secrets. A repository whose token cannot read EIP (private, or another organisation) passes `eip-repo-token` under `secrets:` ([Cross-organisation token](#5-cross-organisation-token)).

**Ref:** use the same ref in `uses: ...@<ref>` and `eip-ref:`. Pin the full 40-character commit SHA of a release tag and keep the tag name in a comment. A branch picks up new EIP commits on the next run; a tag or SHA needs the caller to update it. Prefer the commit SHA in production; [Quickstart](quickstart.md#1-pin-the-eip-release-two-minutes) shows how to resolve a tag to its commit SHA.

### Pin a release and run the prebuilt binary

Each EIP release carries a self-contained single-file Review Host for linux-x64 and for linux-arm64:

| Release asset | Contents |
|---------------|----------|
| `eip-review-host-linux-x64.tar.gz` | One entry, the `ReviewHost` executable for x64. |
| `eip-review-host-linux-x64.tar.gz.sha256` | SHA-256 of the archive. |
| `eip-review-host-linux-arm64.tar.gz` | One entry, the `ReviewHost` executable for arm64. |
| `eip-review-host-linux-arm64.tar.gz.sha256` | SHA-256 of the archive. |

The download takes the asset of the runner's architecture (`RUNNER_ARCH`: `X64` takes `linux-x64`, `ARM64` takes `linux-arm64`), so the caller sets nothing for it. A release that carries no `linux-arm64` asset fails on an arm64 runner with a message that suggests a build from source: leave `eip-version` empty and set `eip-ref`.

The release workflow (`release.yml`) runs when a version tag is created (the cut release workflow creates it after the owner's approval), for example `v1.11.0`. It builds the assets from that tag, records a build provenance attestation, creates the release as a draft with the assets attached, and then publishes it. Releases in this repository are immutable once published, so assets are attached before publishing and a published release's assets and tag cannot change. The workflow fails unless it runs from the version tag, and it fails if the release for that tag is already published: a new binary needs a new version tag. A manual run for a tag whose release is not yet published is `gh workflow run release.yml --ref <tag> -f tag=<tag>`. A tag with a suffix (`v1.11.0-rc.1`) is published as a pre-release. The owner steps and the checks that run before a tag are in [releasing.md](releasing.md).
To use the binary, set `eip-version` to the release tag and pin `eip-ref` and `uses:` to the full 40-character commit SHA of that tag (add the tag as a comment):

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.11.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.11.0
```

With `eip-ref` set to the tag name, a moved tag moves the scripts and the binary together and the tag check still passes. With the commit SHA, a moved tag fails the check.

- **Detection.** The binary is used only when `eip-version` is set. With `eip-version` empty, the workflow builds the Review Host from `eip-ref`, which is also what the repository's self-test runs.
- **Source builds.** The build from `eip-ref` restores in locked mode (`-p:RestoreLockedMode=true`) against the `packages.lock.json` files of that commit, so it resolves the packages that the release build resolves.
- **Same commit.** The workflow fetches the `eip-version` tag and fails unless it points at the commit that `eip-ref` checked out, so the scripts and the binary are one version.
- **Fail closed.** The download uses `gh release download`. The archive's SHA-256 must match the `.sha256` asset, the archive must hold exactly one entry named `ReviewHost`, and `gh attestation verify` must confirm that `release.yml` of the EIP repository produced it, run from `refs/tags/<eip-version>`, at the tag's commit, on a GitHub-hosted runner. The entry must be a regular file. A mismatch, a missing asset or a runner whose `gh` has no attestation command fails the job before anything runs.
- **What stays the same.** Policy resolution, the base-commit policy and CODEOWNERS handling, artefacts, the PR comment and SARIF upload are identical on both paths. The repository default policy and the comment scripts still come from the `eip-ref` checkout.
- **Private EIP.** The download uses `eip-repo-token` when it is set, otherwise the run's own token.

### Checkout depth and cost limits

| Input | Default | Effect |
|-------|---------|--------|
| `fetch-depth` | `0` | Commits of history that the checkout of the pull request merge ref fetches. `0` is the full history; `1` or more is a shallow checkout. |

- **What reads history.** Hotspot churn counts the commits that touched each changed file in the last 90 days with one `git log` pass. No other check reads history: the diff needs only the base and head commits of the pull request, and a baseline comes from an artefact.
- **Shallow checkout.** The workflow validates `fetch-depth` as a non-negative whole number. It then fetches the base and head commits, one commit deep, only when the checkout does not hold them, so a shallow checkout never pulls the history of either side. The checkout keeps no credential, so the fetch sends the job token (`github.token`), masked and scoped to that one git command. The token needs read access to the repository's contents, which the default `contents: read` gives, including on a private repository; a commit that cannot be fetched stops the run with an error that names the commit, and `fetch-depth: 0` avoids the fetch. Hotspot churn then counts only the history that is there, and its summary says `The checkout is shallow, so churn counts cover only the history that was fetched.` A shallow checkout gives lower churn counts, so fewer hotspot findings (Info). The [related pull requests](wiki/Policy-cookbook.md#related-pull-requests) list reads the history too, so a shallow checkout leaves it out and records a `Report.RelatedPullRequests` analysis limit. `fetch-depth: 1` is the fastest checkout on a large repository; keep `0` for the full 90-day window.
- **Your own checkout step.** A caller that uses the composite action chooses the depth in its own checkout step; the policy step fetches a missing base or head commit one commit deep with the run's token when that checkout is shallow, and fails with an error when it cannot. The `fetch-depth` input applies to the reusable workflow's checkout.
- **Cost limits.** The two PR risk dimensions that scale with the repository are bounded. Hotspot churn runs one `git log` pass limited to 20,000 commits and 20 seconds; when git is still running at the limit it is stopped and the dimension reports `skipped (timeout)`. Blast radius reads at most 20,000 source files and stops after 10 seconds; its summary then says that the count is a lower bound. `prRisk.timeBudgetSeconds` (default 25, which keeps the run under the 30 seconds of `gate.pluginTimeoutSeconds`; `0` for no budget) bounds the whole PR risk run: when it is used up, a dimension that has not run yet reports `skipped (time budget)`. A skipped dimension raises an Info finding, `PrRisk-DimensionSkipped`, that names it and the reason, so the skip shows in the comment and in the SARIF file. The risk score counts a skipped dimension at its own weight as unknown (the larger of 0.5 and the average of the other dimensions), so a skip does not lower the score and the `PrRisk-RiskScore` finding is kept for a risky pull request.

### Artefact retention

| Input | Default | Effect |
|-------|---------|--------|
| `artifact-retention-days` | `14` | Days GitHub keeps the seven review artefacts (`-findings`, `-report`, `-routing`, `-run-summary`, `-dashboard-record`, `-sarif`, `-setup-status`), an integer from 1 to 90. The first step of the review job fails the run for any other value. The published baseline has its own retention input (section 10). |

- **Trend report.** The [trend report](wiki/Trend-report.md#retention) reads a 28-day window by default and can use only the runs whose artefacts still exist. A repository that runs it needs `artifact-retention-days` of 28 or more; 30 is recommended. With the default of 14 the report covers about the last 14 days.
- **Cost.** Retained artefacts count against the repository's artefact storage. The review artefacts are small (usually under a megabyte per run), so a longer retention costs storage in proportion to the number of runs per day times the days kept; on a busy repository with a storage quota, raise it only as far as the trend window needs. A repository or organisation retention cap, if set, overrides a longer value.

### Merge queue

A repository whose ruleset or branch protection requires the EIP check and uses a merge queue needs the caller workflow to listen for `merge_group` events. The queue starts a `merge_group` run for each group and waits for the required check on it; a caller that triggers on `pull_request` only never reports that check, so the queue waits.

```yaml
on:
  pull_request:
    types: [opened, synchronize, reopened, ready_for_review]
  merge_group:
    types: [checks_requested]
```

- **What runs.** The reusable workflow reviews the merge group: it checks out `github.event.merge_group.head_sha`, diffs `github.event.merge_group.base_sha` against it, and reads the policy from that base commit (`policy-source: base`). The deterministic checks gate in the queue as they do on the pull request, with the same `advisory-only` and policy rules. AI review does not run in the queue: the AI provider secrets are not passed to the host on a merge group, so the AI plugin reports its key-not-set note. AI never gates, so the gate is the same.
- **What is skipped.** A merge group has no pull request, so the sticky comment, the risk label, reviewer requests, fix suggestions and the Code Scanning upload are skipped. The report goes to the job summary and the artefacts, which carry the same names as for a pull request. A structure test asserts that every step that reads the pull request context is guarded.
- **Required-check name.** The check is named after the caller's job and the called job (for example `eip / EIP deterministic review`). Pull request and merge group runs report the same name, so the one required check covers both. Keep the caller's job name unchanged between the two events.
- **Concurrency.** A caller `concurrency` group built from `github.head_ref || github.ref` gives each merge group its own group, because the queue ref is unique per group.
- **Secrets and the workflow file.** A `merge_group` run executes in the base repository with the caller's repository secrets, unlike a `pull_request` run from a fork. The caller workflow file comes from the queued commit, so protect `.github/workflows/` and `.github/eip/` with `CODEOWNERS` and a review before a pull request is queued, as for `pull_request`. Only reviewed pull requests, including those from forks, should enter the queue. The AI provider keys are withheld in the queue, which keeps queued code away from a provider; `azure-storage-connection-string` and `baseline-token` are still passed when the caller sets them. The Review Host is built from `eip-ref` outside the workspace, so no workspace code runs.
- **Policy in a queue.** The `base_sha` of a merge group is its parent commit. For a group queued behind another group it is that group's head, so a policy edit from an earlier queued pull request applies to the groups behind it.
- **Coverage.** Covered by structure tests; no live merge queue run is part of CI.

### Fork pull requests

A pull request from a fork has a read-only token, so the review job skips the comment, label, SARIF upload and reviewer steps. To post the sticky comment for fork pull requests, add a second caller workflow that triggers on `workflow_run` and calls `eip-publish-fork-comment.yml`.

| Input or secret | Default | Effect |
|-----------------|---------|--------|
| `eip-ref` | none (required) | EIP ref that supplies the publisher script; use the pin of the review workflow |
| `artifact-prefix` | `eip` | The `artifact-prefix` of the review workflow: the report and run summary are read from `<prefix>-report` and `<prefix>-run-summary` |
| `comment-key` | empty | The `comment-key` of the review workflow, so the fork comment carries the same marker and updates only that review's comment (see [Two reviews on one pull request](#two-reviews-on-one-pull-request)) |
| `eip-repo-token` (secret) | none | Read access to a private EIP repository, as for the review workflow |

- **Permissions.** The caller grants `actions: read` and `pull-requests: write` and nothing else; the called workflow requests the same two. There is no contents write, no checks and no secret.
- **Trust boundary.** The artefacts of a fork run are attacker-controlled. The publisher reads only `report.md` and `run-summary.json`, in memory, under size caps; takes the pull request from the trusted event and the API, never from an artefact; neutralises HTML, mentions and images in the report and quotes it under a fixed header; and updates only a marker comment of `github-actions[bot]`. It never gates, and its text is no stronger than the required check, which a fork can change unless the caller workflow is protected (see section 4). `pull_request_target` is not supported.
- **Template and details.** See [Fork pull requests](wiki/Fork-pull-requests.md) for the caller template, what a fork author controls and what the publisher refuses.

### Self-hosted runners

| Input | Default | Effect |
|-------|---------|--------|
| `runs-on` | `ubuntu-latest` | Runner of the review job and the baseline job: one label, or a JSON array of labels as a string, for example `'["self-hosted","linux","x64"]'`. |

```yaml
jobs:
  eip:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<ref>
    with:
      eip-ref: <ref>
      runs-on: '["self-hosted","linux","x64"]'
```

- **How the value is read.** A value that starts with `[` is parsed as a JSON array of labels; any other value is one label. A string that starts with `[` and is not valid JSON fails the job when it starts, and so does `'[]'`, because an empty array is not a runner.
- **Runner requirements.** Linux runners only: the first steps of each job log the runner and fail the job on any other operating system. With `eip-version` the prebuilt Review Host is a linux-x64 or a linux-arm64 binary, chosen by the runner's architecture, so the runner must also be x64 or arm64 (a self-hosted arm64 runner uses the prebuilt binary, for example `runs-on: '["self-hosted","linux","arm64"]'`; the GitHub-hosted arm64 label is `ubuntu-24.04-arm`). Without `eip-version` the Review Host is built from `eip-ref`, so `actions/setup-dotnet` must be able to install .NET 10 on the runner, which needs access to its download host. The runner needs `bash`, `git`, `jq`, `python3`, `tar` and `curl`, and `eip-version` also needs the GitHub CLI (`gh`). The pinned `actions/checkout` runs on Node.js 24, the JavaScript runtime of GitHub Actions, so the runner must be Actions Runner [v2.327.1](https://github.com/actions/runner/releases/tag/v2.327.1) or later.
- **Why use it.** A self-hosted runner can reach a model server on the same machine, for example Ollama (see [Ollama](ai-providers.md#ollama-local-models)), so the redacted diff stays on that machine.
- **Security.** GitHub advises against self-hosted runners for public repositories, because a pull request from a fork can run code on the runner. The review job checks the pull request out as data and runs only the Review Host that it builds or downloads from `eip-ref` outside the workspace, but the runner itself still takes the job. On a self-hosted runner the job holds the `GITHUB_TOKEN` and, when set, the AI keys (pull request runs only), `baseline-token`, the storage connection string, `azure-devops-pat` and `issues-token`, so a compromised runner exposes them. A persistent runner keeps files, caches and processes between jobs, so one run can influence the next. Use ephemeral runners (a fresh machine or container for each job) that are dedicated to the repository, in a runner group that only trusted repositories can use, with no credentials on the machine beyond the job. Prefer self-hosted runners for private repositories.
- **Coverage.** Covered by structure tests of the input and the expression; no run on a self-hosted runner is part of CI ([Verification status](verification-status.md)).
- **Runner version for the other actions.** The pinned `actions/setup-dotnet`, `actions/upload-artifact`, `actions/download-artifact` and `actions/github-script` also run on Node.js 24, the JavaScript runtime of GitHub Actions, so a self-hosted runner must be Actions Runner [v2.327.1](https://github.com/actions/runner/releases/tag/v2.327.1) or later.

### Two reviews on one pull request

Each review keeps one sticky comment, which it finds again by a hidden marker (an HTML comment that GitHub does not show) on the comment's first line. Two callers of the workflow on the same pull request, for example a gating review and an advisory review with another policy, would find the same comment and replace each other's report on every run. Give each caller its own `comment-key` and each keeps its own comment.

| Input | Default | Effect |
|-------|---------|--------|
| `comment-key` | empty | Names this review in the marker. Empty: `<!-- REVIEW_HOST_REPORT -->`, the marker of every earlier release, so an existing comment is found and updated after an upgrade. A key: `<!-- REVIEW_HOST_REPORT:<key> -->`. Letters, digits and `-`, at most 40 characters; any other value fails the run early. Needs `engine: reviewhost`. |
| `sarif-category` | `eip-review` | Code Scanning category of the SARIF upload (SARIF is the results file format that Code Scanning reads; the upload shows the findings as annotations on the diff). Code Scanning keeps one analysis per category and commit, so two reviews in one category replace each other's annotations. Letters, digits, `.`, `_`, `-` and `/`, at most 100 characters; any other value fails the run early. An input of the reusable workflow only; the composite action uploads nothing, and the upload step in [Use as a step](#13-use-as-a-step) shows `eip-review`, which the caller can change. |
| `risk-label` | `true` | `false` skips the `eip-risk-*` label. A pull request carries one such label, so set `false` on the review whose risk tier should not decide it. |
| `post-comment` | `true` | `false` posts no comment for this review: the report goes to the job summary and to the `<artifact-prefix>-comment` artefact (`pr-comment.md`), and an earlier comment with this review's marker is deleted. Set it on a second review whose report people do not need on the pull request, so the pull request keeps one EIP comment. Comments of other reviews and of people are never touched. Needs `engine: reviewhost`. |

```yaml
jobs:
  eip:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<ref>
    with:
      eip-ref: <ref>
  eip-advisory:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<ref>
    with:
      eip-ref: <ref>
      policy-path: .github/eip/advisory-policy.yml
      artifact-prefix: eip-advisory
      comment-key: advisory
      sarif-category: eip-advisory
      risk-label: false
```

- **What each review finds.** A review updates or deletes only comments that `github-actions[bot]` wrote and whose first line is its own marker. A review with no key also takes over a bot comment of the oldest layout, which carries the title "EIP Review Report" and no marker at all. No marker is a prefix of another, so two reviews with different keys never touch each other's comment, and a person's comment that quotes a marker is left alone.
- **Next to EIP 1.7.0 or earlier.** Those releases take any bot comment that contains "EIP Review Report" for their own. They also take any comment that contains the default marker. A keyed comment therefore contains neither: its report title reads `# EIP review (<key>)`, any other occurrence reads "EIP review report", and a marker after the first line (for example in a file name) is written `&lt;!-- REVIEW_HOST_REPORT`. A review of an older release, which has no key, then leaves the keyed comment alone.
- **Changing the key.** A review that changes its key starts a new comment and leaves the comment with the old marker in place; delete that one by hand.
- **Keep the rest apart too.** Give each caller its own `artifact-prefix`, so the artefacts of the two runs keep their names, and set the same key on the [fork comment publisher](#fork-pull-requests) of each review. Give each its own `sarif-category`, so each keeps its Code Scanning annotations, and set `risk-label: false` on all but one, so one review decides the label; with the defaults, the review that finishes last sets both.

---

### Run the review again (`/eip recheck`)

A rerun of a review run (the opt-in [`/eip recheck`](eip-commands.md#run-the-review-again-with-eip-recheck) command, or "Re-run all jobs" in the Actions tab) starts again from the pull request event of the first attempt, whose title and description are the old ones. The reusable workflow has a step, "Read the current title and description on a rerun", that runs from the second attempt on, for pull request runs with `eip-ref` set: it reads `GET /repos/<org>/<repo>/pulls/<n>` with the run's own token and writes the title (cut to 1,024 characters; GitHub allows 256, so the cut never changes a real title and only bounds a bad answer) and the first 8,192 characters of the description (the same cut the Review Host step applies to the event's description, to keep the environment variable small) to two files under `runner.temp`, outside the checkout. The Review Host step reads the files into its own `EIP_PR_TITLE` and `EIP_PR_BODY` variables. The text is untrusted, so it never reaches a command line, `$GITHUB_ENV` or `$GITHUB_OUTPUT`. If the pull request cannot be read, or its head commit is no longer the commit of the run, the run keeps the text of the original event and says so in an annotation.

- **Permissions.** None added: the step needs `pull-requests: read`, which the workflow's `pull-requests: write` includes.
- **The composite action** does not have the step, so a rerun of a job that uses it reviews the title and description of the first attempt.
- **The caller of `/eip recheck`** is a separate workflow, [recheck-command-template.yml](recheck-command-template.yml), because it needs `actions: write`; the review workflow's own permissions are unchanged.

### One check run per pre-merge check (`eip-check-runs.yml`)

A **check run** is one entry in the list of checks of a pull request, with its own name, result and summary. EIP normally shows one: **EIP deterministic review**. The opt-in workflow `eip-check-runs.yml` adds one more per [pre-merge check](wiki/Policy-cookbook.md#pre-merge-checks), named **EIP pre-merge: PR title**, **EIP pre-merge: PR description**, **EIP pre-merge: Linked work item**, **EIP pre-merge: Linked issue state**, **EIP pre-merge: Changes in scope** and **EIP pre-merge: Docstring coverage**, so that a ruleset can require just one of them ([Require a single pre-merge check](wiki/Adoption-2-Enforce.md#require-a-single-pre-merge-check)). The docstring coverage check counts how many of the functions that the pull request changes have a doc comment (a docstring: the comment that documents a public function or type). The workflow makes check runs only for the six checks it names; it skips any other entry of the record and says so in a notice in the job log. Docstring coverage is off by default, so with `report.checkRuns.enabled: true` and `prHygiene.docstrings` off, every pull request shows **EIP pre-merge: Docstring coverage** with the conclusion skipped, as for any other check that is off.

It is on only when you do **both** of these. Without both, nothing changes: no check run is made and no caller needs a new permission.

1. Add the job `pre-merge-check-runs` of [workflow-template.yml](workflow-template.yml) to the caller workflow, after the review job.
2. Set `report.checkRuns.enabled: true` in the policy ([Policy cookbook](wiki/Policy-cookbook.md#pre-merge-checks)). The policy is read from the base commit by default, so a pull request cannot switch it.

| Input or secret | Default | Effect |
|-----------------|---------|--------|
| `eip-ref` | none (required) | EIP ref that supplies the script; use the pin of the review workflow |
| `artifact-prefix` | `eip` | The `artifact-prefix` of the review job: the record is read from `<prefix>-run-summary` |
| `review-wrote-record` | empty | Whether the review job of this attempt wrote a run summary (`true` or `false`), wired from the review job's `gate-passed` output as [workflow-template.yml](workflow-template.yml) shows. With `false`, no downloaded run summary is used: the workflow posts one failing **EIP pre-merge** check run and sets the earlier EIP per-check check runs of the commit to failure; it changes no other check run. Leave it empty only if you cannot wire it: then a rerun whose review wrote no summary can reuse the result of an earlier attempt |
| `eip-repo-token` (secret) | none | Read access to a private EIP repository, as for the review workflow |

- **Why a separate workflow.** It needs `checks: write`. GitHub checks every job of a called workflow against the caller's permissions when the run starts, so a job with that scope inside `eip-pr-review.yml`, even one that is skipped, would fail every existing caller that does not grant it. The caller job grants `checks: write` and `contents: read` (to check out the script) and nothing else; no other EIP workflow has `checks: write`.
- **What it reads.** Only `run-summary.json` of the review job of the same run, from the artefact `<prefix>-run-summary` (downloading an artefact of the current run needs no permission). The script reads exactly that one file as data. It is at most 256 KB (kilobytes), the most this workflow reads: a real record is a few kilobytes, so the cap is far above it and still small; the fork comment publisher uses the same cap. The script parses it as JSON and checks the shape of `PreMergeChecks` (and `Overrides`). It never runs, checks out or builds anything from the pull request. A record is usable only when all of these hold; otherwise it gives the failing check run below:
  - the folder holds exactly one ordinary file, `run-summary.json` (no symbolic link, no other file), no larger than 256 KB;
  - it is JSON, and its `SchemaVersion` field (the version of the file format that `run-summary.json` carries) is `1.9` or a later `1.x`; use the same `eip-ref` for the review and for this workflow, so that both read the same version;
  - its `PreMergeChecks` and `Overrides` have the shape of [the schema](artefact-schemas.md#pre-merge-checks): at most 20 checks (six exist; 20 leaves room for later checks and still bounds the work) and text fields of at most 2,000 characters (a real reason is under 200);
  - its `HeadSha` is the head commit that GitHub reports for this run and its `RunId` is this run's id. The checkout of a pull request is the pull request's own, so it can hold a file named `run-summary.json`; such a file cannot name the commit that does not exist yet or the id of a run that has not started, so it is not used. The review workflow also writes the Review Host's files outside the checkout and uploads only those.
- **Which commit.** The check runs are posted on the head commit that GitHub puts in the event: the pull request head, or the merge group head in a merge queue run. A commit named in the record is never used; it is only compared.
- **Names and text.** The names are fixed strings chosen by the script from the check id. The only sentence of the record that is shown is the reason (the Why column of the table); it is folded to one line, cut to 500 characters, and its HTML, Markdown, mentions and links are neutralised. GitHub accepts at most 65,535 characters in the text of a check run; the summary is always far below it.
- **Results.** The check run reflects the record exactly. A **gating run** is a run that can block a merge (`advisory-only: false`); an advisory run never blocks, but its check runs still show the results.

| Result in the record | Check run result | What a required check does |
|----------------------|------------------|----------------------------|
| `pass` | `success`, "pass" | passes |
| `pass` with an applied [override](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request) | `neutral`, "pass (overridden)" | passes; the title says a person decided |
| `fail` | `failure`, "fail" | blocks the merge |
| `warning` | `neutral`, "warning" | passes |
| `not-run` on a pull request run | `failure`, "not run" | blocks the merge: a required check must not pass when it could not run |
| `not-run` on a merge queue run | `skipped` | passes: the pull request text checks never run in the queue, and the pull request run has already decided |
| `off` | `skipped` | passes, so a check that is off never waits for ever |
| a result this version does not know | `failure`, "unknown result" | blocks the merge; the summary says to use the same `eip-ref` for the review and for this workflow |
| no usable record | one check run, **EIP pre-merge**, `failure`, and every per-check check run that this workflow already made on the commit set to `failure` | blocks the merge |

  A record that lists an id this version does not know gets no check run for that id. **Do not require `EIP pre-merge`.** It exists only when a run could not decide, so a ruleset that requires it waits for ever on every healthy pull request; require the per-check names instead (the per-check check run of a commit that was never made is a required check that never reports, which blocks the merge too).
- **Earlier results.** The title, the description and the linked issue can change without a new commit (an edit, `/eip recheck`, a closed issue). When a later run on the same commit cannot decide (its review was cancelled or failed before it wrote a record, or the record is unusable), the per-check check runs that an earlier run made are set to `failure`, so an earlier success does not stay. A rerun (`/eip recheck`, "Re-run all jobs") is a new attempt of the same run, and its artefact download can return the run summary of an earlier attempt, so the caller passes `review-wrote-record` (whether this attempt's review job wrote one): with `false` the downloaded summary is not used. A later usable record sets an `EIP pre-merge` failure of an earlier run to `success`, with an explanation, and sets to `failure` any earlier per-check check run that the record does not list. A check run that a newer run wrote (a higher run id in its link) is left as it is, so a slow older run cannot overwrite a newer result. The caller job therefore also runs when the review was cancelled (`always()`, not skipped). A listing of the commit's check runs that fails while an earlier result must change fails the job.
- **Rerun.** A rerun of the review run updates the check runs it made before instead of adding new ones. It finds them by their fixed name, by the `external_id` (a fixed label that the script stores on each check run it makes, such as `eip-pre-merge:title`) and by the `github-actions` app. A check run of another app with the same name is never touched.
- **Fork pull requests and Dependabot.** Their token is read-only, so the job does not run for a fork. Dependabot's token is read-only too: the job runs, GitHub refuses the write with HTTP 403, and the run ends with a warning and a job summary that says no check run was made. A required per-check check run waits for ever on a fork or Dependabot pull request. A 403 that GitHub sends for a rate limit is an error, not a skip. The review's own check still gates ([Fork pull requests](wiki/Fork-pull-requests.md#per-check-check-runs)).
- **Merge queue.** On a `merge_group` run the pull request text checks do not run, so their entries are `not-run` and each check run is `skipped`, which a required check counts as passing, so the queue is not held up.
- **A pull request can change the caller workflow.** The caller file of a `pull_request` run is the pull request's own copy, so a pull request that can edit `.github/workflows/` can make a check run say anything, as it can for the EIP check itself. Protect `.github/workflows/` and `.github/eip/` as [Adoption 2](wiki/Adoption-2-Enforce.md#caution-a-pull-request-can-change-the-caller-workflow) says.
- **Coverage.** Covered by structure tests of the workflow and script tests with a stand-in for the GitHub API; the self-test calls the workflow with the switch off. Making check runs on a real pull request has not been done yet and is listed in [Verification status](verification-status.md); do that before you require these check runs.

## 4) How the reusable workflow stays safe across repositories

- It checks out the PR merge ref (`refs/pull/<n>/merge`) in the caller's context.
- It computes changed files from the PR base and head SHAs.
- It uploads artefacts in the caller repository.
- It posts the sticky comment, applies the risk label and uploads SARIF only when the PR head is not from a fork. The comment for a fork pull request comes from the separate [fork comment publisher](#fork-pull-requests).
- It moves the EIP checkout to `runner.temp/eip-repo`, outside the PR workspace, leaves a symlink at `.eip-repo`, and builds the Review Host from the moved checkout (or, with `eip-version`, extracts the verified prebuilt binary to `runner.temp/eip-host`). MSBuild, NuGet and the .NET SDK search parent directories for `Directory.Build.props`, `Directory.Build.targets`, `nuget.config` and `global.json`; building outside the workspace stops a PR from injecting those files into the EIP build.
- The workflow outputs `policy-source-used`, `gate-passed`, `risk-tier` and `active-findings` report the policy source and the values in `run-summary.json`. The last three are empty when no run summary exists. The outputs `merge-risk` and `merge-risk-sha` give the [merge risk](wiki/Policy-cookbook.md#merge-risk) level (`Critical`, `High`, `Moderate`, `Low` or `Minimal`) and the 40-character SHA (the full hexadecimal id) of the commit it covers: the pull request head commit, or the merge group head commit in a merge queue run. Both are empty when no run summary exists or when the policy sets `report.mergeRisk.enabled: false`. A level of another form leaves both empty; a SHA of another form leaves only `merge-risk-sha` empty, so `merge-risk` can still be set. A job that acts on `merge-risk` passes `merge-risk-sha` to the action it takes, for example as `sha` of the REST merge call, which GitHub refuses (HTTP 409, conflict) when the head moved after the review, as in the [auto-merge recipe](wiki/Adoption-2-Enforce.md#merge-automatically-only-at-low-risk). Comparing `merge-risk-sha` with `github.event.pull_request.head.sha` is only a sanity check: both come from the same event, so the comparison cannot see a later push. The output `caller-workflow-changed` is `true` when the pull request changes the caller workflow file named by `github.workflow_ref`, a file under `.github/workflows/` or `.github/eip/`, or the `policy-path` file; it is `false` when it does not and empty when the changed files could not be listed. It also puts a warning at the top of the sticky comment and the job summary. It is a signal for reviewers, not a control, because a pull request that rewrites its own caller workflow can drop the call; see [The caller workflow change notice](wiki/Adoption-2-Enforce.md#the-caller-workflow-change-notice). `findings.json` and `run-summary.json` also carry the SHA-256 of the effective (merged) policy, the SHA-256 of the repository policy file as read (`repoSha256`), the policy source and the EIP version and commit, so a run can be tied to the exact policy and build.
- Each finding in `findings.json` (since schema 1.3) carries `sourcePlugin` (the producing plugin, or `null` for host and configuration findings) and `advisoryOnly` (`true` when the finding cannot affect the gate: AI plugin, `EIP-Config` or an advisory-only plugin). `results.sarif` carries `sourcePlugin` in each result's `properties`. `advisoryOnly` describes the finding's source only: a suppressed finding keeps its own value (`isSuppressed` shows suppression), and `gate.advisoryOnly: true` does not change it. Consumers use these fields to separate AI findings from deterministic ones.
- Each finding in `findings.json` (since schema 1.4) also carries `fingerprintV2` (no line number; stable when lines shift) and `status` (`new` or `existing`), and `results.sarif` has `partialFingerprints["eip/v2"]` beside `eip/v1`. The Review Host writes `baseline.json` (the v2 fingerprints of the active findings) beside the other artefacts in `EIP_OUTPUT`. When `EIP_BASELINE_PATH` names a previous `baseline.json` or `findings.json`, `status` is `existing` for a fingerprint in it and `new` otherwise, and `run-summary.json` has `Baseline` (`Provided`, `NewFindings`, `ExistingFindings`, `ResolvedCount`, `ResolvedFingerprints` capped at 100). Without a baseline every finding is `new`. The baseline path must lie outside the checkout, reach a regular file of at most 5 MB through no symbolic link, and come from the default branch run artefact; AI and `EIP-Config` findings are not part of it. The reusable workflow can publish the default-branch baseline and supply it to pull requests; see [Baseline for new findings only](#10-baseline-for-new-findings-only).
- `allow-head-policy-gating` is a boolean input, `false` by default. With `policy-source: head` and `advisory-only: false`, the policy file of the pull request decides the gate, so the pull request can loosen the policy it is judged by. The workflow fails early with an error unless `allow-head-policy-gating` is `true`. The input has no effect with `policy-source: base`, or with `advisory-only: true`; the advisory `head-fallback` source arises only in an advisory run. Set it only for a repository whose pull requests are trusted to edit their own policy.
- `advisory-only` is a boolean input. With `true`, a gate failure is reported but does not fail the job; with `false`, a gate failure fails the job.
- Every checkout in the workflow sets `persist-credentials: false`, so no token stays in a `.git/config` file for a later step to read. The one command that needs a credential, the fetch of the `eip-version` tag in the EIP checkout, receives the token through the environment of that command only.
- `policy-source` is `base` by default. The workflow reads `policy-path` as data from the PR base commit (`git cat-file blob`), writes it under `runner.temp` and passes that absolute path to the Review Host, so a pull request cannot edit the policy it is judged by. Nothing from the pull request runs to read it. `policy-path` must be a relative file path without `..` or a trailing `/`. With `request-reviewers: true` and `eip-ref` set, the `CODEOWNERS` files that feed `routing.json` are also taken from the base commit. A symlinked parent directory (`.github` or `docs`) is removed as a link, with a warning, before the base file is written, so nothing outside the workspace is touched. With `head` the policy comes from the merge ref. The `policy-source-used` workflow output reports `base`, `head` or `head-fallback`.
- Repository-specific checks come from inputs and policy, not from a hard-coded layout.

### Deprecated bootstrap engine and its inputs

The `engine` input selects the review engine:

| Input | Default | Effect |
|-------|---------|--------|
| `engine` | `reviewhost` | `reviewhost` runs the Review Host and needs `eip-ref`; an empty `eip-ref` fails the run in the first step with a message that points at the [quickstart](quickstart.md). `bootstrap` runs the deprecated bootstrap engine, a smaller Python check from the EIP default branch, with a `::warning::` about the deprecation. It needs an empty `eip-ref` and `eip-version`, and `advisory-only: true`. Both jobs, the review and the baseline publisher, run the same check first. Any other value fails the run. |

| `engine` | `eip-ref` | `advisory-only` | Result |
|----------|-----------|-----------------|--------|
| `reviewhost` | set | `true` or `false` | The Review Host runs. |
| `reviewhost` | empty | `true` or `false` | The run fails before any checkout. |
| `bootstrap` | empty | `true` | The bootstrap engine runs with the deprecation warning. |
| `bootstrap` | empty | `false` | The run fails: the bootstrap engine is advisory only. |
| `bootstrap` | set | any | The run fails: set `engine` to `reviewhost` to use `eip-ref`. |
| `bootstrap` | empty, with `eip-version` set | any | The run fails: `eip-version` selects the prebuilt Review Host. |

The bootstrap engine lacks AI review, the baseline, scanner ingest, the organisation policy, SARIF and the risk dimensions. Plan for it to be removed one release after the deprecation. A caller that passes no `eip-ref` and relies on the bootstrap engine sets `engine: bootstrap` (advisory only) until it sets `eip-ref` to the commit SHA of a release.

Five inputs are read only by the bootstrap engine and are deprecated: `test-watch-paths`, `test-file-regex`, `architecture-scan-prefixes`, `architecture-forbidden-text` and `secret-regex-overrides`. The Review Host ignores them; set `testExpectation`, `architecture` and `secretScan` in the policy file instead. The inputs stay accepted so existing callers keep working, and no example sets them.

---

## 5) Cross-organisation token

When `eip-ref` is set, the workflow checks out the EIP repo at `eip-ref` for the Review Host source or, with `eip-version`, for its scripts and default policy (the deprecated bootstrap engine, `engine: bootstrap`, also checks it out for scripts; with its empty `eip-ref` that checkout takes the EIP default branch, so set `eip-ref` and leave `engine` at its default for any pinned run). The `eip-repo-token` secret is optional: without it, the checkouts use the run's own token. If the EIP repo is private and in another organisation, that token cannot read it and the checkout fails with "repository not found" (exit 128).

1. Create a fine-grained personal access token, or a GitHub App installation token, restricted to the EIP repo with **Contents: Read-only**.
2. In the caller repository, add it as the secret `EIP_REPO_READ_TOKEN`.
3. Pass it under `secrets:` (not `with:`): `eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}`.

Rotate the token regularly and keep its scope to the one repository.

---

## 6) Troubleshooting

- **`workflow was not found`**: check the repository path, workflow path and ref; check that the ref contains the workflow; check the Actions policy allows external reusable workflows.
- **Access or permission denied for the reusable workflow**: check the EIP repo's Access setting and the consumer organisation's allow list.
- **`repository ... not found` or git exit code 128 at "Checkout EIP"**: pass `eip-repo-token` as in section 5.
- **No sticky comment**: expected for fork PRs; otherwise check the workflow permissions setting in section 1.

---

## 7) Recommendations for broad adoption

- The **reusable workflow** is the supported integration.
- Pin a release tag by its full commit SHA, with the tag as a comment, so a consumer repository changes versions only when it chooses to.
- Start every repository in advisory mode; enable blocking per repository once the signal is trusted.

---

## 8) Policy location and overlay

- **Location:** the policy lives in the consumer repository at `policy-path` (default `.github/eip/policy.yml`).
- **Source:** with `policy-source: base` (default) the policy is read from the pull request's base commit, so a policy change applies from the pull request after it merges. This holds only while a pull request cannot change the caller workflow: on a `pull_request` trigger the caller workflow comes from the merge ref, so protect `.github/workflows/` and `.github/eip/` with `CODEOWNERS` and required code owner review, or require the workflow through an organisation ruleset (required workflows), before gating. When the base commit has no regular policy file, an advisory run falls back to the pull request's copy and logs a notice (`policy-source-used` is `head-fallback`); a gating run (`advisory-only: false`) fails with an error. With `policy-source: head` the merge-ref copy applies to the pull request itself.
- **Overlay:** when the Review Host runs, the effective policy is the EIP base (`review-host/policy/policy.yml`, passed as `EIP_BASE_POLICY_PATH`) plus your overrides. Per section (`gate`, `architecture`, `secretScan`, `testExpectation`, `prRisk`, `suppressions`, `plugins`, `ai`, `persistence`, `crossRepo`, `businessContext`, `incidentFeedback`), your section wins when present; otherwise the base section is used.
- **Disable overlay:** set `EIP_POLICY_OVERLAY=false` to use only your file. The setting does not apply when an organisation policy is set (section 12).
- **Company-specific values** such as the Azure DevOps organisation and project belong in your repository policy (or `EIP_AZURE_DEVOPS_ORG` / `EIP_AZURE_DEVOPS_PROJECT`), never in the EIP base policy.

---

## 9) Optional secrets: AI and persistence

| Secret | Purpose | Required |
|--------|---------|----------|
| `azure-ai-endpoint` | Azure AI Foundry / Azure OpenAI endpoint for AI code review | No |
| `azure-ai-key` | Azure AI API key | No |
| `azure-ai-deployment` | Model deployment name | No |
| `openai-api-key` | API key for `ai.provider: openai`, mapped to `OPENAI_API_KEY` | No |
| `ai-api-key` | API key for `ai.provider: openai-compatible`, mapped to `EIP_AI_API_KEY` | No |
| `anthropic-api-key` | API key for `ai.provider: anthropic`, mapped to `ANTHROPIC_API_KEY` | No |
| `azure-devops-pat` | Azure DevOps personal access token with **Work Items: Read**, for `businessContext.fetchFullContext`, mapped to `EIP_AZURE_DEVOPS_PAT` | No |
| `azure-storage-connection-string` | Azure Blob Storage for finding persistence | No |
| `baseline-token` | Read access to Actions artefacts, for `use-baseline` (section 10) and for the [Since last review](wiki/Policy-cookbook.md#since-last-review) block in a private repository | No |
| `org-policy-token` | Contents read access to `org-policy-repo`, for a private organisation policy repository only (section 12) | No |
| `issues-token` | **Issues: read** on other private repositories whose issues a pull request may close, for the [linked issue state](wiki/Policy-cookbook.md#linked-issue-state) check (`prHygiene.linkedIssue`), mapped to `EIP_ISSUES_OTHER_TOKEN` | No |
| `org-read-token` | **Members: read** on the organisation (a fine-grained token or a GitHub App token), only for the [one-pull-request override](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request) (`prHygiene.overrides`): it lets the review see whether a person is in a team that `CODEOWNERS` names, mapped to `EIP_ORG_READ_TOKEN` | No |

Pass these under `secrets:` in the caller workflow. Persistence also needs `persistence.enabled: true` in the policy; without it the connection string is ignored. See [azure-ai-setup.md](azure-ai-setup.md).

**Azure DevOps token.** `azure-devops-pat` is the credential for `businessContext.fetchFullContext: true` (work-item context). The organisation and project come from the policy (`businessContext.azureDevOpsOrg`, `azureDevOpsProject`) or from `EIP_AZURE_DEVOPS_ORG` and `EIP_AZURE_DEVOPS_PROJECT`; the credential never goes in the policy.

- **Scope.** Create the token with the single scope **Work Items: Read** (Azure DevOps, User settings, Personal access tokens, Custom defined). The host only reads work items, relations and comments. Give it the shortest expiry that suits you and rotate it.
- **Where it reaches.** The workflow maps the secret to `EIP_AZURE_DEVOPS_PAT` for the Review Host step on pull request runs only, as it does the AI keys. A merge queue run and the baseline job get none, so a queued run loads no work-item context and adds one Info `EIP-Config` note. No other step reads it.
- **Without it.** With `fetchFullContext: true` and no credential, the host adds one Info `EIP-Config` note that names the variable and the secret, loads no work items and runs every other check. The note never shows a value.
- **What the AI provider sees.** Work-item titles, types, states, comment authors and comment text pass through the same secret redaction as the diff before any AI provider receives them (`AICodeReviewPlugin.BuildPrIntentSection`). The credential itself is never sent to a provider, written to an artefact or logged.
- **Composite action.** The action has no secret input. Set `EIP_AZURE_DEVOPS_PAT` in the `env:` of the step that uses the action, from your own secret, the way you set an AI key.

**Issues token.** The [linked issue state](wiki/Policy-cookbook.md#linked-issue-state) check reads each GitHub issue that a pull request closes (`Closes #123`) through the GitHub REST API. The run's own token (`github.token`) reads the issues of this repository and of public repositories, so most repositories need nothing more. `issues-token` is only for issues in **other private** repositories that `prHygiene.linkedIssue.allowedRepositories` lists.

- **Scope.** A fine-grained personal access token or a GitHub App token with the single permission **Issues: read** on those repositories.
- **Where it reaches.** The workflow maps the run token to `EIP_ISSUES_TOKEN` and the secret to `EIP_ISSUES_OTHER_TOKEN` for the Review Host step on pull request runs only. The Review Host reads both, removes them from its environment before any check runs, and uses them only as the `Authorization` header of `GET /repos/<org>/<repo>/issues/<number>`. They never reach a plugin or an AI provider and are never logged or written to an artefact.
- **Who chooses the repositories.** `issues-token` is used only for repositories in `prHygiene.linkedIssue.allowedRepositories`. With `policy-source: head` the policy comes from the pull request, so its author controls that list and the check reads issues of any repository the token can read; keep `policy-source: base` (the default) when the token reaches private repositories.
- **Without it.** An issue in another private repository is not checked: it is listed under Analysis limits with the reason code `no-access` (the token may not read that repository), and the check raises no finding for it ([Troubleshooting](wiki/Troubleshooting.md#why-does-the-linked-issue-check-say-not-run)).

**Org read token.** The [one-pull-request override](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request) (`prHygiene.overrides`) lets a code owner override a check. When `CODEOWNERS` names a person, the run's own token (`github.token`) is enough. When it names a team (`@acme-co/orders-team`), the run needs to read who is in the team, which the run's own token cannot do. `org-read-token` is only for that.

- **Scope.** A fine-grained personal access token or a GitHub App token with the single organisation permission **Members: read**. It writes nothing.
- **Where it reaches.** The workflow maps the secret to `EIP_ORG_READ_TOKEN`, and the run's own token to `EIP_OVERRIDE_TOKEN`, for the Review Host step on pull request and merge queue runs only (a merge queue run still holds the code of a queued fork pull request, so what protects it is that the host runs from the pinned EIP ref and not from the pull request, both variables are removed from its environment before any check runs, and every override of a fork pull request is refused; the override of a queued pull request is read from its comments). The Review Host reads it, removes it from its environment before any check runs, and uses it only as the `Authorization` header of `GET /orgs/<org>/teams/<team>/memberships/<login>`. It never reaches a plugin or an AI provider and is never logged or written to an artefact. A fork pull request gets no secrets, and overrides never apply to a fork pull request anyway.
- **Without it.** A person who is a code owner only through a team cannot override: the override is refused with the code `team-unresolved` ([Artefact schemas](artefact-schemas.md#overrides)), and a person who is named as a user in `CODEOWNERS`, in `prHygiene.overrides.allowedUsers`, or who approved the pull request is not affected.
- **The run's own token.** The override also reads the comments and the reviews of the pull request and whether the commenter has write access, with the run's own token. The workflow's existing permissions cover this (`pull-requests` and `issues` include read), so the override adds no permission and no write access.

---

## 10) Baseline for new findings only

`gate.newFindingsOnly: true` blocks only on findings that are not in a baseline. The reusable workflow publishes the baseline from the default branch and supplies it to pull requests. Both parts are off until you turn them on: a caller that sets neither `publish-baseline` nor `use-baseline` gets no extra job and no extra step, including a caller that already triggers the workflow on a push to the default branch.

| Input | Default | Effect |
|-------|---------|--------|
| `publish-baseline` | `false` | Opt-in. The publish job runs only when this is `true`, the run is on the default branch, and the event is not a pull request event (`pull_request`, `pull_request_target`, `pull_request_review`, `pull_request_review_comment`). It reviews the whole tree and uploads `baseline.json`. A `push` or a `workflow_dispatch` on the default branch publishes. |
| `baseline-retention-days` | `30` | Days the artefact is kept, an integer from 1 to 90; the publish job fails early with an error for any other value. Keep it longer than the gap between pushes to the default branch. |
| `use-baseline` | `false` | A pull request run downloads the newest unexpired baseline from the default branch and passes it to the Review Host as `EIP_BASELINE_PATH`. |

Both parts need `eip-ref` (the Review Host path). The artefact is named `<artifact-prefix>-baseline` (`eip-baseline` with the default prefix), so the publishing and the reviewing caller use the same `artifact-prefix`.

**Turn it on**

1. Add a `push` trigger for the default branch to the caller workflow, and set `publish-baseline: true` under `with:`, so a merge publishes the baseline. The review job is skipped on a push and the publish job is skipped on a pull request, so one caller workflow serves both. The publishing run and the pull request runs must come from the same caller workflow file, because the baseline is accepted only from a run of the workflow that is reading it. A separate push-only workflow file publishes a baseline that pull request runs ignore, so every finding is `new`:

   ```yaml
   on:
     pull_request:
       types: [opened, synchronize, reopened, ready_for_review]
     push:
       branches: [main]
   ```

   The `if: ${{ !github.event.pull_request.draft }}` guard in the template stays valid on a push.
2. Set `use-baseline: true` under `with:` as well.
3. Set `gate.newFindingsOnly: true` in the policy (see the [policy cookbook](wiki/Policy-cookbook.md)).
4. Let one push to the default branch publish a baseline before relying on it. Until one exists a pull request run logs a notice and every finding is `new`.

**After an upgrade.** A finding's fingerprint is made from its rule, file, normalised message and occurrence. When an EIP version changes the message or the anchor of a rule's findings, the baseline entries of that rule stop matching once and its findings read as `new`. Publish the baseline again from the default branch after such an upgrade (a push or a `workflow_dispatch` on the default branch), and read the changelog of the version for the rules it affects.

**Permission.** Listing and downloading artefacts needs read access to Actions (`actions: read`). The reusable workflow does not request that scope, because a called workflow that requests a scope its caller has not granted fails at startup for every caller. For a private repository, pass a token with Actions read access as the `baseline-token` secret (a fine-grained token or a GitHub App token; contents, pull requests and the other scopes are not needed). Without it the workflow uses the run's own token, which has no Actions scope here, so the lookup works only where artefacts are readable without one. A failed lookup is a notice and the run continues without a baseline.

**What is trusted.**

- Only an artefact whose run is on the default branch of this repository is used; an artefact from a pull request branch or a fork branch of the same name is ignored.
- `fetch-baseline.sh` reads only the member `baseline.json` from the archive, at most 5 MB, and checks its `kind`. It writes to `runner.temp/eip-baseline`, outside the checkout, as the Review Host requires.
- A baseline is used only when the publishing run and the pull request run come from the same caller workflow file; an artefact from another workflow file is ignored. `fetch-baseline.sh` checks that the artefact's run belongs to the same workflow as the current run (it compares `workflow_id` from the run records) and skips artefacts whose compressed size exceeds 10 MB before downloading them. It accepts exactly one `baseline.json` member, rejects a symbolic-link member, and logs `headSha` only when it is hexadecimal. When any check cannot be made the run continues without a baseline.
- The publishing run uses the repository policy from the checkout (the default branch after the push) and receives no AI or storage secret.
- `SecretScan` findings and ingested [secret scanner](wiki/Ingest-scanner-results.md#secret-scanners) findings always gate by `gate.failThreshold`, whatever their status.

The whole-tree run also evaluates the PR-shape rules (file count, diff size and test expectations) over every file. Those findings are Info or Minor, so they matter only when `gate.failThreshold` is `Minor` or lower.

**Reading the result.** The whole-tree baseline lists every active finding of the default branch. On a pull request, `run-summary.json` `Baseline.ResolvedCount` therefore counts baseline findings in files the pull request does not touch as well as findings it fixes; use `NewFindings` and `ExistingFindings` to judge the change.


**Recorded dismissals.** Dismissals that reviewers record with `/eip dismiss` take effect in pull request runs without the baseline artefact: the review job reads the decisions file directly from the base commit (see [Baseline decisions](baseline-decisions.md)). It is on by default and needs only `eip-ref`.

| Input | Default | Effect |
|-------|---------|--------|
| `decisions-path` | `.github/eip/baseline-decisions.json` | Path of the decisions file in the repository. A pull request run reads it from the base commit (never from the pull request), writes it to `runner.temp/eip-decisions`, outside the checkout, and passes it to the Review Host as `EIP_DECISIONS_PATH`. A dismissal in force suppresses its finding, so it does not gate; with `policy-source: head` the file is ignored with an Info note. A missing or invalid file never fails the run. Empty reads no decisions. |

---

## 11) Ingest scanner results

The `ingest-artifacts` input reads SARIF files that scanner jobs of the same workflow run uploaded, under the `ingest:` section of the policy. The full guide, with a caller example, is [Ingest scanner results](wiki/Ingest-scanner-results.md#use-the-reusable-workflow).

| Input | Default | Effect |
|-------|---------|--------|
| `ingest-artifacts` | empty | Comma-separated artefact names, at most 10, each of at most 64 characters (letters, digits, `.`, `_`, `-`). Each artefact is downloaded to `$RUNNER_TEMP/eip-ingest/<name>`, outside the checkout, and `EIP_INGEST_DIR` is set to `$RUNNER_TEMP/eip-ingest` for the Review Host. Needs `eip-ref`. |

- The job that calls the workflow lists the scanner jobs in `needs`, so the artefacts exist when the review starts.
- An invalid name fails the step. A missing artefact is a notice: an advisory source reports an Info note and a source with `advisory: false` reports `<name>.ingest-incomplete`.
- **Permission.** None beyond the four scopes in section 3. The download reads artefacts of the current run only and uses the runner's own artefact credential, not a `GITHUB_TOKEN` scope, so the caller does not grant `actions: read` and passes no token.
- The directory is emptied before the download, and a symbolic link inside an artefact is removed.
- **Trust boundary.** On a `pull_request` event the caller workflow file comes from the merge ref, so a pull request can change `ingest-artifacts` or the scanner jobs, or add a job that uploads a listed name first (the first upload of a name wins in a run). The artefacts are as trusted as the caller workflow and the scanner jobs. Keep scanner configuration on the base branch, protect the caller workflow (a required workflow or ruleset, or CODEOWNERS on `.github/workflows/`), and keep ingest sources `advisory: true` unless the caller workflow is protected. See [Ingest scanner results](wiki/Ingest-scanner-results.md#use-the-reusable-workflow).

---

## 12) Organisation policy

The `org-policy-repo`, `org-policy-ref` and `org-policy-path` inputs add an organisation layer between the EIP base policy and the repository policy. The file can lock keys that a repository cannot change. The full guide is [Organisation policy](wiki/Organisation-policy.md).

| Input | Default | Effect |
|-------|---------|--------|
| `org-policy-repo` | empty | `<owner>/<repository>` that holds the organisation policy file. Empty uses no organisation policy. Needs `eip-ref`. |
| `org-policy-ref` | empty | Full 40-character lower-case commit SHA of that repository. A branch or tag fails the step. Required with `org-policy-repo`. |
| `org-policy-path` | `eip/org-policy.yml` | Path of the file in that repository: letters, digits, `.`, `_`, `-` and `/`, at most 200 characters, no `..`. |

- **Source.** The step `Checkout organisation policy` checks the repository out at the pinned commit with `persist-credentials: false` and the `org-policy-token` secret (the run's own token when absent). `prepare-org-policy.sh` runs from the EIP checkout: it validates the inputs, empties the checkout path first, confirms that the checkout is the pinned commit, refuses a symbolic link on the path and a file over 256 KB, copies the one file to `$RUNNER_TEMP/eip-org-policy/policy.yml` and removes the checkout from the workspace. The Review Host reads the copy through `EIP_ORG_POLICY_PATH` and refuses a path inside the checkout.
- **Failure.** An invalid input fails the step. A policy that cannot be fetched or read fails a gating run (`advisory-only: false`). An advisory run logs a warning and the host reports one Info `EIP-Config` finding and continues with the base and repository layers.
- **Permissions.** No workflow permission is added.
- **Trust boundary.** The inputs and `advisory-only` come from the caller workflow, which on a `pull_request` trigger is the merge ref's copy. A pull request that edits it can set `advisory-only: true` or drop the inputs, so the organisation policy is advisory in practice unless the workflow is protected: a required workflow or ruleset, plus CODEOWNERS on `.github/workflows/` and `.github/eip/`. Lock `inlineSuppressions`, `suppressions`, `gate.advisoryOnly` and `plugins.SecretScan` too (`lockPresets: [security]` does). See [Organisation policy](wiki/Organisation-policy.md#protect-the-caller-workflow).
- **Output.** `run-summary.json` has an `Organisation` block: `Applied`, `Source`, `Sha256`, `LockViolation`, `Locked` and `LockViolations`.
- **Fix suggestions.** The `suggestions` input (boolean, `false` by default, needs `eip-ref`) posts the fixes that findings carry as suggestion comments in one pull request review, at most 20, once per head commit. It is the first of two opt-ins: the policy must also set `review.suggestions.enabled: true` and be read from the base commit (`policy-source: base`). Fork pull requests, and tokens that cannot write pull requests, are skipped.
- **Rollout.** `tools/rollout/onboard.sh` adds the workflow, pinned to the latest release commit, and the policy file to a list of repositories and `tools/rollout/ruleset-require-eip.json` requires the check.

---

## 13) Use as a step

`action.yml` at the repository root is a composite action. It is the step-shaped alternative to the reusable workflow, for teams that prefer to keep the review inside a job they own. The action runs the prebuilt Review Host of a release and exposes the gate result and the artefact paths as outputs. Posting the comment, uploading SARIF and labelling stay in the caller's job, so the caller decides the permissions.

```yaml
name: EIP Review

on:
  pull_request:
    types: [opened, synchronize, reopened, ready_for_review]

permissions:
  contents: read

jobs:
  eip:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      pull-requests: write     # post the comment
      security-events: write   # upload SARIF to Code Scanning
      issues: read             # read the issues a pull request closes, for prHygiene.linkedIssue
    steps:
      - uses: actions/checkout@<full-sha>  # v7.x
        with:
          ref: refs/pull/${{ github.event.pull_request.number }}/merge
          fetch-depth: 0
          persist-credentials: false

      - name: EIP review
        id: eip
        uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.11.0
        with:
          eip-version: v1.11.0
          policy-path: .github/eip/policy.yml
          policy-source: base
          advisory-only: "true"
          build-comment: "true"
        env:
          # Optional AI credentials: set the variables of your ai.provider on this step only.
          ANTHROPIC_API_KEY: ${{ secrets.ANTHROPIC_API_KEY }}

      - name: Upload SARIF to Code Scanning
        if: ${{ always() && steps.eip.outputs.sarif-path != '' }}
        uses: github/codeql-action/upload-sarif@<full-sha>  # v4.x
        with:
          sarif_file: ${{ steps.eip.outputs.sarif-path }}
          category: eip-review
          wait-for-processing: false

      - name: Post the sticky comment
        if: ${{ always() && steps.eip.outputs.comment-path != '' }}
        uses: actions/github-script@<full-sha>  # v9.x
        env:
          COMMENT_PATH: ${{ steps.eip.outputs.comment-path }}
        with:
          script: |
            const fs = require("fs");
            const marker = "<!-- REVIEW_HOST_REPORT -->";
            const body = fs.readFileSync(process.env.COMMENT_PATH, "utf8");
            const { owner, repo } = context.repo;
            const issue_number = context.payload.pull_request.number;
            const comments = await github.paginate(github.rest.issues.listComments, { owner, repo, issue_number, per_page: 100 });
            const existing = comments.find((c) => c.body && c.body.includes(marker));
            if (existing) await github.rest.issues.updateComment({ owner, repo, comment_id: existing.id, body });
            else await github.rest.issues.createComment({ owner, repo, issue_number, body });
```

Pin the third-party actions to full commit SHAs. Skip the SARIF and comment steps on pull requests from forks, whose token is read-only (`if: github.event.pull_request.head.repo.fork == false`).

### Inputs

| Input | Default | Effect |
|-------|---------|--------|
| `eip-version` | empty | Release tag such as `v1.11.0`, or a pre-release tag such as `v1.11.0-rc.1`. Downloads the prebuilt Review Host of that release for the runner's architecture (linux-x64 or linux-arm64). Set this or `eip-ref`. The reusable workflow and the action accept the same forms. |
| `eip-ref` | empty | Full 40-character lower-case commit SHA to build the Review Host from (the action sets up .NET). For a commit without a release; the repository's own self-test uses it. Not combined with `eip-version`. Any 40-character SHA is accepted, including a commit that only exists in the fork network of the EIP repository, so use only a SHA you have reviewed and trust. |
| `eip-repo-token` | the run's token | Token that reads the EIP repository. Needed only when EIP is private or in another organisation. |
| `eip-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Repository (`owner/name`) that publishes the release (`eip-version`) or supplies the source (`eip-ref`). Use a mirror or a fork; see [Mirrors and forks](#mirrors-and-forks). It does not change who must have signed the release. |
| `eip-signer-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Repository whose `release.yml` must have built and attested the prebuilt Review Host (`eip-version`). The upstream default is right for a mirror that copies the upstream release assets; a fork that builds its own releases names itself. Provenance is always verified. |
| `policy-path` | `.github/eip/policy.yml` | Repository-relative policy file, no `..`, no leading or trailing `/`. |
| `policy-source` | `base` | `base` reads the policy from the pull request base commit as data; `head` reads the checkout's copy. Same rules as the workflow input. |
| `advisory-only` | `"true"` | `"true"`: a failed gate does not fail the step. `"false"`: it does. |
| `allow-head-policy-gating` | `"false"` | `"true"` accepts `policy-source: head` together with `advisory-only: "false"`, where the pull request's own policy decides the gate. Without it that combination fails the step early. |
| `artifact-prefix` | `eip` | Prefix of the uploaded artefacts (`-findings`, `-report`, `-routing`, `-run-summary`, `-dashboard-record`, `-sarif`). |
| `upload-artifacts` | `"true"` | `"false"` leaves the upload to the caller. |
| `build-comment` | `"false"` | `"true"` builds the comment body and risk label with `build-pr-comment.sh`. The action does not post it. |
| `ingest-dir` | empty | Absolute directory of scanner SARIF files for the `ingest:` policy section. It must exist, lie under `$RUNNER_TEMP`, outside the checkout, and hold no symbolic links. |
| `baseline-path` | empty | Absolute path of a `baseline.json` from a default-branch run. A regular file under `$RUNNER_TEMP`, outside the checkout. |
| `decisions-path` | `.github/eip/baseline-decisions.json` | Path of the baseline decisions file, read from the base commit of the pull request and written outside the checkout; a dismissal in force suppresses its finding. Ignored with an Info note under `policy-source: head`. Empty reads no decisions. |
| `issues-token` | empty | Token with **Issues: read** on other private repositories whose issues a pull request may close, for the [linked issue state](wiki/Policy-cookbook.md#linked-issue-state) check. Without it the run's own token reads this repository and public ones, and an issue in another private repository is listed under Analysis limits as `no-access` (the token may not read it). See [Issues token](#9-optional-secrets-ai-and-persistence). |
| `org-read-token` | empty | Token with **Members: read** on the organisation, only for the [one-pull-request override](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request): it lets the review see whether a person is in a team that `CODEOWNERS` names. Without it a person who is a code owner only through a team cannot override (`team-unresolved`). Mapped to `EIP_ORG_READ_TOKEN`. |

AI and storage credentials are not inputs. Set the variables of your `ai.provider` (see [ai-providers.md](ai-providers.md)) as `env:` on the step that uses the action. Every step of the action sees that environment, AI keys included. The scripts those steps run come from the ref that `uses:` pins, and the third-party actions inside are pinned to full commit SHAs, so trusting that ref is the boundary: pin it to a tag commit SHA. Keep the list to the credentials the provider needs.

### Events

The action reads the base and head commits from the pull request, or from the merge group on a `merge_group` event (`github.event.merge_group.base_sha` and `head_sha`), so the same step serves a merge queue when the caller triggers on `merge_group` and checks out the merge group head (the default checkout of that event). On a `merge_group` event the action needs no pull request number. Any other event fails the input check. Posting the comment and labelling remain the caller's steps, which a merge group does not have. The action's artefact uploads use the repository's default retention; set `upload-artifacts: "false"` and upload them with your own `retention-days` to choose it.

### Outputs

| Output | Value |
|--------|-------|
| `gate-passed`, `risk-tier`, `active-findings` | From `run-summary.json`, as in the workflow outputs. Each is written only when it has the expected shape (`true` or `false`; `Low`, `Medium` or `High`; a non-negative whole number); any other value is a warning and the output stays empty. All three are empty when no summary was written. |
| `merge-risk`, `merge-risk-sha` | From `MergeRisk` in `run-summary.json`, as in the workflow outputs: the [merge risk](wiki/Policy-cookbook.md#merge-risk) level (`Critical`, `High`, `Moderate`, `Low` or `Minimal`) and the 40-character SHA of the commit it covers. Each is written only when it has that exact form; any other value is a warning and the output stays empty. `merge-risk-sha` is written only with a level. Both are empty when no summary was written or when `report.mergeRisk.enabled` is false. |
| `policy-source-used` | `base`, `head` or `head-fallback`. |
| `caller-workflow-changed` | `true` when the pull request changes the caller workflow file (from `github.workflow_ref`), a file under `.github/workflows/` or `.github/eip/`, or the `policy-path` file; `false` when it does not; empty when the changed files could not be listed (for example a checkout without the base commit). With `build-comment`, the comment body starts with a warning when it is `true`. A signal for reviewers, not a control; see [the caller workflow change notice](wiki/Adoption-2-Enforce.md#the-caller-workflow-change-notice). |
| `eip-commit` | Commit of the release tag, or `eip-ref`. |
| `output-dir` | Directory of the artefacts, under `$RUNNER_TEMP`. |
| `findings-path`, `report-path`, `sarif-path`, `routing-path`, `run-summary-path`, `dashboard-record-path` | Path of each artefact the host wrote; empty for one it did not write. |
| `comment-path`, `risk-label` | With `build-comment`: the comment body (it starts with `<!-- REVIEW_HOST_REPORT -->`) and `eip-risk-low`, `eip-risk-medium` or `eip-risk-high`. |

With `advisory-only: "true"`, the step succeeds even when the Review Host crashes or rejects its configuration (exit status 2 or higher), and `gate-passed` is then empty. A follow-on step that enforces the gate treats an empty `gate-passed` as a failure, for example `if: steps.eip.outputs.gate-passed != 'true'`, and not only `== 'false'`.

### Safety and permissions

- **Validation.** `validate-action-inputs.sh` checks every input before anything is downloaded. Inputs and pull request values reach scripts through `env:`, never inside a `run:` body.
- **Fail closed.** The release path uses `fetch-review-host.sh`, as the workflow does: the SHA-256 must match, the archive must hold exactly one regular file named `ReviewHost`, and `gh attestation verify` must confirm that `release.yml` of the EIP repository built it from `refs/tags/<eip-version>` at the tag's commit on a GitHub-hosted runner. The tag's commit is resolved through the API, and the EIP default policy is read at that commit, so the binary and its default policy are one version whichever ref `uses:` pins. A failure stops the job before anything runs.
- **Permissions.** The action itself needs `contents: read` for the checkout the caller performs. When the policy turns on the [linked issue state](wiki/Policy-cookbook.md#linked-issue-state) check (`prHygiene.linkedIssue`), the caller's job also needs `issues: read`: a composite action has no permissions of its own and reads the issues with the job's token. Without it GitHub answers 403 (forbidden), which lists the issue under Analysis limits as `no-access` (the token may not read it) instead of checking it, or 404 (not found), which for an issue in this repository is the finding `PrHygiene-LinkedIssueNotFound` ("does not exist or the run token cannot see it"). Grant `issues: read` so that neither happens. When the policy turns on the [override](wiki/Policy-cookbook.md#override-a-check-for-one-pull-request) (`prHygiene.overrides`), the job also needs `pull-requests: read` (the reviews of the pull request) and a checkout that holds the base commit (`fetch-depth: 0`), which the action already asks for; it needs no write permission for it. It calls the EIP repository with `eip-repo-token`, which is the run's own token by default; for a public EIP repository that reads release assets and attestations without a further scope. Add `pull-requests: write` and `security-events: write` only for the comment and SARIF steps you write.
- **Checkout.** The caller checks out the pull request merge ref with `fetch-depth: 0` and `persist-credentials: false`, as the workflow does. The full history holds the base commit, so the action needs no credential to read the policy from it. The action runs on `pull_request` events and stops with an error elsewhere.
- **Not in the action.** Reviewer routing from CODEOWNERS, risk labels on the pull request, the organisation policy layer, baseline download and publishing, and the deprecated bootstrap engine belong to the reusable workflow. The action accepts a baseline or scanner results that the caller has already placed on the runner (`baseline-path`, `ingest-dir`).
- **Marketplace.** Listing an action on GitHub Marketplace is a repository setting that the owner of the repository controls. Until it is set, the action is used by repository reference as shown above.

### The base commit in the checkout

Some checks read a file as it is at the base commit of the pull request (the commit of the target branch that the pull request is compared with), never the copy the pull request changes. The Review Host checks that the base commit is in the checkout once for each check that reads files at a commit, then runs `git cat-file blob "$EIP_BASE_SHA:<path>"` for each such file. Each git process has a 30-second time limit; a git that runs past it is stopped, with any processes it started, and the file counts as not read, as when the base commit is not in the checkout. The files read this way are the repository's own pull request template, when the policy sets [`templates.pullRequest.source: repo-file`](wiki/Policy-cookbook.md#templates), and every file that the `templates` section manages, which the [template drift check](wiki/Policy-cookbook.md#template-drift) compares with the policy.

- **Reusable workflow.** Nothing to do: it fetches the base commit into its checkout before the policy is read, also when the checkout is shallow.
- **Composite action.** The caller's checkout must hold the base commit. `fetch-depth: 0`, as in the example above, holds it; with a shallow checkout the action's policy step fetches a missing base commit one commit deep, and stops with an error when it cannot. If the Review Host still finds no base commit (for example when it runs outside the action), it does not read the template, `Templates` in `run-summary.json` says `Unknown`, and Analysis limits has one `Templates` entry with the reason code `base-unavailable` (the base commit is not in the checkout).

---

## 14) Findings to issues and work items

`.github/workflows/eip-findings-to-workitems.yml` is an opt-in reusable workflow that opens GitHub issues or Azure Boards work items for the new findings of a review run. The caller runs it as a job with `needs:` on the review job, in the same workflow run; it reads the `<artifact-prefix>-findings` artefact of that run. It is never part of the merge path: do not require it in a ruleset, and its failure does not change the EIP gate. The pattern, the examples and the safety rules are in [Integrations](integrations.md#findings-to-issues-and-work-items-the-reusable-workflow).

| Input | Default | Effect |
|-------|---------|--------|
| `eip-ref` | none (required) | Full 40-character commit SHA of the EIP repository that supplies the scripts; use the `eip-ref` of the review call. Only `tools/integrations` and `.github/scripts` are checked out, without credentials. |
| `target` | none (required) | `issues` (GitHub issues of the calling repository) or `boards` (Azure Boards work items). Any other value runs no job. |
| `artifact-prefix` | `eip` | The `artifact-prefix` of the review call in the same run. A missing `<artifact-prefix>-findings` artefact is a warning, and nothing is created. |
| `min-severity` | `Major` | Lowest severity that is created: `Info`, `Minor`, `Major` or `Blocker`. |
| `max-issues` | `20` | Most issues created in one run (target `issues`). |
| `label` | `eip` | Label of the issues and of the de-duplication search (target `issues`). |
| `trusted-author` | `github-actions[bot]` | Only issues created by this login count for the de-duplication search (target `issues`). An empty value counts any author. |
| `dry-run` | `false` | Print what would be created and call no tracker API. |
| `azure-devops-org-url` | empty | Organisation URL such as `https://dev.azure.com/acme-co` (target `boards`; required unless `dry-run` is true). Use the real host of your organisation: the token is sent there. |
| `azure-devops-project` | empty | Project name (target `boards`; required unless `dry-run` is true). |
| `work-item-type` | `Bug` | Work item type (target `boards`). |

| Secret | Purpose | Required |
|--------|---------|----------|
| `azure-devops-pat` | Azure DevOps token with the scope **Work Items: Read & write**, for target `boards`. It is read by the single step that runs `findings-to-boards.sh`. Use a token other than the read-only one of the review. | No (needed for `boards` unless `dry-run` is true) |

- **Permissions.** The calling job grants `contents: read` and `issues: write`, also for `boards`, because a called workflow cannot request more than its caller grants. The `issues` job holds both; the `boards` job holds `contents: read` only. No `actions: read` is needed: the download reads the current run.
- **Skips.** A pull request from a fork and a merge queue run are skipped. Both jobs continue on error (a last step warns when one failed) and run one at a time per repository; a queued run can be replaced by a newer queued run.
- **Not covered.** The workflow reads one run. For findings from another run, download the artefact and call the script yourself (see [Integrations](integrations.md#1-github-issues-with-findings-to-issuessh)).
