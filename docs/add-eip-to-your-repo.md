# Add EIP to your repository

The setup steps are in the [Quickstart](quickstart.md): a pinned caller workflow, a minimal advisory policy, a pull request and how to read the result. This page lists where each further topic is documented.

Copy-paste workflow: [workflow-template.yml](workflow-template.yml).

## What a run produces

On every pull request:

- **A sticky PR comment** with the findings and a link to the run. One comment, updated in place.
- **A risk label**, one of `eip-risk-low`, `eip-risk-medium` or `eip-risk-high`.
- **Code Scanning annotations** on the diff, from `results.sarif`.
- **Run artefacts**, named from `artifact-prefix`: `<prefix>-findings`, `<prefix>-report`, `<prefix>-routing`, `<prefix>-run-summary`, `<prefix>-dashboard-record`, `<prefix>-sarif` and `<prefix>-setup-status`. A run on the default branch with `publish-baseline: true` uploads `<prefix>-baseline` as well.

## Where each topic lives

| Topic | Page |
|-------|------|
| Pin a release and run the prebuilt binary | [Pin a release](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary) |
| Where the policy is read from, protecting the caller workflow and setting `inlineSuppressions: { enabled: false }` before gating | [Policy location and overlay](cross-repo-consumption.md#8-policy-location-and-overlay), [Adoption 2: Enforce](wiki/Adoption-2-Enforce.md) |
| A private EIP repository or another organisation | [Cross-organisation token](cross-repo-consumption.md#5-cross-organisation-token) |
| Azure DevOps token for work-item context | [Optional secrets: AI and persistence](cross-repo-consumption.md#9-optional-secrets-ai-and-persistence) |
| Merge queue | [Merge queue](cross-repo-consumption.md#merge-queue) |
| Artefact retention for the trend report | [Artefact retention](cross-repo-consumption.md#artefact-retention) |
| Gate on new findings only | [Baseline for new findings only](cross-repo-consumption.md#10-baseline-for-new-findings-only) |
| Fix suggestions on the pull request | [Fixes and suggestions](wiki/Policy-cookbook.md#fixes-and-suggestions) |
| Architecture rules, work-item checks and every other policy section | [Policy cookbook](wiki/Policy-cookbook.md) |
| AI review | [Choose your model provider](wiki/Choose-your-model-provider.md), [AI providers](ai-providers.md), [Azure AI setup](azure-ai-setup.md) |
| A default pull request template and issue forms in many repositories | [Add the pull request template and issue forms](wiki/Organisation-policy.md#add-the-pull-request-template-and-issue-forms) (`onboard.sh --templates-from`), [Templates](wiki/Policy-cookbook.md#templates) |
| Moving from advisory to gating | [Adoption 2: Enforce](wiki/Adoption-2-Enforce.md) |
| Issues, work items and follow-on workflows | [integrations.md](integrations.md) |
| Weekly repo-health report | Copy [repo-health-template.yml](repo-health-template.yml), which calls the reusable `eip-repo-health.yml`; see [Set up in two minutes](../reporting/repo-health/README.md#set-up-in-two-minutes) |
| Something went wrong | [Troubleshooting](wiki/Troubleshooting.md) |

## Worked example

The public repository [IcodeNet/Icode-workshop](https://github.com/IcodeNet/Icode-workshop) runs EIP with rule-based checks only. Its caller workflow is [`.github/workflows/eip-review.yml`](https://github.com/IcodeNet/Icode-workshop/blob/main/.github/workflows/eip-review.yml) and its policy overlay is [`.github/eip/policy.yml`](https://github.com/IcodeNet/Icode-workshop/blob/main/.github/eip/policy.yml). The overlay sets architecture boundaries for browser code and a test expectation for `packages/`.
