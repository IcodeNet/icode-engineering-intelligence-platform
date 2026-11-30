# Weekly repo health report

A GitHub Actions workflow template, part of the EIP Reporting module. Each week it runs a report script and opens a GitHub issue with the scores. It then posts one comment per category with the detailed findings. It never blocks a pull request.

## Files

- `repo-health.template.yml`: the workflow, with `{{PLACEHOLDER}}` values.
- `params.json`: the value for each placeholder. Edit this.
- `render.py`: fills in the placeholders and prints the finished workflow. It writes `WORKFLOW_NAME` and `JOB_NAME` as quoted YAML strings, so characters such as `"` or `: ` are safe. It stops with a clear error, and prints nothing, if the params file is missing or invalid, if a value is missing (it names them), or if a value spans more than one line.

## Set up

1. Edit `params.json` so each value matches the target repository (see the table below).
2. Render the workflow:

       cd reporting/repo-health
       ./render.py > repo-health.yml

   To keep your values elsewhere, pass the file: `./render.py my-params.json > repo-health.yml`.

3. Copy `repo-health.yml` into the target repository at `.github/workflows/repo-health.yml`.
4. Create the issue label. `gh issue create --label` fails if the label does not exist yet:

       gh label create repo-health

5. (Optional) Add the scanner secrets under **Settings → Secrets and variables → Actions**. Without them, the scanner category reads "unavailable".
6. Commit and push. Then run it once by hand: **Actions** tab → the workflow → **Run workflow**. There is no need to wait for Sunday.

## What the target repository must already have

This template does not include the report script. The target repository needs all of these:

- A pnpm workspace with a package named `REPORT_PACKAGE`, built by `turbo`.
- A pnpm script named `REPORT_SCRIPT` in that package or at the root. It must:
  - print the report as Markdown to standard output, with the title on line 1 in the form `# Title`;
  - write one Markdown file per category into `DETAILS_DIR`, named `01-xxx.md`, `02-xxx.md` and so on. The numbers set the comment order.
- A local action at `SETUP_ACTION_PATH` that installs Node, pnpm and the dependencies.
- GitHub Issues turned on for the repository.

## Parameters

Each parameter is a key in `params.json`. The "Example" is the default shipped in the file. Every example is a placeholder or a dummy value.

### Names shown in GitHub

- `WORKFLOW_NAME`: the name in the Actions tab and in status lists. Any text. Example: `Repo health report`.
- `JOB_NAME`: the name of the single job inside the run. Any text. Example: `Repo Health`.

### Schedule

- `CRON`: when the workflow runs, as a cron expression (five fields: minute, hour, day of month, month, day of week). GitHub uses UTC. Example: `15 22 * * 0` is Sunday at 22:15 UTC. Pick a minute off the hour, because GitHub delays many jobs that start on the hour.
- `CRON_NOTE`: one line of text placed in a comment above the schedule. It only helps the next reader and has no effect on behaviour. Example: `Sundays at 22:15 UTC, off the hour to avoid the on-the-hour cron pile-up.`

### Comment only

- `ISSUE_REF`: a reference named in the header comment, to say why the report lives here. It has no effect on behaviour. Use your own issue, or a short text. Example: `see <tracking-issue>` (a placeholder; replace it).

### Build and run

- `SETUP_ACTION_PATH`: the path to a local action (a reusable set of steps stored in your repository) that installs Node, pnpm and the dependencies. It must start with `./` and point to a folder that holds an `action.yml`. Example: `./.github/actions/setup-pnpm`.
- `REPORT_PACKAGE`: the name of the workspace package that holds the report script. It is passed to `turbo run build --filter=...`, so only that package (and what it needs) is built. It must match the `name` field in that package's `package.json`. Example: `@acme/report-tools` (a dummy name; replace it).
- `REPORT_SCRIPT`: the pnpm script that produces the report. It runs as `pnpm run --silent <script>`. It must exist in the root `package.json` or be reachable from the root. Example: `report:repo-health`.

### Output files

- `REPORT_FILE`: the file that the report's standard output is saved to. The first line becomes the issue title and the whole file becomes the issue body. Any file name ending in `.md`. Example: `repo-health-report.md`.
- `DETAILS_DIR`: the folder where the script writes the detail files. Each `*.md` file in it becomes one comment on the issue, in file-name order. The script must create this folder, and it must be relative to the repository root. Example: `health-details`.

### Issue label

- `ISSUE_LABEL`: the label put on each weekly issue. The label must already exist in the repository (create it with `gh label create <label>`). If your report script looks up last week's issue by label to build the trend, it must use the same label; if the two differ, the trend shows "no previous data". Example: `repo-health`.

### Optional scanner secrets

- `SCANNER_ID_VAR` and `SCANNER_SECRET_VAR`: the names of two environment variables. The workflow fills them from repository secrets of the same name, so your report script can sign in to a security-scanning service. They are optional: if the secrets are not set, the scanner category reads "unavailable" and the run still passes. The names here must match the names your script reads, and the secrets must exist under **Settings → Secrets and variables → Actions**. Example: `SCANNER_CLIENT_ID` and `SCANNER_CLIENT_SECRET`.

## How it works

1. **Trigger.** It runs on the cron schedule, or when you start it by hand (`workflow_dispatch`).
2. **Permissions.** It can read code and write issues. Nothing else, so it cannot touch pull requests.
3. **Set-up.** It checks out the repository without keeping the token in `.git/config`, runs the setup action and builds only the report package.
4. **Generate.** It runs the report script and saves standard output to `REPORT_FILE`. `--silent` stops pnpm printing its own banner, so line 1 stays the title. `GH_TOKEN` lets the script read last week's issue for the trend; without it, the trend says "no previous data" and the run still passes.
5. **Publish.** It takes the title from line 1 and opens an issue with the report as the body. Then it posts each file in `DETAILS_DIR` as a comment, in file-name order.

## Tests

`reporting/tests/test_render.py` checks that `render.py` fails cleanly on a missing parameter, a missing params file or a multi-line value; that names containing `"` or `: ` stay valid YAML; and that the shipped `params.json` renders a valid workflow with pinned actions and a loop that tolerates an empty details folder.
