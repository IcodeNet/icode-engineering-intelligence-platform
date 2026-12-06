# Upgrade to 1.6

1.6.0 adds the `/eip dismiss`, `/eip accept` and `/eip explain` commands with the baseline decisions file, three report blocks that are on by default, SARIF suppressions, stricter trust checks for policy and baseline files, and the secret handling of ingested secret-scanner findings. It moves the `findings.json` and `routing.json` schemas to 1.6. The `run-summary.json` schema stays at 1.8. Most callers change only the pin. Two changes can fail a check that passed before; the rows marked **Breaking** say who is affected and what to do. This page lists what changes, who must act and how to switch each new part off.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.5](upgrade-to-1.5.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Who must act

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Breaking: policy and baseline paths that lead into the checkout are refused.** A repository policy path with a `..` component that leads into the pull request checkout, or a path outside the checkout that a symbolic link leads into it, is refused. An organisation policy, a baseline decisions file or a baseline file whose path leads into the checkout is refused too. | Callers with `policy-source: head` or `head-fallback`, and local runs or custom pipelines with no recognised policy source, whose policy path is spelled with `..` or passes through a link into the checkout. With `policy-source: base`, the default, the policy is written outside the checkout and is not affected. The refusal of an organisation policy, a baseline decisions file or a baseline file affects only a setup that reaches one of them through a link or a `..` into the checkout. These files already had to sit outside the checkout (the reusable workflow and the composite action write them under `runner.temp`), so few setups are affected. | Name the policy file by its plain path inside the checkout, for example `.github/eip/policy.yml`. Keep the organisation policy, decisions and baseline files at a path outside the checkout that no link leads into it. A refused policy fails a gating run and makes an advisory run use the EIP base policy, with an Info `EIP-Config` note that names the reason. |
| **Breaking: ingested secret-scanner findings gate like `SecretScan`.** A result of a secret scanner read through SARIF ingest (a source with `secrets: true`, a known scanner name, or a rule or result tagged `secret`) is a secret finding. `gate.newFindingsOnly` does not exempt it, a recorded dismissal never applies to it and an `eip-ignore-file` marker does not suppress it. | Repositories that ingest a secret scanner from a source with `advisory: false` and use `gate.newFindingsOnly`: a secret finding that is in the baseline gates by its severity, so a check that passed can fail. | Remove the secret and rotate it, or suppress the finding with a policy suppression, read from the base commit. See [Secret scanners](wiki/Ingest-scanner-results.md#secret-scanners). |
| **`findings.json` and `routing.json` schema 1.6.** 1.5 adds `SuppressionSource: decision` and `decidedBy` for a dismissed finding, and 1.6 adds `secret` on an ingested secret finding. Both are additive minor versions. | Consumers that read `findings.json` or `routing.json` and compare `SchemaVersion` with one exact value. Readers that check the major version only, such as the trend report, are unaffected. | Accept any `1.x` version, as [Schema versioning](schema-versioning.md) describes. |
| **Interface-change findings name their files.** `PrRisk-InterfaceChangeRisk` is one `Minor` finding per file with public interface changes instead of one finding for the whole pull request. | Repositories that use `gate.newFindingsOnly`: the file-less finding in the baseline shows as resolved and the per-file findings show as new once. With `gate.failThreshold: Minor` they can fail the check. | Publish the baseline again from the default branch. |
| **Baseline decisions are read by default.** The new `decisions-path` input (default `.github/eip/baseline-decisions.json`) of the reusable workflow and the composite action reads the decisions file from the base commit. A missing file reads no decisions and never fails the step. | Repositories that keep a file at that path for another purpose. | Set `decisions-path` to an empty value, or to the path of the decisions file. |
| **Action required: `/eip` commands read findings only from an unchanged review workflow.** The baseline command workflow reads the findings artefact only from a completed `pull_request` run of the review workflow named by the new `review-workflow` input (default `.github/workflows/eip-review.yml`), for this pull request into the default branch, on its head commit, and only when that workflow file has the same blob on the head commit and on the run's base commit as on the default branch. This applies from the first release after 1.6.0. | Repositories that call `eip-baseline-command.yml` and whose review caller workflow has another path: every `/eip` command is refused with a reply that names the review workflow. Pull requests that edit the review workflow, or that target another branch: `/eip` commands are refused. | Set `review-workflow` in the baseline command caller to the path of the review caller workflow, for example `.github/workflows/quality.yml`. See [Baseline decisions](baseline-decisions.md#who-can-run-a-command). |
| **New report blocks.** `report.md`, and so the sticky comment, carries a collapsed "Pre-merge checks" table when a `prHygiene` rule is on, a collapsed "Prompt for AI agents" block and a collapsed "Review details" block at the end. A very long comment has its Findings list cut at a whole entry, with one line that says how many entries are left out. The sticky marker `<!-- REVIEW_HOST_REPORT -->` is unchanged. | Tools that scrape the text of the comment. | Read `findings.json` and `run-summary.json` from the run's artefacts instead. Their fields are described in [Artefact schemas](artefact-schemas.md). |

Everything else in 1.6.0 is optional: the opt-in baseline command workflow (`eip-baseline-command.yml`, called from the caller in [docs/baseline-command-template.yml](baseline-command-template.yml)), the `secrets` key of an ingest source and the suppressions in `results.sarif`. See [Baseline decisions](baseline-decisions.md) and [EIP commands](eip-commands.md). The [changelog](../CHANGELOG.md) lists every change.

## Switch the new parts on or off

| Policy key or input | Default | To switch it off |
|---------------------|---------|------------------|
| `report.preMergeChecks.enabled` | On (shown only when a `prHygiene` rule is on) | Set it to `false`. See [Pre-merge checks](wiki/Policy-cookbook.md#pre-merge-checks). |
| `report.agentPrompt.enabled` | On | Set it to `false`. See [Prompt for AI agents](wiki/Policy-cookbook.md#prompt-for-ai-agents). |
| `report.reviewDetails.enabled` | On | Set it to `false`. See [Review details](wiki/Policy-cookbook.md#review-details). |
| `decisions-path` input | `.github/eip/baseline-decisions.json` | Set it to an empty value to read no decisions. |
| `/eip` commands | Off | They run only in a repository that adds the caller workflow of the baseline command workflow. |

Without an organisation policy, a repository `report` section replaces the whole base section, so a repository policy that sets only one `report` key keeps the other report parts on.

```yaml
report:
  preMergeChecks:
    enabled: false
  agentPrompt:
    enabled: false
  reviewDetails:
    enabled: false
```

## Pin the release

Find the commit of the tag `v1.6.0`:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.6.0 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. For the reusable workflow, set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.6.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.6.0
```

For the composite action, pin the step the same way:

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.6.0
        with:
          eip-version: v1.6.0
```

The [rollout kit](wiki/Organisation-policy.md#rollout-kit) writes this pin for you. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## Check the upgrade

1. Update `uses:` (and, for the reusable workflow, `eip-ref`) and `eip-version` to the release.
2. Open a pull request and check that the review run uploads its artefacts and that the sticky comment ends with the "Review details" block. For the composite action, artefacts upload when `upload-artifacts` is `true`, the default.
3. If the run fails with a note that the repository policy is not read, check the policy path as the first row of [Who must act](#who-must-act) says.
4. If a tool reads `findings.json` or `routing.json`, check that it accepts schema 1.6.
