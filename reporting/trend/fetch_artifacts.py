"""Download recent EIP run artefacts of a repository for the trend report (Python 3 standard library plus gh).

For every workflow run in the window that uploaded ``<prefix>-run-summary``, the script downloads that
artefact and, when present, ``<prefix>-findings`` through ``gh api`` (REST only), and writes only the
two JSON members to ``<dest>/<run-id>/``. The destination must be outside the checkout.

Limits: artefact archives and extracted members have size caps, an archive must hold exactly the one
expected member, a symbolic-link member is refused, and member bytes are read with a hard cap so an
archive that lies about its size cannot fill the disk. A failed download is a warning; a failed listing
is an error, because the run then has no data at all.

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
                found.append({"id": artefact_id, "run": run_id, "created": created, "size": size})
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

    counts = {"runs": 0, "summaryFailed": 0, "findingsFailed": 0, "findingsMissing": 0, "overLimit": skipped_over_limit}
    for artefact in chosen:
        run_dir = os.path.join(dest, artefact["run"])
        os.makedirs(run_dir, exist_ok=True)
        if not download_one(repo, artefact, "run-summary.json", SUMMARY_CAP, run_dir, gh, log):
            counts["summaryFailed"] += 1
            continue
        counts["runs"] += 1
        companion = findings_by_run.get(artefact["run"])
        if companion is None:
            counts["findingsMissing"] += 1
        elif not download_one(repo, companion, "findings.json", FINDINGS_CAP, run_dir, gh, log):
            counts["findingsFailed"] += 1
    return counts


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
