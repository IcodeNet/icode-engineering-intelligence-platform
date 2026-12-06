#!/usr/bin/env python3
"""Builds and maintains the EIP dashboard issue for eip-dashboard-issue.yml (step 1 of docs/design/eip-dashboard-issue.md).

  build    reads the repo health report (default_report.py --format json) and writes the issue body and the full text
  publish  finds or creates the one status issue that the github-actions app owns and edits it only when its content changes

Every value comes from the environment, never from the command line text of the workflow:
  EIP_REPO            <owner>/<repo> the issue lives in
  DEFAULT_BRANCH      default branch, for absolute blob links
  SERVER_URL          https://github.com (or the GitHub host of the run)
  RUN_ID              the run that builds the issue, linked from the body
  EIP_REPOSITORY, EIP_REF   the EIP checkout, for the links to EIP's docs
  BUILD_TIME          optional ISO 8601 time; default now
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


def main(argv=None, env=None):
    env = dict(os.environ if env is None else env)
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = parser.add_subparsers(dest="command", required=True)
    b = sub.add_parser("build")
    b.add_argument("--report", required=True)
    b.add_argument("--body", required=True)
    b.add_argument("--full", required=True)
    p = sub.add_parser("publish")
    p.add_argument("--body", required=True)
    p.add_argument("--full", help="the full text, written to the job summary")
    args = parser.parse_args(argv)
    repo = env.get("EIP_REPO", "")
    if not REPO_PATTERN.match(repo):
        raise SystemExit("::error::EIP_REPO must look like owner/name")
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
