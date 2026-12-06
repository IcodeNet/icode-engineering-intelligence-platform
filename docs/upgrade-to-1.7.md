# Upgrade to 1.7

1.7.0 adds `dashboard-record.json`, a compact record of each run, with the reusable dashboard aggregate workflow and its fleet view that gather those records across an organisation, and a reusable repo health workflow with a one-file caller. It binds the `/eip` commands to the run of the review workflow. The `findings.json` and `routing.json` schemas stay at 1.6 and the `run-summary.json` schema stays at 1.8. No input, permission or secret of the review workflow or the composite action changes. Most callers change only the pin. One change can refuse `/eip` commands that worked before; the row marked **Breaking** says who is affected and what to do. This page lists what changes, who must act and how to switch each new part off.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.8](upgrade-to-1.8.md) | [Upgrade to 1.6](upgrade-to-1.6.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Who must act

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Breaking: `/eip` commands read findings only from an unchanged review workflow.** The baseline command workflow reads the findings artefact only from a completed `pull_request` run of the review workflow named by the new `review-workflow` input (default `.github/workflows/eip-review.yml`, the name in [docs/workflow-template.yml](workflow-template.yml)), for this pull request into the default branch, on its head commit, and only when that workflow file has the same blob on the head commit and on the run's base commit as on the default branch. The reading job also gets `contents: read`, which the permissions of the caller template already grant. | Repositories that call `eip-baseline-command.yml` and whose review caller workflow has another path: every `/eip` command is refused with a reply that names the review workflow. Pull requests that edit the review workflow, or that target another branch: `/eip` commands are refused. | Set `review-workflow` in the baseline command caller to the path of the review caller workflow, for example `.github/workflows/quality.yml`, and pin the caller to 1.7.0 as [docs/baseline-command-template.yml](baseline-command-template.yml) does. A push ruleset on `.github/workflows/**` closes the two routes that remain. See [Baseline decisions](baseline-decisions.md#who-can-run-a-command). |
| **New artefact: `dashboard-record.json`.** Each run writes it next to `run-summary.json`. The reusable workflow uploads it as `<artifact-prefix>-dashboard-record` with the retention of `artifact-retention-days`, and the composite action uploads it when `upload-artifacts` is `true` and exposes the new `dashboard-record-path` output. Its `details` list holds every finding with the same redacted message as `findings.json`, and no message for a secret finding. | Tools that list the artefacts of a run and expect a fixed set, and repositories that watch artefact storage. | Accept the extra artefact. To keep counts only, set `dashboard.details: false` in the policy. See [Dashboard record](dashboard-record.md). |

Everything else in 1.7.0 is optional: the dashboard aggregate workflow and its fleet view, which run only from a caller in a private dashboard repository ([docs/dashboard-aggregate-template.yml](dashboard-aggregate-template.yml)), and the reusable repo health workflow. See [Dashboard aggregate](dashboard-aggregate.md). The [changelog](../CHANGELOG.md) lists every change.

## Move the repo health report to the reusable workflow

A repository that runs a `repo-health.yml` rendered with `render.py` keeps working unchanged. To move to the reusable workflow, replace that file with [docs/repo-health-template.yml](repo-health-template.yml), pin both `<sha>` values to the commit of the tag `v1.7.0` (or of a later release tag, with the comment set to that tag), and delete the repository's copy of `default_report.py` and the step that creates the label; the workflow creates the label and runs the generator from EIP. See [Weekly repo health report](../reporting/repo-health/README.md#set-up-in-two-minutes).

## Switch the new parts on or off

| Policy key or input | Default | To switch it off |
|---------------------|---------|------------------|
| `dashboard.details` | On | Set it to `false`. The record keeps its counts and `details` is `null`. |
| `render` input of `eip-dashboard-aggregate.yml` | On | Set it to `false` to commit the dataset without `site/index.html`. |
| Dashboard aggregate and repo health workflows | Off | They run only in a repository that adds their caller workflow. |

```yaml
dashboard:
  details: false
```

## Pin the release

Find the commit of the tag `v1.7.0`:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.7.0 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. For the reusable workflow, set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.7.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.7.0
```

For the composite action, pin the step the same way:

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.7.0
        with:
          eip-version: v1.7.0
```

Pin the baseline command caller, the dashboard aggregate caller and the repo health caller to the same commit. The [rollout kit](wiki/Organisation-policy.md#rollout-kit) writes the review pin for you. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## Check the upgrade

1. Update `uses:` (and, for the reusable workflow, `eip-ref`) and `eip-version` to the release.
2. Open a pull request and check that the review run uploads its artefacts, `<artifact-prefix>-dashboard-record` included. For the composite action, artefacts upload when `upload-artifacts` is `true`, the default.
3. If the repository uses the `/eip` commands, comment `/eip explain <id>` with a finding id from the sticky comment. A refusal that names the review workflow means `review-workflow` does not match the path of the review caller workflow, as the first row of [Who must act](#who-must-act) says.
