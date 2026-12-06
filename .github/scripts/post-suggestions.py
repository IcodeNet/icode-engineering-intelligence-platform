#!/usr/bin/env python3
"""Post the fixes in findings.json as suggestion comments in one pull request review.

The Review Host puts a machine-applicable fix on a finding only for a line that the pull request adds (see
FindingFix). This script turns each fix into a review comment with a suggestion block. It is opt-in twice: the
workflow input `suggestions` starts the step, and the policy key `review.suggestions.enabled`, which the host records
in findings.json as `suggestions.enabled`, must be true as well.

It posts nothing, and exits 0 with a notice, when:
  - findings.json is missing or unreadable;
  - the pull request comes from a fork (head repository is not this repository) or the head repository is unknown;
  - the policy does not enable suggestions, or was not read from the base commit (a pull request must not switch the
    feature on for itself through its own copy of the policy);
  - findings.json describes another head commit than the one the workflow runs for;
  - a comment for the same head commit and fix is already on the pull request (re-runs are idempotent);
  - the token cannot write pull requests, or GitHub refuses the comments.

A fix is never posted for a secret finding (SecretScan or an ingested secret-scanner result), for a line that one flags, or for a suppressed finding.
At most EIP_MAX_SUGGESTIONS (default and upper limit 20) suggestions are posted in one review.

Environment:
  GH_TOKEN             token that can write pull requests (gh reads it)
  GITHUB_REPOSITORY    <owner>/<repo> of the repository the pull request targets
  EIP_HEAD_REPO        <owner>/<repo> of the pull request head
  EIP_PR_NUMBER        pull request number
  EIP_HEAD_SHA         head commit of the pull request, as the event reports it
  EIP_FINDINGS_PATH    findings.json (default: findings.json)
  EIP_MAX_SUGGESTIONS  cap on suggestions per review, 1 to 20 (default 20)
"""

import hashlib
import importlib.util
import json
import os
import re
import subprocess
import sys

DEFAULT_MAX = 20
MAX_FIX_LINES = 10
MAX_FIX_LENGTH = 4000
MAX_TEXT = 300
SECRET_RULE = "SecretScan"
REVIEW_MARKER = "<!-- eip-suggestions:{sha} -->"
COMMENT_MARKER = "<!-- eip-suggestion:{sha}:{key} -->"
MARKER_PATTERN = re.compile(r"<!-- eip-suggestion:([0-9a-fA-F]+):([0-9a-f]{16}) -->")


def _load_escaper():
    # eip_markdown.py (beside this script) holds md_escape, the twin of MarkdownText.Escape; load it by path so the script runs from any directory.
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "eip_markdown.py")
    spec = importlib.util.spec_from_file_location("eip_markdown", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.md_escape


md_escape = _load_escaper()


def notice(message):
    print(f"::notice title=EIP suggestions::{message}")


def suggestion_block(text):
    """A suggestion block whose fence is longer than any run of backticks in the text, so the text cannot close it.

    The host drops the trailing carriage return of every line it reads and findings.json does not record the file's line
    ending, so the block always uses line feeds; applying a suggestion to a line of a CRLF file can turn that line to LF.
    An empty text is an empty block, which deletes the lines.
    """
    text = text.replace("\r", "")
    return suggestion_block_lines([] if text == "" else text.split("\n"))


def suggestion_block_lines(lines):
    """A suggestion block of the given lines: no line deletes the lines, one empty line replaces them with a blank line."""
    lines = [line.replace("\r", "") for line in lines]
    longest = max((len(run) for line in lines for run in re.findall(r"`+", line)), default=0)
    fence = "`" * max(3, longest + 1)
    if not lines:
        return f"{fence}suggestion\n{fence}"
    return f"{fence}suggestion\n" + "\n".join(lines) + f"\n{fence}"


def safe_path(path):
    return (
        isinstance(path, str)
        and path != ""
        and not path.startswith("/")
        and "\\" not in path
        and ".." not in path.split("/")
        and not any(ord(c) < 32 for c in path)
    )


def normalise(path):
    return path.strip().replace("\\", "/") if isinstance(path, str) else ""


def is_secret_finding(finding):
    """The secret scan, or an ingested secret-scanner result (`secret: true` in findings.json, schema 1.6)."""
    return finding.get("Rule") == SECRET_RULE or finding.get("sourcePlugin") == SECRET_RULE or finding.get("secret") is True


def within_caps(start, end, text):
    """True when lines start to end and the replacement text fit one suggestion: at most MAX_FIX_LINES lines replaced,
    at most MAX_FIX_LINES lines of text and at most MAX_FIX_LENGTH characters."""
    return 1 <= start <= end and end - start < MAX_FIX_LINES and len(text) <= MAX_FIX_LENGTH and text.count("\n") + 1 <= MAX_FIX_LINES


def overlaps(taken, key, start, end):
    """True when lines start to end of the file `key` (normalised, lower case) overlap a range in `taken` ((key, start, end) tuples)."""
    return any(t_file == key and not (end < t_start or start > t_end) for t_file, t_start, t_end in taken)


def read_fix(finding):
    """The fix of a finding as (file, start, end, text, description), or None when it is missing or malformed."""
    fix = finding.get("fix")
    file = finding.get("File")
    if not isinstance(fix, dict) or not safe_path(file):
        return None
    start, end, text = fix.get("startLine"), fix.get("endLine"), fix.get("replacementText")
    if not (isinstance(start, int) and isinstance(end, int) and not isinstance(start, bool) and not isinstance(end, bool)):
        return None
    if not isinstance(text, str) or not within_caps(start, end, text):
        return None
    description = fix.get("description")
    return file, start, end, text, description if isinstance(description, str) else ""


def secret_guard(findings):
    """Lines (and whole files, for a finding without a line) that a SecretScan finding flags, suppressed findings included."""
    lines, files = set(), set()
    for f in findings:
        if not isinstance(f, dict) or not is_secret_finding(f):
            continue
        file = normalise(f.get("File")).lower()
        line = f.get("Line")
        if isinstance(line, int) and not isinstance(line, bool) and line > 0:
            lines.add((file, line))
        else:
            files.add(file)
    return lines, files


def select_fixes(doc, cap):
    """Fixes to post, in findings order: not suppressed, not secret related, valid, not overlapping an earlier one."""
    findings = [f for f in doc.get("findings", []) if isinstance(f, dict)]
    secret_lines, secret_files = secret_guard(findings)
    changed = doc.get("changedFiles")
    changed = {normalise(c) for c in changed} if isinstance(changed, list) else None
    picked, taken = [], []
    for f in findings:
        if f.get("fix") is None or f.get("IsSuppressed") is True or is_secret_finding(f):
            continue
        fix = read_fix(f)
        if fix is None:
            continue
        file, start, end, text, description = fix
        key = normalise(file).lower()
        if key in secret_files or any((key, n) in secret_lines for n in range(start, end + 1)):
            continue
        if changed is not None and normalise(file) not in changed:
            continue
        if overlaps(taken, key, start, end):
            continue
        taken.append((key, start, end))
        picked.append({
            "file": file, "start": start, "end": end, "text": text, "description": description,
            "rule": str(f.get("Rule", "")), "severity": str(f.get("severity", "")), "message": str(f.get("Message", "")),
        })
    return picked[:cap], max(0, len(picked) - cap)


def fix_key(fix):
    raw = json.dumps([fix["file"], fix["start"], fix["end"], fix["text"], fix["rule"]], ensure_ascii=True)
    return hashlib.sha256(raw.encode("utf-8")).hexdigest()[:16]


def comment_body(sha, fix):
    header = f"**EIP**: {md_escape(fix['rule'])}"
    if fix["severity"]:
        header += f" ({md_escape(fix['severity'])})"
    parts = [COMMENT_MARKER.format(sha=sha, key=fix_key(fix)), header + " " + md_escape(fix["message"][:MAX_TEXT])]
    description = fix["description"][:MAX_TEXT]
    if description and description != fix["message"][:MAX_TEXT]:
        parts.append(md_escape(description))
    parts.append(suggestion_block(fix["text"]))
    return "\n\n".join(parts)


def review_comment(sha, fix, body=None):
    """A review comment on lines start to end of the head side; `body` defaults to the comment of a deterministic fix."""
    comment = {"path": fix["file"], "line": fix["end"], "side": "RIGHT", "body": comment_body(sha, fix) if body is None else body}
    if fix["start"] < fix["end"]:
        comment["start_line"] = fix["start"]
        comment["start_side"] = "RIGHT"
    return comment


def gh(args, payload=None):
    try:
        done = subprocess.run(["gh", *args], input=payload, capture_output=True, text=True, timeout=90)
    except (OSError, subprocess.SubprocessError) as error:
        return 127, "", str(error)
    return done.returncode, done.stdout, done.stderr


BOT_LOGIN = "github-actions[bot]"


def bot_logins():
    """Logins whose comments count as this script's own: the Actions bot, and the token's user when `gh api user` can tell."""
    logins = {BOT_LOGIN}
    code, out, _ = gh(["api", "user", "--jq", ".login"])
    if code == 0 and out.strip():
        logins.add(out.strip().lower())
    return logins


def own_suggestion_comments(comments, authors):
    """The review comments (objects as the pull request comments API lists them) that one of `authors` wrote, with a string body."""
    own = []
    for comment in comments if isinstance(comments, list) else []:
        if not isinstance(comment, dict) or not isinstance(comment.get("body"), str):
            continue
        user = comment.get("user")
        login = user.get("login") if isinstance(user, dict) else None
        if isinstance(login, str) and login.lower() in authors:
            own.append(comment)
    return own


def comment_marker(body):
    """The marker (head sha, key) on the first line of a comment body, or None. Only the first line counts, because the
    rest of the comment holds the suggested text, which can contain anything."""
    match = MARKER_PATTERN.fullmatch(body.split("\n", 1)[0].strip()) if isinstance(body, str) else None
    return (match.group(1).lower(), match.group(2)) if match else None


def markers_in_comments(comments, authors):
    """Markers (head sha, key) of EIP suggestion comments written by one of `authors`; a marker in anyone else's comment is ignored."""
    return {m for m in (comment_marker(c["body"]) for c in own_suggestion_comments(comments, authors)) if m}


def existing_markers(repo, number):
    """Markers (head sha, key) of EIP suggestion comments that the bot authored on the pull request, or None when they cannot be listed.

    A marker in a comment by anyone else is ignored, so another user cannot suppress a suggestion by pasting its marker.
    """
    authors = bot_logins()
    jq = "[.[] | {user: {login: (.user.login // \"\")}, body: (.body // \"\")}]"
    code, out, err = gh(["api", f"repos/{repo}/pulls/{number}/comments", "--paginate", "--jq", jq])
    if code != 0:
        return None, err
    markers, decoder, position, text = set(), json.JSONDecoder(), 0, out
    while position < len(text):
        while position < len(text) and text[position].isspace():
            position += 1
        if position >= len(text):
            break
        try:
            value, position = decoder.raw_decode(text, position)
        except ValueError:
            return None, "the comment list is not JSON"
        if isinstance(value, list):
            markers.update(markers_in_comments(value, authors))
    return markers, ""


def main():
    repo = os.environ.get("GITHUB_REPOSITORY", "")
    head_repo = os.environ.get("EIP_HEAD_REPO", "")
    number = os.environ.get("EIP_PR_NUMBER", "")
    event_sha = os.environ.get("EIP_HEAD_SHA", "").strip().lower()
    path = os.environ.get("EIP_FINDINGS_PATH", "findings.json")
    try:
        cap = max(1, min(DEFAULT_MAX, int(os.environ.get("EIP_MAX_SUGGESTIONS", DEFAULT_MAX))))
    except ValueError:
        cap = DEFAULT_MAX

    if not re.fullmatch(r"[A-Za-z0-9._-]+/[A-Za-z0-9._-]+", repo) or not number.isdigit() or not re.fullmatch(r"[0-9a-f]{40}", event_sha):
        notice("GITHUB_REPOSITORY, EIP_PR_NUMBER or EIP_HEAD_SHA is missing or malformed; no suggestions posted.")
        return 0
    if head_repo.lower() != repo.lower():
        notice("The pull request does not come from this repository (a fork, or an unknown head repository); no suggestions posted.")
        return 0
    try:
        with open(path, encoding="utf-8") as handle:
            doc = json.load(handle)
    except (OSError, ValueError):
        notice(f"{path} is missing or not JSON; no suggestions posted.")
        return 0
    if not isinstance(doc, dict):
        notice(f"{path} is not a findings document; no suggestions posted.")
        return 0

    enabled = doc.get("suggestions")
    if not (isinstance(enabled, dict) and enabled.get("enabled") is True):
        notice("review.suggestions.enabled is not true in the effective policy; no suggestions posted.")
        return 0
    policy = doc.get("policy")
    if not (isinstance(policy, dict) and policy.get("source") == "base"):
        notice("The policy was not read from the base commit, so it cannot switch suggestions on; no suggestions posted.")
        return 0
    sha = str(doc.get("headSha", "")).strip().lower()
    if sha != event_sha:
        notice("findings.json was written for another head commit; no suggestions posted.")
        return 0

    fixes, over_cap = select_fixes(doc, cap)
    if not fixes:
        notice("No finding carries a fix that can be posted.")
        return 0

    markers, problem = existing_markers(repo, number)
    if markers is None:
        notice(f"The existing review comments could not be read ({problem.strip()[:200]}); no suggestions posted, so none are posted twice.")
        return 0
    fresh = [fix for fix in fixes if (sha, fix_key(fix)) not in markers]
    if not fresh:
        notice("The suggestions for this commit are already on the pull request.")
        return 0

    body = REVIEW_MARKER.format(sha=sha) + f"\n\nEIP suggests {len(fresh)} fix{'' if len(fresh) == 1 else 'es'} for added lines. Review each one before you commit it."
    if over_cap:
        body += f"\n\n{over_cap} more fix{'' if over_cap == 1 else 'es'} not shown (at most {cap} per review); see `findings.json`."
    review = {"commit_id": sha, "event": "COMMENT", "body": body, "comments": [review_comment(sha, fix) for fix in fresh]}
    code, _, err = gh(["api", "--method", "POST", f"repos/{repo}/pulls/{number}/reviews", "--input", "-"], json.dumps(review))
    if code == 0:
        notice(f"Posted {len(fresh)} suggestion{'' if len(fresh) == 1 else 's'} in one review.")
        return 0
    if "403" in err or "Resource not accessible" in err:
        notice("The token cannot write pull requests (a read-only token, as for Dependabot or a restricted caller); no suggestions posted.")
        return 0
    if "422" not in err:
        notice(f"GitHub refused the review ({err.strip()[:200]}); no suggestions posted.")
        return 0

    # One comment on a line outside the diff makes GitHub refuse the whole review; post the comments one by one instead.
    posted = 0
    for fix in fresh:
        single = review_comment(sha, fix)
        single["commit_id"] = sha
        code, _, _ = gh(["api", "--method", "POST", f"repos/{repo}/pulls/{number}/comments", "--input", "-"], json.dumps(single))
        posted += 1 if code == 0 else 0
    notice(f"GitHub refused the batch; posted {posted} of {len(fresh)} suggestions one by one.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
