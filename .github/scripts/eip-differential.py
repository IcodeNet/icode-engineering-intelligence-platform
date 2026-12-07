#!/usr/bin/env python3
"""Compare the findings of EIP's released review with the findings of the pull request's own code: the differential signal.

EIP reviews its own pull requests twice. `EIP review (released)` (.github/workflows/eip-review.yml) runs the newest release,
which the pull request cannot change; the self-test (.github/workflows/eip-self-test.yml) runs the pull request's own code.
The `differential` job of the self-test runs the pull request's code once more with the released review's policy
(.github/eip/policy.yml, read from the base commit), so both runs judge the change by the same rules, and this script compares
the two `findings.json` files by their version 2 fingerprint (the finding id that does not change when lines move):

  only released   the released version reports the finding and the pull request's version does not: no longer reported
                  since the release (a fix, or a check that misses it);
  only candidate  only the pull request's version reports the finding: new since the release (a new check, or a false
                  positive of a changed one).

The pull request's version is the default branch plus the pull request, so a difference can come from any unreleased change
on the default branch since the pinned release, not only from the pull request. The summary names both sides: the release
version and commit (read from the released findings.json, kept only in their exact forms) and the pull request's head commit.

Modes (the first argument):

  fetch    Find the `pull_request` run of the released review workflow for the pull request's head commit, wait for it with
           a timeout, and write its `findings.json` to --out. The lookup reuses the functions of eip-baseline-command.py
           (exact workflow path, event, head commit, head repository and the pull request with the default branch as base;
           the workflow file must be the same blob on the head commit as on the default branch). Any failure writes a
           reason code to --status and the step goes on: the compare mode turns it into a notice.
  compare  Read the two `findings.json` files and write a Markdown summary (--markdown) and a JSON summary (--json).

Both artefacts are untrusted. A file is read only up to a size cap and must parse as strict JSON (no NaN); at most
FINDINGS_MAX findings are read; only the fingerprint, the rule id, the severity, the file and the line are read, each only in
its exact form, and the rule's title and link come from the curated rule catalogue (eip-rule-explanations.json), never from
the artefact. No message text is copied. The result is advisory: the exit code is 0 whatever the differences; 1 only for a
wiring fault (a missing argument or environment value, an output that cannot be written).
"""
import argparse
import importlib.util
import json
import os
import re
import sys
import time
from pathlib import Path

_SIBLING = importlib.util.spec_from_file_location("eip_baseline_command", Path(__file__).resolve().parent / "eip-baseline-command.py")
bc = importlib.util.module_from_spec(_SIBLING)
_SIBLING.loader.exec_module(bc)

KIND = "eip-differential"
SCHEMA_VERSION = "1.0"
FINDINGS_CAP = bc.FINDINGS_CAP          # bytes of one findings.json
FINDINGS_MAX = 10_000                   # findings read from one file
MARKDOWN_LIST_MAX = 25                  # entries per list in the Markdown summary
JSON_LIST_MAX = 100                     # entries per list in the JSON summary
DEFAULT_REVIEW_WORKFLOW = ".github/workflows/eip-review.yml"
DEFAULT_ARTEFACT = "eip-released-findings"
ARTEFACT = re.compile(r"[A-Za-z0-9._-]{1,64}")
WAIT_MAX = 3600
NO_ARTEFACT_RETRIES = 2
API_FAILED_RETRIES = 3                  # consecutive API failures before the lookup gives up
VERSION = re.compile(r"v?[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}(?:-[A-Za-z0-9.]{1,40})?(?:\+[0-9a-f]{7,40})?")
COMMIT = re.compile(r"[0-9a-f]{40}")
DOC_BASE = bc.DOC_BASE
HOW_TO_READ = DOC_BASE + "docs/releasing.md#the-differential-signal"

SEVERITY_WORDS = {
    "Info": "Info (for information only)",
    "Minor": "Minor (low impact)",
    "Major": "Major (should be fixed)",
    "Blocker": "Blocker (fails the merge check of a repository whose gate is on)",
}

# Fixed text for each reason code; the summary never shows a value that came from an artefact or an API answer.
REASONS = {
    "no-review-run": "No completed run of `EIP review (released)` was found for this pull request's head commit before the wait ran out.",
    "no-artefact": "The run of `EIP review (released)` for this head commit has no findings artefact (it may have been skipped, cancelled or failed).",
    "review-workflow-changed": "This pull request changes `.github/workflows/eip-review.yml`, or the file is missing on one side, so the released review of this commit is not trusted and is not compared.",
    "base-not-default": "This pull request does not target the default branch, so the released review is not compared.",
    "bad-artefact": "The findings artefact of `EIP review (released)` could not be read.",
    "api-failed": "The GitHub API did not answer while the released review was looked up.",
    "missing": "The findings file was not found.",
    "too-large": "The findings file is larger than the size limit, so it was not read.",
    "unreadable": "The findings file is not a findings.json file that can be read.",
}
# One plain line per reason code for the run's notice.
SHORT_REASONS = {
    "no-review-run": "the released review run was not found before the wait ran out",
    "no-artefact": "the released review run uploaded no findings",
    "review-workflow-changed": "this pull request changes the released review workflow",
    "base-not-default": "this pull request does not target the default branch",
    "bad-artefact": "the released review's findings could not be read",
    "api-failed": "the GitHub API did not answer",
    "missing": "a findings file was not found",
    "too-large": "a findings file is over the size limit",
    "unreadable": "a findings file could not be read",
}
SIDES = {"released": "the released version", "candidate": "this pull request's version"}


class ConfigError(Exception):
    """A missing or malformed argument or environment value: a wiring fault."""


# ---------------------------------------------------------------------------------------------------------------------
# Reading one findings.json
# ---------------------------------------------------------------------------------------------------------------------

def read_stamp(path):
    """(version, commit) of the EIP build that wrote the findings file, each None unless in its exact form."""
    try:
        p = Path(path)
        if not p.is_file() or p.stat().st_size > FINDINGS_CAP:
            return None, None
        doc = json.loads(p.read_bytes().decode("utf-8"), parse_constant=bc._pub._reject_constant)
    except (OSError, ValueError, RecursionError, UnicodeDecodeError, TypeError):
        return None, None
    eip = doc.get("eip") if isinstance(doc, dict) else None
    eip = eip if isinstance(eip, dict) else {}
    return _plain(eip.get("version"), VERSION), _plain(eip.get("commit"), COMMIT)


# The plugins whose findings come from a model (AIPluginNames in review-host/src/ReviewHost.Contracts/IAIReviewPlugin.cs).
AI_PLUGINS = frozenset({"aicodereview", "reasoningstub"})


def is_ai_finding(f):
    """True for a finding of an AI review plugin: its source plugin is one of AI_PLUGINS, or its rule id starts with `AI-`.
    These findings are left out on both sides: the model's reply differs from run to run, and only the released review
    receives the AI key, so comparing them would show differences that no check caused."""
    plugin = bc._field(f, "sourcePlugin", "SourcePlugin")
    if isinstance(plugin, str) and plugin.lower() in AI_PLUGINS:
        return True
    rule = bc._field(f, "Rule", "rule")
    return isinstance(rule, str) and rule.upper().startswith("AI-")


# The rule id of EIP's configuration notes (GateLogic.ConfigurationRule in review-host/src/ReviewHost.Core/GateLogic.cs).
CONFIG_RULE = "EIP-Config"


def is_config_note(f):
    """True for an EIP configuration note (rule id `EIP-Config`), such as a provider key that is not set. These notes are
    left out on both sides, as the baseline leaves them out: they describe the run's setup (only the released review
    receives the AI key), not the code."""
    return any(bc._field(f, a, b) == CONFIG_RULE for a, b in (("Rule", "rule"), ("Id", "id")))


def read_findings(path):
    """(records by fingerprint, not compared count, partial, None) for a readable file, or (None, 0, False, reason code).
    `read_stamp` reads the file's `eip` block: (version, commit), each None unless it has its exact form.

    A record holds only values in their exact forms: the fingerprint, the rule id (or None), the finding id (only to look up
    the catalogue), the severity (or None), the file (or None) and the line (or None). Suppressed findings are left out, as
    the report leaves them out, and so are AI review findings (`is_ai_finding`) and configuration notes (`is_config_note`). A finding without a valid version 2 fingerprint is counted as not compared.
    """
    p = Path(path) if path else None
    if p is None or not p.is_file():
        return None, 0, False, "missing"
    try:
        if p.stat().st_size > FINDINGS_CAP:
            return None, 0, False, "too-large"
        with p.open("rb") as handle:
            data = handle.read(FINDINGS_CAP + 1)
    except OSError:
        return None, 0, False, "missing"
    if len(data) > FINDINGS_CAP:
        return None, 0, False, "too-large"
    try:
        doc = json.loads(data.decode("utf-8"), parse_constant=bc._pub._reject_constant)
    except (ValueError, RecursionError, UnicodeDecodeError):
        return None, 0, False, "unreadable"
    findings = doc.get("findings") if isinstance(doc, dict) else None
    if not isinstance(findings, list):
        return None, 0, False, "unreadable"
    partial = len(findings) > FINDINGS_MAX
    records, not_compared = {}, 0
    for f in findings[:FINDINGS_MAX]:
        if not isinstance(f, dict):
            not_compared += 1
            continue
        if bc._field(f, "IsSuppressed", "isSuppressed") is True or is_ai_finding(f) or is_config_note(f):
            continue
        fp = bc._field(f, "fingerprintV2", "FingerprintV2")
        if not (isinstance(fp, str) and bc.FINGERPRINT.fullmatch(fp)):
            not_compared += 1
            continue
        if fp in records:
            continue
        records[fp] = _record(f, fp)
    return records, not_compared, partial, None


def _plain(value, pattern):
    return value if isinstance(value, str) and pattern.fullmatch(value) else None


def _record(f, fp):
    line = bc._field(f, "Line", "line")
    severity = bc._field(f, "severity", "Severity")
    return {
        "fingerprint": fp,
        "rule": _plain(bc._field(f, "Rule", "rule"), bc.RULE),
        "id": _plain(bc._field(f, "Id", "id"), bc.RULE),
        "severity": severity if severity in SEVERITY_WORDS else None,
        "file": _plain(bc._field(f, "File", "file"), bc.FILE_PATH),
        "line": line if type(line) is int and 1 <= line <= bc.LINE_MAX else None,
    }


# ---------------------------------------------------------------------------------------------------------------------
# Comparing and describing
# ---------------------------------------------------------------------------------------------------------------------

def describe(record, catalogue):
    """The record with the rule's title and documentation link from the catalogue, and the severity in words."""
    key = bc.explanation_key({"Id": record["id"], "Rule": record["rule"]}, catalogue)
    if key in catalogue["rules"]:
        entry = catalogue["rules"][key]
        title = entry["title"]
    else:
        entry = next((f for f in catalogue["families"] if f["name"] == key), catalogue["fallback"])
        title = entry["label"][:1].upper() + entry["label"][1:]
    return {
        "fingerprint": record["fingerprint"],
        "rule": record["rule"],
        "title": title,
        "doc": DOC_BASE + entry["doc"] if bc.DOC_PATH.fullmatch(entry["doc"]) else None,
        "severity": record["severity"],
        "severityWords": SEVERITY_WORDS.get(record["severity"], "severity not stated"),
        "file": record["file"],
        "line": record["line"],
    }


def _sort_key(item):
    order = {"Blocker": 0, "Major": 1, "Minor": 2, "Info": 3}
    return (order.get(item["severity"], 4), item["file"] or "", item["line"] or 0, item["rule"] or "", item["fingerprint"])


def compare(released_path, candidate_path, catalogue, released_reason=None, head_sha=None):
    """The JSON summary of the two files. `released_reason` is the reason code that the fetch mode wrote, if any;
    `head_sha` is the pull request's head commit from the trusted event."""
    version, commit = read_stamp(released_path) if released_reason not in REASONS else (None, None)
    summary = {"kind": KIND, "schemaVersion": SCHEMA_VERSION, "status": "compared", "reason": None, "side": None,
               "released": {"version": version, "commit": commit},
               "candidate": {"headSha": head_sha if isinstance(head_sha, str) and COMMIT.fullmatch(head_sha) else None},
               "counts": None, "partial": [], "onlyReleased": [], "onlyCandidate": [],
               "truncated": {"onlyReleased": False, "onlyCandidate": False}}
    sides = {}
    for side, path, given in (("released", released_path, released_reason), ("candidate", candidate_path, None)):
        if given in REASONS:
            summary.update(status="not-compared", reason=given, side=side)
            return summary
        records, not_compared, partial, reason = read_findings(path)
        if reason:
            summary.update(status="not-compared", reason=reason, side=side)
            return summary
        sides[side] = (records, not_compared)
        if partial:
            summary["partial"].append(side)
    released, candidate = sides["released"][0], sides["candidate"][0]
    only_released = sorted((describe(released[fp], catalogue) for fp in released.keys() - candidate.keys()), key=_sort_key)
    only_candidate = sorted((describe(candidate[fp], catalogue) for fp in candidate.keys() - released.keys()), key=_sort_key)
    summary["counts"] = {
        "released": len(released),
        "candidate": len(candidate),
        "both": len(released.keys() & candidate.keys()),
        "onlyReleased": len(only_released),
        "onlyCandidate": len(only_candidate),
        "notComparedReleased": sides["released"][1],
        "notComparedCandidate": sides["candidate"][1],
    }
    summary["onlyReleased"] = only_released[:JSON_LIST_MAX]
    summary["onlyCandidate"] = only_candidate[:JSON_LIST_MAX]
    summary["truncated"] = {"onlyReleased": len(only_released) > JSON_LIST_MAX, "onlyCandidate": len(only_candidate) > JSON_LIST_MAX}
    return summary


def _entry_line(item):
    rule = f"`{item['rule']}`" if item["rule"] else "a rule whose id could not be read"
    title = f"[{item['title']}]({item['doc']})" if item["doc"] else item["title"]
    if item["file"]:
        where = f"in `{item['file']}`" + (f" at line {item['line']}" if item["line"] else " (no line: the finding is about the whole file)")
    else:
        where = "no file (the finding is about the whole pull request)"
    return f"- {rule}: {title}. Severity: {item['severityWords']}. {where[:1].upper() + where[1:]}."


def side_names(summary):
    """Plain names of the two sides, with the release version and the commits when they are known."""
    rel = summary.get("released") or {}
    version, commit = rel.get("version"), rel.get("commit")
    released = "the released version" + (f" {version.split('+')[0]}" if version else "")
    if commit:
        released += f" (commit `{commit[:12]}`)"
    head = (summary.get("candidate") or {}).get("headSha")
    candidate = "this pull request's version" + (f" (head commit `{head[:12]}`)" if head else "")
    return released, candidate


def render_markdown(summary):
    released, candidate = side_names(summary)
    out = ["## EIP differential signal", ""]
    out.append(f"Compares the findings of {released}, run by `EIP review (released)`, with the findings of {candidate}, "
               "both reviewing this pull request with EIP's own policy (`.github/eip/policy.yml`, read from the base commit). "
               "Findings are matched by their version 2 fingerprint, the finding id that stays the same when lines move. AI "
               "review findings and EIP configuration notes are not compared: AI findings come from a model and change from "
               "run to run, and configuration notes describe each run's setup (only the released review gets the AI key). This is advisory: a difference never fails the run.")
    out.append("")
    out.append("> **Read the differences as \"since the release\", not \"caused by this pull request\".** This pull request's "
               "version is the default branch plus this pull request, so the differences include every change to the checks "
               "that the default branch holds and the release does not. A difference comes from this pull request only when "
               "it changes the check that reports the rule (its plugin under `review-host/src/`, or the policy defaults); the "
               "same difference on another open pull request points at the default branch.")
    out.append("")
    if summary["status"] != "compared":
        side = {"released": released, "candidate": candidate}.get(summary["side"], "one side")
        out.append(f"> **Not compared.** The findings of {side} are not available. {REASONS[summary['reason']]}")
        out += ["", f"How to read this: [The differential signal]({HOW_TO_READ}).", ""]
        return "\n".join(out)
    c = summary["counts"]
    out += [
        "| What | Number of findings |",
        "|------|-------------------:|",
        f"| Reported by {released} | {c['released']} |",
        f"| Reported by {candidate} | {c['candidate']} |",
        f"| Reported by both | {c['both']} |",
        f"| No longer reported since the release: the released version reports these, this pull request's version does not | {c['onlyReleased']} |",
        f"| New since the release: only this pull request's version reports these | {c['onlyCandidate']} |",
        f"| Not compared, because they carry no version 2 fingerprint (released, this pull request) | {c['notComparedReleased']}, {c['notComparedCandidate']} |",
        "",
    ]
    for side in summary["partial"]:
        out += [f"> The findings file of {SIDES[side]} holds more than {FINDINGS_MAX:,} findings; only the first {FINDINGS_MAX:,} were compared.", ""]
    sections = (
        ("onlyReleased", "No longer reported since the release",
         "The released version reports these findings and this pull request's version does not. Either the code they point "
         "at is fixed, or a check changed since the release misses them; check which before merging."),
        ("onlyCandidate", "New since the release",
         "Only this pull request's version reports these findings. Either a check added or sharpened since the release "
         "reports them, or a changed check reports something it should not."),
    )
    for key, heading, intro in sections:
        if not c[key]:
            continue
        out += [f"### {heading}", "", intro, ""]
        items = summary[key][:MARKDOWN_LIST_MAX]
        out += [_entry_line(item) for item in items]
        if c[key] > len(items):
            out.append(f"- And {c[key] - len(items)} more, not listed here (the JSON summary in the `eip-differential-summary` "
                       f"artefact lists up to {JSON_LIST_MAX}).")
        out.append("")
    if not c["onlyReleased"] and not c["onlyCandidate"]:
        out += ["Both versions report the same findings.", ""]
    out += [f"How to read this: [The differential signal]({HOW_TO_READ}).", ""]
    return "\n".join(out)


# ---------------------------------------------------------------------------------------------------------------------
# Fetching the released review's findings
# ---------------------------------------------------------------------------------------------------------------------

def _need(environ, name, pattern):
    value = environ.get(name, "")
    if not re.fullmatch(pattern, value):
        raise ConfigError(f"{name} is missing or malformed")
    return value


def fetch(gh, environ, out_path, sleep=time.sleep, clock=time.monotonic):
    """The bytes of the released review's findings.json written to `out_path`, and None; or a reason code (nothing written)."""
    repo = _need(environ, "GITHUB_REPOSITORY", r"[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}")
    pr_number = int(_need(environ, "EIP_PR_NUMBER", r"[1-9][0-9]{0,9}"))
    head_sha = _need(environ, "EIP_HEAD_SHA", r"[0-9a-f]{40}")
    default_branch = _need(environ, "EIP_DEFAULT_BRANCH", r"[A-Za-z0-9._/-]{1,200}")
    base_ref = _need(environ, "EIP_BASE_REF", r"[A-Za-z0-9._/-]{1,200}")
    workflow = environ.get("EIP_REVIEW_WORKFLOW") or DEFAULT_REVIEW_WORKFLOW
    if not bc.REVIEW_WORKFLOW.fullmatch(workflow):
        raise ConfigError("EIP_REVIEW_WORKFLOW is malformed")
    artefact = environ.get("EIP_ARTEFACT") or DEFAULT_ARTEFACT
    if not ARTEFACT.fullmatch(artefact):
        raise ConfigError("EIP_ARTEFACT is malformed")
    wait = min(int(_need(environ, "EIP_WAIT_SECONDS", r"[0-9]{1,4}")) if environ.get("EIP_WAIT_SECONDS") else 1200, WAIT_MAX)
    poll = max(int(_need(environ, "EIP_POLL_SECONDS", r"[0-9]{1,3}")) if environ.get("EIP_POLL_SECONDS") else 30, 1)
    if base_ref != default_branch:
        return "base-not-default"
    deadline = clock() + wait
    work_dir = Path(out_path).parent
    work_dir.mkdir(parents=True, exist_ok=True)
    default_blob, no_artefact, api_failed = None, 0, 0
    while True:
        try:
            if default_blob is None:
                default_sha = bc.default_branch_sha(gh, repo, default_branch)
                default_blob = bc.check_review_workflow_unchanged(gh, repo, workflow, head_sha, default_sha)
            data = bc.fetch_findings(gh, repo, artefact, head_sha, str(work_dir), workflow, pr_number, default_branch, default_blob)
            Path(out_path).write_bytes(data)
            return None
        except bc.Rejected as err:
            api_failed = 0
            code = err.code
            if code == "no-artefact":
                no_artefact += 1
                if no_artefact > NO_ARTEFACT_RETRIES:
                    return code
            elif code != "no-review-run":
                return code if code in REASONS else "bad-artefact"
        except (RuntimeError, ValueError, OSError):
            code = "api-failed"
            api_failed += 1
            if api_failed >= API_FAILED_RETRIES:
                return code
        if clock() + poll > deadline:
            return code
        sleep(poll)


# ---------------------------------------------------------------------------------------------------------------------
# Command line
# ---------------------------------------------------------------------------------------------------------------------

def main(argv=None, environ=None, gh=None):
    environ = os.environ if environ is None else environ
    parser = argparse.ArgumentParser(description="EIP differential signal")
    sub = parser.add_subparsers(dest="mode", required=True)
    f = sub.add_parser("fetch")
    f.add_argument("--out", required=True)
    f.add_argument("--status", required=True)
    c = sub.add_parser("compare")
    c.add_argument("--released", required=True)
    c.add_argument("--candidate", required=True)
    c.add_argument("--released-status", default="")
    c.add_argument("--markdown", required=True)
    c.add_argument("--json", required=True)
    c.add_argument("--head-sha", default="")
    args = parser.parse_args(argv)
    try:
        if args.mode == "fetch":
            reason = fetch(gh or bc.Gh(), environ, args.out)
            Path(args.status).write_text((reason or "found") + "\n", encoding="utf-8")
            print("released findings: " + (reason or "found"))
            return 0
        reason = None
        if args.released_status:
            try:
                text = Path(args.released_status).read_text(encoding="utf-8")[:64].strip()
            except OSError:
                text = ""
            reason = text if text in REASONS else None
        summary = compare(args.released, args.candidate, bc.load_catalogue(), reason, args.head_sha)
        Path(args.json).write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
        Path(args.markdown).write_text(render_markdown(summary), encoding="utf-8")
        if summary["status"] == "compared":
            counts = summary["counts"]
            print(f"::notice title=EIP differential signal::Since the release: {counts['onlyReleased']} no longer reported, "
                  f"{counts['onlyCandidate']} new, {counts['both']} reported by both.")
        else:
            print(f"::notice title=EIP differential signal::Not compared: {SHORT_REASONS[summary['reason']]}.")
        return 0
    except (ConfigError, bc.ConfigError, OSError) as err:
        print(f"::error title=EIP differential signal::{err}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
