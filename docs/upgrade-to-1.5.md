# Upgrade to 1.5

1.5.0 changes the layout of the sticky pull request comment, adds two optional policy sections and four report parts that are on by default, analyses files with non-ASCII names, and moves the `run-summary.json` schema to 1.8. No caller that follows the documented contracts has to act. A consumer that compares `SchemaVersion` with one exact value, or that scrapes the comment text, must change; the rows below say how. No input, permission or secret changes, and the new policy rules are off until a policy turns them on. This page lists what changes, who must act and how to switch each new part off.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.4](upgrade-to-1.4.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Who must act

No caller that follows the documented contracts has to act. A consumer that compares `SchemaVersion` with one exact value, or that scrapes the comment text, must change; the rows below say how.

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **`run-summary.json` schema 1.8.** 1.7 adds the `ReviewEffort` object and 1.8 adds `Ai.Redactions.PathNotes`. Both are additive minor versions. | Consumers that read `run-summary.json` and compare `SchemaVersion` with one exact value. Readers that check the major version only, such as the trend report, are unaffected. | Accept any `1.x` version, as [Schema versioning](schema-versioning.md) describes. <!-- facts: ignore --> |
| **New pull request comment layout.** After the marker and the title, the comment has a header line (risk badge and tier, review effort, active findings by severity, gate result, EIP version and short commit), the run line, a findings table, a walkthrough table by area, a collapsed risk section that opens with a plain-English paragraph, a collapsed call view of the changed code and a collapsed list of related pull requests. Two lines that a scraper may match change: `**Risk label:**` reads `**Risk:**`, and the `**Engineering Intelligence**` line sits inside the collapsed "What is EIP?" section. The sticky marker `<!-- REVIEW_HOST_REPORT -->` is unchanged, so the comment is still updated in place. | Tools that scrape the text of the comment. | Read `findings.json` and `run-summary.json` from the run's artefacts instead. Their fields are described in [Artefact schemas](artefact-schemas.md). |
| **New policy keys.** `prHygiene` (title, description and linked work item rules) and `ai.pathNotes` (reviewer notes per path for the AI review) are opt-in. `report.reviewEffort`, `report.walkthrough`, `report.sequenceDiagram` and `report.relatedPullRequests` are on by default and never affect the gate. | Repositories that want the opt-in rules, or that want a shorter comment. | Nothing, unless you want to change the defaults; see [Switch the new parts on or off](#switch-the-new-parts-on-or-off). |
| **Files with non-ASCII names are reviewed.** Files with non-ASCII names are analysed, so findings can appear in them, and `paths.exclude` matches them by their unquoted path. | Repositories with non-ASCII file names. | Review the new findings, or add the paths to `paths.exclude`. With `advisory-only: false` these findings can fail the check. |

## Switch the new parts on or off

| Policy key | Default | To switch it off |
|------------|---------|------------------|
| `prHygiene.title.enabled`, `prHygiene.description.enabled`, `prHygiene.linkedWorkItem.enabled` | Off | Leave the rule out, or set its `enabled` to `false`. See [PR hygiene](wiki/Policy-cookbook.md#pr-hygiene). |
| `ai.pathNotes` | No notes | Leave the list out. Notes are used only when `ai.enabled` is `true` and the policy comes from the base commit. See [AI reviewer notes per path](wiki/Policy-cookbook.md#ai-reviewer-notes-per-path). |
| `report.reviewEffort.enabled` | On | Set it to `false`. `ReviewEffort` is then `null` and the header line has no Effort part. See [Review effort](wiki/Policy-cookbook.md#review-effort). |
| `report.walkthrough.enabled` | On | Set it to `false`. See [Walkthrough](wiki/Policy-cookbook.md#walkthrough). |
| `report.sequenceDiagram.enabled` | On | Set it to `false`. See [Call view of changed code](wiki/Policy-cookbook.md#call-view-of-changed-code). |
| `report.relatedPullRequests.enabled` | On | Set it to `false`. A shallow checkout (`fetch-depth` other than `0`) lists nothing and records a `Report.RelatedPullRequests` analysis limit. See [Related pull requests](wiki/Policy-cookbook.md#related-pull-requests). |

Without an organisation policy, a repository `report` section replaces the whole base section, so a repository policy that sets only one `report` key keeps the other report parts on.

```yaml
report:
  reviewEffort:
    enabled: false
  walkthrough:
    enabled: false
  sequenceDiagram:
    enabled: false
  relatedPullRequests:
    enabled: false
```

## Pin the release

Find the commit of the tag `v1.5.0`:

```bash
gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.5.0 --jq '.object | "\(.type) \(.sha) \(.url)"'
```

If the type is `commit`, the SHA is the commit of the tag. If it is `tag` (an annotated tag), request the printed URL with `gh api <url> --jq .object.sha` to get the commit SHA. For the reusable workflow, set `uses:` and `eip-ref` to the full 40-character commit SHA and `eip-version` to the tag:

```yaml
    uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml@<tag-commit-sha>  # v1.5.0
    with:
      eip-ref: <tag-commit-sha>
      eip-version: v1.5.0
```

For the composite action, pin the step the same way:

```yaml
      - uses: IcodeNet/icode-engineering-intelligence-platform@<tag-commit-sha>  # v1.5.0
        with:
          eip-version: v1.5.0
```

The [rollout kit](wiki/Organisation-policy.md#rollout-kit) writes this pin for you. Details are in [Pin a release and run the prebuilt binary](cross-repo-consumption.md#pin-a-release-and-run-the-prebuilt-binary).

## Check the upgrade

1. Update `uses:` (and, for the reusable workflow, `eip-ref`) and `eip-version` to the release.
2. Open a pull request and check that the review run uploads its artefacts and that the sticky comment opens with the header line. For the composite action, artefacts upload when `upload-artifacts` is `true`, the default.
3. If a tool reads `run-summary.json`, check that it accepts schema 1.8. <!-- facts: ignore -->
