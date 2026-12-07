#!/usr/bin/env python3
"""Delivery flow and blockages for the weekly repo health report (Python 3 standard library plus gh).

Three steps, so that the code that reads what the GitHub API returns never holds a token that can write:

  collect   reads pull requests, their timelines, the workflow runs of the last five weeks, the EIP review results
            (the `<prefix>-run-summary` artefacts), the default branch's EIP baselines (the `<prefix>-baseline` artefacts)
            and the changed file names of merged pull requests through the GitHub REST API (`gh api`, REST
            only, no GraphQL) and writes a snapshot file. It needs a token with `pull-requests: read`, `actions: read`
            and `contents: read`. It always exits 0: a failure is written into the snapshot.
  history   runs in the report job, whose token can write issues, so it only saves the API's reply: one page of the
            report's earlier issues, for the stored weeks. It always exits 0. analyse alone reads inside the reply.
  analyse   (a library call from default_report.py, which needs no token) turns the snapshot into the week's numbers:
            the Delivery health score, cycle time split into stages and banded with Swarmia's bands, pull request size,
            the blockages, and quality and stability (CI pass rate, runs that passed only on a re-run, reverts,
            new EIP findings, and the findings fixed on the default branch), repeated issues and hotspots (information only),
            and the trend of earlier weeks stored in the report's own issues. It returns the week document (schema `eip-repo-health-week`, see
            docs/repo-health-week.md) and renders the Markdown sections of the report.

Usage:
    delivery_flow.py collect --repository <owner>/<repo> --out FILE [--now ISO] [--api-budget N] [--review-verdict-pattern REGEX]
                             [--review-artifact-prefix PREFIX]
    delivery_flow.py history --repository <owner>/<repo> [--label LABEL] --out FILE

Numbers are for the team only: no login of any person and no comment text is kept in the snapshot or the week document
(only the verdict a comment's first line carries), and @mentions in pull request titles are redacted in the week document.
Every parser of multi-line text normalises CRLF and splits on "\\n" only.
"""
import argparse
import datetime
import io
import json
import math
import os
import pathlib
import re
import stat
import subprocess
import sys
import urllib.parse
import zipfile

SCHEMA = "eip-repo-health-week"
SCHEMA_VERSION = "1.5"
SNAPSHOT_SCHEMA = "eip-repo-health-snapshot"
SNAPSHOT_VERSION = 2  # the fields added since (files, authorKey, fork) are optional to the reader

WEEK = datetime.timedelta(days=7)
AVERAGE_WEEKS = 4
PAGE_SIZE = 100
MAX_CLOSED_PAGES = 10
MAX_OPEN_PAGES = 3
MAX_TIMELINE_PAGES = 3
MAX_FAILURES_IN_A_ROW = 3
DEFAULT_API_BUDGET = 400
MAX_API_BUDGET = 900  # GitHub allows a workflow token 1,000 REST calls an hour per repository
MAX_TITLE = 120
MAX_LINE = 200
MAX_LISTED = 20
BODY_BUDGET = 55000  # bytes; publish-repo-health.sh refuses a body over 60,000
REPO_PATTERN = re.compile(r"^[A-Za-z0-9._-]{1,100}/[A-Za-z0-9._-]{1,100}$")
SHA_PATTERN = re.compile(r"^[0-9a-f]{40}$")
CONTROL = re.compile(r"[\x00-\x1f\x7f]")
# Characters that break a line or reorder text when shown: line and paragraph separators, NEL and the bidi controls.
# Line breaks (C0 controls, NEL, the line and paragraph separators) and the characters that reorder text (the bidi
# marks U+200E, U+200F and U+061C, the embeddings and overrides U+202A to U+202E, and the isolates U+2066 to U+2069).
UNSAFE_IN_PATH = re.compile("[\x00-\x1f\x7f\x85\u2028\u2029\u200e\u200f\u061c\u202a-\u202e\u2066-\u2069]")

DEPENDENCY_BOTS = {"dependabot[bot]", "dependabot-preview[bot]", "renovate[bot]", "renovate-bot"}
DEPENDENCY_BRANCHES = ("dependabot/", "renovate/")
FAILING = {"failure", "timed_out", "startup_failure"}
TEAM = {"OWNER", "MEMBER", "COLLABORATOR"}
SERVER_PATTERN = re.compile(r"^https://[A-Za-z0-9.-]+(:[0-9]+)?$")
MENTION = re.compile(r"@[A-Za-z0-9-]+")
SWARMIA_URL = "https://www.swarmia.com/benchmarks"
# The file checks that can be marked "not applicable", and the ones that are by default in a private repository. The
# same lists as default_report.py, which applies them; here they are written into the week's settings.
NOT_APPLICABLE_IDS = ("readme", "license", "codeowners", "security", "workflows", "pinned", "tests", "large-files", "todos")
PRIVATE_DEFAULT = ("license", "codeowners")
# How the headline names each check that is not applicable.
NOT_APPLICABLE_NAMES = {"readme": "README", "license": "LICENSE", "codeowners": "CODEOWNERS", "security": "SECURITY.md",
                        "workflows": "the CI workflows check", "pinned": "the pinned actions check", "tests": "the tests check",
                        "large-files": "the large files check", "todos": "the TODO and FIXME check"}

# Quality and stability.
# Completed workflow runs read per report, newest first: GitHub returns at most 1,000 runs for a filtered list. A busy
# repository has more in five weeks; the report then measures the shares on the newest runs read.
MAX_RUN_PAGES = {"default-branch": 3, "pull-request": 10}
MAX_ARTIFACT_PAGES = 3
MAX_ATTEMPT_CHECKS = 20  # earlier attempts read per report, to tell a flaky run from one stopped and restarted
MAX_FINDINGS_DOWNLOADS = 30  # EIP review results read per report, this week's merges first
ARCHIVE_CAP = 1024 * 1024  # bytes of one zipped review result
SUMMARY_CAP = 5 * 1024 * 1024  # bytes of run-summary.json inside it
# Stored weeks: the numbers of earlier weeks, read back from the hidden block of the report's own earlier issues.
DEFAULT_LABEL = "repo-health"  # the issue-label input's default
HISTORY_BOT = "github-actions[bot]"  # the account that the workflow token opens issues as
HISTORY_PAGE = 30  # issues listed (one call); at most a few reports a week, so this reaches back past four weeks
HISTORY_CAP = 4 * 1024 * 1024  # bytes of the saved list
HISTORY_BODY_CAP = 65536  # characters of one issue body: GitHub's own limit
HISTORY_LINE_CAP = 60000  # characters of the JSON line of one block
HISTORY_TOLERANCE_HOURS = 36  # EIP's own choice: a report counts for a week when it is within 36 hours of a whole week old
HISTORY_GENERATED_BEFORE = datetime.timedelta(days=1)  # a block dated more than a day before its issue was opened is not used
HISTORY_GENERATED_AFTER = datetime.timedelta(minutes=10)
# The numbers read from a stored week: (key, path of the value, highest value, a flag that must be false for the value
# to count, or None). The path without its last part names the measure of today's document that the value fills.
HISTORY_VALUES = (
    ("scores.delivery", ("scores", "delivery", "score"), 100, None),
    ("scores.hygiene", ("scores", "hygiene", "score"), 100, None),
    ("flow.merged", ("flow", "merged", "thisWeek"), 10 ** 6, None),
    ("quality.ci.defaultBranch", ("quality", "ci", "defaultBranch", "thisWeek"), 100, ("quality", "ci", "partial")),
    ("quality.ci.pullRequests", ("quality", "ci", "pullRequests", "thisWeek"), 100, ("quality", "ci", "partial")),
    ("quality.flaky.ratePercent", ("quality", "flaky", "ratePercent", "thisWeek"), 100, ("quality", "flaky", "partial")),
    ("quality.reverts.count", ("quality", "reverts", "count", "thisWeek"), 10 ** 6, None),
    ("quality.findings.new", ("quality", "findings", "new", "thisWeek"), 10 ** 6, None),
    ("quality.findingsFixed.fixed", ("quality", "findingsFixed", "fixed", "thisWeek"), 200000, None),
    ("repeated.recurringFailures.workflows", ("repeated", "recurringFailures", "workflows", "thisWeek"), 10 ** 6,
     ("repeated", "recurringFailures", "partial")),
    ("repeated.rework.ratePercent", ("repeated", "rework", "ratePercent", "thisWeek"), 100, ("repeated", "rework", "partial")),
)
HISTORY_SKIPS = {
    "not-an-issue": "not an issue (a pull request or a malformed entry)",
    "not-the-workflow": "not opened by `github-actions[bot]`, the account the workflow opens its issues as",
    "no-label": "without the report's label",
    "no-block": "without exactly one readable block of weekly numbers",
    "schema-version": "not weekly numbers of version 1 (the `eip-repo-health-week` schema)",
    "other-repository": "weekly numbers of another repository",
    "time-mismatch": "weekly numbers not dated from a day before to 10 minutes after the issue was opened",
    "same-week": "an earlier report of this same week",
    "outside-the-weeks": "not 1 to 4 weeks old (give or take 36 hours)",
    "duplicate": "a second report for a week that already has one closer to a whole number of weeks old",
}

# The default branch's own baseline (the <prefix>-baseline artefact), for the findings fixed on the whole branch. The caps
# are those of .github/scripts/fetch-baseline.sh, which reads the same artefact for pull request reviews.
BASELINE_ARCHIVE_CAP = 10 * 1024 * 1024  # bytes of the zipped artefact
BASELINE_CAP = 5 * 1024 * 1024  # bytes of baseline.json inside it
MAX_FINGERPRINTS = 200000  # EIP's own cap, far above any real baseline, so a hostile archive cannot fill the memory
FINGERPRINT_PATTERN = re.compile(r"^[0-9a-f]{32}$")  # a v2 fingerprint: 32 lowercase hex characters (FingerprintHelper.cs)
BASELINE_EVENTS = {"push", "workflow_dispatch", "schedule"}
BASELINE_CALLS = 5  # one list page, two run records, two downloads
DEFAULT_REVIEW_PREFIX = "eip"
PREFIX_PATTERN = re.compile(r"^[A-Za-z0-9._-]{1,80}$")
ID_PATTERN = re.compile(r"^[0-9]{1,15}$")
PASSED = "success"
REVERT_TITLE = re.compile(r"^\s*revert\b", re.IGNORECASE)  # GitHub's Revert button names the pull request 'Revert "<title>"'
# The thresholds of the quality rules. Each is EIP's own choice; QUALITY_SOURCES and the README say what informed it.
DEFAULT_BRANCH_UNDER = 85  # per cent of default branch runs passing first time
DEFAULT_BRANCH_MIN_RUNS = 5
PULL_REQUESTS_UNDER = 60  # per cent of pull request runs passing first time: failures there are partly expected
PULL_REQUESTS_MIN_RUNS = 10
FLAKY_OVER = 2  # per cent of finished runs that passed only after a failed attempt ...
FLAKY_AT_LEAST = 2  # ... and at least this many such runs, so one flaky run in a small week takes no points
FLAKY_MIN_RUNS = 10
NEW_FINDINGS_AT_LEAST = 3  # new EIP findings in the pull requests merged in a week
DORA_URL = "https://dora.dev/guides/dora-metrics"
GOOGLE_FLAKY_URL = "https://testing.googleblog.com/2016/05/flaky-tests-at-google-and-how-we.html"
WHERE_WORDS = {"default-branch": "default branch", "pull-request": "pull request"}

# Repeated issues and hotspots. These numbers are information only: they take no points off either score (see the
# README, "Repeated issues and hotspots"). Each threshold is EIP's own choice; REPEATED_SOURCES says what informed it.
MAX_FILE_LISTS = 100  # file lists of merged pull requests read per report, newest merge first
FILE_LIST_RESERVE = 40  # calls kept back for them from the pull request detail
MAX_PATH = 300  # characters of one file path kept
RECURRING_AT_LEAST = 3  # failed runs of one workflow in a week ...
RECURRING_PLACES = 2  # ... on at least this many places (different pull requests, or the default branch)
REWORK_DAYS = 14  # a file changed again within this many days of an earlier merge counts as rework
HOTSPOT_AT_LEAST = 3  # pull requests in the five weeks that changed the same file
MAX_HOTSPOTS = 10
OWNER_SHARE = 75  # per cent of a hotspot file's pull requests opened from one account
KNOWLEDGE_MIN_HOTSPOTS = 3
CHORE_AT_LEAST = 3  # merged pull requests in the five weeks with the same title once numbers are taken out
# Files that most pull requests change on purpose; they are left out of rework and hotspots.
SHARED_FILES = ("CHANGELOG.md", "CHANGES.md", "HISTORY.md", "package-lock.json", "npm-shrinkwrap.json", "yarn.lock",
                "pnpm-lock.yaml", "bun.lock", "bun.lockb", "poetry.lock", "Pipfile.lock", "uv.lock", "Cargo.lock",
                "Gemfile.lock", "composer.lock", "go.sum", "packages.lock.json", "Podfile.lock", "pubspec.lock", "mix.lock",
                "flake.lock", "gradle.lockfile", ".terraform.lock.hcl", "Package.resolved")  # matched ignoring case
SHARED_NAMES = {name.lower() for name in SHARED_FILES}
FLOW_REWORK_URL = "https://appfire.atlassian.net/wiki/spaces/FD/pages/1802207621/Rework"
TORNHILL_URL = "https://www.infoq.com/news/2015/03/code-as-a-crime-scene"
TRUCK_FACTOR_URL = "https://en.wikipedia.org/wiki/Bus_factor"
TOKEN_PERMISSIONS_URL = ("https://docs.github.com/en/actions/writing-workflows/choosing-what-your-workflow-does/"
                         "controlling-permissions-for-github_token")
FINE_GRAINED_URL = "https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens"
REPEATED_SOURCES = {
    "recurring": "EIP's own choice: three failures of the same workflow on at least two different pull requests (or the "
                 "default branch) show a pattern, not one pull request's fix-and-retry loop.",
    "rework": "EIP's own choice of {} days. It follows the idea of rework in [Flow]({}) (an engineering-metrics product), "
              "which counts engineers rewriting or deleting their own code within 30 days of writing it. EIP counts changes by "
              "anyone, because it compares files, not authors, and it looks at whole files, not lines, so a shorter window "
              "keeps unrelated changes to a busy file from counting.".format(REWORK_DAYS, FLOW_REWORK_URL),
    "hotspots": "EIP's own choice of {} pull requests in five weeks. The idea of hotspots (files that change often, where "
                "problems gather) comes from Adam Tornhill's book Your Code as a Crime Scene ([summary]({})), which weighs change "
                "frequency with code size; EIP uses change frequency only, without code size.".format(HOTSPOT_AT_LEAST, TORNHILL_URL),
    "knowledge": "EIP's own choice of {}%, at least {} hotspot files and at least two accounts. It follows the idea of the "
                 "[bus factor]({}): how many people could leave before nobody knows a part of the code.".format(
                     OWNER_SHARE, KNOWLEDGE_MIN_HOTSPOTS, TRUCK_FACTOR_URL),
    "chores": "EIP's own choice: the same kind of change merged three times in five weeks is worth automating.",
}
SECURITY_PERMISSIONS = (
    ("dependabot", "Dependabot alerts (known vulnerable dependencies)",
     "the `security-events: read` permission for the workflow token; [GitHub's token reference]({}) lists it for "
     "code scanning and Dependabot alerts".format(TOKEN_PERMISSIONS_URL)),
    ("code-scanning", "Code scanning alerts (problems found by a code analysis tool such as CodeQL)",
     "the `security-events: read` permission for the workflow token ([GitHub's token reference]({}))".format(TOKEN_PERMISSIONS_URL)),
    ("secret-scanning", "Secret scanning alerts (passwords or keys committed to the repository)",
     "a GitHub App or fine-grained token with the 'Secret scanning alerts' read permission, because the workflow token "
     "cannot be given it ([GitHub's permission list]({}))".format(FINE_GRAINED_URL)),
)

# A comment counts as a review when its first non-empty line matches this pattern (case is ignored). Group "verdict"
# holds the verdict word; a verdict in APPROVING counts as an approval, any other verdict as a request for changes.
# The verdict must be a whole word followed by the end of the line, by ".", ":", "!", "," or ";", by a space and "(", or by a dash
# with a space after it, so "Ready for review", "Approved by product", "Blocked by #12" and "Approved-ish" do not count.
DEFAULT_VERDICT_PATTERN = (r"^[\s>#*_`]*(?:verdict[*_`]*\s*[:\-]\s*[*_`]*\s*)?[*_`]*"
                           r"(?P<verdict>not ready|changes needed|changes requested|request changes|blocked|ready|approved|lgtm)"
                           r"[*_`]*(?=\s*$|\s*[.:!,;]|\s*[-\u2013\u2014]\s|\s+\()")
APPROVING = {"ready", "approved", "lgtm"}

GREAT_HOURS = 24
GOOD_WORKING_HOURS = 5 * 24
SMALL_LINES = 400  # a common guideline: reviews of more than about 400 changed lines catch fewer problems
REVIEW_WAIT_HOURS = 24
DEFAULT_STUCK_DAYS = 5

LIGHTS = (("green", 80), ("amber", 50), ("red", 0))
LIGHT_MARK = {"green": "\U0001F7E2", "amber": "\U0001F7E1", "red": "\U0001F534", None: "\u26AA"}

# Delivery health starts at 100; each rule takes off points, at most its cap. The rules are fixed and documented in
# reporting/repo-health/README.md ("How the scores are worked out").
RULES = {
    "cycle-time-good": (15, "The median cycle time is in the 'good' band (under 5 working days), not 'great' (under 24 hours)"),
    "cycle-time-slow": (30, "The median cycle time is 5 working days or more, the 'needs attention' band"),
    "nothing-merged": (20, "No pull request was merged this week although some are open and ready for review"),
    "default-branch-failing": (20, "The newest completed run of at least one workflow on the default branch failed"),
    "stuck": (5, "Each pull request open longer than {days} (the `stuck-after-days` setting); drafts and pull requests from "
                 "outside the team are not counted"),
    "waiting-for-review": (5, "Each other pull request waiting more than 24 hours for a review"),
    "dependency-left-open": (2, "Each dependency update open longer than {days} (the `stuck-after-days` setting)"),
    "ci-default-branch": (10, "Fewer than 85% of this week's finished runs on the default branch (at least 5) passed first time; "
                              "not applied when the rule for a failing default branch already took points"),
    "ci-pull-requests": (5, "Fewer than 60% of this week's finished pull request runs (at least 10) passed first time"),
    "flaky-runs": (5, "More than 2% of this week's finished runs (at least 10), and at least 2 runs, passed only after a "
                      "failed attempt"),
    "reverted": (5, "Each pull request merged this week that reverts (undoes) an earlier change"),
    "new-findings": (5, "The pull requests merged this week brought at least 3 new EIP findings (only when EIP review "
                        "results with a baseline were read)"),
}
RULE_CAPS = {"stuck": 25, "waiting-for-review": 15, "dependency-left-open": 10, "reverted": 15}
QUALITY_RULES = ("ci-default-branch", "ci-pull-requests", "flaky-runs", "reverted", "new-findings")
QUALITY_LABELS = {"ci-default-branch": "Default branch runs passing first time (85%)",
                  "ci-pull-requests": "Pull request runs passing first time (60%)", "flaky-runs": "Flaky runs (2%, and at least 2)",
                  "reverted": "Reverts (5 points each)", "new-findings": "New EIP findings (3 a week)"}
# Where each quality threshold comes from, for the issue and the README.
QUALITY_SOURCES = {
    "ci-default-branch": "EIP's own choice. It follows the idea of the change fail rate in the [DORA metrics]({}) "
                         "(DORA: DevOps Research and Assessment): the default branch is what ships, so its failures matter "
                         "most.".format(DORA_URL),
    "ci-pull-requests": "EIP's own choice, lower than for the default branch, because CI is meant to catch problems on pull "
                        "requests before they are merged.",
    "flaky-runs": "EIP's own choice, informed by [Google's report on flaky tests]({}), which found about 1.5% of its test "
                  "runs flaky. Google's figure is per test; a workflow run contains many tests, so a workflow-level share is "
                  "naturally higher.".format(GOOGLE_FLAKY_URL),
    "reverted": "EIP's own choice: each revert is a change that had to be undone.",
    "new-findings": "EIP's own choice: a margin, so a week with one or two new findings takes no points.",
}


def rule_text(rule, stuck_days):
    """The rule in plain English, with the stuck threshold filled in."""
    return RULES[rule][1].format(days=plural(stuck_days, "day"))


def deduction_sentence(rule, count, points, stuck_days, percent=None):
    """One short sentence per deduction, for example "-10: 2 pull requests open longer than 5 days (5 points each, at most 25)"."""
    days = plural(stuck_days, "day")
    if rule == "stuck":
        what = "{} from the team, not drafts, open longer than {}".format(plural(count, "pull request"), days)
    elif rule == "waiting-for-review":
        what = "{} from the team waiting over 24 hours for a review and not already counted as stuck".format(
            plural(count, "pull request"))
    elif rule == "dependency-left-open":
        what = "{} open longer than {}".format(plural(count, "dependency update"), days)
    elif rule == "ci-default-branch":
        what = "{}% of this week's {} on the default branch passed first time, under {}%".format(
            percent, plural(count, "finished run"), DEFAULT_BRANCH_UNDER)
    elif rule == "ci-pull-requests":
        what = "{}% of this week's {} on pull requests passed first time, under {}%".format(
            percent, plural(count, "finished run"), PULL_REQUESTS_UNDER)
    elif rule == "flaky-runs":
        what = "{} of this week's finished runs ({}%) passed only after a failed attempt, over {}%".format(
            count, percent, FLAKY_OVER)
    elif rule == "reverted":
        what = "{} merged this week".format(plural(count, "revert"))
    elif rule == "new-findings":
        what = "the pull requests merged this week brought {}".format(plural(count, "new EIP finding"))
    else:
        what = RULES[rule][1][0].lower() + RULES[rule][1][1:]
    if rule in RULE_CAPS:
        what += " ({} points each, at most {})".format(RULES[rule][0], RULE_CAPS[rule])
    return "\u2212{}: {}".format(points, what)


REASONS = {
    "draft": "it is still a draft, so nobody has been asked to review it",
    "conflicts": "it has merge conflicts with the branch it targets",
    "ci-failing": "its checks (the automatic build and test runs) are failing",
    "changes-requested": "a reviewer asked for changes and no new commit has arrived since",
    "awaiting-re-review": "new commits arrived after a review asked for changes; it waits for the reviewer again",
    "awaiting-first-review": "nobody has reviewed it yet",
    "approved-not-merged": "it is approved but not merged",
    "reviewed-no-verdict": "it was reviewed without a clear verdict (no approval and no request for changes)",
    "not-checked": "not checked: the report's budget of API calls ran out before this pull request",
}

INCOMPLETE = {
    "budget": "the budget of API calls ran out, so some pull requests were counted without their stages, size or reason",
    "closed-list-truncated": "the list of closed pull requests stopped at its page limit, so older weeks may be undercounted",
    "open-list-truncated": "the list of open pull requests stopped at its page limit",
    "timeline-truncated": "a pull request's history was longer than the page limit, so its later events were not read",
    "runs-unreadable": "the workflow runs of the default branch could not be read",
    "detail-failures": "some pull requests could not be read and are counted without their stages, size or reason",
    "runs-list-truncated": "only the newest workflow runs were read (at most 300 on the default branch and 1,000 on pull requests), so the CI shares are measured on those runs and the weeks before them have no CI numbers",
    "runs-list-unreadable": "the list of workflow runs could not be read, so the CI pass rate and re-runs are not available",
    "attempts-not-checked": "some runs that passed on a later attempt were not checked (at most 20 are), so they are left out of the CI shares",
    "findings-list-truncated": "the list of EIP review results stopped at its page limit, so older pull requests have no findings numbers",
    "findings-list-unreadable": "the list of EIP review results could not be read, so EIP findings are not available",
    "findings-budget": "the budget of API calls ran out before every EIP review result was read",
    "findings-unreadable": "some EIP review results could not be read (too large, not a zip with one run-summary.json, or not version 1)",
    "files-budget": "the budget of API calls ran out (or the limit of 100 file lists was reached) before every merged pull request's list of changed files was read, so rework and hotspots are measured on the lists read",
    "files-unreadable": "some merged pull requests' lists of changed files could not be read",
    "files-truncated": "a merged pull request changed more than 100 files; only its first 100 were read",
    "baseline-budget": "the budget of API calls ran out before the default branch's EIP baselines were read, so the findings fixed on it are not counted",
}


class FetchError(Exception):
    """An API call failed or returned something unexpected."""


class BudgetExhausted(Exception):
    """The API call budget is used up."""


# ------------------------------------------------------------------------------------------------- small helpers

def iso(moment):
    return moment.astimezone(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ") if moment else None


def parse_time(value):
    """A UTC datetime from an ISO 8601 string (with Z or an offset), or None."""
    if not isinstance(value, str) or not 10 <= len(value) <= 40:
        return None
    text = value[:-1] + "+00:00" if value.endswith("Z") else value
    try:
        moment = datetime.datetime.fromisoformat(text)
        if moment.tzinfo is None:
            moment = moment.replace(tzinfo=datetime.timezone.utc)
        return moment.astimezone(datetime.timezone.utc)
    except (ValueError, OverflowError):  # OverflowError: an offset that takes the time outside the years 1 to 9999
        return None


def whole(value, low=0, high=10 ** 9):
    return value if isinstance(value, int) and not isinstance(value, bool) and low <= value <= high else None


def clean_text(value, limit):
    """One line of text: control characters become spaces, and the other characters that break or reorder a line (NEL,
    the line and paragraph separators and the bidi controls, UNSAFE_IN_PATH) become "?"; at most `limit` characters."""
    if not isinstance(value, str):
        return ""
    return UNSAFE_IN_PATH.sub("?", CONTROL.sub(" ", value)).strip()[:limit]


def first_line(body):
    """The first non-empty line of a comment, split on \\n only (CRLF normalised), at most MAX_LINE characters."""
    if not isinstance(body, str):
        return ""
    for line in body.replace("\r\n", "\n").split("\n"):
        line = line.rstrip("\r").strip()
        if line:
            return clean_text(line, MAX_LINE)
    return ""


def median(values):
    values = sorted(v for v in values if v is not None)
    if not values:
        return None
    middle = len(values) // 2
    return values[middle] if len(values) % 2 else (values[middle - 1] + values[middle]) / 2


def hours(delta):
    return max(delta.total_seconds() / 3600.0, 0.0)


def working_hours(start, end):
    """Hours between start and end that fall on Monday to Friday (UTC)."""
    if end <= start:
        return 0.0
    total = 0.0
    cursor = start
    while cursor < end:
        next_day = (cursor + datetime.timedelta(days=1)).replace(hour=0, minute=0, second=0, microsecond=0)
        stop = min(next_day, end)
        if cursor.weekday() < 5:
            total += (stop - cursor).total_seconds() / 3600.0
        cursor = stop
    return total


def band(elapsed_hours, work_hours):
    """Swarmia's cycle time band: great under 24 hours, good under 5 working days, otherwise needs attention."""
    if elapsed_hours is None:
        return None
    if elapsed_hours < GREAT_HOURS:
        return "great"
    if work_hours is not None and work_hours < GOOD_WORKING_HOURS:
        return "good"
    return "needs-attention"


BAND_WORDS = {"great": "great", "good": "good", "needs-attention": "needs attention", None: "not rated"}


def light(score):
    if score is None:
        return None
    return next(name for name, floor in LIGHTS if score >= floor)


def rounded(value, digits=1):
    return None if value is None else round(value, digits)


# ------------------------------------------------------------------------------------------------- collect (API)

def run_gh(args):
    """Run gh and return stdout bytes; raises FetchError with a short reason."""
    try:
        done = subprocess.run(["gh", *args], capture_output=True, check=False, timeout=60)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise FetchError("gh could not run: {}".format(type(error).__name__))
    if done.returncode != 0:
        detail = done.stderr.decode("utf-8", "replace").strip().replace("\n", " ")[:200]
        raise FetchError(detail or "gh exited with status {}".format(done.returncode))
    return done.stdout


class Api:
    """Counts REST calls against a budget. `gh` is a callable that takes gh's arguments and returns bytes."""

    def __init__(self, gh, budget):
        self.gh = gh
        self.budget = budget
        self.calls = 0

    def remaining(self):
        return self.budget - self.calls

    def get_bytes(self, path):
        if self.calls >= self.budget:
            raise BudgetExhausted()
        self.calls += 1
        return self.gh(["api", "-H", "Accept: application/vnd.github+json", "-H", "X-GitHub-Api-Version: 2022-11-28", path])

    def get(self, path):
        raw = self.get_bytes(path)
        try:
            return json.loads(raw)
        except ValueError:
            raise FetchError("the API reply is not JSON")


def is_dependency(item):
    user = item.get("user") if isinstance(item.get("user"), dict) else {}
    head = item.get("head") if isinstance(item.get("head"), dict) else {}
    login = str(user.get("login") or "").lower()
    ref = str(head.get("ref") or "")
    labels = [str(label.get("name") or "").lower() for label in (item.get("labels") or [])[:50] if isinstance(label, dict)]
    # Anyone can name a fork branch "dependabot/...", so the branch name counts only for a branch of this repository.
    branch = same_repository(item) and ref.startswith(DEPENDENCY_BRANCHES)
    return login in DEPENDENCY_BOTS or branch or "dependencies" in labels


def same_repository(item):
    """True when the pull request's head branch is in the repository it targets (not a fork)."""
    head = item.get("head") if isinstance(item.get("head"), dict) else {}
    base = item.get("base") if isinstance(item.get("base"), dict) else {}
    head_repo = head.get("repo") if isinstance(head.get("repo"), dict) else {}
    base_repo = base.get("repo") if isinstance(base.get("repo"), dict) else {}
    name = head_repo.get("full_name")
    return isinstance(name, str) and bool(name) and name == base_repo.get("full_name")


def is_external(item):
    """True for a pull request from a fork by someone outside the team (not an owner, member or collaborator)."""
    association = str(item.get("author_association") or "").upper()
    return not same_repository(item) and association not in TEAM


def list_item(item, server, repo, window_start, now):
    """The kept fields of a pull request from a list page, or None when it is malformed or outside the window."""
    if not isinstance(item, dict):
        return None
    number = whole(item.get("number"), 1)
    created = parse_time(item.get("created_at"))
    if number is None or created is None:
        return None
    merged = parse_time(item.get("merged_at"))
    state = "open" if item.get("state") == "open" else ("merged" if merged else "closed")
    if state == "closed" or (state == "merged" and not window_start <= merged <= now):
        return None
    head = item.get("head") if isinstance(item.get("head"), dict) else {}
    sha = head.get("sha") if isinstance(head.get("sha"), str) and SHA_PATTERN.match(head.get("sha")) else None
    user = item.get("user") if isinstance(item.get("user"), dict) else {}
    return {
        "number": number,
        "title": redact(clean_text(item.get("title"), MAX_TITLE)),
        "url": "{}/{}/pull/{}".format(server, repo, number),
        "state": state,
        "draft": item.get("draft") is True,
        "dependency": is_dependency(item),
        "external": is_external(item),
        "fork": not same_repository(item),
        "createdAt": iso(created),
        "mergedAt": iso(merged),
        "headSha": sha,
        "_author": str(user.get("login") or "").lower(),
        "detail": None,
    }


def verdict_of(text, verdict):
    """approve, changes or None for the first line of a comment or review body, by the verdict pattern."""
    match = verdict.search(first_line(text))
    word = match.group("verdict").lower() if match and match.group("verdict") else None
    return ("approve" if word in APPROVING else "changes") if word else None


def timeline_events(api, repo, number, author, verdict):
    """The events of one pull request that the measures need, oldest first. Returns (events, truncated, commit SHAs);
    the SHAs only match workflow runs to the pull request and are never written to the snapshot.

    No comment text is kept: only the verdict that the first line carries (approve, changes or none). A comment
    without a verdict is left out."""
    events, truncated, commits = [], False, set()
    for page in range(1, MAX_TIMELINE_PAGES + 1):
        data = api.get("repos/{}/issues/{}/timeline?per_page={}&page={}".format(repo, number, PAGE_SIZE, page))
        if not isinstance(data, list):
            raise FetchError("the timeline is not a list")
        for entry in data:
            if not isinstance(entry, dict):
                continue
            kind = entry.get("event")
            user = entry.get("user") if isinstance(entry.get("user"), dict) else (
                entry.get("actor") if isinstance(entry.get("actor"), dict) else {})
            by_author = bool(author) and str(user.get("login") or "").lower() == author
            by_bot = str(user.get("type") or "").lower() == "bot"
            if kind == "committed":
                if isinstance(entry.get("sha"), str) and SHA_PATTERN.match(entry["sha"]) and len(commits) < 300:
                    commits.add(entry["sha"])
                person = entry.get("author") if isinstance(entry.get("author"), dict) else {}
                committer = entry.get("committer") if isinstance(entry.get("committer"), dict) else {}
                at = parse_time(person.get("date")) or parse_time(committer.get("date"))
                if at:
                    events.append({"kind": "commit", "at": iso(at)})
            elif kind == "reviewed":
                at = parse_time(entry.get("submitted_at"))
                state = str(entry.get("state") or "").lower()
                if at and state in ("approved", "changes_requested", "commented", "dismissed"):
                    events.append({"kind": "review", "at": iso(at), "state": state, "verdict": verdict_of(entry.get("body"), verdict),
                                   "byAuthor": by_author, "byBot": by_bot})
            elif kind == "commented":
                at = parse_time(entry.get("created_at"))
                said = verdict_of(entry.get("body"), verdict)
                if at and said:
                    events.append({"kind": "comment", "at": iso(at), "verdict": said, "byAuthor": by_author, "byBot": by_bot})
            elif kind == "ready_for_review":
                at = parse_time(entry.get("created_at"))
                if at:
                    events.append({"kind": "ready", "at": iso(at)})
        if len(data) < PAGE_SIZE:
            break
        if page == MAX_TIMELINE_PAGES:
            truncated = True
    events.sort(key=lambda e: e["at"])
    return events, truncated, commits


def newest_per_workflow(runs):
    """The newest run of each workflow, from a list of run objects."""
    newest = {}
    for run in runs:
        if not isinstance(run, dict):
            continue
        workflow = whole(run.get("workflow_id"))
        run_id = whole(run.get("id"), 1, 10 ** 15)
        created = parse_time(run.get("created_at"))
        if workflow is None or run_id is None or created is None:
            continue
        current = newest.get(workflow)
        if current is None or (created, run_id) > (current["_created"], current["id"]):
            newest[workflow] = {"_created": created, "id": run_id, "status": str(run.get("status") or ""),
                                "conclusion": str(run.get("conclusion") or ""), "name": clean_text(run.get("name"), 100)}
    return newest


def ci_state(api, repo, sha):
    """failing, pending, passing or none for the workflow runs of one commit."""
    data = api.get("repos/{}/actions/runs?head_sha={}&per_page=50".format(repo, sha))
    runs = data.get("workflow_runs") if isinstance(data, dict) else None
    if not isinstance(runs, list):
        raise FetchError("the run list has no workflow_runs")
    newest = newest_per_workflow(runs).values()
    if not newest:
        return "none"
    if any(r["status"] == "completed" and r["conclusion"] in FAILING for r in newest):
        return "failing"
    if any(r["status"] != "completed" for r in newest):
        return "pending"
    return "passing"


def run_item(run, branch, window_start, repo_id=None):
    """The kept fields of one completed workflow run, or None when it is not a push to the default branch or a pull
    request run, did not finish with a pass or a fail (cancelled, skipped, ...), or lies outside the window. A pull
    request run on a fork's branch (or one whose head repository is unknown) gives {"fork": True, "createdAt": ...}
    and nothing else, so a fork's workflow name never reaches the report. No branch name, commit message or login is
    kept; "_sha" (the head commit) is used to find the pull request and dropped before the snapshot is written."""
    if not isinstance(run, dict) or run.get("status") != "completed":
        return None
    run_id = whole(run.get("id"), 1, 10 ** 15)
    created = parse_time(run.get("created_at"))
    conclusion = str(run.get("conclusion") or "")
    if run_id is None or created is None or created < window_start or conclusion not in FAILING | {PASSED}:
        return None
    event = run.get("event")
    if event == "push" and isinstance(branch, str) and run.get("head_branch") == branch:
        where = "default-branch"
    elif event == "pull_request":
        where = "pull-request"
        head_repo = run.get("head_repository") if isinstance(run.get("head_repository"), dict) else {}
        if repo_id is None or whole(head_repo.get("id"), 1, 10 ** 15) != repo_id:
            return {"fork": True, "createdAt": iso(created), "runId": run_id}
    else:
        return None
    pulls = run.get("pull_requests") if isinstance(run.get("pull_requests"), list) else []
    number = next((whole(p.get("number"), 1) for p in pulls[:5] if isinstance(p, dict) and whole(p.get("number"), 1)), None)
    sha = run.get("head_sha") if isinstance(run.get("head_sha"), str) and SHA_PATTERN.match(run.get("head_sha")) else None
    return {"runId": run_id, "workflow": redact(clean_text(run.get("name"), 100)), "where": where, "conclusion": conclusion,
            "attempt": whole(run.get("run_attempt"), 1, 1000) or 1, "previousAttempt": None, "createdAt": iso(created),
            "pullRequest": number, "_sha": sha}


def collect_runs(api, repo, branch, window_start, repo_id=None):
    """Completed runs of the five-week window, as (runs, read_from). Two lists, newest first: pushes to the default branch
    (at most 3 pages) and pull request runs (at most 10 pages), 100 runs a call. read_from names, for a list that stopped
    at its page limit, the time of the oldest run read; it is None for a list read to the start of the window. GitHub's
    run list shows each run's newest attempt, so run_attempt above 1 means it was run again. Returns
    (runs, fork_runs, read_from); fork_runs holds only the times of pull request runs on forks' branches."""
    since = urllib.parse.quote(">=" + window_start.strftime("%Y-%m-%d"), safe="")
    queries = {"default-branch": "branch={}&event=push".format(urllib.parse.quote(branch, safe="")), "pull-request": "event=pull_request"}
    kept, forks, read_from, seen = [], [], {}, set()
    for where, query in queries.items():
        read_from[where] = None
        mine = []
        for page in range(1, MAX_RUN_PAGES[where] + 1):
            data = api.get("repos/{}/actions/runs?{}&status=completed&created={}&per_page={}&page={}".format(
                repo, query, since, PAGE_SIZE, page))
            runs = data.get("workflow_runs") if isinstance(data, dict) else None
            if not isinstance(runs, list):
                raise FetchError("the run list has no workflow_runs")
            # New runs arriving while the pages are read push older ones onto the next page; each run counts once.
            for item in (run_item(r, branch, window_start, repo_id) for r in runs):
                if not item or item["runId"] in seen:
                    continue
                seen.add(item["runId"])
                if item.get("fork"):
                    if where == "pull-request":
                        forks.append(item["createdAt"])
                elif item["where"] == where:
                    mine.append(item)
            if len(runs) < PAGE_SIZE:
                break
            if page == MAX_RUN_PAGES[where]:
                read_from[where] = min((r["createdAt"] for r in mine), default=iso(window_start))
        kept.extend(mine)
    return kept, forks, read_from


def check_previous_attempts(api, repo, runs, limit):
    """For runs that passed on attempt 2 or later, newest first, read the attempt just before the passing one (one call
    each, at most `limit`) and keep its conclusion in "previousAttempt": failure, timed_out or startup_failure means the
    run passed only after a failed attempt (a flaky run); cancelled means it was stopped and started again; success means
    the earlier attempt passed too. Only that one attempt is read, so a run that failed, was then cancelled and then
    passed counts as stopped and started again. A run not checked keeps None. Returns how many were left unchecked."""
    candidates = sorted((r for r in runs if r["conclusion"] == PASSED and r["attempt"] > 1),
                        key=lambda r: (r["createdAt"], r["runId"]), reverse=True)
    unchecked = 0
    for index, run in enumerate(candidates):
        if index >= limit or api.remaining() < 1:
            unchecked += 1
            continue
        try:
            data = api.get("repos/{}/actions/runs/{}/attempts/{}".format(repo, run["runId"], run["attempt"] - 1))
            conclusion = str(data.get("conclusion") or "") if isinstance(data, dict) else ""
            run["previousAttempt"] = conclusion if re.fullmatch(r"[a-z_]{1,30}", conclusion) else None
        except FetchError:
            pass
        if run["previousAttempt"] is None:
            unchecked += 1
    return unchecked


def list_review_results(api, repo, name, repo_id, window_start):
    """The unexpired `name` artefacts created in the window, newest first, as (artefacts, truncated)."""
    found, truncated = [], False
    for page in range(1, MAX_ARTIFACT_PAGES + 1):
        data = api.get("repos/{}/actions/artifacts?name={}&per_page={}&page={}".format(
            repo, urllib.parse.quote(name, safe=""), PAGE_SIZE, page))
        items = data.get("artifacts") if isinstance(data, dict) else None
        if not isinstance(items, list):
            raise FetchError("the artefact list has no artifacts")
        oldest = None
        for item in items:
            if not isinstance(item, dict) or item.get("expired") is not False or item.get("name") != name:
                continue
            created = parse_time(item.get("created_at"))
            run = item.get("workflow_run") if isinstance(item.get("workflow_run"), dict) else {}
            artefact_id, size, sha = item.get("id"), whole(item.get("size_in_bytes")), run.get("head_sha")
            if created is None or not ID_PATTERN.match(str(artefact_id)) or size is None:
                continue
            oldest = created if oldest is None else min(oldest, created)
            if created < window_start or not isinstance(sha, str) or not SHA_PATTERN.match(sha):
                continue
            # A run on a fork's branch could upload anything, so its results are not read.
            fork = repo_id is None or str(run.get("head_repository_id")) != str(repo_id)
            found.append({"id": int(artefact_id), "created": created, "size": size, "sha": sha, "fork": fork})
        if len(items) < PAGE_SIZE or (oldest is not None and oldest < window_start):
            break
        if page == MAX_ARTIFACT_PAGES:
            truncated = True
    found.sort(key=lambda a: (a["created"], a["id"]), reverse=True)
    return found, truncated


def extract_member(archive, member, cap):
    """The bytes of the single expected member of a zip, or ValueError with a reason."""
    try:
        zf = zipfile.ZipFile(io.BytesIO(archive))
    except zipfile.BadZipFile:
        raise ValueError("not a zip")
    with zf:
        infos = zf.infolist()
        if len(infos) != 1 or infos[0].filename != member:
            raise ValueError("not exactly one {}".format(member))
        if stat.S_ISLNK(infos[0].external_attr >> 16):
            raise ValueError("a link")
        if infos[0].file_size > cap:
            raise ValueError("too large")
        try:
            with zf.open(infos[0]) as handle:
                data = handle.read(cap + 1)
        except Exception as error:  # an encrypted, damaged or unsupported member: zipfile raises many kinds
            raise ValueError("unreadable member ({})".format(type(error).__name__))
    if len(data) > cap:
        raise ValueError("too large")
    return data


def review_result(api, repo, artefact):
    """New EIP findings from one zipped run-summary.json: (status, new). status is read or no-baseline. Raises ValueError
    when the artefact cannot be read safely. Only one whole number is kept. Baseline.ResolvedCount is not read: a pull
    request's review covers only the files it touched, so that count also holds baseline findings in every other file."""
    if artefact["size"] > ARCHIVE_CAP:
        raise ValueError("too large")
    archive = api.get_bytes("repos/{}/actions/artifacts/{}/zip".format(repo, artefact["id"]))
    if not isinstance(archive, bytes) or len(archive) > ARCHIVE_CAP:
        raise ValueError("too large")
    try:
        summary = json.loads(extract_member(archive, "run-summary.json", SUMMARY_CAP).decode("utf-8-sig"))
    except (UnicodeDecodeError, ValueError) as error:
        raise ValueError(str(error) or "not JSON")
    version = summary.get("SchemaVersion") if isinstance(summary, dict) else None
    if not isinstance(version, str) or not re.fullmatch(r"1\.[0-9]{1,4}", version):
        raise ValueError("not run-summary version 1")
    baseline = summary.get("Baseline")
    if not isinstance(baseline, dict) or baseline.get("Provided") is not True:
        return "no-baseline", None
    new = whole(baseline.get("NewFindings"), 0, 10 ** 6)
    if new is None:
        raise ValueError("no whole number")
    return "read", new


def read_baseline(api, repo, artefact, branch):
    """The set of fingerprints in one zipped baseline.json of the default branch. Raises ValueError when the artefact
    cannot be read safely: the same zip checks as the review results (exactly one member, baseline.json, not a link,
    within its size cap), then kind eip-baseline, schema version 1, the repository and branch it names (when it names
    them) and a list of v2 fingerprints (32 lowercase hex characters each). Only the fingerprints are held, and only in memory: the snapshot keeps
    their counts."""
    if artefact["size"] > BASELINE_ARCHIVE_CAP:
        raise ValueError("too large")
    archive = api.get_bytes("repos/{}/actions/artifacts/{}/zip".format(repo, artefact["id"]))
    if not isinstance(archive, bytes) or len(archive) > BASELINE_ARCHIVE_CAP:
        raise ValueError("too large")
    try:
        data = json.loads(extract_member(archive, "baseline.json", BASELINE_CAP).decode("utf-8-sig"), parse_constant=no_constant)
    except (UnicodeDecodeError, ValueError, RecursionError) as error:
        raise ValueError(str(error) or "not JSON")
    if not isinstance(data, dict) or data.get("kind") != "eip-baseline":
        raise ValueError("not an EIP baseline")
    version = data.get("schemaVersion")
    if not isinstance(version, str) or not re.fullmatch(r"1\.[0-9]{1,4}", version):
        raise ValueError("not baseline version 1")
    if data.get("repository") not in (None, repo) or data.get("branch") not in (None, branch):
        raise ValueError("another repository or branch")
    prints = data.get("fingerprints")
    if (not isinstance(prints, list) or len(prints) > MAX_FINGERPRINTS
            or not all(isinstance(f, str) and FINGERPRINT_PATTERN.match(f) for f in prints)):
        raise ValueError("no list of fingerprints")
    return set(prints)


def no_constant(name):
    raise ValueError("{} is not a number JSON allows".format(name))


def baseline_change(api, repo, name, branch, repo_id, now):
    """How the default branch's own baseline changed over the week: the newest `name` artefact (the EIP review's
    whole-repository list of findings) from before the week started and the newest one now, compared by fingerprint.

    At most BASELINE_CALLS calls: one artefact list page, the two producing runs and the two downloads. An artefact is
    used only when its run is a push, a manual or a scheduled run on the default branch of this repository (never a
    pull request or a fork), both runs come from the same workflow file, and the archive passes the checks of
    read_baseline. Returns a dict with status read, or a status that names why the count is not available."""
    out = {"artifact": name, "status": None, "start": None, "end": None, "fixed": None, "added": None}
    if repo_id is None:
        out["status"] = "unreadable"
        return out
    if api.remaining() < BASELINE_CALLS:
        out["status"] = "budget"
        return out
    data = api.get("repos/{}/actions/artifacts?name={}&per_page={}&page=1".format(repo, urllib.parse.quote(name, safe=""), PAGE_SIZE))
    items = data.get("artifacts") if isinstance(data, dict) else None
    if not isinstance(items, list):
        raise FetchError("the artefact list has no artifacts")
    found = []
    for item in items:
        if not isinstance(item, dict) or item.get("expired") is not False or item.get("name") != name:
            continue
        run = item.get("workflow_run") if isinstance(item.get("workflow_run"), dict) else {}
        created, size = parse_time(item.get("created_at")), whole(item.get("size_in_bytes"))
        run_id = whole(run.get("id"), 1, 10 ** 15)
        if (created is None or size is None or run_id is None or not ID_PATTERN.match(str(item.get("id")))
                or run.get("head_branch") != branch or whole(run.get("repository_id"), 1, 10 ** 15) != repo_id
                or whole(run.get("head_repository_id"), 1, 10 ** 15) != repo_id):
            continue
        found.append({"id": int(item["id"]), "created": created, "size": size, "runId": run_id})
    found.sort(key=lambda a: (a["created"], a["id"]), reverse=True)
    end = next((a for a in found if a["created"] <= now), None)
    start = next((a for a in found if a["created"] <= now - WEEK), None)
    if end is None:
        out["status"] = "none"
        return out
    if start is None:
        out["status"] = "list-truncated" if len(items) >= PAGE_SIZE else "no-start"
        return out
    workflows = set()
    for artefact in {start["id"]: start, end["id"]: end}.values():
        try:
            run = api.get("repos/{}/actions/runs/{}".format(repo, artefact["runId"]))
        except FetchError:
            out["status"] = "run-unreadable"
            return out
        head = run.get("head_repository") if isinstance(run, dict) and isinstance(run.get("head_repository"), dict) else {}
        if (not isinstance(run, dict) or run.get("event") not in BASELINE_EVENTS or run.get("head_branch") != branch
                or whole(head.get("id"), 1, 10 ** 15) != repo_id or whole(run.get("workflow_id"), 1, 10 ** 15) is None):
            out["status"] = "untrusted"
            return out
        workflows.add(run["workflow_id"])
    if len(workflows) != 1:
        out["status"] = "different-workflows"
        return out
    try:
        before = read_baseline(api, repo, start, branch)
        after = before if end["id"] == start["id"] else read_baseline(api, repo, end, branch)
    except (ValueError, FetchError):
        out["status"] = "unreadable"
        return out
    out.update(status="read", fixed=len(before - after), added=len(after - before),
               start={"artifactId": start["id"], "createdAt": iso(start["created"]), "runId": start["runId"], "count": len(before)},
               end={"artifactId": end["id"], "createdAt": iso(end["created"]), "runId": end["runId"], "count": len(after)})
    return out


def plan_review_results(pulls, artefacts, now):
    """(pull, artefact) pairs to read: merged pull requests that are not dependency updates, this week's first, each with
    the newest artefact of a run on its last commit. Pull requests whose only artefacts come from a fork are returned
    with artefact None."""
    merged = sorted((p for p in pulls if p["state"] == "merged" and not p["dependency"] and p["headSha"]
                     and week_index(parse_time(p["mergedAt"]), now) is not None),
                    key=lambda p: p["mergedAt"], reverse=True)  # newest first, so this week's come first
    by_sha = {}
    for artefact in artefacts:  # newest first
        by_sha.setdefault(artefact["sha"], []).append(artefact)
    plan = []
    for pull in merged:
        mine = by_sha.get(pull["headSha"], [])
        if mine:
            trusted = [a for a in mine if not a["fork"]]
            plan.append((pull, trusted[0] if trusted else None))
    return plan


def clean_path(value):
    """A file path as one line of at most MAX_PATH characters, or None. Control characters, line and paragraph
    separators and bidi controls become "?", a backslash becomes "∖" (U+2216, so it cannot escape the table's pipe), and
    every @mention becomes "@…" (as in titles), so a file name can name no person."""
    if not isinstance(value, str) or not value or len(value) > 4096:
        return None
    return redact(UNSAFE_IN_PATH.sub("?", value).replace("\\", "\u2216"))[:MAX_PATH]


def file_list(api, repo, number, changed=None):
    """The paths a merged pull request changed (one call, at most 100 files) as {"paths": [...], "truncated": bool}.
    A renamed file counts under its new path. `changed` is the pull request's changed_files when its detail was read:
    a full page is truncated only when that is over 100, or unknown."""
    data = api.get("repos/{}/pulls/{}/files?per_page={}&page=1".format(repo, number, PAGE_SIZE))
    if not isinstance(data, list):
        raise FetchError("the file list is not a list")
    paths = {clean_path(entry.get("filename")) for entry in data if isinstance(entry, dict)}
    truncated = len(data) >= PAGE_SIZE and (changed is None or changed > PAGE_SIZE)
    return {"paths": sorted(p for p in paths if p), "truncated": truncated}


def file_targets(pulls, now):
    """Merged pull requests whose file lists the report reads, newest merge first: not dependency updates, not from a
    fork (a fork's file names are chosen by whoever opened it)."""
    return sorted((p for p in pulls if p["state"] == "merged" and not p["dependency"] and not p.get("fork")
                   and week_index(parse_time(p["mergedAt"]), now) is not None),
                  key=lambda p: (p["mergedAt"], p["number"]), reverse=True)


def collect(repo, now, gh=run_gh, budget=DEFAULT_API_BUDGET, server="https://github.com", log=None, verdict=None,
            review_prefix=DEFAULT_REVIEW_PREFIX):
    """Read the pull requests and runs that the week's numbers need. Never raises; a failure is recorded in the snapshot.

    `verdict` is the compiled verdict pattern (default: DEFAULT_VERDICT_PATTERN); only the verdict it finds in a
    comment is kept, never the comment's text. `review_prefix` is the artefact prefix of the EIP review workflow, whose
    `<prefix>-run-summary` artefacts give the new EIP findings."""
    log = log or (lambda message: print(message, file=sys.stderr))
    verdict = verdict or compile_verdict("")[0]
    window_start = now - WEEK * (AVERAGE_WEEKS + 1)
    snapshot = {"schema": SNAPSHOT_SCHEMA, "version": SNAPSHOT_VERSION, "repository": repo, "server": server,
                "collectedAt": iso(now), "windowStart": iso(window_start), "defaultBranch": None, "defaultBranchRuns": None,
                "verdictPattern": verdict.pattern, "pulls": [], "incomplete": [], "error": None, "apiCalls": 0, "apiBudget": budget,
                "quality": None, "private": None}
    review_prefix = review_prefix if PREFIX_PATTERN.match(review_prefix or "") else DEFAULT_REVIEW_PREFIX
    quality = {"runs": None, "forkRuns": None, "runsReadFrom": None, "reviewArtifact": review_prefix + "-run-summary",
               "reviewResults": None, "baseline": None}
    lists_done = False
    if not REPO_PATTERN.match(repo or ""):
        snapshot["error"] = "the repository name is not of the form <owner>/<repo>"
        return snapshot
    api = Api(gh, budget)
    incomplete = set()
    try:
        info = api.get("repos/{}".format(repo))
        branch = info.get("default_branch") if isinstance(info, dict) else None
        if not isinstance(branch, str) or not 0 < len(branch) <= 255 or CONTROL.search(branch):
            raise FetchError("the repository has no readable default branch")
        snapshot["defaultBranch"] = branch
        # GitHub's own flag; only a true or false is kept. It decides which file checks apply (default_report.py).
        snapshot["private"] = info.get("private") if isinstance(info.get("private"), bool) else None
        repo_id = whole(info.get("id"), 1, 10 ** 15)

        pulls, done = [], False
        for page in range(1, MAX_CLOSED_PAGES + 1):
            data = api.get("repos/{}/pulls?state=closed&sort=updated&direction=desc&per_page={}&page={}".format(repo, PAGE_SIZE, page))
            if not isinstance(data, list):
                raise FetchError("the list of closed pull requests is not a list")
            for item in data:
                updated = parse_time(item.get("updated_at")) if isinstance(item, dict) else None
                if updated is not None and updated < window_start:
                    done = True
                    break
                kept = list_item(item, server, repo, window_start, now)
                if kept:
                    pulls.append(kept)
            if done or len(data) < PAGE_SIZE:
                done = True
                break
        if not done:
            incomplete.add("closed-list-truncated")
        for page in range(1, MAX_OPEN_PAGES + 1):
            data = api.get("repos/{}/pulls?state=open&sort=created&direction=asc&per_page={}&page={}".format(repo, PAGE_SIZE, page))
            if not isinstance(data, list):
                raise FetchError("the list of open pull requests is not a list")
            pulls.extend(p for p in (list_item(item, server, repo, window_start, now) for item in data) if p)
            if len(data) < PAGE_SIZE:
                break
            if page == MAX_OPEN_PAGES:
                incomplete.add("open-list-truncated")
        seen = set()
        pulls = [p for p in pulls if not (p["number"] in seen or seen.add(p["number"]))]
        snapshot["pulls"] = pulls
        lists_done = True

        try:
            data = api.get("repos/{}/actions/runs?branch={}&event=push&per_page=50".format(repo, urllib.parse.quote(branch, safe="")))
            runs = data.get("workflow_runs") if isinstance(data, dict) else None
            if not isinstance(runs, list):
                raise FetchError("the run list has no workflow_runs")
            snapshot["defaultBranchRuns"] = [
                {"workflow": redact(r["name"]), "runId": r["id"], "status": r["status"], "conclusion": r["conclusion"],
                 "url": "{}/{}/actions/runs/{}".format(server, repo, r["id"])}
                for r in sorted(newest_per_workflow(
                    # Completed runs inside the five-week window only: a workflow that has not run for longer (deleted,
                    # disabled or renamed) does not keep the branch red.
                    [r for r in runs if isinstance(r, dict) and r.get("status") == "completed"
                     and (parse_time(r.get("created_at")) or window_start) >= window_start]).values(), key=lambda r: r["name"])]
        except FetchError as error:
            incomplete.add("runs-unreadable")
            log("::warning title=EIP repo health::The default branch's workflow runs could not be read ({}).".format(str(error)[:120]))

        # Quality and stability: the completed runs of the five weeks (at most 13 calls), then the list of EIP review results.
        snapshot["quality"] = quality
        try:
            runs, forks, read_from = collect_runs(api, repo, branch, window_start, repo_id)
            quality["runs"], quality["forkRuns"], quality["runsReadFrom"] = runs, forks, read_from
            if any(read_from.values()):
                incomplete.add("runs-list-truncated")
            if check_previous_attempts(api, repo, runs, MAX_ATTEMPT_CHECKS):
                incomplete.add("attempts-not-checked")
        except FetchError as error:
            incomplete.add("runs-list-unreadable")
            log("::warning title=EIP repo health::The workflow runs could not be read ({}).".format(str(error)[:120]))
        plan = []
        try:
            artefacts, truncated = list_review_results(api, repo, quality["reviewArtifact"], repo_id, window_start)
            if truncated:
                incomplete.add("findings-list-truncated")
            plan = plan_review_results(pulls, artefacts, now)
            quality["reviewResults"] = [{"number": pull["number"], "status": "fork" if artefact is None else "not-read",
                                         "new": None} for pull, artefact in plan]
        except FetchError as error:
            incomplete.add("findings-list-unreadable")
            log("::warning title=EIP repo health::The EIP review results could not be listed ({}).".format(str(error)[:120]))
        # The default branch's baseline at the start and the end of the week (at most BASELINE_CALLS calls), for the
        # findings fixed on the whole branch.
        try:
            quality["baseline"] = baseline_change(api, repo, review_prefix + "-baseline", branch, repo_id, now)
        except FetchError as error:
            quality["baseline"] = {"artifact": review_prefix + "-baseline", "status": "list-unreadable", "start": None,
                                   "end": None, "fixed": None, "added": None}
            log("::warning title=EIP repo health::The default branch's EIP baselines could not be listed ({}).".format(str(error)[:120]))
        if quality["baseline"]["status"] == "budget":
            incomplete.add("baseline-budget")
        # Calls kept back from the pull request detail for reading the review results and the file lists.
        targets = file_targets(pulls, now)
        reserve = min(MAX_FINDINGS_DOWNLOADS, sum(1 for _, artefact in plan if artefact)) + min(FILE_LIST_RESERVE, len(targets))

        # Detail, in priority order: this week's merges, then open pull requests (oldest first), then earlier weeks.
        this_week = now - WEEK
        merged = sorted((p for p in pulls if p["state"] == "merged"), key=lambda p: p["mergedAt"], reverse=True)
        order = ([p for p in merged if parse_time(p["mergedAt"]) >= this_week]
                 + sorted((p for p in pulls if p["state"] == "open"), key=lambda p: p["createdAt"])
                 + [p for p in merged if parse_time(p["mergedAt"]) < this_week])
        failures = 0
        for pull in order:
            if failures >= MAX_FAILURES_IN_A_ROW:
                incomplete.add("detail-failures")
                break
            needed = 2 + (1 if pull["state"] == "open" and pull["headSha"] else 0)
            if api.remaining() < needed + reserve:
                incomplete.add("budget")
                break
            try:
                single = api.get("repos/{}/pulls/{}".format(repo, pull["number"]))
                if not isinstance(single, dict):
                    raise FetchError("the pull request is not an object")
                events, truncated, pull["_commits"] = timeline_events(api, repo, pull["number"], pull["_author"], verdict)
                if truncated:
                    incomplete.add("timeline-truncated")
                detail = {
                    "additions": whole(single.get("additions")),
                    "deletions": whole(single.get("deletions")),
                    "changedFiles": whole(single.get("changed_files")),
                    "mergeableState": clean_text(single.get("mergeable_state"), 20) or None,
                    "events": events,
                    "ci": None,
                }
                if pull["state"] == "open" and pull["headSha"]:
                    try:
                        detail["ci"] = ci_state(api, repo, pull["headSha"])
                    except FetchError:
                        detail["ci"] = None
                pull["detail"] = detail
                failures = 0
            except FetchError as error:
                failures += 1
                incomplete.add("detail-failures")
                log("::warning title=EIP repo health::A pull request could not be read ({}).".format(str(error)[:120]))

        # EIP review results, newest merge first, at most MAX_FINDINGS_DOWNLOADS.
        results = {r["number"]: r for r in quality["reviewResults"] or []}
        downloads, failures = 0, 0
        for pull, artefact in plan:
            if artefact is None:
                continue
            if downloads >= MAX_FINDINGS_DOWNLOADS or api.remaining() < 1 or failures >= MAX_FAILURES_IN_A_ROW:
                incomplete.add("findings-budget" if failures < MAX_FAILURES_IN_A_ROW else "findings-unreadable")
                break
            downloads += 1
            try:
                status, new = review_result(api, repo, artefact)
                results[pull["number"]].update(status=status, new=new)
                failures = 0
            except (FetchError, ValueError) as error:
                failures += 1
                results[pull["number"]]["status"] = "unreadable"
                incomplete.add("findings-unreadable")
                log("::warning title=EIP repo health::An EIP review result could not be read ({}).".format(clean_text(str(error), 120)))

        # Files changed by merged pull requests, newest merge first, at most MAX_FILE_LISTS: for rework and hotspots.
        failures = 0
        for index, pull in enumerate(targets):
            if index >= MAX_FILE_LISTS or api.remaining() < 1:
                incomplete.add("files-budget")
                break
            if failures >= MAX_FAILURES_IN_A_ROW:
                incomplete.add("files-unreadable")
                break
            try:
                pull["files"] = file_list(api, repo, pull["number"], (pull.get("detail") or {}).get("changedFiles"))
                if pull["files"]["truncated"]:
                    incomplete.add("files-truncated")
                failures = 0
            except FetchError as error:
                failures += 1
                incomplete.add("files-unreadable")
                log("::warning title=EIP repo health::A pull request's file list could not be read ({}).".format(str(error)[:120]))
    except BudgetExhausted:
        incomplete.add("budget")
        if not lists_done:
            # Without both lists of pull requests, no count or blockage would be right.
            snapshot["error"] = "delivery data not available: the API call budget ran out before the pull requests were listed"
            snapshot["pulls"] = []
    except FetchError as error:
        snapshot["error"] = clean_text(str(error), 200) or "the GitHub API could not be read"
    # A merged pull request is often missing from its runs' pull_requests; its head commit, or a commit its timeline
    # listed, still names it. The SHAs are dropped here, before the snapshot is written.
    owners = {}
    for pull in snapshot["pulls"]:
        for sha in set(pull.get("_commits") or ()) | ({pull["headSha"]} if pull.get("headSha") else set()):
            owners.setdefault(sha, set()).add(pull["number"])
    by_sha = {sha: numbers.pop() for sha, numbers in owners.items() if len(numbers) == 1}  # a shared commit names no one
    for run in (snapshot.get("quality") or {}).get("runs") or []:
        if run["where"] == "pull-request" and run["pullRequest"] is None:
            run["pullRequest"] = by_sha.get(run.get("_sha"))
        run.pop("_sha", None)
    # Each account that opened a merged pull request gets a number (1, 2, ...) in the order first seen, so knowledge
    # concentration can tell accounts apart without keeping any login.
    keys = {}
    for pull in sorted(snapshot["pulls"], key=lambda p: p["number"]):
        author = pull.get("_author")
        pull["authorKey"] = keys.setdefault(author, len(keys) + 1) if author and pull["state"] == "merged" else None
        pull.setdefault("files", None)
        pull.pop("_author", None)
        pull.pop("_commits", None)
    snapshot["incomplete"] = sorted(incomplete)
    snapshot["apiCalls"] = api.calls
    return snapshot


# ------------------------------------------------------------------------------------------------- analyse

def compile_verdict(pattern):
    """The verdict pattern, or the default when pattern is empty or invalid. Returns (regex, problem or None)."""
    if pattern:
        try:
            regex = re.compile(pattern, re.IGNORECASE)
            if "verdict" not in regex.groupindex:
                return re.compile(DEFAULT_VERDICT_PATTERN, re.IGNORECASE), "the pattern has no group named 'verdict'"
            return regex, None
        except re.error as error:
            return re.compile(DEFAULT_VERDICT_PATTERN, re.IGNORECASE), "the pattern is not a valid regular expression ({})".format(error)
    return re.compile(DEFAULT_VERDICT_PATTERN, re.IGNORECASE), None


def review_events(pull, options, until=None):
    """Review activity of one pull request as (time, verdict) pairs, oldest first. verdict is approve, changes or None.

    - A formal approval or request for changes always counts.
    - A formal comment review (or a dismissed one) counts when someone other than the author and not a bot wrote it,
      or when its first line carries a verdict.
    - A pull request comment counts only when its first line carries a verdict (from anyone, the author's own account
      and bots included, because reviewer agents often post from those).
    With exclude_author, everything from the pull request author's account is left out."""
    out = []
    for event in (pull.get("detail") or {}).get("events") or []:
        at = parse_time(event.get("at"))
        if at is None or (until is not None and at > until):
            continue
        if options["exclude_author"] and event.get("byAuthor"):
            continue
        said = event.get("verdict") if event.get("verdict") in ("approve", "changes") else None
        if event.get("kind") == "review":
            state = event.get("state")
            if state == "approved":
                out.append((at, "approve"))
            elif state == "changes_requested":
                out.append((at, "changes"))
            elif said or not (event.get("byAuthor") or event.get("byBot")):
                out.append((at, said))
        elif event.get("kind") == "comment" and said:
            out.append((at, said))
    return out


def event_times(pull, kind, until=None):
    times = []
    for event in (pull.get("detail") or {}).get("events") or []:
        at = parse_time(event.get("at"))
        if event.get("kind") == kind and at is not None and (until is None or at <= until):
            times.append(at)
    return sorted(times)


def stages(pull, options):
    """Cycle time and its stages, in hours, for one merged pull request with detail."""
    created, merged = parse_time(pull["createdAt"]), parse_time(pull["mergedAt"])
    commits = event_times(pull, "commit", merged)
    has_detail = pull.get("detail") is not None
    first_commit = commits[0] if commits else None
    start = min(first_commit, created) if first_commit else created
    reviews = review_events(pull, options, merged) if has_detail else []
    first_review = reviews[0][0] if reviews else None
    readies = [t for t in event_times(pull, "ready", merged) if first_review is None or t <= first_review]
    asked = max(readies[-1], created) if readies else created
    approval = next((t for t, v in reviews if v == "approve"), None)
    settled = approval or (reviews[-1][0] if reviews else None)
    total = hours(merged - start)
    return {
        "total": total,
        "working": working_hours(start, merged),
        # Coding ends when review is asked for: the opening, or leaving draft when the pull request was opened as a draft.
        "coding": hours(asked - start) if first_commit else None,
        "pickup": hours(first_review - asked) if first_review else None,
        "review": hours(settled - first_review) if first_review else None,
        "merge": hours(merged - settled) if settled else (hours(merged - asked) if has_detail else None),
        "reviewed": bool(reviews) if has_detail else None,
        "lines": ((pull["detail"].get("additions") or 0) + (pull["detail"].get("deletions") or 0))
        if has_detail and pull["detail"].get("additions") is not None and pull["detail"].get("deletions") is not None else None,
    }


def open_reason(pull, options, now):
    """Why an open pull request is not merged, as (reason code, waiting-for-review since or None)."""
    if pull.get("draft"):
        return "draft", None
    detail = pull.get("detail")
    if detail is None:
        return "not-checked", None
    if detail.get("mergeableState") == "dirty":
        return "conflicts", None
    if detail.get("ci") == "failing":
        return "ci-failing", None
    reviews = review_events(pull, options, now)
    commits = event_times(pull, "commit", now)
    created = parse_time(pull["createdAt"])
    readies = event_times(pull, "ready", now)
    asked = max(readies[-1], created) if readies else created
    if not reviews:
        return "awaiting-first-review", asked
    verdicts = [(t, v) for t, v in reviews if v]
    if verdicts and verdicts[-1][1] == "changes":
        after = [t for t in commits if t > verdicts[-1][0]]
        if after:
            return "awaiting-re-review", after[0]
        return "changes-requested", None
    if verdicts and verdicts[-1][1] == "approve":
        return "approved-not-merged", None
    return "reviewed-no-verdict", None


def week_index(moment, now):
    if moment is None or moment > now:
        return None
    index = int((now - moment) / WEEK)
    return index if index <= AVERAGE_WEEKS else None


def direction(this_week, average, higher_is_better):
    """(direction, better): up, down, steady or none; better is True, False or None."""
    if this_week is None or average is None:
        return "none", None
    if average == 0:
        if this_week == 0:
            return "steady", None
        change = "up"
    else:
        ratio = (this_week - average) / abs(average)
        if abs(ratio) <= 0.10:
            return "steady", None
        change = "up" if ratio > 0 else "down"
    return change, (change == "up") == higher_is_better


def metric(per_week, higher_is_better, digits=1, partial=None):
    """A metric from five weekly values (index 0 is this week): this week, the 4-week average and the direction.

    The weekly values, the per-week `partial` flags (a week the API data covers only in part) and the rounding are kept
    under keys starting with "_", so that fill_from_history can replace an earlier week with the number stored in an
    earlier weekly report; strip_private removes them before the document is written."""
    m = {"_weeks": list(per_week), "_partial": list(partial or [False] * len(per_week)), "_digits": digits,
         "_higher": higher_is_better, "thisWeek": rounded(per_week[0], digits), "storedWeeks": 0}
    return recompute(m)


def recompute(m):
    """Set the average, averageWeeks, direction and better of a metric from its weekly values."""
    earlier = [v for v in m["_weeks"][1:] if v is not None]
    average = sum(earlier) / len(earlier) if earlier else None
    change, better = direction(m["_weeks"][0], average, m["_higher"])
    m.update(average=rounded(average, m["_digits"]), averageWeeks=len(earlier), direction=change, better=better)
    return m


def drop_earlier_weeks(m):
    """Forget a metric's earlier weeks (the API data cannot show them in full); stored weeks may still fill them."""
    m["_weeks"][1:] = [None] * (len(m["_weeks"]) - 1)
    return recompute(m)


def strip_private(value):
    """The document without the keys that start with "_" (the working values of metric)."""
    if isinstance(value, dict):
        return {k: strip_private(v) for k, v in value.items() if not k.startswith("_")}
    if isinstance(value, list):
        return [strip_private(v) for v in value]
    return value


def redact(title):
    """A pull request title with every @mention replaced by "@…", so the report names no person."""
    return MENTION.sub("@\u2026", title or "")


def analyse(snapshot, hygiene, options, now=None, history=None):
    """The week document: scores, headline, flow and blockages, from the snapshot and the hygiene report of default_report.py.

    `history` is the saved list of the report's earlier issues (load_history), or None; the numbers stored in them give
    the two scores their trend and fill the earlier weeks that today's API data cannot show (fill_from_history)."""
    hygiene_score = hygiene.get("score")
    every = [c for cat in hygiene.get("categories", []) for c in cat.get("checks", [])]
    checks = [c for c in every if c.get("status") in ("pass", "fail")]
    failing_checks = [c for c in checks if c.get("status") == "fail"]
    worst = min((c for c in hygiene.get("categories", []) if c.get("score") is not None), key=lambda c: c["score"], default=None)
    hygiene_doc = {"score": hygiene_score, "light": light(hygiene_score), "checks": len(checks), "failing": len(failing_checks),
                   "skipped": sum(c.get("status") == "skipped" for c in every),
                   "categories": [{"id": c.get("id"), "name": c.get("name"), "score": c.get("score")} for c in hygiene.get("categories", [])],
                   "weakest": {"id": worst["id"], "name": worst["name"], "score": worst["score"]} if worst and worst["score"] < 100 else None,
                   "private": hygiene.get("private") if isinstance(hygiene.get("private"), bool) else None,
                   "notApplicable": [{"id": n["id"], "category": n["category"], "title": n["title"], "reason": n["reason"],
                                      "explanation": n["text"]} for n in hygiene.get("notApplicable", [])]}
    snapshot = snapshot if isinstance(snapshot, dict) else {}
    now = now or parse_time(snapshot.get("collectedAt")) or datetime.datetime.now(datetime.timezone.utc)
    doc = {
        "schema": SCHEMA, "schemaVersion": SCHEMA_VERSION,
        "repository": snapshot.get("repository") or hygiene.get("repository"),
        "generatedAt": iso(now),
        "window": {"start": iso(now - WEEK), "end": iso(now), "days": 7, "averageWeeks": AVERAGE_WEEKS},
        "settings": {"stuckAfterDays": options["stuck_days"], "reviewWaitHours": REVIEW_WAIT_HOURS,
                     "verdictPattern": clean_text(snapshot.get("verdictPattern"), 500) or options["verdict"].pattern,
                     "excludeAuthorReviews": options["exclude_author"],
                     "cycleBands": {"greatUnderHours": GREAT_HOURS, "goodUnderWorkingHours": GOOD_WORKING_HOURS},
                     "smallPullRequestUnderLines": SMALL_LINES,
                     "qualityRules": {"defaultBranchUnderPercent": DEFAULT_BRANCH_UNDER, "defaultBranchMinimumRuns": DEFAULT_BRANCH_MIN_RUNS,
                                      "pullRequestsUnderPercent": PULL_REQUESTS_UNDER, "pullRequestsMinimumRuns": PULL_REQUESTS_MIN_RUNS,
                                      "flakyOverPercent": FLAKY_OVER, "flakyMinimumRuns": FLAKY_MIN_RUNS,
                                      "flakyAtLeast": FLAKY_AT_LEAST, "newFindingsAtLeast": NEW_FINDINGS_AT_LEAST},
                     "reviewArtifact": None,
                     "repeatedRules": {"recurringFailuresAtLeast": RECURRING_AT_LEAST, "recurringFailuresPlaces": RECURRING_PLACES,
                                       "reworkWindowDays": REWORK_DAYS, "hotspotMinimumPullRequests": HOTSPOT_AT_LEAST,
                                       "knowledgeOwnerSharePercent": OWNER_SHARE, "knowledgeMinimumHotspots": KNOWLEDGE_MIN_HOTSPOTS,
                                       "choreAtLeast": CHORE_AT_LEAST, "sharedFiles": list(SHARED_FILES)},
                     "notApplicable": {"setting": hygiene.get("notApplicableSetting", "default"),
                                       "checks": list(hygiene.get("notApplicableChecks", [])),
                                       "privateDefault": list(PRIVATE_DEFAULT), "allowed": list(NOT_APPLICABLE_IDS)},
                     "actionRules": {"maxShown": MAX_ACTIONS, "order": [code for code, _, _, _ in ACTION_RULES],
                                     "deliveryDropPoints": DELIVERY_FALL_POINTS,
                                     "deliveryDropMinimumWeeks": DELIVERY_FALL_MIN_WEEKS}},
        "scores": {"delivery": None, "hygiene": {"score": hygiene_score, "light": light(hygiene_score)}},
        "headline": [],
        "actions": [],
        "actionsNotShown": [],
        "flow": None,
        "blockages": None,
        "quality": None,
        "repeated": None,
        "hygiene": hygiene_doc,
        "history": None,
        "limits": {"available": False, "reason": None, "listCap": MAX_LISTED, "apiCalls": whole(snapshot.get("apiCalls")),
                   "apiBudget": whole(snapshot.get("apiBudget")), "incomplete": []},
    }
    problem = None
    if snapshot.get("schema") != SNAPSHOT_SCHEMA or snapshot.get("version") != SNAPSHOT_VERSION:
        problem = "the delivery data was not collected (the step that reads the GitHub API did not run or failed)"
    elif snapshot.get("error"):
        problem = "the GitHub API could not be read: " + clean_text(snapshot["error"], 200)
    elif not REPO_PATTERN.match(str(snapshot.get("repository") or "")):
        problem = "the delivery data names no valid repository"
    server = snapshot.get("server") if SERVER_PATTERN.match(str(snapshot.get("server") or "")) else "https://github.com"
    doc["history"], stored = read_history(history, doc["repository"], options.get("issue_label", DEFAULT_LABEL), now, server)
    if problem:
        doc["limits"]["reason"] = problem
        doc["scores"]["delivery"] = {"score": None, "light": None, "deductions": []}
        fill_from_history(doc, stored)
        doc["headline"] = headline(doc, markdown=False)
        return strip_private(doc)

    doc["limits"]["available"] = True
    doc["limits"]["incomplete"] = [code for code in snapshot.get("incomplete", []) if code in INCOMPLETE]
    pulls = [p for p in snapshot.get("pulls", []) if isinstance(p, dict) and whole(p.get("number"), 1) and parse_time(p.get("createdAt"))]
    # Links are rebuilt here from the server, the repository and a number, never taken from the snapshot.
    repo = snapshot["repository"]

    def pull_url(number):
        return "{}/{}/pull/{}".format(server, repo, number)

    def run_url(run_id):
        return "{}/{}/actions/runs/{}".format(server, repo, run_id)

    # Flow, per 7-day period (index 0 is the latest).
    merged_n = [0] * (AVERAGE_WEEKS + 1)
    deps_n = [0] * (AVERAGE_WEEKS + 1)
    per = {key: [[] for _ in range(AVERAGE_WEEKS + 1)] for key in ("total", "working", "coding", "pickup", "review", "merge", "lines")}
    unreviewed = [0] * (AVERAGE_WEEKS + 1)
    detailed = [0] * (AVERAGE_WEEKS + 1)
    this_week = []
    for pull in pulls:
        if pull.get("state") != "merged":
            continue
        index = week_index(parse_time(pull.get("mergedAt")), now)
        if index is None:
            continue
        if pull.get("dependency"):
            deps_n[index] += 1
            continue
        merged_n[index] += 1
        s = stages(pull, options)
        for key in per:
            if s.get(key) is not None:
                per[key][index].append(s[key])
        if s["reviewed"] is not None:
            detailed[index] += 1
            if not s["reviewed"]:
                unreviewed[index] += 1
        if index == 0:
            this_week.append((pull, s))
    medians = {key: [median(values) for values in weeks] for key, weeks in per.items()}
    small = [None if not weeks else 100.0 * sum(1 for v in weeks if v < SMALL_LINES) / len(weeks) for weeks in per["lines"]]
    unreviewed_percent = [None if not detailed[i] else 100.0 * unreviewed[i] / detailed[i] for i in range(AVERAGE_WEEKS + 1)]
    cycle_band = band(medians["total"][0], medians["working"][0])
    bands = {"great": 0, "good": 0, "needs-attention": 0}
    for _, s in this_week:
        bands[band(s["total"], s["working"])] += 1
    flow = {
        "merged": metric(merged_n, True, 1),
        "dependencyMerged": metric(deps_n, True, 1),
        "cycleTimeHours": {key: metric(medians[key], False) for key in ("total", "coding", "pickup", "review", "merge")},
        "cycleTimeBand": cycle_band,
        "bandCounts": bands,
        "mergedWithoutReviewPercent": metric(unreviewed_percent, False, 0),
        "mergedWithoutReviewCount": {"thisWeek": unreviewed[0], "of": detailed[0]},
        "sizeLines": metric(medians["lines"], False, 0),
        "smallSharePercent": metric(small, True, 0),
        "detailCoverage": {"merged": merged_n[0], "withDetail": detailed[0]},
        "_medianWorkingHours": medians["working"][0],
        "mergedThisWeek": [
            {"number": p["number"], "title": redact(p.get("title")), "url": pull_url(p["number"]),
             "cycleHours": rounded(s["total"]), "band": band(s["total"], s["working"]),
             "lines": s["lines"], "reviewed": s["reviewed"]}
            for p, s in sorted(this_week, key=lambda item: item[0]["mergedAt"], reverse=True)][:MAX_LISTED],
    }
    # The merged count of a week is only known when the listing reached it.
    if "closed-list-truncated" in doc["limits"]["incomplete"]:
        drop_earlier_weeks(flow["merged"])
    doc["flow"] = flow

    # Blockages.
    stuck_after = datetime.timedelta(days=options["stuck_days"])
    stuck, waiting, deps_open = [], [], []
    for pull in sorted((p for p in pulls if p.get("state") == "open"), key=lambda p: p["createdAt"]):
        age = now - parse_time(pull["createdAt"])
        item = {"number": pull["number"], "title": redact(pull.get("title")), "url": pull_url(pull["number"]),
                "openDays": rounded(age.total_seconds() / 86400.0), "draft": bool(pull.get("draft")),
                "external": bool(pull.get("external"))}
        if pull.get("dependency"):
            if age > stuck_after:
                deps_open.append(item)
            continue
        code, since = open_reason(pull, options, now)
        item["reason"] = code
        if age > stuck_after:
            stuck.append(dict(item))
        if since is not None:
            waited = hours(now - since)
            waiting.append(dict(item, waitingHours=rounded(waited), since=iso(since), longWait=waited > REVIEW_WAIT_HOURS))
    runs = snapshot.get("defaultBranchRuns")
    if isinstance(runs, list):
        completed = [r for r in runs if isinstance(r, dict) and r.get("status") == "completed"]
        failing = [{"workflow": redact(clean_text(r.get("workflow"), 100)), "url": run_url(r["runId"])}
                   for r in completed if r.get("conclusion") in FAILING and whole(r.get("runId"), 1, 10 ** 15)]
        state = "failing" if failing else ("passing" if completed else "unknown")
    else:
        failing, state = [], "unknown"
    blockages = {
        "defaultBranch": {"name": clean_text(snapshot.get("defaultBranch"), 255) or None, "state": state, "failing": failing[:MAX_LISTED]},
        "stuck": stuck[:MAX_LISTED], "stuckCount": len(stuck),
        "waitingForReview": sorted(waiting, key=lambda w: -w["waitingHours"])[:MAX_LISTED], "waitingCount": len(waiting),
        "waitingLongCount": sum(1 for w in waiting if w["longWait"] and not w["external"] and w["number"] not in {s["number"] for s in stuck}),
        "dependencyLeftOpen": deps_open[:MAX_LISTED], "dependencyLeftOpenCount": len(deps_open),
        "_stuckNumbers": [s["number"] for s in stuck],
    }
    doc["blockages"] = blockages
    quality, quality_rules = analyse_quality(snapshot, pulls, now, doc["limits"]["incomplete"], server, repo,
                                             branch_failing=state == "failing")
    doc["quality"] = quality
    doc["settings"]["reviewArtifact"] = quality["findings"]["artifact"]
    doc["repeated"] = analyse_repeated(snapshot, pulls, now, doc["limits"]["incomplete"], server, repo)

    # Delivery health.
    deductions = []

    def take(rule, count=1, percent=None):
        points, _ = RULES[rule]
        # A rule with a cap takes its points per item; the others take them once.
        value = min(points * count, RULE_CAPS[rule]) if rule in RULE_CAPS else points
        if value:
            entry = {"rule": rule, "points": value, "count": count,
                     "explanation": deduction_sentence(rule, count, value, options["stuck_days"], percent)}
            if percent is not None:
                entry["percent"] = percent
            deductions.append(entry)
    if cycle_band == "good":
        take("cycle-time-good")
    elif cycle_band == "needs-attention":
        take("cycle-time-slow")
    ready_open = [p for p in pulls if p.get("state") == "open" and not p.get("draft") and not p.get("dependency") and not p.get("external")]
    if merged_n[0] == 0 and ready_open:
        take("nothing-merged")
    if state == "failing":
        take("default-branch-failing")
    # Drafts and pull requests from people outside the team (forks) are listed but take no points.
    stuck_numbers = {s["number"] for s in stuck if not s["draft"] and not s["external"]}
    if stuck_numbers:
        take("stuck", len(stuck_numbers))
    long_waits = [w for w in waiting if w["longWait"] and not w["external"] and w["number"] not in {s["number"] for s in stuck}]
    if long_waits:
        take("waiting-for-review", len(long_waits))
    if deps_open:
        take("dependency-left-open", len(deps_open))
    for rule, count, percent in quality_rules:
        take(rule, count, percent)
    quality["pointsOff"] = sum(d["points"] for d in deductions if d["rule"] in QUALITY_RULES)
    score = max(0, 100 - sum(d["points"] for d in deductions))
    doc["scores"]["delivery"] = {"score": score, "light": light(score), "deductions": deductions}
    fill_from_history(doc, stored)
    doc["actions"], doc["actionsNotShown"] = analyse_actions(doc, stored, options.get("docs_url"))
    doc["headline"] = headline(doc, markdown=False)
    return strip_private(doc)


def analyse_quality(snapshot, pulls, now, incomplete, server, repo, branch_failing=False):
    """The quality and stability section and the score rules it triggers, as (section, [(rule, count, percent)])."""
    weeks = AVERAGE_WEEKS + 1
    raw = snapshot.get("quality") if isinstance(snapshot.get("quality"), dict) else {}

    def pull_link(number):
        return {"number": number, "url": "{}/{}/pull/{}".format(server, repo, number)} if whole(number, 1) else None

    # CI pass rate and flaky runs. When a run list stopped at its page limit, the shares are measured on the runs read;
    # a count is kept only for a week that both lists cover in full (and, as a lower bound, for this week).
    runs = raw.get("runs") if isinstance(raw.get("runs"), list) else None
    read_from = raw.get("runsReadFrom") if isinstance(raw.get("runsReadFrom"), dict) else {}
    cut = {w: parse_time(read_from.get(w)) for w in WHERE_WORDS}
    full = [all(cut[w] is None or now - WEEK * (i + 1) >= cut[w] for w in WHERE_WORDS) for i in range(weeks)]
    finished = {w: [0] * weeks for w in WHERE_WORDS}
    first_time = {w: [0] * weeks for w in WHERE_WORDS}
    flaky, restarted, unchecked = [0] * weeks, [0] * weeks, [0] * weeks
    flaky_list, restarted_list, failed_list = [], [], []
    ordered = sorted((r for r in runs or [] if isinstance(r, dict)), key=lambda r: (str(r.get("createdAt")), str(r.get("runId"))), reverse=True)
    for run in ordered:  # newest first
        if run.get("where") not in WHERE_WORDS or not whole(run.get("runId"), 1, 10 ** 15):
            continue
        index = week_index(parse_time(run.get("createdAt")), now)
        if index is None:
            continue
        where, passed = run["where"], run.get("conclusion") == PASSED
        attempt, first = whole(run.get("attempt"), 1, 1000) or 1, run.get("previousAttempt")
        item = {"workflow": redact(clean_text(run.get("workflow"), 100)) or "workflow",
                "url": "{}/{}/actions/runs/{}".format(server, repo, run["runId"]), "where": where, "attempt": attempt,
                "pullRequest": pull_link(run.get("pullRequest"))}
        if passed and attempt > 1:
            if first is None:  # not checked: left out of the shares
                unchecked[index] += 1
                continue
            if first in FAILING:  # passed only after a failed attempt on the same commit: flaky
                flaky[index] += 1
                finished[where][index] += 1
                if index == 0:
                    flaky_list.append(item)
                continue
            if first != PASSED:  # stopped (cancelled) and started again: counts as passing, takes no points
                restarted[index] += 1
                if index == 0:
                    restarted_list.append(item)
        finished[where][index] += 1
        if passed:
            first_time[where][index] += 1
        elif index == 0:
            failed_list.append(item)

    def share(numerator, denominator):
        return None if not denominator else 100.0 * numerator / denominator

    ci, flaky_doc = None, None
    if runs is not None:
        ci = {}
        for where in WHERE_WORDS:
            key = "defaultBranch" if where == "default-branch" else "pullRequests"
            ci[key] = dict(metric([share(first_time[where][i], finished[where][i]) for i in range(weeks)], True, 0,
                                  partial=[not full[i] for i in range(weeks)]),
                           runs=finished[where][0], passedFirstTime=first_time[where][0])
        forks = [parse_time(t) for t in raw.get("forkRuns") or [] if isinstance(t, str)]
        ci["failedThisWeek"] = failed_list[:MAX_LISTED]
        ci["failedCount"] = len(failed_list)
        ci["forkRunsLeftOut"] = sum(1 for t in forks if week_index(t, now) == 0)
        ci["partial"] = not full[0]
        ci["readFrom"] = {"defaultBranch": iso(cut["default-branch"]), "pullRequests": iso(cut["pull-request"])}
        totals = [sum(finished[w][i] for w in WHERE_WORDS) for i in range(weeks)]
        by_workflow = {}
        for item in flaky_list:
            by_workflow[item["workflow"]] = by_workflow.get(item["workflow"], 0) + 1
        flaky_doc = {
            "ratePercent": metric([share(flaky[i], totals[i]) if (full[i] or i == 0) and not (i and unchecked[i]) else None
                                   for i in range(weeks)], False, 1),
            "thisWeekCount": flaky[0], "finishedThisWeek": totals[0],
            "thisWeek": flaky_list[:MAX_LISTED],
            "byWorkflow": [{"workflow": name, "count": count}
                           for name, count in sorted(by_workflow.items(), key=lambda kv: (-kv[1], kv[0]))][:MAX_LISTED],
            "restartedThisWeek": restarted_list[:MAX_LISTED], "restartedCount": restarted[0],
            "uncheckedCount": unchecked[0], "partial": not full[0],
        }

    # Reverts: merged pull requests whose title starts with "Revert" (dependency updates left out).
    revert_n, revert_list = [0] * weeks, []
    for pull in pulls:
        if pull.get("state") != "merged" or pull.get("dependency") or not REVERT_TITLE.match(pull.get("title") or ""):
            continue
        index = week_index(parse_time(pull.get("mergedAt")), now)
        if index is None:
            continue
        revert_n[index] += 1
        if index == 0:
            revert_list.append({"number": pull["number"], "title": redact(pull.get("title")),
                                "url": "{}/{}/pull/{}".format(server, repo, pull["number"])})
    reverts = {"count": metric(revert_n, False, 1), "thisWeek": revert_list[:MAX_LISTED], "thisWeekCount": len(revert_list)}
    if "closed-list-truncated" in incomplete:
        drop_earlier_weeks(reverts["count"])

    # New EIP findings from the review results of merged pull requests. "Fixed" is not measured: a pull request's review
    # covers only the files it touched, so its Baseline.ResolvedCount also holds the baseline findings of every other file.
    artifact = raw.get("reviewArtifact") if PREFIX_PATTERN.match(str(raw.get("reviewArtifact") or "")) else None
    results = raw.get("reviewResults") if isinstance(raw.get("reviewResults"), list) else None
    merged = {p["number"]: p for p in pulls if p.get("state") == "merged" and not p.get("dependency")}
    merged_week = {n: week_index(parse_time(p.get("mergedAt")), now) for n, p in merged.items()}
    new_n, read_n, complete = [0] * weeks, [0] * weeks, [True] * weeks
    findings_list, status_count = [], {}
    for result in results or []:
        if not isinstance(result, dict) or merged_week.get(result.get("number")) is None:
            continue
        index, status = merged_week[result["number"]], result.get("status")
        status_count[status] = status_count.get(status, 0) + 1
        if status == "read" and whole(result.get("new")) is not None:
            new_n[index] += result["new"]
            read_n[index] += 1
            if index == 0:
                pull = merged[result["number"]]
                findings_list.append({"number": pull["number"], "title": redact(pull.get("title")),
                                      "url": "{}/{}/pull/{}".format(server, repo, pull["number"]), "new": result["new"]})
        elif status in ("not-read", "unreadable"):
            complete[index] = False
    usable = [read_n[i] > 0 and complete[i] for i in range(weeks)]
    retention = ("the EIP review keeps them for `artifact-retention-days` days (an input of the review workflow, 14 by "
                 "default); set it to 35 or more so the five weeks of this report are covered")
    reason = None
    if results is None:
        reason = ("the list of EIP review results could not be read" if "findings-list-unreadable" in incomplete
                  else "the EIP review results were not collected")
    elif not any(read_n):
        if "findings-unreadable" in incomplete or status_count.get("unreadable"):
            reason = ("the EIP review results that were found could not be read safely (too large, not a zip with exactly "
                      "one run-summary.json, or not version 1)")
        elif "findings-budget" in incomplete or status_count.get("not-read"):
            reason = "the budget of API calls ran out before the EIP review results were read"
        elif "findings-list-truncated" in incomplete:
            reason = "the list of EIP review results stopped at its page limit before it reached these pull requests"
        elif not results:
            reason = ("no EIP review result was found for the pull requests merged in the last five weeks: the EIP review "
                      "saves one per run as the `{}` artefact (a file the review run saves), and {}").format(
                          artifact or "eip-run-summary", retention)
        elif status_count.get("fork") == len(results):
            reason = "the only EIP review results found come from runs on forks, which are not read"
        else:
            reason = ("EIP review results were found, but none was compared with a baseline (the findings already on the "
                      "default branch), so new findings cannot be told from old ones; ask whoever set up the EIP review "
                      "to turn on `publish-baseline` and `use-baseline` (inputs of the review workflow)")
    findings = {
        "available": reason is None, "reason": reason, "artifact": artifact,
        "new": metric([new_n[i] if usable[i] else None for i in range(weeks)], False, 1),
        "coverage": {"merged": sum(1 for index in merged_week.values() if index == 0), "withResults": read_n[0],
                     "noBaseline": sum(1 for r in results or [] if isinstance(r, dict) and r.get("status") == "no-baseline"
                                       and merged_week.get(r.get("number")) == 0)},
        "thisWeek": sorted(findings_list, key=lambda f: -f["number"])[:MAX_LISTED],
    }
    section = {"available": runs is not None or results is not None, "ci": ci, "flaky": flaky_doc, "reverts": reverts,
               "findings": findings, "findingsFixed": findings_fixed(raw.get("baseline"), server, repo, weeks), "pointsOff": 0}

    rules = []
    if ci:
        db, prs = ci["defaultBranch"], ci["pullRequests"]
        # A failing default branch already takes points by its own rule, so its share is not counted again.
        if not branch_failing and db["runs"] >= DEFAULT_BRANCH_MIN_RUNS and db["thisWeek"] < DEFAULT_BRANCH_UNDER:
            rules.append(("ci-default-branch", db["runs"], int(round(db["thisWeek"]))))
        if prs["runs"] >= PULL_REQUESTS_MIN_RUNS and prs["thisWeek"] < PULL_REQUESTS_UNDER:
            rules.append(("ci-pull-requests", prs["runs"], int(round(prs["thisWeek"]))))
        rate = flaky_doc["ratePercent"]["thisWeek"]
        if (flaky_doc["finishedThisWeek"] >= FLAKY_MIN_RUNS and flaky_doc["thisWeekCount"] >= FLAKY_AT_LEAST
                and rate is not None and rate > FLAKY_OVER):
            rules.append(("flaky-runs", flaky_doc["thisWeekCount"], rate))
    if reverts["thisWeekCount"]:
        rules.append(("reverted", reverts["thisWeekCount"], None))
    if usable[0] and new_n[0] >= NEW_FINDINGS_AT_LEAST:
        rules.append(("new-findings", new_n[0], None))
    return section, rules


BASELINE_REASONS = {
    None: "the default branch's EIP baselines were not collected",
    "budget": "the budget of API calls ran out before the default branch's EIP baselines were read",
    "list-unreadable": "the list of the default branch's EIP baselines could not be read",
    "none": ("no `{artifact}` artefact from the default branch was found. The EIP review saves one, the list of every finding "
             "on the default branch, on each push to it when its `publish-baseline` input is true"),
    "no-start": ("no `{artifact}` artefact from before this week was found, so the start of the week cannot be compared. "
                 "Either none was published then, or it has expired: the EIP review keeps it for its `baseline-retention-days` "
                 "input (30 days by default)"),
    "list-truncated": ("the newest 100 `{artifact}` artefacts (one page of GitHub's list) are all from this week, so the "
                       "start of the week was not reached"),
    "untrusted": ("a `{artifact}` artefact did not come from a push, a manual or a scheduled run on the default branch of "
                  "this repository, so it is not read"),
    "different-workflows": ("the `{artifact}` artefacts of the start and the end of the week come from different workflow "
                            "files, so they may not have used the same settings and are not compared"),
    "run-unreadable": ("the run that saved a `{artifact}` artefact could not be read, so it cannot be checked that the "
                       "artefact came from the default branch"),
    "unreadable": ("a `{artifact}` artefact could not be downloaded or read safely (too large, not a zip with exactly one baseline.json, "
                   "not an EIP baseline of version 1, for another repository or branch, or with a fingerprint that is not 32 hexadecimal characters)"),
}


CAVEAT = ("A fingerprint is made from the finding's rule, its file and its message, so a finding also leaves the baseline "
          "when its file is deleted, it is suppressed, its rule is turned off or an EIP upgrade changes its fingerprint, "
          "and it counts once as fixed and once as added when its file is renamed or moved or its message changes")


def findings_fixed(raw, server, repo, weeks):
    """The findings fixed on the whole default branch this week, from the change in its own baseline (see
    baseline_change). The earlier weeks come only from the stored weekly reports (fill_from_history)."""
    raw = raw if isinstance(raw, dict) else {}
    artifact = raw.get("artifact") if PREFIX_PATTERN.match(str(raw.get("artifact") or "")) else None
    status = raw.get("status") if raw.get("status") in BASELINE_REASONS or raw.get("status") == "read" else None

    def side(value):
        if not isinstance(value, dict) or whole(value.get("runId"), 1, 10 ** 15) is None or parse_time(value.get("createdAt")) is None:
            return None
        return {"count": whole(value.get("count"), 0, MAX_FINGERPRINTS), "at": iso(parse_time(value["createdAt"])),
                "run": {"id": value["runId"], "url": "{}/{}/actions/runs/{}".format(server, repo, value["runId"])}}
    start, end = side(raw.get("start")), side(raw.get("end"))
    fixed, added = whole(raw.get("fixed"), 0, MAX_FINGERPRINTS), whole(raw.get("added"), 0, MAX_FINGERPRINTS)
    if status == "read" and (start is None or end is None or fixed is None or added is None):
        status = "unreadable"
    reason = None if status == "read" else BASELINE_REASONS[status].format(artifact=artifact or "eip-baseline")
    return {"available": reason is None, "reason": reason, "artifact": artifact,
            "fixed": metric([fixed if reason is None else None] + [None] * (weeks - 1), True, 1),
            "added": added if reason is None else None,
            "sameBaseline": (start["run"]["id"] == end["run"]["id"]) if reason is None else None,
            "start": start if reason is None else None, "end": end if reason is None else None}


CHORE_REFERENCES = re.compile(r"#\d+")  # an issue or pull request reference, such as "#123"
CHORE_NUMBERS = re.compile(r"\b(?:v?\d[\w.-]*|(?=[0-9a-f]*\d)[0-9a-f]{7,40})\b", re.IGNORECASE)


def chore_key(title):
    """A title with every number, version, date or commit id replaced by "#", in lower case with single spaces."""
    text = CHORE_NUMBERS.sub("#", CHORE_REFERENCES.sub("#", (title or "").lower()))
    return re.sub(r"\s+", " ", text).strip()


def is_shared_file(path):
    """True for a file that most pull requests change on purpose (a changelog or a dependency lock file)."""
    return path.rsplit("/", 1)[-1].lower() in SHARED_NAMES


def analyse_repeated(snapshot, pulls, now, incomplete, server, repo):
    """The repeated issues and hotspots section. It is information only: it returns no score rules."""
    weeks = AVERAGE_WEEKS + 1
    raw = snapshot.get("quality") if isinstance(snapshot.get("quality"), dict) else {}

    def pull_link(number):
        return {"number": number, "url": "{}/{}/pull/{}".format(server, repo, number)} if whole(number, 1) else None

    # Recurring CI failures: one workflow failing again and again in a week, on different pull requests or the default
    # branch. Runs on forks' branches are not in the snapshot (only their times are), so a fork's workflow name never
    # appears here.
    runs = raw.get("runs") if isinstance(raw.get("runs"), list) else None
    read_from = raw.get("runsReadFrom") if isinstance(raw.get("runsReadFrom"), dict) else {}
    cut = {w: parse_time(read_from.get(w)) for w in WHERE_WORDS}
    full = [all(cut[w] is None or now - WEEK * (i + 1) >= cut[w] for w in WHERE_WORDS) for i in range(weeks)]
    recurring = {"available": runs is not None, "reason": None if runs is not None else (
        "the list of workflow runs could not be read" if "runs-list-unreadable" in incomplete else "the workflow runs were not collected"),
        "workflows": metric([None] * weeks, False, 1), "thisWeek": [], "partial": runs is not None and not full[0]}
    dependency_pulls = {p["number"] for p in pulls if p.get("dependency")}
    if runs is not None:
        failures = [{} for _ in range(weeks)]  # workflow -> list of runs
        for run in sorted((r for r in runs if isinstance(r, dict)), key=lambda r: (str(r.get("createdAt")), str(r.get("runId"))), reverse=True):
            if run.get("where") not in WHERE_WORDS or not whole(run.get("runId"), 1, 10 ** 15) or run.get("conclusion") not in FAILING:
                continue
            if run.get("pullRequest") in dependency_pulls:  # a dependency update's runs are left out, like the update
                continue
            index = week_index(parse_time(run.get("createdAt")), now)
            if index is None:
                continue
            failures[index].setdefault(redact(clean_text(run.get("workflow"), 100)) or "workflow", []).append(run)

        def place(run):
            if run["where"] == "default-branch":
                return "default-branch"
            # Runs whose pull request is not known count as one place together: they may all be one pull request.
            return "pull-request-{}".format(run.get("pullRequest")) if whole(run.get("pullRequest"), 1) else "pull-request-unknown"

        def is_recurring(items):
            return len(items) >= RECURRING_AT_LEAST and len({place(r) for r in items}) >= RECURRING_PLACES
        counts = [sum(1 for items in failures[i].values() if is_recurring(items)) if (full[i] or i == 0) else None for i in range(weeks)]
        recurring["workflows"] = metric(counts, False, 1)
        for name, items in sorted(failures[0].items(), key=lambda kv: (-len(kv[1]), kv[0])):
            if not is_recurring(items):
                continue
            earlier = [len(failures[i].get(name, [])) for i in range(1, weeks) if full[i]]
            places = {place(r) for r in items}
            recurring["thisWeek"].append({
                "workflow": name, "failures": len(items),
                "pullRequests": len({p for p in places if p.startswith("pull-request-") and p != "pull-request-unknown"}),
                "unidentifiedRuns": sum(1 for r in items if place(r) == "pull-request-unknown"),
                "defaultBranch": "default-branch" in places,
                "weeklyAverage": rounded(sum(earlier) / len(earlier)) if earlier else None,
                "runs": [{"url": "{}/{}/actions/runs/{}".format(server, repo, r["runId"]), "where": r["where"],
                          "pullRequest": pull_link(r.get("pullRequest"))} for r in items[:5]]})

    # File lists of merged pull requests (not dependency updates, not from forks).
    targets = [p for p in pulls if p.get("state") == "merged" and not p.get("dependency") and not p.get("fork")
               and week_index(parse_time(p.get("mergedAt")), now) is not None]
    listed = []
    for pull in targets:
        files = pull.get("files") if isinstance(pull.get("files"), dict) else None
        paths = files.get("paths") if files and isinstance(files.get("paths"), list) else None
        if paths is not None:
            listed.append((pull, parse_time(pull["mergedAt"]),
                           sorted({clean_path(x) for x in paths if clean_path(x) and not is_shared_file(clean_path(x))})))
    # A merge without its file list, or with a list cut at 100 files, leaves the weeks that need it incomplete.
    missing = [parse_time(p["mergedAt"]) for p in targets if not isinstance(p.get("files"), dict) or p["files"].get("truncated")]
    window_start = now - WEEK * weeks
    files_reason = None
    if targets and not listed:
        files_reason = ("the budget of API calls ran out before the lists of changed files were read" if "files-budget" in incomplete
                        else "the lists of changed files could not be read")
    elif not targets:
        files_reason = "no pull request from the team was merged in the last five weeks"

    # Rework: a file changed by a pull request merged in a week that another pull request had changed in the
    # REWORK_DAYS days before that merge.
    rework_window = datetime.timedelta(days=REWORK_DAYS)
    files_n, reworked_n, rework_list = [0] * weeks, [0] * weeks, []
    complete = [False] * weeks
    for i in range(weeks):
        start, end = now - WEEK * (i + 1), now - WEEK * i
        complete[i] = start - rework_window >= window_start and not any(start - rework_window <= m <= end for m in missing)
        seen, reworked = set(), {}
        for pull, merged, paths in listed:
            if not start < merged <= end:
                continue
            for path in paths:
                seen.add(path)
                earlier = [(other, when) for other, when, other_paths in listed
                           if other["number"] != pull["number"] and merged - rework_window <= when < merged and path in other_paths]
                if earlier:
                    other, when = max(earlier, key=lambda item: item[1])
                    if path not in reworked or merged > reworked[path][1]:
                        reworked[path] = (pull, merged, other, when)
        files_n[i], reworked_n[i] = len(seen), len(reworked)
        if i == 0:
            for path, (pull, merged, other, when) in sorted(reworked.items(), key=lambda kv: (-kv[1][1].timestamp(), kv[0])):
                rework_list.append({"path": path, "pullRequest": pull_link(pull["number"]), "earlier": pull_link(other["number"]),
                                    "days": rounded((merged - when).total_seconds() / 86400.0)})
    rate = [100.0 * reworked_n[i] / files_n[i] if complete[i] and files_n[i] else None for i in range(weeks)]
    this_week_merges = [p for p in targets if week_index(parse_time(p["mergedAt"]), now) == 0]
    rework = {"available": files_reason is None, "reason": files_reason, "windowDays": REWORK_DAYS,
              "ratePercent": metric(rate, False, 0), "files": files_n[0], "reworkedFiles": reworked_n[0],
              "partial": not complete[0],
              "coverage": {"merged": len(this_week_merges), "withFiles": sum(1 for p in this_week_merges if isinstance(p.get("files"), dict))},
              "thisWeek": rework_list[:MAX_LISTED]}
    if rework["available"] and not complete[0] and rework["ratePercent"]["thisWeek"] is None and files_n[0]:
        rework["lowerBound"] = {"reworkedFiles": reworked_n[0], "files": files_n[0]}

    # Hotspots: files changed by at least HOTSPOT_AT_LEAST merged pull requests in the five weeks.
    by_file = {}
    for pull, merged, paths in listed:
        for path in paths:
            by_file.setdefault(path, []).append((pull, merged))
    hot = sorted(((path, items) for path, items in by_file.items() if len(items) >= HOTSPOT_AT_LEAST),
                 key=lambda kv: (-len(kv[1]), kv[0]))
    hotspot_files = []
    for path, items in hot[:MAX_HOTSPOTS]:
        per_week = [0] * weeks
        for _, merged in items:
            per_week[week_index(merged, now)] += 1
        m = metric(per_week, False, 1)
        hotspot_files.append({"path": path, "pullRequests": len(items), "thisWeek": per_week[0], "weeklyAverage": m["average"],
                              "direction": m["direction"],
                              "links": [pull_link(p["number"]) for p, _ in sorted(items, key=lambda it: it[1], reverse=True)[:5]]})
    hotspots = {"available": files_reason is None, "reason": files_reason, "minimumPullRequests": HOTSPOT_AT_LEAST,
                "count": len(hot) if files_reason is None else None, "files": hotspot_files, "partial": bool(missing),
                "findings": {"available": False, "reason": (
                    "EIP findings are not matched to hotspot files: the whole-repository EIP review on the default branch "
                    "saves only fingerprints (one code per finding) in its baseline (the list of findings the team has accepted), without file names, and a pull request's "
                    "review covers only the files it touched, so matching would cost one more download per pull request and "
                    "still leave most files unknown")}}

    # Knowledge concentration: the share of hotspot files where one account opened most of the pull requests.
    knowledge = {"available": False, "reason": None, "sharePercent": None, "files": None, "of": len(hot) if files_reason is None else None,
                 "ownerSharePercent": OWNER_SHARE}
    accounts = {p.get("authorKey") for p, _, _ in listed if whole(p.get("authorKey"), 1)}
    if files_reason is not None:
        knowledge["reason"] = files_reason
    elif len(hot) < KNOWLEDGE_MIN_HOTSPOTS:
        knowledge["reason"] = "fewer than {} hotspot files, too few to give a meaningful share".format(KNOWLEDGE_MIN_HOTSPOTS)
    elif len(accounts) < 2:
        knowledge["reason"] = ("every merged pull request came from one account (common when agents open pull requests from "
                               "the same account), so the share would always be 100% and say nothing")
    else:
        owned = 0
        for _, items in hot:
            keys = [p.get("authorKey") for p, _ in items if whole(p.get("authorKey"), 1)]
            top = max((keys.count(k) for k in set(keys)), default=0)
            if keys and 100.0 * top / len(items) >= OWNER_SHARE:
                owned += 1
        knowledge.update(available=True, files=owned, sharePercent=int(round(100.0 * owned / len(hot))))

    # Recurring chores: merged pull requests whose titles match once numbers are taken out.
    groups = {}
    for pull in pulls:
        if pull.get("state") != "merged" or pull.get("dependency") or pull.get("external") or pull.get("fork"):
            continue
        index = week_index(parse_time(pull.get("mergedAt")), now)
        key = chore_key(pull.get("title"))
        if index is None or not key.strip("# "):
            continue
        groups.setdefault(key, []).append((pull, index))
    chore_list = []
    for key, items in sorted(groups.items(), key=lambda kv: (-len(kv[1]), kv[0])):
        if len(items) < CHORE_AT_LEAST:
            continue
        items.sort(key=lambda it: it[0]["mergedAt"], reverse=True)
        newest = items[0][0]
        chore_list.append({"pattern": key, "example": {"number": newest["number"], "title": redact(newest.get("title")),
                                                       "url": "{}/{}/pull/{}".format(server, repo, newest["number"])},
                           "count": len(items), "thisWeek": sum(1 for _, i in items if i == 0),
                           "links": [pull_link(p["number"]) for p, _ in items[:5]]})
    chores = {"available": True, "minimumMerges": CHORE_AT_LEAST, "count": len(chore_list), "groups": chore_list[:MAX_LISTED]}
    if "closed-list-truncated" in incomplete:
        chores["partial"] = True

    security = {"available": False, "reason": (
        "not checked: the report's workflow token can only read the repository's contents, pull requests and workflow runs, "
        "and EIP adds no permission on its own"),
        "alerts": [{"kind": kind, "name": name, "needs": needs, "open": None} for kind, name, needs in SECURITY_PERMISSIONS]}

    return {"available": True, "scored": False, "pointsOff": 0, "recurringFailures": recurring, "rework": rework,
            "hotspots": hotspots, "knowledge": knowledge, "chores": chores, "security": security}


# ------------------------------------------------------------------------------------------------- recommended actions

MAX_ACTIONS = 3  # actions shown a week, highest priority first
MAX_ACTION_LINKS = 5  # links per action to pull requests, runs or an earlier report
DELIVERY_FALL_POINTS = 15  # EIP's own choice: Delivery health this many points or more below its 4-week average ...
DELIVERY_FALL_MIN_WEEKS = 2  # ... read from at least this many earlier weekly reports
DEFAULT_DOCS_URL = "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/reporting/repo-health/README.md"
DECISIONS_PAGE = "../../docs/baseline-decisions.md"  # relative to the report's own page (the --docs-url of default_report.py)


def decisions_url(docs_url=None):
    """EIP's baseline decisions page, found from the report's own page the way the rules link is, so a mirror or a
    pinned release that passes its own --docs-url links its own copy."""
    return urllib.parse.urljoin(docs_url or DEFAULT_DOCS_URL, DECISIONS_PAGE)
STUCK_SETTING = "`stuck-after-days` (the workflow setting, 5 days by default)"
# The cycle time stages, and one concrete step for each when it is the slowest.
STAGE_WORDS = {"coding": "coding (first commit to opening the pull request)",
               "pickup": "waiting for a first review (opening to the first review)",
               "review": "review (first review to approval)",
               "merge": "merge (approval to merge)"}
STAGE_STEPS = {
    "coding": "Split the work into smaller pull requests, so each one is opened sooner after its first commit.",
    "pickup": "Agree a review turnaround, for example within one working day, or a reviewer rota, so pull requests do not "
              "wait for a first review.",
    "review": "Keep pull requests small and settle open questions before review, to reduce the rounds of review.",
    "merge": "Merge each pull request as soon as it is approved, or turn on auto-merge (GitHub then merges it once its "
             "checks pass).",
}
# The recommended action rules, in EIP's own priority order (the position is the priority, 1 the highest): (code, short
# title, when it triggers, what it recommends). Fixed and documented in reporting/repo-health/README.md ("Recommended
# actions"); the codes are stable and written in the week document.
ACTION_RULES = (
    ("fix-default-branch", "Fix the failing default branch",
     "The newest completed run of at least one workflow on a push to the default branch failed",
     "Get the default branch passing again before merging more changes; a workflow that also fails again and again "
     "is named here, not in an action of its own"),
    ("decide-stuck-pull-requests", "Decide on stuck pull requests",
     "At least 1 pull request from the team, not a draft, is open longer than " + STUCK_SETTING,
     "Review, merge or close each of them"),
    ("review-waiting-pull-requests", "Review waiting pull requests",
     "At least 1 other pull request from the team has waited more than 24 hours for a review, not already counted as stuck",
     "Give each a first review or a re-review"),
    ("fix-recurring-failure", "Fix a workflow that fails again and again",
     "A workflow other than those failing on the default branch had 3 or more failures this week in at least 2 places "
     "(different pull requests or the default branch)",
     "Find and fix the cause rather than running it again"),
    ("fix-flaky-runs", "Fix flaky runs",
     "The flaky runs rule took points off: more than 2% of this week's finished runs (at least 10), and at least 2 runs, "
     "passed only after a failed attempt",
     "Find the unreliable test or step and fix it"),
    ("reduce-ci-failures", "Reduce failed CI runs",
     "A pass rate rule took points off: under 85% of default branch runs or under 60% of pull request runs passed first "
     "time (both are named when both took points)",
     "Look through the failed runs for their most common cause and fix it"),
    ("learn-from-reverts", "Learn from reverted changes",
     "At least 1 pull request that reverts (undoes) an earlier change was merged this week",
     "Find what let each reverted change through and add the test or check that would have caught it"),
    ("handle-new-findings", "Handle new EIP findings",
     "The pull requests merged this week brought at least 3 new EIP findings",
     "Fix them, or record each one the team keeps with an `/eip accept` or `/eip dismiss` comment on its pull request "
     "(the finding id is in the `Id` column of the EIP comment there); the commands work only once the repository has "
     "turned on the opt-in [baseline command workflow](../../docs/baseline-decisions.md#caller-template)"),
    ("shorten-cycle-time", "Shorten the slowest stage",
     "The median cycle time is 5 working days (120 working hours) or more, the 'needs attention' band",
     "One concrete step for the slowest stage: coding, split the work into smaller pull requests; waiting for a first "
     "review, agree a review turnaround or a reviewer rota; review, keep pull requests small and reduce review rounds; "
     "merge, merge as soon as approved or turn on auto-merge"),
    ("close-dependency-updates", "Merge or close old dependency updates",
     "At least 1 dependency update is open longer than " + STUCK_SETTING,
     "Merge or close each of them"),
    ("check-delivery-drop", "Find what lowered Delivery health",
     "Delivery health is 15 points or more below its 4-week average, read from at least 2 earlier weekly reports",
     "Compare this week's deductions with the latest earlier report"),
)
ACTION_PRIORITY = {code: index + 1 for index, (code, _, _, _) in enumerate(ACTION_RULES)}
# The section of the issue that lists everything behind an action, for "and N more in ...".
ACTION_SECTION = {"fix-default-branch": "Blockages", "decide-stuck-pull-requests": "Blockages",
                  "review-waiting-pull-requests": "Blockages", "fix-recurring-failure": "Repeated issues and hotspots",
                  "fix-flaky-runs": "Quality and stability", "reduce-ci-failures": "Quality and stability",
                  "learn-from-reverts": "Quality and stability", "handle-new-findings": "Quality and stability",
                  "shorten-cycle-time": "Delivery flow", "close-dependency-updates": "Blockages",
                  "check-delivery-drop": "the earlier reports"}
ACTION_ORDER_REASON = (
    "The order is EIP's own choice: first what blocks everyone (a failing default branch, which every new change is built "
    "on), then work waiting on people (stuck pull requests, then reviews), then unreliable builds (a workflow failing again "
    "and again, flaky runs, a low pass rate), then changes that had to be undone or add risk (reverts, new EIP findings), "
    "then speed (cycle time), then housekeeping (dependency updates), and last the overall drop in Delivery health, which "
    "the actions above usually explain.")


def ordinal(number):
    return "{}{}".format(number, {1: "st", 2: "nd", 3: "rd"}.get(number if number < 20 else number % 10, "th"))


def link_of(kind, url, number=None, workflow=None, where=None, pull=None, title=None):
    """One link of an action. Every URL is built from the server, the repository and a number, or is one of EIP's own
    documentation links; a workflow name is untrusted text; `title` is set only for a documentation link."""
    return {"kind": kind, "number": number, "url": url, "workflow": workflow, "where": where, "pullRequest": pull,
            "title": title}


def run_link(run, workflow=None):
    pull = run.get("pullRequest") or {}
    return link_of("run", run["url"], workflow=workflow if workflow is not None else run.get("workflow"),
                   where=run.get("where"), pull=pull.get("number"))


def pull_link(item):
    """A pull request by number and URL only, never by title, which can name a person."""
    return link_of("pull-request", item["url"], number=item["number"])


def places_text(item):
    places = []
    if item["pullRequests"]:
        places.append(plural(item["pullRequests"], "pull request"))
    if item["unidentifiedRuns"]:
        places.append("runs whose pull request is not known")
    if item["defaultBranch"]:
        places.append("the default branch")
    return places[0] if len(places) == 1 else ", ".join(places[:-1]) + " and " + places[-1]


def analyse_actions(doc, stored, docs_url=None):
    """At most MAX_ACTIONS recommended actions from fixed rules (ACTION_RULES) over this week's numbers: the deductions,
    the blockages, the repeated issues and the trend of Delivery health. Each action has its stable code, its priority,
    one plain sentence of what to do, why (the number that triggered it, and whether the data was only partly read),
    the trigger value and threshold, links, how many more items are behind it, and how many weeks running it was
    recommended (from the action codes stored in the earlier weekly reports). An action is recommended only when this
    week's numbers trigger it, so a problem that is gone is not repeated. Returns (actions shown, codes not shown)."""
    if not doc["limits"]["available"]:
        return [], []
    delivery = doc["scores"]["delivery"]
    taken = {d["rule"]: d for d in delivery["deductions"]}
    b, q, r, f = doc["blockages"], doc["quality"], doc["repeated"], doc["flow"]
    incomplete = set(doc["limits"]["incomplete"])
    days = plural(doc["settings"]["stuckAfterDays"], "day")
    branch = "the default branch " + b["defaultBranch"]["name"] if b["defaultBranch"]["name"] else "the default branch"
    open_partial = "At least " if "open-list-truncated" in incomplete else ""  # it starts the sentence
    found = []

    def add(code, do, why, value, threshold, unit, links, total=None):
        total = len(links) if total is None else max(total, len(links))
        found.append({"code": code, "priority": ACTION_PRIORITY[code], "do": do, "why": why,
                      "trigger": {"value": value, "threshold": threshold, "unit": unit},
                      "links": links[:MAX_ACTION_LINKS], "linksNotShown": max(0, total - min(len(links), MAX_ACTION_LINKS)),
                      "weeksRunning": 1, "earlierIssues": []})

    recurring = (r or {}).get("recurringFailures") or {}
    repeating = sorted(recurring.get("thisWeek") or [], key=lambda item: -item["failures"]) if recurring.get("available") else []
    at_least = "at least " if recurring.get("partial") or "runs-list-truncated" in incomplete else ""
    rule_words = ("a workflow counts as failing again and again at {} or more failures in at least {} places (different "
                  "pull requests or the default branch), EIP's own choice").format(RECURRING_AT_LEAST, RECURRING_PLACES)
    if "default-branch-failing" in taken:
        failing = b["defaultBranch"]["failing"]
        names = {item["workflow"] for item in failing}
        also = [item for item in repeating if item["workflow"] in names]
        repeating = [item for item in repeating if item["workflow"] not in names]
        why = ("The newest completed run of {} on a push to {} failed, which took {} points off Delivery health; every new "
               "change is built on this branch").format(
            plural(len(failing), "workflow") if failing else "at least one workflow", branch, taken["default-branch-failing"]["points"])
        for item in also:
            why += ("; the workflow \"{}\" has also failed {}{} times this week, on {}, so it fails again and again "
                    "(3 or more failures in at least 2 places, EIP's own choice)").format(
                item["workflow"], at_least, item["failures"], places_text(item))
        links = [run_link(dict(item, where="default-branch")) for item in failing]
        for item in also:
            links += [run_link(run, item["workflow"]) for run in item["runs"] if run["url"] not in {l["url"] for l in links}]
        add("fix-default-branch", "Get {} passing again before merging more changes.".format(branch),
            why + ".", len(failing) or 1, 1, "workflows", links)
    if "stuck" in taken:
        team = [s for s in b["stuck"] if not s["draft"] and not s["external"]]
        count = taken["stuck"]["count"]
        why = "{}{} from the team, not drafts, {} been open longer than {}".format(
            open_partial, plural(count, "pull request"), "has" if count == 1 else "have", days)
        if team:
            why += "; the oldest, #{}, for {} days, and {}".format(team[0]["number"], team[0]["openDays"], REASONS[team[0]["reason"]])
        add("decide-stuck-pull-requests",
            "Review, merge or close each pull request from the team that has been open longer than {}.".format(days),
            why + ".", count, 1, "pull requests", [pull_link(s) for s in team], count)
    if "waiting-for-review" in taken:
        stuck_numbers = set(b.get("_stuckNumbers") or [s["number"] for s in b["stuck"]])
        waits = [x for x in b["waitingForReview"] if x["longWait"] and not x["external"] and x["number"] not in stuck_numbers]
        count = taken["waiting-for-review"]["count"]
        why = "{}{} from the team {} waited more than 24 hours for a review, not already counted as stuck".format(
            open_partial, plural(count, "pull request"), "has" if count == 1 else "have")
        if waits:
            why += "; the longest has waited {}".format(duration(waits[0]["waitingHours"]))
        add("review-waiting-pull-requests",
            "Give a first review or a re-review to each pull request that has waited more than a day.", why + ".",
            count, 1, "pull requests", [pull_link(x) for x in waits], count)
    if repeating:
        top = repeating[0]
        others = len(repeating) - 1
        why = "The workflow \"{}\" failed {}{} times this week, on {}; {}".format(
            top["workflow"], at_least, top["failures"], places_text(top), rule_words)
        if others:
            why += "; {} more {} again and again".format(plural(others, "workflow"), "fails" if others == 1 else "fail")
        add("fix-recurring-failure",
            "Find out why the workflow \"{}\" keeps failing and fix the cause, rather than running it again.".format(top["workflow"]),
            why + ".", top["failures"], RECURRING_AT_LEAST, "failed runs", [run_link(run, top["workflow"]) for run in top["runs"]])
    if "flaky-runs" in taken:
        d = taken["flaky-runs"]
        flaky = q["flaky"] or {}
        why = ("{} of this week's finished runs ({}%) failed and then passed when run again on the same commit, over EIP's "
               "limit of {}%; a flaky run hides real failures and costs time").format(d["count"], d["percent"], FLAKY_OVER)
        if flaky.get("partial"):
            why += " (measured on the runs read: the list of runs stopped at its page limit)"
        add("fix-flaky-runs", "Find the unreliable test or step in the runs that passed only when run again, and fix it.",
            why + ".", d["percent"], FLAKY_OVER, "percent", [run_link(run) for run in flaky.get("thisWeek", [])],
            flaky.get("thisWeekCount"))
    rates = [taken[rule] for rule in ("ci-default-branch", "ci-pull-requests") if rule in taken]
    if rates:
        ci = q["ci"] or {}
        parts, links = [], []
        for rate in rates:
            default = rate["rule"] == "ci-default-branch"
            parts.append("only {}% of this week's {} on {} passed first time, under EIP's limit of {}%".format(
                rate["percent"], plural(rate["count"], "finished run"), "the default branch" if default else "pull requests",
                DEFAULT_BRANCH_UNDER if default else PULL_REQUESTS_UNDER))
            where = "default-branch" if default else "pull-request"
            runs = [run_link(run) for run in ci.get("failedThisWeek", []) if run.get("where") == where]
            links += runs[:MAX_ACTION_LINKS - len(links)]
        why = "; and ".join(parts)
        why = why[:1].upper() + why[1:]
        if ci.get("partial"):
            why += " (measured on the runs read: the list of runs stopped at its page limit)"
        first = rates[0]
        add("reduce-ci-failures", "Look through this week's failed CI runs for their most common cause and fix it.",
            why + ".", first["percent"], DEFAULT_BRANCH_UNDER if first["rule"] == "ci-default-branch" else PULL_REQUESTS_UNDER,
            "percent", links, ci.get("failedCount"))
    if "reverted" in taken:
        count = taken["reverted"]["count"]
        add("learn-from-reverts",
            "For each reverted change, find what let it through and add the test or check that would have caught it.",
            "{} merged this week; each undoes an earlier change that had to come out again.".format(
                plural(count, "revert was", "reverts were")),
            count, 1, "reverts", [pull_link(item) for item in q["reverts"]["thisWeek"]], count)
    if "new-findings" in taken:
        count = taken["new-findings"]["count"]
        findings = q["findings"]
        coverage = findings.get("coverage") or {}
        why = ("The pull requests merged this week brought {} (problems the EIP review found that were not already on the "
               "default branch), at or over EIP's limit of {} a week").format(plural(count, "new EIP finding"), NEW_FINDINGS_AT_LEAST)
        if coverage.get("withResults") is not None and coverage.get("merged") and coverage["withResults"] < coverage["merged"]:
            why += " (from {} of {} merged pull requests read)".format(coverage["withResults"], coverage["merged"])
        with_new = [item for item in findings["thisWeek"] if item.get("new")]
        add("handle-new-findings",
            "Fix the new EIP findings in this week's merged pull requests, or record each one the team keeps by commenting "
            "\"/eip accept <finding id>\" (the finding is valid) or \"/eip dismiss <finding id> <reason>\" (a false positive "
            "or an accepted risk) on its pull request, where the finding id is in the Id column of the EIP comment; the "
            "commands work only once the repository has turned on the opt-in baseline command workflow, which then opens a "
            "pull request to the baseline decisions file.",
            why + ".", count, NEW_FINDINGS_AT_LEAST, "findings",
            [link_of("doc", decisions_url(docs_url), title="how to accept or dismiss a finding (baseline decisions)"),
             link_of("doc", decisions_url(docs_url) + "#caller-template", title="how to turn on the baseline command workflow")]
            + [pull_link(item) for item in with_new], len(with_new) + 2)
    if "cycle-time-slow" in taken:
        c = f["cycleTimeHours"]
        working = f.get("_medianWorkingHours")
        stages = [(c[key]["thisWeek"], key) for key in STAGE_WORDS if c[key]["thisWeek"] is not None]
        slow = [pull_link(item) for item in f["mergedThisWeek"] if item["band"] == "needs-attention"]
        total = c["total"]["thisWeek"]
        why = ("The median cycle time from first commit to merge was {} ({} working hours, Monday to Friday in UTC), at or over "
               "the 120 working hours (5 working days) of the 'needs attention' band that Swarmia, an engineering-metrics "
               "company, publishes").format(
            "{:g} calendar days".format(round(total / 24, 1)) if total is not None else "not known",
            "{:g}".format(rounded(working)) if working is not None else "not known")
        coverage = f["detailCoverage"]
        if coverage["withDetail"] < coverage["merged"]:
            why += " (from {} of {} merged pull requests read)".format(coverage["withDetail"], coverage["merged"])
        if stages:
            longest, key = max(stages)
            do = STAGE_STEPS[key]
            why += "; its slowest stage was {}, a median of {}".format(STAGE_WORDS[key], duration(longest))
        else:
            do = "Find which stage of the cycle time takes longest and shorten it."
        add("shorten-cycle-time", do, why + ".", rounded(working) if working is not None else None, GOOD_WORKING_HOURS,
            "working hours", [link_of("doc", SWARMIA_URL, title="Swarmia's cycle time benchmarks")] + slow,
            1 + f["bandCounts"].get("needs-attention", 0))
    if "dependency-left-open" in taken:
        count = taken["dependency-left-open"]["count"]
        add("close-dependency-updates", "Merge or close each dependency update open longer than {}.".format(days),
            "{}{} (automated version bumps, for example from Dependabot or Renovate) {} been open longer than {}, which took "
            "{} points off Delivery health.".format(open_partial, plural(count, "dependency update"), "has" if count == 1 else "have",
                                                     days, taken["dependency-left-open"]["points"]),
            count, 1, "dependency updates", [pull_link(item) for item in b["dependencyLeftOpen"]], count)
    trend = delivery.get("trend") or {}
    if (delivery.get("score") is not None and trend.get("average") is not None
            and trend["averageWeeks"] >= DELIVERY_FALL_MIN_WEEKS and trend["average"] - delivery["score"] >= DELIVERY_FALL_POINTS):
        drop = int(round(trend["average"] - delivery["score"]))
        newest = next((week["issue"] for week in (doc.get("history") or {}).get("weeks", []) if week["found"]), None)
        add("check-delivery-drop",
            "Compare this week's deductions under \"How the scores are worked out\" with those in the latest earlier report "
            "to find what changed.",
            "Delivery health is {}/100, {} below its 4-week average of {} (from {} earlier weekly reports); a drop of {} or "
            "more is EIP's own threshold.".format(delivery["score"], plural(drop, "point"), value_text(trend["average"], "count"),
                                                  trend["averageWeeks"], DELIVERY_FALL_POINTS),
            drop, DELIVERY_FALL_POINTS, "points", [link_of("issue", newest["url"], number=newest["number"])] if newest else [])
    found.sort(key=lambda action: action["priority"])
    shown = found[:MAX_ACTIONS]
    for action in shown:
        for weeks_ago in range(1, AVERAGE_WEEKS + 1):
            if action["code"] not in stored.get(weeks_ago, {}).get("actions", ()):
                break
            action["weeksRunning"] += 1
            week = (doc.get("history") or {}).get("weeks", [])[weeks_ago - 1]
            action["earlierIssues"].append(dict(week["issue"]))
    return shown, [action["code"] for action in found[MAX_ACTIONS:]]


def render_actions(doc, escape, docs_url):
    """The Markdown of the recommended actions, right after the headline and the score table."""
    w = Words(True, escape)
    rules_link = "[the action rules]({}#recommended-actions)".format(docs_url)
    lines = ["## Recommended actions", ""]
    if not doc["limits"]["available"]:
        return lines + ["Not worked out this week, because the delivery data is missing: {}. The actions come only from this "
                        "week's numbers.".format(escape(doc["limits"]["reason"] or "no delivery data")), ""]
    actions = doc.get("actions") or []
    if not actions:
        return lines + ["No action stands out this week: none of {} was triggered by this week's numbers.".format(rules_link), ""]
    lines += ["At most {}, from fixed rules over this week's numbers (no AI), highest priority first. Each names the number "
              "that triggered it.".format(MAX_ACTIONS), ""]
    titles = {code: title for code, title, _, _ in ACTION_RULES}
    branch = (doc.get("blockages") or {}).get("defaultBranch", {}).get("name")

    def sentence(text):
        """Escaped text, with the default branch's name in a code span."""
        out = escape(text)
        if branch:
            out = out.replace("default branch " + escape(branch), "default branch " + w.code(branch))
        return out
    for index, action in enumerate(actions, 1):
        links = []
        for link in action["links"]:
            if link["kind"] == "run":
                where = ("the default branch" if link["where"] == "default-branch" else
                         "pull request #{}".format(link["pullRequest"]) if link["pullRequest"] else "a pull request")
                links.append("[{} run on {}]({})".format(escape(link["workflow"] or "workflow"), where, link["url"]))
            elif link["kind"] == "issue":
                links.append("[earlier report #{}]({})".format(link["number"], link["url"]))
            elif link["kind"] == "doc":
                links.append("[{}]({})".format(link["title"], link["url"]))
            else:
                links.append("[#{}]({})".format(link["number"], link["url"]))
        if action.get("linksNotShown"):
            links.append("and {} more under {}".format(action["linksNotShown"], ACTION_SECTION[action["code"]]))
        why = action["why"][:1].lower() + action["why"][1:] if not action["why"].startswith("Delivery health") else action["why"]
        text = "{}. **{}** Why: {}".format(index, sentence(action["do"]), sentence(why))
        if links:
            text += " See: {}.".format(", ".join(links))
        text += " Priority {} of {} in EIP's own order; rule: {} (`{}`).".format(
            action["priority"], len(ACTION_RULES), titles[action["code"]], action["code"])
        if action["weeksRunning"] > 1:
            text += " Recommended for the {} week running: the {} {} recommended it too.".format(
                ordinal(action["weeksRunning"]), "report" if len(action["earlierIssues"]) == 1 else "reports",
                ", ".join("[#{}]({})".format(i["number"], i["url"]) for i in action["earlierIssues"]))
        lines.append(text)
    lines.append("")
    hidden = doc.get("actionsNotShown") or []
    if hidden:
        lines += ["{} also triggered and {} not shown, to keep the list to {}: {}.".format(
            plural(len(hidden), "more rule"), "is" if len(hidden) == 1 else "are", MAX_ACTIONS,
            "; ".join("{} (`{}`)".format(titles[code], code) for code in hidden)), ""]
    lines += [ACTION_ORDER_REASON + " An action is shown only when this week's numbers trigger it, so a problem that is gone "
              "is not repeated; one that persists says for how many weeks running it was recommended, from the earlier weekly "
              "reports. Actions name no person: pull requests are linked by number only. See {} for every rule.".format(rules_link), ""]
    return lines


def cap_lists(doc, cap):
    """Keep at most `cap` entries in each pull request list of the week document, and record the cap."""
    doc["limits"]["listCap"] = cap
    if doc.get("flow"):
        doc["flow"]["mergedThisWeek"] = doc["flow"]["mergedThisWeek"][:cap]
    if doc.get("blockages"):
        b = doc["blockages"]
        for key in ("stuck", "waitingForReview", "dependencyLeftOpen"):
            b[key] = b[key][:cap]
        b["defaultBranch"]["failing"] = b["defaultBranch"]["failing"][:cap]
    q = doc.get("quality")
    if q:
        if q["ci"]:
            q["ci"]["failedThisWeek"] = q["ci"]["failedThisWeek"][:cap]
        if q["flaky"]:
            for key in ("thisWeek", "byWorkflow", "restartedThisWeek"):
                q["flaky"][key] = q["flaky"][key][:cap]
        q["reverts"]["thisWeek"] = q["reverts"]["thisWeek"][:cap]
        q["findings"]["thisWeek"] = q["findings"]["thisWeek"][:cap]
    r = doc.get("repeated")
    if r:
        r["recurringFailures"]["thisWeek"] = r["recurringFailures"]["thisWeek"][:cap]
        r["rework"]["thisWeek"] = r["rework"]["thisWeek"][:cap]
        r["hotspots"]["files"] = r["hotspots"]["files"][:cap]
        r["chores"]["groups"] = r["chores"]["groups"][:cap]
    return doc


# ------------------------------------------------------------------------------------------------- render

def duration(value):
    """Hours as plain words: minutes under an hour, hours under two days, days after that."""
    if value is None:
        return "no data"
    if value < 1:
        minutes = max(1, int(round(value * 60)))
        return "1 minute" if minutes == 1 else "{} minutes".format(minutes)
    if value < 48:
        number = round(value, 1) if value < 10 else int(round(value))
        return "1 hour" if number == 1 else "{:g} hours".format(number)
    return "{:g} days".format(round(value / 24, 1))


def plural(count, one, many=None):
    return "{} {}".format(count, one if count == 1 else (many or one + "s"))


class Words:
    """Markdown or plain text for the parts of a sentence that differ between the issue and the JSON."""

    def __init__(self, markdown, escape=None):
        self.markdown = markdown
        self.escape = escape or (lambda text: text)

    def pull(self, item):
        title = item.get("title") or "untitled"
        quote = "'" if '"' in title else '"'  # a title with double quotes, such as a revert, is set in single quotes
        if self.markdown:
            return '[#{}]({}) {q}{}{q}'.format(item["number"], item["url"], self.escape(title), q=quote)
        return '#{} {q}{}{q}'.format(item["number"], title, q=quote)

    def link(self, text, url):
        return "[{}]({})".format(text, url) if self.markdown else text

    def code(self, text):
        return "`{}`".format(text.replace("`", "'")) if self.markdown else text


def quality_clause(deductions):
    """"; quality and stability took N points off: ..." when the quality rules took points off, else ""."""
    parts, total = [], 0
    for d in deductions:
        if d["rule"] not in QUALITY_RULES:
            continue
        total += d["points"]
        if d["rule"] == "ci-default-branch":
            parts.append("CI passed first time in {}% of default branch runs".format(d["percent"]))
        elif d["rule"] == "ci-pull-requests":
            parts.append("CI passed first time in {}% of pull request runs".format(d["percent"]))
        elif d["rule"] == "flaky-runs":
            parts.append("{}% of CI runs passed only after a failed attempt".format(d["percent"]))
        elif d["rule"] == "reverted":
            parts.append("{} merged".format(plural(d["count"], "revert")))
        else:
            parts.append(plural(d["count"], "new EIP finding"))
    if not parts:
        return ""
    return "; quality and stability took {} off: {}".format(
        plural(total, "point"), parts[0] if len(parts) == 1 else ", ".join(parts[:-1]) + " and " + parts[-1])


def headline(doc, markdown, escape=None):
    """Three sentences, built from fixed rules: delivery, blockages, hygiene."""
    w = Words(markdown, escape)
    delivery = doc["scores"]["delivery"] or {}
    flow, blockages, hygiene = doc.get("flow"), doc.get("blockages"), doc["hygiene"]
    if delivery.get("score") is None:
        first = "Delivery health could not be measured this week: {}.".format(doc["limits"]["reason"] or "no delivery data")
    else:
        merged = flow["merged"]
        count = int(merged["thisWeek"] or 0)
        trend = ""
        if merged["average"] is not None:
            trend = " (the 4-week average is {} a week, so this is {})".format(
                value_text(merged["average"], "count"), {"up": "up", "down": "down", "steady": "about the same", "none": "not comparable"}[merged["direction"]])
        if count:
            cycle = flow["cycleTimeHours"]["total"]["thisWeek"]
            first = ("Delivery health is {}/100 ({}): {} merged in the last 7 days{}, and the median cycle time from first "
                     "commit to merge was {}, which is '{}' in the cycle time bands that {} (an engineering-metrics company) "
                     "publishes.").format(
                delivery["score"], delivery["light"], plural(count, "pull request"), trend, duration(cycle),
                BAND_WORDS[flow["cycleTimeBand"]], w.link("Swarmia", SWARMIA_URL))
        else:
            first = "Delivery health is {}/100 ({}): no pull request was merged in the last 7 days{}.".format(
                delivery["score"], delivery["light"], trend)
        first = first.replace(" ({}): ".format(delivery["light"]), " ({}): ".format(score_trend(delivery)), 1)
        clause = quality_clause(delivery.get("deductions") or [])
        if clause:  # one sentence still: the clause replaces the full stop
            first = first[:-1] + clause + "."
    if blockages is None:
        second = "Blockages could not be checked, because the delivery data is missing."
    else:
        parts = []
        stuck = blockages["stuck"]
        if blockages["stuckCount"] and stuck:
            oldest = next((s for s in stuck if not s["draft"]), stuck[0])
            label = "the oldest that is not a draft" if not oldest["draft"] and any(s["draft"] for s in stuck) else "the oldest"
            parts.append("{} open longer than {} ({}, {}, for {} days: {})".format(
                plural(blockages["stuckCount"], "pull request"), plural(doc["settings"]["stuckAfterDays"], "day"), label,
                w.pull(oldest), oldest["openDays"], REASONS[oldest["reason"]]))
        elif blockages["stuckCount"]:
            parts.append("{} open longer than {}".format(
                plural(blockages["stuckCount"], "pull request"), plural(doc["settings"]["stuckAfterDays"], "day")))
        if blockages["waitingLongCount"]:
            parts.append("{} more waiting more than a day for a review".format(plural(blockages["waitingLongCount"], "pull request")))
        branch = blockages["defaultBranch"]
        if branch["state"] == "failing":
            parts.append("the default branch {} failing".format(w.code(branch["name"] or "?")))
        if blockages["dependencyLeftOpenCount"]:
            parts.append("{} left open".format(plural(blockages["dependencyLeftOpenCount"], "dependency update")))
        if parts:
            joined = parts[0] if len(parts) == 1 else ", ".join(parts[:-1]) + " and " + parts[-1]
            second = "Blocked: " + joined + "."
        else:
            branch_words = {"passing": "is passing", "unknown": "has no completed workflow run to judge"}[branch["state"]]
            second = ("Nothing is blocked: no pull request has been open longer than {}, none waits more than a day for a "
                      "review, and the default branch {} {}.").format(
                plural(doc["settings"]["stuckAfterDays"], "day"), w.code(branch["name"] or "?"), branch_words)
    marked = hygiene.get("notApplicable") or []
    names = [NOT_APPLICABLE_NAMES.get(n["id"], n["id"]) for n in marked]
    joined = names[0] if len(names) == 1 else ", ".join(names[:-1]) + " and " + names[-1] if names else ""
    if all(n["reason"] == "private-repository" for n in marked):
        why = "the repository is private"
    else:
        why = "the team marked {} not applicable in the workflow's {} setting".format(
            "it" if len(marked) == 1 else "them", w.code("not-applicable"))
    extra = "; {} {} not applicable, because {}".format(joined, "is" if len(marked) == 1 else "are", why) if marked else ""
    if hygiene["score"] is None and marked and not hygiene["checks"] and not hygiene.get("skipped"):
        third = ("Repo hygiene is not scored this week: the team marked every file check not applicable in the workflow's {} "
                 "setting.").format(w.code("not-applicable"))
    elif hygiene["score"] is None and marked:
        third = "Repo hygiene is not scored this week: no file check applies{}{}.".format(extra, skipped_words(hygiene.get("skipped")))
    elif hygiene["score"] is None:
        third = "Repo hygiene could not be scored: no file check could run."
    elif not hygiene["failing"]:
        third = "Repo hygiene is {}/100 ({}): all {} file checks pass{}.".format(
            hygiene["score"], score_trend(doc["scores"]["hygiene"]), hygiene["checks"], extra)
    else:
        weakest = hygiene["weakest"]
        third = ("Repo hygiene is {}/100 ({}): {} of {} file checks fail, most in {} ({}/100){}; the folded Repo hygiene "
                 "section at the end lists them.").format(
            hygiene["score"], score_trend(doc["scores"]["hygiene"]), hygiene["failing"], hygiene["checks"], weakest["name"],
            weakest["score"], extra)
    return [first, second, third]


def skipped_words(count):
    """The checks that could not run, when nothing applies: in practice only the pinned actions check, skipped when the
    repository has no workflows."""
    if not count:
        return ""
    return ", and the pinned actions check could not run" if count == 1 else ", and {} checks could not run".format(count)


def score_trend(score):
    """The traffic light, and how the score compares with its 4-week average when earlier weekly reports were found,
    for example "amber, down from its 4-week average of 80"."""
    name = light(score.get("score"))
    trend = score.get("trend") or {}
    if trend.get("average") is None or score.get("score") is None:
        return name
    average = value_text(trend["average"], "count")
    if trend["direction"] == "steady":
        return "{}, about the same as its 4-week average of {}".format(name, average)
    return "{}, {} from its 4-week average of {}".format(name, trend["direction"], average)


def light_text(score):
    name = light(score)
    if score is None:
        return LIGHT_MARK[None] + " not available"
    return "{} {}/100 ({})".format(LIGHT_MARK[name], score, name)


def arrow(m, unit="count"):
    words = {"up": "\u2191 up", "down": "\u2193 down", "steady": "\u2192 steady", "none": "no comparison"}[m["direction"]]
    if m["better"] is True:
        words += " (better)"
    elif m["better"] is False:
        words += " (worse)"
    return words


def value_text(value, kind):
    if value is None:
        return "no data"
    if kind == "hours":
        return duration(value)
    if kind == "percent":
        return "{}%".format(int(round(value)))
    if kind == "percent1":
        return "{:g}%".format(round(value, 1))
    if kind == "lines":
        return "{} lines".format(int(round(value)))
    return "{:g}".format(value)


def average_text(m, kind):
    if m["average"] is None:
        return "no data"
    text = value_text(m["average"], kind)
    stored = m.get("storedWeeks") or 0
    if m["averageWeeks"] == AVERAGE_WEEKS:
        return text if not stored else "{} ({} from earlier weekly reports)".format(text, plural(stored, "week"))
    if not stored:
        return "{} ({} of 4 weeks had data)".format(text, m["averageWeeks"])
    return "{} ({} of 4 weeks had data, {} from earlier weekly reports)".format(text, m["averageWeeks"], stored)


def cell(text):
    return str(text).replace("|", "\\|").replace("\n", " ")


def render_sections(doc, escape, docs_url):
    """The Markdown of the headline, delivery flow, blockages, quality and stability, and score rules, in that order."""
    w = Words(True, escape)
    delivery = doc["scores"]["delivery"] or {}
    trends = {name: doc["scores"][name].get("trend") or metric([None] * (AVERAGE_WEEKS + 1), True, 0)
              for name in ("delivery", "hygiene")}
    lines = ["## Headline", "", " ".join(headline(doc, markdown=True, escape=escape)), "",
             "| Score | This week | 4-week average | Direction | What it measures |", "| --- | --- | --- | --- | --- |",
             "| Delivery health | {} | {} | {} | How smoothly work moves from first commit to merge, how much is stuck, and how "
             "stable the builds and changes are. It starts at 100 and loses points by the fixed rules under \"How the scores are "
             "worked out\" below. |".format(light_text(delivery.get("score")), score_average(trends["delivery"]), arrow(trends["delivery"])),
             "| Repo hygiene | {} | {} | {} | Whether the repository has its basic files and safe settings: the share of file "
             "checks that pass, averaged over the categories in the folded Repo hygiene section at the end. Checks marked not "
             "applicable are left out. |".format(
                 light_text(doc["hygiene"]["score"]),
                 score_average(trends["hygiene"], (doc.get("history") or {}).get("hygieneDifferentSetupWeeks", 0)),
                 arrow(trends["hygiene"])),
             "", "Traffic lights: green is 80 or more, amber 50 to 79, red under 50.", ""]
    lines += render_history(doc, w, escape, docs_url)
    lines += render_actions(doc, escape, docs_url)
    flow, blockages = doc.get("flow"), doc.get("blockages")
    window = doc["window"]
    lines += ["## Delivery flow", ""]
    if flow is None:
        lines += ["Not available this week: {}.".format(doc["limits"]["reason"]), ""]
    else:
        lines += [
            "This covers the 7 days from {} to {} (UTC). The 4-week average is the mean of the four 7-day periods before that. "
            "A pull request (PR) is a proposed change; cycle time runs from its first commit (or from its opening, when no commit "
            "time is known) to its merge. Dependency updates (pull requests from Dependabot or Renovate, or labelled "
            "`dependencies`) are counted on their own row and left out of the times and sizes.".format(
                window["start"].replace("T", " ")[:16], window["end"].replace("T", " ")[:16]), "",
            "| Measure | This week | 4-week average | Direction | What it means |", "| --- | --- | --- | --- | --- |"]
        c = flow["cycleTimeHours"]
        rows = [
            ("Pull requests merged", flow["merged"], "count", "Changes that reached their target branch. More is better when they stay small."),
            ("Dependency updates merged", flow["dependencyMerged"], "count", "Automated version bumps merged; kept apart so they do not flatter the numbers above."),
            ("Cycle time (median)", c["total"], "hours",
             "Half of the merged pull requests took less than this from first commit to merge. Bands published by "
             "[Swarmia]({}), an engineering-metrics company: great under 24 hours, good under 5 working days (Monday to Friday, "
             "UTC), otherwise needs attention. This week: **{}**.".format(SWARMIA_URL, BAND_WORDS[flow["cycleTimeBand"]])),
            ("\u2003Coding", c["coding"], "hours", "First commit to opening the pull request, or to leaving draft when it was opened as a draft."),
            ("\u2003Waiting for a first review", c["pickup"], "hours", "Opening (or leaving draft) to the first review."),
            ("\u2003Review", c["review"], "hours", "First review to approval, or to the last review when nobody approved."),
            ("\u2003Merge", c["merge"], "hours", "Approval (or the last review, or the opening when nobody reviewed) to merge."),
            ("Merged without any review", flow["mergedWithoutReviewPercent"], "unreviewed",
             "Share of the merged pull requests that had no review at all (see the review rule below). Lower is better."),
            ("Size (median lines changed)", flow["sizeLines"], "lines", "Lines added plus lines removed. Smaller pull requests are reviewed faster and break less."),
            ("Small pull requests", flow["smallSharePercent"], "percent",
             "Share under {} lines changed. A common guideline: reviews of larger changes catch fewer problems.".format(SMALL_LINES)),
        ]
        for name, m, kind, meaning in rows:
            this = value_text(m["thisWeek"], "percent" if kind == "unreviewed" else kind)
            if kind == "unreviewed" and m["thisWeek"] is not None:
                count = flow["mergedWithoutReviewCount"]
                this += " ({} of {})".format(count["thisWeek"], count["of"])
            kind = "percent" if kind == "unreviewed" else kind
            lines.append("| {} | {} | {} | {} | {} |".format(name, this, average_text(m, kind), arrow(m), meaning))
        bands = flow["bandCounts"]
        lines += ["", "Each stage is its own median, so the stages do not add up to the total. Cycle time bands this week: "
                  "{} great, {} good, {} needs attention.".format(bands["great"], bands["good"], bands["needs-attention"])]
        coverage = flow["detailCoverage"]
        if coverage["withDetail"] < coverage["merged"]:
            lines.append("Stages, size and review were read for {} of the {} pull requests merged this week; the API call budget ran out "
                         "before the rest.".format(coverage["withDetail"], coverage["merged"]))
        lines += ["",
                  "**Review rule.** A review counts when it is a formal GitHub approval or request for changes, a formal comment "
                  "review by someone other than the author and not a bot, or any comment or review whose first line starts with a "
                  "verdict such as `READY`, `APPROVED`, `CHANGES NEEDED` or `NOT READY` followed by the end of the line or by "
                  "punctuation (reviewer agents often comment instead of reviewing, sometimes from the author's own account). "
                  "\"Ready for review\" does not count. An approving verdict counts as an approval. The `review-verdict-pattern` "
                  "setting changes the pattern; see [the review rule]({}#review-rule).".format(docs_url), ""]
        if flow["mergedThisWeek"]:
            lines += ["<details><summary>Pull requests merged this week</summary>", "",
                      "| Pull request | Cycle time | Band | Lines changed | Reviewed |", "| --- | --- | --- | --- | --- |"]
            for item in flow["mergedThisWeek"]:
                reviewed = {True: "yes", False: "no", None: "not read"}[item["reviewed"]]
                lines.append("| {} | {} | {} | {} | {} |".format(w.pull(item), duration(item["cycleHours"]), BAND_WORDS[item["band"]],
                                                              "not read" if item["lines"] is None else item["lines"], reviewed))
            lines += ["", "</details>", ""]
    lines += ["## Blockages", ""]
    if blockages is None:
        lines += ["Not available this week: {}.".format(doc["limits"]["reason"]), ""]
    else:
        branch = blockages["defaultBranch"]
        name = w.code(branch["name"] or "?")
        if branch["state"] == "failing":
            links = ", ".join("[{}]({})".format(escape(f["workflow"] or "workflow"), f["url"]) for f in branch["failing"])
            lines.append("**Default branch {}:** {} failing. The newest completed run of these workflows on it failed: {}.".format(
                name, LIGHT_MARK["red"], links or "the list is left out to keep the issue under GitHub's size limit"))
        elif branch["state"] == "passing":
            lines.append("**Default branch {}:** {} passing. The newest completed run of every workflow that runs on a push to it passed.".format(name, LIGHT_MARK["green"]))
        else:
            lines.append("**Default branch {}:** {} unknown. No completed workflow run on a push to it was found.".format(name, LIGHT_MARK[None]))
        days = doc["settings"]["stuckAfterDays"]
        lines += ["", "### Stuck: open longer than {}".format(plural(days, "day")), ""]
        if blockages["stuck"]:
            lines += ["| Pull request | Open for | Why it is stuck |", "| --- | --- | --- |"]
            lines += ["| {} | {} days | {} |".format(w.pull(s), s["openDays"], reason_words(s)) for s in blockages["stuck"]]
            if blockages["stuckCount"] > len(blockages["stuck"]):
                lines.append("| and {} more | | |".format(blockages["stuckCount"] - len(blockages["stuck"])))
        elif blockages["stuckCount"]:
            lines.append("{} stuck; the list is left out to keep the issue under GitHub's size limit.".format(
                plural(blockages["stuckCount"], "pull request")))
        else:
            lines.append("None.")
        lines += ["", "### Waiting for review", ""]
        if blockages["waitingForReview"]:
            lines += ["| Pull request | Waiting for | What it waits for |", "| --- | --- | --- |"]
            lines += ["| {} | {}{} | {} |".format(w.pull(x), duration(x["waitingHours"]), " (over a day)" if x["longWait"] else "",
                                                 reason_words(x)) for x in blockages["waitingForReview"]]
            if blockages["waitingCount"] > len(blockages["waitingForReview"]):
                lines.append("| and {} more | | |".format(blockages["waitingCount"] - len(blockages["waitingForReview"])))
        elif blockages["waitingCount"]:
            lines.append("{} waiting; the list is left out to keep the issue under GitHub's size limit.".format(
                plural(blockages["waitingCount"], "pull request")))
        else:
            lines.append("None.")
        lines += ["", "### Dependency updates left open longer than {}".format(plural(days, "day")), ""]
        if blockages["dependencyLeftOpen"]:
            lines += ["| Pull request | Open for |", "| --- | --- |"]
            lines += ["| {} | {} days |".format(w.pull(d), d["openDays"]) for d in blockages["dependencyLeftOpen"]]
            if blockages["dependencyLeftOpenCount"] > len(blockages["dependencyLeftOpen"]):
                lines.append("| and {} more | |".format(blockages["dependencyLeftOpenCount"] - len(blockages["dependencyLeftOpen"])))
        elif blockages["dependencyLeftOpenCount"]:
            lines.append("{} left open; the list is left out to keep the issue under GitHub's size limit.".format(
                plural(blockages["dependencyLeftOpenCount"], "dependency update")))
        else:
            lines.append("None.")
        lines.append("")
    lines += render_quality(doc, w, escape, docs_url)
    lines += render_repeated(doc, w, escape, docs_url)
    lines += ["## How the scores are worked out", ""]
    if delivery.get("score") is not None:
        if delivery["deductions"]:
            lines.append("Delivery health this week: 100 \u2212 {} = {}/100.".format(
                sum(d["points"] for d in delivery["deductions"]), delivery["score"]))
            lines += [""] + ["- {}".format(d["explanation"]) for d in delivery["deductions"]]
        else:
            lines.append("Delivery health this week: 100, with nothing taken off.")
        lines.append("")
    lines += ["<details><summary>Delivery health rules</summary>", "", "| Rule | Points off |", "| --- | --- |"]
    days = doc["settings"]["stuckAfterDays"]
    lines += ["| {} | {} |".format(cell(rule_text(rule, days)), "{} each, at most {}".format(points, RULE_CAPS[rule])
                                   if rule in RULE_CAPS else points) for rule, (points, _) in RULES.items()]
    lines += ["", "Where the quality thresholds come from:", ""]
    lines += ["- {}: {}".format(QUALITY_LABELS[rule], QUALITY_SOURCES[rule]) for rule in QUALITY_RULES]
    lines += ["", "Repo hygiene is the mean of the category scores of the file checks; each category score is the share of its "
              "checks that pass, counting only the checks that apply. See [how the scores are worked out]({}#how-the-scores-are-worked-out).".format(docs_url), "",
              "</details>", ""]
    if doc["limits"]["incomplete"]:
        lines += ["**Limits this week:** " + "; ".join(INCOMPLETE[code] for code in doc["limits"]["incomplete"]) + ".", ""]
    return "\n".join(lines)


def score_average(m, left_out=None):
    """The 4-week average cell of a score. `left_out` is given for Repo hygiene only: the earlier weeks left out because
    they were scored over a different set of checks (history.hygieneDifferentSetupWeeks)."""
    if left_out is None:
        if m["average"] is None:
            return "no earlier weekly report"
        text = "{}/100".format(value_text(m["average"], "count"))
        return text if m["averageWeeks"] == AVERAGE_WEEKS else "{} ({} of 4 earlier weekly reports found)".format(text, m["averageWeeks"])
    if m["average"] is None:
        if left_out:
            return "no earlier week scored over the same checks ({} left out; see the note below)".format(left_out)
        return "no earlier weekly report"
    return "{}/100 ({} of 4 earlier weeks scored over the same checks)".format(value_text(m["average"], "count"), m["averageWeeks"])


def render_history(doc, w, escape, docs_url):
    """The note under the score table: where the 4-week averages of the scores come from, and which weeks were found."""
    h = doc.get("history") or {}
    about = ("The 4-week averages of the two scores, and the earlier weeks that today's data from GitHub cannot show for some "
             "measures below, come from the numbers this report stored in its own earlier weekly issues (the hidden block "
             "of numbers at the end of each issue). Only issues that `github-actions[bot]` (the account the workflow posts "
             "as) opened with the {} label are read, and only their numbers, each checked; see [weekly trends]({}#weekly-trends).").format(
                 w.code(h.get("label") or DEFAULT_LABEL), docs_url)
    if not h.get("available"):
        return [about + " Not available this week: {}.".format(escape(h.get("reason") or "the earlier weekly reports were not read")), ""]
    found = []
    missing = ("no report in the newest {} issues with the label".format(HISTORY_PAGE) if h["listed"] >= HISTORY_PAGE
               else "no report found")
    for week in h["weeks"]:
        ago = "1 week ago" if week["weeksAgo"] == 1 else "{} weeks ago".format(week["weeksAgo"])
        found.append("{}: {}".format(ago, w.link("#{}".format(week["issue"]["number"]), week["issue"]["url"])
                                     if week["found"] else missing))
    text = about + " Earlier weeks: " + "; ".join(found) + "."
    if h["skipped"]:
        text += " Of the {} listed, {} not used: {}.".format(
            plural(h["listed"], "issue"), "it was" if sum(h["skipped"].values()) == 1 else "these were",
            "; ".join("{} {}".format(count, HISTORY_SKIPS[code]) for code, count in sorted(h["skipped"].items())))
    if h.get("hygieneDifferentSetupWeeks"):
        text += (" The Repo hygiene average leaves out {} scored with a different set of checks marked not applicable, "
                 "so it compares like with like.").format(plural(h["hygieneDifferentSetupWeeks"], "earlier week"))
    return [text, ""]


def render_quality(doc, w, escape, docs_url):
    """The Markdown lines of the quality and stability section."""
    lines = ["## Quality and stability", ""]
    q = doc.get("quality")
    if q is None:
        return lines + ["Not available this week: {}.".format(doc["limits"]["reason"]), ""]
    lines += ["How often the automatic build and test runs (CI, continuous integration: GitHub Actions workflows) pass, how "
              "often a change has to be undone, and how many new problems the EIP (Engineering Intelligence Platform) code "
              "review finds in the changes merged. The 7 days and the 4-week average are the same as above.", "",
              "| Measure | This week | 4-week average | Direction | What it means |", "| --- | --- | --- | --- | --- |"]
    ci, flaky, reverts, findings = q["ci"], q["flaky"], q["reverts"], q["findings"]
    na = "not available"

    def weekly(m):
        text = average_text(m, "count")
        return text if m["average"] is None else text.replace(value_text(m["average"], "count"),
                                                              value_text(m["average"], "count") + " a week", 1)
    if ci:
        for key, name, meaning in (
                ("defaultBranch", "CI passed first time: default branch",
                 "Share of the finished runs on a push to the default branch that passed on their first attempt. Cancelled "
                 "and skipped runs are left out; a run stopped and started again counts as passing. Higher is better."),
                ("pullRequests", "CI passed first time: pull requests",
                 "The same for runs on pull requests from the repository's own branches (runs from forks are left out). "
                 "Some failures here are expected, because CI catches problems before they are merged; a low share means "
                 "repeated fix-and-retry loops.")):
            m = ci[key]
            this = value_text(m["thisWeek"], "percent")
            if m["thisWeek"] is not None:
                this += " ({} of {})".format(m["passedFirstTime"], plural(m["runs"], "run"))
            lines.append("| {} | {} | {} | {} | {} |".format(name, this, average_text(m, "percent"), arrow(m), meaning))
        m = flaky["ratePercent"]
        this = value_text(m["thisWeek"], "percent1")
        if m["thisWeek"] is not None:
            this += " ({} of {})".format(flaky["thisWeekCount"], plural(flaky["finishedThisWeek"], "run"))
        lines.append("| Flaky runs (passed only after a failed attempt) | {} | {} | {} | Share of the finished runs that "
                     "failed and then passed when run again on the same commit. The code did not change, so the "
                     "failure came from something unreliable: a flaky test, a time-out or a service that was down. Lower is "
                     "better. |".format(this, average_text(m, "percent1"), arrow(m)))
    else:
        lines.append("| CI passed first time | {} | | | The workflow runs could not be read this week; see the limits below. |".format(na))
    m = reverts["count"]
    lines.append("| Reverts merged | {} | {} | {} | Pull requests whose title starts with \"Revert\" (GitHub's Revert button "
                 "names them so): a merged change that had to be undone. Dependency updates are left out. Lower is better. |".format(
                     value_text(m["thisWeek"], "count"), weekly(m), arrow(m)))
    meaning = ("Problems that the EIP code review found in the pull requests merged this week and that were not already on "
               "the default branch (its baseline: the findings recorded there). Lower is better.")
    m = findings["new"]
    if findings["available"]:
        lines.append("| New EIP findings | {} | {} | {} | {} |".format(value_text(m["thisWeek"], "count"), weekly(m), arrow(m), meaning))
    else:
        lines.append("| New EIP findings | {} | | | {} |".format(na, meaning))
    fixed = q.get("findingsFixed") or {}
    meaning = ("Findings that were in the default branch's baseline at the start of the week and are gone from it at the end. "
               "The baseline lists every finding of a whole-repository EIP review, by fingerprint (a code made from the "
               "finding's rule, file and message). Moving or renaming a file, or a change to a finding's message, counts "
               "that finding once as fixed and once as added. Higher is better.")
    m = fixed.get("fixed")
    if fixed.get("available"):
        building = m["average"] is None  # earlier weeks come only from the stored weekly reports
        lines.append("| EIP findings fixed on the default branch | {} | {} | {} | {} |".format(
            value_text(m["thisWeek"], "count"), "builds up from the weekly reports" if building else weekly(m),
            "none yet" if building else arrow(m), meaning))
    else:
        lines.append("| EIP findings fixed on the default branch | {} | | | {} |".format(na, meaning))
    lines.append("")
    notes = []
    if ci:
        since = [("pull requests", ci["readFrom"]["pullRequests"]), ("the default branch", ci["readFrom"]["defaultBranch"])]
        if any(at for _, at in since):
            notes.append("**Only the newest runs were read** ({}): GitHub returns at most 1,000 runs for one list, and the report "
                         "reads at most 1,000 pull request runs and 300 default branch runs. A week that was only partly read "
                         "has its shares measured on the runs read; earlier weeks have no CI numbers.{}".format(
                             "; ".join("{} from {} UTC".format(name, at.replace("T", " ")[:16]) for name, at in since if at),
                             " This week was only partly read, so this week's counts are at least the numbers shown."
                             if ci["partial"] else ""))
        if ci["forkRunsLeftOut"]:
            notes.append("{} on pull requests from forks {} left out: a fork's workflow can be changed by whoever opened the "
                         "pull request.".format(plural(ci["forkRunsLeftOut"], "run"), "was" if ci["forkRunsLeftOut"] == 1 else "were"))
        if flaky["restartedCount"]:
            notes.append("{} stopped (cancelled) and started again, then passed; {} as passing and {} no points.".format(
                plural(flaky["restartedCount"], "run was", "runs were"), "it counts" if flaky["restartedCount"] == 1 else "they count",
                "takes" if flaky["restartedCount"] == 1 else "take"))
        if flaky["uncheckedCount"]:
            notes.append("{} passed on a later attempt but {} not checked (the report checks at most {} earlier attempts), so "
                         "{} left out of the shares.".format(plural(flaky["uncheckedCount"], "run"),
                                                             "was" if flaky["uncheckedCount"] == 1 else "were", MAX_ATTEMPT_CHECKS,
                                                             "it is" if flaky["uncheckedCount"] == 1 else "they are"))
    if not findings["available"]:
        notes.append("**EIP findings:** not available: {}.".format(findings["reason"]))
    else:
        coverage = findings["coverage"]
        notes.append("New EIP findings come from the EIP review result (the `{}` artefact, a file the review run saves) of the last "
                     "commit of {} of the {} pull requests merged this week. A review result without a baseline cannot tell "
                     "new findings from old ones and is left out ({} this week).".format(
                         findings["artifact"], coverage["withResults"], coverage["merged"], coverage["noBaseline"]))
    if fixed.get("available"):
        start, end = fixed["start"], fixed["end"]
        if fixed["sameBaseline"]:
            notes.append("**EIP findings fixed** compare the default branch's baseline (the `{}` artefact) at the start and the end "
                         "of the week. No push to the default branch published a new one this week, so the newest, from {} UTC "
                         "({}, {}), is both and nothing changed.".format(
                             fixed["artifact"], start["at"].replace("T", " ")[:16], w.link("its run", start["run"]["url"]),
                             plural(start["count"], "finding")))
        else:
            notes.append("**EIP findings fixed** compare the default branch's baseline (the `{}` artefact, which the EIP review "
                         "saves on each push to the default branch) from before the week started, {} UTC ({}, {}), with the "
                         "newest, {} UTC ({}, {}): {} gone and {} added. {}. Information only: it takes no points.".format(
                             fixed["artifact"], start["at"].replace("T", " ")[:16], w.link("its run", start["run"]["url"]),
                             plural(start["count"], "finding"), end["at"].replace("T", " ")[:16],
                             w.link("its run", end["run"]["url"]), plural(end["count"], "finding"), fixed["fixed"]["thisWeek"],
                             fixed["added"], CAVEAT))
    else:
        notes.append("**EIP findings fixed on the default branch:** not available: {}. A pull request's own review cannot "
                     "count them: it checks only the files it touched.".format(fixed.get("reason") or "not collected"))
    points = q["pointsOff"]
    notes.append("This section took {} off Delivery health, by the quality rules under \"How the scores are worked out\" "
                 "below.".format(plural(points, "point")) if points else "This section took no points off Delivery health.")
    notes.append("See [quality and stability]({}#quality-and-stability) for how each number is counted. Files changed again "
                 "soon after a merge (rework) are under \"Repeated issues and hotspots\" below.".format(docs_url))
    for note in notes:
        lines += [note, ""]

    def where(item):
        link = item["pullRequest"]
        return "pull request " + w.link("#{}".format(link["number"]), link["url"]) if link else WHERE_WORDS[item["where"]]

    def run_table(summary, items, count, attempt=True):
        out = ["<details><summary>{}</summary>".format(summary), "",
               "| Workflow | Run | {}Where |".format("Attempt that passed | " if attempt else ""),
               "| --- | --- | {}--- |".format("--- | " if attempt else "")]
        out += ["| {} | [open the run]({}) | {}{} |".format(escape(r["workflow"]), r["url"],
                                                          "attempt {} | ".format(r["attempt"]) if attempt else "", where(r))
                for r in items]
        if count > len(items):
            out.append("| and {} more | |{} |".format(count - len(items), " |" if attempt else ""))
        return out + ["", "</details>", ""]
    if flaky and flaky["thisWeek"]:
        top = ", ".join("{} ({})".format(escape(b["workflow"]), b["count"]) for b in flaky["byWorkflow"][:3])
        lines += run_table("Flaky runs this week ({}; most in: {})".format(flaky["thisWeekCount"], top),
                           flaky["thisWeek"], flaky["thisWeekCount"])
    if flaky and flaky["restartedThisWeek"]:
        lines += run_table("Runs stopped and started again this week ({}, no points)".format(flaky["restartedCount"]),
                           flaky["restartedThisWeek"], flaky["restartedCount"])
    if ci and ci["failedThisWeek"]:
        lines += run_table("Runs that failed this week ({})".format(ci["failedCount"]), ci["failedThisWeek"], ci["failedCount"],
                           attempt=False)
    if reverts["thisWeek"]:
        lines += ["<details><summary>Reverts merged this week ({})</summary>".format(reverts["thisWeekCount"]), ""]
        lines += ["- {}".format(w.pull(r)) for r in reverts["thisWeek"]]
        lines += ["", "</details>", ""]
    if findings["thisWeek"]:
        lines += ["<details><summary>New EIP findings per pull request merged this week</summary>", "",
                  "| Pull request | New findings |", "| --- | --- |"]
        lines += ["| {} | {} |".format(w.pull(f), f["new"]) for f in findings["thisWeek"]]
        lines += ["", "</details>", ""]
    return lines


def render_repeated(doc, w, escape, docs_url):
    """The Markdown lines of the repeated issues and hotspots section."""
    lines = ["## Repeated issues and hotspots", ""]
    r = doc.get("repeated")
    if r is None:
        return lines + ["Not available this week: {}.".format(doc["limits"]["reason"]), ""]
    lines += ["Problems that come back and the parts of the code that change most. These numbers are **information only**: "
              "they take no points off Delivery health, because the failing runs already count in the CI pass rate above, and "
              "rework and hotspots are prompts for a conversation, not faults. Dependency updates (and their workflow runs) and "
              "pull requests from forks (and their runs) are left out, and so are files that most pull requests change on purpose (changelogs and dependency lock files, "
              "for example `CHANGELOG.md` and `package-lock.json`).", "",
              "| Measure | This week | 4-week average | Direction | What it means |", "| --- | --- | --- | --- | --- |"]
    na = "not available"
    rec, rework, hot, know, chores = r["recurringFailures"], r["rework"], r["hotspots"], r["knowledge"], r["chores"]
    if rec["available"]:
        m = rec["workflows"]
        this = "no data" if m["thisWeek"] is None else plural(int(m["thisWeek"]), "workflow")
        average = average_text(m, "count")
        if m["average"] is not None:
            average = average.replace(value_text(m["average"], "count"), value_text(m["average"], "count") + " workflows a week", 1)
        lines.append("| Workflows failing again and again | {} | {} | {} | Workflows (automatic build and test jobs) that failed at "
                     "least {} times this week on at least {} different places (pull requests, or the default branch). One pull "
                     "request failing while it is fixed is normal; the same workflow failing across the team points to an "
                     "unreliable test or a broken shared setup. Lower is better. |".format(
                         this, average, arrow(m), RECURRING_AT_LEAST, RECURRING_PLACES))
    else:
        lines.append("| Workflows failing again and again | {} | | | {}. |".format(na, rec["reason"][0].upper() + rec["reason"][1:]))
    meaning = ("Share of the files changed by pull requests merged this week that another pull request had already changed "
               "in the {} days before. Some is normal; a high or rising share can mean work was merged before it was finished, "
               "or unclear requirements. Lower is better.").format(REWORK_DAYS)
    if rework["available"]:
        m = rework["ratePercent"]
        this = value_text(m["thisWeek"], "percent")
        if m["thisWeek"] is not None:
            this += " ({} of {})".format(rework["reworkedFiles"], plural(rework["files"], "file"))
        elif rework.get("lowerBound"):
            this = "at least {} of {}".format(rework["lowerBound"]["reworkedFiles"], plural(rework["lowerBound"]["files"], "file"))
        lines.append("| Files changed again within {} days (rework) | {} | {} | {} | {} |".format(
            REWORK_DAYS, this, average_text(m, "percent"), arrow(m), meaning))
    else:
        lines.append("| Files changed again within {} days (rework) | {} | | | {} |".format(REWORK_DAYS, na, meaning))
    five = "5-week measure, so no average"
    if hot["available"]:
        lines.append("| Hotspot files | {}{} | {} | | Files changed by at least {} merged pull requests in the last five weeks. "
                     "Problems gather where code changes most, so these deserve the most careful review and tests. The table "
                     "below gives each file's numbers. |".format(hot["count"], " (at least)" if hot["partial"] else "", five,
                                                                  HOTSPOT_AT_LEAST))
    else:
        lines.append("| Hotspot files | {} | | | Files changed by at least {} merged pull requests in the last five weeks. |".format(
            na, HOTSPOT_AT_LEAST))
    meaning = ("Share of the hotspot files where one account opened at least {}% of the pull requests that changed them. "
               "If that person is away, few others know those files. Team level only: no names are kept. Lower is better.").format(OWNER_SHARE)
    if know["available"]:
        lines.append("| Knowledge concentration | {}% ({} of {} hotspot files) | {} | | {} |".format(
            know["sharePercent"], know["files"], know["of"], five, meaning))
    else:
        lines.append("| Knowledge concentration | not measured | | | {} Not measured this week: {}. |".format(meaning, know["reason"]))
    lines.append("| Recurring chores | {} | {} | | Kinds of change merged at least {} times in five weeks, matched by title with "
                 "numbers, versions and dates taken out. Candidates for automation. |".format(
                     plural(chores["count"], "kind"), five, CHORE_AT_LEAST))
    lines.append("| Open security alerts | not checked | | | Open Dependabot, code scanning and secret scanning alerts. See "
                 "the note below for the permission each needs. |")
    lines.append("")
    notes = []
    if rec["available"] and rec["partial"]:
        notes.append("Only the newest workflow runs were read (see \"Quality and stability\"), so this week's recurring "
                     "failures are at least the numbers shown.")
    if rework["available"]:
        cov = rework["coverage"]
        notes.append("Rework and hotspots compare whole files, not lines: a file counts when two pull requests changed any part "
                     "of it. The lists of changed files were read for {} of the {} pull requests from the team merged this week{}. "
                     "The 4-week average of rework uses at most the 2 most recent earlier weeks: older weeks would need file "
                     "lists from before the five weeks read."
                     .format(cov["withFiles"], cov["merged"], "; not every list these numbers need was read in full (see the "
                             "limits below), so they are at least those shown" if rework["partial"] or hot["partial"] else ""))
    else:
        notes.append("**Rework, hotspots and knowledge concentration:** not available: {}.".format(rework["reason"]))
    notes.append("**EIP findings in hotspot files:** not shown. {}.".format(hot["findings"]["reason"][0].upper() + hot["findings"]["reason"][1:]))
    notes.append("**Open security alerts:** {}. Whether to grant these permissions is the repository owner's decision. Each count needs:\n\n{}".format(
        r["security"]["reason"][0].upper() + r["security"]["reason"][1:],
        "\n".join("- {}: {}.".format(a["name"], a["needs"]) for a in r["security"]["alerts"])))
    notes.append("See [repeated issues and hotspots]({}#repeated-issues-and-hotspots) for how each number is counted.".format(docs_url))
    for note in notes:
        lines += [note, ""]

    lines += ["<details><summary>Where these thresholds come from</summary>", ""]
    lines += ["- {}: {}".format(name, REPEATED_SOURCES[key]) for key, name in (
        ("recurring", "Workflows failing again and again ({} failures on {} places)".format(RECURRING_AT_LEAST, RECURRING_PLACES)),
        ("rework", "Rework ({} days)".format(REWORK_DAYS)),
        ("hotspots", "Hotspot files ({} pull requests)".format(HOTSPOT_AT_LEAST)),
        ("knowledge", "Knowledge concentration ({}%)".format(OWNER_SHARE)),
        ("chores", "Recurring chores ({} merges)".format(CHORE_AT_LEAST)))]
    lines += ["", "</details>", ""]

    def link(item):
        return w.link("#{}".format(item["number"]), item["url"]) if item else "not identified"

    def path(text):
        # In a code span GitHub shows the name as typed: no Markdown, no link and no @mention. clean_path already made
        # every character safe; this repeats it for a document that did not come from it.
        return cell(w.code(clean_path(text) or "?"))
    if rec["thisWeek"]:
        lines += ["<details><summary>Workflows failing again and again this week ({})</summary>".format(len(rec["thisWeek"])), "",
                  "| Workflow | Failed runs this week | Failed runs a week, 4-week average | Where | Newest failed runs |",
                  "| --- | --- | --- | --- | --- |"]
        for item in rec["thisWeek"]:
            where = (([plural(item["pullRequests"], "pull request")] if item["pullRequests"] else [])
                     + (["the default branch"] if item["defaultBranch"] else [])
                     + (["{} on pull requests that could not be identified".format(plural(item["unidentifiedRuns"], "failed run"))]
                        if item.get("unidentifiedRuns") else []))
            where = [", ".join(where[:-1]) + " and " + where[-1]] if len(where) > 2 else where
            runs = ", ".join("[run]({}) ({})".format(x["url"], "pull request " + link(x["pullRequest"]) if x["pullRequest"]
                                                      else WHERE_WORDS[x["where"]]) for x in item["runs"])
            lines.append("| {} | {} | {} | {} | {} |".format(escape(item["workflow"]), item["failures"],
                                                           value_text(item["weeklyAverage"], "count"), " and ".join(where), runs))
        lines += ["", "</details>", ""]
    if rework["thisWeek"]:
        lines += ["<details><summary>Files changed again within {} days this week ({})</summary>".format(
            REWORK_DAYS, rework["reworkedFiles"]), "", "| File | Changed again by | Earlier change | Days between |", "| --- | --- | --- | --- |"]
        lines += ["| {} | {} | {} | {:g} |".format(path(x["path"]), link(x["pullRequest"]), link(x["earlier"]), x["days"])
                  for x in rework["thisWeek"]]
        if rework["reworkedFiles"] > len(rework["thisWeek"]):
            lines.append("| and {} more | | | |".format(rework["reworkedFiles"] - len(rework["thisWeek"])))
        lines += ["", "</details>", ""]
    if hot["files"]:
        lines += ["<details><summary>Hotspot files ({} listed, most changed first)</summary>".format(len(hot["files"])), "",
                  "| File | Pull requests in 5 weeks | This week | A week, 4-week average | Newest pull requests |",
                  "| --- | --- | --- | --- | --- |"]
        lines += ["| {} | {} | {} | {} | {} |".format(path(x["path"]), x["pullRequests"], x["thisWeek"],
                                                     value_text(x["weeklyAverage"], "count"), ", ".join(link(l) for l in x["links"]))
                  for x in hot["files"]]
        lines += ["", "</details>", ""]
    if chores["groups"]:
        lines += ["<details><summary>Recurring chores ({})</summary>".format(chores["count"]), "",
                  "| Kind of change (newest example) | Merged in 5 weeks | This week | Newest pull requests |", "| --- | --- | --- | --- |"]
        lines += ["| {} | {} | {} | {} |".format(w.pull(g["example"]), g["count"], g["thisWeek"], ", ".join(link(l) for l in g["links"]))
                  for g in chores["groups"]]
        lines += ["", "</details>", ""]
    return lines


def reason_words(item):
    words = REASONS[item["reason"]]
    return words + " (from outside the team, so it takes no points)" if item.get("external") else words


def hidden_block(doc):
    """The week document as a hidden HTML comment for machines (the HQ dashboard). '--' never appears inside it."""
    text = json.dumps(doc, ensure_ascii=True, sort_keys=True, separators=(",", ":")).replace("--", "-\\u002d")
    return "<!-- {} {}\n{}\n-->\n".format(SCHEMA, SCHEMA_VERSION, text)


def read_hidden_block(body):
    """The week document from an issue body, or None. Lines are split on \\n only."""
    lines = body.replace("\r\n", "\n").split("\n")
    marker = "<!-- {} ".format(SCHEMA)
    for index, line in enumerate(lines):
        if line.startswith(marker) and index + 2 < len(lines) and lines[index + 2] == "-->":
            try:
                return json.loads(lines[index + 1])
            except ValueError:
                return None
    return None


# ------------------------------------------------------------------------------------------------- stored weeks

def history_path(repo, label):
    """The one REST call that lists the report's earlier issues: newest first, open and closed, with the label."""
    return "repos/{}/issues?labels={}&state=all&sort=created&direction=desc&per_page={}".format(
        repo, urllib.parse.quote(label, safe=""), HISTORY_PAGE)


def valid_label(label):
    return isinstance(label, str) and 0 < len(label) <= 50 and not CONTROL.search(label) and "," not in label and not label.startswith("-")


def fetch_history(repo, label, gh=run_gh):
    """The bytes to save for the history step: the API's reply as it came (at most HISTORY_CAP bytes), or a small JSON
    object with "error". The step that runs this holds the report job's token (issues: write), so it only saves the
    reply; read_history, which runs in the step without a token, is the only code that looks inside it."""
    if not REPO_PATTERN.match(repo or ""):
        return json.dumps({"error": "the repository name is not of the form <owner>/<repo>", "apiCalls": 0}).encode()
    if not valid_label(label):
        return json.dumps({"error": "the issue label is not one line of 1 to 50 characters without a comma", "apiCalls": 0}).encode()
    try:
        raw = Api(gh, 1).get_bytes(history_path(repo, label))
    except FetchError as error:
        return json.dumps({"error": clean_text(str(error), 200) or "the API could not be read", "apiCalls": 1}).encode()
    if not isinstance(raw, bytes) or len(raw) > HISTORY_CAP:
        return json.dumps({"error": "the list of earlier reports is larger than {} bytes".format(HISTORY_CAP), "apiCalls": 1}).encode()
    return raw


def load_history(path, limit=HISTORY_CAP):
    """The saved list of earlier issues (parsed JSON), {"error": ...} when it cannot be read, or None when no file was
    saved. Never raises."""
    if path is None:
        return None
    try:
        file = pathlib.Path(path)
        if not os.path.lexists(file):
            return None
        if file.is_symlink() or not file.is_file() or file.stat().st_size > limit:
            return {"error": "the saved list of earlier reports is not a regular file of at most {} bytes".format(limit)}
        return json.loads(file.read_bytes().decode("utf-8"), parse_constant=no_constant)
    except (OSError, ValueError, RecursionError):
        return {"error": "the saved list of earlier reports is not JSON"}


def dig(value, path):
    for key in path:
        value = value.get(key) if isinstance(value, dict) else None
    return value


def block_of(body):
    """The week document of an issue body by the strict rules for stored weeks: exactly one marker line, of schema
    version 1, followed by one line of JSON of at most HISTORY_LINE_CAP characters and the closing "-->". None otherwise."""
    lines = body.replace("\r\n", "\n").split("\n")
    marker = "<!-- {} ".format(SCHEMA)
    found = [i for i, line in enumerate(lines) if line.startswith(marker)]
    if len(found) != 1:
        return None
    index = found[0]
    if (not re.fullmatch(r"<!-- {} 1\.[0-9]{{1,4}}".format(re.escape(SCHEMA)), lines[index]) or index + 2 >= len(lines)
            or lines[index + 2] != "-->" or len(lines[index + 1]) > HISTORY_LINE_CAP):
        return None
    try:
        doc = json.loads(lines[index + 1], parse_constant=no_constant)
    except (ValueError, RecursionError):
        return None
    return doc if isinstance(doc, dict) else None


def stored_values(doc):
    """Only the whitelisted numbers of a stored week document, each checked for type and range; nothing else of it is
    kept. A number whose own week was only partly read is left out."""
    values = {}
    for key, path, high, partial in HISTORY_VALUES:
        value = dig(doc, path)
        # The range is checked before isfinite, which raises OverflowError for an integer too large for a float.
        if (isinstance(value, (int, float)) and not isinstance(value, bool) and 0 <= value <= high and math.isfinite(value)
                and (partial is None or dig(doc, partial) is False)):
            values[key] = value
    # The codes of the actions the week recommended (since 1.4), for "the Nth week running": known codes only, and only
    # as many entries as a report shows.
    setup = stored_setup(doc)
    if setup is not None:
        values["hygieneSetup"] = setup
    actions = doc.get("actions") if isinstance(doc.get("actions"), list) else []
    codes = {a.get("code") for a in actions[:MAX_ACTIONS] if isinstance(a, dict) and a.get("code") in ACTION_PRIORITY}
    if codes:
        values["actions"] = frozenset(codes)
    return values


def stored_setup(doc):
    """The set of check ids a stored week marked not applicable, so that Repo hygiene is compared only with weeks scored
    over the same checks. A document before 1.5 could not mark any, so its set is empty; a 1.5 or later document whose
    list is malformed gives None (unknown), and its hygiene score is not compared."""
    match = re.fullmatch(r"1\.([0-9]{1,4})", str(doc.get("schemaVersion")))
    if match and int(match.group(1)) < 5:
        return frozenset()
    hygiene = doc.get("hygiene") if isinstance(doc.get("hygiene"), dict) else {}
    marked = hygiene.get("notApplicable")
    if not isinstance(marked, list) or len(marked) > len(NOT_APPLICABLE_IDS):
        return None
    ids = [n.get("id") if isinstance(n, dict) else None for n in marked]
    if not all(cid in NOT_APPLICABLE_IDS for cid in ids):
        return None
    return frozenset(ids)


def vet_issue(item, repo, label):
    """(skip code, None) for an issue that is not used, or (None, (number, created, generatedAt, values))."""
    if not isinstance(item, dict) or "pull_request" in item:
        return "not-an-issue", None
    number, created = whole(item.get("number"), 1, 10 ** 9), parse_time(item.get("created_at"))
    if number is None or created is None:
        return "not-an-issue", None
    user = item.get("user") if isinstance(item.get("user"), dict) else {}
    if user.get("login") != HISTORY_BOT or user.get("type") != "Bot":
        return "not-the-workflow", None
    labels = item.get("labels") if isinstance(item.get("labels"), list) else []
    if not any(isinstance(entry, dict) and entry.get("name") == label for entry in labels[:100]):
        return "no-label", None
    body = item.get("body")
    doc = block_of(body) if isinstance(body, str) and len(body) <= HISTORY_BODY_CAP else None
    if doc is None:
        return "no-block", None
    version = doc.get("schemaVersion")
    if doc.get("schema") != SCHEMA or not isinstance(version, str) or not re.fullmatch(r"1\.[0-9]{1,4}", version):
        return "schema-version", None
    if doc.get("repository") != repo:
        return "other-repository", None
    generated = parse_time(doc.get("generatedAt"))
    try:
        in_time = generated is not None and created - HISTORY_GENERATED_BEFORE <= generated <= created + HISTORY_GENERATED_AFTER
    except OverflowError:  # an issue time at the very start or end of the calendar
        in_time = False
    if not in_time:
        return "time-mismatch", None
    return None, (number, created, generated, stored_values(doc))


def read_history(raw, repo, label, now, server):
    """The history section of the week document and the stored values per earlier week ({weeks ago: {key: value}}).

    Earlier weeks are read only from issues that github-actions[bot] opened with the report's label, whose single hidden
    block is an eip-repo-health-week document of version 1 for this repository, dated within a day before the issue was
    opened. Of each, only the whitelisted numbers are kept (stored_values); no text of the issue is used. A report counts
    for the week it is 1 to 4 weeks old, within HISTORY_TOLERANCE_HOURS; when two do, the one closer to a whole number
    of weeks is used."""
    weeks = [{"weeksAgo": i, "found": False, "issue": None, "generatedAt": None} for i in range(1, AVERAGE_WEEKS + 1)]
    section = {"available": False, "reason": None, "label": label if valid_label(label) else None, "listed": 0, "used": 0,
               "skipped": {}, "weeks": weeks, "apiCalls": None}
    if raw is None:
        section["reason"] = "the earlier weekly reports were not read (the step that lists them did not run)"
        return section, {}
    if isinstance(raw, dict):
        section["apiCalls"] = whole(raw.get("apiCalls"), 0, 10)
        section["reason"] = "the earlier weekly reports could not be listed: " + (clean_text(raw.get("error"), 200) or "unknown error")
        return section, {}
    if not isinstance(raw, list):
        section["reason"] = "the list of earlier weekly reports is not a list"
        return section, {}
    if not REPO_PATTERN.match(str(repo or "")):
        section["reason"] = ("the repository's name is not known, because the delivery data is missing, so no earlier "
                             "report can be checked against it")
        return section, {}
    if not valid_label(label):
        section["reason"] = "the issue label is not one line of 1 to 50 characters without a comma"
        return section, {}
    section["apiCalls"] = 1
    section["listed"] = min(len(raw), HISTORY_PAGE)
    tolerance = datetime.timedelta(hours=HISTORY_TOLERANCE_HOURS)
    candidates = {}

    def skip(code):
        section["skipped"][code] = section["skipped"].get(code, 0) + 1
    for item in raw[:HISTORY_PAGE]:
        code, found = vet_issue(item, repo, label)
        if code:
            skip(code)
            continue
        number, _, generated, values = found
        offset = now - generated
        index = int(round(offset / WEEK))
        if index == 0 and abs(offset) <= tolerance:
            skip("same-week")
        elif not 1 <= index <= AVERAGE_WEEKS or abs(offset - WEEK * index) > tolerance:
            skip("outside-the-weeks")
        else:
            candidates.setdefault(index, []).append((abs(offset - WEEK * index), -number, number, generated, values))
    stored = {}
    for index, items in candidates.items():
        items.sort()
        _, _, number, generated, values = items[0]
        for _ in items[1:]:
            skip("duplicate")
        stored[index] = values
        weeks[index - 1].update(found=True, generatedAt=iso(generated),
                                issue={"number": number, "url": "{}/{}/issues/{}".format(server, repo, number)})
    section["used"] = len(stored)
    section["available"] = True
    return section, stored


def fill_from_history(doc, stored):
    """Give each whitelisted measure the stored number of an earlier week that today's API data shows not at all or only
    in part, then the two scores a trend from the stored scores. Today's API data wins wherever it is complete."""
    for key, path, _, _ in HISTORY_VALUES:
        if key.startswith("scores."):
            continue
        m = dig(doc, path[:-1])
        if not isinstance(m, dict) or "_weeks" not in m:
            continue
        for index in range(1, AVERAGE_WEEKS + 1):
            value = stored.get(index, {}).get(key)
            if value is not None and (m["_weeks"][index] is None or m["_partial"][index]):
                m["_weeks"][index], m["_partial"][index] = value, False
                m["storedWeeks"] += 1
        recompute(m)
    # Repo hygiene is compared only with weeks scored over the same checks: a week with another set of not applicable
    # checks (or an unknown one) is left out of its average, and the history section says how many.
    setup = frozenset(n["id"] for n in (doc.get("hygiene") or {}).get("notApplicable", []))
    different = [i for i in range(1, AVERAGE_WEEKS + 1)
                 if stored.get(i, {}).get("scores.hygiene") is not None and stored[i].get("hygieneSetup") != setup]
    if isinstance(doc.get("history"), dict):
        doc["history"]["hygieneDifferentSetupWeeks"] = len(different)
    for name in ("delivery", "hygiene"):
        score = doc["scores"][name]
        earlier = [None if name == "hygiene" and i in different else stored.get(i, {}).get("scores." + name)
                   for i in range(1, AVERAGE_WEEKS + 1)]
        trend = metric([score.get("score")] + earlier, True, 0)
        trend["storedWeeks"] = trend["averageWeeks"]
        score["trend"] = trend


def options_from(stuck_days=DEFAULT_STUCK_DAYS, verdict_pattern="", exclude_author=False, log=None, issue_label=None):
    """The analysis options; an invalid verdict pattern falls back to the default with a warning. `issue_label` is the
    label of the report's issues, which the stored weeks must carry (default repo-health)."""
    regex, problem = compile_verdict(verdict_pattern)
    if problem and log:
        log("::warning title=EIP repo health::review-verdict-pattern is not used: {}; the default pattern applies.".format(problem))
    days = stuck_days if whole(stuck_days, 1, 90) else DEFAULT_STUCK_DAYS
    return {"stuck_days": days, "verdict": regex, "exclude_author": bool(exclude_author),
            "issue_label": issue_label if valid_label(issue_label) else DEFAULT_LABEL}


SNAPSHOT_CAP = 20 * 1024 * 1024


def verify(download_dir, expected_sha256, expected_size, out):
    """Check the snapshot that the report job downloaded against the size and SHA-256 that the flow job wrote.

    The artefact holds one file, snapshot.json, which download-artifact places in download_dir or in a folder named
    after the artefact. Only a regular file (no link) of the expected size, at most SNAPSHOT_CAP bytes, with the expected
    SHA-256 is copied to `out`. Anything else writes a snapshot that says the delivery data is not available, so the
    report never reads unverified data. Returns the reason code: ok, missing or mismatch."""
    import hashlib
    root = pathlib.Path(download_dir)
    found = [p for p in (root / "snapshot.json", root / "repo-health-flow-snapshot" / "snapshot.json")
             if os.path.lexists(p)]
    code, data = ("missing" if not found else "mismatch"), None
    if len(found) == 1 and not found[0].is_symlink() and found[0].is_file():
        size = found[0].stat().st_size
        if (re.fullmatch(r"[0-9a-f]{64}", expected_sha256 or "") and str(size) == str(expected_size).strip()
                and size <= SNAPSHOT_CAP):
            data = found[0].read_bytes()
            if hashlib.sha256(data).hexdigest() == expected_sha256:
                code = "ok"
    target = pathlib.Path(out)
    target.parent.mkdir(parents=True, exist_ok=True)
    if code == "ok":
        target.write_bytes(data)
    else:
        reason = {"missing": "delivery data not available: the step that reads the GitHub API left no snapshot",
                  "mismatch": "delivery data not available: the snapshot failed its size or SHA-256 check"}[code]
        target.write_text(json.dumps({"schema": SNAPSHOT_SCHEMA, "version": SNAPSHOT_VERSION, "error": reason, "pulls": []}) + "\n",
                          encoding="utf-8")
    return code


def load_snapshot(path, limit=SNAPSHOT_CAP):
    """The snapshot file, or None when it is missing, too large, a link or not JSON."""
    try:
        file = pathlib.Path(path)
        if file.is_symlink() or not file.is_file() or file.stat().st_size > limit:
            return None
        return json.loads(file.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


# ------------------------------------------------------------------------------------------------- command line

def main(argv=None):
    parser = argparse.ArgumentParser(description="Collect the delivery flow snapshot for the repo health report")
    sub = parser.add_subparsers(dest="command", required=True)
    c = sub.add_parser("collect", help="read the GitHub REST API and write the snapshot")
    c.add_argument("--repository", required=True, help="<owner>/<repo>")
    c.add_argument("--out", required=True, help="snapshot file to write (outside the checkout)")
    c.add_argument("--now", help="the end of the week, ISO 8601 (default: now)")
    c.add_argument("--api-budget", type=int, default=DEFAULT_API_BUDGET, help="most REST calls to make (default %(default)s)")
    c.add_argument("--review-verdict-pattern", default="", help="regular expression with a group named verdict (default: built in)")
    c.add_argument("--review-artifact-prefix", default=DEFAULT_REVIEW_PREFIX,
                   help="artefact prefix of the EIP review workflow (default %(default)s); its <prefix>-run-summary artefacts are read")
    h = sub.add_parser("history", help="save the list of the report's earlier issues (one REST call) for the stored weeks")
    h.add_argument("--repository", required=True, help="<owner>/<repo>")
    h.add_argument("--label", default=DEFAULT_LABEL, help="the label of the report's issues (default %(default)s)")
    h.add_argument("--out", required=True, help="file to write (outside the checkout)")
    v = sub.add_parser("verify", help="check a downloaded snapshot against its size and SHA-256")
    v.add_argument("--download", required=True, help="the folder the artefact was downloaded to")
    v.add_argument("--sha256", default="", help="the SHA-256 that the flow job wrote")
    v.add_argument("--size", default="", help="the size in bytes that the flow job wrote")
    v.add_argument("--out", required=True, help="where to write the verified snapshot")
    args = parser.parse_args(argv)
    if args.command == "history":
        raw = fetch_history(args.repository, args.label)
        out = pathlib.Path(args.out)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(raw)
        if raw.startswith(b'{"error"'):
            print("::warning title=EIP repo health::The earlier weekly reports could not be listed; the report shows no "
                  "4-week average for the two scores this week.")
        else:
            print("Earlier weekly reports: saved one page of the issues labelled with the report's label ({} bytes, 1 API call).".format(len(raw)))
        return 0
    if args.command == "verify":
        code = verify(args.download, args.sha256, args.size, args.out)
        if code != "ok":
            print("::warning title=EIP repo health::The delivery flow snapshot is {}; the report marks the delivery data as "
                  "not available.".format({"missing": "missing", "mismatch": "not the one the flow job wrote"}[code]))
        return 0
    now = parse_time(args.now) if args.now else datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)
    budget = min(max(args.api_budget, 10), MAX_API_BUDGET)
    server = os.environ.get("GITHUB_SERVER_URL", "https://github.com").rstrip("/")
    if not SERVER_PATTERN.match(server):
        server = "https://github.com"
    verdict = options_from(verdict_pattern=args.review_verdict_pattern, log=print)["verdict"]
    prefix = args.review_artifact_prefix or DEFAULT_REVIEW_PREFIX
    if not PREFIX_PATTERN.match(prefix):
        print("::warning title=EIP repo health::review-artifact-prefix is not used: it must be 1 to 80 letters, digits, '.', "
              "'_' or '-'; the default '{}' applies.".format(DEFAULT_REVIEW_PREFIX))
        prefix = DEFAULT_REVIEW_PREFIX
    snapshot = collect(args.repository, now or datetime.datetime.now(datetime.timezone.utc), budget=budget, server=server,
                       verdict=verdict, review_prefix=prefix)
    out = pathlib.Path(args.out)
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(snapshot, indent=1, sort_keys=True) + "\n", encoding="utf-8")
    if out.stat().st_size > SNAPSHOT_CAP:
        out.write_text(json.dumps({"schema": SNAPSHOT_SCHEMA, "version": SNAPSHOT_VERSION, "pulls": [],
                                   "error": "delivery data not available: the snapshot is larger than its size cap"}) + "\n",
                       encoding="utf-8")
    print("Delivery flow snapshot: {} pull requests, {} of {} API calls{}{}.".format(
        len(snapshot["pulls"]), snapshot["apiCalls"], snapshot["apiBudget"],
        "; incomplete: " + ", ".join(snapshot["incomplete"]) if snapshot["incomplete"] else "",
        "; error: " + snapshot["error"] if snapshot["error"] else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
