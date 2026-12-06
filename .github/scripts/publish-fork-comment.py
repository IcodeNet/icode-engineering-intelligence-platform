#!/usr/bin/env python3
"""Publish the sticky EIP comment for a pull request from a fork.

Runs in the reusable workflow eip-publish-fork-comment.yml, which a `workflow_run` caller starts after the EIP review run
of a fork pull request. Everything that comes from the fork is untrusted data: the two artefacts (report.md and
run-summary.json) are read as bytes, never written to a path the fork names, never executed and never trusted for the
identity of the pull request.

What is trusted: the `workflow_run` event fields that the workflow passes in the environment (they are set by GitHub),
and the REST answers of this repository's API.

Steps: validate the environment, resolve the pull request from the trusted head commit (refuse unless it is a pull request
of this repository from the same head repository and commit), download the two artefacts of the triggering run (size
checked first), read exactly the two expected files from the zips in memory, cut a long Findings list at a whole finding
(eip_comment_budget.py beside this script), sanitise the report, add a gate line from a
strictly validated run-summary.json and update or create the sticky comment that github-actions[bot] owns.

Uses the `gh` CLI for REST calls (GH_TOKEN in the environment). Standard library only. Exit codes: 0 done or refused
(a refusal logs a ::warning:: and posts nothing), 1 an unexpected failure (API or I/O error).
"""
import importlib.util
import json
import os
import re
import stat
import subprocess
import sys
import urllib.parse
import zipfile
from pathlib import Path

# The comment size budget, shared with build-pr-comment.sh: a long Findings list is cut at a whole finding before sanitising.
_BUDGET_SPEC = importlib.util.spec_from_file_location("eip_comment_budget", Path(__file__).resolve().parent / "eip_comment_budget.py")
budget_module = importlib.util.module_from_spec(_BUDGET_SPEC)
_BUDGET_SPEC.loader.exec_module(budget_module)
# The marker rule, shared with add-setup-status-to-comment.py: EIP_COMMENT_KEY (the comment-key input) names the review in the marker.
_MARKER_SPEC = importlib.util.spec_from_file_location("eip_comment_marker", Path(__file__).resolve().parent / "eip_comment_marker.py")
marker_module = importlib.util.module_from_spec(_MARKER_SPEC)
_MARKER_SPEC.loader.exec_module(marker_module)

MARKER = marker_module.DEFAULT_MARKER
BOT_LOGIN = "github-actions[bot]"
ZIP_CAP = 2 * 1024 * 1024          # bytes of one downloaded artefact zip
REPORT_CAP = 512 * 1024            # bytes of report.md after extraction
SUMMARY_CAP = 256 * 1024           # bytes of run-summary.json after extraction
BODY_CAP = 60000                   # characters of the comment (GitHub allows 65536)
MAX_COMMENT_PAGES = 30
REPORT_NAME = "report.md"
SUMMARY_NAME = "run-summary.json"
SUPPORTED_SUMMARY_VERSION = re.compile(r"^1\.[0-9]+")  # major version 1 only
ZWSP = "\u200b"
CUT_NOTE = "_The report is cut here. The full report is in the artefact of the run._"


class Refused(Exception):
    """The input from the fork is not acceptable. Nothing is posted; the run ends cleanly with a warning."""


class ConfigError(Exception):
    """A trusted value (event field or workflow input) is missing or malformed: a wiring fault, so the run fails."""


# ---------------------------------------------------------------------------------------------------------------------
# Extraction of the two expected files from an artefact zip (in memory, nothing is written to disk)
# ---------------------------------------------------------------------------------------------------------------------

def read_expected_member(zip_path, expected_name, max_bytes):
    """Return the bytes of the single member `expected_name`; refuse a zip that holds anything else.

    The zip must hold exactly one entry, named exactly `expected_name`: no directory, no path separator, no `..`, no
    absolute path, no symbolic link, no encrypted entry, no duplicate and nothing extra. The content is read with a bound,
    so a header that lies about the size cannot make this allocate more than `max_bytes` + 1.
    """
    try:
        archive = zipfile.ZipFile(zip_path)
    except (zipfile.BadZipFile, OSError) as err:
        raise Refused(f"{expected_name}: the artefact is not a readable zip ({err.__class__.__name__})")
    with archive:
        infos = archive.infolist()
        if not infos:
            raise Refused(f"{expected_name}: the artefact zip is empty")
        for info in infos:
            name = info.filename
            if name != expected_name:
                raise Refused(f"{expected_name}: the artefact zip holds an unexpected entry ({_safe_repr(name)}); only {expected_name} is read")
        if len(infos) != 1:
            raise Refused(f"{expected_name}: the artefact zip holds the entry more than once")
        info = infos[0]
        if "/" in info.filename or "\\" in info.filename or ".." in info.filename or info.filename.startswith(("/", "~")):
            raise Refused(f"{expected_name}: unsafe entry name")
        if info.flag_bits & 0x1:
            raise Refused(f"{expected_name}: the entry is encrypted")
        if info.is_dir():
            raise Refused(f"{expected_name}: the entry is a directory")
        mode = (info.external_attr >> 16) & 0xFFFF
        if stat.S_ISLNK(mode):
            raise Refused(f"{expected_name}: the entry is a symbolic link")
        if stat.S_IFMT(mode) and not stat.S_ISREG(mode):
            raise Refused(f"{expected_name}: the entry is not a regular file")
        if info.file_size > max_bytes:
            raise Refused(f"{expected_name}: the entry is larger than {max_bytes} bytes")
        try:
            with archive.open(info) as handle:
                data = handle.read(max_bytes + 1)
        except (zipfile.BadZipFile, RuntimeError, OSError, NotImplementedError) as err:
            raise Refused(f"{expected_name}: the entry cannot be read ({err.__class__.__name__})")
        if len(data) > max_bytes:
            raise Refused(f"{expected_name}: the entry is larger than {max_bytes} bytes")
        return data


def _safe_repr(text):
    return repr(text[:60])


# ---------------------------------------------------------------------------------------------------------------------
# Sanitising of the report and the gate line
# ---------------------------------------------------------------------------------------------------------------------

# Control characters except tab and newline, C1 controls, bidirectional overrides and isolates, zero-width characters, the
# byte order mark and the Unicode line and paragraph separators.
# Also the Arabic letter mark, the soft hyphen, the Mongolian vowel separator, the variation selectors and the tag block.
_UNSAFE_CHARS = re.compile(
    "[\\x00-\\x08\\x0b\\x0c\\x0e-\\x1f\\x7f\\u0080-\\u009f\\u00ad\\u061c\\u180e\\u200b-\\u200f\\u2028-\\u202e\\u2060-\\u2069"
    "\\ufe00-\\ufe0f\\ufeff\\U000e0000-\\U000e007f\\U000e0100-\\U000e01ef]"
)
_BARE_AMP = re.compile(r"&(?!(?:amp|lt|gt);)")
_DETAILS_LINE = re.compile(r"^(?:<details>|</details>)$")
_SUMMARY_LINE = re.compile(r"^<summary><strong>(.*)</strong></summary>$")
_AT_ENTITY = re.compile(r"&(?:#0*64|#[xX]0*40|commat);")
_AT_NAME = re.compile(r"@(?=[A-Za-z0-9_])")
_FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})")


def sanitise_report(text, max_chars):
    """Neutralise the active parts of untrusted report text. Formatting and links still render.

    - control, bidirectional, zero-width, variation-selector and tag characters are removed;
    - `&#64;` and the other entity forms of `@` become `@` plus a zero-width space, and every other `&` that does not start
      `&amp;`, `&lt;` or `&gt;` becomes `&amp;`, so no character reference (such as the `&#111;` in `@&#111;ctocat`) is decoded;
    - the lines `<details>` and `</details>` are dropped and `<summary><strong>X</strong></summary>` becomes `**X**`, the
      only HTML that the report writer emits; every other `<` becomes `&lt;`, so no tag, comment, script or marker survives;
    - every `@` that starts a name gets a zero-width space after it, so nobody is notified;
    - Markdown images are broken (`![` becomes `!\\[`), so the fork cannot make GitHub load an image;
    - the text is cut at a line boundary to `max_chars`, and an open code fence is closed.
    """
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    text = _UNSAFE_CHARS.sub("", text)
    text = _AT_ENTITY.sub("@" + ZWSP, text)
    text = _BARE_AMP.sub("&amp;", text)
    text = "\n".join(_plain_line(line) for line in text.split("\n") if not _DETAILS_LINE.match(line))
    text = text.replace("<", "&lt;")
    text = _AT_NAME.sub("@" + ZWSP, text)
    text = text.replace("![", "!\\[")
    note = ""
    if len(text) > max_chars:
        cut = text.rfind("\n", 0, max_chars)
        text = text[: cut if cut > 0 else max_chars]
        note = CUT_NOTE
    return _close_fence(text.rstrip("\n")), note


def _plain_line(line):
    match = _SUMMARY_LINE.match(line)
    if match and "<" not in match.group(1):
        return "**" + match.group(1) + "**"
    return line


def quote_block(text):
    """Put every line in a block quote, so the fork's text cannot break out below the trusted header."""
    return "\n".join(("> " + line) if line else ">" for line in text.split("\n"))


def _close_fence(text):
    open_fence = None
    for line in text.split("\n"):
        match = _FENCE.match(line)
        if not match:
            continue
        fence = match.group(1)
        if open_fence is None:
            open_fence = fence
        elif fence[0] == open_fence[0] and len(fence) >= len(open_fence) and line.strip() == fence:
            open_fence = None
    if open_fence is not None:
        return text + "\n" + open_fence
    return text


def _reject_constant(value):
    raise ValueError(f"constant {value} is not allowed")


def gate_line(summary_bytes):
    """A one-line gate result from run-summary.json, or None. Only enumerated values reach the output, never fork text."""
    if summary_bytes is None:
        return None
    try:
        doc = json.loads(summary_bytes.decode("utf-8"), parse_constant=_reject_constant)
    except (ValueError, RecursionError, UnicodeDecodeError):
        return None
    if not isinstance(doc, dict):
        return None
    version = doc.get("SchemaVersion")
    if not (isinstance(version, str) and SUPPORTED_SUMMARY_VERSION.match(version)):
        return None  # only major version 1 of run-summary.json is read
    passed = doc.get("GatePassed")
    if type(passed) is not bool:
        return None
    parts = ["passed" if passed else "failed"]
    active = doc.get("ActiveFindings")
    if type(active) is int and 0 <= active <= 1_000_000:
        parts.append(f"{active} active finding(s)")
    metrics = doc.get("PrRiskMetrics")
    tier = metrics.get("RiskTier") if isinstance(metrics, dict) else None
    if isinstance(tier, str) and tier in ("Low", "Medium", "High"):
        parts.append(f"risk tier {tier}")
    return "**Gate result as reported by the run (not verified):** " + "; ".join(parts)


DOC_URL = "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/wiki/Fork-pull-requests.md"


def build_body(report_text, summary_bytes, run_url, head_sha, marker=MARKER):
    """The comment body: the sticky marker once, a fixed header, the reported gate line, then the report in a block quote."""
    lines = [
        marker,
        "# iCode Engineering Intelligence Platform (EIP) Report",
        "",
        f"**Fork pull request.** Published by a separate workflow from the review run [`{run_url.rsplit('/', 1)[-1]}`]({run_url}) "
        f"for commit `{head_sha[:12]}`. The quoted report and the gate result below come from files that the pull request's "
        "own workflow run uploaded, so its author controls them and they are not evidence. HTML, mentions and images are "
        "neutralised; formatting and links still render. This comment never gates. The required EIP check is trustworthy only "
        "when the caller workflow is protected (code owner review on `.github/workflows/` and `.github/eip/`, or an organisation "
        f"ruleset with required workflows); see [Fork pull requests]({DOC_URL}).",
        "",
    ]
    gate = gate_line(summary_bytes)
    if gate:
        lines += [gate, ""]
    header = "\n".join(lines) + "\n"
    budget = BODY_CAP - len(header) - 400
    body = None
    report = report_text
    # Whole findings go first: the Findings list is cut at a whole finding, with one line that counts the rest. Sanitising and
    # quoting change the length, so the budget of the raw report shrinks until the body fits.
    for _ in range(6):
        report, _dropped = budget_module.trim_findings(report_text, budget)
        if budget_module.size(report) > budget:
            break  # no Findings list to cut, or too little: the line cut below decides
        text, _note = sanitise_report(report, len(report) * 8 + 1)
        candidate = header + quote_block(text) + "\n"
        if budget_module.size(candidate) <= BODY_CAP:
            body = candidate
            break
        budget -= budget_module.size(candidate) - BODY_CAP + 200
    # The backstop: a cut at a line boundary, with an open code fence closed.
    budget = BODY_CAP - len(header) - 400
    for _ in range(6 if body is None else 0):
        text, note = sanitise_report(report, budget)
        body = header + quote_block(text) + ("\n\n" + note if note else "") + "\n"
        if len(body) <= BODY_CAP:
            break
        budget -= len(body) - BODY_CAP + 200
    if not body.startswith(marker) or body.count(marker) != 1 or len(body) > BODY_CAP:
        raise Refused("the comment body failed its own checks")
    return body


# ---------------------------------------------------------------------------------------------------------------------
# GitHub REST through the gh CLI
# ---------------------------------------------------------------------------------------------------------------------

class Gh:
    """Thin wrapper over `gh api`; tests replace it with a fake that has the same methods."""

    def __init__(self, gh="gh"):
        self.gh = gh

    def api(self, path, method="GET", payload=None):
        cmd = [self.gh, "api", "-H", "Accept: application/vnd.github+json", "-X", method, path]
        data = None
        if payload is not None:
            cmd += ["--input", "-"]
            data = json.dumps(payload).encode("utf-8")
        result = subprocess.run(cmd, input=data, capture_output=True, timeout=120, check=False)
        if result.returncode != 0:
            raise RuntimeError(f"gh api {method} {path} failed: {result.stderr.decode('utf-8', 'replace').strip()[:300]}")
        out = result.stdout.decode("utf-8", "replace").strip()
        return json.loads(out) if out else None

    def download(self, path, dest):
        cmd = [self.gh, "api", "-H", "Accept: application/vnd.github+json", path]
        with open(dest, "wb") as handle:
            result = subprocess.run(cmd, stdout=handle, stderr=subprocess.PIPE, timeout=180, check=False)
        if result.returncode != 0:
            raise RuntimeError(f"gh api download {path} failed: {result.stderr.decode('utf-8', 'replace').strip()[:300]}")


# ---------------------------------------------------------------------------------------------------------------------
# Pull request resolution from the trusted event, never from the artefact
# ---------------------------------------------------------------------------------------------------------------------

def resolve_pull_request(gh, ctx):
    """Return the number of the one open pull request of this repository whose head is the run's head commit.

    Candidates come from the commit's pull requests and from the open pull requests of the fork's head branch. A candidate
    counts only when it is open, its base repository is this repository, its head commit is the run's head commit and its
    head repository has the run's head repository id (and is not this repository). Anything else is refused.
    """
    repo = ctx["repository"]
    candidates = {}
    listing = gh.api(f"repos/{repo}/commits/{ctx['head_sha']}/pulls?per_page=100") or []
    for pr in listing:
        if isinstance(pr, dict) and isinstance(pr.get("number"), int):
            candidates[pr["number"]] = pr
    if ctx.get("head_owner") and ctx.get("head_branch"):
        head = urllib.parse.quote(f"{ctx['head_owner']}:{ctx['head_branch']}", safe="")
        for pr in gh.api(f"repos/{repo}/pulls?state=open&head={head}&per_page=100") or []:
            if isinstance(pr, dict) and isinstance(pr.get("number"), int):
                candidates.setdefault(pr["number"], pr)
    matches = [pr for pr in candidates.values() if _pull_request_matches(pr, ctx)]
    if not matches:
        raise Refused(
            f"no open pull request of {repo} has head commit {ctx['head_sha'][:12]} from head repository id {ctx['head_repo_id']}; "
            "nothing is posted (the pull request may be closed, or its head moved on)"
        )
    if len(matches) > 1:
        raise Refused(f"{len(matches)} pull requests match the head commit; nothing is posted")
    return matches[0]["number"]


def _pull_request_matches(pr, ctx):
    try:
        if pr.get("state") != "open":
            return False
        base_repo = (pr.get("base") or {}).get("repo") or {}
        head = pr.get("head") or {}
        head_repo = head.get("repo") or {}
        if str(base_repo.get("full_name", "")).lower() != ctx["repository"].lower():
            return False
        if str(base_repo.get("id", "")) != ctx["repository_id"]:
            return False
        if head.get("sha") != ctx["head_sha"]:
            return False
        if str(head_repo.get("id", "")) != ctx["head_repo_id"]:
            return False
        if str(head_repo.get("full_name", "")).lower() == ctx["repository"].lower():
            return False
        return True
    except AttributeError:
        return False


# ---------------------------------------------------------------------------------------------------------------------
# Artefacts
# ---------------------------------------------------------------------------------------------------------------------

def fetch_artefact_member(gh, ctx, artefact_name, member_name, max_bytes, work_dir):
    """Download the artefact `artefact_name` of the triggering run and return the bytes of `member_name`, or None if absent."""
    repo = ctx["repository"]
    query = urllib.parse.quote(artefact_name, safe="")
    listing = gh.api(f"repos/{repo}/actions/runs/{ctx['run_id']}/artifacts?name={query}&per_page=100") or {}
    found = [a for a in listing.get("artifacts", []) if isinstance(a, dict) and a.get("name") == artefact_name and not a.get("expired")]
    if not found:
        return None
    if len(found) > 1:
        raise Refused(f"{artefact_name}: more than one artefact has this name")
    artefact = found[0]
    run = artefact.get("workflow_run") or {}
    if run.get("id") is not None and str(run.get("id")) != ctx["run_id"]:
        raise Refused(f"{artefact_name}: the artefact belongs to another run")
    if run.get("head_sha") is not None and run.get("head_sha") != ctx["head_sha"]:
        raise Refused(f"{artefact_name}: the artefact belongs to another commit")
    size = artefact.get("size_in_bytes")
    if type(size) is not int or size < 0 or size > ZIP_CAP:
        raise Refused(f"{artefact_name}: the artefact is larger than {ZIP_CAP} bytes")
    artefact_id = artefact.get("id")
    if type(artefact_id) is not int:
        raise Refused(f"{artefact_name}: the artefact has no usable id")
    dest = Path(work_dir) / f"{artefact_id}.zip"
    gh.download(f"repos/{repo}/actions/artifacts/{artefact_id}/zip", str(dest))
    if dest.stat().st_size > ZIP_CAP:
        raise Refused(f"{artefact_name}: the downloaded zip is larger than {ZIP_CAP} bytes")
    return read_expected_member(dest, member_name, max_bytes)


# ---------------------------------------------------------------------------------------------------------------------
# The sticky comment
# ---------------------------------------------------------------------------------------------------------------------

def upsert_comment(gh, repo, number, body, marker=MARKER):
    """Update the oldest comment that github-actions[bot] wrote and that starts with this review's marker, or create one.

    Returns "updated" or "created". The default marker and a keyed marker never match each other's comments.
    """
    own = []
    for page in range(1, MAX_COMMENT_PAGES + 1):
        comments = gh.api(f"repos/{repo}/issues/{number}/comments?per_page=100&page={page}") or []
        for comment in comments:
            user = comment.get("user") or {}
            if user.get("login") == BOT_LOGIN and user.get("type") == "Bot" and (comment.get("body") or "").startswith(marker):
                own.append(comment)
        if len(comments) < 100:
            break
    if own:
        target = min(own, key=lambda c: c["id"])
        gh.api(f"repos/{repo}/issues/comments/{target['id']}", method="PATCH", payload={"body": body})
        return "updated"
    gh.api(f"repos/{repo}/issues/{number}/comments", method="POST", payload={"body": body})
    return "created"


# ---------------------------------------------------------------------------------------------------------------------
# Environment and main
# ---------------------------------------------------------------------------------------------------------------------

_PATTERNS = {
    "repository": r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}",
    "head_repo_full_name": r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}",
    "repository_id": r"[0-9]{1,20}",
    "head_repo_id": r"[0-9]{1,20}",
    "run_id": r"[0-9]{1,20}",
    "head_sha": r"[0-9a-f]{40}",
    "artifact_prefix": r"[A-Za-z0-9._-]{1,64}",
    "server_url": r"https://[A-Za-z0-9.-]{1,100}",
}
_OWNER = r"[A-Za-z0-9_-]{1,60}"
_REF = r"[0-9a-f]{40}|v[0-9][0-9A-Za-z.+-]{0,59}"
_ENV = {
    "repository": "EIP_REPOSITORY",
    "repository_id": "EIP_REPOSITORY_ID",
    "run_id": "EIP_RUN_ID",
    "run_event": "EIP_RUN_EVENT",
    "head_sha": "EIP_HEAD_SHA",
    "head_repo_id": "EIP_HEAD_REPO_ID",
    "head_repo_full_name": "EIP_HEAD_REPO_FULL_NAME",
    "head_owner": "EIP_HEAD_OWNER",
    "head_branch": "EIP_HEAD_BRANCH",
    "artifact_prefix": "EIP_ARTIFACT_PREFIX",
    "server_url": "EIP_SERVER_URL",
    "eip_ref": "EIP_REF",
    "comment_key": "EIP_COMMENT_KEY",
}


def read_context(environ):
    ctx = {key: environ.get(var, "") for key, var in _ENV.items()}
    for key, pattern in _PATTERNS.items():
        if not re.fullmatch(pattern, ctx[key]):
            raise ConfigError(f"{_ENV[key]} is missing or malformed")
    if not marker_module.valid_key(ctx["comment_key"]):
        raise ConfigError("EIP_COMMENT_KEY must be empty or letters, digits and '-', at most 40 characters")
    ctx["marker"] = marker_module.marker(ctx["comment_key"])
    if not re.fullmatch(_REF, ctx["eip_ref"]):
        raise ConfigError("EIP_REF must be a full 40-character commit SHA or a release tag such as v1.2.0")
    if not re.fullmatch(_OWNER, ctx["head_owner"]):
        ctx["head_owner"] = ""
    if len(ctx["head_branch"]) > 250 or "\n" in ctx["head_branch"] or "\r" in ctx["head_branch"]:
        ctx["head_branch"] = ""
    return ctx


def run(environ, gh, work_dir):
    ctx = read_context(environ)
    if ctx["run_event"] != "pull_request":
        raise Refused("the triggering run was not a pull_request run")
    if ctx["head_repo_full_name"].lower() == ctx["repository"].lower():
        raise Refused("the pull request is from this repository; the review job posts its comment")
    number = resolve_pull_request(gh, ctx)
    report_bytes = fetch_artefact_member(gh, ctx, f"{ctx['artifact_prefix']}-report", REPORT_NAME, REPORT_CAP, work_dir)
    if report_bytes is None:
        raise Refused("the run uploaded no report artefact; nothing is posted")
    summary_bytes = None
    try:
        summary_bytes = fetch_artefact_member(gh, ctx, f"{ctx['artifact_prefix']}-run-summary", SUMMARY_NAME, SUMMARY_CAP, work_dir)
    except Refused as err:
        print(f"::warning::{err}; the comment has no gate line")
    run_url = f"{ctx['server_url']}/{ctx['repository']}/actions/runs/{ctx['run_id']}"
    # A keyed comment carries no "EIP Review Report", which EIP 1.7.0 and earlier take for their own comment.
    report_text = marker_module.without_legacy_signature(report_bytes.decode("utf-8", "replace"), ctx["comment_key"])
    body = build_body(report_text, summary_bytes, run_url, ctx["head_sha"], ctx["marker"])
    action = upsert_comment(gh, ctx["repository"], number, body, ctx["marker"])
    message = f"EIP fork comment {action} on pull request #{number}."
    print(message)
    summary_file = environ.get("GITHUB_STEP_SUMMARY")
    if summary_file:
        with open(summary_file, "a", encoding="utf-8") as handle:
            handle.write(message + "\n")
    return action


def main():
    work_dir = os.environ.get("EIP_WORK_DIR", "")
    if not work_dir:
        print("::error::EIP_WORK_DIR is not set")
        return 1
    os.makedirs(work_dir, exist_ok=True)
    try:
        run(os.environ, Gh(), work_dir)
    except Refused as err:
        print(f"::warning title=EIP fork comment not posted::{err}")
        return 0
    except Exception as err:  # a configuration, API or I/O failure: fail the job so it is visible
        print(f"::error::{err.__class__.__name__}: {err}")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
