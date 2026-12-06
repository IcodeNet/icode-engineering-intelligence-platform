#!/usr/bin/env python3
"""Gather the dashboard records of many repositories into one dataset (eip-dashboard-aggregate.yml).

Subcommands:
  plan    check the repository list and print the owner and the repository names for the App token
  fetch   for each repository, list the completed runs of the review workflow in the window, download only the
          ``<prefix>-dashboard-record`` artefacts of those runs, validate each record and write the accepted ones to
          ``<dest>/<owner>/<repo>/<runId>-<attempt>.json``; refusals go to the job summary with a reason
  merge   validate the staged records again, copy them into the output folder and write ``index.json``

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


def valid_time(value):
    if not DATE_TIME.match(value):
        return False
    try:
        datetime.datetime.fromisoformat(re.sub(r"\.\d+", "", value).replace("Z", "+00:00"))
    except ValueError:
        return False
    return True


def _no_duplicates(pairs):
    seen = {}
    for key, value in pairs:
        if key in seen:
            raise Refused("duplicate-key")
        seen[key] = value
    return seen


def _no_constants(name):
    raise Refused("not-json")


def validate_record(data, repo, run_id, max_attempt, schema):
    """Return the cleaned record, or raise Refused with a reason code."""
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
    if cleaned.get("repository") is not None and cleaned["repository"].lower() != repo.lower():
        raise Refused("repository-mismatch")
    if cleaned.get("runId") != str(run_id):
        raise Refused("run-mismatch")
    attempt = cleaned.get("runAttempt")
    if not isinstance(attempt, int) or not 1 <= attempt <= min(max_attempt, MAX_ATTEMPT):
        raise Refused("attempt-invalid")
    return cleaned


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


def list_pages(gh, path, key):
    """Yield the items of a paged listing, at most MAX_PAGES pages."""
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


def list_runs(gh, repo, workflow, cutoff):
    """Return {run id: latest attempt} of the completed review workflow runs created since cutoff."""
    path = "repos/{}/actions/workflows/{}/runs?status=completed&created=%3E%3D{}".format(
        repo, workflow, cutoff.strftime("%Y-%m-%dT%H:%M:%SZ"))
    runs = {}
    for item in list_pages(gh, path, "workflow_runs"):
        run_id, attempt = str(item.get("id")), item.get("run_attempt")
        if ID_PATTERN.match(run_id) and isinstance(attempt, int) and not isinstance(attempt, bool) and attempt >= 1:
            runs[run_id] = attempt
    return runs


def list_records(gh, repo, prefix, runs):
    """Return the unexpired dashboard-record artefacts of the given runs, newest first."""
    path = "repos/{}/actions/artifacts?name={}-dashboard-record".format(repo, prefix)
    found = []
    for item in list_pages(gh, path, "artifacts"):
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


def write_if_changed(path, data):
    """Write data unless the file already holds it. Returns True when the file changed."""
    if path.is_symlink():
        raise AggregateError("{} is a symbolic link".format(path.name))
    if path.is_file() and path.read_bytes() == data:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_bytes(data)
    os.replace(tmp, path)
    return True


def encode(value):
    return (json.dumps(value, sort_keys=True, indent=2, ensure_ascii=False) + "\n").encode("utf-8")


def fetch(repos, prefix, workflow, days, dest, gh, schema, now=None):
    """Download, validate and stage the records. Returns (counts, refusals)."""
    if not PREFIX_PATTERN.match(prefix or ""):
        raise AggregateError("artifact-prefix may hold letters, digits, '.', '_' and '-' (at most 64 characters)")
    if not WORKFLOW_PATTERN.match(workflow or ""):
        raise AggregateError("review-workflow must be a workflow file name such as eip-review.yml")
    if not isinstance(days, int) or isinstance(days, bool) or not 1 <= days <= 90:
        raise AggregateError("days must be a whole number from 1 to 90")
    cutoff = (now or datetime.datetime.now(datetime.timezone.utc)) - datetime.timedelta(days=days)
    counts = {"repositories": len(repos), "accepted": 0, "refused": 0, "repositoriesFailed": 0, "overLimit": 0}
    refusals = []
    for repo in repos:
        try:
            runs = list_runs(gh, repo, workflow, cutoff)
            artefacts = list_records(gh, repo, prefix, runs) if runs else []
        except AggregateError as error:
            counts["repositoriesFailed"] += 1
            refusals.append((repo, "-", "-", "listing-failed: " + clean(str(error))[:120]))
            continue
        room = max(0, min(MAX_RECORDS_PER_REPO, MAX_RECORDS - counts["accepted"]))
        counts["overLimit"] += max(0, len(artefacts) - room)
        for artefact in artefacts[:room]:
            try:
                if artefact["size"] > RECORD_CAP + ZIP_OVERHEAD:
                    raise Refused("archive-too-large")
                try:
                    archive = gh.get_bytes("repos/{}/actions/artifacts/{}/zip".format(repo, artefact["id"]))
                except AggregateError:
                    raise Refused("download-failed")
                record = validate_record(extract_member(archive), repo, artefact["run"], runs[artefact["run"]], schema)
            except Refused as reason:
                counts["refused"] += 1
                refusals.append((repo, artefact["run"], artefact["id"], str(reason)))
                continue
            owner, name = repo.split("/")
            target = Path(dest) / owner / name / "{}-{}.json".format(artefact["run"], record["runAttempt"])
            write_if_changed(target, encode(record))
            counts["accepted"] += 1
    return counts, refusals


def load_dir(folder, schema, repo):
    """Return the valid records of one repository folder as [(record, file name)], warning about invalid files."""
    found = []
    for path in sorted(folder.iterdir()) if folder.is_dir() else []:
        match = FILE_PATTERN.match(path.name)
        if not match or path.is_symlink() or not path.is_file():
            continue
        try:
            record = validate_record(path.read_bytes(), repo, match.group(1), int(match.group(2)), schema)
            if record["runAttempt"] != int(match.group(2)):
                raise Refused("attempt-invalid")
        except Refused as reason:
            print("::warning title=EIP dashboard::{}/{} is not used ({})".format(repo, path.name, reason))
            continue
        found.append((record, path.name))
    return found


def summarise(repo, records):
    entry = {"repository": repo, "records": len(records), "lastRun": None, "eipVersion": None, "lastGate": None,
             "lastRiskTier": None, "totals": {"gatePass": 0, "gateFail": 0, "gateAdvisory": 0, "activeFindings": 0,
                                              "totalFindings": 0, "suppressedFindings": 0}}
    totals = entry["totals"]
    for record in records:
        result = record["gate"]["result"]
        if result in ("pass", "fail", "advisory"):
            totals["gate" + result.capitalize()] += 1
        for key in ("activeFindings", "totalFindings", "suppressedFindings"):
            totals[key] += record["counts"][key]
    if records:
        last = max(records, key=lambda r: (r["timestamp"], int(r["runId"]), r["runAttempt"]))
        entry["lastRun"] = {k: last.get(k) for k in ("runId", "runAttempt", "timestamp", "event", "pullRequest", "headSha")}
        entry["eipVersion"] = last.get("eipVersion")
        entry["lastGate"] = {"result": last["gate"]["result"], "gatePassed": last["gate"]["gatePassed"]}
        entry["lastRiskTier"] = last["riskTier"]
    return entry


def merge(staged, out, repos, schema):
    """Copy the staged records into out and write out/index.json. Returns counts."""
    staged, out = Path(staged), Path(out)
    counts = {"written": 0, "unchanged": 0}
    for repo in repos:
        owner, name = repo.split("/")
        for record, file_name in load_dir(staged / owner / name, schema, repo):
            if write_if_changed(out / owner / name / file_name, encode(record)):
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
        entries.append(summarise(repo, [r for r, _ in load_dir(out / owner / name, schema, repo)]))
    write_if_changed(out / "index.json", encode({"schemaVersion": "1.0", "repositories": entries}))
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
            counts = merge(args.staged, args.out, repos, schema)
            write_summary(args.summary, "EIP dashboard: dataset", counts, [])
    except AggregateError as error:
        print("::error title=EIP dashboard::{}".format(clean(str(error))[:300]))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
