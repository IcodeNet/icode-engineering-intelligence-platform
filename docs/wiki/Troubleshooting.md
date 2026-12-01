# Troubleshooting

[Wiki home](Home.md)

Start with the run log. The Review Host prints which policy files it used, which plugins ran and any configuration warnings; configuration warnings also appear as `EIP-Config` findings in the report. These findings never affect the gate.

## No comment appears

Work through these in order:

1. **Fork pull request.** The comment step is skipped for forks. Read the report in the job summary or the `eip-report` artefact.
2. **Read-only token.** Dependabot pull requests and some organisation defaults give the job a read-only `GITHUB_TOKEN`. Grant `pull-requests: write` in the caller workflow. For Dependabot, either skip the job with `github.actor != 'dependabot[bot]'` in the job `if:` or accept the missing comment.
3. **Missing permission in the caller.** A called workflow gets at most the permissions its caller grants. The caller needs all four: `contents: read`, `pull-requests: write`, `issues: write`, `security-events: write`.
4. **Read-only default token.** The organisation or repository default token is read-only and the caller grants no write permissions. Grant the four permissions in the caller. If the organisation caps the maximum token permission, ask an administrator to allow them.
5. **Draft pull request.** The template skips drafts (`!github.event.pull_request.draft`). Mark the pull request ready for review.

The log line `Sticky comment upsert: head.repo.fork = ...` shows which branch the step took.

## The risk label is missing

The label step needs `issues: write` and a non-fork pull request. A failed label update logs a warning and does not fail the job.

## SARIF upload is skipped or fails

The `Upload SARIF to Code Scanning` step runs only when `eip-ref` is set and the pull request is not from a fork. It continues on error, so a failure never fails the review.

| Symptom | Cause and fix |
|---------|---------------|
| Step skipped | Fork pull request, or `eip-ref` is empty (the bootstrap path writes no SARIF). |
| `Resource not accessible by integration` | The caller does not grant `security-events: write`, or the token is read-only. |
| Code Scanning is not enabled | Enable Code Scanning for the repository. Private repositories need the GitHub feature that provides it for your plan. |
| Warnings about `actions:read` | Harmless. The upload needs only `security-events: write`, and the step does not wait for processing. |
| No annotations on the diff | Check the **Security** tab for the `eip-review` category, then check that the changed lines have findings in `results.sarif`. |

The SARIF file is always available as the `eip-sarif` artefact, so you can inspect it or upload it by another route.

## Policy not picked up

- The log says `Policy overlay: base policy only (no repo override found)`: `policy-path` does not point at a file in the checked-out pull request. The path is relative to the repository root; the default is `.github/eip/policy.yml`.
- The log says `repo overrides:` without your section: the key is misspelt. The sections are `gate`, `architecture`, `secretScan`, `testExpectation`, `prRisk`, `suppressions`, `plugins`, `ai`, `persistence`, `crossRepo`, `businessContext` and `incidentFeedback`.
- A rule stopped working after you added a section: the section replaces the base section as a whole. A `secretScan` section needs `patterns`; `testExpectation`, `crossRepo`, `ai`, `persistence`, `businessContext` and `incidentFeedback` need `enabled: true`. See [Policy cookbook](Policy-cookbook.md#how-the-overlay-works).
- The overlay is off: `EIP_POLICY_OVERLAY=false` makes the host read only your file.
- The policy is not valid YAML: validate it with a YAML parser before you push.
- An Info `EIP-Config` note says `Repository policy: the file in the pull request checkout is not read`: the policy file is part of the pull request checkout (`policy-source: head` or `head-fallback`, or an unrecognised source), so the host reads it only when no part of its path is a symbolic link, it is a regular file and it is at most 256 KB. The note gives the reason. With `advisory-only: true` the run uses the EIP base policy. With `advisory-only: false` the run fails: the host writes the artefacts, prints `EIP gate failed` with the reason and exits 1, because a gating run does not fall back to the base policy. Fix the policy file (a regular file, not a link, under 256 KB) and re-run. A policy read from the base commit (`policy-source: base`) is not checked.

## Some changed files are not read

An Info `EIP-Config` note says `Safe file reads: N changed file(s) were not read`, with a count for each reason: a symbolic link (or a file under one) and a file larger than 2 MB. A run shows this one combined note, however many checks skipped a file, and each file counts once.

- The secret scan reads the unified diff, so the diff path is not affected by file size or links. When no diff is available (a run without base and head commits), the scan falls back to reading the changed files and does not read files over 2 MB or symbolic links, so a secret in one of them is not reported on that path.
- Custom rules in whole-file mode, the inline `eip-ignore` scan, the architecture boundary check and AST metrics skip the same files.
- To have a file read, replace the symbolic link with a regular file or keep the file under 2 MB.

## The gate does not fail the job

The job fails only when both switches allow it and an active finding reaches the threshold:

- `gate.advisoryOnly` in the policy is `false`.
- `advisory-only` in the caller workflow is `false`.
- The worst active finding is at or above `gate.failThreshold`.
- The finding is not suppressed, not from an AI plugin and not from a plugin marked `advisoryOnly: true`.

`run-summary.json` shows `GatePassed`. See [Adoption 2](Adoption-2-Enforce.md#how-the-gate-works).

## The gate fails unexpectedly

- Open the report and read the worst finding.
- A `PluginFailure` finding (`Major`) means a plugin crashed or exceeded `gate.pluginTimeoutSeconds` (default 30). Check `PluginOutcomes` in `run-summary.json`: `failure` or `timeout`. Raise the timeout for a large repository.
- An `ArchitectureBoundary` finding in `substring` mode is a text match. Check that `toPrefix` is not a common substring, or set `architecture.matchMode: imports` to match import statements only. A finding in `imports` mode names the resolved import in its message.

## EIP ref and version pinning

- **Use one value in two places.** `uses: ...@<ref>` selects the workflow file; `eip-ref: <ref>` selects the Review Host that is built. Set both to the same full commit SHA or tag.
- **Use a full SHA.** A short SHA does not resolve in `uses:`.
- **Do not use a branch in production.** A branch moves with every EIP commit, so two runs of the same pull request can behave differently.
- **Check what ran.** The step `Log EIP ref and commit` prints `EIP ref (input)` and `EIP commit SHA`.
- **Empty `eip-ref` runs the bootstrap path.** The workflow then runs a smaller Python check from the EIP `master` branch and does not build the Review Host. It covers policy file presence, test expectation, secret scan and architecture only: no risk dimensions, no AI review and no SARIF upload. Set `eip-ref` for the full host.

## Checkout of EIP fails with exit code 128

The EIP repository is private, or in an organisation that the run's token cannot read. Pass a read-only token as `eip-repo-token` under `secrets:`. See [cross-repo-consumption.md](../cross-repo-consumption.md#5-cross-organisation-token).

## Build of the Review Host fails

- The workflow installs the .NET SDK `10.0.x`. A runner without outbound access to the NuGet feed cannot restore packages.
- The EIP checkout is built from the runner temp directory on purpose. Do not move it back into the workspace.

## AI review or persistence does nothing

- Secrets are not available to fork pull requests. Dependabot pull requests read Dependabot secrets, not Actions secrets.
- The log says `AICodeReview: skipped (no AZURE_AI_ENDPOINT / AZURE_AI_KEY)`: pass `azure-ai-endpoint` and `azure-ai-key` under `secrets:`.
- The log says `disabled in policy`: set `ai.enabled: true` in a complete `ai` section.
- HTTP 404 `DeploymentNotFound`: set the `azure-ai-deployment` secret or `ai.deployment` to your deployment name.
- A configuration warning `Persistence enabled in policy but AZURE_STORAGE_CONNECTION_STRING not set`: pass `azure-storage-connection-string`. The upload needs both `persistence.enabled: true` and the connection string; with persistence off the host logs that the connection string is ignored.

## Reviewer requests fail

Reviewer requests run only when `request-reviewers: true` and the pull request is not from a fork. The author is never requested, and at most five reviewers are requested. If GitHub rejects the request (HTTP 422), the step logs the status. Check that `routing.json` lists logins or teams that can be requested, and check your `CODEOWNERS` file.

## Where is each artefact?

| Artefact | Workflow artefact (prefix `eip`) | Other places |
|----------|----------------------------------|--------------|
| `findings.json` | `eip-findings` | Blob container, when persistence is on |
| `report.md` | `eip-report` | Sticky comment, job summary |
| `results.sarif` | `eip-sarif` | Code Scanning |
| `routing.json` | `eip-routing` | |
| `run-summary.json` | `eip-run-summary` | Blob container, when persistence is on |

Download one with `gh run download <run-id> -n eip-run-summary`. Workflow artefacts are kept for 14 days.
