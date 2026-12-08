#!/usr/bin/env python3
"""Builds and maintains the EIP dashboard issue for eip-dashboard-issue.yml (steps 1 to 3 of docs/design/eip-dashboard-issue.md).

  collect  reads the dashboard records of the review workflow's runs in a lookback window (step 2), with the listing,
           validation, run binding and normalisation of eip-dashboard-aggregate.py, the open pull requests and, with
           DEFAULT_BRANCH and EIP_REPOSITORY, the EIP version currency and setup checks (step 3, eip_dashboard_setup.py)
  build    reads the repo health report (default_report.py --format json) and, with --records, the records document,
           and writes the issue body and the full text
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
BRANCH_PATTERN = r"[^\x00-\x20~^:?*\[\\`]{1,255}"
RESULT_WORDS = {"pass": "pass", "fail": "**fail**", "skipped": "skipped", "not-applicable": "not applicable"}


def _load_markdown():
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "eip_markdown.py")
    spec = importlib.util.spec_from_file_location("eip_markdown", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.md_escape


md_escape = _load_markdown()


def _load_setup():
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "eip_dashboard_setup.py")
    spec = importlib.util.spec_from_file_location("eip_dashboard_setup", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


setup_checks = _load_setup()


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
    return "not scored (no check counts: each was skipped or not applicable)" if score is None else "%d/100" % score


def _cell(text):
    return md_escape(str(text))  # escapes "|" too, so a value cannot break the table


def section_needs_you(build_line):
    return ["## Needs you now", "", "No review records were given (the --records option), so the checks of this section were not worked out. The workflow always gives them; this only happens in a run by hand.", "", build_line, ""]


NOT_APPLICABLE_WHY = {
    "private-repository": "the repository is private (GitHub's private flag), and by default these files are not needed there",
    "setting": "the workflow's `not-applicable` input lists them",
}


def not_applicable_lines(report, eip_docs):
    """One line per reason naming the checks that are not applicable (title and check id), with a link to the rules.
    Only fixed reason codes are read; every title is escaped."""
    groups = {}
    for item in report.get("notApplicable") or []:
        if isinstance(item, dict) and item.get("reason") in NOT_APPLICABLE_WHY:
            groups.setdefault(item["reason"], []).append("%s (`%s`)" % (_cell(item.get("title", "")),
                                                                         re.sub(r"[^a-z-]", "", str(item.get("id", "")))))
    lines = []
    for reason in NOT_APPLICABLE_WHY:
        if reason in groups:
            lines += ["Not applicable, so left out of the scores, because %s: %s ([not applicable checks](%s#not-applicable-checks))."
                      % (NOT_APPLICABLE_WHY[reason], ", ".join(groups[reason]), eip_docs), ""]
    return lines


def section_repo_health(report, eip_docs, checks_line=None):
    categories = report.get("categories") or []
    headline = ", ".join("%s %s" % (_cell(c.get("name", "")), score_text(c.get("score"))) for c in categories)
    out = ["<details>", "<summary><b>Repo health: %s</b> (%s)</summary>" % (score_text(report.get("score")), headline), "",
           "The repo health score runs from 0 to 100. Each category score is the share of its checks that pass (a skipped "
           "or not applicable check does not count), and the overall score is the average of the category scores that "
           "have a check to count. The checks read only the repository's files at the commit this run checked out; "
           "[what each check looks for](%s). The weekly repo health report uses the same checks and the same rules, so "
           "the overall repo health score here is the weekly report's Repo hygiene score." % eip_docs, "",
           "| Category | Score | Checks passed |", "| --- | --- | --- |"]
    for c in categories:
        checks = c.get("checks") or []
        passed = sum(1 for k in checks if k.get("status") == "pass")
        scored = sum(1 for k in checks if k.get("status") not in ("skipped", "not-applicable"))
        out.append("| %s | %s | %d of %d |" % (_cell(c.get("name", "")), score_text(c.get("score")), passed, scored))
    out.append("")
    out += not_applicable_lines(report, eip_docs)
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


def build_body(report, env, budget=MAX_BYTES, records=None):
    """Returns (issue body, full text). The full text always holds every section; the body fits the budget.

    records is the document that collect writes; without it the issue carries the repo health section only."""
    server = env.get("SERVER_URL") or "https://github.com"
    repo, branch = env["EIP_REPO"], env.get("DEFAULT_BRANCH") or "main"
    run_url = "%s/%s/actions/runs/%s" % (server, repo, env.get("RUN_ID", ""))
    eip_base = "%s/%s/blob/%s" % (server, env.get("EIP_REPOSITORY", ""), env.get("EIP_REF", ""))
    built = env.get("BUILD_TIME") or datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    when = datetime.datetime.strptime(built, "%Y-%m-%dT%H:%M:%SZ").strftime("%d %b %Y at %H:%M UTC")
    build_line = ("Built on %s by [workflow run %s](%s). [What this issue shows](%s/docs/dashboard-issue.md). %s"
                  % (when, env.get("RUN_ID", ""), run_url, eip_base, RUN_MARKER))
    health_docs = eip_base + "/reporting/repo-health/README.md"
    pointer = "The %%s is in the [job summary of workflow run %s](%s), because the issue body has a size limit. %s" % (
        env.get("RUN_ID", ""), run_url, RUN_MARKER)
    sections = [("repo health section", section_repo_health(report, health_docs))]
    if records is None:
        head = [MARKER, ""] + section_needs_you(build_line)
    else:
        def run_link(run_id):
            return "%s/%s/actions/runs/%s" % (server, repo, run_id or env.get("RUN_ID", ""))

        def pull_link(number):
            return "%s/%s/pull/%d" % (server, repo, number)
        all_records, (chosen, kind) = review_data(records)
        days = _whole(records.get("days"), 1, 90) or DEFAULT_DAYS
        items = needs_you(records, all_records, chosen, kind, run_link, pull_link,
                          eip_base + "/docs/dashboard-issue.md#how-the-issue-reads-review-records")
        setup = setup_checks.clean_setup(records.get("setup"))
        links = setup_checks.Links(server, env.get("EIP_REPOSITORY", ""), env.get("EIP_REF", ""), repo)
        if setup is not None:
            items += setup_checks.needs_you_items(setup, days, links)
        head = [MARKER, "", "## Needs you now", ""] + (["- " + i for i in items] or ["Nothing needs you now."]) + [
            "", coverage_line(records, all_records, kind) + " " + RUN_MARKER, "", build_line, ""]  # the coverage moves
        # with the clock, so a day with no new record changes no content
        if chosen:
            sections += [("gate trend section", section_gate_trend(chosen, kind, run_link)),
                         ("risk section", section_risk(chosen, kind, days)),
                         ("active findings section", section_findings(chosen, kind)),
                         ("baseline debt section", section_baseline(chosen, kind)),
                         ("suppressions and dismissals section", section_suppressions(chosen, kind)),
                         ("AI usage and cost section", section_ai(chosen, kind, days))]
        sections += [("review effort section", section_effort(all_records, days)),
                     ("open pull requests section", section_pulls(records, pull_link))]
        if setup is not None:
            sections += [("EIP version section", setup_checks.section_currency(setup, links)),
                         ("setup checks section", setup_checks.section_checks(setup, days, links))]

    def render():
        return hygiene("\n".join(head + [line for _, lines in sections for line in lines]), server, repo, branch)

    full = body = render()
    if len(body.encode("utf-8")) > budget:  # the longest tables go first: the checks by category
        sections[0] = (sections[0][0], section_repo_health(report, health_docs, pointer % "table of checks by category"))
        body = render()
    index = len(sections) - 1
    while len(body.encode("utf-8")) > budget and index >= 0:  # then whole sections, from the end of the order
        sections[index] = (sections[index][0], [pointer % sections[index][0], ""])
        body = render()
        index -= 1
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
RECORDS_VERSION = "1.1"
SHA = re.compile(r"[0-9a-f]{40}")
DIGITS = re.compile(r"[0-9]{1,20}")
UTC_TIME = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z")
USED_KINDS = ("merge-queue", "pull-request")
GATES = ("pass", "fail", "advisory")
PR_GATES = GATES + ("running", "no-run", "older", "no-record", "fork", "unknown")
TIERS = ("Low", "Medium", "High", "Critical")
SEVERITIES = ("Blocker", "Major", "Minor", "Info")
AI_STATUSES = ("completed", "failed", "skipped", "disabled")
CURRENCY = re.compile(r"[A-Z]{3}")
GATE_WORDS = {"pass": "pass", "fail": "**fail**", "advisory": "advisory (reported, does not block)"}
PR_GATE_WORDS = dict(GATE_WORDS, **{
    "running": "review still running", "no-run": "no review run on this commit yet",
    "older": "review older than the window, so its record was not read",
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
            {"score": _whole(effort.get("score"), 1, 5), "minutes": _whole(effort.get("minutes"), 0, 240)},
            "templates": setup_checks.templates_state(record) if isinstance(record.get("templates"), dict) else None}


def _is_review_run(run, repo, workflow, sha):
    """A run of the review workflow (exact path) from a pull_request event on sha, from a branch of repo."""
    if not isinstance(run, dict) or _whole(run.get("id"), 1, 10 ** 20) is None:
        return False
    head = run.get("head_repository")
    return (run.get("path") == workflow and run.get("head_sha") == sha and run.get("event") == "pull_request"
            and isinstance(head, dict) and str(head.get("full_name", "")).lower() == repo.lower())


def _pull_gate(gh, repo, workflow, sha, records_by_run, cutoff):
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
    if record:
        return record["gate"]
    created = agg.parse_time(newest.get("created_at"))
    return "older" if created is not None and created < cutoff else "no-record"


def _pull_head(item, repo):
    """(number, head SHA, from this repository) of a pull request listing item, or None when a value is malformed."""
    head = item.get("head") if isinstance(item, dict) else None
    number = _whole(item.get("number"), 1) if isinstance(head, dict) else None
    sha = head.get("sha") if number is not None else None
    if not isinstance(sha, str) or not SHA.fullmatch(sha):
        return None
    head_repo = head.get("repo") if isinstance(head.get("repo"), dict) else {}
    return number, sha, str(head_repo.get("full_name", "")).lower() == repo.lower()


def open_pulls(gh, repo, workflow, records_by_run, cutoff):
    """Up to 30 open pull requests, newest first: number and the gate on the current head commit. No title, no author."""
    data = gh.get_json("repos/%s/pulls?state=open&sort=created&direction=desc&per_page=%d&page=1" % (repo, MAX_OPEN_PULLS))
    if not isinstance(data, list):
        raise agg.AggregateError("the pull request listing is not a list")
    out = []
    for head in filter(None, (_pull_head(item, repo) for item in data[:MAX_OPEN_PULLS])):
        number, sha, same_repo = head
        try:
            gate = _pull_gate(gh, repo, workflow, sha, records_by_run, cutoff) if same_repo else "fork"
        except agg.AggregateError:
            gate = "unknown"
        out.append({"number": number, "gate": gate})
    return out


def kind_refusal(source):
    """The reason code that refuses a run by its kind (from the Actions API) before any download, or None."""
    if source["kind"] == "pull-request-target":
        return "pull-request-target-unsupported"
    if source["kind"] == "fork":
        return "fork-run"
    return None if source["kind"] in USED_KINDS else "not-a-review-run"


def _read_record(gh, repo, artefact, source, schema):
    """The validated record of one artefact of a run of a used kind, or Refused with the reason code."""
    if artefact["size"] > agg.RECORD_CAP + agg.ZIP_OVERHEAD:
        raise agg.Refused("archive-too-large")
    try:
        archive = gh.get_bytes("repos/%s/actions/artifacts/%s/zip" % (repo, artefact["id"]))
    except agg.AggregateError:
        raise agg.Refused("download-failed")
    return agg.validate_record(agg.extract_member(archive), source, schema)


def collect(gh, repo, workflow, prefix, days, schema, now=None, branch=None, eip_repository=None):
    """Reads the dashboard records of the review workflow's runs in the window, with the aggregate's listing, validation,
    binding and normalisation. Returns the records document that build reads; refusals carry a reason code. With branch
    and eip_repository it also reads the setup part (version currency and setup checks), which never fails the run."""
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
    eligible = []
    for artefact in newest.values():  # refused by kind before they count toward the cap
        reason = kind_refusal(runs[artefact["run"]])
        if reason:
            doc["refusals"].append({"run": artefact["run"], "reason": reason})
        else:
            eligible.append(artefact)
    doc["overLimit"] = max(0, len(eligible) - MAX_RECORDS)
    for artefact in eligible[:MAX_RECORDS]:
        try:
            record = _read_record(gh, repo, artefact, runs[artefact["run"]], schema)
        except agg.Refused as reason:
            doc["refusals"].append({"run": artefact["run"], "reason": str(reason)})
            continue
        doc["records"].append(project(record, runs[artefact["run"]]))
    try:
        doc["openPullRequests"] = open_pulls(gh, repo, workflow, {r["runId"]: r for r in doc["records"]}, cutoff)
    except agg.AggregateError as error:
        doc["pullRequestsError"] = agg.clean(str(error))[:200]
    if branch and eip_repository:
        doc["setup"] = setup_checks.read_setup(gh, repo, branch, eip_repository, prefix, days, now)
        # The newest record of the source set (merge queue runs, else pull request runs) says whether the template files
        # match the policy; a run of the default branch writes no record, so this is the newest review of a proposed or
        # queued commit.
        _, (chosen, _kind) = review_data(doc)
        doc["setup"]["templates"] = (chosen[-1].get("templates") if chosen else None) or {"state": "none", "files": []}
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


# ---------------------------------------------------------------- review sections

def _record_ok(entry):
    """True for a records-document entry of the shape project() writes; anything else is skipped."""
    return (isinstance(entry, dict) and isinstance(entry.get("runId"), str) and DIGITS.fullmatch(entry["runId"])
            and entry.get("kind") in USED_KINDS and isinstance(entry.get("createdAt"), str)
            and UTC_TIME.fullmatch(entry["createdAt"]) and entry.get("gate") in GATES
            and isinstance(entry.get("counts"), dict) and isinstance(entry.get("ai"), dict))


def review_data(doc):
    """The validated records, the source set (merge queue runs when there are any, else pull request runs), oldest
    first, and its kind."""
    records = [r for r in (doc.get("records") or []) if _record_ok(r)]
    records.sort(key=lambda r: (r["createdAt"], int(r["runId"])))
    queue = [r for r in records if r["kind"] == "merge-queue"]
    return records, (queue, "merge-queue") if queue else ([r for r in records if r["kind"] == "pull-request"], "pull-request")


def _n(value):
    return "%d" % value if _whole(value) is not None else "unknown"


def _when(created):
    return datetime.datetime.strptime(created, "%Y-%m-%dT%H:%M:%SZ").strftime("%d %b %Y %H:%M UTC")


def _median(values):
    values = sorted(values)
    if not values:
        return None
    middle = len(values) // 2
    return values[middle] if len(values) % 2 else (values[middle - 1] + values[middle]) / 2.0


def _num(value):
    return ("%.1f" % value).rstrip("0").rstrip(".") if isinstance(value, float) else "%d" % value


def _folded(summary, body):
    return ["<details>", "<summary><b>%s</b></summary>" % summary, ""] + body + ["</details>", ""]


def _count_table(title, counts, words=None, order=None):
    """A two-column table sorted by count (or by order), at most MAX_ROWS rows; keys are escaped."""
    keys = [k for k in order if k in counts] + sorted(k for k in counts if k not in order) if order else \
        sorted(counts, key=lambda k: (-counts[k], k))
    rows = ["| %s | Active findings |" % title, "| --- | --- |"]
    rows += ["| %s | %d |" % ((words or {}).get(k) or _cell(k), counts[k]) for k in keys[:MAX_ROWS]]
    if len(keys) > MAX_ROWS:
        rows.append("| %d more | %d |" % (len(keys) - MAX_ROWS, sum(counts[k] for k in keys[MAX_ROWS:])))
    return rows + [""]


def section_gate_trend(chosen, kind, run_url):
    recent = chosen[-TREND_RUNS:]
    totals = {g: sum(1 for r in recent if r["gate"] == g) for g in GATES}
    summary = "Gate trend: %d pass, %d fail, %d advisory over the last %d %s" % (
        totals["pass"], totals["fail"], totals["advisory"], len(recent), SOURCE_WORDS[kind][0])
    body = [SOURCE_WORDS[kind][1], "",
            "The gate is EIP's merge check. Pass: the deterministic checks found nothing that blocks a merge. Fail: they "
            "found something that does. Advisory: the run reports its findings without blocking (advisory mode). Oldest "
            "run first.", "", "| Workflow run | Started | Gate |", "| --- | --- | --- |"]
    body += ["| [%s](%s) | %s | %s |" % (r["runId"], run_url(r["runId"]), _when(r["createdAt"]), GATE_WORDS[r["gate"]])
             for r in recent]
    return _folded(summary, body + [""])


def section_risk(chosen, kind, days):
    newest = chosen[-1]
    tier = newest.get("riskTier") if newest.get("riskTier") in TIERS else "unknown"
    score = _whole(newest.get("riskScore"), 0, 100)
    score_text = "" if score is None else " (score %d of 100)" % score
    counts = {t: sum(1 for r in chosen if r.get("riskTier") == t) for t in TIERS}
    body = [SOURCE_WORDS[kind][1], "",
            "The risk tier (Low, Medium, High or Critical) and the risk score (0 to 100) are EIP's estimate of how risky a "
            "change is to merge. It combines the number of files touched, the components they belong to, the conditional "
            "and branching logic and the cyclomatic complexity (the number of paths through the code) of the change, its "
            "data and API dependencies, its test impact, and how much of it EIP could not measure.", "",
            "The newest run is %s%s. Runs per risk tier over the last %d days:" % (tier, score_text, days), "",
            "| Risk tier | Runs |", "| --- | --- |"] + ["| %s | %d |" % (t, counts[t]) for t in TIERS] + [""]
    return _folded("Risk: %s%s on the newest run" % (tier, score_text), body)


def section_findings(chosen, kind):
    newest = chosen[-1]
    counts = newest["counts"]
    body = [SOURCE_WORDS[kind][1], "",
            "From the newest run. Active findings are the findings that are not suppressed or dismissed. A plugin is the "
            "EIP check that reported the finding (Host means EIP itself, for example a configuration problem); a category "
            "is the kind of problem, for example Security or Architecture.", ""]
    body += _count_table("Severity", _counts_map(counts.get("countsBySeverity")), SEVERITY_WORDS, SEVERITIES)
    body += _count_table("Plugin", _counts_map(counts.get("countsByPlugin")))
    body += _count_table("Category", _counts_map(counts.get("countsByCategory")))
    return _folded("Active findings: %s on the newest run" % _n(counts.get("activeFindings")), body)


def section_baseline(chosen, kind):
    counts = chosen[-1]["counts"]
    explain = ("The baseline is the set of findings recorded for the default branch. New findings are not in it; "
               "existing findings were already there, which is debt carried from earlier work. Configuration "
               "(EIP-Config) and AI findings are not counted.")
    if counts.get("baselineProvided") is not True:
        return _folded("Baseline debt: no baseline", [SOURCE_WORDS[kind][1], "", explain, "",
                                                      "The newest run had no baseline to compare with.", ""])
    return _folded("Baseline debt: %s new, %s existing" % (_n(counts.get("newFindings")), _n(counts.get("existingFindings"))),
                   [SOURCE_WORDS[kind][1], "", explain, "", "| Findings | Count |", "| --- | --- |",
                    "| New (not in the baseline) | %s |" % _n(counts.get("newFindings")),
                    "| Existing (baseline debt) | %s |" % _n(counts.get("existingFindings")), ""])


def section_suppressions(chosen, kind):
    counts = chosen[-1]["counts"]
    return _folded("Suppressions and dismissals: %s suppressed, %s dismissed" % (
        _n(counts.get("suppressedFindings")), _n(counts.get("dismissedFindings"))),
        [SOURCE_WORDS[kind][1], "",
         "From the newest run. A suppressed finding is hidden from the gate by the policy, by an inline `eip-ignore` "
         "comment or by a recorded dismissal. Dismissed findings are the suppressed findings that a maintainer dismissed "
         "with the `/eip dismiss` command.", "", "| Findings | Count |", "| --- | --- |",
         "| Suppressed (dismissed ones included) | %s |" % _n(counts.get("suppressedFindings")),
         "| Dismissed with `/eip dismiss` | %s |" % _n(counts.get("dismissedFindings")), ""])


def _money(amount, currency):
    """An amount with two decimals; a cost above zero but under one hundredth reads "< 0.01", never "0.00"."""
    return "< 0.01 %s" % currency if 0 < amount < 0.005 else "%.2f %s" % (amount, currency)


def section_ai(chosen, kind, days):
    enabled = sum(1 for r in chosen if r["ai"].get("enabled") is True)
    statuses = {s: sum(1 for r in chosen if r["ai"].get("status") == s) for s in AI_STATUSES}
    inputs = sum(_whole(r["ai"].get("inputTokens")) or 0 for r in chosen)
    outputs = sum(_whole(r["ai"].get("outputTokens")) or 0 for r in chosen)
    costs, unknown = {}, 0
    for r in chosen:
        if r["ai"].get("status") != "completed":
            continue
        cost, currency = r["ai"].get("estimatedCost"), r["ai"].get("currency")
        if (isinstance(cost, (int, float)) and not isinstance(cost, bool) and 0 <= cost <= 10 ** 9
                and isinstance(currency, str) and CURRENCY.fullmatch(currency)
                and (currency in costs or len(costs) < agg.MAX_CURRENCIES)):
            costs[currency] = costs.get(currency, 0) + cost
        else:
            unknown += 1
    cost_text = ", ".join(_money(costs[c], c) for c in sorted(costs)) or "no cost reported"
    body = [SOURCE_WORDS[kind][1], "",
            "Over the %d %s of the last %d days. AI review is advisory and never blocks a merge. The cost is an estimate "
            "from the token rates in the policy, not a bill, and each currency is summed apart." % (
                len(chosen), SOURCE_WORDS[kind][0], days), "",
            "| AI status | Runs |", "| --- | --- |"] + ["| %s | %d |" % (AI_WORDS[s], statuses[s]) for s in AI_STATUSES]
    body += ["", "| Measure | Total |", "| --- | --- |", "| Runs with AI review on | %d |" % enabled,
             "| Input tokens (text sent to the model) | %d |" % inputs,
             "| Output tokens (text the model wrote) | %d |" % outputs, "| Estimated cost | %s |" % cost_text,
             "| Completed AI runs with no cost reported | %d |" % unknown, ""]
    return _folded("AI usage and cost: %d of %d runs with AI on, %s" % (enabled, len(chosen), cost_text), body)


def section_effort(records, days):
    runs = [r for r in records if r["kind"] == "pull-request" and isinstance(r.get("reviewEffort"), dict)]
    scores = [s for s in (_whole(r["reviewEffort"].get("score"), 1, 5) for r in runs) if s is not None]
    minutes = [m for m in (_whole(r["reviewEffort"].get("minutes"), 0, 240) for r in runs) if m is not None]
    explain = ("Review effort is EIP's estimate of the time a person needs to review a pull request: a score from 1 "
               "(quick) to 5 (long) and a number of minutes. This is **pull request data**: same-repository pull "
               "request runs of the last %d days, whatever the source of the other sections." % days)
    if not scores or not minutes:
        return _folded("Review effort: no estimate in the window", [explain, "", "No run in the window has an estimate.", ""])
    summary = "Review effort: median %s of 5 (%s minutes), highest %d of 5 (%d minutes)" % (
        _num(_median(scores)), _num(_median(minutes)), max(scores), max(minutes))
    return _folded(summary, [explain, "", "| Measure | Median | Highest |", "| --- | --- | --- |",
                             "| Score (1 to 5) | %s | %d |" % (_num(_median(scores)), max(scores)),
                             "| Minutes | %s | %d |" % (_num(_median(minutes)), max(minutes)),
                             "| Runs with an estimate | %d | |" % len(runs), ""])


def section_pulls(doc, pull_url):
    pulls = [p for p in (doc.get("openPullRequests") or [])
             if isinstance(p, dict) and _whole(p.get("number"), 1) is not None and p.get("gate") in PR_GATES][:MAX_OPEN_PULLS]
    failing = sum(1 for p in pulls if p["gate"] == "fail")
    body = ["Up to %d open pull requests, newest first, with the gate of the newest review run on each one's current "
            "commit. Titles and authors are not shown, because anyone who opens a pull request writes them; follow the "
            "link to read them." % MAX_OPEN_PULLS, ""]
    if doc.get("pullRequestsError"):
        body += ["The open pull requests could not be listed; the job summary of the run says why.", ""]
    elif not pulls:
        body += ["There are no open pull requests.", ""]
    else:
        body += ["| Pull request | Gate on its current commit |", "| --- | --- |"]
        body += ["| [#%d](%s) | %s |" % (p["number"], pull_url(p["number"]), PR_GATE_WORDS[p["gate"]]) for p in pulls]
        body.append("")
    return _folded("Open pull requests: %d open, %d with a failing gate" % (len(pulls), failing), body)


def needs_you(doc, records, chosen, kind, run_url, pull_url, docs_url):
    """The items of "Needs you now", each one line in plain English with a link."""
    items = []
    if doc.get("error"):
        items.append("EIP could not read the review runs of `%s`, so the review sections are missing. The [job summary "
                     "of this run](%s) says why." % (md_escape(doc.get("reviewWorkflow", "")), run_url(None)))
    elif not records:
        items.append("No valid EIP review record was found in the last %d days, so the review sections are empty. Check "
                     "that `%s` reviews pull requests and keeps its artefacts long enough ([how the issue reads "
                     "records](%s))." % (_whole(doc.get("days"), 1, 90) or DEFAULT_DAYS,
                                         md_escape(doc.get("reviewWorkflow", "")), docs_url))
    if kind == "merge-queue" and chosen and chosen[-1]["gate"] == "fail":  # pull request data: the failing-PR line
        newest = chosen[-1]
        items.append("The EIP gate failed on the newest %s, [workflow run %s](%s): its checks found %s active findings, "
                     "and a failing gate blocks a merge." % ("merge queue run", newest["runId"],
                                                              run_url(newest["runId"]), _n(newest["counts"].get("activeFindings"))))
    failing = [p["number"] for p in (doc.get("openPullRequests") or [])
               if isinstance(p, dict) and _whole(p.get("number"), 1) is not None and p.get("gate") == "fail"]
    if failing:
        items.append("%d open pull request%s fail%s the EIP gate on the current commit: %s." % (
            len(failing), "" if len(failing) == 1 else "s", "s" if len(failing) == 1 else "",
            ", ".join("[#%d](%s)" % (n, pull_url(n)) for n in failing[:10]) + (" and more" if len(failing) > 10 else "")))
    return items


def coverage_line(doc, records, kind):
    """States how much of the window the records cover, and how many were refused."""
    days = _whole(doc.get("days"), 1, 90) or DEFAULT_DAYS
    refused = len(doc.get("refusals") or [])
    refused_text = (" %d record%s refused; the job summary of the run lists why." % (refused, " was" if refused == 1 else "s were")
                    if refused else "")
    if not records:
        return "Review data: none in the last %d days.%s" % (days, refused_text)
    collected = datetime.datetime.strptime(doc["collectedAt"], "%Y-%m-%dT%H:%M:%SZ") if UTC_TIME.fullmatch(
        str(doc.get("collectedAt"))) else None
    oldest = datetime.datetime.strptime(records[0]["createdAt"], "%Y-%m-%dT%H:%M:%SZ")
    covered = min(days, max(1, (collected - oldest).days + 1)) if collected else days
    retention = (" Review artefacts are kept 14 days unless the review caller sets `artifact-retention-days`; set it to %d "
                 "or more to fill the window." % days if covered < days else "")
    return ("Review data: %d record%s (the `dashboard-record.json` file each EIP review uploads) covering the last %d of %d "
            "days, read from %s.%s%s" % (len(records), "" if len(records) == 1 else "s", covered, days,
                                         SOURCE_WORDS[kind][0], retention, refused_text))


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
    branch, eip_repository = env.get("DEFAULT_BRANCH") or "", env.get("EIP_REPOSITORY") or ""
    if branch and not re.fullmatch(BRANCH_PATTERN, branch):
        raise SystemExit("::error::DEFAULT_BRANCH is malformed")
    if eip_repository and (not REPO_PATTERN.match(eip_repository) or set(eip_repository.split("/")) & {".", ".."}):
        raise SystemExit("::error::EIP_REPOSITORY must look like owner/name")
    doc = collect(gh or agg.GhClient(), repo, workflow, prefix, days, schema, branch=branch or None,
                  eip_repository=eip_repository or None)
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
    b.add_argument("--records", help="the records document that collect wrote; without it, repo health only")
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
                  ("SERVER_URL", r"https://[A-Za-z0-9.-]+(:[0-9]+)?"), ("DEFAULT_BRANCH", BRANCH_PATTERN))
        for name, pattern in checks:
            if not re.fullmatch(pattern, env.get(name, "")):
                raise SystemExit("::error::%s is missing or malformed" % name)
        with open(args.report, encoding="utf-8") as handle:
            report = json.load(handle)
        records = None
        if args.records:
            with open(args.records, encoding="utf-8") as handle:
                records = json.load(handle)
            if not isinstance(records, dict):
                raise SystemExit("::error::the records document is not a JSON object")
        body, full = build_body(report, env, records=records)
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
