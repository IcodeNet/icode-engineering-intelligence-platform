# Upgrade to 1.3

A caller workflow and a repository policy that work with 1.2.0 keep running with 1.3.0 without an edit. Every new input, secret and policy key is optional, but several defaults change what a run reports: three checks are on by default (path exclusion, per-function complexity limits and the PR risk time budget), the secret scan has 13 patterns, annotations start at Minor and a sixth artefact is added. Some callers change a line to keep a suppression, a baseline or the 1.2 behaviour. This page lists each change that can affect an adopter, who is affected and what to do. In most rows the answer is nothing.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.2](upgrade-to-1.2.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## 1.3.1

1.3.1 is a security and compatibility release on top of 1.3.0. Two groups of callers act:

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Attestation verification cannot be switched off from the caller job.** The download steps set `EIP_VERIFY_ATTESTATION=true` and `EIP_LOCAL_ASSET_DIR=''` in their own environment, so a variable of the caller job or of `GITHUB_ENV` cannot skip the build provenance check or point the download at a local archive. v1.2.0 and v1.3.0 are affected. | Callers of the composite action with `eip-version`: the action step inherits the environment of the caller job. The reusable workflow sets the same values in its download steps. | Move the action pin to v1.3.1 (see [Pin the release](#pin-the-release)). Callers of the reusable workflow move with their next upgrade. |
| **The reusable workflow runs the Review Host by default.** The new `engine` input defaults to `reviewhost`, which needs `eip-ref`. A caller with an empty `eip-ref` fails in the `Validate engine` step. | Callers of the reusable workflow that leave `eip-ref` empty and rely on the bootstrap engine by default. | Set `eip-ref` and `eip-version` to a release (recommended), or set `engine: bootstrap`, which runs only with `advisory-only: true`. The bootstrap engine is planned for removal one release later. |

Everything else in 1.3.1 is optional: the `eip-repository` and `eip-signer-repository` inputs for mirrors and forks, and the live AI scorecard in the job log. See the [changelog](../CHANGELOG.md).

## Pin the release

Pin the workflow, the scripts and the prebuilt Review Host to the same release. Find the commit of the tag `v1.3.1`:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.3.1 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. Then set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.3.1
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.3.1
```

The workflow downloads the prebuilt Review Host of the release for the architecture of the runner, checks its SHA-256 and its build provenance, and fails unless the tag points at the commit of `eip-ref`. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary). The [rollout kit](wiki/Organisation-policy.md#rollout-kit) writes this pin for you.

## Changes that can affect your gate

These three are on by default. A 1.2 caller that edits nothing gets them.

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Path exclusion has a built-in list.** `paths.exclude` is a new key. A policy that omits it excludes `**/node_modules/**`, `**/dist/**`, `**/vendor/**`, `**/generated/**`, `**/*.lock`, `**/package-lock.json`, `**/pnpm-lock.yaml`, `**/*.snap` and `**/*.min.js` from PR risk, custom rules, architecture rules, test expectation, cross-repo boundaries and AI review. The secret scan and ingested scanner results still see them. | Everyone. A gate that failed on a custom or architecture rule under `vendor`, `generated` or `dist` passes in 1.3, because those files are not analysed. | To keep the 1.2 behaviour set `paths: { exclude: [] }`, or copy the list and trim it. The `security` lock preset also locks `paths.exclude`: with `lockPresets: [security]` a repository value is ignored and reported as a lock violation, so move a legitimate exclusion into the organisation policy. See [Exclude paths](wiki/Policy-cookbook.md#exclude-paths). |
| **Per-function complexity limits.** `prRisk.warnIfFunctionCyclomaticOver`, `warnIfFunctionCognitiveOver`, `warnIfFunctionConditionalOver` and `warnIfFunctionBranchingOver` default to 15. A complexity finding fires when one function is over its limit, whatever the pull request total. | Everyone who gates at `failThreshold: Minor` or lower: a `Minor` `PrRisk-FunctionComplexity` finding can appear on a pull request that had none (one function over its limit, a total under the old threshold of 30). | Raise the per-function limits in `prRisk` to keep findings away. See [Risk thresholds](wiki/Policy-cookbook.md#risk-thresholds-and-critical-paths). |
| **PR risk time budget.** `prRisk.timeBudgetSeconds` defaults to 25. Blast radius and hotspot churn that cannot run within it are skipped. | Large repositories: an Info `PrRisk-DimensionSkipped` finding names the skipped dimension, and a skipped dimension scores as unknown (at least 0.5), which can raise the risk tier. | Raise `prRisk.timeBudgetSeconds` (under `gate.pluginTimeoutSeconds`), or set `0` for no budget. |

## What changes in a run

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Code Scanning annotations start at Minor.** `results.sarif` carries findings at or above `report.annotations.minSeverity` (default `Minor`) that name a file. Info findings and findings with no file (the PR risk score, the number of changed files) are not annotated. They stay in the comment, `report.md` and `findings.json`, and the gate counts them as before. | Anyone who reads Code Scanning alerts or `results.sarif` for Info findings. | Nothing, or set `report: { annotations: { minSeverity: Info } }` to annotate Info findings again (findings with no file stay out of `results.sarif`). The `security` lock preset does not lock the key. See [Code Scanning annotations](wiki/Policy-cookbook.md#code-scanning-annotations). |
| **13 built-in secret patterns.** A policy without a `secretScan` section is scanned with the 13 patterns of the base policy. A policy that sets `secretScan` keeps its own list. | Repositories whose policy omits `secretScan` (a policy with its own `secretScan` list keeps it): a run can report a `Blocker` `SecretScan` finding for a provider shape that was not scanned before (`jwt` is `Minor`). The `slack-token`, `aws-access-key` and `private-key` patterns match more shapes, and `openai-api-key` is new. | Review the first runs. Rotate a real secret; suppress or exclude a documentation example key. Pull in the pack by name in a policy that has its own list. See [Secret scan](wiki/Secret-scan.md). |
| **PR risk is more precise.** Hotspot churn and blast radius skip documentation, binaries and config-only files, and blast radius resolves imports by module path or qualified name. A function over a per-function limit raises one `PrRisk-FunctionComplexity` finding at its first line. | Anyone who gates on `PrRisk-BlastRadius` or the hotspot finding, or who shows the PR risk tier. The count and the tier can be lower, and the finding appears less often. | Nothing. Re-check a tuned `prRisk` threshold after a few runs. See [Hotspot churn and blast radius](wiki/Policy-cookbook.md#hotspot-churn-and-blast-radius). |
| **Complexity finding ids and messages.** A complexity finding from AST metrics has the id `PrRisk-FunctionComplexity`. The ids `PrRisk-CyclomaticComplexity`, `PrRisk-CognitiveComplexity`, `PrRisk-ConditionalLogic`, `PrRisk-BranchingLogic` and `PrRisk-NestingDepth` come only from the per-file diff proxy. | A repository that suppresses a per-dimension id (policy suppression or `eip-ignore`), and a repository that uses `gate.newFindingsOnly`, because a fingerprint is made from the message. | Name `PrRisk-FunctionComplexity` in the suppression. With `gate.newFindingsOnly`, expect a one-time baseline reset and publish the baseline again from the default branch after the upgrade. See [Baseline for new findings only](cross-repo-consumption.md#10-baseline-for-new-findings-only). |
| **Test expectation recognises more test files.** More file names count as tests (for example `*.cy.ts`, `TestOrder.java`, files under `__tests__`), and a fixture or README under a test path does not. | Repositories with `testExpectation.enabled`. | Nothing. The check stays off until it is enabled. |
| **`testExpectation.stacks`.** `dotnet`, `node`, `python`, `java` and `go` turn the check on without path prefixes. | Optional. A prefix that is set narrows the check. | Add `stacks` to a policy that wants the check. `ReviewHost --init-policy --stack dotnet,python` writes it. See the [Policy cookbook](wiki/Policy-cookbook.md#stacks). |
| **Baseline refuses a non-1.x file.** A baseline whose `schemaVersion` is missing, not a string or not `1.<minor>` is refused: the run continues with one Info `EIP-Config` finding and every finding is new. | Repositories that use `use-baseline` with a baseline from another producer. | Nothing for a baseline that EIP published. See [Schema versioning](schema-versioning.md). |
| **Run summary 1.6 and trend report 1.2.** `run-summary.json` schema 1.6 adds the `Cost` block (`HostDurationMs`, `JobStartedAt`, `JobElapsedMsAtHostEnd`, `ArtefactBytes`), 1.5 adds `Limits` and 1.4 adds `AnalysedFileCount`. `trend-report.json` schema 1.2 adds `ruleHealth`. `findings.json` stays at schema 1.4. All additions are optional properties. | A consumer that matches an exact `run-summary.json` version (1.3 is the version of release 1.2) rejects the new file. A consumer that accepts major version 1 needs no change. <!-- facts: ignore --> | Accept `run-summary.json` 1.6 or match the major version. See [Artefact schemas](artefact-schemas.md) and [Schema versioning](schema-versioning.md). |
| **A sixth review artefact.** Each review run on the Review Host path uploads `<artifact-prefix>-setup-status` (`setup-status.md` and `setup-status.json`) next to the five existing artefacts. | A caller that downloads every artefact of the run, or counts the artefacts. | Nothing, or select the artefacts you read by name. The setup status block also ends the job summary and, when a row needs attention, appears on the first sticky comment. See [Setup status](wiki/Troubleshooting.md#setup-status). |
| **Caller workflow change notice.** When a pull request changes the caller workflow, a file under `.github/workflows/` or `.github/eip/`, or the policy file, the comment and the job summary open with a warning, and the output `caller-workflow-changed` is `true`. It is a signal, not a control, and adds no finding. | Reviewers see a new banner on such pull requests. | Nothing. Keep `CODEOWNERS` with required code owner review as the control. See [the notice](wiki/Adoption-2-Enforce.md#the-caller-workflow-change-notice). |
| **Composite action with a shallow checkout.** With a shallow caller checkout the policy step fetches the base and head commits one commit deep with the job token and fails the run with a message when it cannot (1.2 fetched in full and ignored a failure). Hotspot churn counts the history that was fetched and says so. | Callers of the action with `fetch-depth: 1` or similar, and a token that cannot read the repository contents. | Grant `contents: read` to the job, or check out with `fetch-depth: 0`. See [Checkout depth](cross-repo-consumption.md#checkout-depth-and-cost-limits). |
| **The release carries an arm64 binary.** `eip-review-host-linux-arm64.tar.gz` with its checksum, provenance and SBOM sits next to the `linux-x64` assets, eight assets in all. `fetch-review-host.sh` picks the asset from `RUNNER_ARCH` (`X64` or `ARM64`; any other value is an error). | Callers with `eip-version` on an arm64 runner, including a self-hosted one: the prebuilt binary now runs there. An x64 caller needs no change. | Nothing. A release without the arm64 asset fails an arm64 runner with a message that suggests a build from source (`eip-ref`). See [The architectures](releasing.md#the-architectures). |
| **SBOM per architecture.** Each architecture has its own `eip-review-host-<rid>.cdx.json`, its checksum and an SBOM attestation bound to the archive of that architecture. The `linux-x64` archive and checksum names are unchanged; the SBOM assets and their attestations are new in 1.3 (the 1.2.0 release has none). | Anyone who verifies releases or collects SBOMs. | Nothing, or verify the SBOM as described in Releasing. For the arm64 archive, replace `linux-x64` with `linux-arm64` in the verify commands. See [The SBOM](releasing.md#the-sbom). |
| **Source builds restore in locked mode.** A build from source (`eip-ref` without `eip-version`) and `eip-ai-eval.yml` restore with `RestoreLockedMode`, so a restore that differs from the `packages.lock.json` files fails. | Callers that point `eip-ref` at a fork or a branch that changes a project file without its lock files. A release commit and the default branch are consistent. | Commit the changed `packages.lock.json` files with the project file. See [NuGet lock files](releasing.md#nuget-lock-files). |
| **Rollout kit `--eip-ref` takes only a SHA.** `onboard.sh` writes the latest release tag and its commit by default, `--eip-version <tag>` pins a tag and `--eip-ref <sha>` pins a full 40-character commit SHA, which must be the commit of the named tag. | Scripts that call `onboard.sh --eip-ref <tag>`. | Use `--eip-version <tag>` for a tag. See [Rollout kit](wiki/Organisation-policy.md#rollout-kit). |
| **Bootstrap review reads the base policy secret patterns.** With `eip-ref` empty, the deprecated bootstrap engine scans for the same 13 shapes and raises a `Major` `SECRET_PATTERN_CONFIG` finding when it cannot read them. | Callers that still run the bootstrap engine. | Set `eip-ref` to move to the Review Host. |

## New optional capabilities

These are off until you switch them on, except where a row says otherwise. Add one at a time, in a pull request of its own, starting with its page.

| Capability | Turn it on with | Guide |
|------------|-----------------|-------|
| Fork pull request comment | A `workflow_run` caller of `eip-publish-fork-comment.yml` (`actions: read` and `pull-requests: write`) | [Fork pull requests](wiki/Fork-pull-requests.md) |
| Findings to issues or work items | A caller job of `eip-findings-to-workitems.yml` (`target: issues` or `boards`), never required in a ruleset | [Integrations](integrations.md#findings-to-issues-and-work-items-the-reusable-workflow) |
| Delivery metrics | A caller of `eip-delivery-metrics.yml` (`contents: read`, `actions: read` and `pull-requests: read`; a caller that grants less fails at startup) | [Delivery metrics](wiki/Delivery-metrics.md) |
| Rule health in the trend report | Nothing: the trend report has the table once it runs | [Rule health](wiki/Trend-report.md#rule-health) |
| Self-hosted runners | The `runs-on` input | [Self-hosted runners](cross-repo-consumption.md#self-hosted-runners) |
| Merge queue | The `merge_group` trigger of the caller template. A caller that already lists `merge_group` in `on:` had the review job skipped in 1.2 (a skipped required check passes); in 1.3 the job runs and gates the queue | [Merge queue](cross-repo-consumption.md#merge-queue) |
| Artefact retention and checkout depth | `artifact-retention-days`, `fetch-depth` | [Artefact retention](cross-repo-consumption.md#artefact-retention) |
| Azure DevOps work-item context | The `azure-devops-pat` secret | [Azure DevOps token](cross-repo-consumption.md#9-optional-secrets-ai-and-persistence) |
| Policy commands | `ReviewHost --init-policy`, `ReviewHost --explain-policy` | [Quickstart](quickstart.md#3-add-a-minimal-policy-one-minute) |
| Path exclusion, per-function limits and the PR risk time budget (on by default) | `paths.exclude`, `prRisk.warnIfFunction*Over`, `prRisk.timeBudgetSeconds` are on by default: see [Changes that can affect your gate](#changes-that-can-affect-your-gate) | [Policy cookbook](wiki/Policy-cookbook.md) |

Two items are for the EIP repository only: the performance run (`eip-perf.yml`) and the live verification workflow (`eip-live-verify.yml`, see [Verification status](verification-status.md#running-the-live-checks)). An adopter does nothing for them.

## Check the upgrade

1. Update `uses:`, `eip-ref` and `eip-version` to the release.
2. Open a pull request and check that the run uploads `findings.json` (schema 1.4), `run-summary.json` (schema 1.6) and the `setup-status` artefact, and read the Setup status block of the job summary.
3. Read the first secret scan and PR risk results, as listed above, before you tighten a gate.
4. With `gate.newFindingsOnly`, publish the baseline again from the default branch.
