#!/usr/bin/env python3
"""Find the last commit that EIP reviewed on this pull request, for the "Since last review" block of the Review Host.

Runs in eip-pr-review.yml on pull request runs only, before the Review Host, and writes one JSON file (kind
`eip-previous-review`) to EIP_OUT, outside the checkout. The Review Host reads it from EIP_PREVIOUS_REVIEW_PATH, compares the
earlier findings with its own by their version 2 fingerprint and writes the block into report.md. The block is display only:
nothing in this file reaches a finding, its status or the gate.

Which earlier run counts (docs/design/incremental-review.md):

  - The Actions API decides. A candidate counts only when `is_review_run` of eip-baseline-command.py accepts it: a completed
    `pull_request` run of exactly the caller workflow file (from github.workflow_ref), from a branch of this repository, with
    this pull request, into the default branch, in its `pull_requests` list. It must also be another, earlier run (a smaller
    run id; a re-run keeps its run id, so it never finds itself), not cancelled, and hold an unexpired
    `<artifact-prefix>-findings` artefact of its own run and head commit. Its head commit may be the current one (a new run on
    the same head, for example after a change of base), which the compare endpoint reports as `identical`. Its gate result
    does not matter. The newest such run wins.
  - The hidden marker `<!-- eip-last-reviewed head=<40-hex> run=<digits> -->` in the sticky comment (written by
    build-pr-comment.sh from the trusted event) only adds its run to the candidates, because anyone with write access can edit
    the comment; it wins only when no newer run counts. The other candidates are the runs of the caller workflow on the pull
    request's head branch, one page of 100. All are checked newest first.
  - Fork pull requests get the status `fork` and pull requests into another branch `not-default-base`, without any API call.
  - The compare endpoint decides the view: `ahead` and `identical` compare findings; `diverged`, `behind` or a missing commit
    give `rewritten` (after a force-push or rebase only the full review shows).
  - The caller workflow blob on the earlier run's head commit and on its base commit is compared with the default branch's
    copy; a mismatch is a warning in the block, not a refusal, because the block cannot hide a current finding.

The earlier artefact is untrusted: the zip at most 10 MB, exactly one regular member `findings.json` of at most 5 MB, strict
JSON, schema version 1.x, its `headSha` equal to the run's head commit from the API and its `repository` equal to this
repository; at most 5,000 findings are read, only those with a 32-character lower-case fingerprint, and only the fingerprint,
rule id, file, severity and suppression flag. AI and EIP-Config findings are left out. A failure gives a status and a
reason code that the Review Host turns into one line. Standard library only; REST calls go through `gh`. Exit codes: 0 when
the file is written (whatever the status) or the event is not a pull request; 1 for a wiring fault (a missing or malformed
environment value), which leaves no file. The workflow passes the path to the Review Host in either case, so a missing file
gives the block's `no-lookup` line.
"""
import importlib.util
import json
import os
import re
import sys
import urllib.parse
from pathlib import Path

_HERE = Path(__file__).resolve().parent


def _load(name, file):
    spec = importlib.util.spec_from_file_location(name, _HERE / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


bc = _load("eip_baseline_command", "eip-baseline-command.py")
cw = _load("caller_workflow_change", "caller-workflow-change.py")
marker_module = _load("eip_comment_marker", "eip_comment_marker.py")

KIND = "eip-previous-review"
SCHEMA_VERSION = "1.0"
ZIP_CAP = 10 * 1024 * 1024
FINDINGS_CAP = 5 * 1024 * 1024
FINDINGS_MAX = 5_000
COMMITS_MAX = 250
FILES_LISTED_MAX = 300          # the compare endpoint lists at most 300 files
TEXT_MAX = 1_000
CANDIDATES_MAX = 10             # runs whose artefacts are looked up before the search gives up
COMMENT_PAGES_MAX = 10
BOT_LOGIN = "github-actions[bot]"
HINT = re.compile(r"<!-- eip-last-reviewed head=([0-9a-f]{40}) run=([1-9][0-9]{0,19}) -->")
COMMIT = re.compile(r"[0-9a-f]{40}")
POLICY_HASH = re.compile(r"[0-9a-f]{64}")
SCHEMA = re.compile(r"1\.[0-9]{1,4}")
PREFIX = re.compile(r"[A-Za-z0-9._-]{1,50}")
SEVERITIES = ("Info", "Minor", "Major", "Blocker")
AI_PLUGINS = ("aicodereview", "reasoningstub")
CONFIG_RULE = "EIP-Config"
TRUSTED_PREFIXES = (".github/workflows/", ".github/eip/")


class ConfigError(Exception):
    """A missing or malformed environment value: a wiring fault."""


class Stop(Exception):
    """The lookup ends with `status` and `reason`, and any fields already known."""

    def __init__(self, status, reason, **known):
        super().__init__(reason)
        self.status, self.reason, self.known = status, reason, known


def _need(environ, name, pattern):
    value = environ.get(name, "")
    if not re.fullmatch(pattern, value):
        raise ConfigError(f"{name} is missing or malformed")
    return value


def result(status, reason=None, **fields):
    out = {"kind": KIND, "schemaVersion": SCHEMA_VERSION, "status": status, "reason": reason}
    out.update(fields)
    return out


# ---------------------------------------------------------------------------------------------------------------------
# Candidates
# ---------------------------------------------------------------------------------------------------------------------

def marker_hint(gh, repo, pr_number, comment_key):
    """(head, run id) from the hidden marker of this review's sticky comment, or None. Any API failure is no hint."""
    try:
        sticky = marker_module.marker(comment_key)
    except ValueError:
        return None
    try:
        for page in range(1, COMMENT_PAGES_MAX + 1):
            comments = gh.api(f"repos/{repo}/issues/{pr_number}/comments?per_page=100&page={page}") or []
            comments = comments if isinstance(comments, list) else []
            for c in comments:
                user = c.get("user") if isinstance(c, dict) else None
                body = c.get("body") if isinstance(c, dict) else None
                if isinstance(user, dict) and user.get("login") == BOT_LOGIN and isinstance(body, str) and body.startswith(sticky):
                    match = HINT.search(body[:20_000])
                    return (match.group(1), int(match.group(2))) if match else None
            if len(comments) < 100:
                return None
    except (RuntimeError, ValueError, OSError):
        return None
    return None


def candidate_runs(gh, ctx):
    """(run, source) pairs, newest first: the runs of the caller workflow on the head branch, and the marker's run among them."""
    hint = marker_hint(gh, ctx["repo"], ctx["pr"], ctx["comment_key"])
    marked = None
    if hint:
        try:
            run = gh.get_optional(f"repos/{ctx['repo']}/actions/runs/{hint[1]}")
        except (RuntimeError, ValueError, OSError):
            run = None
        if isinstance(run, dict) and type(run.get("id")) is int and run.get("head_sha") == hint[0]:
            marked = run
    workflow_file = urllib.parse.quote(ctx["workflow"].rsplit("/", 1)[-1], safe="")
    branch = urllib.parse.quote(ctx["head_ref"], safe="")
    listing = gh.get_optional(f"repos/{ctx['repo']}/actions/workflows/{workflow_file}/runs?branch={branch}"
                              f"&event=pull_request&status=completed&per_page=100") or {}
    runs = listing.get("workflow_runs") if isinstance(listing, dict) else None
    runs = [r for r in (runs if isinstance(runs, list) else []) if isinstance(r, dict) and type(r.get("id")) is int]
    by_id = {r["id"]: r for r in runs}
    if marked is not None:
        by_id[marked["id"]] = marked
    for run_id in sorted(by_id, reverse=True):
        yield by_id[run_id], "marker" if marked is not None and run_id == marked["id"] else "search"


def counts(run, ctx):
    """The base commit of this pull request's entry in `run` when the run counts as an earlier review, else None. The run may be
    on the current head commit; it must be another run than this one, with a smaller id."""
    if not isinstance(run, dict) or type(run.get("id")) is not int or run["id"] >= ctx["run_id"]:
        return None
    head = run.get("head_sha")
    if not (isinstance(head, str) and COMMIT.fullmatch(head)) or run.get("conclusion") == "cancelled":
        return None
    return bc.is_review_run(run, ctx["repo"], head, ctx["workflow"], ctx["pr"], ctx["default_branch"])


def findings_artefact(gh, ctx, run):
    """The unexpired `<prefix>-findings` artefact of `run` itself, or None."""
    name = ctx["artefact"]
    listing = gh.api(f"repos/{ctx['repo']}/actions/runs/{run['id']}/artifacts?name={urllib.parse.quote(name, safe='')}&per_page=100") or {}
    found = [a for a in (listing.get("artifacts") or []) if isinstance(a, dict) and a.get("name") == name and not a.get("expired")
             and isinstance(a.get("workflow_run"), dict) and a["workflow_run"].get("id") == run["id"]
             and a["workflow_run"].get("head_sha") == run["head_sha"] and type(a.get("id")) is int]
    return max(found, key=lambda a: (str(a.get("created_at") or ""), a["id"])) if found else None


def find_previous(gh, ctx):
    """(run, base commit, artefact, source) of the newest earlier review with a findings artefact, or None."""
    tried = 0
    for run, source in candidate_runs(gh, ctx):
        base_sha = counts(run, ctx)
        if not base_sha:
            continue
        tried += 1
        artefact = findings_artefact(gh, ctx, run)
        if artefact:
            return run, base_sha, artefact, source
        if tried >= CANDIDATES_MAX:
            break
    return None


# ---------------------------------------------------------------------------------------------------------------------
# The earlier artefact
# ---------------------------------------------------------------------------------------------------------------------

def download(gh, ctx, artefact, work_dir):
    size = artefact.get("size_in_bytes")
    if type(size) is not int or size < 0 or size > ZIP_CAP:
        raise Stop("refused", "bad-artefact")
    dest = Path(work_dir) / f"previous-{artefact['id']}.zip"
    gh.download(f"repos/{ctx['repo']}/actions/artifacts/{artefact['id']}/zip", str(dest))
    try:
        if dest.stat().st_size > ZIP_CAP:
            raise Stop("refused", "bad-artefact")
        return bc.read_expected_member(dest, "findings.json", FINDINGS_CAP)
    except bc.Refused:
        raise Stop("refused", "bad-artefact")
    finally:
        dest.unlink(missing_ok=True)


def read_findings(data, repo, head_sha):
    """(records, policy hash) of the earlier findings.json, or Stop("refused", <reason>)."""
    try:
        doc = json.loads(data.decode("utf-8"), parse_constant=bc._pub._reject_constant)
    except (ValueError, RecursionError, UnicodeDecodeError):
        raise Stop("refused", "bad-artefact")
    if not isinstance(doc, dict):
        raise Stop("refused", "bad-artefact")
    version = doc.get("schemaVersion")
    if not (isinstance(version, str) and SCHEMA.fullmatch(version)):
        raise Stop("refused", "unsupported-schema")
    if doc.get("headSha") != head_sha:
        raise Stop("refused", "head-mismatch")
    repository = doc.get("repository")
    if not (isinstance(repository, str) and repository.lower() == repo.lower()):
        raise Stop("refused", "repository-mismatch")
    findings = doc.get("findings")
    if not isinstance(findings, list):
        raise Stop("refused", "bad-artefact")
    records, seen = [], set()
    for f in findings[:FINDINGS_MAX]:
        if not isinstance(f, dict) or bc._field(f, "IsSuppressed", "isSuppressed") is True:
            continue
        rule = bc._field(f, "Rule", "rule")
        plugin = bc._field(f, "sourcePlugin", "SourcePlugin")
        if rule == CONFIG_RULE or (isinstance(plugin, str) and plugin.lower() in AI_PLUGINS):
            continue
        fp = bc._field(f, "fingerprintV2", "FingerprintV2")
        if not (isinstance(fp, str) and bc.FINGERPRINT.fullmatch(fp)) or fp in seen:
            continue
        seen.add(fp)
        path = bc._field(f, "File", "file")
        severity = bc._field(f, "severity", "Severity")
        records.append({
            "fingerprint": fp,
            "rule": rule if isinstance(rule, str) and bc.RULE.fullmatch(rule) else None,
            "file": path[:TEXT_MAX] if isinstance(path, str) and path else None,
            "severity": severity if severity in SEVERITIES else None,
        })
    policy = doc.get("policy")
    sha = policy.get("sha256") if isinstance(policy, dict) else None
    return records, sha if isinstance(sha, str) and POLICY_HASH.fullmatch(sha) else None


# ---------------------------------------------------------------------------------------------------------------------
# Compare and workflow checks
# ---------------------------------------------------------------------------------------------------------------------

def workflow_mismatch(gh, ctx, previous_head, base_sha):
    """True unless the caller workflow file has the default branch's blob on the earlier head commit and on its base commit."""
    try:
        default_sha = bc.default_branch_sha(gh, ctx["repo"], ctx["default_branch"])
        default_blob = bc._blob_sha(gh, ctx["repo"], ctx["workflow"], default_sha)
        return default_blob is None or any(bc._blob_sha(gh, ctx["repo"], ctx["workflow"], ref) != default_blob for ref in (previous_head, base_sha))
    except (bc.Rejected, RuntimeError, ValueError, OSError):
        return True


def commit_entry(c):
    if not isinstance(c, dict) or not (isinstance(c.get("sha"), str) and COMMIT.fullmatch(c["sha"])):
        return None
    message = (c.get("commit") or {}).get("message") if isinstance(c.get("commit"), dict) else None
    subject = message.splitlines()[0] if isinstance(message, str) and message.strip() else ""
    parents = c.get("parents")
    return {"sha": c["sha"], "subject": subject[:TEXT_MAX], "merge": isinstance(parents, list) and len(parents) > 1}


def changed_since(compare, policy_path):
    commits = [e for e in (commit_entry(c) for c in (compare.get("commits") or [])[-COMMITS_MAX:]) if e]
    commits.reverse()  # newest first
    files = [f.get("filename") for f in (compare.get("files") or []) if isinstance(f, dict)]
    files = [f[:TEXT_MAX] for f in files if isinstance(f, str) and f]
    total = compare.get("total_commits")
    trusted = any(f.startswith(TRUSTED_PREFIXES) or (policy_path and f == policy_path) for f in files)
    return {
        "commitsTotal": total if type(total) is int and total >= 0 else len(commits),
        "commits": commits,
        "files": files,
        "filesPartial": len(files) >= FILES_LISTED_MAX,
        "trustedPathsChanged": trusted,
    }


# ---------------------------------------------------------------------------------------------------------------------
# The lookup
# ---------------------------------------------------------------------------------------------------------------------

def context(environ):
    if environ.get("EIP_EVENT_NAME") != "pull_request":
        return None
    repo = _need(environ, "GITHUB_REPOSITORY", r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}")
    head_ref = environ.get("EIP_HEAD_REF", "")
    if not (0 < len(head_ref) <= 255) or any(ord(ch) < 32 or ord(ch) == 127 for ch in head_ref):
        raise ConfigError("EIP_HEAD_REF is missing or malformed")
    prefix = environ.get("EIP_ARTEFACT_PREFIX") or "eip"
    if not PREFIX.fullmatch(prefix):
        raise ConfigError("EIP_ARTEFACT_PREFIX is malformed")
    return {
        "repo": repo,
        "fork": environ.get("EIP_HEAD_REPO_FORK") == "true",
        "pr": int(_need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")),
        "head": _need(environ, "EIP_HEAD_SHA", r"[0-9a-f]{40}"),
        "run_id": int(_need(environ, "GITHUB_RUN_ID", r"[1-9][0-9]{0,19}")),
        "head_ref": head_ref,
        "base_ref": _need(environ, "EIP_BASE_REF", r"[^\x00-\x1f\x7f]{1,255}"),
        "default_branch": _need(environ, "EIP_DEFAULT_BRANCH", r"[^\x00-\x1f\x7f]{1,255}"),
        "workflow_ref": environ.get("EIP_WORKFLOW_REF", ""),
        "artefact": f"{prefix}-findings",
        "policy_path": cw.normalise_repo_path(environ.get("EIP_POLICY_PATH", "")),
        "comment_key": environ.get("EIP_COMMENT_KEY", ""),
    }


def lookup(gh, ctx, work_dir):
    """The content of the result file for a pull request run."""
    if ctx["fork"]:
        return result("fork", "fork")
    if ctx["base_ref"] != ctx["default_branch"]:
        return result("not-default-base", "not-default-base")
    parsed = cw.parse_workflow_ref(ctx["workflow_ref"])
    if not parsed or f"{parsed[0]}/{parsed[1]}".lower() != ctx["repo"].lower():
        return result("unavailable", "workflow-unknown")
    ctx = dict(ctx, workflow=parsed[2])
    known = {}
    try:
        found = find_previous(gh, ctx)
        if not found:
            return result("no-previous-run", "no-previous-run")
        run, base_sha, artefact, source = found
        known = {"previousRunId": run["id"], "previousHeadSha": run["head_sha"]}
        compare = gh.get_optional(f"repos/{ctx['repo']}/compare/{run['head_sha']}...{ctx['head']}")
        status = compare.get("status") if isinstance(compare, dict) else None
        if status not in ("ahead", "identical"):
            return result("rewritten", "rewritten", **known)
        since = changed_since(compare, ctx["policy_path"])
        mismatch = workflow_mismatch(gh, ctx, run["head_sha"], base_sha)
        records, policy_sha = read_findings(download(gh, ctx, artefact, work_dir), ctx["repo"], run["head_sha"])
    except Stop as stop:
        return result(stop.status, stop.reason, **known)
    except (RuntimeError, ValueError, OSError, bc.Rejected):
        return result("unavailable", "api-failed", **known)
    return result("found", None, source=source, compareStatus=status, workflowMismatch=mismatch,
                  previousPolicySha256=policy_sha, findings=records, **known, **since)


NOTICES = {
    "found": "found the last reviewed commit",
    "fork": "not built for a fork pull request",
    "not-default-base": "built only for pull requests into the default branch",
    "no-previous-run": "no earlier completed review run of this pull request with a findings artefact",
    "rewritten": "the last reviewed commit is not in the branch history (force-push or rebase): full review only",
    "unavailable": "the earlier run could not be looked up",
    "refused": "the earlier run's findings were refused",
}


def main(argv=None, environ=None, gh=None):
    environ = os.environ if environ is None else environ
    try:
        ctx = context(environ)
        if ctx is None:
            print("EIP since last review: not a pull request run; nothing to look up.")
            return 0
        out = Path(_need(environ, "EIP_OUT", r".{1,4096}"))
        out.parent.mkdir(parents=True, exist_ok=True)
        doc = lookup(gh or bc.Gh(), ctx, out.parent)
        out.write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")
    except (ConfigError, OSError) as err:
        print(f"::error title=EIP since last review::{err}", file=sys.stderr)
        return 1
    reason = f" (reason {doc['reason']})" if doc.get("reason") else ""
    print(f"::notice title=EIP since last review::{NOTICES[doc['status']]}{reason}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
