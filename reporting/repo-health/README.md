# Weekly repo health report

Part of the EIP Reporting module. Each week a reusable workflow, `eip-repo-health.yml`, opens a GitHub issue that answers the questions a product manager or CTO asks first: how fast work is delivered, what is stuck and why, how stable the builds and changes are, and whether the repository has its basic files and safe settings. The issue opens with three plain sentences and two scores, **Delivery health** and **Repo hygiene**, each with a traffic light, then shows the delivery flow, the blockages, and quality and stability, with every pull request and workflow run linked. One comment per category lists the file checks behind Repo hygiene. The week's numbers are also written as machine-readable JSON ([the week's numbers](#the-weeks-numbers-json)). The workflow closes last week's report issue with a link to the new one, so report issues do not pile up. It is informational only and never blocks a pull request.

Everything comes from the GitHub REST API and the checked-out files: there is no AI call and no cost. Numbers are for the team only: the report collects no login and no comment text (only the verdict a comment's first line carries, see [Review rule](#review-rule)), and every `@mention` in a pull request title is shown as `@…`. Pull request titles and workflow names are otherwise shown as written, so they can still name a person.

To keep one living issue that is edited in place instead of a new issue each week, see [EIP dashboard issue](../../docs/dashboard-issue.md).

## Set up in two minutes

The reusable workflow ships in EIP 1.7.0; the delivery flow, blockages, quality and stability sections and the two scores need 1.9.0 or later, whose workflow asks for the four permissions below.

1. Copy [`docs/repo-health-template.yml`](../../docs/repo-health-template.yml) into your repository as `.github/workflows/repo-health.yml`:

   ```yaml
   name: Repo health report

   on:
     schedule:
       - cron: "17 6 * * 1" # Mondays at 06:17 UTC, off the hour
     workflow_dispatch:

   permissions:
     contents: read      # check out the repository
     pull-requests: read # read pull requests for the delivery flow and blockages
     actions: read       # read workflow runs and EIP review results: CI pass rate, flaky runs, findings
     issues: write       # create the label, open the issue, close last week's issue

   jobs:
     repo-health:
       uses: IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-repo-health.yml@<sha> # v1.9.0
       with:
         eip-ref: <sha>
   ```

2. Pin the release. Open the [Releases page](https://github.com/IcodeNet/icode-engineering-intelligence-platform/releases), take the tag of the latest release (for example `v1.9.0`), and get its commit SHA:

       gh api repos/IcodeNet/icode-engineering-intelligence-platform/git/ref/tags/v1.9.0 --jq .object.sha

   EIP release tags point straight at their commit, so this prints the 40-character commit SHA. Put that SHA in place of both `<sha>` (after `@` on the `uses:` line and in `eip-ref`), and, when you pin a later release than the one in the comment, put its tag in the comment. Both `<sha>` values must be the same.
3. Commit and push to the default branch.
4. Run it once: **Actions** tab → **Repo health report** → **Run workflow**. There is no need to wait for Monday.

That is all. The workflow creates the `repo-health` label when the repository does not have it, reads the pull requests and workflow runs through the REST API, and runs EIP's own dependency-free generator, `default_report.py`, against your checkout, so nothing else is copied into your repository.

The caller grants four permissions. `pull-requests: read` and `actions: read` let the delivery flow job read pull requests and workflow runs; a caller that grants only `contents: read` and `issues: write` fails at startup, because GitHub checks every job of a called workflow against the caller's grant when the run starts.

Two settings must allow it: GitHub Issues must be turned on, and the Actions policy of the repository (**Settings → Actions → General**) and of its organisation must allow reusable workflows from `IcodeNet/icode-engineering-intelligence-platform`, for example with "Allow all actions and reusable workflows" or by adding `IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-repo-health.yml@*` to the allowed list.

## What the issue looks like

For the invented repository `acme-orders-web` (the synthetic fixtures under `reporting/tests/fixtures/`), the issue is titled **Repo health: acme-orders-web (delivery 58/100, hygiene 69/100)** and opens like this:

```markdown
## Headline

Delivery health is 58/100 (amber): 3 pull requests merged in the last 7 days (the 4-week average is 1, so this is up), and the median cycle time from first commit to merge was 5.5 hours, which is 'great' in the cycle time bands that [Swarmia](https://www.swarmia.com/benchmarks) (an engineering-metrics company) publishes; quality and stability took 10 points off: 1 revert merged and 4 new EIP findings. Blocked: 4 pull requests open longer than 5 days (the oldest that is not a draft, [#45](https://github.com/acme-co/acme-orders-web/pull/45) "Add ⁠&#64;… to the alerts \| ping &lt;b&gt;team&lt;/b&gt;", for 12.9 days: nobody has reviewed it yet), the default branch `main` failing and 1 dependency update left open. Repo hygiene is 69/100 (amber): 4 of 9 file checks fail, most in Documentation (25/100); the detail comments below list them.

| Score | This week | What it measures |
| --- | --- | --- |
| Delivery health | 🟡 58/100 (amber) | How smoothly work moves from first commit to merge, how much is stuck, and how stable the builds and changes are. It starts at 100 and loses points by the fixed rules under "How the scores are worked out" below. |
| Repo hygiene | 🟡 69/100 (amber) | Whether the repository has its basic files and safe settings: the share of file checks that pass, averaged over the four categories in the detail comments below. |

Traffic lights: green is 80 or more, amber 50 to 79, red under 50. A 4-week average and direction for the two scores are planned: they need the numbers of earlier weeks to be stored.
```

The body then has these sections, in this order:

1. **Delivery flow.** For the 7 days before the run: pull requests merged, dependency updates merged, cycle time and its four stages (each in the [bands that Swarmia publishes](#cycle-time-and-its-stages)), pull requests merged without any review, and pull request size. Every row shows this week, the 4-week average (the mean of the four 7-day periods before), the direction with an arrow and whether that is better or worse, and what the number means in plain English. A folded list links each pull request merged this week with its cycle time, band, size and whether it was reviewed.
2. **Blockages.** Whether the default branch is failing, with a link to each failing workflow run; pull requests open longer than `stuck-after-days`, each with [why it is stuck](#why-a-pull-request-is-stuck); pull requests waiting for a first review or a re-review, with how long; and dependency updates left open.
3. **Quality and stability.** The share of CI runs that passed first time, on the default branch and on pull requests; flaky runs (passed only after a failed attempt); reverts merged; and new EIP findings, each with its 4-week average and direction, folded lists that link each run and pull request, and the points the section took off Delivery health. See [Quality and stability](#quality-and-stability).
4. **How the scores are worked out.** This week's deductions in words, and the fixed rules in a folded table.
5. **Repo hygiene.** The category scores of the file checks.
6. A hidden block with [the week's numbers](#the-weeks-numbers-json). GitHub does not show it.

Then one comment per category lists its file checks, for example:

```markdown
## CI: 50/100

| Check | Result | Detail |
| --- | --- | --- |
| CI workflows present | pass | 1 workflow file(s) |
| Third-party actions pinned to full SHAs | FAIL | unpinned: ci.yml:8 actions/setup-python@v5 |
```

When the delivery data cannot be read (the API refused the token, for example), the issue keeps the same layout, the title says `delivery n/a`, and the delivery sections say why.

## How the scores are worked out

Both scores run from 0 to 100. The traffic light is green at 80 or more, amber from 50 to 79 and red under 50. A 4-week average and direction for the two scores are planned; they need the numbers of earlier weeks to be stored.

**Delivery health** starts at 100 and loses points by these fixed rules. It is never below 0.

| Rule | Points off |
|------|------------|
| The median cycle time is in the "good" band (under 5 working days), not "great" (under 24 hours) | 15 |
| The median cycle time is 5 working days or more, the "needs attention" band | 30 |
| No pull request was merged this week although some are open and ready for review (not drafts, not dependency updates, not from outside the team) | 20 |
| The newest completed run of at least one workflow on a push to the default branch, within the last five weeks, failed | 20 |
| Each pull request open longer than `stuck-after-days` (5 days by default); drafts and pull requests from outside the team are not counted | 5 each, at most 25 |
| Each other pull request waiting more than 24 hours for a review | 5 each, at most 15 |
| Each dependency update open longer than `stuck-after-days` (5 days by default) | 2 each, at most 10 |
| Fewer than 85% of this week's finished runs on the default branch (at least 5) passed first time; not applied when the rule for a failing default branch already took points | 10 |
| Fewer than 60% of this week's finished pull request runs (at least 10) passed first time | 5 |
| More than 2% of this week's finished runs (at least 10), and at least 2 runs, passed only after a failed attempt | 5 |
| Each pull request merged this week that reverts (undoes) an earlier change | 5 each, at most 15 |
| The pull requests merged this week brought at least 3 new EIP findings (only when EIP review results with a baseline were read) | 5 |

The last five rules are the quality rules; [Quality and stability](#quality-and-stability) defines what they count. Their thresholds are EIP's own choice:

- **Default branch runs passing first time, 85%.** It follows the idea of the change fail rate in the [DORA metrics](https://dora.dev/guides/dora-metrics) (DORA: DevOps Research and Assessment): the default branch is what ships, so its failures matter most. A failing default branch already loses 20 points by its own rule, so this rule is not applied in the same week.
- **Pull request runs passing first time, 60%.** Lower than for the default branch, because CI is meant to catch problems on pull requests before they are merged.
- **Flaky runs, over 2% and at least 2.** Informed by [Google's report on flaky tests](https://testing.googleblog.com/2016/05/flaky-tests-at-google-and-how-we.html), which found about 1.5% of its test runs flaky. Google's figure is per test; a workflow run contains many tests, so a workflow-level share is naturally higher. At least 2 flaky runs are needed, so one flaky run in a small week takes no points.
- **Reverts, 5 points each.** Each revert is a change that had to be undone.
- **New EIP findings, 3 a week.** A margin, so a week with one or two new findings takes no points. The threshold is a fixed count, not a share of the week's work, so a very busy repository that merges many pull requests a week may reach 3 new findings, and lose the 5 points, most weeks even when each pull request brings only one or two. A possible later change, not built: a rule based on a share, such as new findings per merged pull request.

When the quality rules take points off, the first headline sentence ends with them, for example "…publishes; quality and stability took 10 points off: 1 revert merged and 4 new EIP findings." The issue lists each deduction of the week in one short sentence, for example "−10: 2 pull requests from the team, not drafts, open longer than 5 days (5 points each, at most 25)".

A pull request **from outside the team** comes from a fork, by someone who is not an owner, member or collaborator of the repository. It is listed under Blockages, marked as such, but takes no points.

**Repo hygiene** is the mean of the category scores of the file checks below. Each category score is the percentage of its checks that pass, and a check marked `skipped` is left out.

| Category | Checks |
|----------|--------|
| Documentation | README, LICENSE, CODEOWNERS and SECURITY.md are present. |
| CI (continuous integration: the automatic build and test runs) | Workflows exist in `.github/workflows`, and every third-party action is pinned to a full commit SHA (skipped when there are no workflows). |
| Testing | A test folder (`test`, `tests`, `__tests__`, `spec`) or test-named files exist. |
| Hygiene | No file is larger than 1 MB, and the repository holds at most 10 `TODO` or `FIXME` markers. |

`.git`, `node_modules`, `.venv`, `venv`, `__pycache__`, `dist`, `build`, `bin` and `obj` are not scanned.

## Quality and stability

This section answers "do our changes break things?". All of it comes from the GitHub REST API; there is no AI call.

| Measure | How it is counted |
|---------|-------------------|
| CI passed first time: default branch | Workflow runs started by a push to the default branch that finished this week. CI (continuous integration) is the automatic build and test runs in GitHub Actions. The share is the runs that passed on their first attempt, out of the runs that passed or failed. Cancelled and skipped runs are left out. A run that was stopped (cancelled) and started again, then passed, counts as passing and takes no points. |
| CI passed first time: pull requests | The same for runs started by a pull request (the `pull_request` event) on a branch of the repository itself. Failures here are expected now and then, because CI catches problems before they are merged; a low share means repeated fix-and-retry loops. |
| Flaky runs | The share of the finished runs that failed (or timed out) and then passed when run again on the same commit. GitHub's run list shows only a run's newest attempt, so for each run that passed on attempt 2 or later the report reads the attempt just before the passing one (one call each, at most 20 a report, newest first). The code did not change between the attempts, so the failure came from something unreliable: a flaky test, a time-out or a service that was down. Only that one earlier attempt is read: a run that failed, was then cancelled and then passed counts as stopped and started again, not as flaky. A run whose earlier attempt was not checked is left out of the shares, and the issue says how many. |
| Reverts merged | Merged pull requests whose title starts with "Revert", which is how GitHub's Revert button names them: a change that had to be undone. Dependency updates are left out. A revert pushed straight to the branch, without a pull request, is not counted. |
| New EIP findings | Read from the EIP review result of each merged pull request (see below): the active findings that were not already on the default branch (`Baseline.NewFindings` in [`run-summary.json`](../../docs/artefact-schemas.md)), added up over the pull requests merged in the week. |

**Findings fixed are not counted.** A pull request's EIP review checks only the files the pull request touched, so its `Baseline.ResolvedCount` also counts every baseline finding in the files it did not touch: it cannot tell which findings the pull request fixed. A count of findings fixed on the whole default branch is planned with the stored weekly numbers (weekly trend storage).

Each row shows this week, the 4-week average and the direction, like the delivery flow; counts are averaged per week. A week that was not read at all, or whose review results were not all read, has no number and is left out of the average.

**Runs that are not counted.** Runs on pull requests from forks are left out of every number, because whoever opened the pull request can change a fork's workflow; the issue gives only how many there were, never their names. Runs started by a merge queue (the `merge_group` event), on a schedule, by hand or on other branches are not counted either. A run that GitHub does not link to a pull request (often a run of a merged one) is matched by its commit: the pull request's last commit, or for a pull request whose history the report read, any of its commits; a commit that several pull requests share is not matched, and the run then shows as "pull request" without a number.

**Where the EIP findings come from.** The EIP review workflow saves `run-summary.json` as the `<prefix>-run-summary` artefact (a file the review run saves) of every run: `eip-run-summary` with the default prefix; set `review-artifact-prefix` when your review uses another `artifact-prefix`. For each pull request merged in the last five weeks, the report reads the newest such artefact of a run on the pull request's last commit. It reads only one whole number, the new findings (`Baseline.NewFindings`), and only when the archive is at most 1 MiB, holds exactly one regular file named `run-summary.json` of at most 5 MiB, and that file is `run-summary.json` version 1. A run on a fork's branch could upload anything, so its artefact is not read. A review result without a baseline (the findings already on the default branch, which the review compares with when its `publish-baseline` and `use-baseline` inputs are on) cannot tell new findings from old ones and is left out. When no usable result is found, the issue says "not available" and why: a result that could not be read safely, the API call budget, a list of results that stopped at its page limit, no result at all, results only from forks, or no baseline, in that order.

**Keep the review results for five weeks.** The EIP review keeps its artefacts for `artifact-retention-days` days, an input of the review workflow that is 14 by default. Set it to 35 or more in your review caller, so the review results of all five weeks that this report reads are still there.

**What it costs.** The workflow runs take one REST call per 100 runs, newest first, in two lists: pushes to the default branch (at most 3 calls) and pull request runs (at most 10 calls, the 1,000 runs that GitHub returns at most for one list). A busy repository has more runs in five weeks; the issue then says from when the runs were read, measures the shares of a partly read week on the runs read, and leaves out its flaky share. Each earlier attempt checked takes one call (at most 20). The list of review results takes at most 3 calls, and each review result one call, at most 30 per report, this week's merges first. These calls count against the same fixed budget of 400 calls as the rest of the report, and the calls for the review results are kept back from the pull request detail. When the budget runs out, the issue lists it under "Limits this week".

Files changed again soon after a merge (rework) are in [Repeated issues and hotspots](#repeated-issues-and-hotspots).

## Repeated issues and hotspots

This section answers "what keeps coming back, and where does the code change most?". All of it comes from the GitHub REST API; there is no AI call. It is **information only**: it takes no points off either score. The failing runs it counts already lower the CI pass rate, which has its own rules above, so scoring them again would count them twice; rework and hotspots are prompts for a conversation, not faults, and no published threshold fits file-level counts. The planned recommended actions (a later step) may point to them.

Dependency updates and pull requests from forks are left out of every number below, and so are their workflow runs: a failed run of a dependency update's pull request (from Dependabot or Renovate, for example) and every run on a fork's branch. A fork's list of changed files is never read: whoever opened it chose those file names. Files that most pull requests change on purpose are left out of rework and hotspots, matched by file name in any folder and ignoring case: `CHANGELOG.md`, `CHANGES.md`, `HISTORY.md` and dependency lock files (`package-lock.json`, `npm-shrinkwrap.json`, `yarn.lock`, `pnpm-lock.yaml`, `bun.lock`, `bun.lockb`, `poetry.lock`, `Pipfile.lock`, `uv.lock`, `Cargo.lock`, `Gemfile.lock`, `composer.lock`, `go.sum`, `packages.lock.json`, `Podfile.lock`, `pubspec.lock`, `mix.lock`, `flake.lock`, `gradle.lockfile`, `.terraform.lock.hcl`, `Package.resolved`).

| Measure | How it is counted | Threshold and where it comes from |
|---------|-------------------|-----------------------------------|
| Workflows failing again and again | Workflow runs (pushes to the default branch and runs on pull requests from the repository's own branches) that finished with a failure this week, grouped by workflow name. A workflow counts when it failed at least 3 times on at least 2 places: different pull requests, or the default branch. Failed runs whose pull request is not known count together as one place, and are not counted as pull requests. Each is listed with links to its newest failed runs and its failed runs a week over the four weeks before. Workflow-level only: naming the failing job would need one more call per failed run. | EIP's own choice: three failures on two places show a pattern, not one pull request's fix-and-retry loop. |
| Files changed again within 14 days (rework) | For each pull request from the team merged this week, the files it changed (one call per pull request, the first 100 files) that another merged pull request had changed in the 14 days before it. The share is of the different files changed this week. Whole files are compared, not lines, so two unrelated changes to one file also count. A week is measured only when every file list it needs was read in full and its 14 days before lie inside the five weeks read, so the 4-week average uses at most the 2 most recent earlier weeks. A list holds at most 100 files; a pull request that changed more makes the weeks that need it partial. When some lists were not read, the issue shows "at least" counts. | EIP's own choice of 14 days. It follows the idea of rework in [Flow](https://appfire.atlassian.net/wiki/spaces/FD/pages/1802207621/Rework) (an engineering-metrics product), which counts engineers rewriting or deleting their own code within 30 days. EIP counts changes by anyone, because it compares files, not authors; a shorter window suits whole files. |
| Hotspot files | Files changed by at least 3 merged pull requests in the five weeks, from the same file lists. The issue lists the 10 most changed, each with its pull requests in the five weeks, this week and a week on average before. A five-week measure, so the count has no 4-week average. | EIP's own choice of 3. The idea of hotspots (files that change often, where problems gather) comes from Adam Tornhill's book Your Code as a Crime Scene ([summary](https://www.infoq.com/news/2015/03/code-as-a-crime-scene)), which weighs change frequency with code size; EIP uses change frequency only, without code size. |
| Knowledge concentration | The share of hotspot files where one account opened at least 75% of the merged pull requests that changed them. The collector gives each account a number (1, 2, ...) inside the run's snapshot only; no login is kept or shown, and the issue gives one team-level share, never names. It is not measured with fewer than 3 hotspot files, or when one account opened every merged pull request (common when agents open pull requests from one account), because the share would always be 100%. | EIP's own choice of 75%, at least 3 hotspot files and at least two accounts. It follows the idea of the [bus factor](https://en.wikipedia.org/wiki/Bus_factor): how many people could leave before nobody knows a part of the code. |
| Recurring chores | Merged pull requests whose titles match once every number, version, date, commit id (7 to 40 letters a to f and digits, with at least one digit) and reference such as "#123" is replaced by `#` and the title is put in lower case, for example "Release 1.2.0" and "Release 1.3.0". A kind of change merged at least 3 times in the five weeks is listed with its newest example. | EIP's own choice: the same change three times in five weeks is worth automating. |
| Open security alerts | Not read. See below. | |

**EIP findings in hotspot files are not shown.** The whole-repository EIP review on the default branch saves only fingerprints (one code per finding, without the file name) in its baseline, and a pull request's review covers only the files it touched. Matching findings to hotspot files would cost one more download per pull request and still leave most files unknown.

**Open security alerts are not read.** The report's `flow` job has `contents: read`, `pull-requests: read` and `actions: read` only, and EIP adds no permission without the repository owner's decision. Each count would need:

- Dependabot alerts (known vulnerable dependencies): the `security-events: read` permission for the workflow token, which [GitHub's token reference](https://docs.github.com/en/actions/writing-workflows/choosing-what-your-workflow-does/controlling-permissions-for-github_token) lists for code scanning and Dependabot alerts.
- Code scanning alerts (problems found by a code analysis tool such as CodeQL): the same `security-events: read` permission.
- Secret scanning alerts (passwords or keys committed to the repository): a GitHub App or fine-grained token with the "Secret scanning alerts" read permission ([GitHub's permission list](https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens)); the workflow token cannot be given it.

**File names in the issue.** A file path is shown in a code span, so GitHub shows it as typed, with no formatting, link or mention; a backtick in it becomes `'`, a backslash becomes `∖` (so it cannot cancel the escape of a table's pipe), a control character, a line or paragraph separator or a bidi control (a character that reverses the order text is shown in) becomes `?`, and an `@mention` becomes `@…`, as in titles. At most 300 characters of a path are kept.

**What it costs.** One REST call per merged pull request from the team, newest merge first, at most 100 a report; 40 calls are set aside for them before the per-pull-request details are read. The default budget of the report is 400 calls (at most 900). GitHub allows a workflow token 1,000 calls an hour per repository, shared with the repository's other workflows in that hour. When the budget runs out, rework, hotspots and knowledge concentration are measured on the lists read and say "at least", or say "not available" and why, and the issue lists it under "Limits this week".

## Cycle time and its stages

Cycle time runs from the first commit of a pull request (or from its opening, when the first commit is later or unknown) to its merge. It is split into four stages:

| Stage | From | To |
|-------|------|----|
| Coding | First commit | Opening the pull request, or leaving draft when it was opened as a draft |
| Waiting for a first review | Opening, or leaving draft | The first review |
| Review | The first review | The first approval, or the last review when nobody approved |
| Merge | The approval (or last review) | The merge; for a pull request that nobody reviewed, from the opening |

Each row shows the median: half of the pull requests took less. Each stage is its own median, so the stages do not add up to the total. The bands are published by [Swarmia](https://www.swarmia.com/benchmarks), an engineering-metrics company: **great** is under 24 hours, **good** is under 5 working days (120 working hours, that is 5 working days × 24 hours, counted Monday to Friday in UTC), anything longer **needs attention**. Size is lines added plus lines removed; a pull request under 400 lines is small, a common guideline because reviews of larger changes catch fewer problems.

Dependency updates are pull requests opened by Dependabot or Renovate, labelled `dependencies`, or on a `dependabot/` or `renovate/` branch of the repository itself (a fork's branch name does not count, because anyone can choose it). They are counted on their own rows and left out of the times, the sizes and the stuck list.

## Review rule

Review timing counts two kinds of review, because in repositories where agents do the work, reviewer agents often comment instead of submitting a GitHub review:

- a **formal GitHub approval or request for changes**, from anyone;
- a **formal comment review** by someone other than the pull request's author and not a bot, or one whose first line carries a verdict;
- a **pull request comment whose first line carries a verdict**.

The built-in pattern finds a verdict when the first line starts with `READY`, `APPROVED`, `LGTM`, `CHANGES NEEDED`, `CHANGES REQUESTED`, `REQUEST CHANGES`, `NOT READY` or `BLOCKED`, in any letter case, optionally after Markdown such as `**`, `#` or `>` and the word `Verdict:` (also in bold, `**Verdict:**`), and the verdict is a whole word followed by the end of the line, by `.`, `:`, `!`, `,` or `;`, by a space and `(`, or by a dash with a space after it. `READY`, `APPROVED` and `LGTM` count as an approval; the others as a request for changes. So `READY`, `**CHANGES NEEDED**`, `NOT READY: tests fail`, `CHANGES NEEDED (3 findings)`, `READY (see notes)` and `**Verdict:** READY` count, and "Ready for review", "Approved by product", "Blocked by #12", "Approved-ish" and "Thanks, I am READY to merge" do not.

**From the author's own account and from bots.** A verdict comment counts whoever wrote it, the pull request author's own account and bots included, because reviewer agents often post from the account that opened the pull request or from a bot account. A formal comment review without a verdict counts only when someone else wrote it and it is not a bot, so an author's notes to self or a bot's automatic summary are not a review. A formal approval or request for changes always counts (GitHub does not let authors approve their own pull requests). Set `exclude-author-reviews: true` to leave out everything from the author's account.

Only the first non-empty line is read, and lines are split at line feeds only. The text itself is never kept: the step that reads the API keeps only the verdict it finds. To use your own verdict words, set `review-verdict-pattern` to a regular expression (Python syntax, letter case ignored) with a group named `verdict`, for example `^Review result: (?P<verdict>approved|rework)`. A pattern that does not compile or has no `verdict` group is ignored with a warning, and the built-in pattern applies. Keep the pattern simple: a slow pattern, for example one with nested repetition, can hold the job until it times out.

## Why a pull request is stuck

Each open pull request gets the first reason that applies:

| Reason code | What the issue says |
|-------------|---------------------|
| `draft` | It is still a draft, so nobody has been asked to review it. |
| `conflicts` | It has merge conflicts with the branch it targets. |
| `ci-failing` | Its checks (the automatic build and test runs) are failing: the newest run of a workflow on its head commit failed. |
| `changes-requested` | A reviewer asked for changes and no new commit has arrived since. |
| `awaiting-re-review` | New commits arrived after a review asked for changes; it waits for the reviewer again. |
| `awaiting-first-review` | Nobody has reviewed it yet. |
| `approved-not-merged` | It is approved but not merged. |
| `reviewed-no-verdict` | It was reviewed without a clear verdict (no approval and no request for changes). |
| `not-checked` | Not checked: the report's budget of API calls ran out before this pull request. |

A pull request is marked as **from outside the team** when it comes from a fork and GitHub reports its author as neither an owner, a member nor a collaborator. GitHub reports a member whose organisation membership is private as a contributor, so such a member working from a fork can show as outside the team; making the membership public, or working on a branch of the repository, avoids this.

`awaiting-first-review` and `awaiting-re-review` also put the pull request on the "Waiting for review" list, with the time since the wait began.

## The week's numbers (JSON)

Each run writes the week's numbers as one JSON document with a stable, versioned schema, `eip-repo-health-week` version 1.2, for dashboards such as an organisation-wide status page:

- as the `repo-health-week` artefact of the run (`repo-health-week.json`), kept for the repository's artefact retention period;
- as a hidden block at the end of the issue body: a line `<!-- eip-repo-health-week 1.2`, the JSON on the next line, then `-->`.

The fields are described in [The repo health week document](../../docs/repo-health-week.md) and in [`schemas/repo-health-week.schema.json`](../../schemas/repo-health-week.schema.json); [`docs/samples/repo-health-week.json`](../../docs/samples/repo-health-week.json) is a synthetic sample.

## Inputs

Every input except `eip-ref` is optional.

| Input | Default | What it does |
|-------|---------|--------------|
| `eip-ref` | (required) | The full commit SHA of an EIP release tag, the same SHA as the `uses:` line. It supplies the generator and the publish script. |
| `eip-repository` | `IcodeNet/icode-engineering-intelligence-platform` | Where `eip-ref` is read from, for a mirror or a fork. |
| `issue-label` | `repo-health` | The label on each weekly issue, created when missing. One line of at most 50 characters, without a comma and not starting with `-`. An existing label keeps its colour and description. |
| `close-previous` | `true` | After the new issue is open, close the open issues with `issue-label` that the github-actions app opened, each with a comment that links the new issue. Issues opened by people are never closed. |
| `report-command` | empty | Advanced: your own generator (see below). Empty runs the built-in `default_report.py`. |
| `details-dir` | empty | Only with `report-command`: the folder, relative to the repository root, that your command writes its detail files to. Every `*.md` file in it is posted, including files the repository already holds there, and no folder on the path may be a symbolic link. Empty uses a fresh folder outside the checkout, which the built-in generator always uses. |
| `stuck-after-days` | `5` | An open pull request older than this many days is listed as stuck, and so is a dependency update. A whole number from 1 to 90. |
| `review-verdict-pattern` | empty | Advanced: a regular expression with a group named `verdict` that makes a pull request comment count as a review. Empty uses the built-in pattern; see [Review rule](#review-rule). A slow pattern can hold the job until it times out. |
| `exclude-author-reviews` | `false` | Leave out reviews and verdict comments from the pull request author's own account. |
| `review-artifact-prefix` | `eip` | The `artifact-prefix` of your EIP review workflow. The report reads the `<prefix>-run-summary` artefacts for the new EIP findings; see [Quality and stability](#quality-and-stability). 1 to 80 letters, digits, `.`, `_` or `-`. |
| `dry-run` | `false` | Build the report and write it to the job summary, and upload it with the week's numbers as the `repo-health-report` artefact, instead of opening an issue. Runs whose event is not `schedule` or `workflow_dispatch` are always dry runs. |

The workflow has two outputs: `title` (the issue title) and `issue-url` (empty in a dry run).

## How it works

1. **Trigger.** Your caller runs on its schedule or by hand. Issues are opened only by scheduled or manual runs (`schedule` and `workflow_dispatch` events). A call from any other event, such as `pull_request`, `merge_group`, `workflow_run` or `push`, always runs as a dry run, so it never opens issues from a pull request. The reusable workflow has no `pull_request` trigger of its own.
2. **Read the delivery data (job `flow`).** With `contents: read`, `pull-requests: read` and `actions: read` only, it checks out EIP at `eip-ref` (not your repository) and runs `delivery_flow.py collect`, which reads through `gh api` (REST only): the repository's default branch, the pull requests closed in the last five weeks and the open ones (100 per page, at most 10 and 3 pages), the newest completed push run of each workflow on the default branch within the last five weeks, the completed workflow runs of the five weeks with the attempt before the passing one of each run that passed on a later attempt, the list of EIP review results (`<prefix>-run-summary` artefacts), and, newest merges first and then open pull requests, each pull request's size and timeline (commits, reviews, comments and leaving draft) and the runs on an open pull request's head commit, then the review results of merged pull requests, then the list of changed files of each merged pull request from the team (newest merge first, at most 100). It makes at most 400 calls by default, under GitHub's limit of 1,000 an hour for a workflow token, which the repository's other workflows share in that hour; when the budget runs out, the rest are counted without their stages, and the issue says so. It keeps no login and no comment text (only verdicts), and passes a snapshot file to the next job as a one-day artefact, with its artefact id, size and SHA-256 as job outputs. It never fails the run.
3. **Check the hand-over.** The `health` job downloads the snapshot by that artefact id, not by name, and passes it on only when its size (at most 20 MiB) and SHA-256 match the `flow` job's outputs. Anything else counts as "delivery data not available".
4. **Set-up (job `health`).** With `contents: read` and `issues: write` only, it checks out EIP at `eip-ref` and moves it to the runner's temporary folder, then checks out your repository with `persist-credentials: false`. Your repository's files cannot change the EIP code that runs. This job makes no API call before it publishes.
5. **Generate.** It runs `default_report.py` with the snapshot (or your `report-command`) and writes the report and the week's numbers outside the checkout.
6. **Publish.** It creates the label if needed, opens an issue with line 1 (without `# `) as the title and the report as the body, posts each `*.md` detail file as a comment in file-name order, then closes last week's issue. The title and the file contents are passed to `gh` as data, never as shell text. It uploads the week's numbers as the `repo-health-week` artefact.

The report itself always succeeds: a low score never fails the run.

## Advanced: your own generator

Set `report-command` to a shell command that runs from the root of your checkout and:

- prints the report as Markdown to standard output, with the title on line 1 in the form `# Title`;
- writes one Markdown file per category into the folder named by the `REPO_HEALTH_DETAILS_DIR` environment variable, named `01-xxx.md`, `02-xxx.md` and so on (the numbers set the comment order).

`REPO_HEALTH_FLOW_SNAPSHOT` names the delivery flow snapshot file, which may be missing. With your own generator, no `repo-health-week` artefact is uploaded.

`GH_TOKEN` is set for the command, so it can read last week's issue to build a trend. That token has `issues: write`, and the command can also change the EIP checkout in the runner's temporary folder that later steps run from. Running it is your choice: give it only code from your own default branch that you trust. Install any tools it needs inside the command, for example:

```yaml
    with:
      eip-ref: <sha>
      report-command: corepack enable && pnpm install --frozen-lockfile && pnpm run --silent report:repo-health
      details-dir: health-details
```

Set `details-dir` when the command always writes to a fixed folder; `REPO_HEALTH_DETAILS_DIR` then names that folder. Every `*.md` file in it is posted, so keep the folder for the detail files only.

To run the built-in generator locally:

    python3 default_report.py [--repo PATH] [--details-dir DIR] [--format markdown|json]

It uses the Python 3 standard library only, makes no network calls, and always exits 0. Without a snapshot it prints the file checks only; `--format json` prints them as structured data. For the full report, collect a snapshot first (it needs `gh`, signed in with read access to the repository):

    python3 delivery_flow.py collect --repository <org>/<repo> --out /tmp/snapshot.json [--review-verdict-pattern REGEX] \
      [--review-artifact-prefix PREFIX]
    python3 default_report.py --repo PATH --flow-snapshot /tmp/snapshot.json --week-json /tmp/repo-health-week.json \
      [--stuck-after-days N] [--exclude-author-reviews]

### Sample output

`sample-report.json` is a **synthetic sample** of the file checks. It is the JSON output of `default_report.py` run against the invented fixture `reporting/tests/fixtures/acme-orders-web/`, and it does not describe a real repository. A test fails if the file differs from what the generator produces. To refresh it:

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
- `.github/workflows/eip-repo-health-self-test.yml` calls the reusable workflow from the same pull request in dry-run mode against EIP itself and asserts the report's title line, its sections (Quality and stability included) and detail files, and that the `repo-health-week` artefact parses, read the delivery data and the workflow runs, and equals the hidden block.
- `reporting/tests/test_delivery_flow.py` checks the collector and the analysis against the recorded REST replies in `reporting/tests/fixtures/repo-health-flow/api.json`: the window, pagination and its cap, the API budget (also before the lists are complete), failures, no login or comment text kept, forks, old default branch runs, the stages (draft time included) and the bands, the review rule (whole-word verdicts, formal comment reviews by the author or a bot, line splitting, custom and invalid patterns, author exclusion), each stuck reason, the score rules and caps, the headline, escaping and @mention redaction of titles, links rebuilt from the number, the hidden block, the snapshot check (size, SHA-256, links), the JSON Schema and the sample.
- `reporting/tests/test_repo_health_quality.py` checks quality and stability against the same recorded replies: the CI pass rate and what it leaves out (forks, cancelled runs, other events), pull requests found by their head commit, flaky runs from the attempt before the passing one (failed, cancelled and restarted, passed, not checked, the cap, at least 2), runs matched by an earlier commit, runs read past the page limit, reverts, new EIP findings from zipped review results (and `ResolvedCount` never read), refused artefacts (older, expired, from a fork, oversized, malformed or of another major version), the "not available" reasons and their order, the budget, the quality rules and their thresholds, escaping and the JSON Schema.
- `reporting/tests/test_repo_health_repeated.py` checks repeated issues and hotspots against the same recorded replies: file lists read only for merged pull requests from the team (never for a fork), accounts kept as numbers, hostile file names (one line, no mention, kept inside their code span in the table and the hidden block), no security alert call, an exhausted budget ("not available" and "at least" counts), recurring failures and what does not recur, rework within 14 days and its 4-week average, hotspots without shared files, knowledge concentration and its minimums, recurring chores, that the section takes no points, the list cap and missing data.
- `reporting/tests/test_default_report.py` checks the generator against the fixture, its edge cases, the rendered `--default` workflow and that `sample-report.json` matches the generator output; `reporting/tests/test_repo_health_docs.py` keeps this page's template block and sample in step with the files.
- `reporting/tests/test_render.py` checks `render.py`.
