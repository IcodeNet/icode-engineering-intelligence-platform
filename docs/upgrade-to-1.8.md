# Upgrade to 1.8

1.8.0 adds the opt-in AI fix command (`/eip fix`), the opt-in EIP dashboard issue (one living status issue per repository), a runs view and an outcomes view in the dashboard aggregate, and three optional inputs of the review workflow that keep two EIP reviews of one pull request apart: `comment-key`, `sarif-category` and `risk-label`. The `findings.json` and `routing.json` schemas stay at 1.6, the `run-summary.json` schema stays at 1.8 and the `dashboard-record.json` schema stays at 1.0. No required input, permission or secret of the review workflow or the composite action changes, and every new input has a default that keeps the behaviour of 1.7.0. Most callers change only the pin. One change can fail a review that passes on 1.7.0: the row marked **Breaking** says who is affected and what to do. The fleet view of the dashboard aggregate lists file paths and rule ids, which the 1.7.0 page never shows, so the rows marked **Action required** include anyone who shares that page. This page lists what changes, who must act and how to switch each new part off.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.9](upgrade-to-1.9.md) | [Upgrade to 1.7](upgrade-to-1.7.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Who must act

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Action required: the dashboard issue caller grants four permissions.** The job of `eip-dashboard-issue.yml` asks for `contents: read` (check out the repository), `issues: write` (create, edit, reopen and pin the issue), `actions: read` (list the review runs and download their dashboard records) and `pull-requests: read` (list the open pull requests). GitHub checks every job of a called workflow against the permissions the caller grants when the run starts, so a caller that grants fewer fails before any step runs. | Repositories that adopt the dashboard issue, and any caller that grants only `contents: read` and `issues: write`, as a copy of an unreleased early version of the template does. Nobody who pins 1.7.0 or earlier is affected, because those releases do not contain the workflow. | Copy [docs/dashboard-issue-template.yml](dashboard-issue-template.yml), which grants all four, and pin it to 1.8.0. See [EIP dashboard issue](dashboard-issue.md#set-up). |
| **Breaking: the `security` lock preset also locks the AI fix command.** An organisation policy with `lockPresets: [security]` locks `ai.autofix.enabled` (whether `/eip fix` may run) and `ai.autofix.ciFiles` (the list of files that a build, test or CI step runs, which a fix never changes). A lock means a repository policy cannot set the key: the organisation value applies, else the base value, and the base value of `ai.autofix.enabled` is `false`. A repository policy that sets either key, to any value, `false` included, is a lock violation. With `lockViolation: block` in the organisation policy, each violation is a Major `EIP-Policy-Lock` finding that fails a gating review, so a review that passes on 1.7.0 can fail on 1.8.0. With `lockViolation: warn` (the default) it is an Info `EIP-Config` finding (a configuration note) and nothing fails. See [What a violation causes](wiki/Organisation-policy.md#what-a-violation-causes). | Organisations that use the preset with `lockViolation: block` and have a repository policy that carries `ai.autofix.enabled` or `ai.autofix.ciFiles`. Organisations that use the preset and want `/eip fix` in some repositories: a repository policy cannot turn it on. | Remove `ai.autofix.enabled` and `ai.autofix.ciFiles` from repository policies before the upgrade, or set them in the organisation policy instead. To offer the command, set `ai.autofix.enabled: true` (and `ai.enabled: true` with the provider allow-lists) in the organisation policy. See [Lock presets](wiki/Organisation-policy.md#lock-presets) and [AI fix command](fix-command.md#turn-it-on-in-the-policy). |
| **Action required: the fleet view shows file paths and rule ids.** The Outcomes section of the dashboard aggregate's page lists, for each repository whose records carry details (`dashboard.details`, on by default), at most 50 caught findings with the pull request number, the rule, the severity, the file and line and the outcome; never a message. The 1.7.0 page has counts only and says it never shows files or rules. `data/index.json` holds the same list. | Anyone who shares `site/index.html` or the dashboard repository, for example on GitHub Pages or with people outside the teams of the listed repositories. | Check who can read the dashboard repository and its site. To keep counts only, set `dashboard.details: false` in the policy of each repository (or lock it in the organisation policy); later records then carry counts only and the page counts those repositories under Without details. Records already stored keep their details as written, so their file paths stay in the outcomes list until the records are older than the `days` window of the aggregate, and earlier versions of `data/index.json` stay in the dashboard repository's git history. See [Outcomes](dashboard-aggregate.md#outcomes). |
| **Check: the dashboard aggregate commits on every run.** Each repository has `data/<owner>/<repo>/runs.json`, the newest runs of the review workflow with the time they were listed, and `data/index.json` has schema `1.1` (an added `outcomes` object per repository and fleet totals at the top). Because each run list carries its listing time, every aggregate run on a branch makes a commit, daily with the caller template. | Tools that read `data/index.json` and compare `schemaVersion` with one exact value, and dashboard repositories that expected a commit only when records change. | Accept major version 1 in tools that read the index. The commit per run is expected; the caller template runs daily. See [Dashboard aggregate](dashboard-aggregate.md#runs). |
| **No action: the sticky comment is matched more strictly.** A review updates or deletes only comments that `github-actions[bot]` wrote and whose first line is its marker (the hidden HTML comment `<!-- REVIEW_HOST_REPORT -->`, which GitHub does not show). A comment of a person that quotes the marker is never edited. The comments of 1.7.0 and earlier start with that marker, and the oldest layout, with no marker and the text "EIP Review Report", still counts, so an existing comment is found and updated after the upgrade. | Nobody who posts the review comment with the reusable workflow. | None. To run two EIP reviews on one pull request, give each its own `comment-key`; see [Two reviews on one pull request](cross-repo-consumption.md#two-reviews-on-one-pull-request). |

Everything else in 1.8.0 is optional or applies only to EIP's own repository: the reviews of EIP's pull requests by its newest release and the differential signal (see [EIP reviews itself with its newest release](releasing.md#eip-reviews-itself-with-its-newest-release)), and the fix of the cut release workflow for a large changelog. The [changelog](../CHANGELOG.md) lists every change.

## The new optional parts

| Part | What it does | Off by default? |
|------|--------------|-----------------|
| [AI fix command](fix-command.md) (`eip-fix-command.yml`, `ReviewHost --fix`) | On `/eip fix` in a pull request comment, an AI model proposes fixes for eligible rule-based findings; EIP checks each patch and posts the ones that fit as suggestion comments in one review. It pushes nothing. It never changes files under `.github/` or CI pipeline definitions such as `azure-pipelines.yml`, `.gitlab-ci.yml` and `Jenkinsfile`. Other files that a build, test or CI step runs are protected by the built-in `ai.autofix.ciFiles` list, which a policy can replace; an empty list turns that protection off. It never proposes fixes for secret, security or blocker findings. | Yes. It needs a caller copied from [docs/fix-command-template.yml](fix-command-template.yml), and the policy must set both `ai.enabled: true` and `ai.autofix.enabled: true`. |
| [EIP dashboard issue](dashboard-issue.md) (`eip-dashboard-issue.yml`) | Keeps one status issue per repository, titled `EIP dashboard`, with the repo health scores and the EIP review data (gate trend, risk, findings, baseline debt, suppressions, AI usage and cost, review effort, open pull requests) and a "Needs you now" list. | Yes. It runs only from a caller copied from [docs/dashboard-issue-template.yml](dashboard-issue-template.yml). |
| Runs and outcomes views of the [dashboard aggregate](dashboard-aggregate.md) | The fleet view shows queued, running and failed review runs per repository, and what happened to caught findings: fixed, dismissed, silenced or still open. | No, for a dashboard repository that already runs the aggregate; they come with the upgrade. |
| `comment-key`, `sarif-category` and `risk-label` inputs of `eip-pr-review.yml` | Keep two EIP reviews of one pull request apart: a sticky comment each, a Code Scanning category each (SARIF is the results file format that Code Scanning reads), and one review that decides the `eip-risk-*` label (the pull request label `eip-risk-low`, `eip-risk-medium` or `eip-risk-high` that shows the risk tier EIP gives the change in the pull request list). | Their defaults (empty, `eip-review`, `true`) keep the behaviour of 1.7.0. |

## Switch the new parts on or off

| Policy key or input | Default | To switch it off |
|---------------------|---------|------------------|
| `ai.autofix.enabled` | `false` | Leave it unset or `false`. `ReviewHost --fix` then refuses before any model call with the reason `autofix-disabled`. With `ai.enabled: false` the reason is `ai-disabled`. |
| AI fix command caller | Absent | Do not add the caller, or delete it. |
| `ai.autofix.maxFiles`, `ai.autofix.maxChangedLines`, `ai.autofix.lineWindow` | 5 files, 100 changed lines, 3 lines either side of the finding | Lower them to make each fix smaller; each stays within its hard maximum (20 files, 800 lines, 10 lines). |
| Dashboard issue caller | Absent | Do not add the caller, or delete it. To see the body without writing the issue, set `dry-run: true`. |
| `pin` input of `eip-dashboard-issue.yml` | `true` | Set it to `false` to leave the issue unpinned. |
| `render` input of `eip-dashboard-aggregate.yml` | `true` | Set it to `false` to commit the dataset without `site/index.html`. The runs and outcomes data are still written to the dataset. |
| `dashboard.details` | On | Set it to `false` to keep later dashboard records to counts, so the outcomes list of the fleet view leaves that repository out once its stored records with details are older than the `days` window. |
| `comment-key` input | Empty | Leave it empty: the marker stays `<!-- REVIEW_HOST_REPORT -->`. |
| `sarif-category` input | `eip-review` | Leave it at the default. |
| `risk-label` input | `true` | Set it to `false` to apply no `eip-risk-*` label from this review. |

```yaml
ai:
  autofix:
    enabled: false
dashboard:
  details: false
```

## Pin the release

Find the commit of the tag `v1.8.0`:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.8.0 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. For the reusable workflow, set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.8.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.8.0
```

For the composite action, pin the step the same way:

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.8.0
        with:
          eip-version: v1.8.0
```

Pin the baseline command caller, the dashboard aggregate caller, the repo health caller, the dashboard issue caller and the AI fix command caller to the same commit. The AI fix command also needs `eip-version: v1.8.0`, and every job checks that `eip-ref` is the commit of that tag. The [rollout kit](wiki/Organisation-policy.md#rollout-kit) writes the review pin for you. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## Check the upgrade

1. Update `uses:` (and, for the reusable workflow, `eip-ref`) and `eip-version` to the release.
2. Open a pull request and check that the sticky comment is updated in place, not posted a second time, and that the Code Scanning annotations and the `eip-risk-*` label appear as before.
3. If the repository runs the dashboard issue, run it once from the **Actions** tab. A failure at startup that names a permission means the caller does not grant the four permissions in the first row of [Who must act](#who-must-act).
4. If the organisation uses `lockPresets: [security]`, remove the two keys from repository policies first, then check a review for an `EIP-Config` or `EIP-Policy-Lock` finding that names `ai.autofix.enabled` or `ai.autofix.ciFiles`.
