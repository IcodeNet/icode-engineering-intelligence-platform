#!/usr/bin/env python3
"""Act on an `/eip` command in a pull request comment: record a decision on one finding, or explain one finding.

Runs in the reusable workflow eip-baseline-command.yml, which an `issue_comment` caller starts. A maintainer comments
`/eip dismiss <finding-id> <reason>` or `/eip accept <finding-id>` on a pull request, and the decision reaches the baseline
decisions file through a new pull request. Anyone with read access comments `/eip explain <finding-id>`, and gets one reply
built from the curated rule catalogue `eip-rule-explanations.json` and the finding's fields; no AI is involved. The workflow
never checks out or runs the pull request: it reads the comment and the pull request's findings.json artefact as data and
changes the default branch only through a new pull request that a person reviews.

Modes (the first argument):

  check     Parse the comment, refuse bots, check the commenter's permission through the REST collaborators endpoint (write,
            maintain or admin for a decision; read or more for explain), and validate the finding id against the findings.json
            artefact of a completed `pull_request` run of the caller's review workflow (EIP_REVIEW_WORKFLOW) on the pull
            request's head commit, and only when that workflow file has the same blob on the head commit as on the default
            branch. Writes `outcome` (ignored, rejected, accepted or explain) and the
            validated values to GITHUB_OUTPUT; for explain, the finding's fields reduced to allow-listed or sanitised values.
            Needs only read access (actions: read, contents: read, pull-requests: read).
  open-pr   Re-validate the values from `check`, add the decision to the decisions file on a new branch from the default
            branch through the contents API, open a pull request against the default branch and reply on the source pull
            request with a link. Needs contents: write and pull-requests: write.
  reply     Reply on the source pull request that the command was not accepted, with a fixed message for the reason code.
            Needs pull-requests: write.
  confirm   Reply on the source pull request that an `/eip override` or `/eip override-clear` was accepted. The reply of an
            override carries the hidden confirmation line that the Review Host looks for (PrOverrides.Marker). Needs
            pull-requests: write.
  explain   Re-validate the values from `check` and reply on the source pull request with the fixed explanation template.
            Needs pull-requests: write.

`/eip override <check>@<commit> <reason>` and `/eip override-clear <check>` change nothing in the repository: the
override belongs to one pull request and one commit, and the next review run decides it (docs/design/pre-merge-checks-wave-1.md,
item 6). `check` only refuses what it can see without the policy (a bot, a person without write access, the pull request's
author, a fork, a check name that is not one of the six pre-merge checks, a commit that is not the pull request's head, no
reason); the review run checks the rest again and reads the policy.

Trusted: the event fields that the workflow passes in the environment and this repository's REST answers. Untrusted: the
comment text (parsed by a strict pattern; the reason is reduced to a safe character set) and the artefact (only the v2
fingerprints and rule names are read, and only in their exact forms; dismiss also reads the rule, source plugin, severity
and file only to refuse a secret (SecretScan or an ingested secret-scanner result), Blocker or file-less finding; explain also reads the finding id, severity, file,
line, status, suppression and advisory flags against allow-lists, and the message through the same sanitiser). Standard library only; REST calls go through `gh`.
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
SCHEMA_VERSION = "1.1"
SUPPORTED_VERSION = re.compile(r"^1\.[0-9]+\Z")
FINGERPRINT = re.compile(r"[0-9a-f]{32}")
RULE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,79}")
# GitHub logins, plus `_` for Enterprise Managed User logins (for example `dev-user_acme`).
LOGIN = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9_-]{0,38})")
# One line, nothing else: `/eip dismiss <id> <reason>`, `/eip accept <id>` or `/eip explain <id>`. Spaces or tabs between
# the parts.
COMMAND = re.compile(r"/eip[ \t]+(dismiss|accept|explain)[ \t]+([0-9a-f]{32})(?:[ \t]+(\S.*))?")
# `/eip dismiss` followed by a token that is not a finding fingerprint. It is read only to refuse a dismissal that names
# the out-of-scope finding by its id (for example `PrHygiene-OutOfScope`) instead of by its fingerprint.
DISMISS_BY_ID = re.compile(r"/eip[ \t]+dismiss[ \t]+(\S+)(?:[ \t]+(\S.*))?")
# The out-of-scope finding's id and its rule, reduced by `id_key` (letters and digits only, lower case): a case, spacing,
# punctuation or invisible-character variant of either name reduces to the same key.
OUT_OF_SCOPE_KEYS = frozenset({"prhygieneoutofscope", "prhygienescope"})
# `/eip override <check>@<commit> <reason>` and `/eip override-clear <check>`: one line. The first token holds the check and
# the commit; it is split at the first `@` afterwards, so that a missing commit is a refusal with a reason and not silence.
OVERRIDE = re.compile(r"/eip[ \t]+override[ \t]+(\S+)(?:[ \t]+(\S.*))?")
OVERRIDE_CLEAR = re.compile(r"/eip[ \t]+override-clear[ \t]+(\S+)")
OVERRIDE_COMMIT = re.compile(r"[0-9a-fA-F]{12,40}")
# The pre-merge check ids that can be overridden (PrOverrides.CheckIds in the Review Host), by their `id_key`.
OVERRIDE_CHECKS = {"title": "title", "description": "description", "linkedworkitem": "linked-work-item",
                   "linkedissue": "linked-issue", "scope": "scope", "docstrings": "docstrings"}
OVERRIDE_REASON_MIN = 10
OVERRIDE_REASON_MAX = 300
OVERRIDE_VERBS = ("override", "override-clear")
COMMENT_ID = r"[1-9][0-9]{0,17}"
DECISIONS = {"dismiss": "dismissed", "accept": "accepted"}
SECRET_SCAN = "SecretScan"
EXPIRES = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}")
ALLOWED_PERMISSIONS = {"admin", "write"}
# `/eip explain` replies with public information about the repository's own findings, so read access is enough. The
# collaborators endpoint reports triage as read and maintain as write.
EXPLAIN_PERMISSIONS = {"admin", "write", "read"}
REASON_MAX = 200
COMMENT_MAX = 1000
ZIP_CAP = 10 * 1024 * 1024
FINDINGS_CAP = 20 * 1024 * 1024
DECISIONS_CAP = 1024 * 1024
FINDINGS_NAME = "findings.json"
# The review workflow that produces the findings artefact: the caller workflow of docs/workflow-template.yml, by path.
DEFAULT_REVIEW_WORKFLOW = ".github/workflows/eip-review.yml"
REVIEW_WORKFLOW = re.compile(r"\.github/workflows/[A-Za-z0-9._-]{1,100}\.ya?ml")
# The events whose runs of the review workflow review a pull request's head commit. A merge_group run reviews a merge
# group's commit, not the pull request's head, so it never matches.
REVIEW_EVENTS = ("pull_request",)
RUNS_PAGE_SIZE = 100
RUNS_MAX_PAGES = 10
DOC_BASE = "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/"
DOC_URL = DOC_BASE + "docs/baseline-decisions.md"
COMMANDS_DOC_URL = DOC_BASE + "docs/eip-commands.md"
SUPPRESSIONS_DOC_URL = DOC_BASE + "docs/wiki/Policy-cookbook.md#suppressions-with-expiry"
MODES_DOC_URL = DOC_BASE + "docs/wiki/Policy-cookbook.md#modes"
CATALOGUE_PATH = Path(__file__).resolve().parent / "eip-rule-explanations.json"

REJECTIONS = {
    "not-open": "the pull request is not open",
    "fork-pr": "Decisions cannot be recorded from a fork pull request; record it from a branch of this repository, or add the entry to the decisions file in a pull request.",
    "no-review-run": "no completed `pull_request` run of the EIP review workflow (the `review-workflow` input) exists for the pull request's head commit, so no findings can be trusted (the review may not have finished yet)",
    "base-not-default": "the pull request does not target the default branch, so the review workflow that ran for it cannot be trusted; retarget it to the default branch",
    "review-workflow-changed": "the review workflow file (the `review-workflow` input) on the pull request's head commit is not the same file as on the default branch, or is missing on one side, so its findings cannot be trusted",
    "no-artefact": "no findings artefact exists for the pull request's head commit (the review may not have run yet, or its artefacts expired)",
    "unknown-id": "the finding id is not in the findings of the pull request's head commit",
    "no-reason": "`/eip dismiss` needs a reason after the finding id",
    "accept-reason": "`/eip accept` takes no reason",
    "bad-artefact": "the findings artefact of the pull request's head commit could not be read",
    "bad-decisions-file": "the decisions file on the default branch is not a valid decisions file",
    "write-failed": "the decision could not be written to a new pull request",
    "explain-reason": "`/eip explain` takes only the finding id",
    "out-of-scope": "an out-of-scope finding (`PrHygiene-OutOfScope`) cannot be dismissed, because a dismissal would hide that a file is outside the declared scope; add the file's area to the pull request's Scope section, move the change to another pull request, or use a policy suppression with an expiry instead",
    "override-reason": "`/eip override` needs a reason of 10 to 300 characters after the commit, in plain words",
    "bad-commit": "write the command as `/eip override <check>@<commit> <reason>`, with 12 to 40 hexadecimal characters of the head commit you reviewed",
    "unknown-check": "the check must be one of `title`, `description`, `linked-work-item`, `linked-issue`, `scope` or `docstrings`; no other check, finding or lock can be overridden",
    "not-head": "that commit is not the pull request's current head commit, so a push has probably happened since you looked; review the new changes, then comment again with the new head commit",
    "override-author": "the author of a pull request cannot override its checks",
    "not-dismissable": "a secret, Blocker or pull-request-level finding (one with no file) cannot be dismissed, because its finding id can match a different finding later; use a policy suppression with an expiry instead",
}
OVERRIDE_FORK = "overrides never apply to a pull request from a fork, because its code is not code that this repository's people wrote; fix the check, or ask a maintainer to deal with it on a branch of this repository"
EXPLAIN_FORK = ("EIP does not explain findings on a fork pull request: its findings artefact comes from a run whose files "
                "the fork controls. Read the finding in the report, or ask for the explanation on a pull request from a branch "
                f"of this repository. See [EIP commands]({COMMANDS_DOC_URL}).")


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
        by_id = DISMISS_BY_ID.fullmatch(text)
        if by_id and is_out_of_scope_id(by_id.group(1)):
            # The finding id is not kept: it is not a fingerprint, and the refusal needs only the verb.
            return "dismiss", "", by_id.group(2)
        return None
    return match.group(1), match.group(2), match.group(3)


def parse_override(body):
    """Return ("override", check_token, commit_token or "", raw_reason or "") or ("override-clear", check_token, "", "") for a
    well-formed override command, or None for any other comment. Same shape rules as parse_command: one line, at most
    COMMENT_MAX characters, nothing else in the comment. Nothing is validated here; `run_override` does that, so that each
    mistake is a refusal with a reason."""
    if not isinstance(body, str) or len(body) > COMMENT_MAX:
        return None
    text = body.strip()
    if "\n" in text or "\r" in text:
        return None
    clear = OVERRIDE_CLEAR.fullmatch(text)
    if clear:
        return "override-clear", clear.group(1), "", ""
    match = OVERRIDE.fullmatch(text)
    if not match:
        return None
    check, _, commit = match.group(1).partition("@")
    return "override", check, commit, match.group(2) or ""


def override_check_id(token):
    """The canonical check id that `token` names, or None. Folded with `id_key`, so case, spacing, punctuation, invisible
    characters and full-width forms cannot make a name that is not one of the six checks look like one, or the reverse."""
    return OVERRIDE_CHECKS.get(id_key(token))


def id_key(value):
    """Reduce a finding id or rule name to its letters and digits in lower case, after NFKC normalisation, with every
    control, format (zero-width, bidirectional, soft hyphen, byte order mark), separator and other invisible character
    removed first. Case, spacing, punctuation, invisible characters and full-width forms cannot change the key."""
    if not isinstance(value, str):
        return ""
    text = unicodedata.normalize("NFKC", value)
    text = "".join(ch for ch in text if not unicodedata.category(ch).startswith(("C", "Z")))
    return "".join(ch for ch in text if ch.isalnum()).lower()


def is_out_of_scope_id(value):
    """True when `value` names the out-of-scope finding (id `PrHygiene-OutOfScope`) or its rule (`PrHygiene-Scope`), in any
    spelling that `id_key` folds together."""
    return id_key(value) in OUT_OF_SCOPE_KEYS


_REASON_KEEP = re.compile(r"[^\w .,;:()'/+=%?!-]", re.UNICODE)
_WWW = re.compile(r"(?i)(www)\.")
_GH_REF = re.compile(r"(?i)\b(gh)-(?=[0-9])")


def sanitise_reason(raw, limit=REASON_MAX):
    """Reduce a reason to plain text that cannot inject Markdown, HTML, mentions, workflow commands or outputs.

    Unicode is normalised (NFKC); every character outside letters, digits, space and `.,;:()'/+=%?!-` becomes a space (so
    `_`, `@`, `&`, backticks, `<`, `>`, `|`, `#`, `*`, `[`, `]`, `$`, control and format characters all go, and no emphasis
    forms); a run of colons becomes a space, `//` becomes `/ /`, every `www.` becomes `www .` and `GH-` before a digit
    becomes `GH -`, so no workflow command, link or issue reference forms; white space is collapsed;
    the text is cut to `limit` characters (REASON_MAX by default). Returns "" when nothing readable is left.
    """
    if not isinstance(raw, str):
        return ""
    text = unicodedata.normalize("NFKC", raw)
    text = "".join(" " if unicodedata.category(ch).startswith("C") else ch for ch in text)
    text = _REASON_KEEP.sub(" ", text).replace("_", " ")  # `_` is a word character, so it goes on its own
    text = re.sub(r":{2,}", " ", text)  # no `::` sequence, so the text can never form a workflow command
    text = re.sub(r"/{2,}", "/ /", text)  # no `//`, so `scheme://host` cannot become a link
    text = _WWW.sub(r"\1 .", text)  # no `www.` anywhere, so a bare host cannot become a link
    text = _GH_REF.sub(r"\1 -", text)  # no `GH-` before a digit, so no issue reference forms
    text = re.sub(r"\s+", " ", text).strip()
    text = text[:limit].rstrip()
    return text if re.search(r"[^\W_]", text) else ""


def is_bot(login, user_type):
    return user_type != "User" or not isinstance(login, str) or login.lower().endswith("[bot]")


def permission_allows(answer, allowed=ALLOWED_PERMISSIONS):
    """True when the collaborators permission answer's `permission` is in `allowed` (default admin or write; maintain
    reports write).

    Only `permission` is read: `role_name` can name a custom role, so it is not trusted. Anything malformed is false.
    """
    if not isinstance(answer, dict):
        return False
    permission = answer.get("permission")
    return isinstance(permission, str) and permission in allowed


# ---------------------------------------------------------------------------------------------------------------------
# The findings artefact
# ---------------------------------------------------------------------------------------------------------------------

def parse_findings(findings_bytes):
    """Map each v2 fingerprint in findings.json to the first finding object that carries it. The one parser of the
    artefact: `finding_ids` and `find_finding` read its result."""
    try:
        doc = json.loads(findings_bytes.decode("utf-8"), parse_constant=_pub._reject_constant)
    except (ValueError, RecursionError, UnicodeDecodeError):
        raise Rejected("bad-artefact")
    findings = doc.get("findings") if isinstance(doc, dict) else None
    if not isinstance(findings, list):
        raise Rejected("bad-artefact")
    by_fingerprint = {}
    for f in findings:
        if not isinstance(f, dict):
            continue
        fp = f.get("fingerprintV2", f.get("FingerprintV2"))
        if isinstance(fp, str) and FINGERPRINT.fullmatch(fp):
            by_fingerprint.setdefault(fp, f)
    return by_fingerprint


def out_of_scope_finding(finding):
    """True when `finding` is an out-of-scope finding: its id or its rule is `PrHygiene-OutOfScope` or `PrHygiene-Scope`, in
    any spelling that `id_key` folds together."""
    return isinstance(finding, dict) and (is_out_of_scope_id(_field(finding, "Id", "id")) or is_out_of_scope_id(_field(finding, "Rule", "rule")))


def dismiss_refused(finding):
    """True when `/eip dismiss` must not record a decision on `finding`: a secret finding (SecretScan, or an ingested
    secret-scanner result, which findings.json marks with `secret: true`), a Blocker or a finding with no file. Their v2 fingerprint has no line or content, so a dismissal could match a different secret or every pull request.
    The Review Host refuses to apply such a dismissal as well; `/eip accept` is not affected."""
    if not isinstance(finding, dict):
        return False
    rule, plugin = _field(finding, "Rule", "rule"), _field(finding, "sourcePlugin", "SourcePlugin")
    severity, path = _field(finding, "severity", "Severity"), _field(finding, "File", "file")
    return (rule == SECRET_SCAN or plugin == SECRET_SCAN or _field(finding, "secret", "Secret") is True
            or (isinstance(severity, str) and severity.strip().lower() == "blocker")
            or not (isinstance(path, str) and path.strip()))


def finding_ids(findings):
    """Map each v2 fingerprint to its rule (or None when the rule is not a plain rule name). Takes the bytes of
    findings.json or the result of `parse_findings`."""
    parsed = findings if isinstance(findings, dict) else parse_findings(findings)
    ids = {}
    for fp, f in parsed.items():
        rule = f.get("Rule", f.get("rule"))
        ids[fp] = rule if isinstance(rule, str) and RULE.fullmatch(rule) else None
    return ids


def is_review_run(run, repo, head_sha, review_workflow, pr_number, default_branch):
    """The base commit SHA of this pull request's entry in `run`, when `run` is a completed run of the review workflow at
    `review_workflow`, started by a `pull_request` event for pull request `pr_number` into `default_branch`, on
    `head_sha`, from a branch of `repo`; otherwise None.

    Any workflow on the pull request's branch runs on its head commit and can upload an artefact of any name, so the
    artefact name alone proves nothing: only the run of the caller's review workflow counts. The run's `path` is compared
    exactly (a file named `<review-workflow>@x.yml` is another workflow); a fork's run on the same commit is a run the fork
    controls, so the head repository must be `repo`. Runs are listed by head commit, and another pull request on the same
    commit can target another base, whose copy of the workflow the merge ref takes, so the run's `pull_requests` must list
    this pull request with the default branch as its base. An empty `pull_requests` (as for a fork) is no match.

    The list narrows which runs count; it does not bind a run to one pull request. The runs API reports it as it is when
    read, so a pull request into an edited base that is retargeted to the default branch after its run, or a second pull
    request from the same head branch into an edited base, can still yield a run that passes. A push ruleset on
    `.github/workflows/**` closes both routes (docs/baseline-decisions.md).
    """
    if not isinstance(run, dict) or type(run.get("id")) is not int or run.get("head_sha") != head_sha:
        return None
    if run.get("path") != review_workflow:
        return None
    if run.get("event") not in REVIEW_EVENTS or run.get("status") != "completed":
        return None
    head_repository = run.get("head_repository")
    head_name = head_repository.get("full_name") if isinstance(head_repository, dict) else None
    if not (isinstance(head_name, str) and head_name.lower() == repo.lower()):
        return None
    pulls = run.get("pull_requests")
    for entry in pulls if isinstance(pulls, list) else []:
        if not isinstance(entry, dict) or type(entry.get("number")) is not int or entry["number"] != pr_number:
            continue
        base = entry.get("base") if isinstance(entry.get("base"), dict) else {}
        base_sha = base.get("sha")
        if base.get("ref") == default_branch and isinstance(base_sha, str) and re.fullmatch(r"[0-9a-f]{40}", base_sha):
            return base_sha
    return None


def _blob_sha(gh, repo, path, ref):
    """The blob SHA of the file at `path` on `ref`, or None when there is no such file (or it is not a regular file)."""
    answer = gh.get_optional(f"repos/{repo}/contents/{urllib.parse.quote(path)}?ref={urllib.parse.quote(ref, safe='')}")
    if not isinstance(answer, dict) or answer.get("type") != "file":
        return None
    sha = answer.get("sha")
    return sha if isinstance(sha, str) and re.fullmatch(r"[0-9a-f]{40}|[0-9a-f]{64}", sha) else None


def default_branch_sha(gh, repo, default_branch):
    """The commit SHA of the default branch, read through `git/ref/heads/<branch>` so a tag of the same name cannot stand in
    for it. Raises Rejected("review-workflow-changed") when it cannot be read."""
    ref = gh.get_optional(f"repos/{repo}/git/ref/heads/{urllib.parse.quote(default_branch)}")
    obj = ref.get("object") if isinstance(ref, dict) else None
    sha = obj.get("sha") if isinstance(obj, dict) else None
    if not (isinstance(ref, dict) and ref.get("ref") == f"refs/heads/{default_branch}" and isinstance(obj, dict)
            and obj.get("type") == "commit" and isinstance(sha, str) and re.fullmatch(r"[0-9a-f]{40}", sha)):
        raise Rejected("review-workflow-changed")
    return sha


def check_review_workflow_unchanged(gh, repo, review_workflow, head_sha, default_sha):
    """The blob SHA of the review workflow file on the default branch commit `default_sha`. Raises
    Rejected("review-workflow-changed") unless the file has the same blob on the pull request's head commit.

    A `pull_request` run uses the pull request's own copy of the workflow file, before anyone reviews it, so a pull request
    that edits the file controls the run and its artefacts. Only a run of the same file as on the default branch counts.
    A file missing on either side is refused too.
    """
    head_blob = _blob_sha(gh, repo, review_workflow, head_sha)
    default_blob = _blob_sha(gh, repo, review_workflow, default_sha)
    if head_blob is None or default_blob is None or head_blob != default_blob:
        raise Rejected("review-workflow-changed")
    return default_blob


def fetch_findings(gh, repo, artefact_name, head_sha, work_dir, review_workflow, pr_number, default_branch, default_blob):
    """The bytes of findings.json from the newest unexpired `<prefix>-findings` artefact of a matching review run
    (`find_findings_artefact`). Raises Rejected("bad-artefact") when the artefact cannot be read."""
    artefact = find_findings_artefact(gh, repo, artefact_name, head_sha, review_workflow, pr_number, default_branch, default_blob)
    return download_findings(gh, repo, artefact["id"], work_dir)


def download_findings(gh, repo, artefact_id, work_dir):
    """The bytes of the one findings.json member of the artefact `artefact_id`, within the size caps."""
    dest = Path(work_dir) / f"{artefact_id}.zip"
    gh.download(f"repos/{repo}/actions/artifacts/{artefact_id}/zip", str(dest))
    if dest.stat().st_size > ZIP_CAP:
        raise Rejected("bad-artefact")
    try:
        return read_expected_member(dest, FINDINGS_NAME, FINDINGS_CAP)
    except Refused:
        raise Rejected("bad-artefact")


def find_findings_artefact(gh, repo, artefact_name, head_sha, review_workflow, pr_number, default_branch, default_blob):
    """The newest unexpired `<prefix>-findings` artefact (the REST artefact object) of a matching review run.

    The runs of the head commit are listed first (`actions/runs?head_sha=`), then only the runs that `is_review_run`
    accepts, and whose base commit holds the same review workflow blob as the default branch (`default_blob`), are asked
    for their artefacts, so the lookup does not depend on how many artefacts the repository holds and an artefact of any
    other workflow, pull request or base is never read. Raises Rejected("no-review-run") when no run matches and
    Rejected("review-workflow-changed") when the matching runs' base commits all hold another copy of the workflow.
    """
    query = urllib.parse.quote(artefact_name, safe="")
    matching = []
    for page in range(1, RUNS_MAX_PAGES + 1):
        runs = (gh.api(f"repos/{repo}/actions/runs?head_sha={head_sha}&event=pull_request&status=completed"
                       f"&per_page={RUNS_PAGE_SIZE}&page={page}") or {}).get("workflow_runs", [])
        runs = runs if isinstance(runs, list) else []
        matching += [(run, base_sha) for run in runs
                     for base_sha in [is_review_run(run, repo, head_sha, review_workflow, pr_number, default_branch)] if base_sha]
        if len(runs) < RUNS_PAGE_SIZE:
            break
    if not matching:
        raise Rejected("no-review-run")
    # The merge ref of a pull_request run takes the base's copy of the workflow, so the base commit must hold the
    # default branch's copy too.
    base_blobs = {}
    for _, base_sha in matching:
        if base_sha not in base_blobs:
            base_blobs[base_sha] = _blob_sha(gh, repo, review_workflow, base_sha)
    matching = [run for run, base_sha in matching if base_blobs[base_sha] == default_blob]
    if not matching:
        raise Rejected("review-workflow-changed")
    found = []
    for run in matching:
        listing = gh.api(f"repos/{repo}/actions/runs/{run['id']}/artifacts?name={query}&per_page=100") or {}
        found += [
            a for a in listing.get("artifacts", [])
            if isinstance(a, dict) and a.get("name") == artefact_name and not a.get("expired")
            and isinstance(a.get("workflow_run"), dict) and a["workflow_run"].get("head_sha") == head_sha
            and a["workflow_run"].get("id") == run["id"]
        ]
    if not found:
        raise Rejected("no-artefact")
    artefact = max(found, key=lambda a: (str(a.get("created_at") or ""), a.get("id") if type(a.get("id")) is int else 0))
    size, artefact_id = artefact.get("size_in_bytes"), artefact.get("id")
    if type(size) is not int or size < 0 or size > ZIP_CAP or type(artefact_id) is not int:
        raise Rejected("bad-artefact")
    return artefact


# ---------------------------------------------------------------------------------------------------------------------
# The decisions file
# ---------------------------------------------------------------------------------------------------------------------

def _expiry_day(text):
    """The date of a `YYYY-MM-DD` expiry, or None when it is not a real date."""
    try:
        return datetime.date.fromisoformat(text)
    except ValueError:
        return None


def apply_decision(existing_text, entry, now=None):
    """Return the decisions file text with `entry` added; an earlier decision on the same fingerprint is replaced.

    `existing_text` is None when the file does not exist yet. The file must be a JSON object with kind eip-baseline-decisions
    and a schemaVersion of major version 1; anything else raises Rejected("bad-decisions-file"). Unknown top-level properties
    and unknown properties of other entries are kept as they are; the Review Host validates each entry on its own against
    schemas/baseline-decisions.schema.json and skips an entry with an unknown property, with a note. A new dismissal of a
    finding that is already dismissed keeps the earlier entry's `expires` (it is set on `entry`) while that day has not
    passed (`now` is the current time, UTC); an `expires` in the past is dropped, so the renewed dismissal applies. Entries are sorted by
    fingerprint, so the diff of the pull request is one entry.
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
    previous = [d for d in doc.get("decisions", []) if isinstance(d, dict) and d.get("fingerprint") == entry["fingerprint"]]
    # A new dismissal of a finding that is already dismissed keeps the reviewed expiry date of the earlier entry, unless
    # that day has passed: a renewed dismissal must not start out expired.
    today = (now or datetime.datetime.now(datetime.timezone.utc)).astimezone(datetime.timezone.utc).date()
    for d in previous:
        if (entry["decision"] == "dismissed" and d.get("decision") == "dismissed" and "expires" not in entry
                and isinstance(d.get("expires"), str) and EXPIRES.fullmatch(d["expires"])
                and _expiry_day(d["expires"]) is not None and _expiry_day(d["expires"]) >= today):
            entry["expires"] = d["expires"]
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
# Explain
# ---------------------------------------------------------------------------------------------------------------------

SEVERITIES = ("Info", "Minor", "Major", "Blocker")
STATUSES = ("new", "existing")
FILE_PATH = re.compile(r"(?!.*//)[A-Za-z0-9._/-]{1,200}")
DOC_PATH = re.compile(r"docs/(?!.*\.\.)(?!.*//)[A-Za-z0-9._/-]{1,150}\.md(?:#[a-z0-9-]{1,80})?")
LINE_MAX = 10_000_000
CATALOGUE_TEXT_MAX = 600


def load_catalogue(path=CATALOGUE_PATH):
    """The curated rule catalogue, validated: every text is one plain line and every docs path is repository-relative.

    The catalogue ships with the script at the pinned eip-ref, so it is trusted; it is still checked so that a bad edit
    fails the run (a wiring fault) instead of rendering a broken or off-repository link.
    """
    try:
        doc = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError) as err:
        raise ConfigError(f"the rule catalogue could not be read: {err}")
    if not isinstance(doc, dict) or doc.get("kind") != "eip-rule-explanations":
        raise ConfigError("the rule catalogue has the wrong kind")
    rules, families, fallback = doc.get("rules"), doc.get("families"), doc.get("fallback")
    if not isinstance(rules, dict) or not isinstance(families, list) or not isinstance(fallback, dict):
        raise ConfigError("the rule catalogue lacks rules, families or fallback")

    def text(entry, key, where, optional=False):
        value = entry.get(key)
        if value is None and optional:
            return None
        if not (isinstance(value, str) and value and len(value) <= CATALOGUE_TEXT_MAX and "\n" not in value and "\r" not in value):
            raise ConfigError(f"the rule catalogue entry {where} has no valid {key}")
        return value

    for key, entry in rules.items():
        if not (isinstance(key, str) and RULE.fullmatch(key) and isinstance(entry, dict)):
            raise ConfigError("the rule catalogue has an invalid rule key")
        for field in ("title", "checks", "fix"):
            text(entry, field, key)
        if not DOC_PATH.fullmatch(text(entry, "doc", key)):
            raise ConfigError(f"the rule catalogue entry {key} has a docs path outside docs/")
        suppress = text(entry, "suppress", key, optional=True)
        if suppress is not None and not RULE.fullmatch(suppress):
            raise ConfigError(f"the rule catalogue entry {key} has an invalid suppress rule")
    names = set()
    for family in families:
        if not isinstance(family, dict) or not re.fullmatch(r"[a-z]{1,20}", str(family.get("name", ""))):
            raise ConfigError("the rule catalogue has an invalid family")
        name = family["name"]
        if name in rules or name == "fallback" or name in names:
            raise ConfigError(f"the rule catalogue family {name} clashes with another key")
        names.add(name)
        prefixes = [family.get("rulePrefix"), family.get("idPrefix")]
        if sum(isinstance(p, str) and bool(RULE.fullmatch(p)) for p in prefixes) != 1:
            raise ConfigError(f"the rule catalogue family {name} needs exactly one rulePrefix or idPrefix")
        for field in ("label", "checks", "fix"):
            text(family, field, name)
        if not DOC_PATH.fullmatch(text(family, "doc", name)):
            raise ConfigError(f"the rule catalogue family {name} has a docs path outside docs/")
    for field in ("label", "checks", "fix"):
        text(fallback, field, "fallback")
    if not DOC_PATH.fullmatch(text(fallback, "doc", "fallback")):
        raise ConfigError("the rule catalogue fallback has a docs path outside docs/")
    return doc


def find_finding(findings, fingerprint):
    """The first finding object whose v2 fingerprint is `fingerprint`, or None. Takes the bytes of findings.json or the
    result of `parse_findings`."""
    parsed = findings if isinstance(findings, dict) else parse_findings(findings)
    return parsed.get(fingerprint)


def _field(finding, *names):
    for name in names:
        if name in finding:
            return finding[name]
    return None


def explanation_key(finding, catalogue):
    """The catalogue key for a finding: its finding id when the catalogue has it (PrRisk-CyclomaticComplexity), else its
    rule (SecretScan), else a family by rule or id prefix, else `fallback`. Only exact catalogue keys and family names come
    back, so the reply never names a rule that is not on the allow-list."""
    rules = catalogue["rules"]
    fid, rule = _field(finding, "Id", "id"), _field(finding, "Rule", "rule")
    for value in (fid, rule):
        if isinstance(value, str) and value in rules:
            return value
    for family in catalogue["families"]:
        prefix, value = (family["rulePrefix"], rule) if family.get("rulePrefix") else (family["idPrefix"], fid)
        if isinstance(value, str) and value.startswith(prefix) and RULE.fullmatch(value):
            return family["name"]
    return "fallback"


def explain_fields(finding, catalogue):
    """The finding reduced to values safe to pass between jobs and to render: allow-listed words, numbers, a plain path
    and the sanitised message. Raises Rejected("unknown-id") when there is no finding."""
    if not isinstance(finding, dict):
        raise Rejected("unknown-id")
    severity = _field(finding, "severity", "Severity")
    path = _field(finding, "File", "file")
    line = _field(finding, "Line", "line")
    status = _field(finding, "status", "Status")
    suppressed = _field(finding, "IsSuppressed", "isSuppressed")
    advisory = _field(finding, "advisoryOnly", "AdvisoryOnly")
    blocks_any = _field(finding, "blocksAtAnySeverity", "BlocksAtAnySeverity")
    message = _field(finding, "Message", "message")
    return {
        "explain-key": explanation_key(finding, catalogue),
        "severity": severity if severity in SEVERITIES else "",
        "file": path if isinstance(path, str) and FILE_PATH.fullmatch(path) else "",
        "line": str(line) if type(line) is int and 1 <= line <= LINE_MAX else "",
        "status": status if status in STATUSES else "",
        "suppressed": "true" if suppressed is True else "false",
        "advisory": {True: "true", False: "false"}.get(advisory, "") if isinstance(advisory, bool) else "",
        # findings.json 1.7: present and true only for a finding of a PR hygiene rule in error mode.
        "blocks-any-severity": "true" if blocks_any is True else "false",
        # "false" for a finding that /eip dismiss refuses, so the reply does not suggest a dismissal.
        "dismissable": "false" if dismiss_refused(finding) or out_of_scope_finding(finding) else "true",
        "message": sanitise_reason(message) if isinstance(message, str) else "",
    }


def _doc_link(title, path):
    if not DOC_PATH.fullmatch(path):
        raise ConfigError("a docs path is outside docs/")
    return f"[{title}]({DOC_BASE}{path})"


def render_explanation(values, catalogue):
    """The fixed reply for `/eip explain`. Every value is re-checked here, so the template holds only catalogue text,
    allow-listed words, numbers, a plain path in a code span and the sanitised message."""
    fingerprint = values.get("fingerprint", "")
    if not FINGERPRINT.fullmatch(fingerprint):
        raise ConfigError("EIP_FINGERPRINT is missing or malformed")
    head_sha = values.get("head_sha", "")
    if not re.fullmatch(r"[0-9a-f]{40}", head_sha):
        raise ConfigError("EIP_HEAD_SHA is missing or malformed")
    key = values.get("key", "")
    rules = catalogue["rules"]
    families = {f["name"]: f for f in catalogue["families"]}
    if key in rules:
        entry = rules[key]
        rule_cell = f"`{key}`: {entry['title']}"
        suppress = entry.get("suppress")
        suppress_line = (
            f"Add a policy suppression with `rule: {suppress}`, a reason and an expiry "
            f"([Suppressions with expiry]({SUPPRESSIONS_DOC_URL})); for a finding with a line, an inline "
            f"`eip-ignore:{suppress}` marker on or above the line also works where the policy allows inline markers."
            if suppress else
            "This finding is a note from EIP itself and does not take a suppression; fix its cause instead."
        )
    elif key in families or key == "fallback":
        entry = families.get(key, catalogue["fallback"])
        rule_cell = entry["label"]
        suppress_line = (
            "Add a policy suppression that names the finding's rule, with a reason and an expiry "
            f"([Suppressions with expiry]({SUPPRESSIONS_DOC_URL}))."
        )
    else:
        raise ConfigError("EIP_EXPLAIN_KEY is not in the rule catalogue")
    severity = values.get("severity", "")
    severity = severity if severity in SEVERITIES else "not reported"
    rows = [f"| Rule | {rule_cell} |", f"| Severity | {severity} |"]
    status = values.get("status", "")
    if status in STATUSES:
        rows.append(f"| Status | {status} |")
    path = values.get("file", "")
    line = values.get("line", "")
    if path and FILE_PATH.fullmatch(path):
        where = f"`{path}`"
        if re.fullmatch(r"[1-9][0-9]{0,7}", line) and int(line) <= LINE_MAX:
            where += f" line {line}"
        rows.append(f"| Location | {where} |")
    if values.get("suppressed") == "true":
        rows.append("| Gate | suppressed: it does not gate |")
    elif values.get("advisory") == "true":
        rows.append("| Gate | advisory only: it never gates |")
    elif values.get("blocks-any-severity") == "true":
        rows.append(f"| Gate | blocks at any severity: a PR hygiene rule in `error` mode ([Modes]({MODES_DOC_URL})) |")
    elif values.get("advisory") == "false":
        rows.append("| Gate | can gate, at or above `gate.failThreshold` |")
    if values.get("dismissable") == "false":
        dismiss_line = f"This finding cannot be dismissed with `/eip dismiss` ([Baseline decisions]({DOC_URL}))."
    else:
        dismiss_line = (f"To record that it is a false positive or an accepted risk, a maintainer "
                        f"can comment `/eip dismiss {fingerprint} <reason>` ([Baseline decisions]({DOC_URL})).")
    message = sanitise_reason(values.get("message", ""))
    why = f"The finding says: {message}" if message else "The finding carries no message that can be shown."
    lines = [
        f"**EIP explain** for finding `{fingerprint}`",
        "",
        "| | |",
        "|---|---|",
        *rows,
        "",
        f"**What the rule checks.** {entry['checks']}",
        "",
        f"**Why it fired.** {why}",
        "",
        f"**How to fix it.** {entry['fix']} See {_doc_link('the rule documentation', entry['doc'])}.",
        "",
        f"**How to suppress it.** {suppress_line} {dismiss_line}",
        "",
        f"<sub>Built deterministically from the EIP rule catalogue and the findings artefact of commit `{head_sha}`; "
        f"no AI is involved. See [EIP commands]({COMMANDS_DOC_URL}).</sub>",
    ]
    return "\n".join(lines) + "\n"


def run_explain(gh, environ, catalogue=None):
    """Reply on the source pull request with the explanation. Returns the reply body."""
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    values = {
        "fingerprint": environ.get("EIP_FINGERPRINT", ""),
        "head_sha": environ.get("EIP_HEAD_SHA", ""),
        "key": environ.get("EIP_EXPLAIN_KEY", ""),
        "severity": environ.get("EIP_SEVERITY", ""),
        "status": environ.get("EIP_STATUS", ""),
        "file": environ.get("EIP_FILE", ""),
        "line": environ.get("EIP_LINE", ""),
        "suppressed": environ.get("EIP_SUPPRESSED", ""),
        "advisory": environ.get("EIP_ADVISORY", ""),
        "blocks-any-severity": environ.get("EIP_BLOCKS_ANY_SEVERITY", ""),
        "dismissable": environ.get("EIP_DISMISSABLE", ""),
        "message": environ.get("EIP_MESSAGE", ""),
    }
    body = render_explanation(values, catalogue or load_catalogue())
    gh.api(f"repos/{repo}/issues/{pr}/comments", method="POST", payload={"body": body})
    print(f"EIP baseline command: explained finding {values['fingerprint']} on pull request {pr}.")
    return body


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
    """Return the outputs of `check`: a dict with `outcome` and, for accepted, explain or rejected, the values the next job
    needs."""
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    prefix = _need(environ, "EIP_ARTIFACT_PREFIX", r"[A-Za-z0-9._-]{1,64}")
    review_workflow = environ.get("EIP_REVIEW_WORKFLOW", "") or DEFAULT_REVIEW_WORKFLOW
    if not REVIEW_WORKFLOW.fullmatch(review_workflow) or ".." in review_workflow:
        raise ConfigError("EIP_REVIEW_WORKFLOW must be a workflow path such as .github/workflows/eip-review.yml")
    login = environ.get("EIP_COMMENTER", "")
    override = parse_override(environ.get("EIP_COMMENT_BODY", ""))
    if override is not None:
        if is_bot(login, environ.get("EIP_COMMENTER_TYPE", "")) or not LOGIN.fullmatch(login):
            print("EIP baseline command: the comment is from a bot or an unusable login; ignored.")
            return {"outcome": "ignored"}
        return run_override(gh, environ, repo, pr, login, override)
    parsed = parse_command(environ.get("EIP_COMMENT_BODY", ""))
    if parsed is None:
        print("EIP baseline command: the comment is not a command; nothing to do.")
        return {"outcome": "ignored"}
    if is_bot(login, environ.get("EIP_COMMENTER_TYPE", "")) or not LOGIN.fullmatch(login):
        print("EIP baseline command: the comment is from a bot or an unusable login; ignored.")
        return {"outcome": "ignored"}
    verb, fingerprint, raw_reason = parsed
    try:
        answer = gh.api(f"repos/{repo}/collaborators/{login}/permission")
    except RuntimeError:
        answer = None
    if not permission_allows(answer, EXPLAIN_PERMISSIONS if verb == "explain" else ALLOWED_PERMISSIONS):
        needed = "read" if verb == "explain" else "write, maintain or admin"
        print(f"::notice title=EIP baseline command ignored::The commenter does not have {needed} permission.")
        return {"outcome": "ignored"}
    base = {"pr": pr, "verb": verb, "fingerprint": fingerprint, "login": login}
    try:
        if verb == "dismiss" and not FINGERPRINT.fullmatch(fingerprint):
            raise Rejected("out-of-scope")  # parse_command passes only an out-of-scope id token without a fingerprint
        reason = sanitise_reason(raw_reason or "")
        if verb == "dismiss" and not reason:
            raise Rejected("no-reason")
        if verb == "accept" and raw_reason:
            raise Rejected("accept-reason")
        if verb == "explain" and raw_reason:
            raise Rejected("explain-reason")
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
        base_info = pull.get("base") if isinstance(pull.get("base"), dict) else {}
        default_branch = (base_info.get("repo") if isinstance(base_info.get("repo"), dict) else {}).get("default_branch")
        if not (isinstance(default_branch, str) and re.fullmatch(r"[A-Za-z0-9._/-]{1,200}", default_branch)):
            raise Rejected("review-workflow-changed")
        # A pull request into another branch runs that branch's copy of the review workflow (the merge ref takes it).
        if base_info.get("ref") != default_branch:
            raise Rejected("base-not-default")
        default_sha = default_branch_sha(gh, repo, default_branch)
        default_blob = check_review_workflow_unchanged(gh, repo, review_workflow, head_sha, default_sha)
        parsed = parse_findings(fetch_findings(gh, repo, f"{prefix}-findings", head_sha, work_dir, review_workflow,
                                               int(pr), default_branch, default_blob))
        ids = finding_ids(parsed)
        if fingerprint not in ids:
            raise Rejected("unknown-id")
        if verb == "dismiss" and out_of_scope_finding(find_finding(parsed, fingerprint)):
            raise Rejected("out-of-scope")
        if verb == "dismiss" and dismiss_refused(find_finding(parsed, fingerprint)):
            raise Rejected("not-dismissable")
        if verb == "explain":
            fields = explain_fields(find_finding(parsed, fingerprint), load_catalogue())
    except Rejected as rejected:
        print(f"::notice title=EIP baseline command rejected::{REJECTIONS[rejected.code]}")
        return {"outcome": "rejected", "code": rejected.code, **base}
    print(f"EIP baseline command: {verb} {fingerprint} by {login} on pull request {pr} is valid.")
    if verb == "explain":
        return {"outcome": "explain", **base, "head-sha": head_sha, **fields}
    return {"outcome": "accepted", **base, "rule": ids[fingerprint] or "", "reason": reason, "head-sha": head_sha}


def run_override(gh, environ, repo, pr, login, parsed):
    """The `check` of `/eip override` and `/eip override-clear`: refuse what can be seen without the policy, and otherwise
    return the outcome `override` or `override-clear` with the values that `confirm` needs. Nothing is read from the
    findings artefact and nothing of the pull request is run: only the pull request's REST fields are read."""
    verb, check_token, commit, raw_reason = parsed
    comment_id = _need(environ, "EIP_COMMENT_ID", COMMENT_ID)
    base = {"pr": pr, "verb": verb, "fingerprint": "", "login": login}
    try:
        answer = gh.api(f"repos/{repo}/collaborators/{login}/permission")
    except RuntimeError:
        answer = None
    if not permission_allows(answer, ALLOWED_PERMISSIONS):
        # Silent, as for a dismissal: a person without write access gets no reply, so the command cannot be used to make EIP post on a pull request.
        print("::notice title=EIP override ignored::The commenter does not have write, maintain or admin permission.")
        return {"outcome": "ignored"}
    try:
        check_id = override_check_id(check_token)
        if check_id is None:
            raise Rejected("unknown-check")
        if verb == "override":
            if not OVERRIDE_COMMIT.fullmatch(commit):
                raise Rejected("bad-commit")
            reason = sanitise_reason(raw_reason, OVERRIDE_REASON_MAX)
            if not OVERRIDE_REASON_MIN <= len(raw_reason.strip()) <= OVERRIDE_REASON_MAX or len(reason) < OVERRIDE_REASON_MIN:
                raise Rejected("override-reason")
        pull = gh.api(f"repos/{repo}/pulls/{pr}") or {}
        head_sha = (pull.get("head") or {}).get("sha")
        if pull.get("state") != "open" or not (isinstance(head_sha, str) and re.fullmatch(r"[0-9a-f]{40}", head_sha)):
            raise Rejected("not-open")
        head_repo = (pull.get("head") or {}).get("repo")
        head_name = head_repo.get("full_name") if isinstance(head_repo, dict) else None
        if not (isinstance(head_name, str) and head_name.lower() == repo.lower()):
            raise Rejected("fork-pr")
        author = (pull.get("user") or {}).get("login")
        if not isinstance(author, str) or author.lower() == login.lower():
            raise Rejected("override-author")
        if verb == "override" and not head_sha.startswith(commit.lower()):
            raise Rejected("not-head")
    except Rejected as rejected:
        print(f"::notice title=EIP override refused::{REJECTIONS[rejected.code]}")
        return {"outcome": "rejected", "code": rejected.code, **base}
    print(f"EIP baseline command: {verb} of the {check_id} check by {login} on pull request {pr} is valid.")
    return {"outcome": verb, **base, "override-check": check_id, "comment-id": comment_id, "head-sha": head_sha}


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
    entry = make_entry(values, now)
    new_text = apply_decision(text, entry, now)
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
                f"It takes effect once that pull request is reviewed and merged into `{default}`."
                + (f" The earlier dismissal's expiry date {entry['expires']} is kept; change it in that pull request if needed." if "expires" in entry else ""),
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
    if environ.get("EIP_VERB", "") in OVERRIDE_VERBS:
        what = "override" if environ.get("EIP_VERB") == "override" else "override clear"
        reason = OVERRIDE_FORK if code == "fork-pr" else REJECTIONS[code]
        body = f"EIP did not accept the {what}: {reason}. See [EIP commands]({COMMANDS_DOC_URL}#override-a-check-for-one-pull-request)."
    elif environ.get("EIP_VERB", "") == "explain":
        if code == "fork-pr":
            body = EXPLAIN_FORK
        else:
            finding = f" finding `{fingerprint}`" if FINGERPRINT.fullmatch(fingerprint) else " the finding"
            body = f"EIP could not explain{finding}: {REJECTIONS[code]}. See [EIP commands]({COMMANDS_DOC_URL})."
    elif code == "fork-pr":
        body = REJECTIONS[code]
    else:
        body = f"EIP did not record the decision{subject}: {REJECTIONS[code]}. See [Baseline decisions]({DOC_URL})."
    gh.api(f"repos/{repo}/issues/{pr}/comments", method="POST", payload={"body": body})
    return body


def override_marker(check_id, comment_id, head_sha):
    """The hidden line of the confirmation; PrOverrides.Marker in the Review Host writes and reads the same form."""
    return f"<!-- eip-override v1 check={check_id} comment={comment_id} head={head_sha} -->"


def run_confirm(gh, environ):
    """Reply that an override or an override clear was accepted. Every value is re-validated, and nothing from the comment
    text reaches the reply: the check is one of six fixed ids, the numbers and the commit are matched to their forms."""
    repo = _need(environ, "EIP_REPOSITORY", _REPO)
    pr = _need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}")
    verb = _need(environ, "EIP_VERB", "override|override-clear")
    login = _need(environ, "EIP_COMMENTER", LOGIN.pattern)
    check_id = environ.get("EIP_OVERRIDE_CHECK", "")
    if check_id not in OVERRIDE_CHECKS.values():
        raise ConfigError("EIP_OVERRIDE_CHECK is not a pre-merge check id")
    comment_id = _need(environ, "EIP_COMMENT_ID", COMMENT_ID)
    head_sha = _need(environ, "EIP_HEAD_SHA", r"[0-9a-f]{40}")
    url = f"{COMMANDS_DOC_URL}#override-a-check-for-one-pull-request"
    if verb == "override":
        body = (f"EIP recorded the override of the `{check_id}` check for commit `{head_sha[:12]}`, asked by {login}. "
                "It applies to that commit only: a new push ends it. "
                "It takes effect in the next review run of the same commit, which starts when the title or description is edited "
                "(when the review workflow lists `edited`), when someone comments `/eip recheck`, or when someone chooses "
                "\"Re-run all jobs\" on the review run. "
                "The review run decides: it applies the override only when the person is an approver of that commit, a code owner "
                "or listed in `prHygiene.overrides.allowedUsers`, and the policy lists this check in `prHygiene.overrides.checks`. "
                f"See [EIP commands]({url}).\n\n{override_marker(check_id, comment_id, head_sha)}")
    else:
        body = (f"EIP recorded that {login} cleared the override of the `{check_id}` check. "
                "It takes effect in the next review run, started in the same ways as an override, "
                f"and ends the override on every commit. See [EIP commands]({url}).")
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
        if mode == "explain":
            run_explain(gh, environ)
            return 0
        if mode == "confirm":
            run_confirm(gh, environ)
            return 0
        raise ConfigError("the mode must be check, open-pr, reply, explain or confirm")
    except ConfigError as err:
        print(f"::error title=EIP baseline command::{err}")
        return 1
    except RuntimeError as err:
        print(f"::error title=EIP baseline command::{str(err)[:300]}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
