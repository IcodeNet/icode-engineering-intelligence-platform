# The repo health week document

Each run of the weekly [repo health report](../reporting/repo-health/README.md) writes the week's numbers as one JSON document, `repo-health-week.json`, so that a dashboard can read them without parsing the issue text.

- **Schema:** [`schemas/repo-health-week.schema.json`](../schemas/repo-health-week.schema.json), version 1.0, the field reference. The [versioning rules](schema-versioning.md) apply: read the major part of `schemaVersion` and ignore properties you do not know. A new property raises the minor version; a removed or renamed one raises the major version.
- **Where it is:** the `repo-health-week` artefact of each run of `eip-repo-health.yml` (kept for the repository's artefact retention period, 90 days unless the repository sets less), and a hidden block at the end of the issue body.
- **Sample:** [`docs/samples/repo-health-week.json`](samples/repo-health-week.json), built from the synthetic fixtures for the invented repository `acme-co/acme-orders-web`; a test fails when it differs from what the code writes.
- **No AI, and numbers for the team.** The numbers come from the GitHub REST API and the checked-out files. No login and no comment text is collected, and every `@mention` in a pull request title is written as `@…`. Titles and workflow names are otherwise as written, so they can still name a person.

## Reading it from the issue

The hidden block is three lines at the end of the issue body. GitHub does not show it:

```text
<!-- eip-repo-health-week 1.0
{"blockages":{...},"flow":{...},"schema":"eip-repo-health-week","schemaVersion":"1.0",...}
-->
```

**Trust only the workflow's own issues.** Anyone who can open an issue can write a block that looks like this one. Read it only from an issue that `github-actions[bot]` opened (user type `Bot`) with the repo health label, or read the `repo-health-week` artefact of the workflow's run instead.

**Escape the text fields.** `headline`, every pull request `title` and every `workflow` name are raw, untrusted text from the repository: the headline sentences hold pull request titles. Escape them before showing them as HTML or Markdown, and build no link from them; the `url` fields are built from the server, the repository and a number.

Find the line that starts with `<!-- eip-repo-health-week `, parse the next line as JSON and check that the line after it is `-->`. Split the body on line feeds only (after turning CRLF into LF). The JSON is written with ASCII escapes, and every `--` inside it is written as `-\u002d` (a hyphen, then the JSON escape of a second hyphen), so the block can never end early; a JSON parser reads both back as the original text. `read_hidden_block` in `reporting/repo-health/delivery_flow.py` does this.

## What it holds

| Property | What it is |
|----------|------------|
| `schema`, `schemaVersion` | Always `eip-repo-health-week`, and the version, `1.0` |
| `repository`, `generatedAt` | `<owner>/<repo>`, and when the delivery data was read |
| `window` | The 7 days the numbers cover (`start`, `end`) and the number of earlier 7-day periods the averages use, 4 |
| `settings` | The settings the numbers were computed with: `stuckAfterDays`, `reviewWaitHours` (24), `verdictPattern`, `excludeAuthorReviews`, the cycle time bands that [Swarmia](https://www.swarmia.com/benchmarks), an engineering-metrics company, publishes (`greatUnderHours` 24; `goodUnderWorkingHours` 120, that is 5 working days × 24 hours, counted Monday to Friday in UTC) and the small pull request size (400 lines, a common guideline) |
| `scores` | `delivery` (score, traffic light and the `deductions` that applied, each with its rule code, points, count and a plain-English explanation) and `hygiene` (score and traffic light) |
| `headline` | The three headline sentences of the issue as plain text |
| `flow` | Merged pull requests, dependency updates merged, cycle time and its stages in hours (each stage its own median, so they do not add up to the total), the band of this week's median cycle time and the count per band, the share merged without review (`mergedWithoutReviewPercent`) and the count (`mergedWithoutReviewCount`), size and the share of small pull requests, and this week's merged pull requests; `null` when the delivery data is missing |
| `blockages` | The default branch's state and failing workflow runs, the stuck pull requests with their reason codes (`external` marks one from outside the team, which takes no points), the pull requests waiting for review, and the dependency updates left open, each list with its full count; `null` when the delivery data is missing |
| `hygiene` | The Repo hygiene score, how many file checks ran and failed, the category scores and the weakest category |
| `limits` | Whether the delivery data was read (`available`, and `reason` when not), `listCap` (the most entries kept per list: 20, or fewer when long titles would take the issue over its size limit), the API calls made and the budget, and `incomplete` codes for data that is only partly read |

Every measure in `flow` has the same shape:

| Property | What it is |
|----------|------------|
| `thisWeek` | The value for the 7 days before the run, or `null` without data |
| `average` | The mean of the four earlier 7-day periods that have data, or `null` |
| `averageWeeks` | How many of those four periods had data |
| `direction` | `up`, `down`, `steady` (within 10% of the average) or `none` |
| `better` | `true` when the change is an improvement, `false` when worse, `null` when steady or not comparable |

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
