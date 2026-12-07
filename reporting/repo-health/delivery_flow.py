#!/usr/bin/env python3
"""Delivery flow and blockages for the weekly repo health report (Python 3 standard library plus gh).

Two steps, so that the code that reads the GitHub API never holds a token that can write:

  collect   reads pull requests, their timelines and the default branch's workflow runs through the GitHub REST API
            (`gh api`, REST only, no GraphQL) and writes a snapshot file. It needs a token with `pull-requests: read`,
            `actions: read` and `contents: read`. It always exits 0: a failure is written into the snapshot.
  analyse   (a library call from default_report.py, which needs no token) turns the snapshot into the week's numbers:
            the Delivery health score, cycle time split into stages and banded with Swarmia's bands, pull request size,
            and the blockages. It returns the week document (schema `eip-repo-health-week`, see
            docs/repo-health-week.md) and renders the Markdown sections of the report.

Usage:
    delivery_flow.py collect --repository <owner>/<repo> --out FILE [--now ISO] [--api-budget N]

Numbers are for the team only: no login of any person is kept in the snapshot or the week document.
Every parser of multi-line text normalises CRLF and splits on "\\n" only.
"""
import argparse
import datetime
import json
import math
import os
import pathlib
import re
import subprocess
import sys
import urllib.parse

SCHEMA = "eip-repo-health-week"
SCHEMA_VERSION = "1.0"
SNAPSHOT_SCHEMA = "eip-repo-health-snapshot"
SNAPSHOT_VERSION = 1

WEEK = datetime.timedelta(days=7)
AVERAGE_WEEKS = 4
PAGE_SIZE = 100
MAX_CLOSED_PAGES = 10
MAX_OPEN_PAGES = 3
MAX_TIMELINE_PAGES = 3
MAX_FAILURES_IN_A_ROW = 3
DEFAULT_API_BUDGET = 300
MAX_API_BUDGET = 900  # GitHub allows a workflow token 1,000 REST calls an hour per repository
MAX_TITLE = 120
MAX_LINE = 200
MAX_LISTED = 20
BODY_BUDGET = 55000  # bytes; publish-repo-health.sh refuses a body over 60,000
REPO_PATTERN = re.compile(r"^[A-Za-z0-9._-]{1,100}/[A-Za-z0-9._-]{1,100}$")
SHA_PATTERN = re.compile(r"^[0-9a-f]{40}$")
CONTROL = re.compile(r"[\x00-\x1f\x7f]")

DEPENDENCY_BOTS = {"dependabot[bot]", "dependabot-preview[bot]", "renovate[bot]", "renovate-bot"}
DEPENDENCY_BRANCHES = ("dependabot/", "renovate/")
FAILING = {"failure", "timed_out", "startup_failure"}

# A comment counts as a review when its first non-empty line matches this pattern (case is ignored). Group "verdict"
# holds the verdict word; a verdict in APPROVING counts as an approval, any other verdict as a request for changes.
DEFAULT_VERDICT_PATTERN = (r"^[\s>#*_`]*(?:verdict\s*[:\-]\s*)?[*_`]*"
                           r"(?P<verdict>not ready|changes needed|changes requested|request changes|blocked|ready|approved|lgtm)\b")
APPROVING = {"ready", "approved", "lgtm"}

GREAT_HOURS = 24
GOOD_WORKING_HOURS = 5 * 24
SMALL_LINES = 400
REVIEW_WAIT_HOURS = 24
DEFAULT_STUCK_DAYS = 5

LIGHTS = (("green", 80), ("amber", 50), ("red", 0))
LIGHT_MARK = {"green": "\U0001F7E2", "amber": "\U0001F7E1", "red": "\U0001F534", None: "\u26AA"}

# Delivery health starts at 100; each rule takes off points, at most its cap. The rules are fixed and documented in
# reporting/repo-health/README.md ("How the scores are worked out").
RULES = {
    "cycle-time-good": (15, "the median cycle time is in Swarmia's 'good' band (under 5 working days), not 'great' (under 24 hours)"),
    "cycle-time-slow": (30, "the median cycle time is 5 working days or more, Swarmia's 'needs attention' band"),
    "nothing-merged": (20, "no pull request was merged this week although some are open and ready"),
    "default-branch-failing": (20, "the newest run of at least one workflow on the default branch failed"),
    "stuck": (5, "for each pull request open longer than the stuck threshold (drafts not counted), at most 25 points"),
    "waiting-for-review": (5, "for each other pull request waiting more than 24 hours for a review, at most 15 points"),
    "dependency-left-open": (2, "for each dependency update left open longer than the stuck threshold, at most 10 points"),
}
RULE_CAPS = {"stuck": 25, "waiting-for-review": 15, "dependency-left-open": 10}

REASONS = {
    "draft": "it is still a draft, so nobody has been asked to review it",
    "conflicts": "it has merge conflicts with the branch it targets",
    "ci-failing": "its checks are failing",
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
    except ValueError:
        return None
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=datetime.timezone.utc)
    return moment.astimezone(datetime.timezone.utc)


def whole(value, low=0, high=10 ** 9):
    return value if isinstance(value, int) and not isinstance(value, bool) and low <= value <= high else None


def clean_text(value, limit):
    """One line of text: control characters become spaces, at most `limit` characters."""
    if not isinstance(value, str):
        return ""
    return CONTROL.sub(" ", value).strip()[:limit]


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

    def get(self, path):
        if self.calls >= self.budget:
            raise BudgetExhausted()
        self.calls += 1
        raw = self.gh(["api", "-H", "Accept: application/vnd.github+json", "-H", "X-GitHub-Api-Version: 2022-11-28", path])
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
    return login in DEPENDENCY_BOTS or ref.startswith(DEPENDENCY_BRANCHES) or "dependencies" in labels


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
        "title": clean_text(item.get("title"), MAX_TITLE),
        "url": "{}/{}/pull/{}".format(server, repo, number),
        "state": state,
        "draft": item.get("draft") is True,
        "dependency": is_dependency(item),
        "createdAt": iso(created),
        "mergedAt": iso(merged),
        "headSha": sha,
        "_author": str(user.get("login") or "").lower(),
        "detail": None,
    }


def timeline_events(api, repo, number, author):
    """The events of one pull request that the measures need, oldest first. Returns (events, truncated)."""
    events, truncated = [], False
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
                person = entry.get("author") if isinstance(entry.get("author"), dict) else {}
                committer = entry.get("committer") if isinstance(entry.get("committer"), dict) else {}
                at = parse_time(person.get("date")) or parse_time(committer.get("date"))
                if at:
                    events.append({"kind": "commit", "at": iso(at)})
            elif kind == "reviewed":
                at = parse_time(entry.get("submitted_at"))
                state = str(entry.get("state") or "").lower()
                if at and state in ("approved", "changes_requested", "commented", "dismissed"):
                    events.append({"kind": "review", "at": iso(at), "state": state, "firstLine": first_line(entry.get("body")),
                                   "byAuthor": by_author, "byBot": by_bot})
            elif kind == "commented":
                at = parse_time(entry.get("created_at"))
                if at:
                    events.append({"kind": "comment", "at": iso(at), "firstLine": first_line(entry.get("body")),
                                   "byAuthor": by_author, "byBot": by_bot})
            elif kind == "ready_for_review":
                at = parse_time(entry.get("created_at"))
                if at:
                    events.append({"kind": "ready", "at": iso(at)})
        if len(data) < PAGE_SIZE:
            break
        if page == MAX_TIMELINE_PAGES:
            truncated = True
    events.sort(key=lambda e: e["at"])
    return events, truncated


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


def collect(repo, now, gh=run_gh, budget=DEFAULT_API_BUDGET, server="https://github.com", log=None):
    """Read the pull requests and runs that the week's numbers need. Never raises; a failure is recorded in the snapshot."""
    log = log or (lambda message: print(message, file=sys.stderr))
    window_start = now - WEEK * (AVERAGE_WEEKS + 1)
    snapshot = {"schema": SNAPSHOT_SCHEMA, "version": SNAPSHOT_VERSION, "repository": repo, "server": server,
                "collectedAt": iso(now), "windowStart": iso(window_start), "defaultBranch": None, "defaultBranchRuns": None,
                "pulls": [], "incomplete": [], "error": None, "apiCalls": 0, "apiBudget": budget}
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

        try:
            data = api.get("repos/{}/actions/runs?branch={}&event=push&per_page=50".format(repo, urllib.parse.quote(branch, safe="")))
            runs = data.get("workflow_runs") if isinstance(data, dict) else None
            if not isinstance(runs, list):
                raise FetchError("the run list has no workflow_runs")
            snapshot["defaultBranchRuns"] = [
                {"workflow": r["name"], "runId": r["id"], "status": r["status"], "conclusion": r["conclusion"],
                 "url": "{}/{}/actions/runs/{}".format(server, repo, r["id"])}
                for r in sorted(newest_per_workflow([r for r in runs if isinstance(r, dict) and r.get("status") == "completed"]).values(),
                                key=lambda r: r["name"])]
        except FetchError as error:
            incomplete.add("runs-unreadable")
            log("::warning title=EIP repo health::The default branch's workflow runs could not be read ({}).".format(str(error)[:120]))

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
            if api.remaining() < needed:
                incomplete.add("budget")
                break
            try:
                single = api.get("repos/{}/pulls/{}".format(repo, pull["number"]))
                if not isinstance(single, dict):
                    raise FetchError("the pull request is not an object")
                events, truncated = timeline_events(api, repo, pull["number"], pull["_author"])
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
    except BudgetExhausted:
        incomplete.add("budget")
    except FetchError as error:
        snapshot["error"] = clean_text(str(error), 200) or "the GitHub API could not be read"
    for pull in snapshot["pulls"]:
        pull.pop("_author", None)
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

    A formal GitHub review always counts. A comment counts only when its first line matches the verdict pattern.
    With exclude_author, reviews and comments by the pull request's author are left out."""
    out = []
    for event in (pull.get("detail") or {}).get("events") or []:
        at = parse_time(event.get("at"))
        if at is None or (until is not None and at > until):
            continue
        if options["exclude_author"] and event.get("byAuthor"):
            continue
        match = options["verdict"].search(event.get("firstLine") or "") if event.get("kind") in ("review", "comment") else None
        word = match.group("verdict").lower() if match and match.group("verdict") else None
        verdict = ("approve" if word in APPROVING else "changes") if word else None
        if event.get("kind") == "review":
            state = event.get("state")
            if state == "approved":
                verdict = "approve"
            elif state == "changes_requested":
                verdict = "changes"
            out.append((at, verdict))
        elif event.get("kind") == "comment" and word:
            out.append((at, verdict))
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
        "coding": hours(created - first_commit) if first_commit and first_commit < created else (0.0 if first_commit else None),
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


def metric(per_week, higher_is_better, digits=1):
    """A metric from five weekly values (index 0 is this week): this week, the 4-week average and the direction."""
    earlier = [v for v in per_week[1:] if v is not None]
    average = sum(earlier) / len(earlier) if earlier else None
    change, better = direction(per_week[0], average, higher_is_better)
    return {"thisWeek": rounded(per_week[0], digits), "average": rounded(average, digits), "averageWeeks": len(earlier),
            "direction": change, "better": better}


def analyse(snapshot, hygiene, options, now=None):
    """The week document: scores, headline, flow and blockages, from the snapshot and the hygiene report of default_report.py."""
    hygiene_score = hygiene.get("score")
    checks = [c for cat in hygiene.get("categories", []) for c in cat.get("checks", []) if c.get("status") != "skipped"]
    failing_checks = [c for c in checks if c.get("status") == "fail"]
    worst = min((c for c in hygiene.get("categories", []) if c.get("score") is not None), key=lambda c: c["score"], default=None)
    hygiene_doc = {"score": hygiene_score, "light": light(hygiene_score), "checks": len(checks), "failing": len(failing_checks),
                   "categories": [{"id": c.get("id"), "name": c.get("name"), "score": c.get("score")} for c in hygiene.get("categories", [])],
                   "weakest": {"id": worst["id"], "name": worst["name"], "score": worst["score"]} if worst and worst["score"] < 100 else None}
    snapshot = snapshot if isinstance(snapshot, dict) else {}
    now = now or parse_time(snapshot.get("collectedAt")) or datetime.datetime.now(datetime.timezone.utc)
    doc = {
        "schema": SCHEMA, "schemaVersion": SCHEMA_VERSION,
        "repository": snapshot.get("repository") or hygiene.get("repository"),
        "generatedAt": iso(now),
        "window": {"start": iso(now - WEEK), "end": iso(now), "days": 7, "averageWeeks": AVERAGE_WEEKS},
        "settings": {"stuckAfterDays": options["stuck_days"], "reviewWaitHours": REVIEW_WAIT_HOURS,
                     "verdictPattern": options["verdict"].pattern, "excludeAuthorReviews": options["exclude_author"],
                     "cycleBands": {"greatUnderHours": GREAT_HOURS, "goodUnderWorkingHours": GOOD_WORKING_HOURS},
                     "smallPullRequestUnderLines": SMALL_LINES},
        "scores": {"delivery": None, "hygiene": {"score": hygiene_score, "light": light(hygiene_score)}},
        "headline": [],
        "flow": None,
        "blockages": None,
        "hygiene": hygiene_doc,
        "limits": {"available": False, "reason": None, "listCap": MAX_LISTED, "apiCalls": whole(snapshot.get("apiCalls")),
                   "apiBudget": whole(snapshot.get("apiBudget")), "incomplete": []},
    }
    problem = None
    if snapshot.get("schema") != SNAPSHOT_SCHEMA or snapshot.get("version") != SNAPSHOT_VERSION:
        problem = "the delivery data was not collected (the step that reads the GitHub API did not run or failed)"
    elif snapshot.get("error"):
        problem = "the GitHub API could not be read: " + clean_text(snapshot["error"], 200)
    if problem:
        doc["limits"]["reason"] = problem
        doc["scores"]["delivery"] = {"score": None, "light": None, "deductions": []}
        doc["headline"] = headline(doc, markdown=False)
        return doc

    doc["limits"]["available"] = True
    doc["limits"]["incomplete"] = [code for code in snapshot.get("incomplete", []) if code in INCOMPLETE]
    pulls = [p for p in snapshot.get("pulls", []) if isinstance(p, dict) and whole(p.get("number"), 1) and parse_time(p.get("createdAt"))]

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
    unreviewed_share = [None if not detailed[i] else unreviewed[i] for i in range(AVERAGE_WEEKS + 1)]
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
        "mergedWithoutReview": metric(unreviewed_share, False, 1),
        "sizeLines": metric(medians["lines"], False, 0),
        "smallSharePercent": metric(small, True, 0),
        "detailCoverage": {"merged": merged_n[0], "withDetail": detailed[0]},
        "mergedThisWeek": [
            {"number": p["number"], "title": p.get("title") or "", "url": p.get("url"),
             "cycleHours": rounded(s["total"]), "band": band(s["total"], s["working"]),
             "lines": s["lines"], "reviewed": s["reviewed"]}
            for p, s in sorted(this_week, key=lambda item: item[0]["mergedAt"], reverse=True)][:MAX_LISTED],
    }
    # The merged count of a week is only known when the listing reached it.
    if "closed-list-truncated" in doc["limits"]["incomplete"]:
        flow["merged"]["average"] = None
        flow["merged"]["direction"], flow["merged"]["better"] = "none", None
    doc["flow"] = flow

    # Blockages.
    stuck_after = datetime.timedelta(days=options["stuck_days"])
    stuck, waiting, deps_open = [], [], []
    for pull in sorted((p for p in pulls if p.get("state") == "open"), key=lambda p: p["createdAt"]):
        age = now - parse_time(pull["createdAt"])
        item = {"number": pull["number"], "title": pull.get("title") or "", "url": pull.get("url"),
                "openDays": rounded(age.total_seconds() / 86400.0), "draft": bool(pull.get("draft"))}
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
        failing = [{"workflow": clean_text(r.get("workflow"), 100), "url": r.get("url")} for r in completed if r.get("conclusion") in FAILING]
        state = "failing" if failing else ("passing" if completed else "unknown")
    else:
        failing, state = [], "unknown"
    blockages = {
        "defaultBranch": {"name": snapshot.get("defaultBranch"), "state": state, "failing": failing[:MAX_LISTED]},
        "stuck": stuck[:MAX_LISTED], "stuckCount": len(stuck),
        "waitingForReview": sorted(waiting, key=lambda w: -w["waitingHours"])[:MAX_LISTED], "waitingCount": len(waiting),
        "waitingLongCount": sum(1 for w in waiting if w["longWait"] and w["number"] not in {s["number"] for s in stuck}),
        "dependencyLeftOpen": deps_open[:MAX_LISTED], "dependencyLeftOpenCount": len(deps_open),
    }
    doc["blockages"] = blockages

    # Delivery health.
    deductions = []

    def take(rule, count=1):
        points, _ = RULES[rule]
        value = min(points * count, RULE_CAPS.get(rule, points * count))
        if value:
            deductions.append({"rule": rule, "points": value, "count": count, "explanation": RULES[rule][1]})
    if cycle_band == "good":
        take("cycle-time-good")
    elif cycle_band == "needs-attention":
        take("cycle-time-slow")
    ready_open = [p for p in pulls if p.get("state") == "open" and not p.get("draft") and not p.get("dependency")]
    if merged_n[0] == 0 and ready_open:
        take("nothing-merged")
    if state == "failing":
        take("default-branch-failing")
    stuck_numbers = {s["number"] for s in stuck if not s["draft"]}
    if stuck_numbers:
        take("stuck", len(stuck_numbers))
    long_waits = [w for w in waiting if w["longWait"] and w["number"] not in stuck_numbers]
    if long_waits:
        take("waiting-for-review", len(long_waits))
    if deps_open:
        take("dependency-left-open", len(deps_open))
    score = max(0, 100 - sum(d["points"] for d in deductions))
    doc["scores"]["delivery"] = {"score": score, "light": light(score), "deductions": deductions}
    doc["headline"] = headline(doc, markdown=False)
    return doc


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
        if self.markdown:
            return '[#{}]({}) "{}"'.format(item["number"], item["url"], self.escape(title))
        return '#{} "{}"'.format(item["number"], title)

    def code(self, text):
        return "`{}`".format(text.replace("`", "'")) if self.markdown else text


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
            trend = " (the 4-week average is {}, so this is {})".format(
                merged["average"], {"up": "up", "down": "down", "steady": "about the same", "none": "not comparable"}[merged["direction"]])
        if count:
            cycle = flow["cycleTimeHours"]["total"]["thisWeek"]
            first = ("Delivery health is {}/100 ({}): {} merged in the last 7 days{}, and the median cycle time from first "
                     "commit to merge was {}, which Swarmia's bands rate {}.").format(
                delivery["score"], delivery["light"], plural(count, "pull request"), trend, duration(cycle),
                BAND_WORDS[flow["cycleTimeBand"]])
        else:
            first = "Delivery health is {}/100 ({}): no pull request was merged in the last 7 days{}.".format(
                delivery["score"], delivery["light"], trend)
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
    if hygiene["score"] is None:
        third = "Repo hygiene could not be scored: no file check could run."
    elif not hygiene["failing"]:
        third = "Repo hygiene is {}/100 ({}): all {} file checks pass.".format(hygiene["score"], light(hygiene["score"]), hygiene["checks"])
    else:
        weakest = hygiene["weakest"]
        third = "Repo hygiene is {}/100 ({}): {} of {} file checks fail, most in {} ({}/100); the detail comments below list them.".format(
            hygiene["score"], light(hygiene["score"]), hygiene["failing"], hygiene["checks"], weakest["name"], weakest["score"])
    return [first, second, third]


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
    if kind == "lines":
        return "{} lines".format(int(round(value)))
    return "{:g}".format(value)


def average_text(m, kind):
    if m["average"] is None:
        return "no data"
    text = value_text(m["average"], kind)
    return text if m["averageWeeks"] == AVERAGE_WEEKS else "{} ({} of 4 weeks had data)".format(text, m["averageWeeks"])


def cell(text):
    return str(text).replace("|", "\\|").replace("\n", " ")


def render_sections(doc, escape, docs_url):
    """The Markdown of the headline, delivery flow, blockages and score rules, in that order."""
    w = Words(True, escape)
    delivery = doc["scores"]["delivery"] or {}
    lines = ["## Headline", "", " ".join(headline(doc, markdown=True, escape=escape)), "",
             "| Score | This week | What it measures |", "| --- | --- | --- |",
             "| Delivery health | {} | How smoothly work moves from first commit to merge, and how much is stuck. It starts at 100 and loses "
             "points by the fixed rules under \"How the scores are worked out\" below. |".format(light_text(delivery.get("score"))),
             "| Repo hygiene | {} | Whether the repository has its basic files and safe settings: the share of file checks that pass, "
             "averaged over the four categories in the detail comments below. |".format(light_text(doc["hygiene"]["score"])),
             "",
             "Traffic lights: green is 80 or more, amber 50 to 79, red under 50. A 4-week average and direction for the two scores "
             "are planned: they need the numbers of earlier weeks to be stored.", ""]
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
             "Half of the merged pull requests took less than this from first commit to merge. Swarmia's bands: great under 24 hours, "
             "good under 5 working days (Monday to Friday), otherwise needs attention. This week: **{}**.".format(BAND_WORDS[flow["cycleTimeBand"]])),
            ("\u2003Coding", c["coding"], "hours", "First commit to opening the pull request."),
            ("\u2003Waiting for a first review", c["pickup"], "hours", "Opening (or leaving draft) to the first review."),
            ("\u2003Review", c["review"], "hours", "First review to approval, or to the last review when nobody approved."),
            ("\u2003Merge", c["merge"], "hours", "Approval (or the last review, or the opening when nobody reviewed) to merge."),
            ("Merged without any review", flow["mergedWithoutReview"], "count", "Merged pull requests with no review at all (see the review rule below). Fewer is better."),
            ("Size (median lines changed)", flow["sizeLines"], "lines", "Lines added plus lines removed. Smaller pull requests are reviewed faster and break less."),
            ("Small pull requests", flow["smallSharePercent"], "percent", "Share under {} lines changed, the size up to which reviews stay effective.".format(SMALL_LINES)),
        ]
        for name, m, kind, meaning in rows:
            lines.append("| {} | {} | {} | {} | {} |".format(name, value_text(m["thisWeek"], kind), average_text(m, kind), arrow(m), meaning))
        bands = flow["bandCounts"]
        lines += ["", "Cycle time bands this week: {} great, {} good, {} needs attention.".format(
            bands["great"], bands["good"], bands["needs-attention"])]
        coverage = flow["detailCoverage"]
        if coverage["withDetail"] < coverage["merged"]:
            lines.append("Stages, size and review were read for {} of the {} pull requests merged this week; the API call budget ran out "
                         "before the rest.".format(coverage["withDetail"], coverage["merged"]))
        lines += ["",
                  "**Review rule.** A review counts when it is a formal GitHub review, or a pull request comment whose first line starts "
                  "with a verdict such as `READY`, `APPROVED`, `CHANGES NEEDED` or `NOT READY` (reviewer agents often comment instead of "
                  "reviewing). An approving verdict counts as an approval. The `review-verdict-pattern` input changes the pattern; "
                  "see [the review rule]({}#review-rule).".format(docs_url), ""]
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
            lines += ["| {} | {} days | {} |".format(w.pull(s), s["openDays"], REASONS[s["reason"]]) for s in blockages["stuck"]]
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
                                                 REASONS[x["reason"]]) for x in blockages["waitingForReview"]]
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
    lines += ["## How the scores are worked out", ""]
    if delivery.get("score") is not None:
        if delivery["deductions"]:
            lines.append("Delivery health this week: 100, minus " + "; minus ".join(
                "{} because {}".format(d["points"], d["explanation"] if d["count"] == 1 or d["rule"] not in RULE_CAPS
                                       else "{} ({} this week)".format(d["explanation"], d["count"])) for d in delivery["deductions"])
                + ", gives {}/100.".format(delivery["score"]))
        else:
            lines.append("Delivery health this week: 100, with nothing taken off.")
        lines.append("")
    lines += ["<details><summary>Delivery health rules</summary>", "", "| Rule | Points off |", "| --- | --- |"]
    lines += ["| {} | {} |".format(cell(text[0].upper() + text[1:]), points) for _, (points, text) in RULES.items()]
    lines += ["", "Repo hygiene is the mean of the category scores of the file checks; each category score is the share of its "
              "checks that pass. See [how the scores are worked out]({}#how-the-scores-are-worked-out).".format(docs_url), "",
              "</details>", ""]
    if doc["limits"]["incomplete"]:
        lines += ["**Limits this week:** " + "; ".join(INCOMPLETE[code] for code in doc["limits"]["incomplete"]) + ".", ""]
    return "\n".join(lines)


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


def options_from(stuck_days=DEFAULT_STUCK_DAYS, verdict_pattern="", exclude_author=False, log=None):
    """The analysis options; an invalid verdict pattern falls back to the default with a warning."""
    regex, problem = compile_verdict(verdict_pattern)
    if problem and log:
        log("::warning title=EIP repo health::review-verdict-pattern is not used: {}; the default pattern applies.".format(problem))
    days = stuck_days if whole(stuck_days, 1, 90) else DEFAULT_STUCK_DAYS
    return {"stuck_days": days, "verdict": regex, "exclude_author": bool(exclude_author)}


def load_snapshot(path, limit=20 * 1024 * 1024):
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
    args = parser.parse_args(argv)
    now = parse_time(args.now) if args.now else datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)
    budget = min(max(args.api_budget, 10), MAX_API_BUDGET)
    server = os.environ.get("GITHUB_SERVER_URL", "https://github.com").rstrip("/")
    if not re.match(r"^https://[A-Za-z0-9.-]+(:[0-9]+)?$", server):
        server = "https://github.com"
    snapshot = collect(args.repository, now or datetime.datetime.now(datetime.timezone.utc), budget=budget, server=server)
    out = pathlib.Path(args.out)
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(json.dumps(snapshot, indent=1, sort_keys=True) + "\n", encoding="utf-8")
    print("Delivery flow snapshot: {} pull requests, {} of {} API calls{}{}.".format(
        len(snapshot["pulls"]), snapshot["apiCalls"], snapshot["apiBudget"],
        "; incomplete: " + ", ".join(snapshot["incomplete"]) if snapshot["incomplete"] else "",
        "; error: " + snapshot["error"] if snapshot["error"] else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
