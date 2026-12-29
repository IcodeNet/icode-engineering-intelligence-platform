# Upgrade to 1.10

1.10.0 adds the first wave of pre-merge checks:
- checks on pull request text: linked issue state, a template-aware description check and changes in scope;
- per-check modes and a one-pull-request override;
- a merge risk line;
- a default pull request template and issue forms that repositories can override;
- `/eip recheck` and a rule dry run;
- an opt-in workflow that publishes one GitHub check run per pre-merge check.

It also closes a weakness in the review workflow of 1.9.0, and extends the weekly repo health report. Every new check is off unless your policy turns it on; the exceptions are listed below.

[Changelog](../CHANGELOG.md) | [Upgrade to 1.11](upgrade-to-1.11.md) | [Upgrade to 1.9](upgrade-to-1.9.md) | [Wiki home](wiki/Home.md) | [Cross-repo consumption](cross-repo-consumption.md)

## Who must act

A caller is the short workflow file in your repository that calls an EIP reusable workflow with `uses:` and pins its release.

| Change | Who is affected | What to do |
|--------|-----------------|------------|
| **Security: the review result comes only from the Review Host.** In 1.9.0, in some conditions, a pull request could get a file it committed uploaded as the review run's `run-summary.json`. 1.10.0 writes the Review Host's files to the runner's temporary folder, outside the pull request's checkout, and removes any file of the same name from the checkout before the upload. | Every caller of the reusable review workflow, anything that reads its artefacts (the dashboard, the baseline command, the trend report), and any caller that acts on its outputs `gate-passed` (whether the gate passed), `risk-tier` (the risk level, `Low`, `Medium` or `High`) and `active-findings` (the number of findings not suppressed), all read from `run-summary.json` (see [Outputs](cross-repo-consumption.md#outputs)). | Move the pin to 1.10.0 (see [Pin the release](#pin-the-release)). On a self-hosted runner, update the runner first (next row). The artefact names and contents are unchanged, so nothing else needs to change. |
| **Action required on self-hosted runners: Actions Runner 2.327.1 or later.** The pinned actions now run on Node.js 24, the JavaScript runtime that GitHub Actions supports; GitHub has deprecated Node.js 20, the runtime of the earlier pins. | Self-hosted runners and GitHub Enterprise Server. GitHub-hosted runners already meet this. | Update the runner before you move the pin. See [Self-hosted runners](cross-repo-consumption.md#self-hosted-runners). The updated actions are checkout v7, download-artifact v8, upload-artifact v7, setup-dotnet v6 and github-script v9. |
| **Check: the comment shows a merge risk line.** `report.mergeRisk.enabled` is on by default, so `report.md` and the sticky comment (the one pull request comment that EIP edits in place on every run) carry one line with a level from `Minimal` (nothing found) to `Critical` (do not merge), and the reusable workflow sets the outputs `merge-risk` and `merge-risk-sha`. | Every caller. | Nothing, or set `report.mergeRisk.enabled: false` in the policy to hide it ([Merge risk](wiki/Policy-cookbook.md#merge-risk)). |
| **Check: the description checks ignore invisible characters.** Every `prHygiene.description` check now reads the description with characters that take up no space on the page removed (the zero-width space, for example). A description padded with them can now be too short for `minLength`. | Repositories with a `prHygiene.description` rule. | Nothing; the check is stricter only for descriptions that look shorter than they count. |
| **Check: the repo health score of a private repository.** In the weekly repo health report and the EIP dashboard issue, LICENSE and CODEOWNERS are not applicable by default in a private repository, so the Repo hygiene score rises when they are missing. | Private repositories with the repo health report or the dashboard issue. | Nothing, or set `not-applicable: none` in the caller to count every check as before. |
| **Action required on copied templates: update their action pins by hand.** A file you copied, rather than called with `uses:`, keeps the action pins it was copied with. | Repositories that copied a repo health template, the daily delivery digest template, the Teams playbook, the GitHub Pages example in [Dashboard aggregate](dashboard-aggregate.md) or an example in [Cross-repo consumption](cross-repo-consumption.md). | Change the `actions/*` lines in those files to the pins listed in the [changelog](../CHANGELOG.md). A caller copied from `docs/workflow-template.yml` needs nothing more than the new EIP pin. |

Everything else in 1.10.0 is optional. The [changelog](../CHANGELOG.md) lists every change.

## The new optional parts

Each part is off until you turn it on.

- **Pre-merge checks on the pull request text** ([Pre-merge checks](wiki/Policy-cookbook.md#pre-merge-checks)):
  - `prHygiene.linkedIssue` checks that each issue the pull request closes is open and in the same repository or an allowed one;
  - `prHygiene.description.template` checks the required sections of the pull request template;
  - `prHygiene.scope` checks that the changed files are in the areas the pull request declares.
  Each rule has a mode: `off`, `warning` or `error`.
- **One-pull-request override.** `/eip override <check>@<commit> <reason>` lets an eligible writer, who is not the author, pass one failing check for one commit. It needs `prHygiene.overrides.enabled: true`. Secrets and Blocker findings can never be overridden, and an override keeps the merge risk at `Moderate` or above. See [EIP commands](eip-commands.md#override-a-check-for-one-pull-request).
- **Templates.** The `templates` policy section describes a pull request template and three issue forms.
  - `ReviewHost --render-templates <dir>` writes them.
  - `onboard.sh --templates-from <dir>` adds them to the onboarding pull request.
  - The box "Write the PR template and issue forms" in the controls issue opens a pull request with them; it needs the new controls input `eip-version`.
  - Every run records template drift.
  - A repository's own template wins with `source: repo-file`.
- **`/eip recheck`.** A new opt-in workflow, `eip-recheck-command.yml`, reruns the review of the current head commit, so that an edited title or description is checked again ([EIP commands](eip-commands.md)).
- **Rule dry run.** `ReviewHost --dry-run-pr-hygiene <rule.yml> --title-file <file> --body-file <file>` runs the pull request text checks of a policy file on your own machine, with no network.
- **One check run per pre-merge check.** A new opt-in workflow, `eip-check-runs.yml`, publishes **EIP pre-merge: PR title**, **PR description** and the other checks as separate GitHub check runs, so a ruleset can require one of them. It needs the caller job of `docs/workflow-template.yml` and `report.checkRuns.enabled: true`. Read [Require a single pre-merge check](wiki/Adoption-2-Enforce.md#require-a-single-pre-merge-check) first. In particular, never require the name **EIP pre-merge**, and keep `review-wrote-record` in the caller job. A live run of this workflow with the switch on has not been done yet ([Verification status](verification-status.md)).
- **Repo health report.** It gains repeated issues and hotspots, weekly trends, EIP findings fixed on the default branch, recommended actions and not applicable file checks.

## Pin the release

Move every caller to the commit of the tag `v1.10.0`: `uses:` and `eip-ref`, and `eip-version` where you use the prebuilt Review Host. [Cross-repo consumption](cross-repo-consumption.md) shows how to look up the commit of a tag. The new opt-in workflows (`eip-recheck-command.yml`, `eip-check-runs.yml`, and the `eip-version` input of the controls workflow) are not in 1.9.0, so a caller that adds them must pin 1.10.0 or later.

## Check the upgrade

- The next pull request review runs and posts its comment, with the merge risk line.
- The review artefacts are there under their usual names. Nothing reads a file from the pull request's checkout.
- If you turned on a pre-merge check, its row appears in the **Pre-merge checks** table of the comment.
