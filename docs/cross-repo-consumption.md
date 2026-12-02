# Cross-repo EIP consumption guide

This guide explains how any company's GitHub repository consumes the iCode Engineering Intelligence Platform (EIP) reusable workflow, and what to configure when the repository and EIP live in different organisations.

**Short onboarding:** [Add EIP to your repository](add-eip-to-your-repo.md). **Copy-paste workflow:** [workflow-template.yml](workflow-template.yml).

The callee workflow is `IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml`. Examples use the invented repository `acme-co/acme-orders-web`.

---

## 1) Access and trust

| Situation | What to do |
|-----------|------------|
| EIP repo is public | Nothing in the EIP repo. The consumer organisation's Actions policy must allow reusable workflows from public repositories. |
| EIP repo is private, consumer in the same organisation | EIP repo owner: **Settings → Actions → General → Access** → allow repositories in the organisation. |
| EIP repo is private, consumer in another organisation of the same enterprise account | EIP repo owner: allow access from repositories in the enterprise. |
| EIP repo is private, consumer in an unrelated organisation | Use a fork or mirror of EIP that the consumer organisation controls, or ask the owner to grant access. |
| Consumer organisation restricts actions | Add the EIP workflow, pinned to a tag or SHA, to the allow list. |

**PR comments:** EIP posts a sticky PR comment. If it does not appear, enable **Allow GitHub Actions to create and approve pull requests** under **Actions → General → Workflow permissions** in the consumer organisation or repository.

---

## 2) Prerequisites

- Actions enabled in the consumer repository.
- Caller workflow permissions. A called workflow gets at most the permissions its caller grants, so the caller grants all four:

  | Permission | Why EIP needs it |
  |------------|------------------|
  | `contents: read` | Check out the PR merge ref. |
  | `pull-requests: write` | Post the sticky PR comment and, when `request-reviewers` is on, request reviewers. |
  | `issues: write` | Create and apply the `eip-risk-*` label; GitHub manages PR labels through the issues API. |
  | `security-events: write` | Upload `results.sarif` to Code Scanning. The upload step continues on error when Code Scanning is off for the repository. |

---

## 3) Caller workflow example

`.github/workflows/eip-review.yml` in the consumer repository:

```yaml
name: EIP Review

on:
  pull_request:
    types: [opened, synchronize, reopened, ready_for_review]

permissions:
  contents: read
  pull-requests: write
  issues: write
  security-events: write

concurrency:
  group: ${{ github.workflow }}-${{ github.head_ref || github.ref }}
  cancel-in-progress: true

jobs:
  eip:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@v1.0.0
    with:
      eip-ref: v1.0.0
      policy-path: .github/eip/policy.yml
      policy-source: base
      advisory-only: true
      artifact-prefix: eip
      # Optional, keep in line with .github/eip/policy.yml:
      test-watch-paths: "src/"
      test-file-regex: "(\\.test\\.(ts|tsx|js|jsx)$|\\.spec\\.(ts|tsx|js|jsx)$)"
      architecture-scan-prefixes: "src/ui/"
      architecture-forbidden-text: "src/server/db"
    secrets:
      eip-repo-token: ${{ secrets.EIP_REPO_READ_TOKEN }}   # optional; only when the caller's token cannot read EIP (private or another organisation)
```

**Ref:** use the same ref in `uses: ...@<ref>` and `eip-ref:`. A branch picks up new EIP commits on the next run; a tag or SHA needs the caller to update it. Prefer a tag or SHA in production.

### Pin a release and run the prebuilt binary

Each EIP release carries a self-contained single-file Review Host for linux-x64:

| Release asset | Contents |
|---------------|----------|
| `eip-review-host-linux-x64.tar.gz` | One entry, the `ReviewHost` executable. |
| `eip-review-host-linux-x64.tar.gz.sha256` | SHA-256 of the archive. |

The release workflow (`release.yml`) runs when the EIP owner pushes a version tag (for example `v1.1.1`). It builds the assets from that tag, records a build provenance attestation, creates the release as a draft with the assets attached, and then publishes it. Releases in this repository are immutable once published, so assets are attached before publishing and a published release's assets and tag cannot change. The workflow fails unless it runs from the version tag, and it fails if the release for that tag is already published: a new binary needs a new version tag. A manual run for a tag whose release is not yet published is `gh workflow run release.yml --ref <tag> -f tag=<tag>`.

To use the binary, set `eip-version` to the release tag and pin `eip-ref` and `uses:` to the full 40-character commit SHA of that tag (add the tag as a comment):

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.1.1
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.1.1
```

With `eip-ref` set to the tag name, a moved tag moves the scripts and the binary together and the tag check still passes. With the commit SHA, a moved tag fails the check.

- **Detection.** The binary is used only when `eip-version` is set. With `eip-version` empty, the workflow builds the Review Host from `eip-ref`, which is also what the repository's self-test runs.
- **Same commit.** The workflow fetches the `eip-version` tag and fails unless it points at the commit that `eip-ref` checked out, so the scripts and the binary are one version.
- **Fail closed.** The download uses `gh release download`. The archive's SHA-256 must match the `.sha256` asset, the archive must hold exactly one entry named `ReviewHost`, and `gh attestation verify` must confirm that `release.yml` of the EIP repository produced it, run from `refs/tags/<eip-version>`, at the tag's commit, on a GitHub-hosted runner. The entry must be a regular file. A mismatch, a missing asset or a runner whose `gh` has no attestation command fails the job before anything runs.
- **What stays the same.** Policy resolution, the base-commit policy and CODEOWNERS handling, artefacts, the PR comment and SARIF upload are identical on both paths. The repository default policy and the comment scripts still come from the `eip-ref` checkout.
- **Private EIP.** The download uses `eip-repo-token` when it is set, otherwise the run's own token.

---

## 4) How the reusable workflow stays safe across repositories

- It checks out the PR merge ref (`refs/pull/<n>/merge`) in the caller's context.
- It computes changed files from the PR base and head SHAs.
- It uploads artefacts in the caller repository.
- It posts the sticky comment, applies the risk label and uploads SARIF only when the PR head is not from a fork.
- It moves the EIP checkout to `runner.temp/eip-repo`, outside the PR workspace, leaves a symlink at `.eip-repo`, and builds the Review Host from the moved checkout (or, with `eip-version`, extracts the verified prebuilt binary to `runner.temp/eip-host`). MSBuild, NuGet and the .NET SDK search parent directories for `Directory.Build.props`, `Directory.Build.targets`, `nuget.config` and `global.json`; building outside the workspace stops a PR from injecting those files into the EIP build.
- The workflow outputs `policy-source-used`, `gate-passed`, `risk-tier` and `active-findings` report the policy source and the values in `run-summary.json`. The last three are empty when no run summary exists. `findings.json` and `run-summary.json` also carry the SHA-256 of the effective (merged) policy, the SHA-256 of the repository policy file as read (`repoSha256`), the policy source and the EIP version and commit, so a run can be tied to the exact policy and build.
- Each finding in `findings.json` (schema 1.3) carries `sourcePlugin` (the producing plugin, or `null` for host and configuration findings) and `advisoryOnly` (`true` when the finding cannot affect the gate: AI plugin, `EIP-Config` or an advisory-only plugin). `results.sarif` carries `sourcePlugin` in each result's `properties`. `advisoryOnly` describes the finding's source only: a suppressed finding keeps its own value (`isSuppressed` shows suppression), and `gate.advisoryOnly: true` does not change it. Consumers use these fields to separate AI findings from deterministic ones.
- Each finding in `findings.json` (schema 1.4) also carries `fingerprintV2` (no line number; stable when lines shift) and `status` (`new` or `existing`), and `results.sarif` has `partialFingerprints["eip/v2"]` beside `eip/v1`. The Review Host writes `baseline.json` (the v2 fingerprints of the active findings) beside the other artefacts in `EIP_OUTPUT`. When `EIP_BASELINE_PATH` names a previous `baseline.json` or `findings.json`, `status` is `existing` for a fingerprint in it and `new` otherwise, and `run-summary.json` has `Baseline` (`Provided`, `NewFindings`, `ExistingFindings`, `ResolvedCount`, `ResolvedFingerprints` capped at 100). Without a baseline every finding is `new`. The baseline path must lie outside the checkout, reach a regular file of at most 5 MB through no symbolic link, and come from the default branch run artefact; AI and `EIP-Config` findings are not part of it. The reusable workflow can publish the default-branch baseline and supply it to pull requests; see [Baseline for new findings only](#10-baseline-for-new-findings-only).
- `advisory-only` is a boolean input. With `true`, a gate failure is reported but does not fail the job; with `false`, a gate failure fails the job.
- `policy-source` is `base` by default. The workflow reads `policy-path` as data from the PR base commit (`git cat-file blob`), writes it under `runner.temp` and passes that absolute path to the Review Host, so a pull request cannot edit the policy it is judged by. Nothing from the pull request runs to read it. `policy-path` must be a relative file path without `..` or a trailing `/`. With `request-reviewers: true` and `eip-ref` set, the `CODEOWNERS` files that feed `routing.json` are also taken from the base commit. A symlinked parent directory (`.github` or `docs`) is removed as a link, with a warning, before the base file is written, so nothing outside the workspace is touched. With `head` the policy comes from the merge ref. The `policy-source-used` workflow output reports `base`, `head` or `head-fallback`.
- Repository-specific checks come from inputs and policy, not from a hard-coded layout.

---

## 5) Cross-organisation token

When `eip-ref` is set, the workflow checks out the EIP repo at `eip-ref` for the Review Host source or, with `eip-version`, for its scripts and default policy (the bootstrap path also checks it out for scripts; with `eip-ref` empty that checkout takes the EIP default branch, so set `eip-ref` to pin it). The `eip-repo-token` secret is optional: without it, the checkouts use the run's own token. If the EIP repo is private and in another organisation, that token cannot read it and the checkout fails with "repository not found" (exit 128).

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
- Publish stable tags (`v1`, `v1.0.0`) so consumer repositories pin versions safely.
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
| `azure-storage-connection-string` | Azure Blob Storage for finding persistence | No |
| `baseline-token` | Read access to Actions artefacts, for `use-baseline` only (section 10) | No |
| `org-policy-token` | Contents read access to `org-policy-repo`, for a private organisation policy repository only (section 12) | No |

Pass these under `secrets:` in the caller workflow. Persistence also needs `persistence.enabled: true` in the policy; without it the connection string is ignored. See [azure-ai-setup.md](azure-ai-setup.md).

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

**Permission.** Listing and downloading artefacts needs read access to Actions (`actions: read`). The reusable workflow does not request that scope, because a called workflow that requests a scope its caller has not granted fails at startup for every caller. For a private repository, pass a token with Actions read access as the `baseline-token` secret (a fine-grained token or a GitHub App token; contents, pull requests and the other scopes are not needed). Without it the workflow uses the run's own token, which has no Actions scope here, so the lookup works only where artefacts are readable without one. A failed lookup is a notice and the run continues without a baseline.

**What is trusted.**

- Only an artefact whose run is on the default branch of this repository is used; an artefact from a pull request branch or a fork branch of the same name is ignored.
- `fetch-baseline.sh` reads only the member `baseline.json` from the archive, at most 5 MB, and checks its `kind`. It writes to `runner.temp/eip-baseline`, outside the checkout, as the Review Host requires.
- A baseline is used only when the publishing run and the pull request run come from the same caller workflow file; an artefact from another workflow file is ignored. `fetch-baseline.sh` checks that the artefact's run belongs to the same workflow as the current run (it compares `workflow_id` from the run records) and skips artefacts whose compressed size exceeds 10 MB before downloading them. It accepts exactly one `baseline.json` member, rejects a symbolic-link member, and logs `headSha` only when it is hexadecimal. When any check cannot be made the run continues without a baseline.
- The publishing run uses the repository policy from the checkout (the default branch after the push) and receives no AI or storage secret.
- `SecretScan` findings always gate by `gate.failThreshold`, whatever their status.

The whole-tree run also evaluates the PR-shape rules (file count, diff size and test expectations) over every file. Those findings are Info or Minor, so they matter only when `gate.failThreshold` is `Minor` or lower.

**Reading the result.** The whole-tree baseline lists every active finding of the default branch. On a pull request, `run-summary.json` `Baseline.ResolvedCount` therefore counts baseline findings in files the pull request does not touch as well as findings it fixes; use `NewFindings` and `ExistingFindings` to judge the change.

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
- **Rollout.** `tools/rollout/onboard.sh` adds the workflow and policy file to a list of repositories and `tools/rollout/ruleset-require-eip.json` requires the check.
