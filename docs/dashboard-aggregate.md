# Dashboard aggregate

The reusable workflow `.github/workflows/eip-dashboard-aggregate.yml` gathers the [dashboard records](dashboard-record.md) of many repositories into one dataset in a private repository of your organisation, and renders a static [fleet view](#fleet-view) of it.

## What stays inside your GitHub

- The workflow runs in **your** private dashboard repository, on **your** runners, with **your** GitHub App.
- It reads the `<artifact-prefix>-dashboard-record` artefacts of your repositories through the GitHub REST API and commits the dataset to your dashboard repository. Nothing is sent anywhere else, and no EIP service receives data.
- The only thing it takes from the public EIP repository is the script and the schema, at the `eip-ref` you pin.

## Set it up

1. **Create a private repository** for the dataset, for example `acme-co/eip-dashboard`.
2. **Create a GitHub App** owned by the organisation, with the repository permission **Actions: Read** (Metadata: Read is added by GitHub). It needs no write permission and no webhook. Install it on the repositories you want on the dashboard. The workflow mints a token with Actions read only, for the listed repositories only, and the token is revoked when the job ends.
3. **Add the secrets** to the dashboard repository: `EIP_DASHBOARD_APP_CLIENT_ID` (the App's client ID) and `EIP_DASHBOARD_APP_PRIVATE_KEY` (a private key of the App).
4. **Add a caller workflow** on a schedule: copy [dashboard-aggregate-template.yml](dashboard-aggregate-template.yml) to `.github/workflows/eip-dashboard.yml`, set the repository list and pin `EIP_REF` to the commit SHA of the release tag in the `uses:` comment (or of a later release tag, with the comment set to that tag). The calling job grants `contents: write`, which the workflow uses with the run's own `GITHUB_TOKEN` to commit to the dashboard repository only.

If a ruleset protects the default branch of the dashboard repository, allow the workflow to push to it, or run the caller on another branch.

## Inputs and secrets

| Input | Default | What it does |
|-------|---------|--------------|
| `repositories` | (required) | Repositories to read, one `owner/name` per line, all with the same owner (the account the App is installed on), at most 100. `#` starts a comment |
| `artifact-prefix` | `eip` | The `artifact-prefix` the review workflow runs with in those repositories |
| `review-workflow` | `eip-review.yml` | File name of the caller workflow that runs the EIP review in those repositories |
| `days` | `30` | Lookback window in days, 1 to 90, for the records and run lists that are fetched and for the [outcomes](#outcomes). Artefacts are kept for the retention the review workflow sets, so a longer window finds only the records that remain |
| `output-dir` | `data` | Folder of the dashboard repository that holds the dataset; relative, without `..` or a leading `.`. With `render` on, it must not be `site` or a folder inside it, because the fleet view writes `site/index.html` |
| `render` | `true` | Also write and commit the [fleet view](#fleet-view), `site/index.html` |
| `eip-ref` | (required) | Tag or commit SHA of the EIP repository to take the script and schema from; use the same value as in the `uses:` line, so no unpinned code runs with write access |

| Secret | What it is |
|--------|------------|
| `app-client-id` | Client ID of the GitHub App |
| `app-private-key` | Private key of the GitHub App |

The output `records-accepted` is the number of records accepted in the run.

## What it does

The **fetch** job, with the App token, lists the completed runs of `review-workflow` created in the window in each repository, lists the `<artifact-prefix>-dashboard-record` artefacts of those runs and downloads only those. Each record is validated and the accepted ones are staged as a short-lived artefact of the run. It also lists the newest runs of `review-workflow` created in the window, in any status, for the [run list](#run-lists) of each repository; listing runs needs only the App's **Actions: Read**, so the App needs no extra permission. The **commit** job, with the run's `GITHUB_TOKEN` and no App credential, validates the staged records again, writes the dataset and, when `render` is true, the fleet view, and commits them with the message `Update EIP dashboard data`. Each run list carries the time it was listed, so every run on a branch commits; a run on a tag rather than a branch commits nothing.

## Dataset

```text
data/
  index.json
  acme-co/
    acme-orders-web/
      7000000001-1.json
      7000000002-2.json
      runs.json
```

- `data/<owner>/<repo>/<runId>-<attempt>.json` holds `record`, one validated record, and `source`, what the Actions API says about its run (`repository`, `runId`, `latestAttempt`, `runCreatedAt`, `runUpdatedAt`, `headSha`, `event`, `headRepository`, `headBranch` and `kind`), written as sorted, indented JSON. A record that is already there is left as it is, so a re-run gives the same files. Records are never deleted; a record that leaves the window stays in the dataset.
- `data/<owner>/<repo>/runs.json` is the [run list](#run-lists) of the repository, replaced by each run that can list the repository.
- `kind` sorts runs by how far their result can be trusted, from the run's event, head repository and head branch and the repository's default branch (read through the API): `default-branch` (a push to the default branch), `merge-queue`, `pull-request` (a pull request from the same repository), `fork` (the head repository is another one, or unknown) or `other`.
  A tag named like the default branch also gives a `push` run with that name as its head branch, so a review caller that triggers on every `push` could have such a tag's run classed as `default-branch`. Give the `push` trigger of the review caller a `branches:` filter, as the [workflow template](workflow-template.yml) does (`push: branches: [<default-branch>]`).
- `data/index.json` holds `schemaVersion` (`1.1`), `outcomes`, the fleet totals of the [outcomes](#outcomes) with the window in `days`, and `repositories`, one entry per listed repository and per repository folder in the dataset, sorted by name:

| Property | What it holds |
|----------|---------------|
| `repository` | `owner/name` |
| `records`, `forkRecords` | Number of records in the dataset, and how many of them come from fork runs |
| `lastRun` | `runId`, `runAttempt`, `runCreatedAt`, `timestamp`, `event`, `pullRequest` and `headSha` of the last run: the newest `default-branch` or `merge-queue` run when there is one, otherwise the newest `pull-request` run, ordered by the API's creation time (never by the record's own time); `null` when there is neither. Fork and `other` runs are never the last run |
| `lastGateSource` | The `kind` of that run (`default-branch`, `merge-queue` or `pull-request`), or `null` |
| `eipVersion`, `lastGate`, `lastRiskTier` | The EIP version, the gate (`result` and `gatePassed`) and the risk tier of that record, or `null` |
| `totals` | Over all records except fork records: `gatePass`, `gateFail` and `gateAdvisory` runs, and the sums of `activeFindings`, `totalFindings` and `suppressedFindings` |
| `outcomes` | The repository's [outcomes](#outcomes) over the records of the window |

A `default-branch` or `merge-queue` run outranks newer pull request runs however old it is, so read `lastRun.runCreatedAt` to judge how current `lastGate` is.

The index has no generation time, so an unchanged dataset gives an unchanged index until a record leaves the window of the outcomes.

### Run lists

`runs.json` holds the newest runs of `review-workflow` in a repository, read from the Actions API in one request, so the [Runs section](#runs) of the page can show what is queued, in progress or failed. It is a file per repository, apart from `index.json` and the records, because it is a snapshot that each run replaces, while records are kept and the index changes only with them; a repository whose run listing fails keeps its last run list and the time it was listed. The run listing and the record listing fail apart: a run listing that fails is reported as `runs-listing-failed` (counted as `runListsFailed`) and the repository's records are still fetched.

| Property | What it holds |
|----------|---------------|
| `schemaVersion` | `1.0` |
| `repository` | `owner/name`, which must match the folder |
| `listedAt` | When the fetch job listed the runs, in UTC |
| `days` | The lookback window of that listing |
| `capped` | `true` when the window holds more than 50 runs, read from the API's `total_count` (or from an answer longer than 50), so the list does not hold them all |
| `runs` | At most 50 runs, newest first by creation time, each with `id` (digits), `attempt` (1 to 100), `status` (`queued`, `in_progress` or `completed`), `conclusion` (for a completed run, one of the [conclusions](#run-conclusions); otherwise `null`), `createdAt` and `updatedAt` (UTC) |

#### Run conclusions

GitHub gives each completed run a conclusion. The four in bold count as failures on the page, where they are shown in plain words.

| Conclusion | What it means | Shown as |
|------------|---------------|----------|
| **`failure`** | A job of the run failed | failed |
| **`cancelled`** | Someone or something cancelled the run before it finished | cancelled |
| **`timed_out`** | A job ran past its time limit and was stopped | timed out |
| **`startup_failure`** | The run failed before any job started, for example because the workflow file is invalid | failed to start |
| `success` | Every job passed | not shown |
| `neutral` | The run finished without a pass or fail result | not shown |
| `skipped` | The run's conditions were not met, so its jobs did not run | not shown |
| `action_required` | The run waits for a person to approve it, for example a first pull request from a fork | not shown |
| `stale` | GitHub marked the run as out of date | not shown |

The API statuses `requested`, `pending` and `waiting` count as `queued`. A run from the API with an id that is not a whole number from 1 to 20 digits, an attempt outside 1 to 100, an unknown status or a time that is not ISO 8601 with a zone is dropped and counted as `runsDropped` in the job summary; an unknown conclusion is stored as `null`. The commit job validates each staged run list again, with exactly these properties and types, distinct ids, a matching repository and at most 256 KiB, and does not use a file that fails, a symbolic link or a file with duplicate keys.

## Records are untrusted

A record comes from a run in another repository, so the workflow treats it as data. Anyone who can write to the dashboard repository is trusted: the second validation of stored files against their `source` is a consistency check, not a security boundary. The content of a pull request run's record, its counts and gate, cannot be verified: the binding below stops a record from passing as another run or pinning the summary, but not from misreporting its own run, which is why the index prefers default-branch and merge-queue runs and keeps fork runs apart.

- **Caps.** At most 1,000 runs and 1,000 artefacts listed per repository (a listing that reaches the cap is reported as `listing-capped`); at most 200 records per repository and 2,000 per run, newest first; an archive of at most 2 MiB plus zip overhead, holding exactly one member, `dashboard-record.json`, which is not a symbolic link and at most 2 MiB, a cap that applies again to the compact encoding of the validated record, at fetch and at merge alike; strings of at most 4,000 characters, at most 10,000 `details` entries and 500 keys per count map.
- **Strict validation.** Strict UTF-8 JSON with no duplicate keys, `NaN` or `Infinity`; `schemaVersion` with major version 1; every type, required property, pattern and date-time of [the schema](../schemas/dashboard-record.schema.json); the values listed there for `event`, `riskTier` and `gate.result`, with `gatePassed` agreeing with a `pass` or `fail`; every number from 0 to 10^9.
- **Bound to the run.** A pull request can upload its own record, so every record must agree with what the Actions API says about the run it came from: the same repository (never `null`), run id, `event` and `headSha` (`headSha` may be `null` only for `other`), an attempt no higher than the run's, and a `timestamp` between the run's creation and last update, within 10 minutes. A `pull_request_target` run is refused as `pull-request-target-unsupported`, because the API gives the base commit as its head while the record carries the pull request head. The index orders runs by the API's creation time, so a record cannot claim to be the newest.
- **Refusals.** A record that fails is not written. The job summary lists each refusal with the repository, run, artefact and a reason, for example `too-large`, `unexpected-members`, `not-json`, `schema-version`, `schema:$.gate:required`, `schema:$.counts.activeFindings:range`, `repository-mismatch`, `run-mismatch`, `event-mismatch`, `head-sha-mismatch` or `timestamp-outside-run`. A repository that cannot be listed is reported as `listing-failed` and the other repositories go on.
- **Normalised.** Properties the schema does not describe are dropped, and every string and map key has invisible, bidirectional and control characters removed again.
- **No symbolic links.** The dataset is never written through a symbolic link, at a file or at a folder.
- **Never run or followed.** Nothing in a record is executed, and no link or path in it is opened or fetched.
- **Details as written.** `details` is kept as the record has it: a list stays a list, and `null` (when the repository sets `dashboard.details: false`) stays `null`.

## Fleet view

With `render: true` (the default), the commit job runs `.github/scripts/eip-dashboard-render.py`, which reads the dataset and writes `site/index.html`, one self-contained page. The page shows one row per repository:

- the repository, as a link to `https://github.com/<owner>/<repo>`, the EIP version, the time of the last run (`lastRun.runCreatedAt`) and the last gate with the `kind` it came from (`lastGateSource`), and the risk tier, all from `index.json`;
- the number of records, the `pass`, `fail` and `advisory` totals and the fork records;
- a small trend of the gate over the last 20 trusted runs, oldest first, read from the per-run files with the rules of the index: `default-branch` and `merge-queue` runs, or `pull-request` runs when a repository has none, ordered by the API's creation time, with the highest attempt of each run;
- a `stale` badge when that last run is more than 14 days older than the time the page is generated.

A line under the title gives the time the page is generated at. The fleet table and the Runs section have counts only. The [Outcomes](#outcomes) section adds, for repositories whose records carry details, a capped list of rules, severities, files and lines; the page never shows finding messages.

### Runs

Under the fleet table, a Runs section reads each repository's [run list](#run-lists) and shows one row per index entry with a valid `owner/name`:

- the number of queued and in-progress runs;
- **Failures (count)**: the listed runs that failed, were cancelled, timed out or failed to start (the bold [conclusions](#run-conclusions));
- **Newest failed runs**: links to the newest five of them, with text such as "Run #7000000004 (timed out)", at `https://github.com/<owner>/<repo>/actions/runs/<id>`, built only from a valid repository name and a run id of digits;
- how many runs the list holds (marked "more not shown" when the window has more than 50, in which case older runs, and their failures, are not counted), and when they were listed.

"Last updated" above the table is the newest `listedAt` of the run lists. The section is refreshed with the rest of the dataset, on the caller's schedule (daily in the [template](dashboard-aggregate-template.yml)): it is not live, and a run that starts or ends after the listing appears only after the next aggregate run. A repository with no valid `runs.json` shows "not listed".

### Outcomes

The merge step computes what happened to the findings of each repository from the stored records created, by the API's time, in the last `days` days, and writes them to `index.json`: one `outcomes` object per repository and the fleet totals at the top. The page shows them in an Outcomes section under the Runs section, with a short explanation of every term.

They are stored in `index.json`, not in a file of their own, because, like the rest of the index, they come only from the records: they change when the records change or when a record leaves the window, and the page reads one file. The list of findings is capped at 50 per repository, so the index stays small.

Fork records never count. Pull request figures use the runs of the `pull-request` [kind](#dataset), grouped by the record's `pullRequest` number, with the highest attempt of each run, ordered by the API's creation time; the newest is the pull request's **latest run**. A pull request whose latest run has `details: null` (the repository turns the list off with the policy setting [`dashboard.details`](dashboard-record.md#details)) is counted in `pullRequestsWithoutDetails` and takes no part in the finding figures.

| Property | Shown as | How it is computed |
|----------|----------|--------------------|
| `pullRequests` | Pull requests | Pull requests with at least one run in the window |
| `pullRequestsWithoutDetails` | Without details | Pull requests whose latest run has no `details` |
| `caught` | Caught | Distinct findings, by `fingerprint` (the v2 fingerprint, which does not change when lines move), that any run of the pull request lists, when it first raises them, with `status` `new` (not on the baseline) and either active (`suppression` `null`) or dismissed (`suppression` `decision`); counted once per pull request, so the same finding in two pull requests counts twice. A finding that was caught and is later switched off still counts as caught (as silenced). It equals fixed + dismissed + silenced + other + still open |
| `fixed` | Fixed | Caught findings that an earlier run of the pull request lists and its latest run does not list at all |
| `dismissed` | Dismissed | Caught findings that the latest run lists with `suppression` `decision`, a dismissal recorded with `/eip dismiss` ([Baseline decisions](baseline-decisions.md)) |
| `silenced` | Silenced | Caught findings that the latest run lists with `suppression` `policy` or `inline` (an `eip-ignore` comment) |
| `other` | Other | Caught findings that the latest run lists with any other `suppression` value, for example one that a later EIP version adds; they are not counted as silenced |
| `open` | Still open | Caught findings that the latest run lists as active |
| `noFingerprint` | (not shown) | Entries of a latest run that would be caught but have no fingerprint, so they cannot be matched across runs and are left out |
| `reviewMinutes`, `reviewEstimates` | Estimated review time | The sum of `reviewEffort.minutes` of the latest run of each pull request, and how many latest runs carry one |
| `aiCost`, `aiRuns`, `aiCostUnknown` | AI cost (estimate) | Over every record in the window, every attempt included: the runs whose `ai.status` is `completed`, the sum of `ai.estimatedCost` per three-letter `ai.currency` (at most 10 currencies), and the completed runs without a cost or with another currency |
| `aiCostSumsDropped` | AI cost (estimate), fleet row | Fleet totals only: the repository currency totals left out because the fleet already holds 10 currencies (a count of totals, not of runs) |

The latest run decides by its `suppression` value: `null` gives Still open, `decision` gives Dismissed, `policy` and `inline` give Silenced, and any other value gives Other.

The **False-positive rate** on the page is dismissed divided by caught: the share of caught findings that people said were not worth fixing. It stands in for false positives; it does not measure them, because a true finding can be dismissed and a false one can be fixed or left open.

What the records cannot give, and the page therefore does not claim:

- **Time saved.** `reviewEffort.minutes` estimates how long a person needs to review a change. Nothing in a record says how long a review took, with or without EIP, so time saved cannot be computed; the page shows the estimate under its own name.
- **Merged or closed.** A record does not say whether the pull request was merged, so Still open means "listed by the latest run", not "merged with the finding". The [trend report](wiki/Trend-report.md#per-finding-outcomes) reads the pull request state from the API and gives outcomes at merge.
- **A crashed check.** A record does not say whether a plugin failed, so a latest run in which a check failed can make its findings look fixed. A finding also disappears when its code is deleted.
- **The cost of fork runs** and of runs whose policy sets no token prices. The cost is the estimate from the policy rates, not a bill.
- **Runs before the window.** Only runs created in the window count, so a finding that only runs before the window caught is left out, even when the latest run of its pull request is inside the window.
- **A fingerprint change.** Findings are matched by `fingerprint`, the v2 fingerprint, or the v1 fingerprint when a finding has no v2. When EIP is upgraded in the middle of a pull request and the fingerprint of a finding changes, the old fingerprint counts as fixed and the new one as caught again.
- **The truth of a pull request record.** Like its counts, a record's `pullRequest` number and `details` cannot be checked against the run (see [Records are untrusted](#records-are-untrusted)).

Under the table, each repository with caught findings has a collapsed list of at most 50 of them, newest pull request first, then by file, line and rule: the pull request as a link to `https://github.com/<owner>/<repo>/pull/<number>` (built only from a valid repository name and a whole number), the rule id with its title from the [rule catalogue](eip-commands.md) of `/eip explain` linked to its page in the EIP docs at the `eip-ref` the workflow pins, so the docs match the version that rendered the page (or the label of its family, or "a rule outside the built-in list"), the severity in words (Info, for information only; Minor, low impact; Major, high impact; Blocker, most severe), the file and line, and the outcome in words. Each list entry in `index.json` holds `pullRequest`, `id`, `rule`, `severity`, `file`, `line` and `outcome` (`fixed`, `dismissed`, `silenced` or `open`), with the rule and id cut to 200 characters and the file to 300; it never holds a message. Every value is escaped on the page, an unknown outcome or severity is not shown, and the Content-Security-Policy is the same. The section's explanation of Without details links the policy setting `dashboard.details` to its page in the EIP docs at the same ref.

To render it yourself from a clone of the dashboard repository:

```bash
python3 <eip-checkout>/.github/scripts/eip-dashboard-render.py --data data --out site/index.html --stale-days 14 --trend-runs 20 --eip-ref <eip-ref>
```

`--eip-ref` is the EIP tag, branch or commit the docs links point at (default `master`; the workflow passes its `eip-ref`). `--now` sets the generated-at time (an ISO 8601 time with a zone), so the same dataset and time give the same page. When the page differs from `site/index.html` only in the generated-at line, the file is left as it is, so an unchanged dataset adds no commit.

### The page treats the dataset as untrusted

- Every string from the dataset is HTML-escaped after invisible and control characters are removed. Gates, sources and risk tiers are shown only when they hold a listed value.
- No link or markup is taken from record text. The only links are to `https://github.com/<owner>/<repo>`, built from index entries whose `repository` matches `owner/name` in the form the aggregator accepts, and to `https://github.com/<owner>/<repo>/actions/runs/<id>` for a run id of digits only from a validated run list, to `https://github.com/<owner>/<repo>/pull/<number>` for a whole pull request number in the Outcomes list, and to pages under `docs/` of the EIP repository at the validated `--eip-ref`, taken from the rule catalogue and not from the dataset; any other name is shown as plain text, with no link, no trend and no Runs or Outcomes row.
- A Content-Security-Policy meta tag, `default-src 'none'; style-src 'unsafe-inline'; img-src data:`, blocks scripts, fonts, frames and every network request. The style is inline and the page loads nothing.
- Files that are symbolic links, too large, not JSON or not of the expected shape are skipped.

### View the page

The page holds your dataset, so keep it as private as the dashboard repository.

- **GitHub Enterprise Cloud: Pages with private visibility.** Private Pages sites are visible only to people who can read the repository. In the dashboard repository, open **Settings → Pages**, set **Source** to **GitHub Actions** and **Visibility** to **Private**. Then add a job to the caller workflow that publishes `site/` after the aggregate job. It checks out the branch, not the triggering commit, so that it picks up the commit the aggregate job pushed:

  ```yaml
    pages:
      needs: aggregate
      runs-on: ubuntu-latest
      permissions:
        contents: read
        pages: write      # deploy to Pages
        id-token: write   # verify the deployment
      environment:
        name: github-pages
      steps:
        - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
          with:
            ref: ${{ github.ref_name }}
            persist-credentials: false
        - uses: actions/upload-pages-artifact@fc324d3547104276b827a68afc52ff2a11cc49c9 # v5.0.0
          with:
            path: site
        - uses: actions/deploy-pages@368f82528645a54fb793d4d04e342629a3f51346 # v5.0.1
  ```

  The aggregate job keeps its own permissions; only this job can deploy to Pages.
- **Other plans: open the file.** Open `site/index.html` from a clone of the dashboard repository, or download it from the repository on GitHub and open it in a browser.
- **Do not publish a public Pages site.** On GitHub Free and Team plans every Pages site is public: Free offers Pages only for public repositories, and on Team a site built from a private repository is still public. A public site would publish your dataset to anyone, so do not enable Pages for the dashboard repository on those plans.
