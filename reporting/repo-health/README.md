# Weekly repo health report

Part of the EIP Reporting module. Each week a reusable workflow, `eip-repo-health.yml`, scores the repository, opens a GitHub issue with the scores and posts one comment per category with the detailed findings. It closes last week's report issue with a link to the new one, so report issues do not pile up. It is informational only and never blocks a pull request.

## Set up in two minutes

1. Copy [`docs/repo-health-template.yml`](../../docs/repo-health-template.yml) into your repository as `.github/workflows/repo-health.yml`:

   ```yaml
   name: Repo health report

   on:
     schedule:
       - cron: "17 6 * * 1" # Mondays at 06:17 UTC, off the hour
     workflow_dispatch:

   permissions:
     contents: read # check out the repository
     issues: write  # create the label, open the issue, close last week's issue

   jobs:
     repo-health:
       uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-repo-health.yml@<sha> # vX.Y.Z
       with:
         eip-ref: <sha>
   ```

2. Pin the SHA: replace both `<sha>` with the full commit SHA of an EIP release tag, and `vX.Y.Z` with that tag. To look it up: `git ls-remote https://github.com/IcodeNet/icode-engineering-intelligence-platform refs/tags/vX.Y.Z`.
3. Commit and push to the default branch.
4. Run it once: **Actions** tab → **Repo health report** → **Run workflow**. There is no need to wait for Monday.

That is all. The workflow creates the `repo-health` label when the repository does not have it, and runs EIP's own dependency-free generator, `default_report.py`, against your checkout, so nothing else is copied into your repository. GitHub Issues must be turned on.

## What the issue looks like

The issue title is the report's first line, and the body is the score table. For the invented repository `acme-orders-web` (the synthetic sample in [`sample-report.json`](sample-report.json)), the issue is titled **Repo health: acme-orders-web (69/100)** and its body reads:

```markdown
Overall score: 69/100

| Category | Score |
| --- | --- |
| Documentation | 25/100 |
| CI | 50/100 |
| Testing | 100/100 |
| Hygiene | 100/100 |

Each category has a detail comment below. Checks are deterministic and run on the checked-out files only.
```

Then one comment per category lists its checks, for example:

```markdown
## CI: 50/100

| Check | Result | Detail |
| --- | --- | --- |
| CI workflows present | pass | 1 workflow file(s) |
| Third-party actions pinned to full SHAs | FAIL | unpinned: ci.yml:8 actions/setup-python@v5 |
```

Each category score is the percentage of its checks that pass. The overall score is the mean of the category scores. A check marked `skipped` is left out of the score.

| Category | Checks |
|----------|--------|
| Documentation | README, LICENSE, CODEOWNERS and SECURITY.md are present. |
| CI | Workflows exist in `.github/workflows`, and every third-party action is pinned to a full commit SHA (skipped when there are no workflows). |
| Testing | A test folder (`test`, `tests`, `__tests__`, `spec`) or test-named files exist. |
| Hygiene | No file is larger than 1 MB, and the repository holds at most 10 `TODO` or `FIXME` markers. |

`.git`, `node_modules`, `.venv`, `venv`, `__pycache__`, `dist`, `build`, `bin` and `obj` are not scanned.

## Inputs

Every input except `eip-ref` is optional.

| Input | Default | What it does |
|-------|---------|--------------|
| `eip-ref` | (required) | The full commit SHA of an EIP release tag, the same SHA as the `uses:` line. It supplies the generator and the publish script. |
| `eip-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Where `eip-ref` is read from, for a mirror or a fork. |
| `issue-label` | `repo-health` | The label on each weekly issue, created when missing. An existing label keeps its colour and description. |
| `close-previous` | `true` | After the new issue is open, close the open issues with `issue-label` that the github-actions app opened, each with a comment that links the new issue. Issues opened by people are never closed. |
| `report-command` | empty | Advanced: your own generator (see below). Empty runs the built-in `default_report.py`. |
| `details-dir` | empty | The folder, relative to the repository root, that holds the detail files. Empty uses a folder outside the checkout. |
| `dry-run` | `false` | Build the report and write it to the job summary, and upload it as the `repo-health-report` artefact, instead of opening an issue. |

The workflow has two outputs: `title` (the issue title) and `issue-url` (empty in a dry run).

## How it works

1. **Trigger.** Your caller runs on its schedule or by hand. The reusable workflow has no `pull_request` trigger, and a call from a pull request event always runs as a dry run, so it never opens issues from a pull request.
2. **Permissions.** The job requests `contents: read` and `issues: write`, nothing else, so it cannot touch pull requests or code.
3. **Set-up.** It checks out EIP at `eip-ref` and moves it to the runner's temporary folder, then checks out your repository with `persist-credentials: false`. Your repository's files cannot change the EIP code that runs.
4. **Generate.** It runs `default_report.py` (or your `report-command`) and saves the report outside the checkout.
5. **Publish.** It creates the label if needed, opens an issue with line 1 (without `# `) as the title and the report as the body, posts each `*.md` detail file as a comment in file-name order, then closes last week's issue. The title and the file contents are passed to `gh` as data, never as shell text.

The report itself always succeeds: a low score never fails the run.

## Advanced: your own generator

Set `report-command` to a shell command that runs from the root of your checkout and:

- prints the report as Markdown to standard output, with the title on line 1 in the form `# Title`;
- writes one Markdown file per category into the folder named by the `REPO_HEALTH_DETAILS_DIR` environment variable, named `01-xxx.md`, `02-xxx.md` and so on (the numbers set the comment order).

`GH_TOKEN` is set for the command, so it can read last week's issue to build a trend. Install any tools it needs inside the command, for example:

```yaml
    with:
      eip-ref: <sha>
      report-command: corepack enable && pnpm install --frozen-lockfile && pnpm run --silent report:repo-health
      details-dir: health-details
```

Set `details-dir` when the command always writes to a fixed folder; `REPO_HEALTH_DETAILS_DIR` then names that folder.

To run the built-in generator locally:

    python3 default_report.py [--repo PATH] [--details-dir DIR] [--format markdown|json]

It uses the Python 3 standard library only, makes no network calls, and always exits 0. `--format json` prints the same report as structured data.

### Sample output

`sample-report.json` is a **synthetic sample**. It is the JSON output of `default_report.py` run against the invented fixture `reporting/tests/fixtures/acme-orders-web/`, and it does not describe a real repository. A test fails if the file differs from what the generator produces. To refresh it:

    python3 default_report.py --repo ../tests/fixtures/acme-orders-web --format json > sample-report.json

## Legacy route: render a workflow from a template

The templates and `render.py` keep working for repositories that already use them. New adopters use the reusable workflow above.

- `repo-health-default.template.yml` with `params-default.json` runs a `REPORT_COMMAND`, for example a copy of `default_report.py` in your repository. Render it with `./render.py --default [params.json]`.
- `repo-health.template.yml` with `params.json` runs a pnpm script (`REPORT_SCRIPT` in the workspace package `REPORT_PACKAGE`, built by `turbo`, after a local setup action at `SETUP_ACTION_PATH`), with optional scanner secrets named by `SCANNER_ID_VAR` and `SCANNER_SECRET_VAR`. Render it with `./render.py [params.json]`.

`render.py` fills in each `{{PLACEHOLDER}}` from the params file and prints the workflow. It writes `WORKFLOW_NAME` and `JOB_NAME` as quoted YAML strings, and it stops with a clear error, printing nothing, when the params file is missing or invalid, a value is missing (it names them) or a value spans more than one line. The other parameters are `CRON` and `CRON_NOTE` (the schedule and a comment above it), `ISSUE_REF` (a comment only), `REPORT_FILE`, `DETAILS_DIR` and `ISSUE_LABEL`. A rendered workflow needs the label to exist (`gh label create <label>`).

    cd reporting/repo-health
    ./render.py > repo-health.yml

## Tests

- `.github/scripts/tests/test_repo_health_workflow.py` checks the reusable workflow's trigger, inputs, permissions, pinned actions, checkouts without credentials, that no `run:` script holds a `${{ }}` expression, the label creation and close-previous order, the dry run, and that the caller template is valid YAML that calls the workflow.
- `.github/scripts/tests/test-publish-repo-health.sh` runs the publish script with a stubbed `gh`: the title, label creation only when missing, comment order, closing last week's issues, the dry run and shell syntax in the title.
- `.github/workflows/eip-repo-health-self-test.yml` calls the reusable workflow from the same pull request in dry-run mode against EIP itself and asserts the report's title line and detail files.
- `reporting/tests/test_default_report.py` checks the generator against the fixture, its edge cases, the rendered `--default` workflow and that `sample-report.json` matches the generator output; `reporting/tests/test_repo_health_docs.py` keeps this page's template block and sample in step with the files.
- `reporting/tests/test_render.py` checks `render.py`.
