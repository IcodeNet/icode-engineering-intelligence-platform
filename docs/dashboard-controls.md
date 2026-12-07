# EIP dashboard controls

The controls workflow, `eip-dashboard-controls.yml`, acts on a tick in the [controls issue](dashboard-issue.md#controls-issue) that the dashboard issue workflow keeps with `controls: true`. When a person ticks a box, it starts the matching existing workflow, or opens a pull request that changes one setting, and replies on the issue with a link to it. It is parts 3 and 4 of [step 4 of the design note](design/eip-dashboard-issue.md#steps).

These boxes act:

| Box | What a tick does |
|-----|------------------|
| **Rebuild the dashboard now** (`rerun-health`) | Starts your dashboard issue workflow (`dashboard-workflow`) by hand (a `workflow_dispatch` event) on the default branch, which refreshes both issues. |
| **Refresh the baseline** (`refresh-baseline`) | Starts your review workflow (`review-workflow`) by hand on the default branch. Its `publish-baseline` job runs on that event, because it runs on any event that is not a pull request event, on the default branch, when the caller sets `publish-baseline: true`; it reviews the newest commit and publishes a new baseline (the findings that already exist there, so pull requests are judged on new findings). The box is shown only when your review caller lists `workflow_dispatch` under `on:` and sets `publish-baseline: true`. |
| **Turn AI review on** or **off** (`ai-enabled=on`, `ai-enabled=off`) | Opens a pull request that sets `ai.enabled` in your policy file. See [Setting boxes](#setting-boxes). |
| **Make the EIP check advisory** or **gating** (`gate-advisory=on`, `gate-advisory=off`) | Opens a pull request that sets `gate.advisoryOnly`. A gating check blocks a merge only once the review caller's `advisory-only` input is also false. |
| **Gate only on new findings** or **on every active finding** (`gate-new-findings-only=on`, `=off`) | Opens a pull request that sets `gate.newFindingsOnly`. |
| **Put finding details in the dashboard record** or **leave them out** (`dashboard-details=on`, `=off`) | Opens a pull request that sets `dashboard.details`. |

The boxes that change the AI provider, the AI model or the hard cost stop (`ai.maxCostPerRun`, whose presets 0.10, 0.25, 0.50 and 1.00 are provisional) do not act yet: a tick gets a reply that says so and changes nothing. They, and the **Upgrade EIP** box, are a planned part of step 4.

## Set up

1. Turn on the controls issue first: set `controls: true` in your [dashboard issue caller](dashboard-issue-template.yml).
2. Copy [`docs/dashboard-controls-template.yml`](dashboard-controls-template.yml) into your repository as `.github/workflows/eip-dashboard-controls.yml`. It runs on `issues: edited` and grants exactly `contents: write`, `issues: write`, `actions: write` and `pull-requests: write`. The `check` job uses only `contents: read`; the write scopes go to the `act` job.
3. For the setting boxes, turn on "Allow GitHub Actions to create and approve pull requests" (Settings, Actions, General, Workflow permissions) in the repository or its organisation. EIP only creates pull requests with it and never approves one. Without it, a setting box gets a reply that the setting is off.
4. Replace both `<sha>` with the full commit SHA (the 40-character id of a commit) of the release tag in the comment. Pin the **same release** as your dashboard issue caller: the controls list links to EIP's docs at the pinned commit, so a different commit can render a different list, and every tick is then refused as not matching the current data. The [setup check](dashboard-issue.md#setup-checks) "Every EIP workflow call pins the same release" of the status issue shows a mismatch. `eip-dashboard-controls.yml` is in the first release after 1.8.0.
5. If your review caller or dashboard issue caller has another path, pass `review-workflow` or `dashboard-workflow`.
6. Commit to the default branch. The next rebuild of the dashboard finds the new caller among the workflow files that call EIP (see [Version currency](dashboard-issue.md#version-currency)), marks the boxes as acting (the fact `actions.acting` is true), and redraws the issue without the "ticking one does nothing" warning.

Do not let automation edit the controls issue. A permission check cannot tell a person from an agent or a script that acts with that person's account, so give such automation a separate account without write access. EIP never edits the issue body from this workflow, so a tick stays until the next rebuild redraws the list.

### Upgrade: the pull request permissions

**Breaking.** The `act` job asks for `contents: write` and `pull-requests: write`. GitHub checks every job of a called workflow against the caller's `permissions:` when the run starts, so a controls caller that grants only `contents: read`, `issues: write` and `actions: write` fails every run at startup, and no box acts or gets a reply. When you move the pin of such a caller to a release with setting boxes, change its `permissions:` to:

```yaml
permissions:
  contents: write
  issues: write
  actions: write
  pull-requests: write
```

as [`docs/dashboard-controls-template.yml`](dashboard-controls-template.yml) shows, and turn on "Allow GitHub Actions to create and approve pull requests" for the setting boxes.

## Setting boxes

A setting box opens one pull request that changes one value in your repository's policy file (`policy-path` of your review caller, `.github/eip/policy.yml` by default) and nothing else. Only the values `true` and `false` of the fixed list above are ever written; nothing typed in the issue becomes a value.

- **Checked again when it acts.** The `act` job reads the facts of the default branch again with `eip-dashboard-controls-issue.py collect`, and refuses the box with a reason code when the policy file cannot be read (`policy-unreadable`), when pull requests are not reviewed under the default branch's policy (`policy-source-not-base`: with `policy-source: head` a change would review itself), when the organisation policy locks the key (`setting-locked`), or when the box is no longer offered, for example because the setting already has that value (`setting-not-offered`).
- **One line changes.** `.github/scripts/eip_dashboard_policy_edit.py` changes only the line of that key, so the file's comments, blank lines and order of keys stay as they are. A key that the section lacks is added at the end of the section. The edited file is read back with the safe YAML reader and must equal the original with only that key set. A file that cannot be edited one line at a time is refused with a reply in plain words, never rewritten whole: mixed line endings or a character that some readers take as a line break (`line-endings`), a section written on one line in braces (`section-not-block`), a section or key that appears twice (`section-repeated`, `key-repeated`), a value that is not one plain word, such as a reference to another part of the file (`value-not-plain`), a file that is not a YAML mapping or is over 256 KB (`not-yaml`, `too-large`), or an edit that does not read back as exactly that one change (`edit-not-verified`). A missing policy file is refused (`policy-file-missing`). A missing section is added only when an organisation policy is in use; without one, a section of the repository policy replaces the whole section of the EIP base policy, so adding one would change other settings too (`section-missing`).
- **Branch and record.** The pull request comes from the branch `eip-controls/<control>-<target>-<yyyy-mm-dd>`, for example `eip-controls/ai-enabled-on-2026-01-31`, into the default branch. Its one commit also adds one new record file per tick, `.github/eip/controls/<control>-<target>-<run id>.json`, never a line appended to a shared file, so two tick pull requests never conflict. The record holds `schema` (`eip-controls-record`), `schemaVersion` (`1.0`), `control`, `target`, `setting` (the policy key), `value`, `policyFile`, `tickedBy` (the person's login), `issue` (the controls issue number), `run` (the id of the controls workflow run), `baseCommit` (the default-branch commit the change starts from) and `date`. Nothing reads it; it keeps the history.
- **Replay.** While a pull request of the same control and target is open, from any day, a tick links it instead of opening another. Once a branch of that name exists, the tick of that day is handled: the reply links the branch and its pull request. To tick the same box again on the same day after closing its pull request, delete the branch first. When two runs race, GitHub refuses the second branch, and that run's reply links the first (`branch-exists`). If GitHub refuses to open the pull request, the run removes the branch it created.
- **People merge.** EIP never merges, approves or turns on auto-merge for these pull requests. The pull request body says who ticked which box, the setting with its value now and after the merge, and what happens next. A pull request opened with the run's token starts no workflows, so its checks start once a reviewer closes and reopens it or pushes a commit to its branch. With the EIP check required, it cannot merge before that.
- **Code owners.** A repository whose ruleset or branch protection requires a review from a code owner for the policy file makes a tick pull request wait for one; EIP adds no approval of its own. EIP's own repository requires a code owner's review for `.github/eip/`, so a tick pull request there waits for a code owner.
- **Never from the issue.** Secrets, such as AI keys and endpoints, are never set from the issue, and a release approval is never a box.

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
3. **Acting and replying.** The `act` job (`issues: write`, `actions: write`, `contents: write` and `pull-requests: write`) receives only control ids of the fixed list and a reason code, and checks them again. For a newly ticked setting box it opens the pull request described under [Setting boxes](#setting-boxes). For each newly ticked box that starts a workflow it starts the workflow on the default branch and asks GitHub for the new run's id, so the reply links that run; a GitHub host that does not return the id still starts the run, and the reply links the workflow's runs page. When a hand-started run of the same workflow is already waiting to start, the reply links it instead of starting another. It then adds one comment, starting with the hidden line `<!-- eip-dashboard-controls-reply v1 -->`, that says who ticked which box and what started, or why the edit was refused, in plain words with the reason code in brackets. A refusal because the list does not match the current data shows the way out: a link to start the dashboard issue workflow by hand, "Untick the box, then tick it again once the list is redrawn", and, if it keeps happening, a reminder to pin the same EIP release in both callers. When the check passed but the current settings could not be read, nothing starts; if a box went from unticked to ticked in the edit (read from the two bodies alone), the reply says so and links the run, and an edit that ticks nothing, such as an untick, gets no reply. It never edits the issue body.
4. **No concurrency group.** GitHub keeps one waiting run per concurrency group and cancels an older waiting run when a newer one queues. A tick exists only in the change of its own edit event, so a cancelled run would lose it silently; each run therefore runs on its own.

Comments made with the run's token start no workflow run, so a reply cannot start this workflow again. A workflow started by hand with the run's token does run.

When a start fails, the reply gives GitHub's answer as an HTTP status code with its meaning: 403, the run's token may not start workflows (the caller must grant `actions: write`); 404, the workflow file is not on the default branch; 422, the workflow's `on:` does not list `workflow_dispatch`, or its `workflow_dispatch` has a required input. A start that cannot reach GitHub at all (a network error) gets its own line, which says the run may not have started and links the workflow's runs page, and any other answer links the run of the controls workflow for details.

## Tests

`.github/scripts/tests/test_dashboard_controls_act.py` covers the event checks (a title-only edit, another issue, a person's issue with the marker, a bot, an app and a reader), the tamper check against rebuilt facts, ticks and unticks, the starts with and without a run id, a waiting run, a failed start, the replies, and a dry run of the three commands end to end against a fake GitHub client, which shows that the issue body is never edited. `.github/scripts/tests/test_dashboard_controls_policy_pr.py` covers the setting boxes: the one-line edit (comments and order kept, CRLF kept, mixed line endings, a lone carriage return, NEL, U+2028 and U+2029, a section on one line, repeated sections and keys, a value that is a reference, a key inside a block scalar, a missing section with and without an organisation policy), the pull request with one change and one record file, the checks at act time (a lock, `policy-source: head`, a box no longer offered, no facts), the replay rules (a repeated tick while its pull request is open, an existing branch, two ticks in quick succession), a refused pull request that removes its branch, and the whole path from `check` to the reply against a fake GitHub client, which shows that nothing is merged or approved and the issue is never edited. `.github/scripts/tests/test_dashboard_controls_workflow.py` checks the workflow and the caller template: the trigger, the permissions of each job, pinned actions, values through env only and no concurrency group. The workflow runs only on a real issue edit, so it has no self-test run on pull requests.
