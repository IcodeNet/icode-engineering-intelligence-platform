#!/usr/bin/env python3
"""Builds and maintains the EIP dashboard issue for eip-dashboard-issue.yml (steps 1 and 2 of docs/design/eip-dashboard-issue.md).

  collect  reads the dashboard records of the review workflow's runs in a lookback window (step 2), with the listing,
           validation, run binding and normalisation of eip-dashboard-aggregate.py, and the open pull requests
  build    reads the repo health report (default_report.py --format json) and writes the issue body and the full text
  publish  finds or creates the one status issue that the github-actions app owns and edits it only when its content changes

Every value comes from the environment, never from the command line text of the workflow:
  EIP_REPO            <owner>/<repo> the issue lives in
  DEFAULT_BRANCH      default branch, for absolute blob links
  SERVER_URL          https://github.com (or the GitHub host of the run)
  RUN_ID              the run that builds the issue, linked from the body
  EIP_REPOSITORY, EIP_REF   the EIP checkout, for the links to EIP's docs
  BUILD_TIME          optional ISO 8601 time; default now
  REVIEW_WORKFLOW     collect: exact path of the review caller workflow (default .github/workflows/eip-review.yml)
  ARTIFACT_PREFIX     collect: artefact prefix of the review caller (default eip)
  LOOKBACK_DAYS       collect: days of runs to read, 1 to 90 (default 30)
  ISSUE_LABEL         label of the issue (default eip-dashboard)
  PIN                 true: pin the issue when it is created or reopened (best effort)
  DRY_RUN, EVENT_NAME only schedule and workflow_dispatch publish; every other event is a dry run
  GITHUB_TOKEN, GITHUB_API_URL, GITHUB_GRAPHQL_URL, GITHUB_OUTPUT, GITHUB_STEP_SUMMARY

Every parser here normalises CRLF to LF and splits on "\\n" only (split_lines); str.splitlines is never used, because it
also splits on \\r, \\x0b, \\x0c, \\x1c to \\x1e, \\x85, U+2028 and U+2029.
"""
import argparse
import datetime
import importlib.util
import json
import os
import re
import sys
import urllib.error
import urllib.parse
import urllib.request

MARKER = "<!-- eip-dashboard v1 -->"
RUN_MARKER = "<!-- eip-dashboard-run -->"  # ends every line that changes with each run; at the start of a line it
# would open a raw HTML block, which shows the rest of the line as literal text
DUPLICATE_MARKER = "<!-- eip-dashboard-duplicate v1 -->"
TITLE = "EIP dashboard"
BOT_LOGIN = "github-actions[bot]"
MAX_BYTES = 60000  # the budget of publish-repo-health.sh, under the GitHub limit of 65,536 characters
MAX_PAGES = 10
PUBLISHING_EVENTS = ("schedule", "workflow_dispatch")
REPO_PATTERN = re.compile(r"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")
RESULT_WORDS = {"pass": "pass", "fail": "**fail**", "skipped": "skipped"}


def _load_markdown():
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "eip_markdown.py")
    spec = importlib.util.spec_from_file_location("eip_markdown", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.md_escape


md_escape = _load_markdown()


def split_lines(text):
    """CRLF becomes LF, then the text is split on LF only."""
    return str(text).replace("\r\n", "\n").split("\n")


# ---------------------------------------------------------------- hygiene

FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})")
TASK = re.compile(r"^(\s*(?:>\s*)*(?:(?:[-*+]|\d{1,9}[.)])\s+)+)\[([ xX])\]")
INLINE_LINK = re.compile(r"(!?\[[^\]\n]*\]\()([^)\s]+)((?:\s+\"[^\"\n]*\")?\))")
CODE_SPAN = re.compile(r"(`+)(.+?)\1")
CLOSED = (0, False, 0, False)
ABSOLUTE = re.compile(r"^(?:[A-Za-z][A-Za-z0-9+.-]*:|#|//)")


def outside_fences(text, transform):
    """Applies transform(line) to every line outside fenced code blocks."""
    out, fence = [], None
    for line in split_lines(text):
        match = FENCE.match(line)
        if fence is None and match:
            fence = match.group(1)[0] * 3
            out.append(line)
        elif fence is not None:
            if match and match.group(1).startswith(fence):
                fence = None
            out.append(line)
        else:
            out.append(transform(line))
    return "\n".join(out)


def _outside_code_spans(line, transform):
    parts, last = [], 0
    for match in CODE_SPAN.finditer(line):
        parts.append(transform(line[last:match.start()]))
        parts.append(match.group(0))
        last = match.end()
    parts.append(transform(line[last:]))
    return "".join(parts)


def blob_url(server, repo, branch, path):
    return "%s/%s/blob/%s/%s" % (server.rstrip("/"), repo, urllib.parse.quote(branch, safe="/"), path.lstrip("/"))


def absolute_links(text, server, repo, branch):
    """A relative Markdown link becomes https://<host>/<org>/<repo>/blob/<branch>/<path>; anchors and URLs stay."""
    def fix(segment):
        def one(match):
            target = match.group(2)
            if ABSOLUTE.match(target):
                return match.group(0)
            while target.startswith("./"):
                target = target[2:]
            return match.group(1) + blob_url(server, repo, branch, target) + match.group(3)
        return INLINE_LINK.sub(one, segment)
    return outside_fences(text, lambda line: _outside_code_spans(line, fix))


def escape_tasks(text):
    """Every task list item (`- [ ]`, `- [x]`, `* [ ]`, `1. [ ]`, in quotes and nested lists too) loses its checkbox."""
    return outside_fences(text, lambda line: TASK.sub(lambda m: m.group(1) + "\\[" + m.group(2) + "]", line))


def hygiene(text, server, repo, branch):
    return escape_tasks(absolute_links(text, server, repo, branch))


def _line_state(line, state):
    """Updates the (open code span, bold, open brackets, inside a link target) state with one line."""
    if not line.strip():
        return CLOSED
    code, bold, brackets, target = CLOSED if line.lstrip().startswith("|") else state
    i = 0
    while i < len(line):
        ch = line[i]
        if ch == "\\" and not code:
            i += 2
            continue
        if ch == "`":
            run = len(line[i:]) - len(line[i:].lstrip("`"))
            code = 0 if code == run else (code or run)
            i += run
            continue
        if not code:
            if line.startswith("**", i):
                bold = not bold
                i += 2
                continue
            if ch == "[":
                brackets += 1
            elif ch == "]" and brackets:
                brackets -= 1
                if line.startswith("(", i + 1):
                    target = True
                    i += 2
                    continue
            elif ch == ")" and target:
                target = False
        i += 1
    return code, bold, brackets, target


def safe_truncate(text, budget, notice):
    """Cuts text to at most budget UTF-8 bytes, notice included, only at the end of a line that leaves no code fence,
    code span, bold text or link open; open <details> blocks are closed after the notice."""
    lines = split_lines(text)
    if len(text.encode("utf-8")) <= budget:
        return text
    kept, size, best, best_details = [], 0, 0, 0
    state, fence, details = CLOSED, None, 0
    for line in lines:
        cost = len(line.encode("utf-8")) + 1
        tail = len(("\n" + notice + "\n" + "</details>\n" * (details + 1)).encode("utf-8"))
        if size + cost + tail > budget:
            break
        kept.append(line)
        size += cost
        match = FENCE.match(line)
        if fence is None and match:
            fence = match.group(1)[0] * 3
        elif fence is not None and match and match.group(1).startswith(fence):
            fence = None
        elif fence is None:
            state = _line_state(line, state)
            details += line.count("<details") - line.count("</details>")
        if fence is None and state == CLOSED:
            best, best_details = len(kept), max(details, 0)
    out = kept[:best] + ["", notice] + ["</details>"] * best_details
    return "\n".join(out) + "\n"


# ---------------------------------------------------------------- body

def score_text(score):
    return "not scored (every check skipped)" if score is None else "%d/100" % score


def _cell(text):
    return md_escape(str(text))  # escapes "|" too, so a value cannot break the table


def section_needs_you(build_line):
    return ["## Needs you now", "", "No checks yet; they arrive in later steps.", "", build_line, ""]


def section_repo_health(report, eip_docs, checks_line=None):
    categories = report.get("categories") or []
    headline = ", ".join("%s %s" % (_cell(c.get("name", "")), score_text(c.get("score"))) for c in categories)
    out = ["<details>", "<summary><b>Repo health: %s</b> (%s)</summary>" % (score_text(report.get("score")), headline), "",
           "The repo health score runs from 0 to 100. Each category score is the share of its checks that pass (a skipped "
           "check does not count), and the overall score is the average of the category scores. The checks read only the "
           "repository's files at the commit this run checked out; [what each check looks for](%s)." % eip_docs, "",
           "| Category | Score | Checks passed |", "| --- | --- | --- |"]
    for c in categories:
        checks = c.get("checks") or []
        passed = sum(1 for k in checks if k.get("status") == "pass")
        scored = sum(1 for k in checks if k.get("status") != "skipped")
        out.append("| %s | %s | %d of %d |" % (_cell(c.get("name", "")), score_text(c.get("score")), passed, scored))
    out.append("")
    if checks_line is not None:
        out += [checks_line, ""]
    else:
        out += ["<details>", "<summary>Checks by category</summary>", ""]
        for c in categories:
            out += ["### %s: %s" % (_cell(c.get("name", "")), score_text(c.get("score"))), "",
                    "| Check | Result | Detail |", "| --- | --- | --- |"]
            for k in c.get("checks") or []:
                out.append("| %s | %s | %s |" % (_cell(k.get("title", "")), RESULT_WORDS.get(k.get("status"), "unknown"),
                                                 _cell(k.get("detail", ""))))
            out.append("")
        out += ["</details>", ""]
    out += ["</details>", ""]
    return out


def build_body(report, env, budget=MAX_BYTES):
    """Returns (issue body, full text). The full text always holds every section; the body fits the budget."""
    server = env.get("SERVER_URL") or "https://github.com"
    repo, branch = env["EIP_REPO"], env.get("DEFAULT_BRANCH") or "main"
    run_url = "%s/%s/actions/runs/%s" % (server, repo, env.get("RUN_ID", ""))
    eip_base = "%s/%s/blob/%s" % (server, env.get("EIP_REPOSITORY", ""), env.get("EIP_REF", ""))
    built = env.get("BUILD_TIME") or datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    when = datetime.datetime.strptime(built, "%Y-%m-%dT%H:%M:%SZ").strftime("%d %b %Y at %H:%M UTC")
    build_line = ("Built on %s by [workflow run %s](%s). [What this issue shows](%s/docs/dashboard-issue.md). %s"
                  % (when, env.get("RUN_ID", ""), run_url, eip_base, RUN_MARKER))
    head = [MARKER, ""] + section_needs_you(build_line)
    health_docs = eip_base + "/reporting/repo-health/README.md"
    pointer = "The %%s is in the [job summary of workflow run %s](%s), because the issue body has a size limit. %s" % (
        env.get("RUN_ID", ""), run_url, RUN_MARKER)

    def render(*parts):
        return hygiene("\n".join(head + [line for part in parts for line in part]), server, repo, branch)

    full = render(section_repo_health(report, health_docs))
    attempts = (lambda: full,
                lambda: render(section_repo_health(report, health_docs, pointer % "table of checks by category")),
                lambda: render([pointer % "repo health section", ""]))
    for attempt in attempts:
        body = attempt()
        if len(body.encode("utf-8")) <= budget:
            return body, full
    return safe_truncate(body, budget, pointer % "rest of this issue"), full


def content_key(body):
    """The body without the run-specific lines (build time, run links) and trailing spaces, for change detection."""
    lines = [line.rstrip() for line in split_lines(body or "") if not line.rstrip().endswith(RUN_MARKER)]
    return "\n".join(lines).strip()


# ---------------------------------------------------------------- review records (step 2)

DEFAULT_REVIEW_WORKFLOW = ".github/workflows/eip-review.yml"
REVIEW_WORKFLOW = re.compile(r"\.github/workflows/[A-Za-z0-9._-]{1,100}\.ya?ml")
PREFIX = re.compile(r"[A-Za-z0-9._-]{1,64}")
DEFAULT_DAYS = 30
MAX_RECORDS = 200
TREND_RUNS = 20
MAX_OPEN_PULLS = 30
MAX_ROWS = 25
RECORDS_VERSION = "1.0"
SHA = re.compile(r"[0-9a-f]{40}")
DIGITS = re.compile(r"[0-9]{1,20}")
UTC_TIME = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z")
USED_KINDS = ("merge-queue", "pull-request")
GATES = ("pass", "fail", "advisory")
PR_GATES = GATES + ("running", "no-run", "no-record", "fork", "unknown")
TIERS = ("Low", "Medium", "High", "Critical")
SEVERITIES = ("Blocker", "Major", "Minor", "Info")
AI_STATUSES = ("completed", "failed", "skipped", "disabled")
CURRENCY = re.compile(r"[A-Z]{3}")
GATE_WORDS = {"pass": "pass", "fail": "**fail**", "advisory": "advisory (reported, does not block)"}
PR_GATE_WORDS = dict(GATE_WORDS, **{
    "running": "review still running", "no-run": "no review run on this commit yet",
    "no-record": "review finished, but no valid record was read", "fork": "from a fork, not read",
    "unknown": "could not be read"})
SEVERITY_WORDS = {"Blocker": "Blocker (most severe)", "Major": "Major (high impact)", "Minor": "Minor (low impact)",
                  "Info": "Info (for information only)"}
AI_WORDS = {"completed": "completed (the AI review ran)", "failed": "failed (the AI call did not succeed)",
            "skipped": "skipped (AI was on, but the run did not call it)", "disabled": "disabled (AI review is off)"}
SOURCE_WORDS = {
    "merge-queue": ("merge queue runs", "Source: merge queue runs. They are trusted data: each one reviews the commit "
                    "that lands on the default branch."),
    "pull-request": ("pull request runs", "Source: pull request runs from branches of this repository (**pull request "
                     "data**). They review proposed commits, not the default branch; a merge queue gives trusted "
                     "default-branch data.")}
REASONS = {
    "pull-request-target-unsupported": "the run was started by pull_request_target, whose records are not read",
    "fork-run": "the run reviewed a pull request from a fork, which controls its own artefacts",
    "not-a-review-run": "the run was not a pull request or merge queue review",
    "archive-too-large": "the artefact is larger than the 2 MiB cap", "too-large": "the record is larger than the 2 MiB cap",
    "download-failed": "the artefact could not be downloaded", "not-a-zip": "the artefact is not a valid zip archive",
    "unexpected-members": "the artefact holds files other than dashboard-record.json",
    "symlink-member": "the artefact holds a symbolic link", "not-utf8": "the record is not UTF-8 text",
    "not-json": "the record is not valid JSON", "duplicate-key": "the record repeats a JSON key",
    "not-an-object": "the record is not a JSON object", "schema-version": "the record's schema version is not 1.x",
    "repository-mismatch": "the record names another repository than the run",
    "run-mismatch": "the record names another run id than the run",
    "attempt-invalid": "the record's run attempt is not one of the run's attempts",
    "event-mismatch": "the record's event differs from the run's event",
    "head-sha-mismatch": "the record's head commit differs from the run's head commit",
    "timestamp-outside-run": "the record's time lies outside the run's start and end"}


def _load_aggregate():
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "eip-dashboard-aggregate.py")
    spec = importlib.util.spec_from_file_location("eip_dashboard_aggregate", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


agg = _load_aggregate()


def reason_words(code):
    """A refusal reason code in plain English, the code kept in brackets so it can be looked up."""
    code = str(code)
    if code.startswith("schema:"):
        where = code.split(":")[1] if code.count(":") >= 2 else "$"
        return "the record does not match its schema at %s (%s)" % (where, code)
    return "%s (%s)" % (REASONS.get(code, "refused"), code)


def _whole(value, low=0, high=10 ** 9):
    return value if isinstance(value, int) and not isinstance(value, bool) and low <= value <= high else None


def _counts_map(value):
    """A countsBy map with whole counts only; keys are kept as text and escaped where they are shown."""
    out = {}
    for key, count in (value.items() if isinstance(value, dict) else []):
        if isinstance(key, str) and _whole(count) is not None and len(out) < agg.MAX_MAP_ENTRIES:
            out[key] = count
    return out


def project(record, source):
    """The part of a validated record the issue shows: counts and enums, never details, messages or people."""
    counts, ai, effort = record.get("counts") or {}, record.get("ai") or {}, record.get("reviewEffort")
    keep = ("totalFindings", "activeFindings", "suppressedFindings", "dismissedFindings", "newFindings",
            "existingFindings")
    cost = ai.get("estimatedCost")
    return {"runId": source["runId"], "attempt": record["runAttempt"], "kind": source["kind"],
            "createdAt": agg.utc(source["runCreatedAt"]), "pullRequest": _whole(record.get("pullRequest"), 1),
            "gate": record["gate"]["result"], "riskTier": record["riskTier"], "riskScore": _whole(record.get("riskScore"), 0, 100),
            "counts": dict({k: _whole(counts.get(k)) for k in keep}, baselineProvided=counts.get("baselineProvided") is True,
                           countsBySeverity=_counts_map(counts.get("countsBySeverity")),
                           countsByPlugin=_counts_map(counts.get("countsByPlugin")),
                           countsByCategory=_counts_map(counts.get("countsByCategory"))),
            "ai": {"enabled": ai.get("enabled") is True, "status": ai.get("status") if ai.get("status") in AI_STATUSES else "other",
                   "inputTokens": _whole(ai.get("inputTokens")), "outputTokens": _whole(ai.get("outputTokens")),
                   "estimatedCost": cost if isinstance(cost, (int, float)) and not isinstance(cost, bool) else None,
                   "currency": ai.get("currency") if isinstance(ai.get("currency"), str) and CURRENCY.fullmatch(ai["currency"]) else None},
            "reviewEffort": None if not isinstance(effort, dict) else
            {"score": _whole(effort.get("score"), 1, 5), "minutes": _whole(effort.get("minutes"), 0, 240)}}


def _is_review_run(run, repo, workflow, sha):
    """A run of the review workflow (exact path) from a pull_request event on sha, from a branch of repo."""
    if not isinstance(run, dict) or _whole(run.get("id"), 1, 10 ** 20) is None:
        return False
    head = run.get("head_repository")
    return (run.get("path") == workflow and run.get("head_sha") == sha and run.get("event") == "pull_request"
            and isinstance(head, dict) and str(head.get("full_name", "")).lower() == repo.lower())


def _pull_gate(gh, repo, workflow, sha, records_by_run):
    """The gate of the newest run of the review workflow (exact path) on a pull request's current head commit."""
    data = gh.get_json("repos/%s/actions/workflows/%s/runs?head_sha=%s&event=pull_request&per_page=20&page=1"
                       % (repo, workflow.rsplit("/", 1)[1], sha))
    items = data.get("workflow_runs") if isinstance(data, dict) else None
    if not isinstance(items, list):
        return "unknown"
    runs = [run for run in items if _is_review_run(run, repo, workflow, sha)]
    if not runs:
        return "no-run"
    newest = max(runs, key=lambda r: (str(r.get("created_at") or ""), r["id"]))
    if newest.get("status") != "completed":
        return "running"
    record = records_by_run.get(str(newest["id"]))
    return record["gate"] if record else "no-record"


def _pull_head(item, repo):
    """(number, head SHA, from this repository) of a pull request listing item, or None when a value is malformed."""
    head = item.get("head") if isinstance(item, dict) else None
    number = _whole(item.get("number"), 1) if isinstance(head, dict) else None
    sha = head.get("sha") if number is not None else None
    if not isinstance(sha, str) or not SHA.fullmatch(sha):
        return None
    head_repo = head.get("repo") if isinstance(head.get("repo"), dict) else {}
    return number, sha, str(head_repo.get("full_name", "")).lower() == repo.lower()


def open_pulls(gh, repo, workflow, records_by_run):
    """Up to 30 open pull requests, newest first: number and the gate on the current head commit. No title, no author."""
    data = gh.get_json("repos/%s/pulls?state=open&sort=created&direction=desc&per_page=%d&page=1" % (repo, MAX_OPEN_PULLS))
    if not isinstance(data, list):
        raise agg.AggregateError("the pull request listing is not a list")
    out = []
    for head in filter(None, (_pull_head(item, repo) for item in data[:MAX_OPEN_PULLS])):
        number, sha, same_repo = head
        try:
            gate = _pull_gate(gh, repo, workflow, sha, records_by_run) if same_repo else "fork"
        except agg.AggregateError:
            gate = "unknown"
        out.append({"number": number, "gate": gate})
    return out


def _read_record(gh, repo, artefact, source, schema):
    """The validated record of one artefact, or Refused with the reason code. The run kind comes from the Actions API."""
    if source["kind"] == "pull-request-target":
        raise agg.Refused("pull-request-target-unsupported")
    if source["kind"] == "fork":
        raise agg.Refused("fork-run")
    if source["kind"] not in USED_KINDS:
        raise agg.Refused("not-a-review-run")
    if artefact["size"] > agg.RECORD_CAP + agg.ZIP_OVERHEAD:
        raise agg.Refused("archive-too-large")
    try:
        archive = gh.get_bytes("repos/%s/actions/artifacts/%s/zip" % (repo, artefact["id"]))
    except agg.AggregateError:
        raise agg.Refused("download-failed")
    return agg.validate_record(agg.extract_member(archive), source, schema)


def collect(gh, repo, workflow, prefix, days, schema, now=None):
    """Reads the dashboard records of the review workflow's runs in the window, with the aggregate's listing, validation,
    binding and normalisation. Returns the records document that build reads; refusals carry a reason code."""
    now = now or datetime.datetime.now(datetime.timezone.utc)
    cutoff = now - datetime.timedelta(days=days)
    doc = {"schemaVersion": RECORDS_VERSION, "repository": repo, "reviewWorkflow": workflow, "days": days,
           "collectedAt": now.strftime("%Y-%m-%dT%H:%M:%SZ"), "records": [], "refusals": [], "capped": [],
           "overLimit": 0, "error": None, "openPullRequests": [], "pullRequestsError": None}
    try:
        runs = agg.list_runs(gh, repo, workflow.rsplit("/", 1)[1], cutoff, doc["capped"], workflow_path=workflow)
        artefacts = agg.list_records(gh, repo, prefix, runs, doc["capped"]) if runs else []
    except agg.AggregateError as error:
        doc["error"], runs, artefacts = agg.clean(str(error))[:200], {}, []
    newest = {}
    for artefact in artefacts:  # newest first; the newest artefact of a run stands for the run
        newest.setdefault(artefact["run"], artefact)
    chosen = list(newest.values())
    doc["overLimit"] = max(0, len(chosen) - MAX_RECORDS)
    for artefact in chosen[:MAX_RECORDS]:
        try:
            record = _read_record(gh, repo, artefact, runs[artefact["run"]], schema)
        except agg.Refused as reason:
            doc["refusals"].append({"run": artefact["run"], "reason": str(reason)})
            continue
        doc["records"].append(project(record, runs[artefact["run"]]))
    try:
        doc["openPullRequests"] = open_pulls(gh, repo, workflow, {r["runId"]: r for r in doc["records"]})
    except agg.AggregateError as error:
        doc["pullRequestsError"] = agg.clean(str(error))[:200]
    return doc


def collect_summary(doc, server):
    """The job summary of collect: what was read and every refusal with its reason in plain English."""
    repo = doc["repository"]
    lines = ["## EIP review records read", "",
             "Read the `dashboard-record.json` artefact of each completed run of `%s` in the last %d days: %d accepted, "
             "%d refused." % (doc["reviewWorkflow"], doc["days"], len(doc["records"]), len(doc["refusals"])), ""]
    if doc["error"]:
        lines += ["The list of review runs could not be read: %s" % md_escape(doc["error"]), ""]
    if doc["overLimit"]:
        lines += ["%d more record%s not read, because at most %d are read per run." % (
            doc["overLimit"], " was" if doc["overLimit"] == 1 else "s were", MAX_RECORDS), ""]
    if doc["capped"]:
        lines += ["A listing stopped at %d items, so older runs were not read." % (agg.MAX_PAGES * agg.PAGE_SIZE), ""]
    if doc["refusals"]:
        lines += ["| Workflow run | Why the record was refused |", "| --- | --- |"]
        for refusal in doc["refusals"]:
            lines.append("| [%s](%s/%s/actions/runs/%s) | %s |" % (refusal["run"], server, repo, refusal["run"],
                                                                   _cell(reason_words(refusal["reason"]))))
        lines.append("")
    if doc["pullRequestsError"]:
        lines += ["The open pull requests could not be listed: %s" % md_escape(doc["pullRequestsError"]), ""]
    return "\n".join(lines) + "\n"


# ---------------------------------------------------------------- ownership

def has_marker(body):
    return split_lines(body or "")[0].strip() == MARKER


def owned_issues(issues, title=TITLE):
    """The issues the github-actions app created that carry the marker, or no marker and exactly the title; oldest first."""
    owned = []
    for issue in issues:
        user = issue.get("user") or {}
        if "pull_request" in issue or user.get("login") != BOT_LOGIN or user.get("type") != "Bot":
            continue
        if has_marker(issue.get("body")) or issue.get("title") == title:
            owned.append(issue)
    return sorted(owned, key=lambda i: i["number"])


def plan(issues, body, label, title=TITLE):
    """What publish does, as a list of (action, issue number or None)."""
    owned = owned_issues(issues, title)
    if not owned:
        return [("create", None)]
    chosen, steps = owned[0], []
    if chosen.get("state") != "open":
        steps.append(("reopen", chosen["number"]))
    if label.casefold() not in [str(l.get("name", "")).casefold() for l in chosen.get("labels") or []]:
        steps.append(("label", chosen["number"]))
    if content_key(chosen.get("body")) != content_key(body):
        steps.append(("edit", chosen["number"]))
    steps += [("duplicate", other["number"]) for other in owned[1:]]
    return steps


# ---------------------------------------------------------------- GitHub

class GitHub:
    def __init__(self, token, api, graphql):
        self.token, self.api, self.graphql_url = token, api.rstrip("/"), graphql

    def request(self, method, url, body=None):
        data = None if body is None else json.dumps(body).encode("utf-8")
        req = urllib.request.Request(url if url.startswith("http") else self.api + url, data=data, method=method)
        req.add_header("Authorization", "Bearer " + self.token)
        req.add_header("Accept", "application/vnd.github+json")
        req.add_header("X-GitHub-Api-Version", "2022-11-28")
        if data is not None:
            req.add_header("Content-Type", "application/json")
        try:
            with urllib.request.urlopen(req, timeout=30) as response:
                text = response.read().decode("utf-8")
                return response.status, (json.loads(text) if text else None)
        except urllib.error.HTTPError as error:
            return error.code, None

    def pages(self, path):
        items = []
        for page in range(1, MAX_PAGES + 1):
            status, data = self.request("GET", "%s%sper_page=100&page=%d" % (path, "&" if "?" in path else "?", page))
            if status != 200 or not isinstance(data, list):
                raise RuntimeError("GET %s answered %s" % (path.split("?")[0], status))
            items += data
            if len(data) < 100:
                return items
        raise RuntimeError("GET %s has more than %d items; refusing to work from a partial list" % (
            path.split("?")[0], MAX_PAGES * 100))

    def graphql(self, query, variables):
        return self.request("POST", self.graphql_url, {"query": query, "variables": variables})


PIN_MUTATION = "mutation($id: ID!) { pinIssue(input: {issueId: $id}) { issue { number } } }"


def duplicate_comment(url):
    return "%s\nThis issue repeats the EIP dashboard, which is kept on %s. EIP does not edit this issue; close it " \
           "when you like." % (DUPLICATE_MARKER, url)


def publish(gh, repo, body, label, pin, notes):
    """Applies the plan; returns (issue URL, action). notes collects lines for the job summary."""
    base = "/repos/" + repo
    issues = gh.pages(base + "/issues?state=all&sort=created&direction=asc&creator=" + urllib.parse.quote(BOT_LOGIN))
    status, _ = gh.request("GET", "%s/labels/%s" % (base, urllib.parse.quote(label, safe="")))
    if status == 404:
        gh.request("POST", base + "/labels", {"name": label, "color": "0e8a16",
                                               "description": "Living status issue from EIP"})
    steps = plan(issues, body, label)
    owned = owned_issues(issues)
    chosen = owned[0] if owned else None
    action, pin_now = "unchanged", False
    for step, number in steps:
        if step == "create":
            status, chosen = gh.request("POST", base + "/issues", {"title": TITLE, "body": body, "labels": [label]})
            if status != 201 or not isinstance(chosen, dict):
                raise RuntimeError("creating the issue answered %s" % status)
            action, pin_now = "created", True
        elif step == "reopen":
            status, _ = gh.request("PATCH", "%s/issues/%d" % (base, number), {"state": "open", "state_reason": "reopened"})
            if status != 200:
                raise RuntimeError("reopening the issue answered %s" % status)
            action, pin_now = "reopened", True
        elif step == "label":
            status, _ = gh.request("POST", "%s/issues/%d/labels" % (base, number), {"labels": [label]})
            if status != 200:
                raise RuntimeError("adding the label answered %s" % status)
            action = "updated" if action == "unchanged" else action
        elif step == "edit":
            status, _ = gh.request("PATCH", "%s/issues/%d" % (base, number), {"body": body})
            if status != 200:
                raise RuntimeError("editing the issue answered %s" % status)
            action = "updated" if action == "unchanged" else action
        elif step == "duplicate":
            comments = gh.pages("%s/issues/%d/comments" % (base, number))
            if not any((c.get("user") or {}).get("login") == BOT_LOGIN and has_duplicate_marker(c.get("body"))
                       for c in comments):
                gh.request("POST", "%s/issues/%d/comments" % (base, number), {"body": duplicate_comment(chosen["html_url"])})
            notes.append("Issue #%d repeats the dashboard; it is left open and not edited." % number)
    if pin and pin_now:
        status, data = gh.graphql(PIN_MUTATION, {"id": chosen["node_id"]})
        if status != 200 or not isinstance(data, dict) or data.get("errors"):
            print("::notice title=Dashboard issue not pinned::GitHub refused to pin the issue (the repository may already "
                  "have the most pinned issues GitHub allows); pin it by hand once")
            notes.append("The issue could not be pinned; pin it by hand once.")
    return chosen["html_url"], action


def has_duplicate_marker(body):
    return split_lines(body or "")[0].strip() == DUPLICATE_MARKER


# ---------------------------------------------------------------- command line

def check_label(label):
    if not label or len(label) > 50 or "," in label or label.startswith("-") or any(ord(c) < 32 or ord(c) == 127 for c in label):
        raise SystemExit("::error::issue-label must be one line of 1 to 50 characters, without a comma and not starting with '-'")


def append(path, text):
    if path:
        with open(path, "a", encoding="utf-8") as handle:
            handle.write(text)


def collect_settings(env):
    """The checked (review workflow path, artefact prefix, lookback days) from the environment."""
    workflow = env.get("REVIEW_WORKFLOW") or DEFAULT_REVIEW_WORKFLOW
    if not REVIEW_WORKFLOW.fullmatch(workflow) or ".." in workflow:
        raise SystemExit("::error::review-workflow must be a workflow path such as .github/workflows/eip-review.yml")
    prefix = env.get("ARTIFACT_PREFIX") or "eip"
    if not PREFIX.fullmatch(prefix):
        raise SystemExit("::error::artifact-prefix may hold letters, digits, '.', '_' and '-' (at most 64 characters)")
    days = env.get("LOOKBACK_DAYS") or str(DEFAULT_DAYS)
    if not re.fullmatch(r"[0-9]{1,2}", days) or not 1 <= int(days) <= 90:
        raise SystemExit("::error::lookback-days must be a whole number from 1 to 90")
    return workflow, prefix, int(days)


def run_collect(args, env, repo, gh=None):
    """collect: reads the records with gh (REST only; GH_TOKEN is read by gh) and writes the records document. A failed
    listing is kept in the document and shown in the issue; it does not fail the run."""
    workflow, prefix, days = collect_settings(env)
    server = env.get("SERVER_URL") or "https://github.com"
    if not re.fullmatch(r"https://[A-Za-z0-9.-]+(:[0-9]+)?", server):
        raise SystemExit("::error::SERVER_URL is malformed")
    with open(str(agg.SCHEMA_PATH), encoding="utf-8") as handle:
        schema = json.load(handle)
    doc = collect(gh or agg.GhClient(), repo, workflow, prefix, days, schema)
    with open(args.out, "w", encoding="utf-8") as handle:
        json.dump(doc, handle, indent=2, sort_keys=True)
    append(env.get("GITHUB_STEP_SUMMARY"), collect_summary(doc, server))
    print("%d records accepted, %d refused" % (len(doc["records"]), len(doc["refusals"])))
    return 0


def main(argv=None, env=None):
    env = dict(os.environ if env is None else env)
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = parser.add_subparsers(dest="command", required=True)
    b = sub.add_parser("build")
    b.add_argument("--report", required=True)
    b.add_argument("--body", required=True)
    b.add_argument("--full", required=True)
    c = sub.add_parser("collect")
    c.add_argument("--out", required=True)
    p = sub.add_parser("publish")
    p.add_argument("--body", required=True)
    p.add_argument("--full", help="the full text, written to the job summary")
    args = parser.parse_args(argv)
    repo = env.get("EIP_REPO", "")
    if not REPO_PATTERN.match(repo):
        raise SystemExit("::error::EIP_REPO must look like owner/name")
    if args.command == "collect":
        return run_collect(args, env, repo)
    if args.command == "build":
        checks = (("RUN_ID", r"[0-9]{1,20}"), ("EIP_REPOSITORY", REPO_PATTERN.pattern[1:-1]), ("EIP_REF", r"[A-Za-z0-9._/-]{1,255}"),
                  ("SERVER_URL", r"https://[A-Za-z0-9.-]+(:[0-9]+)?"), ("DEFAULT_BRANCH", r"[^\x00-\x20~^:?*\[\\]{1,255}"))
        for name, pattern in checks:
            if not re.fullmatch(pattern, env.get(name, "")):
                raise SystemExit("::error::%s is missing or malformed" % name)
        with open(args.report, encoding="utf-8") as handle:
            report = json.load(handle)
        body, full = build_body(report, env)
        for path, text in ((args.body, body), (args.full, full)):
            with open(path, "w", encoding="utf-8") as handle:
                handle.write(text)
        return 0
    label = env.get("ISSUE_LABEL") or "eip-dashboard"
    check_label(label)
    with open(args.body, encoding="utf-8") as handle:
        body = handle.read()
    if len(body.encode("utf-8")) > MAX_BYTES:
        raise SystemExit("::error::the issue body is larger than %d bytes" % MAX_BYTES)
    full = body
    if args.full:
        with open(args.full, encoding="utf-8") as handle:
            full = handle.read()
    outputs, summary = env.get("GITHUB_OUTPUT"), env.get("GITHUB_STEP_SUMMARY")
    dry = env.get("DRY_RUN") == "true" or env.get("EVENT_NAME") not in PUBLISHING_EVENTS
    append(outputs, "dry-run=%s\n" % ("true" if dry else "false"))
    if dry:
        if env.get("DRY_RUN") != "true":
            print("::notice title=Dashboard dry run::only scheduled or manual runs publish; this run's event is '%s'"
                  % (env.get("EVENT_NAME") or "unknown"))
        append(summary, "## EIP dashboard issue (dry run, no issue written)\n\n" + full + "\n")
        return 0
    gh = GitHub(env.get("GITHUB_TOKEN", ""), env.get("GITHUB_API_URL") or "https://api.github.com",
                env.get("GITHUB_GRAPHQL_URL") or "https://api.github.com/graphql")
    notes = []
    url, action = publish(gh, repo, body, label, env.get("PIN", "true") == "true", notes)
    append(outputs, "issue-url=%s\naction=%s\n" % (url, action))
    words = {"created": "Created", "reopened": "Reopened", "updated": "Updated", "unchanged": "Left unchanged (no new content)"}
    append(summary, "## EIP dashboard issue\n\n%s [the dashboard issue](%s).\n\n%s\n## Full text\n\n%s\n" % (
        words[action], url, "".join("- %s\n" % n for n in notes), full))
    print("%s %s" % (action, url))
    return 0


if __name__ == "__main__":
    sys.exit(main())
