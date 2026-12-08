# Upgrade to 1.9

1.9.0 redesigns the weekly repo health report (delivery flow, blockages, quality and stability, and two scores), adds version currency and setup checks to the EIP dashboard issue, adds the opt-in dashboard controls issue with its controls workflow, which starts workflows and opens one-change policy pull requests from ticked boxes, and adds a "Since last review" block to the sticky comment. The `findings.json` and `routing.json` schemas stay at 1.6, the `run-summary.json` schema stays at 1.8, the `dashboard-record.json` schema stays at 1.0 and `trend-report.json` stays at 1.2. No required input, permission or secret of the review workflow or the composite action changes. One change fails a run that passes on 1.8.0: the row marked **Breaking** says who is affected and what to do. This page lists what changes, who must act and how to switch each new part off.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.10](upgrade-to-1.10.md) | [Upgrade to 1.8](upgrade-to-1.8.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Who must act

A caller is the short workflow file in your repository that calls an EIP reusable workflow with `uses:` and pins its release.

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Breaking: the repo health caller grants four permissions.** `eip-repo-health.yml` has a second job, `flow`, that reads pull requests, workflow runs and EIP review results with `contents: read`, `pull-requests: read` and `actions: read`. GitHub checks every job of a called workflow against the permissions the caller grants when the run starts, so a caller that grants only `contents: read` and `issues: write` fails before any step runs, and no report is published. | Every repository that runs the reusable repo health workflow (`eip-repo-health.yml`) from a caller copied from the 1.7.0 or 1.8.0 template. A repository on the legacy rendered workflow (`render.py`) is not affected. | Add `pull-requests: read` and `actions: read` when you move the pin; see [The repo health caller](#the-repo-health-caller). |
| **Action required: the controls caller grants four permissions.** The `act` job of `eip-dashboard-controls.yml` asks for `contents: write` and `pull-requests: write`, to push the branch of a setting box and open its pull request, besides `issues: write` and `actions: write`. A caller that grants less fails every run at startup. | Only a controls caller copied from an unreleased early version of the template, which granted `contents: read`, `issues: write` and `actions: write`. Nobody who pins 1.8.0 or earlier is affected, because those releases do not contain the workflow. | Copy [docs/dashboard-controls-template.yml](dashboard-controls-template.yml), which grants all four; see [The controls caller](#the-controls-caller). |
| **Check: the repo health issue has a new layout and title.** With the reusable workflow and the built-in report, the issue opens with a headline, two scores (**Delivery health** and **Repo hygiene**) and the Delivery flow, Blockages, and Quality and stability sections, and its title reads `Repo health: <repo> (delivery <score>/100, hygiene <score>/100)`, with `n/a` for a score that cannot be worked out, instead of `Repo health: <repo> (<score>/100)`. | Tools or people that read the issue text or match its title. A caller with its own `report-command` keeps its own report. | Read the week's numbers from `repo-health-week.json` (the `repo-health-week` artefact, also kept in the issue body as a hidden block) instead of the issue text; see [The repo health week document](repo-health-week.md). `close-previous` matches the label, not the title, so last week's issue is still closed. |
| **Check: the sticky comment carries a "Since last review" block.** The sticky comment is the one pull request comment that EIP edits in place on every run instead of posting a new one. On a pull request run of the reusable workflow, `report.md` and the sticky comment carry a collapsed block after the header and run link: the commits, files and findings since the last commit EIP reviewed on the same pull request. It is display only and never changes a finding or the gate. In a private repository without the `baseline-token` secret, the block is one line that says the earlier run could not be read. | Tools that read the comment or `report.md` by position. Private repositories that want the full block. | Nothing, or pass `baseline-token` (a token with Actions read) to the review caller for the full block in a private repository. To leave it out, set `report.sinceLastReview.enabled: false`. See [Since last review](wiki/Policy-cookbook.md#since-last-review). |
| **Check: the trend report shows no Resolved row, and `baseline.resolved` is deprecated.** The Baseline comparison section of the Markdown and HTML trend reports shows New and Existing only. `baseline.resolved` in `trend-report.json` is still written in schema 1.2, with the same value, but it is not a count of findings fixed: it adds up, once per pull request run, every baseline finding the run did not report, including findings in files the pull request did not touch. A later major version of `trend-report.json` may remove it. | Tools and dashboards that read `baseline.resolved` or the Resolved row as "findings fixed". | Stop reading it as fixes. There is no replacement: no EIP report counts the baseline findings that pull requests fixed. The `outcomes` section counts findings raised during a pull request that its last run no longer reports. See [Baseline comparison](wiki/Trend-report.md#baseline-comparison) and [Deprecation notice](schema-versioning.md#deprecation-notice). <!-- facts: ignore --> |

Everything else in 1.9.0 is optional or applies only to EIP's own repository, such as the live self-test of the AI fix command (below). The [changelog](../CHANGELOG.md) lists every change.

### The repo health caller

Before (a caller copied from the 1.7.0 or 1.8.0 template):

```yaml
permissions:
  contents: read # check out the repository
  issues: write  # create the label, open the issue, close last week's issue

jobs:
  repo-health:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-repo-health.yml@<1.8.0-tag-commit-sha> # v1.8.0
    with:
      eip-ref: <1.8.0-tag-commit-sha>
```

After:

```yaml
permissions:
  contents: read      # check out the repository
  pull-requests: read # read pull requests for the delivery flow and blockages
  actions: read       # read workflow runs and EIP review results: CI pass rate, flaky runs, findings
  issues: write       # create the label, open the issue, close last week's issue

jobs:
  repo-health:
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-repo-health.yml@<tag-commit-sha> # v1.9.0
    with:
      eip-ref: <tag-commit-sha>
```

The `flow` job gets the three read scopes and the `health` job keeps `contents: read` and `issues: write`. The new numbers come from the GitHub REST API only, with no AI and no cost, within a budget of 300 calls per run. The report reads the `eip-run-summary` artefacts of merged pull requests for the new EIP findings, so keep the review's artefacts for 35 days or more (`artifact-retention-days` of the review caller), and set `review-artifact-prefix` when the review caller sets another `artifact-prefix`. See [the weekly repo health report](../reporting/repo-health/README.md#set-up-in-two-minutes).

### The controls caller

Before (a copy of an unreleased early template):

```yaml
permissions:
  contents: read
  issues: write
  actions: write
```

After:

```yaml
permissions:
  contents: write       # read the review caller and the policy files; push the branch of a setting box's pull request
  issues: write         # reply on the controls issue
  actions: write        # start the dashboard issue workflow and the review workflow by hand
  pull-requests: write  # open the one-change policy pull request of a setting box (a person merges it)
```

The `check` job of the called workflow uses `contents: read` only; the write scopes go to the `act` job. See [Upgrade: the pull request permissions](dashboard-controls.md#upgrade-the-pull-request-permissions).

## The new optional parts

| Part | What it does | Off by default? |
|------|--------------|-----------------|
| [Controls issue](dashboard-issue.md#controls-issue) (`controls: true` of `eip-dashboard-issue.yml`) | Beside the status issue, keeps a second issue, **EIP dashboard controls**, with one list of checkboxes, the current policy settings in plain words and each AI secret shown only as present or missing. The six AI secrets of the review workflow are optional secrets of the dashboard issue workflow; only whether each is set is read, never its value. Until a controls caller exists, the issue says that ticking a box does nothing. No permission is added to the dashboard issue caller. | Yes. Set `controls: true` in the dashboard issue caller, and uncomment the `secrets:` block of [the template](dashboard-issue-template.yml) with the same secrets that your review caller passes. |
| [Controls workflow](dashboard-controls.md) (`eip-dashboard-controls.yml`, caller [docs/dashboard-controls-template.yml](dashboard-controls-template.yml) on `issues: edited`) | Acts on a tick by a person with write or admin permission: **Rebuild the dashboard now** starts the dashboard issue caller, **Refresh the baseline** starts the review caller on the default branch, and EIP replies on the issue with a link to the run, or why the tick was refused, with the reason code in brackets. It never edits the issue body and never merges, approves or turns on auto-merge. Pin the same release as the dashboard issue caller, otherwise every tick is refused as not matching the current data. | Yes. It needs the caller, with the four permissions above. |
| [Setting boxes](dashboard-controls.md#setting-boxes) | A tick on a setting box (AI review on or off, advisory or gating, gate on new findings only, finding details in the dashboard record, the AI provider, the AI model or the hard cost stop per run) opens one pull request from a branch `eip-controls/...` that changes that one value in the repository's policy file and adds a small record file of the tick under `.github/eip/controls/`. A person reviews and merges it. The record holds the login of the person who ticked, which stays in the repository's history once merged. Setting boxes are offered only when pull requests are reviewed under the default branch's policy (`policy-source: base` in the review caller), and a key that the organisation policy locks is shown but not offered. | Yes. They act only with the controls caller and with "Allow GitHub Actions to create and approve pull requests" turned on (see below); without that setting a setting box gets a reply that the setting is off. |
| Repo health redesign, part 1: delivery flow, blockages and two scores | The issue opens with three sentences (delivery, blockages, hygiene) and two scores with traffic lights: **Delivery health**, which loses points by fixed, documented rules, and **Repo hygiene**, the file checks. **Delivery flow** shows merges, cycle time and its stages, merges without review and pull request size for the last 7 days with the 4-week average. **Blockages** lists failing default-branch workflows, stuck pull requests, pull requests waiting for review and dependency updates left open. No login or comment text is collected. | No: it comes with the upgrade of the reusable workflow, after the permission change above. |
| Repo health redesign, part 2: quality and stability | The **Quality and stability** section shows CI runs that passed first time (default branch and pull requests), flaky runs (runs that failed and then passed when run again on the same commit), reverts merged and new EIP findings, each with the 4-week average; five quality rules take points off Delivery health. What was not read is listed under "Limits this week". | No, as above. |
| New optional inputs of `eip-repo-health.yml` | `stuck-after-days` (default 5, 1 to 90): when an open pull request counts as stuck. `review-verdict-pattern` (default: the built-in pattern): a regular expression whose `verdict` group finds a review verdict, such as `READY` or `CHANGES NEEDED`, on the first line of a comment; a slow pattern can hold the job until it times out. `exclude-author-reviews` (default `false`): ignore reviews from the pull request author's own account. `review-artifact-prefix` (default `eip`): the `artifact-prefix` of your review caller. | Their defaults need no change. |
| [Repo health week document](repo-health-week.md) | `repo-health-week.json` (schema `eip-repo-health-week` 1.1) holds the week's scores, flow, blockages, quality and file checks, uploaded as the `repo-health-week` artefact and kept as a hidden block in the issue body. | Written by every run of the built-in report. |
| [Version currency](dashboard-issue.md#version-currency) (how far the EIP release you pin is behind the latest one) and [setup checks](dashboard-issue.md#setup-checks) of the dashboard issue | Two collapsed sections of the status issue: the EIP release that the review caller pins against the latest release, every workflow file that calls EIP, and five checks of the setup (pins, the same release everywhere, the review caller's permissions, the baseline and a push ruleset on `.github/workflows/**`). "Needs you now" lists a review pin a minor release or more behind, or behind a release with a Security heading, and each failed check. No permission is added. | No, for a repository that already runs the dashboard issue; they come with the upgrade. |
| [Since last review](wiki/Policy-cookbook.md#since-last-review) | See the row in [Who must act](#who-must-act). | On by default; `report.sinceLastReview.enabled: false` turns it off. |

### Allow GitHub Actions to create and approve pull requests

The setting boxes open pull requests with the workflow's token, which needs the setting "Allow GitHub Actions to create and approve pull requests" (Settings, Actions, General, Workflow permissions) in the repository or its organisation. EIP only creates pull requests with it and never approves one. **Know what the setting allows:** it applies to the whole repository, or to every repository of the organisation when set there, and lets every workflow whose token has `pull-requests: write` approve pull requests too. Such an approval can count towards the number of approving reviews that branch protection or a ruleset requires, but never as a code owner's review. Before you turn it on, require a code owner's review for the policy file (a `CODEOWNERS` entry with "Require review from Code Owners", or a ruleset on the policy path), and check which other workflows in the repository grant `pull-requests: write`. See [Set up](dashboard-controls.md#set-up).

### The live self-test of the AI fix command

`.github/workflows/eip-fix-self-test.yml` runs the released proposal path of `/eip fix` end to end in EIP's own repository, started by hand on the default branch: a throwaway pull request with two synthetic files, one AI fix suggestion that must be posted, and one finding in a CI pipeline file that must be refused. It tests the release that its `eip-version` input names, by default the release that EIP's own review pins. It needs a GitHub App and the `eip-fix-self-test` environment of EIP's repository, and an adopter's repository does not run it. See [Live self-test](fix-command.md#live-self-test).

## Switch the new parts on or off

| Policy key or input | Default | To switch it off |
|---------------------|---------|------------------|
| `controls` input of `eip-dashboard-issue.yml` | `false` | Leave it unset or `false`. An existing controls issue is left as it is; close it by hand. |
| Controls caller | Absent | Do not add the caller, or delete it. The next rebuild then says again that ticking a box does nothing. |
| "Allow GitHub Actions to create and approve pull requests" | Off | Leave it off: the workflow boxes still act, and each setting box gets a reply that the setting is off. |
| `report.sinceLastReview.enabled` | `true` | Set it to `false`. |
| `stuck-after-days`, `review-verdict-pattern`, `exclude-author-reviews`, `review-artifact-prefix` | 5, the built-in pattern, `false`, `eip` | Leave them unset. The delivery flow sections cannot be switched off in the reusable workflow; a caller that wants the file checks only can run its own `report-command` ([Advanced: your own generator](../reporting/repo-health/README.md#advanced-your-own-generator)). |

```yaml
report:
  sinceLastReview:
    enabled: false
```

## Pin the release

Find the commit of the tag `v1.9.0`:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.9.0 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. For the reusable workflow, set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.9.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.9.0
```

For the composite action, pin the step the same way:

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.9.0
        with:
          eip-version: v1.9.0
```

Pin the baseline command caller, the dashboard aggregate caller, the repo health caller, the dashboard issue caller, the controls caller and the AI fix command caller to the same commit. The AI fix command also needs `eip-version: v1.9.0`, and every job checks that `eip-ref` is the commit of that tag. The setup check "Every EIP workflow call pins the same release" of the status issue shows a caller left behind. The [rollout kit](wiki/Organisation-policy.md#rollout-kit) writes the review pin for you. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## Check the upgrade

1. Update `uses:` (and, for the reusable workflow, `eip-ref`) and `eip-version` to the release.
2. Add `pull-requests: read` and `actions: read` to the repo health caller, then run it once from the **Actions** tab. The template's `workflow_dispatch` has no inputs, so the tab offers no dry run: add `dry-run: true` under `with:` for the first run, read the report in the job summary and remove the line afterwards, or run it once as it is, which opens this week's issue. A failure at startup that names a permission means the caller does not grant the four permissions of [The repo health caller](#the-repo-health-caller).
3. Push a second commit to an open pull request and check that the sticky comment shows the "Since last review" block, or one line with its reason.
4. If the repository runs the dashboard issue, run it once and open the **EIP version** and **Setup checks** sections of the status issue.
5. To try the controls, set `controls: true`, add the controls caller, run the dashboard issue once, then tick **Rebuild the dashboard now** and check that EIP replies on the controls issue with a link to the run.
