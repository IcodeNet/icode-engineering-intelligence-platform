#!/usr/bin/env python3
"""EIP delivery metrics: pull request flow from the GitHub REST API, joined with the review run summaries.

Usage:
  delivery.py fetch-prs --repo <owner>/<repo> --days 28 --dest FILE
  delivery.py build --runs DIR --prs FILE --out DIR [--days 28] [--now 2026-01-05T09:00:00Z]
                    [--deployments PATH] [--incidents PATH] [--events-root DIR] [--environment production]
                    [--title TEXT] [--repository <owner>/<repo>]

``fetch-prs`` needs the gh CLI and GH_TOKEN with ``pull-requests: read``. It lists closed pull requests
(``GET /repos/<repo>/pulls?state=closed``), reads each pull request for its size and its reviews for the first
review (REST only, with page and request caps), and writes one JSON file of numbers, timestamps and the
head branch. No title, body, login or comment text is stored.

``build`` makes no network call. It reads that file, the run summaries that ``trend_report.py fetch`` downloads
and, optionally, deployment and incident events that the caller supplies, and writes
``delivery-metrics.md``, ``delivery-metrics.html`` and ``delivery.json``.

Measures: pull request lead time (opened to merged), time to first review (opened to the first review by
someone other than the author, a bot excluded), pull request size (lines changed and files), merge rate,
gate pass rate, suppression rate and findings per pull request, each with a median and a 90th percentile
where it is a distribution, and per week. Deployment frequency and change failure rate need events.

Standard library only.
"""
import argparse
import datetime
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import aggregate  # noqa: E402
import fetch_artifacts  # noqa: E402

SCHEMA_VERSION = "1.0"
EVENTS_SCHEMA_MAJOR = 1
PULL_REQUESTS_SCHEMA_MAJOR = 1

PAGE_SIZE = 100
MAX_PAGES = 10
MAX_DETAIL = 200
MAX_REVIEW_PAGES = 3
MAX_DETAIL_FAILURES = 3
MAX_PULL_REQUESTS = 2000
MAX_EVENTS = 20000
MAX_PRS_BYTES = 5 * 1024 * 1024
MAX_EVENTS_BYTES = 5 * 1024 * 1024
MAX_LABELS = 20
SIZE_BUCKETS = (("XS", 10), ("S", 50), ("M", 250), ("L", 1000), ("XL", None))
# EIP's workflows apply no label to a pull request. The label is an opt-in for a repository that opens its report
# output as a pull request and wants it left out of the flow measures.
EXCLUDED_LABELS = ("eip-trend-report",)
EVENT_PATH = re.compile(r"^[A-Za-z0-9._/-]{1,200}$")

EXCLUDE_REASONS = {
    "bot": "pull request opened by a bot (user type Bot)",
    "report-output": "pull request that carries an EIP report label",
    "outside-window": "pull request closed outside the reporting window",
    "invalid": "pull request record with a missing number or timestamp",
}


class DeliveryError(Exception):
    """An argument or an input file is invalid."""


# ----------------------------------------------------------------------------------------------- statistics

def percentile(values, p):
    """Nearest-rank percentile of a list of numbers, or None for an empty list."""
    if not values:
        return None
    ordered = sorted(values)
    rank = max(1, -(-p * len(ordered) // 100))
    return ordered[min(rank, len(ordered)) - 1]


def median(values):
    if not values:
        return None
    ordered = sorted(values)
    middle = len(ordered) // 2
    if len(ordered) % 2:
        return ordered[middle]
    return (ordered[middle - 1] + ordered[middle]) / 2


def distribution(values, divisor=1):
    """{"samples", "median", "p90"} with values divided by divisor and rounded to one decimal."""
    def scale(number):
        return None if number is None else round(number / divisor, 1)
    return {"samples": len(values), "median": scale(median(values)), "p90": scale(percentile(values, 90))}


def ratio(part, whole):
    return round(100.0 * part / whole, 1) if whole else None


# ------------------------------------------------------------------------------------------------- fetching

def exclusion_reason(record):
    """Why a pull request record is left out of the measures, or None."""
    if str(record.get("authorType") or "").lower() == "bot":
        return "bot"
    labels = record.get("labels")
    if isinstance(labels, list) and any(isinstance(item, str) and item.lower() in EXCLUDED_LABELS for item in labels):
        return "report-output"
    return None


def _api(gh, path):
    try:
        return json.loads(gh(["api", "-H", "Accept: application/vnd.github+json", path]))
    except ValueError:
        raise fetch_artifacts.FetchError("the API reply is not JSON")


def _text(value, limit):
    return value[:limit] if isinstance(value, str) else ""


def _count(value):
    return value if isinstance(value, int) and not isinstance(value, bool) and value >= 0 else None


def first_review_time(repo, number, author, closed, gh):
    """Time of the earliest review by someone other than the author, a bot or a pending review. None if none."""
    best = None
    for page in range(1, MAX_REVIEW_PAGES + 1):
        data = _api(gh, "repos/{}/pulls/{}/reviews?per_page={}&page={}".format(repo, number, PAGE_SIZE, page))
        if not isinstance(data, list):
            raise fetch_artifacts.FetchError("the review list is not a list")
        for review in data:
            user = review.get("user") if isinstance(review, dict) else None
            if not isinstance(user, dict) or str(review.get("state") or "").upper() == "PENDING":
                continue
            if str(user.get("type") or "").lower() == "bot" or str(user.get("login") or "").lower() == author:
                continue
            moment = fetch_artifacts.parse_time(review.get("submitted_at"))
            if moment is not None and moment <= closed:
                best = moment if best is None else min(best, moment)
        if best is not None or len(data) < PAGE_SIZE:
            break
    return best


def fetch_pull_requests(repo, days, now=None, gh=fetch_artifacts.run_gh, log=None,
                        max_pages=MAX_PAGES, max_detail=MAX_DETAIL):
    """Return the pull request document for the closed pull requests of the window."""
    log = log or (lambda message: print(message, file=sys.stderr))
    if not fetch_artifacts.REPO_PATTERN.match(repo or ""):
        raise DeliveryError("repository must look like <owner>/<repo>")
    if not isinstance(days, int) or isinstance(days, bool) or not 1 <= days <= 90:
        raise DeliveryError("days must be a whole number from 1 to 90")
    now = now or datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)
    cutoff = now - datetime.timedelta(days=days)

    records, authors = [], {}
    truncated, done = False, False
    for page in range(1, max_pages + 1):
        data = _api(gh, "repos/{}/pulls?state=closed&sort=updated&direction=desc&per_page={}&page={}"
                    .format(repo, PAGE_SIZE, page))
        if not isinstance(data, list):
            raise fetch_artifacts.FetchError("the pull request list is not a list")
        for item in data:
            if not isinstance(item, dict):
                continue
            updated = fetch_artifacts.parse_time(item.get("updated_at"))
            if updated is not None and updated < cutoff:
                done = True
                break
            created = fetch_artifacts.parse_time(item.get("created_at"))
            closed = fetch_artifacts.parse_time(item.get("closed_at"))
            number = _count(item.get("number"))
            if number is None or created is None or closed is None or closed < cutoff or closed > now:
                continue
            user = item.get("user") if isinstance(item.get("user"), dict) else {}
            head = item.get("head") if isinstance(item.get("head"), dict) else {}
            head_repo = head.get("repo") if isinstance(head.get("repo"), dict) else {}
            labels = [_text(label.get("name"), 50) for label in (item.get("labels") or [])[:MAX_LABELS]
                      if isinstance(label, dict)]
            repo_id = str(head_repo.get("id")) if _count(head_repo.get("id")) is not None else ""
            merged = fetch_artifacts.parse_time(item.get("merged_at"))
            records.append({
                "number": number,
                "createdAt": created.strftime("%Y-%m-%dT%H:%M:%SZ"),
                "closedAt": closed.strftime("%Y-%m-%dT%H:%M:%SZ"),
                "mergedAt": merged.strftime("%Y-%m-%dT%H:%M:%SZ") if merged else None,
                "draft": item.get("draft") is True,
                "authorType": _text(user.get("type"), 32) or "unknown",
                "labels": [label for label in labels if label],
                "headRef": _text(head.get("ref"), 255),
                "headRepositoryId": repo_id,
                "additions": None, "deletions": None, "changedFiles": None,
                "firstReviewAt": None, "reviewsChecked": False,
            })
            authors[number] = _text(user.get("login"), 100).lower()
        if done:
            break
        if len(data) < PAGE_SIZE:
            done = True
            break
    if not done:
        truncated = True
        log("::warning title=EIP delivery metrics::The list of closed pull requests stopped at {} entries; older "
            "pull requests in the window are not reported.".format(max_pages * PAGE_SIZE))

    records.sort(key=lambda r: (r["closedAt"], r["number"]), reverse=True)
    candidates = [r for r in records if exclusion_reason(r) is None]
    detailed = candidates[:max_detail]
    if len(candidates) > max_detail:
        log("::warning title=EIP delivery metrics::Size and review times are read for the newest {} of {} pull "
            "requests; the rest count towards lead time and merge rate only.".format(max_detail, len(candidates)))
    failures, warned = 0, False
    for index, record in enumerate(detailed):
        if failures >= MAX_DETAIL_FAILURES:
            log("::warning title=EIP delivery metrics::Reading stopped after {} failures in a row; the remaining {} pull "
                "requests are reported without size or review time.".format(MAX_DETAIL_FAILURES, len(detailed) - index))
            break
        number = record["number"]
        try:
            single = _api(gh, "repos/{}/pulls/{}".format(repo, number))
            if not isinstance(single, dict):
                raise fetch_artifacts.FetchError("the pull request is not an object")
            additions, deletions, files = (_count(single.get(key)) for key in ("additions", "deletions", "changed_files"))
            if additions is not None and deletions is not None and files is not None:
                record["additions"], record["deletions"], record["changedFiles"] = additions, deletions, files
            closed = fetch_artifacts.parse_time(record["closedAt"])
            review = first_review_time(repo, number, authors.get(number, ""), closed, gh)
            record["firstReviewAt"] = review.strftime("%Y-%m-%dT%H:%M:%SZ") if review else None
            record["reviewsChecked"] = True
            failures = 0
        except fetch_artifacts.FetchError as error:
            failures += 1
            if not warned:
                warned = True
                log("::warning title=EIP delivery metrics::A pull request could not be read ({}); it is reported "
                    "without size or review time.".format(str(error)[:120]))
    records.sort(key=lambda r: r["number"])
    return {
        "schemaVersion": SCHEMA_VERSION,
        "repository": repo,
        "windowDays": days,
        "fetchedAt": now.strftime("%Y-%m-%dT%H:%M:%SZ"),
        "listTruncated": truncated,
        "detailLimit": max_detail,
        "pullRequests": records,
    }


# ------------------------------------------------------------------------------------------------- reading

def load_pull_requests(path, now, days):
    """Read the pull request document. Returns (records, meta) with records limited to the window."""
    data, error = aggregate.read_json_file(path, MAX_PRS_BYTES)
    if error is not None:
        raise DeliveryError("the pull request file is {}".format("missing" if error == "missing" else "not usable"))
    if aggregate.schema_major(aggregate.ci_get(data, "schemaVersion")) != PULL_REQUESTS_SCHEMA_MAJOR:
        raise DeliveryError("the pull request file has an unsupported schema version")
    items = aggregate.ci_get(data, "pullRequests")
    if not isinstance(items, list):
        raise DeliveryError("the pull request file has no pullRequests list")
    cutoff = now - datetime.timedelta(days=days)
    records, skipped = [], {}
    for item in items[:MAX_PULL_REQUESTS]:
        if not isinstance(item, dict):
            skipped["invalid"] = skipped.get("invalid", 0) + 1
            continue
        number = aggregate.as_int(item.get("number"))
        created = aggregate.parse_timestamp(item.get("createdAt"))
        closed = aggregate.parse_timestamp(item.get("closedAt"))
        merged = aggregate.parse_timestamp(item.get("mergedAt")) if item.get("mergedAt") else None
        if number is None or created is None or closed is None or closed < created:
            skipped["invalid"] = skipped.get("invalid", 0) + 1
            continue
        if closed < cutoff or closed > now + datetime.timedelta(days=1):
            skipped["outside-window"] = skipped.get("outside-window", 0) + 1
            continue
        review = aggregate.parse_timestamp(item.get("firstReviewAt")) if item.get("firstReviewAt") else None
        labels = item.get("labels")
        record = {
            "number": number, "created": created, "closed": closed, "merged": merged,
            "authorType": aggregate.as_text(item.get("authorType"), 32) or "unknown",
            "labels": [aggregate.as_text(x, 50) for x in labels[:MAX_LABELS] if aggregate.as_text(x, 50)]
            if isinstance(labels, list) else [],
            "group": (aggregate.as_text(item.get("headRepositoryId"), 20) or "", aggregate.as_text(item.get("headRef"), 255) or ""),
            "additions": aggregate.as_int(item.get("additions")), "deletions": aggregate.as_int(item.get("deletions")),
            "files": aggregate.as_int(item.get("changedFiles")),
            "review": review if review and created <= review <= closed else None,
            "reviewsChecked": item.get("reviewsChecked") is True,
        }
        record["excluded"] = exclusion_reason(record)
        records.append(record)
    over = max(0, len(items) - MAX_PULL_REQUESTS)
    meta = {"skipped": skipped, "overLimit": over, "listTruncated": data.get("listTruncated") is True if isinstance(data, dict) else False,
            "repository": aggregate.as_text(aggregate.ci_get(data, "repository"), 140)}
    return records, meta


def safe_event_file(root, relative):
    """Resolve an event file below root. The path is relative, has no '..', and is a regular, non-link file."""
    if not isinstance(relative, str) or not EVENT_PATH.match(relative) or relative.startswith("/") \
            or any(part in ("", ".", "..") for part in relative.split("/")):
        raise DeliveryError("an events path must be a relative path of letters, digits, '.', '_', '-' and '/', without '..'")
    if not root:
        raise DeliveryError("--events-root is needed with an events file")
    full = os.path.join(root, relative)
    if not fetch_artifacts.inside(full, root):
        raise DeliveryError("an events path must stay inside the checkout")
    return full


def load_events(path, key, fields):
    """Read an events file: {"schemaVersion": "1.x", "<key>": [ {...}, ... ]}. Returns (entries, invalid).

    fields maps an output name to (source key, parser); entries hold the parsed fields. Entries that lack a required field
    are counted and left out; the first entry for an id wins.
    """
    data, error = aggregate.read_json_file(path, MAX_EVENTS_BYTES)
    if error is not None:
        raise DeliveryError("the {} file is {}".format(key, "missing" if error == "missing" else "not a readable JSON object"))
    if aggregate.schema_major(aggregate.ci_get(data, "schemaVersion")) != EVENTS_SCHEMA_MAJOR:
        raise DeliveryError("the {} file needs schemaVersion 1.x".format(key))
    items = aggregate.ci_get(data, key)
    if not isinstance(items, list):
        raise DeliveryError("the {} file has no {} list".format(key, key))
    entries, seen, invalid = [], set(), 0
    for item in items[:MAX_EVENTS]:
        entry = {}
        for field, (source, parser) in fields.items():
            entry[field] = parser(aggregate.ci_get(item, source)) if isinstance(item, dict) else None
        if entry.get("id") is None or entry.get("at") is None or entry["id"] in seen \
                or (key == "deployments" and entry.get("status") not in ("success", "failure")):
            invalid += 1
            continue
        seen.add(entry["id"])
        entries.append(entry)
    invalid += max(0, len(items) - MAX_EVENTS)
    return entries, invalid


def _id(value):
    return aggregate.as_text(value, 64)


def _status(value):
    text = aggregate.as_text(value, 16)
    return text.lower() if text else None


def load_deployments(path):
    return load_events(path, "deployments", {
        "id": ("id", _id), "at": ("deployedAt", aggregate.parse_timestamp), "status": ("status", _status),
        "environment": ("environment", lambda v: (aggregate.as_text(v, 64) or "production").lower())})


def load_incidents(path):
    return load_events(path, "incidents", {
        "id": ("id", _id), "at": ("startedAt", aggregate.parse_timestamp), "deploymentId": ("deploymentId", _id)})


# --------------------------------------------------------------------------------------------- computation

def window_weeks(first, last):
    first = max(first, last - datetime.timedelta(weeks=aggregate.MAX_WEEKS - 1))
    weeks, day = [], first
    while day <= last:
        weeks.append(day)
        day += datetime.timedelta(weeks=1)
    return weeks


def hours(delta):
    return delta.total_seconds()


def size_bucket(lines):
    for name, limit in SIZE_BUCKETS:
        if limit is None or lines <= limit:
            return name
    return SIZE_BUCKETS[-1][0]


def pr_measures(prs):
    """Distributions over the pull requests that are analysed (not excluded)."""
    merged = [p for p in prs if p["merged"]]
    lead = [hours(p["merged"] - p["created"]) for p in merged if p["merged"] >= p["created"]]
    review = [hours(p["review"] - p["created"]) for p in prs if p["review"]]
    sized = [p for p in prs if p["additions"] is not None and p["deletions"] is not None]
    lines = [p["additions"] + p["deletions"] for p in sized]
    files = [p["files"] for p in sized if p["files"] is not None]
    return merged, lead, review, lines, files, sized


def deployment_section(deployments, incidents, now, days, environment):
    """Deployment frequency and change failure rate from supplied events. Either input may be None."""
    cutoff = now - datetime.timedelta(days=days)
    out = {"deploymentsProvided": deployments is not None, "incidentsProvided": incidents is not None,
           "environment": environment, "deployments": None, "incidents": None}
    weekly = {}
    in_window = []
    if deployments is not None:
        in_window = [d for d in deployments[0] if d["environment"] == environment and cutoff <= d["at"] <= now]
        success = [d for d in in_window if d["status"] == "success"]
        for d in success:
            week = aggregate.week_start(d["at"])
            weekly[week] = weekly.get(week, 0) + 1
        out["deployments"] = {
            "total": len(in_window), "succeeded": len(success), "failed": len(in_window) - len(success),
            "perWeek": round(len(success) / (days / 7.0), 1), "invalid": deployments[1]}
    if incidents is not None:
        listed = [i for i in incidents[0] if cutoff <= i["at"] <= now]
        ids = {d["id"] for d in in_window}
        linked = [i for i in listed if i["deploymentId"] in ids]
        out["incidents"] = {"inWindow": len(listed), "linkedToDeployments": len(linked),
                            "notLinked": len(listed) - len(linked), "invalid": incidents[1]}
    rate = None
    if deployments is not None and incidents is not None:
        linked_ids = {i["deploymentId"] for i in listed if i["deploymentId"]}
        failed = [d for d in in_window if d["status"] == "failure" or d["id"] in linked_ids]
        out["deployments"]["causedFailure"] = len(failed)
        rate = ratio(len(failed), len(in_window))
    out["changeFailureRate"] = rate
    return out, weekly


def dora_coverage(delivery):
    have_d, have_i = delivery["deploymentsProvided"], delivery["incidentsProvided"]
    return [
        {"key": "deploymentFrequency", "name": "Deployment frequency",
         "status": "covered" if have_d else "not covered",
         "basis": "Successful deployments from the deployment events you supply." if have_d else
         "Not measured. Supply deployment events to add it."},
        {"key": "leadTimeForChanges", "name": "Lead time for changes", "status": "proxy",
         "basis": "Pull request lead time (opened to merged) is reported. The DORA measure runs from commit to "
                  "running in production and is not measured."},
        {"key": "changeFailureRate", "name": "Change failure rate",
         "status": "covered" if have_d and have_i else "not covered",
         "basis": "Deployments that failed or have a linked incident, over all deployments, from the events you supply."
         if have_d and have_i else "Not measured. Supply deployment and incident events to add it."},
        {"key": "failedDeploymentRecoveryTime", "name": "Failed deployment recovery time", "status": "not covered",
         "basis": "Not measured, also when incident events are supplied."},
    ]


def compute(prs, pr_meta, runs, run_skips, now, days, deployments=None, incidents=None, environment="production"):
    """Return the delivery report data."""
    analysed = [p for p in prs if not p["excluded"]]
    excluded = {}
    for p in prs:
        if p["excluded"]:
            excluded[p["excluded"]] = excluded.get(p["excluded"], 0) + 1
    for code, count in pr_meta["skipped"].items():
        excluded[code] = excluded.get(code, 0) + count

    merged, lead, review, lines, files, sized = pr_measures(analysed)
    closed_unmerged = len(analysed) - len(merged)

    # Join runs to pull requests by the number that fetch recorded, else by head repository and branch.
    by_number = {p["number"]: p for p in prs}
    by_group = {}
    for p in prs:
        if p["group"][1]:
            by_group.setdefault(p["group"], []).append(p)
    last_run, kept_runs, dropped_runs, unmatched = {}, [], 0, 0
    for run in runs:
        owner = by_number.get(run.pr_number) if run.pr_number is not None else None
        if owner is None and run.group is not None and by_group.get(run.group):
            owner = max(by_group[run.group], key=lambda p: p["number"])
        if owner is None:
            unmatched += 1
            kept_runs.append(run)
            continue
        if owner["excluded"]:
            dropped_runs += 1
            continue
        kept_runs.append(run)
        current = last_run.get(owner["number"])
        if current is None or (run.moment, str(run.key)) > (current.moment, str(current.key)):
            last_run[owner["number"]] = run
    passed = sum(1 for run in kept_runs if run.gate_passed)
    judged = [(p, last_run[p["number"]]) for p in analysed if p["number"] in last_run]
    active = [run.active for _, run in judged]
    suppressed_total = sum(run.suppressed for _, run in judged)
    findings_total = sum(run.active + run.suppressed for _, run in judged)

    buckets = {name: 0 for name, _ in SIZE_BUCKETS}
    for p in sized:
        buckets[size_bucket(p["additions"] + p["deletions"])] += 1

    delivery, event_weeks = deployment_section(deployments, incidents, now, days, environment)

    # Weeks.
    marks = [aggregate.week_start(p["closed"]) for p in analysed] + [run.week for run in kept_runs] + list(event_weeks)
    weeks = []
    if marks:
        for day in window_weeks(min(marks), max(marks)):
            week_prs = [p for p in analysed if aggregate.week_start(p["closed"]) == day]
            week_merged, week_lead, week_review, week_lines, _, _ = pr_measures(week_prs)
            week_runs = [run for run in kept_runs if run.week == day]
            week_pairs = [(p, last_run[p["number"]]) for p in week_prs if p["number"] in last_run]
            week_findings = sum(r.active + r.suppressed for _, r in week_pairs)
            row = {
                "weekStart": day.isoformat(),
                "merged": len(week_merged), "closedUnmerged": len(week_prs) - len(week_merged),
                "mergeRate": ratio(len(week_merged), len(week_prs)),
                "leadTimeHours": distribution(week_lead, 3600), "firstReviewHours": distribution(week_review, 3600),
                "sizeLines": distribution(week_lines),
                "runs": len(week_runs), "gatePassRate": ratio(sum(1 for r in week_runs if r.gate_passed), len(week_runs)),
                "findingsPerPullRequest": distribution([r.active for _, r in week_pairs]),
                "suppressionRate": ratio(sum(r.suppressed for _, r in week_pairs), week_findings),
            }
            if delivery["deploymentsProvided"]:
                row["deployments"] = event_weeks.get(day, 0)
            weeks.append(row)

    return {
        "schemaVersion": SCHEMA_VERSION,
        "generatedAt": now.strftime("%Y-%m-%dT%H:%M:%SZ"),
        "windowDays": days,
        "pullRequests": {
            "analysed": len(analysed), "merged": len(merged), "closedUnmerged": closed_unmerged,
            "excluded": [{"reason": code, "pullRequests": excluded[code]} for code in EXCLUDE_REASONS if code in excluded],
            "withSize": len(sized), "withReviewCheck": sum(1 for p in analysed if p["reviewsChecked"]),
            "listTruncated": pr_meta["listTruncated"], "overLimit": pr_meta["overLimit"],
        },
        "leadTimeHours": distribution(lead, 3600),
        "firstReviewHours": dict(distribution(review, 3600), checked=sum(1 for p in analysed if p["reviewsChecked"]),
                                 reviewedShare=ratio(len(review), sum(1 for p in analysed if p["reviewsChecked"]))),
        "size": {"lines": distribution(lines), "files": distribution(files), "withSize": len(sized),
                 "buckets": [{"bucket": name, "upToLines": limit, "pullRequests": buckets[name]}
                             for name, limit in SIZE_BUCKETS]},
        "mergeRate": {"merged": len(merged), "closed": len(analysed), "rate": ratio(len(merged), len(analysed))},
        "gate": {"runs": len(kept_runs), "passed": passed, "passRate": ratio(passed, len(kept_runs)),
                 "runsWithoutPullRequest": unmatched, "runsOfExcludedPullRequests": dropped_runs},
        "suppression": {"suppressed": suppressed_total, "findings": findings_total,
                        "rate": ratio(suppressed_total, findings_total), "pullRequests": len(judged)},
        "findingsPerPullRequest": dict(distribution(active), total=sum(active), pullRequests=len(judged)),
        "weeks": weeks,
        "deliveryEvents": delivery,
        "dora": dora_coverage(delivery),
        "runs": {"analysed": len(runs), "skipped": [{"reason": code, "runs": run_skips[code]}
                                                   for code in aggregate.SKIP_REASONS if code in run_skips]},
    }


def build(runs_dir, prs_path, out_dir, days, now, title, repository, deployments_path=None, incidents_path=None,
          events_root=None, environment="production"):
    import render_delivery
    prs, meta = load_pull_requests(prs_path, now, days)
    runs, skipped, _, _ = aggregate.load_runs(runs_dir, now, days)
    deployments = incidents = None
    if deployments_path:
        deployments = load_deployments(safe_event_file(events_root, deployments_path))
    if incidents_path:
        incidents = load_incidents(safe_event_file(events_root, incidents_path))
    environment = (environment or "production").strip().lower()
    report = compute(prs, meta, runs, skipped, now, days, deployments, incidents, environment)
    os.makedirs(out_dir, exist_ok=True)
    outputs = {
        "delivery-metrics.md": render_delivery.render_markdown(report, title, repository),
        "delivery-metrics.html": render_delivery.render_html_page(report, title, repository),
        "delivery.json": json.dumps(report, indent=2, sort_keys=True) + "\n",
    }
    for name, text in outputs.items():
        with open(os.path.join(out_dir, name), "w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
    return report


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    fetch = sub.add_parser("fetch-prs", help="list closed pull requests of the window with their size and first review")
    fetch.add_argument("--repo", required=True)
    fetch.add_argument("--days", type=int, default=28)
    fetch.add_argument("--dest", required=True)
    fetch.add_argument("--now", default=None)

    make = sub.add_parser("build", help="compute the measures and write the reports")
    make.add_argument("--runs", required=True)
    make.add_argument("--prs", required=True)
    make.add_argument("--out", required=True)
    make.add_argument("--days", type=int, default=28)
    make.add_argument("--now", default=None)
    make.add_argument("--title", default="Delivery metrics")
    make.add_argument("--repository", default=None)
    make.add_argument("--deployments", default=None, help="path of a deployment events JSON file, relative to --events-root")
    make.add_argument("--incidents", default=None, help="path of an incident events JSON file, relative to --events-root")
    make.add_argument("--events-root", default=None)
    make.add_argument("--environment", default="production")

    args = parser.parse_args(argv)
    now = None
    if args.now:
        now = aggregate.parse_timestamp(args.now)
        if now is None:
            raise SystemExit("--now must be an ISO 8601 timestamp such as 2026-01-05T09:00:00Z")
    if not 1 <= args.days <= 90:
        raise SystemExit("--days must be from 1 to 90")
    now = now or datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)

    if args.command == "fetch-prs":
        try:
            doc = fetch_pull_requests(args.repo, args.days, now)
            parent = os.path.dirname(os.path.abspath(args.dest))
            os.makedirs(parent, exist_ok=True)
            fetch_artifacts.write_new_file(args.dest, (json.dumps(doc, indent=2, sort_keys=True) + "\n").encode("utf-8"))
        except (DeliveryError, fetch_artifacts.FetchError, OSError) as error:
            print("::error title=EIP delivery metrics::{} (the token needs pull-requests: read)".format(str(error)[:200]),
                  file=sys.stderr)
            return 1
        print("Fetched {} closed pull requests.".format(len(doc["pullRequests"])))
        return 0

    try:
        report = build(args.runs, args.prs, args.out, args.days, now, args.title, args.repository,
                       args.deployments, args.incidents, args.events_root, args.environment)
    except DeliveryError as error:
        print("::error title=EIP delivery metrics::{}".format(str(error)[:200]), file=sys.stderr)
        return 1
    print("Wrote delivery metrics for {} pull requests to {}".format(report["pullRequests"]["analysed"], args.out))
    return 0


if __name__ == "__main__":
    sys.exit(main())
