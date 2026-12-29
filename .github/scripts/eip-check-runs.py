#!/usr/bin/env python3
"""Publish one GitHub check run per pre-merge check, from the PreMergeChecks record of run-summary.json.

Runs in the opt-in reusable workflow eip-check-runs.yml, as the last job of a pull request or merge queue run of the
caller. A check run is one entry in the "Checks" list of a pull request, with its own name, result and summary. The job
that runs this script has the `checks: write` permission, so everything it reads is treated as untrusted data:

- the record is the artefact `<artifact-prefix>-run-summary` of the same workflow run. It is read as bytes from one file,
  size-capped, parsed as JSON, validated by hand against the shape of schemas/run-summary.schema.json and never executed;
- the commit that the check runs are posted on comes only from the event fields that GitHub sets (the pull request head
  commit, or the merge group head commit), never from the record;
- the name of a check run is a fixed string chosen here from the check id (`EIP pre-merge: PR title`); no text of the
  record or of the pull request becomes a name;
- the one sentence of the record that reaches a summary (the reason) is folded to one line, cut to REASON_CAP characters,
  and has its Markdown, HTML, mentions and links neutralised;
- nothing of the pull request is checked out, built or run.

Result mapping (the conclusion is the result that GitHub shows and that a required check reads):
  pass -> success; pass with an applied override -> neutral ("pass (overridden)"); fail -> failure; warning -> neutral;
  off -> skipped; not-run -> failure on a pull request run and skipped on a merge queue run; a result this version does
  not know -> failure.
A record that is missing, too large, does not have the expected shape or does not belong to this run (its HeadSha or RunId
differs from the event's) gives one check run, `EIP pre-merge`, with the conclusion failure, and sets every per-check run of
this script that is already on the commit to failure, so an earlier success cannot stay on a commit that a later run could
not decide. A usable record closes an `EIP pre-merge` failure of an earlier run. `EIP pre-merge` is a signal for people, not
a check to require: a required check that is never made waits for ever, so require a per-check name.

Uses the `gh` CLI for the REST calls (GH_TOKEN in the environment). Standard library only. Exit codes: 0 done or skipped
(a skip logs a ::notice::), 1 a failure (a wiring fault or an API error).
"""
import datetime
import json
import os
import re
import stat
import subprocess
import sys
import urllib.parse
from pathlib import Path

# ---------------------------------------------------------------------------------------------------------------------
# Limits and fixed texts. Every number has a name and a reason.
# ---------------------------------------------------------------------------------------------------------------------

SUMMARY_FILE_NAME = "run-summary.json"
SUMMARY_FILE_CAP = 256 * 1024     # bytes (256 KB, kilobytes) of run-summary.json that are read: about a hundred times the size of a real one, and the same cap as the fork comment publisher
MAX_CHECKS = 20                   # entries of PreMergeChecks.Checks that are read: six exist, so 20 leaves room for later checks and still bounds the work
MAX_OVERRIDES = 50                # entries of Overrides that are read; the schema allows at most 50
FIELD_CAP = 2000                  # characters of any one text field of the record; a real reason is under 200 (the table cuts at 200), so a longer one is not from the host
REASON_CAP = 500                  # characters of the reason that are shown, before escaping; the table of report.md cuts at 200
CHECK_OUTPUT_LIMIT = 65535        # characters that GitHub accepts in the summary of a check run
SUPPORTED_SUMMARY_VERSION = re.compile(r"1\.([0-9]{1,4})")   # the SchemaVersion field of run-summary.json: major version 1, any minor version
FIRST_MINOR_WITH_CHECKS = 9       # PreMergeChecks exists since run-summary.json 1.9
OVERRIDES_MINOR = 13              # Overrides exists since run-summary.json 1.13
ZWSP = "​"                   # zero-width space: breaks a mention or a link without showing

CHECK_RUN_PREFIX = "EIP pre-merge"
AGGREGATE_NAME = CHECK_RUN_PREFIX          # the one check run for a record that cannot be used
EXTERNAL_ID_PREFIX = "eip-pre-merge:"      # marks the check runs that this script owns, so a rerun updates them and no other
GITHUB_ACTIONS_APP_SLUG = "github-actions"
DOC_URL = "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/wiki/Adoption-2-Enforce.md#require-a-single-pre-merge-check"

# The fixed name and meaning of each check. The title in the record is never used.
CHECKS = {
    "title": ("PR title", "Checks the pull request title against the policy (a minimum length and, when set, a pattern)."),
    "description": ("PR description", "Checks the pull request description against the policy (not empty, a minimum length, required lines and, when set, the sections of the pull request template)."),
    "linked-work-item": ("Linked work item", "Checks that the pull request refers to an issue or work item."),
    "linked-issue": ("Linked issue state", "Checks that each issue the pull request closes exists, is open and meets the policy."),
    "scope": ("Changes in scope", "Checks that every changed file is inside the areas that the pull request declares."),
    "docstrings": ("Docstring coverage", "Checks that enough of the functions the pull request changes have a doc comment (a docstring), against the minimum share in the policy."),
}

# The mode of a check, in plain English.
MODES = {
    "off": "off. The policy turned the check off, so it did not run.",
    "warning": "warning. A problem is reported but never blocks a merge.",
    "error": "error. A problem blocks a gating run, whatever its severity.",
    "severity": "severity. A problem blocks a gating run only at or above the severity that gate.failThreshold names in the policy.",
}

# What the conclusion means, in plain English. The conclusion is the word GitHub shows and a required check reads.
CONCLUSION_TEXT = {
    "success": "GitHub shows this check run as successful. A ruleset that requires it lets the merge go ahead.",
    "failure": "GitHub shows this check run as failed. A ruleset that requires it blocks the merge.",
    "neutral": "GitHub shows this check run as neutral: neither a pass nor a failure. A ruleset that requires it lets the merge go ahead.",
    "skipped": "GitHub shows this check run as skipped: the check did not decide. A ruleset that requires it lets the merge go ahead.",
}

# Why the one check run `EIP pre-merge` fails. The key is chosen here, never taken from the record.
FAILURE_TEXT = {
    "missing": "The review produced no run summary, so EIP cannot say whether the pre-merge checks passed. The review job may have failed or been stopped. Open the review run to see why.",
    "too-large": "The run summary is larger than this workflow reads, so it was not used.",
    "unsafe-file": "The run summary artefact did not hold exactly one ordinary file named run-summary.json, so it was not used.",
    "not-json": "The run summary is not valid JSON, so it was not used.",
    "bad-version": "The run summary has a SchemaVersion that this workflow does not read (it reads 1.9 and later 1.x versions), so it was not used. Use the same eip-ref for the review and for this workflow.",
    "bad-shape": "The run summary does not have the expected shape (the PreMergeChecks object with CheckRunsEnabled and Checks), so it was not used.",
    "no-checks": "The run summary lists no pre-merge check that this workflow knows, so no check run was made for any of them.",
    "not-this-run": "The run summary does not belong to this run: its HeadSha or RunId is not the commit and run that GitHub reports. A file that the pull request committed can look like this, so it was not used.",
    "not-this-attempt": "The review job of this attempt wrote no run summary (it was cancelled, failed early or timed out), so a run summary left by an earlier attempt of the same run was not used. Open the review run to see why.",
}

# Said on a check run that an earlier run made and this run could not decide, and on its recovery.
STALE_TEXT = "A later run on this commit could not decide this check (the run summary was missing or unusable), so an earlier result is not kept. Open the review run to see why."
RECOVERED_TEXT = "A later run on this commit read a usable run summary, so this check run no longer reports a problem. The per-check check runs hold the results."

# Characters that could hide or reorder text: control characters except tab and newline, the C1 controls, the soft hyphen, bidirectional
# marks and isolates, zero-width characters, the byte order mark, line and paragraph separators, variation selectors and the tag block.
_UNSAFE_CHARS = re.compile(
    "[\\x00-\\x08\\x0b\\x0c\\x0e-\\x1f\\x7f\\u0080-\\u009f\\u00ad\\u061c\\u180e\\u200b-\\u200f\\u2028-\\u202e\\u2060-\\u2069"
    "\\ufe00-\\ufe0f\\ufeff\\U000e0000-\\U000e007f\\U000e0100-\\U000e01ef]"
)
_MARKDOWN_SPECIAL = re.compile(r"([\\`*_\[\]()#|~!{}])")
_CHECK_ID = re.compile(r"^[a-z][a-z0-9-]{0,63}$")
_SHA = re.compile(r"^[0-9a-f]{40}$")
_REPOSITORY = re.compile(r"^[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}$")
_RUN_ID = re.compile(r"^[0-9]{1,20}$")
_SERVER_URL = re.compile(r"^https://[A-Za-z0-9.-]{1,100}$")


class Skip(Exception):
    """Nothing is posted and the run ends cleanly: a fork, an event this workflow does not serve, or the switch being off."""


class Unusable(Exception):
    """The record cannot be used. `code` is a key of FAILURE_TEXT, chosen here, so no text of the record is repeated."""

    def __init__(self, code):
        super().__init__(code)
        self.code = code


class ConfigError(Exception):
    """A trusted value (an event field or a workflow input) is missing or malformed: a wiring fault, so the run fails."""


class ApiError(RuntimeError):
    """A failed `gh api` call. `status` is the HTTP status when gh printed one."""

    def __init__(self, message, status=None):
        super().__init__(message)
        self.status = status


# ---------------------------------------------------------------------------------------------------------------------
# Reading the record: size-capped, parsed as data, validated by hand
# ---------------------------------------------------------------------------------------------------------------------

def read_record_bytes(directory, max_bytes=SUMMARY_FILE_CAP):
    """Return the bytes of run-summary.json in `directory`, or raise Unusable.

    The folder must hold exactly one entry, a regular file with that name (not a symbolic link, directory or other special
    file), no larger than `max_bytes`. The file is opened without following a symbolic link and read with a bound, so a file
    that grows after the size check cannot make this read more than `max_bytes` + 1 bytes.
    """
    base = Path(directory)
    try:
        entries = sorted(os.listdir(base))
    except (FileNotFoundError, NotADirectoryError):
        raise Unusable("missing")
    except OSError:
        raise Unusable("unsafe-file")
    if not entries:
        raise Unusable("missing")
    if entries != [SUMMARY_FILE_NAME]:
        raise Unusable("unsafe-file")
    path = base / SUMMARY_FILE_NAME
    try:
        info = os.lstat(path)
    except OSError:
        raise Unusable("missing")
    if not stat_is_regular(info):
        raise Unusable("unsafe-file")
    if info.st_size > max_bytes:
        raise Unusable("too-large")
    try:
        fd = os.open(path, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0))
    except OSError:
        raise Unusable("unsafe-file")
    with os.fdopen(fd, "rb") as handle:
        data = handle.read(max_bytes + 1)
    if len(data) > max_bytes:
        raise Unusable("too-large")
    return data


def stat_is_regular(info):
    return stat.S_ISREG(info.st_mode)


def _reject_constant(value):
    raise ValueError(f"constant {value} is not allowed")


def _no_duplicate_keys(pairs):
    seen = {}
    for key, value in pairs:
        if key in seen:
            raise ValueError("duplicate key")
        seen[key] = value
    return seen


def _text(value):
    """A text field of the record: a string of at most FIELD_CAP characters, else the record is not usable."""
    if not isinstance(value, str) or len(value) > FIELD_CAP:
        raise Unusable("bad-shape")
    return value


def parse_record(data, head_sha, run_id):
    """Validate run-summary.json bytes and return {"enabled": bool, "checks": [(id, mode, result, reason)], "overridden": set, "unknown": int}.

    Raises Unusable for anything that is not major version 1 from minor 9 on, or whose PreMergeChecks and Overrides do not have the
    shape of the schema, or whose HeadSha and RunId are not `head_sha` and `run_id` (the values GitHub reports for this run). The two
    values tie the record to this run: a file that the pull request committed cannot hold the SHA of its own commit or the id of a
    run that has not started yet. Properties that the schema does not know are ignored. No value of the record is trusted beyond this
    check: an id the code does not know gets no check run, and a result the code does not know gets a failure.
    """
    try:
        doc = json.loads(data.decode("utf-8"), parse_constant=_reject_constant, object_pairs_hook=_no_duplicate_keys)
    except (ValueError, RecursionError, UnicodeDecodeError):
        raise Unusable("not-json")
    if not isinstance(doc, dict):
        raise Unusable("bad-shape")
    version = doc.get("SchemaVersion")
    match = SUPPORTED_SUMMARY_VERSION.fullmatch(version) if isinstance(version, str) else None
    if not match or int(match.group(1)) < FIRST_MINOR_WITH_CHECKS:
        raise Unusable("bad-version")
    minor = int(match.group(1))
    block = doc.get("PreMergeChecks")
    if not isinstance(block, dict):
        raise Unusable("bad-shape")
    enabled = block.get("CheckRunsEnabled")
    entries = block.get("Checks")
    if type(enabled) is not bool or not isinstance(entries, list) or len(entries) > MAX_CHECKS:
        raise Unusable("bad-shape")
    checks, seen, unknown = [], set(), 0
    for entry in entries:
        if not isinstance(entry, dict):
            raise Unusable("bad-shape")
        check_id = entry.get("Id")
        if not isinstance(check_id, str) or not _CHECK_ID.match(check_id):
            raise Unusable("bad-shape")
        _text(entry.get("Title"))
        mode, result, reason = _text(entry.get("Mode")), _text(entry.get("Result")), _text(entry.get("Reason"))
        if check_id in seen:
            raise Unusable("bad-shape")
        seen.add(check_id)
        if check_id not in CHECKS:
            unknown += 1
            continue
        checks.append((check_id, mode, result, reason))
    overridden = set()
    overrides = doc.get("Overrides") if minor >= OVERRIDES_MINOR else None
    if overrides is not None:
        if not isinstance(overrides, list) or len(overrides) > MAX_OVERRIDES:
            raise Unusable("bad-shape")
        for item in overrides:
            if not isinstance(item, dict):
                raise Unusable("bad-shape")
            check, status = item.get("Check"), item.get("Status")
            if not isinstance(check, str) or not isinstance(status, str):
                raise Unusable("bad-shape")
            if status == "applied" and check in CHECKS:
                overridden.add(check)
    if doc.get("HeadSha") != head_sha or doc.get("RunId") != run_id:
        raise Unusable("not-this-run")
    return {"enabled": enabled, "checks": checks, "overridden": overridden, "unknown": unknown}


# ---------------------------------------------------------------------------------------------------------------------
# From a record entry to one check run
# ---------------------------------------------------------------------------------------------------------------------

def sanitise_reason(text, cap=REASON_CAP):
    """Make one sentence of the record safe to show in a check run summary, as a plain line of text.

    - control, bidirectional, zero-width, variation-selector and tag characters are removed;
    - every run of white space, new lines included, becomes one space, so the text is one line and cannot start a heading,
      a list, a table or a quote;
    - the text is cut to `cap` characters, with an ellipsis when it was longer;
    - `&`, `<` and `>` become character references, so no HTML tag, comment or reference survives;
    - Markdown characters are escaped with a backslash, so no emphasis, link, image, code or table is formed;
    - every `@` gets a zero-width space after it and `://` and `www.` are broken the same way, so nobody is notified and no link is made.
    """
    text = _UNSAFE_CHARS.sub("", text if isinstance(text, str) else "")
    text = text.encode("utf-8", "ignore").decode("utf-8")   # drops lone surrogates, which GitHub's JSON parser refuses
    text = " ".join(text.split())
    if len(text) > cap:
        text = text[: cap - 1].rstrip() + "…"
    text = text.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
    text = _MARKDOWN_SPECIAL.sub(r"\\\1", text)
    text = text.replace("@", "@" + ZWSP).replace("://", ":" + ZWSP + "//")
    text = re.sub(r"(?i)www\.", lambda m: m.group(0)[:3] + ZWSP + ".", text)
    return text


def classify(check_id, result, reason, overridden, event):
    """Return (conclusion, label): the GitHub conclusion and the words of the result.

    A pass with an applied override and the host's own fixed sentence ("Overridden by ...") is "pass (overridden)": neutral, so the
    check run shows that a person decided, and a required check still lets the merge go ahead. A check that could not run (`not-run`)
    is a failure on a pull request run, because a required check must not pass when it could not run; on a merge queue run the pull
    request text checks never run, so it is skipped there. A result this version does not know is a failure for the same reason.
    """
    if result == "pass":
        if check_id in overridden and reason.startswith("Overridden by "):
            return "neutral", "pass (overridden)"
        return "success", "pass"
    if result == "fail":
        return "failure", "fail"
    if result == "warning":
        return "neutral", "warning"
    if result == "not-run":
        return ("skipped", "not run") if event == "merge_group" else ("failure", "not run")
    if result == "off":
        return "skipped", "off"
    return "failure", "unknown result"


def external_id(check_id=None):
    return EXTERNAL_ID_PREFIX + (check_id or "summary")


def build_check_run(check_id, mode, result, reason, overridden, run_url, event="pull_request"):
    """The name, conclusion and output of one check run. Only fixed strings and the sanitised reason reach it."""
    title, meaning = CHECKS[check_id]
    conclusion, label = classify(check_id, result, reason, overridden, event)
    mode_text = MODES.get(mode, "unknown. This version of EIP does not know the mode that the run summary names.")
    lines = [
        f"**Result: {label}**",
        "",
        f"**What this check does.** {meaning}",
        "",
        f"**Why.** {sanitise_reason(reason)}",
        "",
        f"**Mode.** {mode_text}",
        "",
        f"**What the result means for a merge.** {CONCLUSION_TEXT[conclusion]}",
    ]
    if label == "unknown result":
        lines += ["", "**What to do.** This version of EIP does not know the result that the run summary names. Use the same eip-ref for the review and for this workflow, so that both read the same version."]
    elif label == "not run" and conclusion == "failure":
        lines += ["", "**Why a check that did not run fails.** A required check must not pass when it could not decide. Fix the cause named above, or edit the pull request and run /eip recheck."]
    lines += [
        "",
        "This check run is one of the pre-merge checks of the EIP review. The workflow eip-check-runs.yml made it from the run summary "
        f"of [the review run]({run_url}). The check run is on the commit that GitHub names for this run. "
        f"See [Require a single pre-merge check]({DOC_URL}).",
    ]
    return {
        "name": f"{CHECK_RUN_PREFIX}: {title}",
        "external_id": external_id(check_id),
        "conclusion": conclusion,
        "output": {"title": label[0].upper() + label[1:], "summary": fit("\n".join(lines))},
        "label": label,
    }


def build_failure_run(code, run_url):
    """The one check run `EIP pre-merge`, with the conclusion failure, for a record that cannot be used."""
    lines = [
        "**Result: could not decide**",
        "",
        f"**Why.** {FAILURE_TEXT[code]}",
        "",
        f"**What the result means for a merge.** {CONCLUSION_TEXT['failure']}",
        "",
        f"This check run was made by the workflow eip-check-runs.yml for [the review run]({run_url}). "
        f"See [Require a single pre-merge check]({DOC_URL}).",
    ]
    return {
        "name": AGGREGATE_NAME,
        "external_id": external_id(),
        "conclusion": "failure",
        "output": {"title": "No usable run summary", "summary": fit("\n".join(lines))},
        "label": "could not decide",
    }


def build_stale_run(check_id, run_url):
    """A per-check run of an earlier run, set to failure because this run could not decide."""
    title = CHECKS[check_id][0]
    lines = [
        "**Result: could not decide**", "",
        f"**Why.** {STALE_TEXT}", "",
        f"**What the result means for a merge.** {CONCLUSION_TEXT['failure']}", "",
        f"Updated by the workflow eip-check-runs.yml for [the review run]({run_url}). See [Require a single pre-merge check]({DOC_URL}).",
    ]
    return {"name": f"{CHECK_RUN_PREFIX}: {title}", "external_id": external_id(check_id), "conclusion": "failure",
            "output": {"title": "Could not decide", "summary": fit("\n".join(lines))}, "label": "could not decide"}


def build_recovered_run(run_url):
    """The run `EIP pre-merge` of an earlier run, set to success because this run read a usable record."""
    lines = [
        "**Result: recovered**", "",
        f"**Why.** {RECOVERED_TEXT}", "",
        f"Updated by the workflow eip-check-runs.yml for [the review run]({run_url}). See [Require a single pre-merge check]({DOC_URL}).",
    ]
    return {"name": AGGREGATE_NAME, "external_id": external_id(), "conclusion": "success",
            "output": {"title": "Recovered", "summary": fit("\n".join(lines))}, "label": "recovered"}


def fit(summary):
    """Keep a summary inside GitHub's limit for the text of a check run."""
    if len(summary) <= CHECK_OUTPUT_LIMIT:
        return summary
    return summary[: CHECK_OUTPUT_LIMIT - 1] + "…"


# ---------------------------------------------------------------------------------------------------------------------
# Trusted event values
# ---------------------------------------------------------------------------------------------------------------------

def read_context(environ):
    """Read the values that GitHub sets, and the commit to post on. Raises ConfigError, or Skip for a fork or another event."""
    ctx = {
        "repository": environ.get("EIP_REPOSITORY", ""),
        "event": environ.get("EIP_EVENT_NAME", ""),
        "run_id": environ.get("EIP_RUN_ID", ""),
        "server_url": environ.get("EIP_SERVER_URL", ""),
        "summary_dir": environ.get("EIP_SUMMARY_DIR", ""),
        # "false" when the caller says the review job of this attempt wrote no run summary (input review-wrote-record); "" when not given.
        "review_wrote_record": environ.get("EIP_REVIEW_WROTE_RECORD", "").strip().lower(),
    }
    for key, pattern in (("repository", _REPOSITORY), ("run_id", _RUN_ID), ("server_url", _SERVER_URL)):
        if not pattern.match(ctx[key]):
            raise ConfigError(f"the {key.replace('_', ' ')} value from GitHub is missing or malformed")
    if not ctx["summary_dir"]:
        raise ConfigError("EIP_SUMMARY_DIR is missing")
    event = ctx["event"]
    if event == "pull_request":
        head_repo = environ.get("EIP_PR_HEAD_REPO", "")
        if head_repo.lower() != ctx["repository"].lower():
            raise Skip("this pull request comes from a fork: its token is read-only, so no check run can be made; the review's own check still gates")
        head_sha = environ.get("EIP_PR_HEAD_SHA", "")
    elif event == "merge_group":
        head_sha = environ.get("EIP_MERGE_GROUP_HEAD_SHA", "")
    else:
        raise Skip(f"the event {event[:40]!r} is not a pull request or a merge queue run, so there is no commit to post on")
    if not _SHA.match(head_sha):
        raise ConfigError("the head commit that GitHub reports for this run is missing or malformed")
    ctx["head_sha"] = head_sha
    ctx["run_url"] = f"{ctx['server_url']}/{ctx['repository']}/actions/runs/{ctx['run_id']}"
    return ctx


# ---------------------------------------------------------------------------------------------------------------------
# GitHub REST through the gh CLI
# ---------------------------------------------------------------------------------------------------------------------

class Gh:
    """Thin wrapper over `gh api`; tests replace it with a fake that has the same method."""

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
            err = result.stderr.decode("utf-8", "replace").strip()
            status = re.search(r"\(HTTP (\d{3})\)", err)
            raise ApiError(f"gh api {method} {path} failed: {err[:300]}", int(status.group(1)) if status else None)
        out = result.stdout.decode("utf-8", "replace").strip()
        return json.loads(out) if out else None


def now():
    return datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def find_owned(gh, ctx, name, external, strict=False):
    """The newest check run on the commit with this fixed name, this fixed external id and the github-actions app, or None.

    The external id is a fixed label that this script stores on each check run it makes, so that a later run finds its own check runs
    and never one of another app that has the same name. A list that cannot be read gives None, unless `strict` is set: then the error
    is raised, because a caller that must change an earlier result cannot treat "could not look" as "nothing there".
    """
    try:
        query = urllib.parse.quote(name, safe="")
        listing = gh.api(f"repos/{ctx['repository']}/commits/{ctx['head_sha']}/check-runs?check_name={query}&per_page=100") or {}
    except ApiError:
        if strict:
            raise
        return None
    owned = [
        item for item in listing.get("check_runs", [])
        if isinstance(item, dict) and type(item.get("id")) is int and item.get("name") == name
        and item.get("external_id") == external and (item.get("app") or {}).get("slug") == GITHUB_ACTIONS_APP_SLUG
    ]
    return max(owned, key=lambda item: item["id"]) if owned else None


def run_id_of(check_run):
    """The workflow run id in a check run's details link (.../actions/runs/<id>), or None."""
    match = re.search(r"/actions/runs/([0-9]{1,20})(?:[/?#]|$)", str((check_run or {}).get("details_url") or ""))
    return int(match.group(1)) if match else None


def publish(gh, ctx, run, only_if_exists=False):
    """Create the check run, or update the one of this script that already exists on the commit.

    Returns "created", "updated", "kept-newer" or, with `only_if_exists` and no check run of this script on the commit, None. A rerun
    of the review finds the check run of the first attempt and updates it, so the list of checks shows one entry per name. A check run
    that a newer workflow run wrote (a higher run id in its details link; run ids only rise) is left as it is, so a slow older run that
    finishes late never overwrites a newer result.
    """
    repo, sha = ctx["repository"], ctx["head_sha"]
    body = {
        "name": run["name"],
        "status": "completed",
        "conclusion": run["conclusion"],
        "completed_at": now(),
        "external_id": run["external_id"],
        "details_url": ctx["run_url"],
        "output": run["output"],
    }
    existing = find_owned(gh, ctx, run["name"], run["external_id"], strict=only_if_exists)
    newer = run_id_of(existing)
    if existing is not None and newer is not None and newer > int(ctx["run_id"]):
        return "kept-newer"
    if existing is not None:
        patch = {key: value for key, value in body.items() if key != "name"}
        gh.api(f"repos/{repo}/check-runs/{existing['id']}", method="PATCH", payload=patch)
        return "updated"
    if only_if_exists:
        return None
    body["head_sha"] = sha
    gh.api(f"repos/{repo}/check-runs", method="POST", payload=body)
    return "created"


# ---------------------------------------------------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------------------------------------------------

def write_job_summary(path, ctx, lines):
    if not path:
        return
    head = ["### EIP pre-merge check runs", "", f"Commit `{ctx['head_sha'][:12]}`.", ""]
    with open(path, "a", encoding="utf-8") as handle:
        handle.write("\n".join(head + lines) + "\n")


def one_line(text, cap=300):
    """Fold white space (new lines too) so that text from a command cannot add a workflow command line."""
    return " ".join(str(text).split())[:cap]


def is_rate_limit(err):
    """A 403 that GitHub sends for a rate limit (primary or secondary), not for a missing permission."""
    text = str(err).lower()
    return any(word in text for word in ("rate limit", "retry-after", "retry after", "abuse"))


def run(environ, gh):
    """Do the work. Returns the exit code; raises ConfigError for a wiring fault."""
    summary_path = environ.get("GITHUB_STEP_SUMMARY", "")
    try:
        ctx = read_context(environ)
    except Skip as skip:
        print(f"::notice title=EIP check runs::{skip}")
        return 0
    stale = []      # runs that only update a check run of an earlier run, when one exists
    try:
        # A rerun is a new attempt of the same run, with the same run id and head commit, and the artefact download can return the
        # run summary of an earlier attempt. When the caller says this attempt's review wrote none, never use what was downloaded.
        if ctx["review_wrote_record"] == "false":
            raise Unusable("not-this-attempt")
        record = parse_record(read_record_bytes(ctx["summary_dir"]), ctx["head_sha"], ctx["run_id"])
        if record["enabled"] and not any(c[0] in CHECKS for c in record["checks"]):
            raise Unusable("no-checks")
    except Unusable as bad:
        record = None
        runs = [build_failure_run(bad.code, ctx["run_url"])]
        stale = [build_stale_run(check_id, ctx["run_url"]) for check_id in CHECKS]
    else:
        # A usable record closes the failure of an earlier run that could not decide.
        stale = [build_recovered_run(ctx["run_url"])]
        if not record["enabled"]:
            print("::notice title=EIP check runs::report.checkRuns.enabled is off in the policy, so no check run was made.")
            runs = []
        else:
            runs = [
                build_check_run(check_id, mode, result, reason, record["overridden"], ctx["run_url"], ctx["event"])
                for check_id, mode, result, reason in record["checks"]
            ]
            # A check that this record does not list (an older Review Host, for example) must not keep an earlier result.
            listed = {c[0] for c in record["checks"]}
            stale += [build_stale_run(check_id, ctx["run_url"]) for check_id in CHECKS if check_id not in listed]
    rows, failed = ["| Check run | Result |", "|-----------|--------|"], 0
    try:
        for item in runs:
            try:
                action = publish(gh, ctx, item)
            except ApiError as err:
                if err.status == 403 and not is_rate_limit(err):
                    raise
                print(f"::error title=EIP check runs::could not publish '{item['name']}': {one_line(err)}")
                failed += 1
                continue
            if action == "kept-newer":
                print(f"::notice title=EIP check runs::'{item['name']}' was written by a newer run on this commit, so it was left as it is.")
                rows.append(f"| {item['name']} | left as a newer run wrote it |")
                continue
            print(f"{action} check run '{item['name']}': {item['conclusion']}")
            rows.append(f"| {item['name']} | {item['label']} ({item['conclusion']}) |")
        for item in stale:
            try:
                if record is not None and item["name"] == AGGREGATE_NAME:
                    existing = find_owned(gh, ctx, item["name"], item["external_id"], strict=True)
                    if existing is None or existing.get("conclusion") == "success":
                        continue
                action = publish(gh, ctx, item, only_if_exists=True)
            except ApiError as err:
                if err.status == 403 and not is_rate_limit(err):
                    raise
                print(f"::error title=EIP check runs::could not update '{item['name']}': {one_line(err)}")
                failed += 1
                continue
            if action == "kept-newer":
                print(f"::notice title=EIP check runs::'{item['name']}' was written by a newer run on this commit, so it was left as it is.")
                continue
            if action:
                print(f"{action} the earlier check run '{item['name']}': {item['conclusion']}")
                rows.append(f"| {item['name']} (earlier) | {item['label']} ({item['conclusion']}) |")
    except ApiError as err:
        print("::warning title=EIP check runs::the run token cannot write check runs here (HTTP 403). This is a read-only token, as on a fork or a Dependabot pull request, or the caller job lacks checks: write. No check run was made, so a required per-check check run waits for ever on this pull request.")
        write_job_summary(summary_path, ctx, ["The run token cannot write check runs here (HTTP 403): no check run was made. A required per-check check run waits for ever on this pull request. See the caller job's permissions."])
        return 0
    if record is not None and record["unknown"]:
        print(f"::notice title=EIP check runs::{record['unknown']} pre-merge check(s) in the run summary have an id this version does not know; no check run was made for them.")
    if record is not None and not record["enabled"]:
        write_job_summary(summary_path, ctx, ["The policy key `report.checkRuns.enabled` is off, so no check run was made."])
    else:
        write_job_summary(summary_path, ctx, rows)
    return 1 if failed else 0


def main():
    try:
        return run(os.environ, Gh())
    except ConfigError as err:
        print(f"::error title=EIP check runs::{err}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
