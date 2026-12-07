# EIP dashboard controls

The controls workflow, `eip-dashboard-controls.yml`, acts on a tick in the [controls issue](dashboard-issue.md#controls-issue) that the dashboard issue workflow keeps with `controls: true`. When a person ticks a box, it starts the matching existing workflow and replies on the issue with a link to the run it started. It is part 3 of [step 4 of the design note](design/eip-dashboard-issue.md#steps).

Two boxes act:

| Box | What a tick does |
|-----|------------------|
| **Rebuild the dashboard now** (`rerun-health`) | Starts your dashboard issue workflow (`dashboard-workflow`) by hand (a `workflow_dispatch` event) on the default branch, which refreshes both issues. |
| **Refresh the baseline** (`refresh-baseline`) | Starts your review workflow (`review-workflow`) by hand on the default branch. Its `publish-baseline` job runs on that event, because it runs on any event that is not a pull request event, on the default branch, when the caller sets `publish-baseline: true`; it reviews the newest commit and publishes a new baseline (the findings that already exist there, so pull requests are judged on new findings). The box is shown only when your review caller lists `workflow_dispatch` under `on:` and sets `publish-baseline: true`. |

A setting box, such as turning AI review on or off, does not act yet: a tick gets a reply that says so and changes nothing. Setting boxes, which will open a pull request that changes one setting in the policy file, and the **Upgrade EIP** box are a planned part of step 4.

## Set up

1. Turn on the controls issue first: set `controls: true` in your [dashboard issue caller](dashboard-issue-template.yml).
2. Copy [`docs/dashboard-controls-template.yml`](dashboard-controls-template.yml) into your repository as `.github/workflows/eip-dashboard-controls.yml`. It runs on `issues: edited` and grants exactly `contents: read`, `issues: write` and `actions: write`.
3. Replace both `<sha>` with the full commit SHA (the 40-character id of a commit) of the release tag in the comment. Pin the **same release** as your dashboard issue caller: the controls list links to EIP's docs at the pinned commit, so a different commit can render a different list, and every tick is then refused as not matching the current data. The [setup check](dashboard-issue.md#setup-checks) "Every EIP workflow call pins the same release" of the status issue shows a mismatch. `eip-dashboard-controls.yml` is in the first release after 1.8.0.
4. If your review caller or dashboard issue caller has another path, pass `review-workflow` or `dashboard-workflow`.
5. Commit to the default branch. The next rebuild of the dashboard finds the new caller among the workflow files that call EIP (see [Version currency](dashboard-issue.md#version-currency)), marks the boxes that start a workflow as acting (the fact `actions.acting` is true), and redraws the issue without the "ticking one does nothing" warning.

Do not let automation edit the controls issue. A permission check cannot tell a person from an agent or a script that acts with that person's account, so give such automation a separate account without write access. EIP never edits the issue body from this workflow, so a tick stays until the next rebuild redraws the list.

## Inputs

Every input except `eip-ref` is optional.

| Input | Default | What it does |
|-------|---------|--------------|
| `eip-ref` | (required) | The full commit SHA of an EIP release tag, the same SHA as the `uses:` line and as the `eip-ref` of your dashboard issue caller. It supplies the scripts. |
| `eip-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Where `eip-ref` is read from, for a mirror or a fork; the same as for your dashboard issue caller. |
| `review-workflow` | `.github/workflows/eip-review.yml` | The path of your review caller workflow, the same as the `review-workflow` input of your dashboard issue caller. **Refresh the baseline** starts it. |
| `dashboard-workflow` | `.github/workflows/eip-dashboard-issue.yml` | The path of your dashboard issue caller workflow. **Rebuild the dashboard now** starts it. |

The workflow takes no secret and has no output.

## How it works

The workflow has two jobs. Every value reaches a script through environment variables only, the caller's repository is never checked out, and EIP's scripts run from a checkout outside the workspace.

1. **Who and what counts.** The `check` job (`contents: read` only) runs `.github/scripts/eip-dashboard-controls-act.py check`. It ignores, without a reply, an edit whose event has no `changes.body` (a title-only edit), an issue that is not the controls issue (opened by `github-actions[bot]` with `<!-- eip-dashboard-controls v1 -->` on its first line), and a sender that is not a person (a bot or an app, so a reply can never start a loop). It refuses a person when [the permission GitHub reports for that person](https://docs.github.com/en/rest/collaborators/collaborators#get-repository-permissions-for-a-user) is not `write` or `admin` (the maintain role reports `write`).
2. **Untampered controls only.** `.github/scripts/eip-dashboard-controls-issue.py collect` rebuilds the current facts from the default branch through the contents API, as the dashboard rebuild does. Then `eip-dashboard-controls-act.py ticks` runs `newly_ticked` of `.github/scripts/eip_dashboard_controls.py`: the control lines before and after the edit, tick state ignored, must be exactly the list that those facts render, or the whole edit is refused with a reason code. Only boxes that go from unticked to ticked count; a box that was already ticked, or that a person unticks, does nothing. Lines are split on line feeds only, after carriage return and line feed pairs become line feeds.
3. **Acting and replying.** The `act` job (`issues: write` and `actions: write`) receives only control ids of the fixed list and a reason code, and checks them again. For each newly ticked box it starts the workflow on the default branch and asks GitHub for the new run's id, so the reply links that run; a GitHub host that does not return the id still starts the run, and the reply links the workflow's runs page. When a hand-started run of the same workflow is already waiting to start, the reply links it instead of starting another. It then adds one comment, starting with the hidden line `<!-- eip-dashboard-controls-reply v1 -->`, that says who ticked which box and what started, or why the edit was refused, in plain words with the reason code in brackets. A refusal because the list does not match the current data shows the way out: a link to start the dashboard issue workflow by hand, "Untick the box, then tick it again once the list is redrawn", and, if it keeps happening, a reminder to pin the same EIP release in both callers. When the check passed but the current settings could not be read, nothing starts; if a box went from unticked to ticked in the edit (read from the two bodies alone), the reply says so and links the run, and an edit that ticks nothing, such as an untick, gets no reply. It never edits the issue body.
4. **No concurrency group.** GitHub keeps one waiting run per concurrency group and cancels an older waiting run when a newer one queues. A tick exists only in the change of its own edit event, so a cancelled run would lose it silently; each run therefore runs on its own.

Comments made with the run's token start no workflow run, so a reply cannot start this workflow again. A workflow started by hand with the run's token does run.

When a start fails, the reply gives GitHub's answer as an HTTP status code with its meaning: 403, the run's token may not start workflows (the caller must grant `actions: write`); 404, the workflow file is not on the default branch; 422, the workflow's `on:` does not list `workflow_dispatch`, or its `workflow_dispatch` has a required input. A start that cannot reach GitHub at all (a network error) gets its own line, which says the run may not have started and links the workflow's runs page, and any other answer links the run of the controls workflow for details.

## Tests

`.github/scripts/tests/test_dashboard_controls_act.py` covers the event checks (a title-only edit, another issue, a person's issue with the marker, a bot, an app and a reader), the tamper check against rebuilt facts, ticks and unticks, the starts with and without a run id, a waiting run, a failed start, the replies, and a dry run of the three commands end to end against a fake GitHub client, which shows that the issue body is never edited. `.github/scripts/tests/test_dashboard_controls_workflow.py` checks the workflow and the caller template: the trigger, the permissions of each job, pinned actions, values through env only and no concurrency group. The workflow runs only on a real issue edit, so it has no self-test run on pull requests.
