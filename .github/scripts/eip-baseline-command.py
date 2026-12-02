#!/usr/bin/env python3
"""Record a reviewer's decision on one finding, from a pull request comment, in the baseline decisions file by pull request.

Runs in the reusable workflow eip-baseline-command.yml, which an `issue_comment` caller starts. A maintainer comments
`/eip dismiss <finding-id> <reason>` or `/eip accept <finding-id>` on a pull request. The workflow never checks out or runs
the pull request: it reads the comment and the pull request's findings.json artefact as data and changes the default branch
only through a new pull request that a person reviews.

Modes (the first argument):

  check     Parse the comment, refuse bots, check the commenter's permission through the REST collaborators endpoint (write,
            maintain or admin), and validate the finding id against the findings.json artefact of the pull request's head
            commit. Writes `outcome` (ignored, rejected or accepted) and, for accepted, the validated values to GITHUB_OUTPUT.
            Needs only read access (actions: read, pull-requests: read).
  open-pr   Re-validate the values from `check`, add the decision to the decisions file on a new branch from the default
            branch through the contents API, open a pull request against the default branch and reply on the source pull
            request with a link. Needs contents: write and pull-requests: write.
  reply     Reply on the source pull request that the command was not accepted, with a fixed message for the reason code.
            Needs pull-requests: write.

Trusted: the event fields that the workflow passes in the environment and this repository's REST answers. Untrusted: the
comment text (parsed by a strict pattern; the reason is reduced to a safe character set) and the artefact (only the v2
fingerprints and rule names are read, and only in their exact forms). Standard library only; REST calls go through `gh`.
Exit codes: 0 done, ignored or rejected; 1 a wiring fault or an API failure.
"""
import base64
import datetime
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import unicodedata
import urllib.parse
from pathlib import Path

_SIBLING = importlib.util.spec_from_file_location("publish_fork_comment", Path(__file__).resolve().parent / "publish-fork-comment.py")
_pub = importlib.util.module_from_spec(_SIBLING)
_SIBLING.loader.exec_module(_pub)


class Gh(_pub.Gh):
    """The publisher's `gh api` wrapper, plus a GET that tells a missing resource (HTTP 404) apart from other failures."""

    def get_optional(self, path):
        """The JSON answer of a GET, or None when the status is 404. Any other failure raises RuntimeError."""
        cmd = [self.gh, "api", "--include", "-H", "Accept: application/vnd.github+json", path]
        result = subprocess.run(cmd, capture_output=True, timeout=120, check=False)
        status, body = parse_included(result.stdout.decode("utf-8", "replace"))
        if status == 404:
            return None
        if result.returncode != 0 or status is None or not 200 <= status < 300:
            raise RuntimeError(f"gh api GET {path} failed with status {status}: {result.stderr.decode('utf-8', 'replace').strip()[:300]}")
        return json.loads(body) if body.strip() else None


def parse_included(text):
    """(status, body) from `gh api --include` output: the status line, headers, a blank line, then the body."""
    text = text.replace("\r\n", "\n")
    match = re.match(r"HTTP/[0-9.]+ ([0-9]{3})", text)
    if not match:
        return None, ""
    head, _, body = text.partition("\n\n")
    return int(match.group(1)), body

Refused = _pub.Refused
read_expected_member = _pub.read_expected_member

KIND = "eip-baseline-decisions"
SCHEMA_VERSION = "1.0"
SUPPORTED_VERSION = re.compile(r"^1\.[0-9]+\Z")
FINGERPRINT = re.compile(r"[0-9a-f]{32}")
RULE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,79}")
# GitHub logins, plus `_` for Enterprise Managed User logins (for example `dev-user_acme`).
LOGIN = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9_-]{0,38})")
# One line, nothing else: `/eip dismiss <id> <reason>` or `/eip accept <id>`. Single spaces or tabs between the parts.
COMMAND = re.compile(r"/eip[ \t]+(dismiss|accept)[ \t]+([0-9a-f]{32})(?:[ \t]+(\S.*))?")
DECISIONS = {"dismiss": "dismissed", "accept": "accepted"}
ALLOWED_PERMISSIONS = {"admin", "write"}
REASON_MAX = 200
COMMENT_MAX = 1000
ZIP_CAP = 10 * 1024 * 1024
FINDINGS_CAP = 20 * 1024 * 1024
DECISIONS_CAP = 1024 * 1024
FINDINGS_NAME = "findings.json"
DOC_URL = "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/baseline-decisions.md"

REJECTIONS = {
    "not-open": "the pull request is not open",
    "fork-pr": "Decisions cannot be recorded from a fork pull request; record it from a branch of this repository, or add the entry to the decisions file in a pull request.",
    "no-artefact": "no findings artefact exists for the pull request's head commit (the review may not have run yet, or its artefacts expired)",
    "unknown-id": "the finding id is not in the findings of the pull request's head commit",
    "no-reason": "`/eip dismiss` needs a reason after the finding id",
    "accept-reason": "`/eip accept` takes no reason",
    "bad-artefact": "the findings artefact of the pull request's head commit could not be read",
    "bad-decisions-file": "the decisions file on the default branch is not a valid decisions file",
    "write-failed": "the decision could not be written to a new pull request",
}


class ConfigError(Exception):
    """A trusted value (event field or workflow input) is missing or malformed: a wiring fault, so the run fails."""


class Rejected(Exception):
    """An authorised command that cannot be carried out; `code` is a key of REJECTIONS."""

    def __init__(self, code):
        super().__init__(code)
        self.code = code


# ---------------------------------------------------------------------------------------------------------------------
# The comment
# ---------------------------------------------------------------------------------------------------------------------

def parse_command(body):
    """Return (verb, finding_id, raw_reason or None) for a well-formed command, or None for any other comment.

    The whole comment, without surrounding white space, must be one line that matches the command pattern exactly. A
    comment longer than COMMENT_MAX characters, or one with a second line, is not a command.
    """
    if not isinstance(body, str) or len(body) > COMMENT_MAX:
        return None
    text = body.strip()
    if "\n" in text or "\r" in text:
        return None
    match = COMMAND.fullmatch(text)
    if not match:
        return None
    return match.group(1), match.group(2), match.group(3)


_REASON_KEEP = re.compile(r"[^\w .,;:()'/+=%?!-]", re.UNICODE)
_WWW = re.compile(r"(?i)\b(www)\.")


def sanitise_reason(raw):
    """Reduce a reason to plain text that cannot inject Markdown, HTML, mentions, workflow commands or outputs.

    Unicode is normalised (NFKC); every character outside letters, digits, `_`, space and `.,;:()'/+=%&?!-` becomes a space
    (so `@`, `&`, backticks, `<`, `>`, `|`, `#`, `*`, `[`, `]`, `$`, control and format characters all go); a run of colons
    becomes a space, `//` becomes `/ /` and a word-initial `www.` becomes `www .`, so no workflow command or link forms;
    white space is collapsed;
    the text is cut to REASON_MAX characters. Returns "" when nothing readable is left.
    """
    if not isinstance(raw, str):
        return ""
    text = unicodedata.normalize("NFKC", raw)
    text = "".join(" " if unicodedata.category(ch).startswith("C") else ch for ch in text)
    text = _REASON_KEEP.sub(" ", text)
    text = re.sub(r":{2,}", " ", text)  # no `::` sequence, so the text can never form a workflow command
    text = re.sub(r"/{2,}", "/ /", text)  # no `//`, so `scheme://host` cannot become a link
    text = _WWW.sub(r"\1 .", text)  # no `www.` at the start of a word, so a bare host cannot become a link
    text = re.sub(r"\s+", " ", text).strip()
    text = text[:REASON_MAX].rstrip()
    return text if re.search(r"[^\W_]", text) else ""


def is_bot(login, user_type):
    return user_type != "User" or not isinstance(login, str) or login.lower().endswith("[bot]")


def permission_allows(answer):
    """True when the collaborators permission answer's `permission` is admin or write (maintain reports write).

    Only `permission` is read: `role_name` can name a custom role, so it is not trusted. Anything malformed is false.
    """
    if not isinstance(answer, dict):
        return False
    permission = answer.get("permission")
    return isinstance(permission, str) and permission in ALLOWED_PERMISSIONS


# ---------------------------------------------------------------------------------------------------------------------
# The findings artefact
# ---------------------------------------------------------------------------------------------------------------------

def finding_ids(findings_bytes):
    """Map each v2 fingerprint in findings.json to its rule (or None when the rule is not a plain rule name)."""
    try:
        doc = json.loads(findings_bytes.decode("utf-8"), parse_constant=_pub._reject_constant)
    except (ValueError, RecursionError, UnicodeDecodeError):
        raise Rejected("bad-artefact")
    findings = doc.get("findings") if isinstance(doc, dict) else None
    if not isinstance(findings, list):
        raise Rejected("bad-artefact")
    ids = {}
    for f in findings:
        if not isinstance(f, dict):
            continue
        fp = f.get("fingerprintV2", f.get("FingerprintV2"))
        if isinstance(fp, str) and FINGERPRINT.fullmatch(fp):
            rule = f.get("Rule", f.get("rule"))
            ids.setdefault(fp, rule if isinstance(rule, str) and RULE.fullmatch(rule) else None)
    return ids


def fetch_findings(gh, repo, artefact_name, head_sha, work_dir):
    """The bytes of findings.json from the newest unexpired `<prefix>-findings` artefact of a run on `head_sha`.

    The runs of the head commit are listed first (`actions/runs?head_sha=`), then the artefacts of each run, so the
    lookup does not depend on how many artefacts the repository holds.
    """
    query = urllib.parse.quote(artefact_name, safe="")
    runs = (gh.api(f"repos/{repo}/actions/runs?head_sha={head_sha}&per_page=100") or {}).get("workflow_runs", [])
    found = []
    for run in runs if isinstance(runs, list) else []:
        if not isinstance(run, dict) or type(run.get("id")) is not int or run.get("head_sha") != head_sha:
            continue
        listing = gh.api(f"repos/{repo}/actions/runs/{run['id']}/artifacts?name={query}&per_page=100") or {}
        found += [
            a for a in listing.get("artifacts", [])
            if isinstance(a, dict) and a.get("name") == artefact_name and not a.get("expired")
            and isinstance(a.get("workflow_run"), dict) and a["workflow_run"].get("head_sha") == head_sha
        ]
    if not found:
        raise Rejected("no-artefact")
    artefact = max(found, key=lambda a: (str(a.get("created_at") or ""), a.get("id") if type(a.get("id")) is int else 0))
    size, artefact_id = artefact.get("size_in_bytes"), artefact.get("id")
    if type(size) is not int or size < 0 or size > ZIP_CAP or type(artefact_id) is not int:
        raise Rejected("bad-artefact")
    dest = Path(work_dir) / f"{artefact_id}.zip"
    gh.download(f"repos/{repo}/actions/artifacts/{artefact_id}/zip", str(dest))
    if dest.stat().st_size > ZIP_CAP:
        raise Rejected("bad-artefact")
    try:
        return read_expected_member(dest, FINDINGS_NAME, FINDINGS_CAP)
    except Refused:
        raise Rejected("bad-artefact")


# ---------------------------------------------------------------------------------------------------------------------
# The decisions file
# ---------------------------------------------------------------------------------------------------------------------

def apply_decision(existing_text, entry):
    """Return the decisions file text with `entry` added; an earlier decision on the same fingerprint is replaced.

    `existing_text` is None when the file does not exist yet. The file must be a JSON object with kind eip-baseline-decisions
    and a schemaVersion of major version 1; anything else raises Rejected("bad-decisions-file"). Unknown top-level properties
    and unknown properties of other entries are kept. Entries are sorted by fingerprint, so the diff of the pull request is
    one entry.
    """
    if existing_text is None:
        doc = {"schemaVersion": SCHEMA_VERSION, "kind": KIND, "decisions": []}
    else:
        try:
            doc = json.loads(existing_text, parse_constant=_pub._reject_constant)
        except (ValueError, RecursionError):
            raise Rejected("bad-decisions-file")
        if not isinstance(doc, dict) or doc.get("kind") != KIND:
            raise Rejected("bad-decisions-file")
        version = doc.get("schemaVersion")
        if not (isinstance(version, str) and SUPPORTED_VERSION.match(version)):
            raise Rejected("bad-decisions-file")
        if not isinstance(doc.get("decisions", []), list):
            raise Rejected("bad-decisions-file")
    kept = [d for d in doc.get("decisions", []) if not (isinstance(d, dict) and d.get("fingerprint") == entry["fingerprint"])]
    kept.append(entry)
    doc["decisions"] = sorted(kept, key=lambda d: str(d.get("fingerprint", "")) if isinstance(d, dict) else "")
    return json.dumps(doc, indent=2, ensure_ascii=False) + "\n"


def make_entry(values, now=None):
    entry = {
        "fingerprint": values["fingerprint"],
        "decision": DECISIONS[values["verb"]],
        "reason": values["reason"] or None,
        "rule": values["rule"] or None,
        "decidedBy": values["login"],
        "sourcePullRequest": int(values["pr"]),
        "sourceHeadSha": values["head_sha"],
        "recordedAt": (now or datetime.datetime.now(datetime.timezone.utc)).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    return entry


# ---------------------------------------------------------------------------------------------------------------------
# Context
# ---------------------------------------------------------------------------------------------------------------------

_REPO = r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}"
_PATH = re.compile(r"(?!/)(?!.*\.\.)(?!.*//)[A-Za-z0-9._/-]{1,200}\.json")


def _need(environ, name, pattern):
    value = environ.get(name, "")
    if not re.fullmatch(pattern, value):
        raise ConfigError(f"{name} is missing or malformed")
    return value


def validate_values(environ):
    """The values that `check` wrote, re-validated in the job that writes (defence in depth)."""
    values = {
        "repo": _need(environ, "EIP_REPOSITORY", _REPO),
        "pr": _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}"),
        "verb": _need(environ, "EIP_VERB", r"dismiss|accept"),
        "fingerprint": _need(environ, "EIP_FINGERPRINT", FINGERPRINT.pattern),
        "login": _need(environ, "EIP_COMMENTER", LOGIN.pattern),
        "head_sha": _need(environ, "EIP_HEAD_SHA", r"[0-9a-f]{40}"),
        "rule": environ.get("EIP_RULE", ""),
        "reason": sanitise_reason(environ.get("EIP_REASON", "")),
        "path": environ.get("EIP_DECISIONS_PATH", ""),
    }
    if values["rule"] and not RULE.fullmatch(values["rule"]):
        values["rule"] = ""
    if not _PATH.fullmatch(values["path"]):
        raise ConfigError("EIP_DECISIONS_PATH must be a relative path to a .json file (letters, digits, '.', '_', '-', '/'; no '..')")
    if values["verb"] == "dismiss" and not values["reason"]:
        raise ConfigError("EIP_REASON is empty for a dismiss")
    if values["verb"] == "accept":
        values["reason"] = ""
    return values


def write_outputs(path, outputs):
    """Append key=value lines to GITHUB_OUTPUT. Every value is one line from a restricted set, so no output can be injected."""
    with open(path, "a", encoding="utf-8") as handle:
        for key, value in outputs.items():
            value = str(value)
            if "\n" in value or "\r" in value:
                raise ConfigError(f"output {key} has a line break")
            handle.write(f"{key}={value}\n")


# ---------------------------------------------------------------------------------------------------------------------
# Modes
# ---------------------------------------------------------------------------------------------------------------------

def run_check(gh, environ, work_dir):
    """Return the outputs of `check`: a dict with `outcome` and, for accepted or rejected, the values the next job needs."""
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    prefix = _need(environ, "EIP_ARTIFACT_PREFIX", r"[A-Za-z0-9._-]{1,64}")
    login = environ.get("EIP_COMMENTER", "")
    parsed = parse_command(environ.get("EIP_COMMENT_BODY", ""))
    if parsed is None:
        print("EIP baseline command: the comment is not a command; nothing to do.")
        return {"outcome": "ignored"}
    if is_bot(login, environ.get("EIP_COMMENTER_TYPE", "")) or not LOGIN.fullmatch(login):
        print("EIP baseline command: the comment is from a bot or an unusable login; ignored.")
        return {"outcome": "ignored"}
    try:
        answer = gh.api(f"repos/{repo}/collaborators/{login}/permission")
    except RuntimeError:
        answer = None
    if not permission_allows(answer):
        print("::notice title=EIP baseline command ignored::The commenter does not have write, maintain or admin permission.")
        return {"outcome": "ignored"}
    verb, fingerprint, raw_reason = parsed
    base = {"pr": pr, "verb": verb, "fingerprint": fingerprint, "login": login}
    try:
        reason = sanitise_reason(raw_reason or "")
        if verb == "dismiss" and not reason:
            raise Rejected("no-reason")
        if verb == "accept" and raw_reason:
            raise Rejected("accept-reason")
        pull = gh.api(f"repos/{repo}/pulls/{pr}") or {}
        head_sha = (pull.get("head") or {}).get("sha")
        if pull.get("state") != "open" or not (isinstance(head_sha, str) and re.fullmatch(r"[0-9a-f]{40}", head_sha)):
            raise Rejected("not-open")
        # The findings artefact of a fork pull request comes from a run whose files the fork controls, so its fingerprints
        # and rule names prove nothing. Only a pull request from a branch of this repository is checked against it.
        head_repo = (pull.get("head") or {}).get("repo")
        head_name = head_repo.get("full_name") if isinstance(head_repo, dict) else None
        if not (isinstance(head_name, str) and head_name.lower() == repo.lower()):
            raise Rejected("fork-pr")
        ids = finding_ids(fetch_findings(gh, repo, f"{prefix}-findings", head_sha, work_dir))
        if fingerprint not in ids:
            raise Rejected("unknown-id")
    except Rejected as rejected:
        print(f"::notice title=EIP baseline command rejected::{REJECTIONS[rejected.code]}")
        return {"outcome": "rejected", "code": rejected.code, **base}
    print(f"EIP baseline command: {verb} {fingerprint} by {login} on pull request {pr} is valid.")
    return {"outcome": "accepted", **base, "rule": ids[fingerprint] or "", "reason": reason, "head-sha": head_sha}


def _contents(gh, repo, path, ref):
    """(text, sha) of a file on `ref`, or (None, None) when it does not exist."""
    quoted = urllib.parse.quote(path)
    answer = gh.get_optional(f"repos/{repo}/contents/{quoted}?ref={urllib.parse.quote(ref, safe='')}")
    if answer is None:
        return None, None
    if not isinstance(answer, dict) or answer.get("type") != "file" or answer.get("encoding") != "base64":
        raise Rejected("bad-decisions-file")
    if type(answer.get("size")) is not int or answer["size"] > DECISIONS_CAP:
        raise Rejected("bad-decisions-file")
    try:
        text = base64.b64decode(answer.get("content", ""), validate=False).decode("utf-8")
    except (ValueError, UnicodeDecodeError):
        raise Rejected("bad-decisions-file")
    return text, answer.get("sha")


def pull_request_body(values, path):
    lines = [
        "Records a reviewer decision on one EIP finding in the baseline decisions file.",
        "",
        "| | |",
        "|---|---|",
        f"| Finding id | `{values['fingerprint']}` |",
        f"| Decision | {DECISIONS[values['verb']]} |",
    ]
    if values["rule"]:
        lines.append(f"| Rule | `{values['rule']}` |")
    if values["reason"]:
        lines.append(f"| Reason | {values['reason']} |")
    lines += [
        f"| Decided by | `{values['login']}` |",
        f"| Source pull request | #{values['pr']} |",
        f"| Source head commit | `{values['head_sha']}` |",
        f"| File | `{path}` |",
        "",
        f"Opened by the EIP baseline command workflow from a comment on the source pull request. Review it like any other change; see [Baseline decisions]({DOC_URL}).",
    ]
    return "\n".join(lines) + "\n"


def run_open_pr(gh, environ, now=None):
    """Open the decisions pull request and reply on the source pull request. Returns the new pull request's URL."""
    values = validate_values(environ)
    repo, path = values["repo"], values["path"]
    run_id = _need(environ, "EIP_RUN_ID", r"[0-9]{1,20}")
    run_attempt = _need(environ, "EIP_RUN_ATTEMPT", r"[1-9][0-9]{0,4}")
    meta = gh.api(f"repos/{repo}") or {}
    default = meta.get("default_branch")
    if not (isinstance(default, str) and re.fullmatch(r"[A-Za-z0-9._/-]{1,200}", default)):
        raise ConfigError("the default branch could not be read")
    ref = gh.api(f"repos/{repo}/git/ref/heads/{urllib.parse.quote(default)}") or {}
    base_sha = (ref.get("object") or {}).get("sha")
    if not (isinstance(base_sha, str) and re.fullmatch(r"[0-9a-f]{40}", base_sha)):
        raise ConfigError("the default branch head could not be read")
    text, file_sha = _contents(gh, repo, path, default)
    new_text = apply_decision(text, make_entry(values, now))
    branch = f"eip-baseline/{values['verb']}-{values['fingerprint'][:12]}-{run_id}-{run_attempt}"
    gh.api(f"repos/{repo}/git/refs", method="POST", payload={"ref": f"refs/heads/{branch}", "sha": base_sha})
    # The branch exists from here on. If writing the file or opening the pull request fails, the branch is deleted again
    # so no half-made decision branch is left behind.
    try:
        put = {
            "message": f"EIP baseline: {DECISIONS[values['verb']]} finding {values['fingerprint']}",
            "content": base64.b64encode(new_text.encode("utf-8")).decode("ascii"),
            "branch": branch,
        }
        if file_sha:
            put["sha"] = file_sha
        gh.api(f"repos/{repo}/contents/{urllib.parse.quote(path)}", method="PUT", payload=put)
        pull = gh.api(f"repos/{repo}/pulls", method="POST", payload={
            "title": f"EIP baseline: {DECISIONS[values['verb']]} finding {values['fingerprint'][:12]}",
            "head": branch,
            "base": default,
            "body": pull_request_body(values, path),
        }) or {}
        url = pull.get("html_url")
        number = pull.get("number")
        if not (isinstance(url, str) and url.startswith("https://") and type(number) is int):
            raise ConfigError("the decisions pull request was not created")
    except Exception:
        try:
            gh.api(f"repos/{repo}/git/refs/heads/{urllib.parse.quote(branch)}", method="DELETE")
        except RuntimeError as err:
            print(f"::warning title=EIP baseline command::the branch {branch} could not be deleted: {str(err)[:200]}")
        raise
    gh.api(f"repos/{repo}/issues/{values['pr']}/comments", method="POST", payload={
        "body": f"EIP recorded the decision **{DECISIONS[values['verb']]}** on finding `{values['fingerprint']}` in pull request #{number}. "
                f"It takes effect once that pull request is reviewed and merged into `{default}`.",
    })
    print(f"EIP baseline command: opened {url}")
    return url


def run_reply(gh, environ):
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    code = environ.get("EIP_CODE", "")
    if code not in REJECTIONS:
        raise ConfigError("EIP_CODE is not a known rejection")
    fingerprint = environ.get("EIP_FINGERPRINT", "")
    subject = f" on finding `{fingerprint}`" if FINGERPRINT.fullmatch(fingerprint) else ""
    if code == "fork-pr":
        body = REJECTIONS[code]
    else:
        body = f"EIP did not record the decision{subject}: {REJECTIONS[code]}. See [Baseline decisions]({DOC_URL})."
    gh.api(f"repos/{repo}/issues/{pr}/comments", method="POST", payload={"body": body})
    return body


def main(argv=None, environ=None, gh=None):
    argv = sys.argv[1:] if argv is None else argv
    environ = os.environ if environ is None else environ
    gh = gh or Gh()
    mode = argv[0] if argv else ""
    try:
        if mode == "check":
            with tempfile.TemporaryDirectory() as work_dir:
                outputs = run_check(gh, environ, work_dir)
            if environ.get("GITHUB_OUTPUT"):
                write_outputs(environ["GITHUB_OUTPUT"], outputs)
            return 0
        if mode == "open-pr":
            try:
                run_open_pr(gh, environ)
            except Rejected as rejected:
                print(f"::error title=EIP baseline command::{REJECTIONS[rejected.code]}")
                run_reply(gh, {**environ, "EIP_CODE": rejected.code})
                return 1
            return 0
        if mode == "reply":
            run_reply(gh, environ)
            return 0
        raise ConfigError("the mode must be check, open-pr or reply")
    except ConfigError as err:
        print(f"::error title=EIP baseline command::{err}")
        return 1
    except RuntimeError as err:
        print(f"::error title=EIP baseline command::{str(err)[:300]}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
