#!/usr/bin/env python3
"""Turn the accepted patches of fix-proposals.json into one pull request review of suggestion comments, as a file.

Step 3b of the AI autofix design (docs/design/ai-autofix.md). The script reads files and writes one file. It calls no API
and runs nothing; posting the review is the job of the command workflow (step 3c).

Usage:
  render-fix-suggestions.py --proposals fix-proposals.json --findings findings.json --pr-files files.json
                            --head-sha <sha> --output review-payload.json
                            [--existing-comments comments.json] [--bot-login <login>]... [--max-suggestions N]

Inputs:
  --proposals          fix-proposals.json from `ReviewHost --fix`. Untrusted: it holds model output. It is refused as a
                       whole when it is over 2 MB, not JSON, does not match schemas/fix-proposals.schema.json, is not of
                       schema major 1, is not a completed proposal run or names another head commit.
  --findings           findings.json of the same review run: the secret guard, the deterministic fixes and the rule of
                       each finding come from it, and an entry whose finding id it does not hold is ignored. The script
                       trusts it as the review run's own file: the command workflow (step 3c) must download it by
                       artefact id and check its SHA-256 and run before it passes it here.
  --pr-files           the pull request's file list at the head commit, as `gh api repos/<owner>/<repo>/pulls/<n>/files
                       --paginate --slurp` returns it (one array, or an array of pages): filename, status and patch.
  --existing-comments  optional: the pull request's review comments, as `pulls/<n>/comments` returns them. Only comments
                       by a bot login count (default github-actions[bot]; --bot-login adds one).
  --head-sha           the pull request's head commit; fix-proposals.json and findings.json must name it.
  --max-suggestions    suggestions per review, 1 to 20 (default 20).

A patch fits a suggestion when it changes one file in one hunk, its changed lines form one contiguous block that replaces
at least one line, every replaced line is a line the pull request adds (with the same text as in the pull request's
diff), and it stays within 10 lines and 4,000 characters. The checks of post-suggestions.py apply as they are imported
from it: the secret guard, overlap with an earlier suggestion (a deterministic fix of findings.json, an existing EIP
suggestion on the pull request or an earlier patch), the marker per head commit and fix, and the caps. Every accepted
patch that is not turned into a suggestion is listed with a reason code and its plain-English label. The text around a
suggestion comes from a fixed template; the only model text in the output is the patched lines inside the block.

Output (--output): {"kind", "headSha", "review": {commit_id, event, body, comments}, "suggested": [...], "skipped": [...]}.
`review` is the request body for POST repos/<owner>/<repo>/pulls/<n>/reviews.

Exit codes: 0 the file is written; 1 an input is refused (nothing is written); 2 a usage error.
"""

import argparse
import importlib.util
import json
import os
import re
import sys
import unicodedata
from pathlib import Path

HERE = Path(__file__).resolve().parent
SCHEMA_PATH = HERE.parent.parent / "schemas" / "fix-proposals.schema.json"
PROPOSALS_CAP = 2 * 1024 * 1024
FINDINGS_CAP = 32 * 1024 * 1024
PR_FILES_CAP = 32 * 1024 * 1024
COMMENTS_CAP = 32 * 1024 * 1024
MAX_ENTRIES = 200
MAX_PATCH = 64 * 1024
MAX_LISTED = 50
KIND = "eip-fix-suggestions"
HUNK_HEADER = re.compile(r"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")
# Control characters other than tab, and the characters some languages read as line terminators (as FixProposal refuses them).
UNSAFE = re.compile(r"[\x00-\x08\x0b-\x1f\x7f-\x9f\u2028\u2029\u115f\u1160\u3164\uffa0]")
SECRET_MARGIN = 1


def unsafe(text):
    """True when the text holds a control or line-terminator character of UNSAFE, or an invisible format character
    (Unicode category Cf: bidirectional overrides, zero-width characters, the byte order mark, the soft hyphen), as
    FixProposal refuses them."""
    return bool(UNSAFE.search(text)) or any(unicodedata.category(c) == "Cf" for c in text)


def _load(name, filename):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


post = _load("post_suggestions", "post-suggestions.py")
command = _load("eip_baseline_command", "eip-baseline-command.py")

# Reason codes of a patch that is not turned into a suggestion, each with the label people read.
REASONS = {
    "not-a-suggestion": "The patch does not fit a suggestion: a suggestion replaces one block of lines that the pull request adds.",
    "secret-line": "A secret finding flags a line or file this patch touches, or a line next to it, so EIP never suggests it.",
    "overlaps": "Another suggestion already covers some of these lines.",
    "already-posted": "The same suggestion is already on the pull request for this commit.",
    "over-cap": "One review holds at most 20 suggestions (fewer when a lower limit is set), and this one did not fit.",
    "invalid-entry": "The entry in fix-proposals.json is malformed, so EIP ignored it.",
}


class Refused(Exception):
    """An input that cannot be used at all; nothing is written."""


def read_json(path, cap, what):
    try:
        with open(path, "rb") as handle:
            data = handle.read(cap + 1)
    except OSError:
        raise Refused(f"{what} cannot be read")
    if len(data) > cap:
        raise Refused(f"{what} is larger than {cap} bytes")
    try:
        return json.loads(data.decode("utf-8"), parse_constant=_reject_constant)
    except (ValueError, RecursionError, UnicodeDecodeError):
        raise Refused(f"{what} is not JSON")


def _reject_constant(name):
    raise ValueError(f"{name} is not JSON")


def _type_ok(value, name):
    return {
        "string": lambda v: isinstance(v, str),
        "integer": lambda v: isinstance(v, int) and not isinstance(v, bool),
        "number": lambda v: isinstance(v, (int, float)) and not isinstance(v, bool),
        "boolean": lambda v: isinstance(v, bool),
        "object": lambda v: isinstance(v, dict),
        "array": lambda v: isinstance(v, list),
        "null": lambda v: v is None,
    }[name](value)


def schema_errors(value, schema, root, where="$"):
    """The first mismatch of `value` against `schema` (the keywords the published schemas use: $ref to $defs, type,
    required, properties, items), or None."""
    ref = schema.get("$ref")
    if ref:
        if not ref.startswith("#/$defs/"):
            return f"{where}: unsupported $ref"
        schema = {**root["$defs"][ref[len("#/$defs/"):]], **{k: v for k, v in schema.items() if k != "$ref"}}
    types = schema.get("type")
    if types is not None:
        types = types if isinstance(types, list) else [types]
        if not any(_type_ok(value, t) for t in types):
            return f"{where}: expected {' or '.join(types)}"
    if isinstance(value, dict):
        for key in schema.get("required", []):
            if key not in value:
                return f"{where}: {key} is missing"
        for key, sub in schema.get("properties", {}).items():
            if key in value:
                problem = schema_errors(value[key], sub, root, f"{where}.{key}")
                if problem:
                    return problem
    if isinstance(value, list) and "items" in schema:
        for index, item in enumerate(value):
            problem = schema_errors(item, schema["items"], root, f"{where}[{index}]")
            if problem:
                return problem
    return None


def load_proposals(path, head_sha):
    doc = read_json(path, PROPOSALS_CAP, "fix-proposals.json")
    schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
    problem = schema_errors(doc, schema, schema)
    if problem:
        raise Refused(f"fix-proposals.json does not match its schema ({problem})")
    if doc["SchemaVersion"].split(".")[0] != "1":
        raise Refused("fix-proposals.json is not of schema major 1")
    if doc["Mode"] != "proposal" or doc["Status"] != "completed":
        raise Refused("fix-proposals.json is not a completed proposal run")
    if str(doc.get("HeadSha") or "").lower() != head_sha:
        raise Refused("fix-proposals.json was written for another head commit")
    if len(doc["Findings"]) > MAX_ENTRIES:
        raise Refused(f"fix-proposals.json has more than {MAX_ENTRIES} entries")
    return doc


def load_findings(path, head_sha):
    doc = read_json(path, FINDINGS_CAP, "findings.json")
    if not isinstance(doc, dict) or not isinstance(doc.get("findings"), list):
        raise Refused("findings.json is not a findings document")
    if str(doc.get("headSha", "")).strip().lower() != head_sha:
        raise Refused("findings.json was written for another head commit")
    return doc


def split_lines(text):
    """Lines of a patch with the line break removed, CRLF read as LF (as FixPromptBuilder.SplitLines does)."""
    lines = text.replace("\r\n", "\n").split("\n")
    if lines and lines[-1] == "":
        lines.pop()
    return lines


def added_lines(pr_files):
    """{path: {line number on the head side: text}} for every line the pull request adds, from the `patch` of each file."""
    pages = pr_files if isinstance(pr_files, list) else []
    entries = [e for page in pages for e in (page if isinstance(page, list) else [page])]
    added = {}
    for entry in entries:
        if not isinstance(entry, dict) or entry.get("status") not in ("added", "modified", "changed", "renamed", "copied"):
            continue
        name, patch = entry.get("filename"), entry.get("patch")
        if not post.safe_path(name) or not isinstance(patch, str):
            continue
        lines, new = {}, None
        for line in split_lines(patch):
            header = HUNK_HEADER.match(line)
            if header:
                new = int(header.group(3))
            elif new is None or line.startswith("\\"):
                continue
            elif line.startswith("+"):
                lines[new] = line[1:].rstrip("\r")
                new += 1
            elif not line.startswith("-"):
                new += 1
        added[name] = lines
    return added


def parse_patch(patch):
    """The patch as (path, old start, [(kind, text, no_newline)]) when it is one file with one hunk, or (None, detail)."""
    lines = split_lines(patch)
    if any(line.startswith(("old mode ", "new mode ", "new file mode ", "deleted file mode ", "rename ", "copy ",
                            "similarity index ", "GIT binary patch", "Binary files ")) for line in lines):
        return None, "it is not a plain edit of one text file"
    i = 0
    while i < len(lines) and (lines[i] == "" or lines[i].startswith(("diff --git ", "index "))):
        i += 1
    if i + 1 >= len(lines) or not lines[i].startswith("--- ") or not lines[i + 1].startswith("+++ "):
        return None, "it is not a unified diff"
    old, new = lines[i][4:].split("\t")[0].strip(), lines[i + 1][4:].split("\t")[0].strip()
    old, new = old[2:] if old.startswith("a/") else old, new[2:] if new.startswith("b/") else new
    if old != new:
        return None, "it renames, adds or deletes a file"
    i += 2
    if i >= len(lines):
        return None, "it has no hunk"
    header = HUNK_HEADER.match(lines[i])
    if not header:
        return None, "its hunk header is malformed"
    old_start, old_count = int(header.group(1)), int(header.group(2) or 1)
    new_count = int(header.group(4) or 1)
    i += 1
    body, seen_old, seen_new = [], 0, 0
    while i < len(lines) and (seen_old < old_count or seen_new < new_count):
        text = lines[i]
        kind = text[0] if text else " "
        if kind not in " -+":
            return None, "its hunk line counts do not match the header"
        body.append([kind, text[1:], False])
        seen_old += kind != "+"
        seen_new += kind != "-"
        i += 1
        if i < len(lines) and lines[i].startswith("\\"):
            body[-1][2] = True
            i += 1
    if seen_old != old_count or seen_new != new_count:
        return None, "its hunk line counts do not match the header"
    rest = [line for line in lines[i:] if line != ""]
    if rest:
        return None, "it changes more than one block or more than one file"
    return (new, old_start, body), None


def fit(entry, added):
    """The suggestion of an accepted entry as (path, start, end, text), or (None, reason, detail)."""
    parsed, detail = parse_patch(entry["Patch"])
    if parsed is None:
        return None, "not-a-suggestion", detail
    path, old_start, body = parsed
    if path != entry["File"]:
        return None, "invalid-entry", "the patch names another file than the entry"
    changed = [n for n, (kind, _, _) in enumerate(body) if kind != " "]
    if not changed:
        return None, "not-a-suggestion", "the patch changes nothing"
    first, last = changed[0], changed[-1]
    if any(kind == " " for kind, _, _ in body[first:last + 1]):
        return None, "not-a-suggestion", "the patch changes two separate blocks of lines"
    start = old_start + sum(1 for kind, _, _ in body[:first] if kind != "+")
    removed = [text for kind, text, _ in body[first:last + 1] if kind == "-"]
    replacement = [text for kind, text, _ in body[first:last + 1] if kind == "+"]
    if not removed:
        return None, "not-a-suggestion", "the patch only inserts lines and replaces none"
    end = start + len(removed) - 1
    removed_marks = [mark for kind, _, mark in body[first:last + 1] if kind == "-"]
    added_marks = [mark for kind, _, mark in body[first:last + 1] if kind == "+"]
    if (any(removed_marks) or any(added_marks)) and not (removed_marks[-1] and added_marks and added_marks[-1]):
        # A suggestion replaces whole lines and keeps the file's last line break as it is.
        return None, "not-a-suggestion", "the patch changes whether the file ends with a line break"
    in_pr = added.get(path)
    if not in_pr:
        return None, "not-a-suggestion", "the pull request's diff adds no line to this file"
    for offset, text in enumerate(removed):
        line = start + offset
        if line not in in_pr:
            return None, "not-a-suggestion", f"line {line} is not a line the pull request adds"
        if in_pr[line] != text:
            return None, "not-a-suggestion", f"line {line} differs from the pull request's head"
    if any(unsafe(text) for text in replacement):
        return None, "invalid-entry", "a patched line holds a control, line-terminator or invisible character"
    if not post.within_caps(start, end, "\n".join(replacement)):
        return None, "not-a-suggestion", f"a suggestion holds at most {post.MAX_FIX_LINES} lines and {post.MAX_FIX_LENGTH} characters"
    # The lines, not their joined text: no line deletes the replaced lines, one empty line leaves a blank line.
    return (path, start, end, replacement), None, None


def rule_label(finding, rule, catalogue):
    """`rule`: title, with a link to where the rule is described (from the rule catalogue of /eip explain)."""
    probe = dict(finding) if isinstance(finding, dict) else {}
    if rule and "Rule" not in probe:
        probe["Rule"] = rule
    key = command.explanation_key(probe, catalogue)
    entry = catalogue["rules"].get(key) or next((f for f in catalogue["families"] if f["name"] == key), catalogue["fallback"])
    title = entry.get("title") or entry.get("label")
    link = f"[{title}]({command.DOC_BASE}{entry['doc']})"
    return f"`{rule}`: {link}" if rule else link


def finding_text(fid, rule, finding, catalogue):
    shown = fid if command.FINGERPRINT.fullmatch(fid or "") else "(malformed id)"
    return f"finding `{shown}` ({rule_label(finding, rule, catalogue)})"


def comment_body(sha, key, fid, rule, finding, catalogue, lines):
    return "\n\n".join([
        post.COMMENT_MARKER.format(sha=sha, key=key),
        f"**EIP AI fix** for {finding_text(fid, rule, finding, catalogue)}.",
        "An AI model proposed this change and EIP checked it. It is advisory: read it before you commit it.",
        post.suggestion_block_lines(lines),
    ])


def render(proposals, findings_doc, added, comments, authors, sha, cap, catalogue):
    findings = [f for f in findings_doc["findings"] if isinstance(f, dict)]
    by_id = {}
    for f in findings:
        fp = f.get("fingerprintV2", f.get("FingerprintV2"))
        if isinstance(fp, str):
            by_id.setdefault(fp, f)
    secret_lines, secret_files = post.secret_guard(findings)

    taken = [(post.normalise(f["file"]).lower(), f["start"], f["end"]) for f in post.select_fixes(findings_doc, post.DEFAULT_MAX)[0]]
    for c in post.own_suggestion_comments(comments, authors):
        if not post.comment_marker(c["body"]) or not post.safe_path(c.get("path")):
            continue
        line, start = c.get("line"), c.get("start_line")
        if isinstance(line, int) and not isinstance(line, bool):
            first = start if isinstance(start, int) and not isinstance(start, bool) and start <= line else line
            taken.append((post.normalise(c["path"]).lower(), first, line))
    markers = post.markers_in_comments(comments, authors)

    picked, skipped = [], []

    def skip(entry, reason, detail=None):
        # Only a well-formed id and rule are repeated; anything else in a malformed entry stays out of the output.
        fid, rule = entry.get("FindingId"), entry.get("Rule")
        # The rule shown comes from findings.json when the run has the finding, as for the posted comments.
        known = by_id.get(fid) if isinstance(fid, str) else None
        if known is not None and isinstance(known.get("Rule"), str):
            rule = known["Rule"]
        skipped.append({"findingId": fid if command.FINGERPRINT.fullmatch(fid or "") else None,
                        "rule": rule if isinstance(rule, str) and command.RULE.fullmatch(rule) else None,
                        "reason": reason, "label": REASONS[reason], "detail": detail})

    for entry in proposals["Findings"]:
        if entry["Status"] != "accepted":
            continue
        fid, rule, path = entry["FindingId"], entry.get("Rule"), entry.get("File")
        if not command.FINGERPRINT.fullmatch(fid):
            skip(entry, "invalid-entry", "the finding's id is not in the expected format (32 lower-case hexadecimal characters, its v2 fingerprint)")
            continue
        if rule is not None and not command.RULE.fullmatch(rule):
            skip(entry, "invalid-entry", "the rule is not a plain rule name")
            continue
        if not post.safe_path(path) or len(path) > 300:
            skip(entry, "invalid-entry", "the path is not a plain relative path inside the repository")
            continue
        if not isinstance(entry.get("Patch"), str) or len(entry["Patch"]) > MAX_PATCH:
            skip(entry, "invalid-entry", "the patch is missing or too large")
            continue
        finding = by_id.get(fid)
        if finding is None:
            skip(entry, "invalid-entry", "the finding is not in this run's findings")
            continue
        if rule == post.SECRET_RULE or (finding is not None and post.is_secret_finding(finding)):
            skip(entry, "secret-line", "the finding is a secret finding")
            continue
        result, reason, detail = fit(entry, added)
        if result is None:
            skip(entry, reason, detail)
            continue
        file, start, end, lines = result
        key = post.normalise(file).lower()
        # One line of margin either side, so a patch next to a flagged line (part of a multi-line secret) is not suggested either.
        if key in secret_files or any((key, n) in secret_lines for n in range(start - SECRET_MARGIN, end + SECRET_MARGIN + 1)):
            skip(entry, "secret-line")
            continue
        if post.overlaps(taken, key, start, end):
            skip(entry, "overlaps")
            continue
        fix = {"file": file, "start": start, "end": end, "text": json.dumps(lines), "lines": lines, "rule": f"ai-fix:{fid}"}
        marker_key = post.fix_key(fix)
        if (sha, marker_key) in markers:
            skip(entry, "already-posted")
            continue
        if len(picked) >= cap:
            # A patch left out claims no lines, so a later one is reported as over the cap too, not as overlapping.
            skip(entry, "over-cap", f"at most {cap} suggestions per review")
            continue
        taken.append((key, start, end))
        picked.append((entry, fix, marker_key, finding))

    comments_out, suggested = [], []
    for entry, fix, marker_key, finding in picked:
        # The rule shown comes from findings.json (the run's own file), not from fix-proposals.json.
        rule = finding.get("Rule") if isinstance(finding.get("Rule"), str) and command.RULE.fullmatch(finding["Rule"]) else None
        body = comment_body(sha, marker_key, entry["FindingId"], rule, finding, catalogue, fix["lines"])
        comment = post.review_comment(sha, fix, body)
        comments_out.append(comment)
        suggested.append({"findingId": entry["FindingId"], "path": fix["file"], "startLine": fix["start"], "line": fix["end"]})

    count = len(comments_out)
    if count:
        summary = (f"EIP suggests {count} AI fix{'' if count == 1 else 'es'} for added lines. An AI model proposed "
                   f"{'it' if count == 1 else 'them'} and EIP checked {'it' if count == 1 else 'them'}; read each one before you commit it.")
    else:
        summary = "EIP has no AI fix that it can show as a suggestion for this commit."
    body = [post.REVIEW_MARKER.format(sha=sha), summary]
    if skipped:
        body.append("These proposed fixes are not shown as suggestions:")
        rows = []
        for item in skipped[:MAX_LISTED]:
            row = f"- {finding_text(item['findingId'] or '', item['rule'], by_id.get(item['findingId']), catalogue)}: {item['label']}"
            if item["detail"]:
                row += f" ({item['detail']})"
            rows.append(row)
        if len(skipped) > MAX_LISTED:
            rows.append(f"- and {len(skipped) - MAX_LISTED} more.")
        body.append("\n".join(rows))
    review = {"commit_id": sha, "event": "COMMENT", "body": "\n\n".join(body), "comments": comments_out}
    return {"kind": KIND, "headSha": sha, "review": review, "suggested": suggested, "skipped": skipped}


def main(argv=None):
    parser = argparse.ArgumentParser(description="Render the accepted patches of fix-proposals.json as a review payload of suggestions.")
    parser.add_argument("--proposals", required=True)
    parser.add_argument("--findings", required=True)
    parser.add_argument("--pr-files", required=True)
    parser.add_argument("--head-sha", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--existing-comments")
    parser.add_argument("--bot-login", action="append", default=[])
    parser.add_argument("--max-suggestions", type=int, default=post.DEFAULT_MAX)
    args = parser.parse_args(argv)
    sha = args.head_sha.strip().lower()
    if not re.fullmatch(r"[0-9a-f]{40}", sha) or not 1 <= args.max_suggestions <= post.DEFAULT_MAX:
        parser.error(f"--head-sha must be a 40-character commit SHA and --max-suggestions 1 to {post.DEFAULT_MAX}")
    authors = {post.BOT_LOGIN} | {login.lower() for login in args.bot_login}
    try:
        proposals = load_proposals(args.proposals, sha)
        findings_doc = load_findings(args.findings, sha)
        added = added_lines(read_json(args.pr_files, PR_FILES_CAP, "the pull request file list"))
        comments = []
        if args.existing_comments:
            raw = read_json(args.existing_comments, COMMENTS_CAP, "the review comment list")
            comments = [c for page in (raw if isinstance(raw, list) else []) for c in (page if isinstance(page, list) else [page])]
        payload = render(proposals, findings_doc, added, comments, authors, sha, args.max_suggestions, command.load_catalogue())
    except Refused as refused:
        print(f"::error title=EIP fix suggestions::{refused}; no review payload written.")
        return 1
    tmp = args.output + ".tmp"
    with open(tmp, "w", encoding="utf-8") as handle:
        json.dump(payload, handle, indent=2, ensure_ascii=False)
        handle.write("\n")
    os.replace(tmp, args.output)
    print(f"::notice title=EIP fix suggestions::{len(payload['suggested'])} suggestion(s) rendered, {len(payload['skipped'])} proposed fix(es) listed as not shown.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
