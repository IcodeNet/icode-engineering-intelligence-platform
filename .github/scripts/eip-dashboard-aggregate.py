#!/usr/bin/env python3
"""Gather the dashboard records of many repositories into one dataset (eip-dashboard-aggregate.yml).

Subcommands:
  plan    check the repository list and print the owner and the repository names for the App token
  fetch   for each repository, list the completed runs of the review workflow in the window, download only the
          ``<prefix>-dashboard-record`` artefacts of those runs, validate each record and write the accepted ones to
          ``<dest>/<owner>/<repo>/<runId>-<attempt>.json``; refusals go to the job summary with a reason. It also
          lists the newest runs of the review workflow in the window, in any status, and writes them to
          ``<dest>/<owner>/<repo>/runs.json``
  merge   validate the staged records and run lists again, copy them into the output folder and write ``index.json``,
          with the outcomes of each repository and of the fleet over the records of the last ``--days`` days

Records are untrusted data; docs/dashboard-aggregate.md lists the caps and checks. Nothing in a record is run,
opened or fetched. Python 3 standard library plus ``gh`` (REST only).
"""
import argparse
import datetime
import io
import json
import math
import os
import re
import stat
import subprocess
import sys
import unicodedata
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
SCHEMA_PATH = HERE.parent.parent / "schemas" / "dashboard-record.schema.json"
MEMBER = "dashboard-record.json"
RECORD_CAP = 2 * 1024 * 1024
ZIP_OVERHEAD = 64 * 1024
MAX_REPOS = 100
MAX_RECORDS_PER_REPO = 200
MAX_RECORDS = 2000
MAX_DETAILS = 10000
MAX_MAP_ENTRIES = 500
MAX_STRING = 4000
MAX_ATTEMPT = 100
PAGE_SIZE = 100
MAX_PAGES = 10
REPO_PATTERN = re.compile(r"^(?!\.{1,2}/)[A-Za-z0-9._-]{1,100}/(?!\.{1,2}\Z)[A-Za-z0-9._-]{1,100}\Z")
PREFIX_PATTERN = re.compile(r"^[A-Za-z0-9._-]{1,64}\Z")
WORKFLOW_PATTERN = re.compile(r"^[A-Za-z0-9._-]{1,100}\.ya?ml\Z")
OUTPUT_PATTERN = re.compile(r"^(?!\.)[A-Za-z0-9_-][A-Za-z0-9._-]{0,63}(/(?!\.)[A-Za-z0-9._-]{1,64}){0,3}\Z")
FILE_PATTERN = re.compile(r"^([0-9]{1,20})-([0-9]{1,3})\.json\Z")
ID_PATTERN = re.compile(r"^[0-9]{1,20}\Z")
DATE_TIME = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})\Z")
DROPPED = ("Cc", "Cf", "Zl", "Zp", "Cs", "Co", "Cn")
SHA_PATTERN = re.compile(r"^[0-9a-f]{40}\Z")
MAX_INT = 10 ** 9
SKEW = datetime.timedelta(minutes=10)
ENUMS = {"event": ("pull_request", "merge_group", "other"), "riskTier": ("Low", "Medium", "High", "Critical")}
GATE_RESULTS = {"pass": True, "fail": False, "advisory": None}
KINDS = ("default-branch", "merge-queue", "pull-request", "fork", "other")
FILE_CAP = 4 * RECORD_CAP
RUNS_FILE = "runs.json"
MAX_RECENT_RUNS = 50
RUNS_CAP = 256 * 1024
RUN_STATUSES = {"queued": "queued", "requested": "queued", "pending": "queued", "waiting": "queued",
                "in_progress": "in_progress", "completed": "completed"}
CONCLUSIONS = ("success", "failure", "cancelled", "timed_out", "startup_failure", "neutral", "skipped",
               "action_required", "stale")
FAILURES = ("failure", "cancelled", "timed_out", "startup_failure")
RUN_KEYS = ("id", "attempt", "status", "conclusion", "createdAt", "updatedAt")
RUNS_KEYS = ("schemaVersion", "repository", "listedAt", "days", "capped", "runs")
INDEX_VERSION = "1.1"
DEFAULT_DAYS = 30
MAX_OUTCOME_FINDINGS = 50
MAX_CURRENCIES = 10
CURRENCY_PATTERN = re.compile(r"^[A-Z]{3}\Z")
SEVERITIES = ("Info", "Minor", "Major", "Blocker")
# Outcome of a caught finding, judged from the last run of its pull request; the order is the order of precedence when
# the last run lists the same fingerprint more than once.
OUTCOMES = ("open", "dismissed", "silenced", "other", "fixed")
# The record's suppression values and the outcome each gives; a value outside this map counts as "other".
SUPPRESSION_OUTCOMES = {None: "open", "decision": "dismissed", "policy": "silenced", "inline": "silenced"}
OUTCOME_COUNTS = ("pullRequests", "pullRequestsWithoutDetails", "caught", "fixed", "dismissed", "silenced", "other",
                  "open", "noFingerprint", "reviewEstimates", "reviewMinutes", "aiRuns", "aiCostUnknown")


class AggregateError(Exception):
    """A listing failed or an argument is invalid."""


class Refused(Exception):
    """A record or artefact is refused; the message is the reason code."""


class GhClient:
    """Reads the GitHub REST API through gh. GH_TOKEN is read by gh."""

    def _run(self, path):
        try:
            done = subprocess.run(["gh", "api", "-H", "Accept: application/vnd.github+json", path],
                                  capture_output=True, check=False, timeout=120)
        except (OSError, subprocess.TimeoutExpired) as error:
            raise AggregateError("gh could not run: {}".format(type(error).__name__))
        if done.returncode != 0:
            detail = done.stderr.decode("utf-8", "replace").strip().replace("\n", " ")[:200]
            raise AggregateError(detail or "gh exited with status {}".format(done.returncode))
        return done.stdout

    def get_json(self, path):
        try:
            return json.loads(self._run(path))
        except ValueError:
            raise AggregateError("the answer is not JSON")

    def get_bytes(self, path):
        return self._run(path)


def parse_repos(text):
    """Return the sorted, distinct repositories of a newline list; blank lines and '#' comments are ignored."""
    repos = []
    for line in (text or "").splitlines():
        line = line.split("#", 1)[0].strip()
        if not line:
            continue
        if not REPO_PATTERN.match(line):
            raise AggregateError("'{}' is not <owner>/<repo>".format(clean(line)[:120]))
        if line.lower() not in (r.lower() for r in repos):
            repos.append(line)
    if not repos:
        raise AggregateError("the repository list is empty")
    if len(repos) > MAX_REPOS:
        raise AggregateError("the repository list has more than {} entries".format(MAX_REPOS))
    if len({r.split("/")[0].lower() for r in repos}) != 1:
        raise AggregateError("every repository must have the same owner, the account the App is installed on")
    return sorted(repos, key=str.lower)


def clean(text):
    """Remove invisible, bidirectional and control characters; whitespace controls become a space."""
    out = []
    for ch in text:
        if ch in "\t\n\r\v\f\x85  ":
            out.append(" ")
        elif unicodedata.category(ch) not in DROPPED:
            out.append(ch)
    return "".join(out)


def _types_of(spec):
    value = spec.get("type")
    return value if isinstance(value, list) else [value] if value else []


def _matches(value, kind):
    if kind == "null":
        return value is None
    if kind == "boolean":
        return isinstance(value, bool)
    if kind == "integer":
        return isinstance(value, int) and not isinstance(value, bool)
    if kind == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)
    if kind == "string":
        return isinstance(value, str)
    if kind == "array":
        return isinstance(value, list)
    if kind == "object":
        return isinstance(value, dict)
    return False


def check(value, spec, schema, where):
    """Validate value against a schema node and return its projection (unknown properties dropped, strings cleaned)."""
    if "$ref" in spec:
        spec = schema["$defs"][spec["$ref"].rsplit("/", 1)[1]]
    kinds = _types_of(spec)
    if kinds and not any(_matches(value, k) for k in kinds):
        raise Refused("schema:{}:type".format(where))
    if isinstance(value, (int, float)) and not isinstance(value, bool) and not 0 <= value <= MAX_INT:
        raise Refused("schema:{}:range".format(where))
    if isinstance(value, str):
        if len(value) > MAX_STRING:
            raise Refused("schema:{}:too-long".format(where))
        if "pattern" in spec and not re.search(spec["pattern"], value):
            raise Refused("schema:{}:pattern".format(where))
        if spec.get("format") == "date-time" and not valid_time(value):
            raise Refused("schema:{}:date-time".format(where))
        return clean(value)
    if isinstance(value, list):
        if len(value) > MAX_DETAILS:
            raise Refused("schema:{}:too-many".format(where))
        return [check(item, spec.get("items", {}), schema, "{}[{}]".format(where, i)) for i, item in enumerate(value)]
    if isinstance(value, dict):
        props = spec.get("properties")
        for name in spec.get("required", []):
            if name not in value:
                raise Refused("schema:{}.{}:required".format(where, name))
        if props is not None:
            return {k: check(v, props[k], schema, "{}.{}".format(where, k)) for k, v in value.items() if k in props}
        extra = spec.get("additionalProperties")
        if isinstance(extra, dict):
            if len(value) > MAX_MAP_ENTRIES:
                raise Refused("schema:{}:too-many".format(where))
            out = {}
            for k, v in value.items():
                key = clean(k)
                if not key or len(key) > 200 or key in out:
                    raise Refused("schema:{}:key".format(where))
                out[key] = check(v, extra, schema, "{}.*".format(where))
            return out
        return {}
    return value


def parse_time(value):
    """Return an aware datetime for an ISO 8601 time with a zone, or None."""
    if not isinstance(value, str) or not DATE_TIME.match(value):
        return None
    try:
        return datetime.datetime.fromisoformat(re.sub(r"\.\d+", "", value).replace("Z", "+00:00"))
    except ValueError:
        return None


def valid_time(value):
    return parse_time(value) is not None


def run_event(event):
    """Map a workflow run event to the record's event."""
    return "pull_request" if event in ("pull_request", "pull_request_target") else \
        "merge_group" if event == "merge_group" else "other"


def _no_duplicates(pairs):
    seen = {}
    for key, value in pairs:
        if key in seen:
            raise Refused("duplicate-key")
        seen[key] = value
    return seen


def _no_constants(name):
    raise Refused("not-json")


def validate_record(data, source, schema):
    """Return the cleaned record, or raise Refused with a reason code.

    source is what the Actions API says about the run: repository, runId, latestAttempt, runCreatedAt,
    runUpdatedAt, headSha and event. The record must agree with it."""
    if len(data) > RECORD_CAP:
        raise Refused("too-large")
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError:
        raise Refused("not-utf8")
    try:
        record = json.loads(text, object_pairs_hook=_no_duplicates, parse_constant=_no_constants)
    except (ValueError, RecursionError):
        raise Refused("not-json")
    if not isinstance(record, dict):
        raise Refused("not-an-object")
    version = record.get("schemaVersion")
    if not isinstance(version, str) or not re.match(r"^1\.[0-9]+\Z", version):
        raise Refused("schema-version")
    cleaned = check(record, schema, schema, "$")
    for key, allowed in ENUMS.items():
        if cleaned[key] not in allowed:
            raise Refused("schema:$.{}:enum".format(key))
    gate = cleaned["gate"]
    if gate["result"] not in GATE_RESULTS or GATE_RESULTS[gate["result"]] not in (None, gate["gatePassed"]):
        raise Refused("schema:$.gate.result:enum")
    if not isinstance(cleaned.get("repository"), str) or cleaned["repository"].lower() != source["repository"].lower():
        raise Refused("repository-mismatch")
    if cleaned.get("runId") != source["runId"]:
        raise Refused("run-mismatch")
    attempt = cleaned.get("runAttempt")
    if not isinstance(attempt, int) or not 1 <= attempt <= min(source["latestAttempt"], MAX_ATTEMPT):
        raise Refused("attempt-invalid")
    if cleaned["event"] != source["event"]:
        raise Refused("event-mismatch")
    if cleaned.get("headSha") != source["headSha"] and (cleaned["event"] != "other" or cleaned.get("headSha") is not None):
        raise Refused("head-sha-mismatch")
    when, start, end = (parse_time(cleaned["timestamp"]), parse_time(source["runCreatedAt"]),
                        parse_time(source["runUpdatedAt"]))
    if start is None or end is None or not start - SKEW <= when <= end + SKEW:
        raise Refused("timestamp-outside-run")
    return cleaned


def source_ok(source):
    """True when a stored source block has the shape list_runs gives it."""
    return (isinstance(source, dict) and isinstance(source.get("repository"), str)
            and REPO_PATTERN.match(source["repository"]) and isinstance(source.get("runId"), str)
            and ID_PATTERN.match(source["runId"]) and isinstance(source.get("latestAttempt"), int)
            and not isinstance(source["latestAttempt"], bool) and source["latestAttempt"] >= 1
            and parse_time(source.get("runCreatedAt")) is not None and parse_time(source.get("runUpdatedAt")) is not None
            and isinstance(source.get("headSha"), str) and SHA_PATTERN.match(source["headSha"])
            and source.get("event") in ENUMS["event"] and source.get("kind") in KINDS
            and (source.get("headRepository") is None or (isinstance(source["headRepository"], str)
                                                          and REPO_PATTERN.match(source["headRepository"])))
            and (source.get("headBranch") is None or (isinstance(source["headBranch"], str)
                                                      and 0 < len(source["headBranch"]) <= 255)))


def extract_member(archive):
    """Return the bytes of the single dashboard-record.json member, or raise Refused."""
    if len(archive) > RECORD_CAP + ZIP_OVERHEAD:
        raise Refused("archive-too-large")
    try:
        zf = zipfile.ZipFile(io.BytesIO(archive))
    except zipfile.BadZipFile:
        raise Refused("not-a-zip")
    with zf:
        infos = zf.infolist()
        if len(infos) != 1 or infos[0].filename != MEMBER:
            raise Refused("unexpected-members")
        if stat.S_ISLNK(infos[0].external_attr >> 16):
            raise Refused("symlink-member")
        if infos[0].file_size > RECORD_CAP:
            raise Refused("too-large")
        try:
            with zf.open(infos[0]) as handle:
                data = handle.read(RECORD_CAP + 1)
        except (zipfile.BadZipFile, RuntimeError, OSError, EOFError):
            raise Refused("not-a-zip")
    if len(data) > RECORD_CAP:
        raise Refused("too-large")
    return data


def list_pages(gh, path, key, capped):
    """Yield the items of a paged listing, at most MAX_PAGES pages; appends key to capped when the cap ends it."""
    for page in range(1, MAX_PAGES + 1):
        data = gh.get_json("{}&per_page={}&page={}".format(path, PAGE_SIZE, page))
        items = data.get(key) if isinstance(data, dict) else None
        if not isinstance(items, list):
            raise AggregateError("the listing has no {}".format(key))
        for item in items:
            if isinstance(item, dict):
                yield item
        if len(items) < PAGE_SIZE:
            return
    capped.append(key)


def run_kind(repo, item, default_branch):
    """Classify a run: pull-request-target (refused), fork, merge-queue, default-branch, pull-request or other."""
    head = item.get("head_repository")
    head_repo = head.get("full_name") if isinstance(head, dict) else None
    event = item.get("event")
    if event == "pull_request_target":
        return "pull-request-target"
    if not isinstance(head_repo, str) or head_repo.lower() != repo.lower():
        return "fork"
    if event == "merge_group":
        return "merge-queue"
    if event == "push" and default_branch and item.get("head_branch") == default_branch:
        return "default-branch"
    return "pull-request" if event == "pull_request" else "other"


def on_path(item, workflow_path):
    """True when no exact path is asked for, or the run's workflow path is exactly that path."""
    return workflow_path is None or item.get("path") == workflow_path


def list_runs(gh, repo, workflow, cutoff, capped, workflow_path=None):
    """Return {run id: source} of the completed review workflow runs created since cutoff.

    With workflow_path (for example .github/workflows/eip-review.yml), a run counts only when its path is exactly that
    path; the dashboard issue passes it, the aggregate does not."""
    info = gh.get_json("repos/{}".format(repo))
    default_branch = info.get("default_branch") if isinstance(info, dict) else None
    path = "repos/{}/actions/workflows/{}/runs?status=completed&created=%3E%3D{}".format(
        repo, workflow, cutoff.strftime("%Y-%m-%dT%H:%M:%SZ"))
    runs = {}
    for item in list_pages(gh, path, "workflow_runs", capped):
        if not on_path(item, workflow_path):
            continue
        source = {"repository": repo, "runId": str(item.get("id")), "latestAttempt": item.get("run_attempt"),
                  "runCreatedAt": item.get("created_at"), "runUpdatedAt": item.get("updated_at"),
                  "headSha": item.get("head_sha"), "event": run_event(item.get("event")),
                  "kind": run_kind(repo, item, default_branch), "headBranch": None, "headRepository": None}
        head, branch = item.get("head_repository"), item.get("head_branch")
        if isinstance(head, dict) and isinstance(head.get("full_name"), str):
            source["headRepository"] = clean(head["full_name"])[:201]
        if isinstance(branch, str) and clean(branch):
            source["headBranch"] = clean(branch)[:255]
        # A pull_request_target run is kept only so that its record can be refused with a clear reason.
        if source_ok(dict(source, kind="other") if source["kind"] == "pull-request-target" else source):
            runs[source["runId"]] = source
    return runs


def list_records(gh, repo, prefix, runs, capped):
    """Return the unexpired dashboard-record artefacts of the given runs, newest first."""
    path = "repos/{}/actions/artifacts?name={}-dashboard-record".format(repo, prefix)
    found = []
    for item in list_pages(gh, path, "artifacts", capped):
        run = item.get("workflow_run")
        run_id = str(run.get("id")) if isinstance(run, dict) else ""
        artefact_id, size = str(item.get("id")), item.get("size_in_bytes")
        if item.get("expired") is not False or run_id not in runs or not ID_PATTERN.match(artefact_id):
            continue
        if item.get("name") != prefix + "-dashboard-record" or not isinstance(size, int) or isinstance(size, bool):
            continue
        found.append({"id": artefact_id, "run": run_id, "size": size, "created": str(item.get("created_at") or "")})
    found.sort(key=lambda a: (a["created"], int(a["id"])), reverse=True)
    return found


def utc(value):
    """An ISO 8601 time with a zone as a canonical UTC string, or None."""
    when = parse_time(value)
    return when.astimezone(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ") if when else None


def whole(value, low, high):
    """True for an int (not a bool) from low to high."""
    return isinstance(value, int) and not isinstance(value, bool) and low <= value <= high


def run_entry(run):
    """Return a stored run list entry when it has exactly the expected shape, else None."""
    if not isinstance(run, dict) or set(run) != set(RUN_KEYS):
        return None
    run_id, status, conclusion = run["id"], run["status"], run["conclusion"]
    if not isinstance(run_id, str) or not ID_PATTERN.match(run_id) or int(run_id) == 0:
        return None
    if not whole(run["attempt"], 1, MAX_ATTEMPT) or status not in ("queued", "in_progress", "completed"):
        return None
    if conclusion is not None and (status != "completed" or not isinstance(conclusion, str)
                                   or conclusion not in CONCLUSIONS):
        return None
    created, updated = utc(run["createdAt"]), utc(run["updatedAt"])
    if created is None or updated is None or created != run["createdAt"] or updated != run["updatedAt"]:
        return None
    return {k: run[k] for k in RUN_KEYS}


def run_from_api(item):
    """Project one workflow run of the Actions API onto a run list entry, or None when a field is invalid."""
    if not isinstance(item, dict):
        return None
    raw_id, status, conclusion = item.get("id"), item.get("status"), item.get("conclusion")
    if not whole(raw_id, 1, 10 ** 20 - 1):
        return None
    status = RUN_STATUSES.get(status) if isinstance(status, str) else None
    if status != "completed" or not isinstance(conclusion, str) or conclusion not in CONCLUSIONS:
        conclusion = None
    return run_entry({"id": str(raw_id), "attempt": item.get("run_attempt"), "status": status,
                      "conclusion": conclusion, "createdAt": utc(item.get("created_at")),
                      "updatedAt": utc(item.get("updated_at"))})


def newest_runs(runs):
    """Distinct runs, newest first by creation time and id, at most MAX_RECENT_RUNS."""
    seen, out = set(), []
    for run in sorted(runs, key=lambda r: (r["createdAt"], int(r["id"])), reverse=True):
        if run["id"] not in seen:
            seen.add(run["id"])
            out.append(run)
    return out[:MAX_RECENT_RUNS]


def list_recent_runs(gh, repo, workflow, cutoff, days, now):
    """Return (run list document, number of runs dropped as invalid) for the newest runs created since cutoff."""
    path = "repos/{}/actions/workflows/{}/runs?created=%3E%3D{}&per_page={}&page=1".format(
        repo, workflow, cutoff.strftime("%Y-%m-%dT%H:%M:%SZ"), MAX_RECENT_RUNS)
    data = gh.get_json(path)
    items = data.get("workflow_runs") if isinstance(data, dict) else None
    if not isinstance(items, list):
        raise AggregateError("the listing has no workflow_runs")
    total = data.get("total_count")
    # The window holds more runs than the list keeps: the API's total_count says so, or the answer itself is longer.
    capped = (whole(total, 0, MAX_INT) and total > MAX_RECENT_RUNS) or len(items) > MAX_RECENT_RUNS
    items = items[:MAX_RECENT_RUNS]
    runs = [r for r in (run_from_api(i) for i in items) if r is not None]
    doc = {"schemaVersion": "1.0", "repository": repo,
           "listedAt": now.astimezone(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "days": days,
           "capped": bool(capped), "runs": newest_runs(runs)}
    return doc, len(items) - len(runs)


def validate_runs(doc, repo):
    """Return the run list document of repo in canonical form, or raise Refused with a reason code."""
    if not isinstance(doc, dict) or set(doc) != set(RUNS_KEYS):
        raise Refused("runs-shape")
    if doc["schemaVersion"] != "1.0":
        raise Refused("schema-version")
    if not isinstance(doc["repository"], str) or doc["repository"].lower() != repo.lower():
        raise Refused("repository-mismatch")
    if utc(doc["listedAt"]) is None or not whole(doc["days"], 1, 90) or not isinstance(doc["capped"], bool):
        raise Refused("runs-shape")
    runs = doc["runs"]
    if not isinstance(runs, list) or len(runs) > MAX_RECENT_RUNS:
        raise Refused("runs-too-many")
    entries = [run_entry(r) for r in runs]
    if any(e is None for e in entries) or len({e["id"] for e in entries}) != len(entries):
        raise Refused("runs-invalid")
    return {"schemaVersion": "1.0", "repository": repo, "listedAt": utc(doc["listedAt"]), "days": doc["days"],
            "capped": doc["capped"], "runs": newest_runs(entries)}


def load_runs(path, repo, quiet=False):
    """Return the validated run list in path (a regular file, not a symbolic link, at most RUNS_CAP bytes), or None."""
    path = Path(path)
    try:
        if path.is_symlink() or path.parent.is_symlink() or not path.is_file():
            return None
        with path.open("rb") as handle:
            raw = handle.read(RUNS_CAP + 1)
        if len(raw) > RUNS_CAP:
            raise Refused("too-large")
        return validate_runs(json.loads(raw, object_pairs_hook=_no_duplicates, parse_constant=_no_constants), repo)
    except (Refused, ValueError, RecursionError, OSError) as reason:
        if not quiet:
            print("::warning title=EIP dashboard::{}/{} is not used ({})".format(repo, RUNS_FILE, reason))
        return None


def write_if_changed(path, data, root):
    """Write data unless the file already holds it. Returns True when the file changed.

    Refuses a symbolic link at the file or at any folder from root down to it."""
    root, path = Path(root), Path(path)
    for part in [root] + [root.joinpath(*path.relative_to(root).parts[:i]) for i in range(1, len(path.relative_to(root).parts) + 1)]:
        if part.is_symlink():
            raise AggregateError("{} is a symbolic link".format(part.name))
    if path.is_file() and path.read_bytes() == data:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_bytes(data)
    os.replace(tmp, path)
    return True


def encode(value):
    return (json.dumps(value, sort_keys=True, indent=2, ensure_ascii=False) + "\n").encode("utf-8")


def compact(value):
    """The encoding the size cap is measured on, at fetch and at merge alike."""
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def fetch(repos, prefix, workflow, days, dest, gh, schema, now=None):
    """Download, validate and stage the records. Returns (counts, refusals)."""
    if not PREFIX_PATTERN.match(prefix or ""):
        raise AggregateError("artifact-prefix may hold letters, digits, '.', '_' and '-' (at most 64 characters)")
    if not WORKFLOW_PATTERN.match(workflow or ""):
        raise AggregateError("review-workflow must be a workflow file name such as eip-review.yml")
    if not isinstance(days, int) or isinstance(days, bool) or not 1 <= days <= 90:
        raise AggregateError("days must be a whole number from 1 to 90")
    now = now or datetime.datetime.now(datetime.timezone.utc)
    cutoff = now - datetime.timedelta(days=days)
    counts = {"repositories": len(repos), "accepted": 0, "refused": 0, "repositoriesFailed": 0, "overLimit": 0,
              "listingsCapped": 0, "runsListed": 0, "runsDropped": 0, "runListsFailed": 0}
    refusals = []
    for repo in repos:
        owner, name = repo.split("/")
        # The run list has its own failure: it never stops the records of the repository, nor they it.
        try:
            recent, dropped = list_recent_runs(gh, repo, workflow, cutoff, days, now)
        except AggregateError as error:
            counts["runListsFailed"] += 1
            refusals.append((repo, "-", "-", "runs-listing-failed: " + clean(str(error))[:120]))
        else:
            write_if_changed(Path(dest) / owner / name / RUNS_FILE, encode(recent), dest)
            counts["runsListed"] += len(recent["runs"])
            counts["runsDropped"] += dropped
        capped = []
        try:
            runs = list_runs(gh, repo, workflow, cutoff, capped)
            artefacts = list_records(gh, repo, prefix, runs, capped) if runs else []
            for key in capped:
                counts["listingsCapped"] += 1
                refusals.append((repo, "-", "-", "listing-capped: {} stopped at {} items".format(key, MAX_PAGES * PAGE_SIZE)))
        except AggregateError as error:
            counts["repositoriesFailed"] += 1
            refusals.append((repo, "-", "-", "listing-failed: " + clean(str(error))[:120]))
            continue
        room = max(0, min(MAX_RECORDS_PER_REPO, MAX_RECORDS - counts["accepted"]))
        counts["overLimit"] += max(0, len(artefacts) - room)
        for artefact in artefacts[:room]:
            try:
                if runs[artefact["run"]]["kind"] == "pull-request-target":
                    raise Refused("pull-request-target-unsupported")
                if artefact["size"] > RECORD_CAP + ZIP_OVERHEAD:
                    raise Refused("archive-too-large")
                try:
                    archive = gh.get_bytes("repos/{}/actions/artifacts/{}/zip".format(repo, artefact["id"]))
                except AggregateError:
                    raise Refused("download-failed")
                source = runs[artefact["run"]]
                record = validate_record(extract_member(archive), source, schema)
                if len(compact(record)) > RECORD_CAP:
                    raise Refused("too-large")
            except Refused as reason:
                counts["refused"] += 1
                refusals.append((repo, artefact["run"], artefact["id"], str(reason)))
                continue
            target = Path(dest) / owner / name / "{}-{}.json".format(artefact["run"], record["runAttempt"])
            write_if_changed(target, encode({"record": record, "source": source}), dest)
            counts["accepted"] += 1
    return counts, refusals


def load_dir(folder, schema, repo):
    """Return the valid entries ({"record", "source"}) of one repository folder, warning about invalid files."""
    found = []
    for path in sorted(folder.iterdir()) if folder.is_dir() and not folder.is_symlink() else []:
        match = FILE_PATTERN.match(path.name)
        if not match or path.is_symlink() or not path.is_file():
            continue
        try:
            with path.open("rb") as handle:
                raw = handle.read(FILE_CAP + 1)
            if len(raw) > FILE_CAP:
                raise Refused("too-large")
            entry = json.loads(raw, object_pairs_hook=_no_duplicates)
            source = entry.get("source") if isinstance(entry, dict) else None
            if not source_ok(source) or source["repository"].lower() != repo.lower() or source["runId"] != match.group(1):
                raise Refused("source-invalid")
            record = validate_record(compact(entry.get("record")), source, schema)
            if record["runAttempt"] != int(match.group(2)):
                raise Refused("attempt-invalid")
        except (Refused, ValueError, RecursionError) as reason:
            print("::warning title=EIP dashboard::{}/{} is not used ({})".format(repo, path.name, reason))
            continue
        found.append({"record": record, "source": source, "name": path.name})
    return found


def summarise(repo, entries):
    """Index entry. Fork records are counted apart and never chosen as the last run; the last run is the newest
    default-branch or merge-queue run by API time, else the newest same-repository pull request run."""
    entry = {"repository": repo, "records": len(entries), "forkRecords": 0, "lastRun": None, "lastGateSource": None,
             "eipVersion": None, "lastGate": None, "lastRiskTier": None,
             "totals": {"gatePass": 0, "gateFail": 0, "gateAdvisory": 0, "activeFindings": 0, "totalFindings": 0,
                        "suppressedFindings": 0}}
    totals = entry["totals"]
    for item in entries:
        if item["source"]["kind"] == "fork":
            entry["forkRecords"] += 1
            continue
        record = item["record"]
        totals["gate" + record["gate"]["result"].capitalize()] += 1
        for key in ("activeFindings", "totalFindings", "suppressedFindings"):
            totals[key] += record["counts"][key]
    trusted = [e for e in entries if e["source"]["kind"] in ("default-branch", "merge-queue")]
    pool = trusted or [e for e in entries if e["source"]["kind"] == "pull-request"]
    if pool:
        last = max(pool, key=lambda e: (parse_time(e["source"]["runCreatedAt"]), int(e["source"]["runId"]),
                                        e["record"]["runAttempt"]))
        entry["lastGateSource"] = last["source"]["kind"]
        last = dict(last["record"], runCreatedAt=last["source"]["runCreatedAt"])
        entry["lastRun"] = {k: last.get(k) for k in ("runId", "runAttempt", "runCreatedAt", "timestamp", "event",
                                                      "pullRequest", "headSha")}
        entry["eipVersion"] = last.get("eipVersion")
        entry["lastGate"] = {"result": last["gate"]["result"], "gatePassed": last["gate"]["gatePassed"]}
        entry["lastRiskTier"] = last["riskTier"]
    return entry


def _outcome_finding(pull_request, detail, outcome):
    """The compact drill-down entry of one caught finding; strings are already cleaned by validate_record."""
    def text(value, cap):
        return value[:cap] if isinstance(value, str) and value else None
    line = detail.get("line")
    return {"pullRequest": pull_request, "id": text(detail.get("id"), 200), "rule": text(detail.get("rule"), 200),
            "severity": detail.get("severity") if detail.get("severity") in SEVERITIES else None,
            "file": text(detail.get("file"), 300), "line": line if whole(line, 1, MAX_INT) else None,
            "outcome": outcome}


def _add_cost(costs, currency, amount):
    """Add amount to the currency's sum; False when the currency is not a three-letter code or the map is full."""
    if not isinstance(currency, str) or not CURRENCY_PATTERN.match(currency):
        return False
    if currency not in costs and len(costs) >= MAX_CURRENCIES:
        return False
    costs[currency] = round(costs.get(currency, 0) + amount, 6)
    return True


def outcomes(entries, cutoff):
    """Outcomes of one repository's records created (by the API's time) at or after cutoff; fork records never count.

    Pull request outcomes use same-repository pull request runs, grouped by pull request number, with the highest
    attempt of each run, ordered by the API's creation time. A finding is caught when any run of the pull request lists
    it with status new and either active or dismissed; it is matched across runs by fingerprint and counted once per
    pull request. Its outcome comes from the last run: absent (fixed), active (open), suppressed by a decision
    (dismissed) or by the policy or an inline comment (silenced). A pull request whose last run has no details takes no
    part in these counts. A suppression value outside SUPPRESSION_OUTCOMES gives "other". Review minutes come from the last run of each pull request; the AI cost from every record."""
    out = {key: 0 for key in OUTCOME_COUNTS}
    out["aiCost"], findings = {}, []
    window = [e for e in entries if e["source"]["kind"] != "fork" and parse_time(e["source"]["runCreatedAt"]) >= cutoff]
    for item in window:
        ai = item["record"]["ai"]
        if ai.get("status") != "completed":
            continue
        out["aiRuns"] += 1
        cost = ai.get("estimatedCost")
        if not isinstance(cost, (int, float)) or isinstance(cost, bool) or not _add_cost(out["aiCost"], ai.get("currency"), cost):
            out["aiCostUnknown"] += 1
    groups = {}
    for item in window:
        record, src = item["record"], item["source"]
        number = record.get("pullRequest")
        if src["kind"] != "pull-request" or record["event"] != "pull_request" or not whole(number, 1, MAX_INT):
            continue
        runs = groups.setdefault(number, {})
        if src["runId"] not in runs or record["runAttempt"] > runs[src["runId"]]["record"]["runAttempt"]:
            runs[src["runId"]] = item
    for number in sorted(groups):
        runs = sorted(groups[number].values(), key=lambda e: (parse_time(e["source"]["runCreatedAt"]),
                                                                int(e["source"]["runId"]), e["record"]["runAttempt"]))
        last = runs[-1]["record"]
        out["pullRequests"] += 1
        effort = last.get("reviewEffort")
        if isinstance(effort, dict) and whole(effort.get("minutes"), 0, MAX_INT):
            out["reviewEstimates"] += 1
            out["reviewMinutes"] += effort["minutes"]
        if not isinstance(last.get("details"), list):
            out["pullRequestsWithoutDetails"] += 1
            continue
        caught = {}
        for run in runs:
            details = run["record"].get("details")
            for detail in details if isinstance(details, list) else []:
                fingerprint = detail.get("fingerprint")
                if detail.get("status") == "new" and detail.get("suppression") in (None, "decision") \
                        and isinstance(fingerprint, str) and fingerprint:
                    caught[fingerprint] = detail
        final = {}
        for detail in last["details"]:
            fingerprint = detail.get("fingerprint")
            if not isinstance(fingerprint, str) or not fingerprint:
                if detail.get("status") == "new" and detail.get("suppression") in (None, "decision"):
                    out["noFingerprint"] += 1
                continue
            suppression = detail.get("suppression")
            state = SUPPRESSION_OUTCOMES.get(suppression, "other") if suppression is None or \
                isinstance(suppression, str) else "other"
            if fingerprint not in final or OUTCOMES.index(state) < OUTCOMES.index(final[fingerprint]):
                final[fingerprint] = state
        for fingerprint, detail in caught.items():
            state = final.get(fingerprint, "fixed")
            out["caught"] += 1
            out[state] += 1
            findings.append(_outcome_finding(number, detail, state))
    findings.sort(key=lambda f: (-f["pullRequest"], f["file"] or "\uffff", f["line"] or 0, f["rule"] or "",
                                 f["id"] or ""))
    out["findings"] = findings[:MAX_OUTCOME_FINDINGS]
    out["findingsTruncated"] = len(findings) > MAX_OUTCOME_FINDINGS
    return out


def fleet_outcomes(entries, days):
    """Fleet totals of the per-repository outcomes (counts and cost by currency, no findings).

    aiCostUnknown stays a count of runs; a repository's currency sum that does not fit the fleet's currency cap is
    counted apart in aiCostSumsDropped."""
    total = {"days": days, "aiCost": {}, "aiCostSumsDropped": 0}
    total.update({key: 0 for key in OUTCOME_COUNTS})
    for entry in entries:
        result = entry["outcomes"]
        for key in OUTCOME_COUNTS:
            total[key] += result[key]
        for currency in sorted(result["aiCost"]):
            if not _add_cost(total["aiCost"], currency, result["aiCost"][currency]):
                total["aiCostSumsDropped"] += 1
    return total


def merge(staged, out, repos, schema, days=DEFAULT_DAYS, now=None):
    """Copy the staged records into out and write out/index.json. Returns counts.

    The outcomes in the index cover the records created in the last days days before now."""
    if not whole(days, 1, 90):
        raise AggregateError("days must be a whole number from 1 to 90")
    cutoff = (now or datetime.datetime.now(datetime.timezone.utc)) - datetime.timedelta(days=days)
    staged, out = Path(staged), Path(out)
    counts = {"written": 0, "unchanged": 0, "runLists": 0}
    for repo in repos:
        owner, name = repo.split("/")
        recent = load_runs(staged / owner / name / RUNS_FILE, repo)
        if recent is not None:
            write_if_changed(out / owner / name / RUNS_FILE, encode(recent), out)
            counts["runLists"] += 1
        for entry in load_dir(staged / owner / name, schema, repo):
            if write_if_changed(out / owner / name / entry["name"], encode({"record": entry["record"],
                                                                             "source": entry["source"]}), out):
                counts["written"] += 1
            else:
                counts["unchanged"] += 1
    known = {r.lower(): r for r in repos}
    for owner_dir in sorted(out.iterdir()) if out.is_dir() else []:
        for repo_dir in sorted(owner_dir.iterdir()) if owner_dir.is_dir() and not owner_dir.is_symlink() else []:
            name = "{}/{}".format(owner_dir.name, repo_dir.name)
            if repo_dir.is_dir() and not repo_dir.is_symlink() and REPO_PATTERN.match(name):
                known.setdefault(name.lower(), name)
    entries = []
    for key in sorted(known):
        repo = known[key]
        owner, name = repo.split("/")
        loaded = load_dir(out / owner / name, schema, repo)
        entry = summarise(repo, loaded)
        entry["outcomes"] = outcomes(loaded, cutoff)
        entries.append(entry)
    index = {"schemaVersion": INDEX_VERSION, "outcomes": fleet_outcomes(entries, days), "repositories": entries}
    write_if_changed(out / "index.json", encode(index), out)
    counts["repositories"] = len(entries)
    return counts


def write_summary(path, title, counts, refusals):
    lines = ["## {}".format(title), "", " | ".join("{}: {}".format(k, v) for k, v in counts.items()), ""]
    if refusals:
        lines += ["| Repository | Run | Artefact | Reason |", "|---|---|---|---|"]
        lines += ["| {} | {} | {} | `{}` |".format(*(clean(str(c)).replace("|", "/").replace("`", "'") for c in row))
                  for row in refusals]
        lines.append("")
    text = "\n".join(lines) + "\n"
    if path:
        with open(path, "a", encoding="utf-8") as handle:
            handle.write(text)
    else:
        sys.stdout.write(text)


def main(argv=None, gh=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = parser.add_subparsers(dest="command", required=True)
    for name in ("plan", "fetch", "merge"):
        p = sub.add_parser(name)
        p.add_argument("--repos", default=os.environ.get("EIP_REPOSITORIES", ""))
        p.add_argument("--schema", default=str(SCHEMA_PATH))
        p.add_argument("--summary", default=os.environ.get("GITHUB_STEP_SUMMARY", ""))
        if name == "plan":
            p.add_argument("--output", default=os.environ.get("GITHUB_OUTPUT", ""))
            p.add_argument("--output-dir", default="data")
        if name == "fetch":
            p.add_argument("--prefix", required=True)
            p.add_argument("--workflow", required=True)
            p.add_argument("--days", type=int, required=True)
            p.add_argument("--dest", required=True)
        if name == "merge":
            p.add_argument("--staged", required=True)
            p.add_argument("--out", required=True)
            p.add_argument("--days", type=int, default=DEFAULT_DAYS)
    args = parser.parse_args(argv)
    try:
        repos = parse_repos(args.repos)
        if args.command == "plan":
            if not OUTPUT_PATTERN.match(args.output_dir):
                raise AggregateError("output-dir must be a relative folder such as data, without '..' or a leading '.'")
            text = "owner={}\nrepositories={}\n".format(repos[0].split("/")[0], ",".join(r.split("/")[1] for r in repos))
            if args.output:
                with open(args.output, "a", encoding="utf-8") as handle:
                    handle.write(text)
            else:
                sys.stdout.write(text)
            return 0
        schema = json.loads(Path(args.schema).read_text(encoding="utf-8"))
        if args.command == "fetch":
            Path(args.dest).mkdir(parents=True, exist_ok=True)
            counts, refusals = fetch(repos, args.prefix, args.workflow, args.days, args.dest, gh or GhClient(), schema)
            write_summary(args.summary, "EIP dashboard: fetched records", counts, refusals)
            if counts["repositoriesFailed"]:
                print("::warning title=EIP dashboard::{} repositories could not be listed; see the job summary".format(
                    counts["repositoriesFailed"]))
        else:
            counts = merge(args.staged, args.out, repos, schema, args.days)
            write_summary(args.summary, "EIP dashboard: dataset", counts, [])
    except AggregateError as error:
        print("::error title=EIP dashboard::{}".format(clean(str(error))[:300]))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
