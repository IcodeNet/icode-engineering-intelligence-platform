# The repo health week document

Each run of the weekly [repo health report](../reporting/repo-health/README.md) writes the week's numbers as one JSON document, `repo-health-week.json`, so that a dashboard can read them without parsing the issue text.

- **Schema:** [`schemas/repo-health-week.schema.json`](../schemas/repo-health-week.schema.json), version 1.5, the field reference. The [versioning rules](schema-versioning.md) apply: read the major part of `schemaVersion` and ignore properties you do not know. A new property raises the minor version; a removed or renamed one raises the major version.
- **Where it is:** the `repo-health-week` artefact of each run of `eip-repo-health.yml` (kept for the repository's artefact retention period, 90 days unless the repository sets less), and a hidden block at the end of the issue body.
- **Sample:** [`docs/samples/repo-health-week.json`](samples/repo-health-week.json), built from the synthetic fixtures for the invented repository `acme-co/acme-orders-web`; a test fails when it differs from what the code writes.
- **No AI, and numbers for the team.** The numbers come from the GitHub REST API and the checked-out files. No login, no comment text, no branch name except the default branch's and no commit message is collected, and every `@mention` in a pull request title, workflow name or file path is written as `@…`. In workflow names and the default branch's name, line breaks (NEL, U+0085, and the line and paragraph separators, U+2028 and U+2029) and the characters that reorder text (the bidi controls U+200E, U+200F, U+061C, U+202A to U+202E and U+2066 to U+2069) are written as `?`. Titles, workflow names and file paths are otherwise as written, so they can still name a person. Knowledge concentration tells accounts apart by a number that exists only in the run's snapshot; no login reaches the document.

## Reading it from the issue

The hidden block is three lines at the end of the issue body. GitHub does not show it:

```text
<!-- eip-repo-health-week 1.5
{"actions":[...],"blockages":{...},"flow":{...},"history":{...},"quality":{...},"repeated":{...},"schema":"eip-repo-health-week","schemaVersion":"1.5",...}
-->
```

**Trust only the workflow's own issues.** Anyone who can open an issue can write a block that looks like this one. Read it only from an issue that `github-actions[bot]` opened (user type `Bot`) with the repo health label, or read the `repo-health-week` artefact of the workflow's run instead. The report reads its own earlier issues this way for the [stored weeks](#history), with further checks.

**Escape the text fields.** `headline`, the `do` and `why` sentences of each action (they can hold a workflow or branch name), every pull request `title`, every `workflow` name (in `blockages`, `quality` and `repeated`), every file `path` and every chore `pattern` (in `repeated`) are raw, untrusted text from the repository: the headline sentences hold pull request titles. Escape them before showing them as HTML or Markdown, and build no link from them; the `url` fields are built from the server, the repository and a number.

Find the line that starts with `<!-- eip-repo-health-week `, parse the next line as JSON and check that the line after it is `-->`. Split the body on line feeds only (after turning CRLF into LF). The JSON is written with ASCII escapes, and every `--` inside it is written as `-\u002d` (a hyphen, then the JSON escape of a second hyphen), so the block can never end early; a JSON parser reads both back as the original text. `read_hidden_block` in `reporting/repo-health/delivery_flow.py` does this.

## What it holds

| Property | What it is |
|----------|------------|
| `schema`, `schemaVersion` | Always `eip-repo-health-week`, and the version, `1.5` |
| `repository`, `generatedAt` | `<owner>/<repo>`, and when the delivery data was read |
| `window` | The 7 days the numbers cover (`start`, `end`) and the number of earlier 7-day periods the averages use, 4 |
| `settings` | The settings the numbers were computed with: `stuckAfterDays`, `reviewWaitHours` (24), `verdictPattern`, `excludeAuthorReviews`, the cycle time bands that [Swarmia](https://www.swarmia.com/benchmarks), an engineering-metrics company, publishes (`greatUnderHours` 24; `goodUnderWorkingHours` 120, that is 5 working days × 24 hours, counted Monday to Friday in UTC) and the small pull request size (400 lines, a common guideline); since 1.1 also `qualityRules` (the thresholds of the quality rules: 85% of default branch runs and 60% of pull request runs passing first time, more than 2% flaky runs and at least 2, 3 new EIP findings a week, and the minimum numbers of runs) and `reviewArtifact` (the EIP review artefact read for the findings, `<prefix>-run-summary`); since 1.2 also `repeatedRules` (the thresholds of the repeated issues and hotspots section and `sharedFiles`, the file names left out of rework and hotspots); since 1.4 also `actionRules` (`maxShown`, 3; `order`, every action code in priority order; and the threshold of the `check-delivery-drop` rule, `deliveryDropPoints` 15 and `deliveryDropMinimumWeeks` 2); since 1.5 also `notApplicable` (see [Not applicable checks](#not-applicable-checks)) |
| `scores` | `delivery` (score, traffic light and the `deductions` that applied, each with its rule code, points, count and a plain-English explanation; since 1.1 a rate rule, `ci-default-branch`, `ci-pull-requests` or `flaky-runs`, also has `percent`, the share it measured, and its `count` is the runs it counted) and `hygiene` (score and traffic light); since 1.3 each also has `trend`, a measure (see below) whose 4-week average and direction come only from the scores stored in the report's earlier issues (`history`) |
| `headline` | The three headline sentences of the issue as plain text |
| `actions` | Since 1.4. At most 3 [recommended actions](#recommended-actions), highest priority first; empty when no rule triggered or the delivery data is missing |
| `actionsNotShown` | Since 1.4. The codes of the rules that also triggered but are not shown, because only 3 are, in priority order |
| `flow` | Merged pull requests, dependency updates merged, cycle time and its stages in hours (each stage its own median, so they do not add up to the total), the band of this week's median cycle time and the count per band, the share merged without review (`mergedWithoutReviewPercent`) and the count (`mergedWithoutReviewCount`), size and the share of small pull requests, and this week's merged pull requests; `null` when the delivery data is missing |
| `blockages` | The default branch's state and failing workflow runs, the stuck pull requests with their reason codes (`external` marks one from outside the team, which takes no points), the pull requests waiting for review, and the dependency updates left open, each list with its full count; `null` when the delivery data is missing |
| `quality` | Since 1.1. Quality and stability, described below; `null` when the delivery data is missing |
| `repeated` | Since 1.2. Repeated issues and hotspots, described below; `null` when the delivery data is missing. Information only: it takes no points off either score |
| `history` | Since 1.3. The earlier weekly reports the averages were read from, described [below](#history); `null` only in documents written before 1.3 |
| `hygiene` | The Repo hygiene score, how many file checks ran and apply (`checks`) and how many failed, the category scores and the weakest category; since 1.5 also `private` and `notApplicable` (see [Not applicable checks](#not-applicable-checks)) |
| `limits` | Whether the delivery data was read (`available`, and `reason` when not), `listCap` (the most entries kept per list: 20, or fewer when long titles would take the issue over its size limit), the API calls made and the budget, and `incomplete` codes for data that is only partly read |

Every measure in `flow`, `quality` and `repeated` has the same shape:

| Property | What it is |
|----------|------------|
| `thisWeek` | The value for the 7 days before the run, or `null` without data |
| `average` | The mean of the four earlier 7-day periods that have data, or `null` |
| `averageWeeks` | How many of those four periods had data |
| `storedWeeks` | Since 1.3. How many of those periods took their number from the report's earlier weekly issues, because this week's API data does not show them in full ([stored weeks](#history)); 0 when none did |
| `direction` | `up`, `down`, `steady` (within 10% of the average) or `none` |
| `better` | `true` when the change is an improvement, `false` when worse, `null` when steady or not comparable |

## Quality and stability

`quality` (since 1.1) holds five parts. [Quality and stability](../reporting/repo-health/README.md#quality-and-stability) explains how each is counted.

| Property | What it is |
|----------|------------|
| `available` | `true` when the workflow runs or the EIP review results were read |
| `ci` | The share of finished workflow runs (passed or failed) that passed on their first attempt, in per cent: `defaultBranch` (runs on a push to the default branch) and `pullRequests` (runs started by a pull request on a branch of the repository), each a measure with `runs` and `passedFirstTime` for this week; `failedThisWeek` (linked runs) and `failedCount`; `forkRunsLeftOut` (pull request runs on forks' branches, left out of every number; only their count is kept); `partial` and `readFrom` (when a run list stopped at its page limit). `null` when the runs could not be read |
| `flaky` | Runs that passed only after a failed attempt (the attempt just before the passing one is read through the API): `ratePercent` per week (a measure: the share of finished runs), `thisWeekCount`, `finishedThisWeek`, this week's linked runs (`thisWeek`) and `byWorkflow`; `restartedThisWeek` and `restartedCount` (runs stopped and started again, which count as passing and take no points); `uncheckedCount` (runs whose earlier attempt was not checked, left out of the shares); `partial`. `null` when the runs could not be read |
| `reverts` | Merged pull requests whose title starts with "Revert": `count` per week, this week's pull requests and `thisWeekCount` |
| `findings` | New EIP findings per week (`new`, a measure), from `Baseline.NewFindings` of each merged pull request's review result; `available` and, when not, `reason` in plain English; `artifact`, the artefact name read; `coverage` (this week's merged pull requests, those with a usable result, and those whose result had no baseline); and `thisWeek`, the pull requests with their counts. The EIP review keeps these results for its `artifact-retention-days` input (14 days by default); 35 or more covers the five weeks. `Baseline.ResolvedCount` is never read: a pull request's review checks only the files it touched, so that count also holds the baseline findings of every other file |
| `findingsFixed` | Since 1.3. EIP findings fixed on the whole default branch this week: the fingerprints (codes that identify one finding each) in the default branch's baseline (the `<prefix>-baseline` artefact the EIP review saves on each push to the default branch) from before the week started that are gone from the newest one. `fixed` (a measure: this week from the baselines, earlier weeks only from stored weeks; higher is better), `added` (fingerprints new in the newest baseline), `sameBaseline` (`true` when no new baseline was published this week, so nothing changed), `start` and `end` (each with `count`, `at` and the linked `run`), `artifact`, and `available` and `reason`. Information only: it takes no points. A fingerprint is made from the finding's rule, file and message, so a finding also leaves the baseline when its file is deleted, it is suppressed, its rule is turned off or an EIP upgrade changes its fingerprint, and it counts once as fixed and once as added when its file is renamed or moved or its message changes |
| `pointsOff` | The points the quality rules took off Delivery health this week |

A run in `ci.failedThisWeek`, `flaky.thisWeek` or `flaky.restartedThisWeek` has `workflow` (untrusted text: escape it), `url` (built from the server, the repository and the run id), `where` (`default-branch` or `pull-request`), `attempt`, and `pullRequest` (`number` and `url`, or `null`).

## Repeated issues and hotspots

`repeated` (since 1.2) holds six parts. [Repeated issues and hotspots](../reporting/repo-health/README.md#repeated-issues-and-hotspots) explains how each is counted. `scored` is always `false` and `pointsOff` always `0`: the section is information only.

| Property | What it is |
|----------|------------|
| `recurringFailures` | Workflows that failed at least 3 times this week on at least 2 places (different pull requests, or the default branch): `workflows` per week (a measure; a week the run list did not fully cover has no value), and `thisWeek`, each with `workflow` (untrusted text), `failures`, `pullRequests` (different identified pull requests), `unidentifiedRuns` (failed runs whose pull request is not known; together they count as one place), `defaultBranch`, `weeklyAverage` and up to five linked `runs`; `partial`; `available` and `reason` |
| `rework` | Files changed by pull requests merged this week that another merged pull request changed in the 14 days (`windowDays`) before: `ratePercent` per week (a measure; only weeks whose 14 days before lie inside the five weeks read are measured, so the API data covers at most two earlier weeks; since 1.3 stored weeks can fill the other two), `files`, `reworkedFiles`, `coverage` (merged this week, and with their file list read), `partial` and, when partial, `lowerBound`; `thisWeek`, each with `path`, `pullRequest`, `earlier` and `days` |
| `hotspots` | Files changed by at least 3 merged pull requests in the five weeks: `count` (a five-week measure, so no average), `files` (at most 10, each with `path`, `pullRequests`, `thisWeek`, `weeklyAverage`, `direction` and up to five `links`), `partial`, and `findings` (`available` is `false`, with the `reason` EIP findings are not matched to files) |
| `knowledge` | Knowledge concentration: `sharePercent`, the share of hotspot files where one account opened at least 75% of the pull requests that changed them, with `files` and `of`; `null` values and a `reason` when there are fewer than 3 hotspot files or only one account |
| `chores` | Recurring chores: `count` and `groups`, each with `pattern` (the title in lower case with numbers as `#`; untrusted text), `example` (the newest pull request), `count`, `thisWeek` and `links` |
| `security` | Open security alerts: `available` is `false`; `alerts` names each kind (`dependabot`, `code-scanning`, `secret-scanning`) and the permission it would need (`needs`, Markdown); `open` is `null` |

Dependency updates and pull requests from forks are left out of all six parts, and so are their workflow runs (a run of a dependency update's pull request, and every run on a fork's branch); a fork's file list is never read. A file list of exactly 100 files is cut (`files-truncated`) only when the pull request changed more than 100 files; a week that needs a cut list is `partial`.

## Recommended actions

`actions` (since 1.4) holds at most three actions, from the fixed rules in [Recommended actions](../reporting/repo-health/README.md#recommended-actions), highest priority first. No AI is used. An action appears only when this week's numbers trigger it. The list is empty when no rule triggered (the issue says "No action stands out this week") and when the delivery data is missing (`limits.available` is `false`).

| Property | What it is |
|----------|------------|
| `code` | The rule's stable code, one of `settings.actionRules.order`: `fix-default-branch`, `decide-stuck-pull-requests`, `review-waiting-pull-requests`, `fix-recurring-failure`, `fix-flaky-runs`, `reduce-ci-failures`, `learn-from-reverts`, `handle-new-findings`, `shorten-cycle-time`, `close-dependency-updates` or `check-delivery-drop` |
| `priority` | The rule's place in EIP's own order, 1 the highest |
| `do` | What to do, in one plain sentence (untrusted text: escape it) |
| `why` | Why, naming the number that triggered it, with "at least" or "from X of Y merged pull requests read" when the data was only partly read (untrusted text: escape it). Pull requests are named by number only, never by title |
| `trigger` | `value` (this week's number), `threshold` (the rule's threshold: the action triggers at it or above, except `fix-flaky-runs`, over it, and `reduce-ci-failures`, under it; when both pass rate rules took points, `reduce-ci-failures` holds the first, the default branch's rate, and its `why` names both) and `unit` (what the number counts, in words; `working hours` for `shorten-cycle-time`, counted Monday to Friday in UTC, like its threshold of 120). `value` is `null` only for `shorten-cycle-time` when the median in working hours is not known |
| `links` | At most 5 links behind the number, each with `kind` (`pull-request`, `run`, `issue`, an earlier weekly report, or `doc`, a page that explains the step), `number` (`null` for a run or a doc), `url` (built from the server, the repository and a number; for a doc, a link to EIP's [baseline decisions](baseline-decisions.md) page (and its caller-template section), worked out from the report's own documentation page (`--docs-url`), or Swarmia's cycle time benchmarks), `title` (for a doc, what the page explains; otherwise `null`), and for a run `workflow` (untrusted text), `where` (`default-branch` or `pull-request`) and `pullRequest` (its number when known) |
| `linksNotShown` | How many more pull requests or runs are behind the number than the links show; the issue says "and N more under" the section that lists them. For `reduce-ci-failures` it counts every failed run of the week in the Quality and stability table (`quality.ci.failedCount`), on the default branch and on pull requests |
| `weeksRunning` | 1, or how many weeks running the action was recommended: this week and each earlier week in a row, back from 1 week ago, whose stored report showed the same code (at most 5) |
| `earlierIssues` | Those earlier reports (`number` and `url`), newest first |

## Not applicable checks

Since 1.5. A file check marked not applicable neither counts nor costs points in Repo hygiene; see [Not applicable checks](../reporting/repo-health/README.md#not-applicable-checks) for the rule and the workflow's `not-applicable` input.

| Field | What it holds |
|-------|---------------|
| `settings.notApplicable.setting` | `default` (LICENSE and CODEOWNERS are not applicable when the repository is private), `none` (every check applies) or `list` (exactly the checks in `checks`) |
| `settings.notApplicable.checks` | With `list`, the check ids the input names; otherwise empty |
| `settings.notApplicable.privateDefault` | The checks that are not applicable by default in a private repository: `license` and `codeowners` |
| `settings.notApplicable.allowed` | Every check id the input accepts, a fixed list: `readme`, `license`, `codeowners`, `security`, `workflows`, `pinned`, `tests`, `large-files`, `todos` |
| `hygiene.private` | GitHub's `private` flag of the repository: `true`, `false`, or `null` when it could not be read (then every check applies under `default`) |
| `hygiene.notApplicable` | Each check that was not applicable this week: `id`, `category`, `title` (the check's fixed title), `reason` (`private-repository` or `setting`, the input) and `explanation` (the reason in plain English, a fixed text). Empty when every check applies |

`hygiene.checks` counts only the checks that apply, and `hygiene.skipped` the checks that could not run. When no check applies, `hygiene.score` and `scores.hygiene.score` are `null`.

`history.hygieneDifferentSetupWeeks` counts the earlier weeks left out of the Repo hygiene average because they were scored with a different set of not applicable checks: a week document before 1.5 counts as none marked, and one whose list is malformed counts as different. `scores.hygiene.trend` uses only the weeks with the same set.

## History

`history` (since 1.3) names the earlier weekly reports that the 4-week averages were read from. The report lists the newest 30 issues with its label in one REST call and reads back the hidden block of each it can trust; [Weekly trends](../reporting/repo-health/README.md#weekly-trends) explains the checks, which numbers are read and why the issues were chosen over run artefacts.

| Property | What it is |
|----------|------------|
| `available` | `true` when the list of earlier issues was read, even when no earlier week was found in it |
| `reason` | Why not, in plain English; `null` when available |
| `label` | The label the earlier issues must carry (the `issue-label` input) |
| `listed`, `used` | Issues listed (at most 30), and earlier weeks found (0 to 4) |
| `skipped` | Issues listed but not used, counted per reason code (below) |
| `weeks` | The four earlier weeks: `weeksAgo` (1 to 4), `found`, `issue` (`number` and `url`, built from the server, the repository and the number; `null` when none was found) and `generatedAt` |
| `apiCalls` | REST calls made to list the earlier issues (1), by the report job; they are not part of `limits.apiBudget`, which is the flow job's |

| Reason code | The issue was not used because it is |
|-------------|---------------------------------------|
| `not-an-issue` | not an issue (a pull request or a malformed entry) |
| `not-the-workflow` | not opened by `github-actions[bot]` (user type `Bot`), the account the workflow opens its issues as |
| `no-label` | without the report's label |
| `no-block` | without exactly one readable block of weekly numbers: a body over 65,536 characters, no block or more than one, a JSON line over 60,000 characters, or JSON that does not parse (`NaN` and `Infinity` included) |
| `schema-version` | not an `eip-repo-health-week` document of schema version 1 |
| `other-repository` | the numbers of another repository |
| `time-mismatch` | not dated from a day before to 10 minutes after the issue was opened |
| `same-week` | an earlier report of this same week |
| `outside-the-weeks` | not 1 to 4 weeks old, give or take 36 hours |
| `duplicate` | a second report for a week that already has one closer to a whole number of weeks old |

Of a used issue only the two scores and this week's value of the measures in `flow.merged`, `quality.ci`, `quality.flaky`, `quality.reverts`, `quality.findings`, `quality.findingsFixed`, `repeated.recurringFailures` and `repeated.rework` are read, each checked for type and range, and a share only when its own week was read in full. Since 1.4 the `code` of each of the first 3 `actions` is read too, and kept only when it is one of the known codes, for `weeksRunning`. No text of an earlier issue reaches the document.

Times are in hours, UTC timestamps are ISO 8601, and the reason codes are those of [Why a pull request is stuck](../reporting/repo-health/README.md#why-a-pull-request-is-stuck).

### Incomplete codes

| Code | Meaning |
|------|---------|
| `budget` | The budget of API calls ran out, so some pull requests were counted without their stages, size or reason. |
| `closed-list-truncated` | The list of closed pull requests stopped at its page limit, so older weeks may be undercounted; the merged count then has no average. |
| `open-list-truncated` | The list of open pull requests stopped at its page limit. |
| `timeline-truncated` | A pull request's history was longer than the page limit, so its later events were not read. |
| `runs-unreadable` | The workflow runs of the default branch could not be read; its state is `unknown`. |
| `detail-failures` | Some pull requests could not be read and are counted without their stages, size or reason. |
| `runs-list-truncated` | Since 1.1. A list of workflow runs stopped at its page limit (300 default branch runs, 1,000 pull request runs) before the start of the five weeks: `quality.ci.readFrom` names the oldest run read. A week that was only partly read has its shares measured on the runs read and no re-run count; `quality.ci.partial` is `true` when this week itself was only partly read. |
| `runs-list-unreadable` | Since 1.1. The list of workflow runs could not be read; `quality.ci` and `quality.flaky` are `null`. |
| `attempts-not-checked` | Since 1.1. Some runs that passed on a later attempt were not checked (at most 20 earlier attempts are read); they are left out of the CI shares and `quality.flaky.uncheckedCount` counts this week's. |
| `findings-list-truncated` | Since 1.1. The list of EIP review results stopped at its page limit (300 artefacts), so older pull requests have no findings numbers. |
| `findings-list-unreadable` | Since 1.1. The list of EIP review results could not be read; the findings are not available. |
| `findings-budget` | Since 1.1. The budget of API calls (or the cap of 30 review results per report) ran out before every EIP review result was read. |
| `findings-unreadable` | Since 1.1. Some EIP review results could not be read: too large, not a zip with exactly one `run-summary.json`, or not version 1. |
| `files-budget` | Since 1.2. The budget of API calls (or the cap of 100 file lists per report) ran out before every merged pull request's list of changed files was read; rework and hotspots are measured on the lists read and marked `partial`. |
| `files-unreadable` | Since 1.2. Some merged pull requests' lists of changed files could not be read. |
| `files-truncated` | Since 1.2. A merged pull request changed more than 100 files; only its first 100 were read, and the rework and hotspot weeks that need it are `partial`. |
| `baseline-budget` | Since 1.3. The budget of API calls ran out before the default branch's EIP baselines were read (they need 5 calls); `quality.findingsFixed` is not available. |
