"""Download recent EIP run artefacts of a repository for the trend report (Python 3 standard library plus gh).

For every workflow run in the window that uploaded ``<prefix>-run-summary``, the script downloads that
artefact and, when present, ``<prefix>-findings`` through ``gh api`` (REST only), and writes only the
two JSON members to ``<dest>/<run-id>/``. The destination must be outside the checkout.

Limits: artefact archives and extracted members have size caps, an archive must hold exactly the one
expected member, a symbolic-link member is refused, and member bytes are read with a hard cap so an
archive that lies about its size cannot fill the disk. A failed download is a warning; a failed listing
is an error, because the run then has no data at all.

For each head branch that has pull request runs, the script also asks the commits API which pull request holds
the branch's newest reviewed commit, and writes ``run-meta.json`` (head branch, head repository id, head commit,
pull request number and merged, closed or open state) beside each run's files. The aggregator takes pull
request identity from that file only. A failed lookup is a warning and leaves the state unknown.

The lookup is best effort. It is expected to work on public repositories; on a private repository the token may
be refused, and the endpoint lists only open pull requests for commits that are not on the default branch, so
squash or rebase merged pull requests, pull requests closed without merging and fork heads can come back
unknown. An unknown state is recorded, counted and kept out of every rate, and the report still builds. The
lookup has not been exercised live; the tests use a stand-in for it.

Environment: GH_TOKEN (a token with ``actions: read`` on the repository) is read by ``gh``.
"""
import datetime
import io
import json
import os
import re
import stat
import subprocess
import sys
import zipfile

SUMMARY_CAP = 1024 * 1024
FINDINGS_CAP = 5 * 1024 * 1024
ZIP_OVERHEAD = 64 * 1024
PAGE_SIZE = 100
MAX_PAGES = 10
REPO_PATTERN = re.compile(r"^[A-Za-z0-9._-]{1,100}/[A-Za-z0-9._-]{1,100}$")
PREFIX_PATTERN = re.compile(r"^[A-Za-z0-9._-]{1,64}$")
ID_PATTERN = re.compile(r"^[0-9]{1,20}$")
SHA_PATTERN = re.compile(r"^[0-9a-f]{40}$")
MAX_PR_LOOKUPS = 100
MAX_LOOKUP_FAILURES = 3


class FetchError(Exception):
    """A listing failed or an argument is invalid."""


def run_gh(args):
    """Run gh with the given arguments and return stdout bytes. Raises FetchError with a short reason."""
    try:
        done = subprocess.run(["gh", *args], capture_output=True, check=False, timeout=120)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise FetchError("gh could not run: {}".format(type(error).__name__))
    if done.returncode != 0:
        detail = done.stderr.decode("utf-8", "replace").strip().replace("\n", " ")[:200]
        raise FetchError(detail or "gh exited with status {}".format(done.returncode))
    return done.stdout


def parse_time(value):
    try:
        return datetime.datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=datetime.timezone.utc)
    except (TypeError, ValueError):
        return None


def list_artefacts(repo, name, cutoff, gh, log=None):
    """Return unexpired artefacts called name created since cutoff, newest first.

    Logs a warning when the page limit ends the listing before the window does.
    """
    found = []
    for page in range(1, MAX_PAGES + 1):
        path = "repos/{}/actions/artifacts?name={}&per_page={}&page={}".format(repo, name, PAGE_SIZE, page)
        try:
            data = json.loads(gh(["api", "-H", "Accept: application/vnd.github+json", path]))
        except ValueError:
            raise FetchError("the artefact list for {} is not JSON".format(name))
        items = data.get("artifacts") if isinstance(data, dict) else None
        if not isinstance(items, list):
            raise FetchError("the artefact list for {} has no artifacts".format(name))
        oldest_in_page = None
        for item in items:
            if not isinstance(item, dict) or item.get("expired") is not False:
                continue
            created = parse_time(item.get("created_at"))
            run = item.get("workflow_run")
            run_id = str(run.get("id")) if isinstance(run, dict) else ""
            artefact_id = str(item.get("id"))
            size = item.get("size_in_bytes")
            if created is None or not ID_PATTERN.match(run_id) or not ID_PATTERN.match(artefact_id):
                continue
            if not isinstance(size, int) or isinstance(size, bool):
                continue
            oldest_in_page = created if oldest_in_page is None else min(oldest_in_page, created)
            if created >= cutoff:
                branch = run.get("head_branch") if isinstance(run, dict) else None
                sha = run.get("head_sha") if isinstance(run, dict) else None
                repo_id = str(run.get("head_repository_id")) if isinstance(run, dict) else ""
                found.append({
                    "id": artefact_id, "run": run_id, "created": created, "size": size,
                    "branch": branch if isinstance(branch, str) and 0 < len(branch) <= 255 else "",
                    "sha": sha if isinstance(sha, str) and SHA_PATTERN.match(sha) else "",
                    "repoId": repo_id if ID_PATTERN.match(repo_id) else "",
                })
        if len(items) < PAGE_SIZE or (oldest_in_page is not None and oldest_in_page < cutoff):
            break
        if page == MAX_PAGES and log:
            log("::warning title=EIP trend report::The list of '{}' artefacts stopped at {} entries; "
                "older runs in the window are not reported.".format(name, MAX_PAGES * PAGE_SIZE))
    found.sort(key=lambda a: (a["created"], a["id"]), reverse=True)
    return found


def extract_member(archive, member, cap):
    """Return the bytes of the single expected member, or raise ValueError with a reason code."""
    try:
        zf = zipfile.ZipFile(io.BytesIO(archive))
    except zipfile.BadZipFile:
        raise ValueError("not-a-zip")
    with zf:
        infos = zf.infolist()
        if len(infos) != 1 or infos[0].filename != member:
            raise ValueError("unexpected-members")
        info = infos[0]
        if stat.S_ISLNK(info.external_attr >> 16):
            raise ValueError("symlink-member")
        if info.file_size > cap:
            raise ValueError("member-too-large")
        with zf.open(info) as handle:
            data = handle.read(cap + 1)
    if len(data) > cap:
        raise ValueError("member-too-large")
    return data


def write_new_file(path, data):
    descriptor = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(descriptor, "wb") as handle:
        handle.write(data)


def inside(path, folder):
    path, folder = os.path.realpath(path), os.path.realpath(folder)
    return path == folder or path.startswith(folder.rstrip(os.sep) + os.sep)


def fetch(repo, prefix, days, dest, max_runs=300, now=None, gh=run_gh, log=None, workspace=None):
    """Download the artefacts. Returns a dict of counts. dest must be empty or new and, when
    GITHUB_WORKSPACE (or workspace) is set, outside it."""
    log = log or (lambda message: print(message, file=sys.stderr))
    if not REPO_PATTERN.match(repo or ""):
        raise FetchError("repository must look like <owner>/<repo>")
    if not PREFIX_PATTERN.match(prefix or ""):
        raise FetchError("artifact-prefix may hold letters, digits, '.', '_' and '-' (at most 64 characters)")
    if not isinstance(days, int) or isinstance(days, bool) or not 1 <= days <= 90:
        raise FetchError("days must be a whole number from 1 to 90")
    workspace = workspace if workspace is not None else os.environ.get("GITHUB_WORKSPACE", "")
    if workspace and inside(dest, workspace):
        raise FetchError("the destination folder must be outside the workspace")
    now = now or datetime.datetime.now(datetime.timezone.utc)
    cutoff = now - datetime.timedelta(days=days)
    os.makedirs(dest, exist_ok=True)
    if os.listdir(dest):
        raise FetchError("the destination folder is not empty")

    summaries = list_artefacts(repo, prefix + "-run-summary", cutoff, gh, log)
    findings = list_artefacts(repo, prefix + "-findings", cutoff, gh, log)
    findings_by_run = {}
    for artefact in findings:
        findings_by_run.setdefault(artefact["run"], artefact)
    seen, chosen = set(), []
    for artefact in summaries:
        if artefact["run"] not in seen:
            seen.add(artefact["run"])
            chosen.append(artefact)
    skipped_over_limit = max(0, len(chosen) - max_runs)
    chosen = chosen[:max_runs]

    counts = {"runs": 0, "summaryFailed": 0, "findingsFailed": 0, "findingsMissing": 0, "overLimit": skipped_over_limit,
              "pullRequests": 0, "pullRequestStatesUnknown": 0}
    fetched = []
    for artefact in chosen:
        run_dir = os.path.join(dest, artefact["run"])
        os.makedirs(run_dir, exist_ok=True)
        if not download_one(repo, artefact, "run-summary.json", SUMMARY_CAP, run_dir, gh, log):
            counts["summaryFailed"] += 1
            continue
        counts["runs"] += 1
        fetched.append((artefact, run_dir))
        companion = findings_by_run.get(artefact["run"])
        if companion is None:
            counts["findingsMissing"] += 1
        elif not download_one(repo, companion, "findings.json", FINDINGS_CAP, run_dir, gh, log):
            counts["findingsFailed"] += 1
    record_pull_requests(repo, fetched, counts, gh, log)
    return counts


def summary_branch(run_dir):
    """Return the head ref that the run summary records, or '' for a run that is not a pull request run."""
    try:
        with open(os.path.join(run_dir, "run-summary.json"), "rb") as handle:
            data = json.loads(handle.read(SUMMARY_CAP).decode("utf-8"))
    except (OSError, ValueError):
        return ""
    value = data.get("Branch") if isinstance(data, dict) else None
    return value.strip() if isinstance(value, str) else ""


def find_pull_request(repo, sha, branch, gh):
    """Return (number, state) of the pull request for the commit, or None when there is none."""
    path = "repos/{}/commits/{}/pulls?per_page=30".format(repo, sha)
    try:
        data = json.loads(gh(["api", "-H", "Accept: application/vnd.github+json", path]))
    except ValueError:
        raise FetchError("the pull request list is not JSON")
    if not isinstance(data, list):
        raise FetchError("the pull request list is not a list")
    matches = []
    for item in data:
        head = item.get("head") if isinstance(item, dict) else None
        number = item.get("number") if isinstance(item, dict) else None
        if not isinstance(head, dict) or head.get("ref") != branch or not isinstance(number, int) or isinstance(number, bool):
            continue
        matches.append((head.get("sha") == sha, number, item))
    if not matches:
        return None
    _, number, item = max(matches, key=lambda m: (m[0], m[1]))
    if item.get("merged_at"):
        return number, "merged"
    state = item.get("state")
    return (number, state) if state in ("open", "closed") else (number, "unknown")


def record_pull_requests(repo, fetched, counts, gh, log):
    """Write run-meta.json for every pull request run. fetched is [(artefact, run_dir)], newest first."""
    groups = {}
    for artefact, run_dir in fetched:
        if artefact["branch"] and summary_branch(run_dir):
            groups.setdefault((artefact["repoId"], artefact["branch"]), []).append((artefact, run_dir))
    ordered_groups = sorted(groups.items(), key=lambda kv: max(a["created"] for a, _ in kv[1]), reverse=True)
    failures, warned = 0, False
    for index, ((repo_id, branch), members) in enumerate(ordered_groups):
        newest = max((a for a, _ in members), key=lambda a: (a["created"], a["id"]))
        found = None
        if index < MAX_PR_LOOKUPS and newest["sha"] and failures < MAX_LOOKUP_FAILURES:
            try:
                found = find_pull_request(repo, newest["sha"], branch, gh)
                failures = 0
            except FetchError as error:
                failures += 1
                if not warned:
                    warned = True
                    log("::warning title=EIP trend report::The pull request state of a branch could not be read ({}); "
                        "its findings are reported without a merged or closed state.".format(str(error)[:120]))
        counts["pullRequests"] += 1
        if found is None or found[1] == "unknown":
            counts["pullRequestStatesUnknown"] += 1
        for artefact, run_dir in members:
            meta = {"schemaVersion": "1.0", "headBranch": branch, "headRepositoryId": repo_id,
                    "headSha": artefact["sha"]}
            if found is not None:
                meta["pullRequestNumber"] = found[0]
                meta["pullRequestState"] = found[1]
            try:
                write_new_file(os.path.join(run_dir, "run-meta.json"),
                               (json.dumps(meta, sort_keys=True) + "\n").encode("utf-8"))
            except OSError as error:
                log("::warning title=EIP trend report::run-meta.json was not written ({}).".format(str(error)[:80]))


def download_one(repo, artefact, member, cap, run_dir, gh, log):
    """Download one artefact and write its member. Returns True on success; logs a warning otherwise."""
    label = "artefact {} (run {})".format(artefact["id"], artefact["run"])
    if artefact["size"] > cap + ZIP_OVERHEAD:
        log("::warning title=EIP trend report::{} is larger than the size limit and is skipped.".format(label))
        return False
    try:
        archive = gh(["api", "-H", "Accept: application/vnd.github+json",
                      "repos/{}/actions/artifacts/{}/zip".format(repo, artefact["id"])])
        if len(archive) > cap + ZIP_OVERHEAD:
            raise ValueError("archive-too-large")
        data = extract_member(archive, member, cap)
        write_new_file(os.path.join(run_dir, member), data)
    except (FetchError, ValueError, OSError) as error:
        log("::warning title=EIP trend report::{} was not used ({}).".format(label, str(error)[:120]))
        return False
    return True
