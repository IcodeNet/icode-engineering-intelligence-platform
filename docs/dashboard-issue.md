# EIP dashboard issue

The EIP dashboard issue is one living GitHub issue per repository that EIP keeps up to date, instead of opening a new issue on every run. A reusable workflow, `eip-dashboard-issue.yml`, rebuilds it on a schedule and edits it in place only when something changed, so a quiet day sends no notification. It is informational only: it never blocks a pull request and never fails on a bad score.

This page describes step 1 of the [design note](design/eip-dashboard-issue.md): the issue carries the repo health scores. The EIP review sections (gate trend, risk, findings and the rest), version currency, setup checks and the optional controls issue are planned steps, listed in the design note.

## Set up

1. Copy [`docs/dashboard-issue-template.yml`](dashboard-issue-template.yml) into your repository as `.github/workflows/eip-dashboard-issue.yml`. It runs daily and by hand (`workflow_dispatch`), and grants exactly `contents: read` and `issues: write`.
2. Pin the release: replace both `<sha>` with the full commit SHA of an EIP release tag that contains `eip-dashboard-issue.yml`, and put the tag in the comment, as for the [repo health workflow](../reporting/repo-health/README.md#set-up-in-two-minutes).
3. Commit and push to the default branch, then run it once: **Actions** tab → **EIP dashboard issue** → **Run workflow**.

GitHub Issues must be turned on, and the Actions policy of the repository and its organisation must allow reusable workflows from the EIP repository. The weekly [repo health report](../reporting/repo-health/README.md) keeps working unchanged; remove its caller when the dashboard issue replaces it, or keep both while you compare them.

## What the issue shows

The issue is titled **EIP dashboard** and carries the label `eip-dashboard`. GitHub issues have no tabs, so the body is folded to stay readable on a phone:

1. **Needs you now** is always open. In step 1 it reads "No checks yet; they arrive in later steps.", because the items it lists (a failing gate, an outdated EIP pin, failing setup checks, expired dismissals) come with the planned steps. It ends with a "Built on" line: the time of the last content change and a link to the workflow run that made it. A run that finds nothing new leaves the issue as it is, so this is not the time of the latest run; the Actions tab lists every run.
2. **Repo health** is a closed `<details>` block whose summary line holds the overall score and each category score, for example **Repo health: 69/100** (Documentation 25/100, CI 50/100, Testing 100/100, Hygiene 100/100). Inside are a short explanation of the scores, a category table with the checks passed, and the per-check tables in a nested `<details>` block.

Each score runs from 0 to 100: a category score is the share of its checks that pass (a skipped check does not count), and the overall score is the average of the category scores. The checks are those of the [weekly repo health report](../reporting/repo-health/README.md#what-the-issue-looks-like), run by the same `default_report.py`.

The issue has no checkboxes. A tick on a checkbox saves an edit against the body that the person loaded, and GitHub refuses it when the issue was rebuilt in between, so checkboxes stay off an issue that refreshes often.

## Inputs

Every input except `eip-ref` is optional.

| Input | Default | What it does |
|-------|---------|--------------|
| `eip-ref` | (required) | The full commit SHA of an EIP release tag, the same SHA as the `uses:` line. It supplies the report generator and the issue script. |
| `eip-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Where `eip-ref` is read from, for a mirror or a fork. |
| `issue-label` | `eip-dashboard` | The label of the issue: created when missing, and added to the issue again when someone removes it. One line of at most 50 characters, without a comma and not starting with `-`. |
| `pin` | `true` | Pin the issue when it is created or reopened. Best effort: when GitHub refuses, for example because the repository already has the most pinned issues GitHub allows, the run adds a notice and you pin the issue by hand once. Unpinning it by hand is respected. |
| `dry-run` | `false` | Build the body, write it to the job summary and upload it, and write nothing to the repository. Runs whose event is not `schedule` or `workflow_dispatch` are always dry runs. |

The workflow has two outputs: `issue-url` (empty in a dry run) and `dry-run`.

## How it works

1. **Trigger and permissions.** Only `schedule` and `workflow_dispatch` runs write to the issue; a call from any other event, such as `pull_request` or `push`, builds the body as a dry run. The job requests `contents: read` and `issues: write` and nothing else. Publishing runs of one repository share a concurrency group, so two runs never edit the issue at the same time.
2. **Set-up.** EIP is checked out at `eip-ref` and moved to the runner's temporary folder before your repository is checked out with `persist-credentials: false`, so your repository's files cannot change the EIP code that runs. Every input reaches the scripts through environment variables.
3. **Build.** `default_report.py` scores the checkout and `.github/scripts/eip-dashboard-issue.py` writes the body. Every value from the report is escaped for Markdown, every relative link becomes an absolute link to the file on your default branch (a relative link in an issue does not resolve against the repository), and every task list checkbox (`- [ ]`, `- [x]`) is escaped.
4. **Size.** GitHub refuses an issue body over 65,536 characters, so the body is kept under 60,000 bytes. When it would be larger, the per-check tables, and then the whole repo health section, are replaced by a line that points to the job summary of the run. A cut never splits a link, a code span or bold text. The job summary and the uploaded `eip-dashboard-issue` artefact always hold the full text.
5. **Publish.** The script finds the issue, creates it when there is none, and edits it as described below.

### Which issue is the dashboard

The github-actions app owns the issue. The script lists the issues that `github-actions[bot]` created, in every state, and counts one only when its body starts with the hidden line `<!-- eip-dashboard v1 -->` or, when that line is missing, its title is exactly `EIP dashboard`. An issue that a person or another app opened with the same label, title or hidden line is ignored and never edited.

- With no such issue, it creates one.
- With more than one, it uses the oldest and adds one comment to each other that links it; it closes none.
- A closed issue is reopened, never duplicated, so the issue keeps its history and its link.
- A missing label is added again.
- The body is edited only when it differs from the one on the issue in more than the "Built on" line and the run links. A run with nothing new makes no edit and sends no notification.

Lines are compared after carriage return and line feed pairs become line feeds, and are split on line feeds only.

## Tests

`.github/scripts/tests/test_dashboard_issue.py` covers ownership, the edit plan, body hygiene, truncation and line splitting against a fake GitHub client; `.github/scripts/tests/test_dashboard_issue_workflow.py` checks the workflow, the caller template and the self-test. `.github/workflows/eip-dashboard-issue-self-test.yml` calls the workflow from EIP's own pull requests in dry-run mode and checks the uploaded body.
