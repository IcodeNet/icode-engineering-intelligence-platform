# Add EIP to your repository in five minutes

This guide adds the iCode Engineering Intelligence Platform (EIP) to a GitHub repository with two small files. EIP is advisory by default: it never blocks a merge until you turn gating on.

**Reference:** [Cross-repo consumption guide](cross-repo-consumption.md) covers access, inputs, tokens and troubleshooting. **Copy-paste workflow:** [workflow-template.yml](workflow-template.yml).

Placeholders use the invented app `acme-orders-web` in the organisation `acme-co`.

## What you get

On every pull request:

- **A sticky PR comment** with the findings and a link to the run. One comment, updated in place.
- **A risk label**, one of `eip-risk-low`, `eip-risk-medium` or `eip-risk-high`.
- **Code Scanning annotations** on the diff, from `results.sarif`.
- **Run artefacts**, named from `artifact-prefix`: `<prefix>-findings` (`findings.json`), `<prefix>-report` (`report.md`), `<prefix>-routing` (`routing.json`), `<prefix>-run-summary` (`run-summary.json`) and `<prefix>-sarif` (`results.sarif`). A run on the default branch with `publish-baseline: true` uploads `<prefix>-baseline` (`baseline.json`) as well.

---

## Step 1. Add the caller workflow

Create `.github/workflows/eip-review.yml` from the [workflow template](workflow-template.yml):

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

jobs:
  eip:
    if: ${{ !github.event.pull_request.draft }}
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<eip-commit-sha>
    with:
      eip-ref: <eip-commit-sha>
      policy-path: .github/eip/policy.yml
      policy-source: base
      advisory-only: true
      artifact-prefix: eip
```

- **Pin both to the same full commit SHA.** Replace `<eip-commit-sha>` in `uses:` and in `eip-ref:` with one full 40-character commit SHA from the EIP `master` branch. A pinned SHA changes only when you change it.
- **Optional: run a prebuilt release.** Add `eip-version: <tag>` (a release that lists `eip-review-host-linux-x64.tar.gz` among its assets) and pin `eip-ref` and `uses:` to the full commit SHA of that tag (not the tag name, so a moved tag fails the check), and the workflow downloads the Review Host binary attached to that release instead of building it. The run is faster and needs no NuGet access. The workflow checks the SHA-256 checksum and the build provenance attestation and fails if either check fails. `eip-ref` must be the commit of that tag, so the scripts and the binary are the same version, and the provenance check requires the binary to be built from that tag and commit. Without `eip-version` the workflow builds the Review Host from `eip-ref`. The EIP owner pushes the version tag; the release workflow builds the binary, attaches it to a draft release and publishes the release. See [cross-repo-consumption.md](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).
- **Policy comes from the base branch.** `policy-source` is `base` by default: the workflow reads `policy-path` from the pull request's base commit, so a pull request cannot loosen the policy it is judged by. A change to the policy file takes effect after the pull request merges, and the run logs a notice when a pull request edits it. When the base branch has no policy file yet (the pull request that adds EIP), an advisory run uses the pull request's copy and logs a notice; a gating run (`advisory-only: false`) fails instead of using the pull request's copy, so merge the policy with an advisory run first. With `request-reviewers: true` and `eip-ref` set, `CODEOWNERS` for reviewer routing is also read from the base commit. Set `policy-source: head` only to test policy edits on the pull request that makes them; do it for advisory runs, not gating runs. For a gating run, also set `inlineSuppressions: { enabled: false }` as a complete section in the repository policy, so a pull request cannot silence its own findings with `eip-ignore` markers.
- **Protect the caller workflow before gating.** The base-branch policy holds only while a pull request cannot change the caller workflow. On a `pull_request` trigger the caller workflow file comes from the pull request merge ref, so a pull request can change `policy-source`, `advisory-only` or `policy-path` in it and still report the same check name. Before you turn on gating, protect `.github/workflows/` and `.github/eip/` with `CODEOWNERS` and required code owner review under branch protection, or require the workflow through an organisation ruleset (required workflows). The same holds for `merge_group` runs: they run with the repository's secrets and take the caller workflow from the queued commit, so queue only reviewed pull requests (AI review does not run in the queue and its keys are not passed; see [Merge queue](cross-repo-consumption.md#merge-queue)).
- **Grant all four permissions.** A called workflow gets at most the permissions its caller grants. `contents: read` checks out the PR merge ref, `pull-requests: write` posts the comment, `issues: write` applies the risk label (GitHub manages PR labels through the issues API) and `security-events: write` uploads SARIF. Dependabot PRs in the same repository get a read-only `GITHUB_TOKEN`, so those steps can fail there; a caller may add `github.actor != 'dependabot[bot]'` to its job `if:` to skip them.
- **Merge queue.** If a ruleset with a merge queue requires the EIP check, keep the `merge_group` trigger of the caller template; without it the queue waits for a check that never reports (see [Merge queue](cross-repo-consumption.md#merge-queue)).
- **Retention for the trend report.** Review artefacts are kept 14 days by default; set `artifact-retention-days: 30` if you run the trend report (see [Artefact retention](cross-repo-consumption.md#artefact-retention)).
- **Optional: gate on new findings only.** Add a `push` trigger for the default branch to the caller, set `use-baseline: true` and set `gate.newFindingsOnly: true` in the policy. A push publishes the baseline artefact that pull requests compare against. See [cross-repo-consumption.md](cross-repo-consumption.md#10-baseline-for-new-findings-only).
- **Optional: fix suggestions on the pull request.** Set `suggestions: true` under `with:` and `review.suggestions.enabled: true` in the policy, and the workflow posts the fixes that findings carry (custom rules with a `replacement`) as suggestion blocks in one review, at most 20, once per head commit. Nothing is posted for a fork pull request or for a policy that does not come from the base commit. See [Fixes and suggestions](wiki/Policy-cookbook.md#fixes-and-suggestions).
- **No secret is needed for public EIP.** Pass `eip-repo-token` under `secrets:` only when EIP is private, or in another organisation that the caller's token cannot read. See [cross-repo-consumption.md](cross-repo-consumption.md#1-access-and-trust).

## Step 2. Add the policy overlay

Create `.github/eip/policy.yml`. It is an overlay: set only the sections you want to change and the rest inherit from the [default policy](../review-host/policy/policy.yml).

```yaml
schemaVersion: "1.0"

gate:
  advisoryOnly: true

architecture:
  forbiddenDependencies:
    - fromPrefix: src/ui/
      toPrefix: src/server/db

ai:
  enabled: false

persistence:
  enabled: false

incidentFeedback:
  enabled: false
```

- `advisoryOnly: true` keeps findings from failing the job.
- `fromPrefix` is the path prefix of the changed files to scan. A file is scanned when its repository-relative path equals the prefix or lies beneath it. The prefix matches whole path segments (case-insensitive), so `packages/web/src` matches `packages/web/src/a.ts` but not `packages/web/src-legacy/a.ts`.
- `toPrefix` is plain text, not a path. A scanned file is flagged when its content contains that exact text (case-sensitive), for example `from "node:` or a package name.
- Both values use `/` separators and a trailing `/` is trimmed before matching, so `src/ui/` matches the same files as `src/ui`.
- AI review, persistence and incident feedback stay off until you configure them (see Next steps).

## Step 3. Open a pull request

Open a PR, or push to an existing one. Then check:

- The **EIP Review** run succeeds. Its log shows the EIP ref and commit it ran.
- The PR has a single EIP comment and one `eip-risk-*` label.
- Findings appear as Code Scanning annotations on the diff, when Code Scanning is on for the repository.
- The run's artefacts include `eip-findings`, `eip-report`, `eip-routing`, `eip-run-summary` and `eip-sarif`.

If no comment appears, check that the organisation allows **GitHub Actions to create and approve pull requests**. PRs from forks never get a comment.

---

## Worked example: Icode Workshop

The public repository [IcodeNet/Icode-workshop](https://github.com/IcodeNet/Icode-workshop) runs EIP with rule-based checks only. The [pull request that sets it up](https://github.com/IcodeNet/Icode-workshop/pull/67) shows the change in full.

**Caller workflow:** [`.github/workflows/eip-review.yml`](https://github.com/IcodeNet/Icode-workshop/blob/main/.github/workflows/eip-review.yml)

```yaml
name: EIP Review

on:
  pull_request:
    types: [opened, synchronize, reopened, ready_for_review]

permissions:
  contents: read

jobs:
  eip:
    name: EIP advisory review
    if: ${{ !github.event.pull_request.draft }}
    permissions:
      contents: read
      pull-requests: write
      issues: write
      security-events: write
    # Pinned to an EIP master commit; eip-ref uses the same SHA.
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<eip-commit-sha>
    with:
      eip-ref: <eip-commit-sha>
      policy-path: .github/eip/policy.yml
      policy-source: base
      advisory-only: true
      artifact-prefix: eip
```

The workshop sets the four permissions on the job and keeps the workflow-level default at `contents: read`. It passes no secrets because EIP is public.

**Policy overlay:** [`.github/eip/policy.yml`](https://github.com/IcodeNet/Icode-workshop/blob/main/.github/eip/policy.yml)

```yaml
schemaVersion: "1.0"

gate:
  failThreshold: Blocker
  advisoryOnly: true

# Browser code stays free of Node.js built-ins and of the server-side adapter package.
architecture:
  forbiddenDependencies:
    - fromPrefix: packages/web/src/
      toPrefix: 'from "node:'
    - fromPrefix: packages/web/src/
      toPrefix: '@icodenet/workshop-adapter-api'
    - fromPrefix: packages/web/sandbox-client/
      toPrefix: 'from "node:'

testExpectation:
  enabled: true
  watchPathPrefixes: [packages/]
  testPathPrefixes: [packages/, tests/]
  testFileNameRegexes: ["\\.(test|spec)\\.(mjs|js|jsx|ts|tsx)$"]

ai:
  enabled: false

persistence:
  enabled: false

incidentFeedback:
  enabled: false
```

The full file also sets `businessContext` for a repository that tracks work in GitHub issues. In this file `toPrefix` is an import string or package name that the web code must not contain.

---

## Next steps

- **Turn on AI review.** Choose a provider ([Choose your model provider](wiki/Choose-your-model-provider.md)), add its secret and set `ai: { enabled: true }`. AI findings stay advisory. See [ai-providers.md](ai-providers.md) for every provider and [azure-ai-setup.md](azure-ai-setup.md) for Azure.
- **Move from advisory to gating.** When the signal is trusted, set `advisoryOnly: false` in the policy and `advisory-only: false` in the workflow, keep `policy-source: base`, then require the check in branch protection. Deterministic checks decide; AI never gates.
- **Turn on work-item checks.** The base policy leaves `businessContext.workItemRequireRef` and `businessContext.fetchFullContext` off, so no work-item findings appear and no Azure DevOps calls are made. Opt in from your policy:

  ```yaml
  businessContext:
    enabled: true
    workItemLinkCheckEnabled: true
    workItemRequireRef: true   # advisory finding when a PR has no #123 or AB#456 reference
    fetchFullContext: true     # load linked Azure DevOps work items (set org and project; the workflow passes no Azure DevOps credential, so the host skips the full context unless its environment has one)
  ```

  A section in your repository policy replaces the base section as a whole, so list every key you need. Without `enabled: true` the section is off.

- **Connect your tools.** Open issues with `gh`, create work items with `az boards`, and chain follow-on workflows from the run summary. See [integrations.md](integrations.md).
- **Schedule the weekly repo-health report.** See [reporting/README.md](../reporting/README.md).
