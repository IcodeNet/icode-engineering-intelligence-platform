#!/usr/bin/env python3
"""Default repo health report generator (Python 3 standard library only).

Usage: default_report.py [--repo PATH] [--details-dir DIR] [--format markdown|json] [--not-applicable SETTING]
                         [--private true|false|unknown]
                         [--flow-snapshot FILE [--week-json FILE] [--history FILE] [--issue-label LABEL] [--stuck-after-days N]
                          [--exclude-author-reviews] [--docs-url URL]]

Inspects the checked-out repository with simple, deterministic, language-agnostic checks and
prints the report to standard output. Line 1 of the Markdown report is the issue title
(`# Title`). With `--details-dir`, one Markdown file per category is written as `01-xxx.md`,
`02-xxx.md` and so on, which the weekly workflow posts as issue comments.

With `--flow-snapshot` (the file that `delivery_flow.py collect` writes), the Markdown report opens with a
three-sentence headline and two scores, Delivery health and Repo hygiene, then the delivery flow, blockages, and quality
and stability sections, and ends with the week's numbers as a hidden JSON block; `--week-json` also writes those numbers to a file.
The file checks below make up the Repo hygiene score; in that report they sit in a folded section at the end, and no
detail files are written. A missing or unreadable snapshot gives the same layout with the delivery parts marked as not
available. Without `--flow-snapshot` the report holds the file checks only.

A check can be marked "not applicable": it then neither counts nor costs points. `--not-applicable` takes `default`
(LICENSE and CODEOWNERS are not applicable when the snapshot says the repository is private), `none` (every check
applies) or a comma-separated list of check ids from NOT_APPLICABLE_IDS; any other value is refused. Without
`--flow-snapshot`, `--private` gives the repository's private flag (`true`, `false`, or `unknown`, the default, which
marks nothing by default); with it, the flag comes from the snapshot and `--private` is refused.

The script exits 0 whatever the repository holds (a report never blocks a pull request), refuses invalid arguments
with exit code 2, and makes no network calls.
"""
import argparse
import json
import pathlib
import re
import sys

HERE = pathlib.Path(__file__).resolve().parent

SKIP_DIRS = {".git", "node_modules", ".venv", "venv", "__pycache__", "dist", "build", "bin", "obj"}
LARGE_FILE_BYTES = 1024 * 1024
TODO_LIMIT = 10
PINNED = re.compile(r"@[0-9a-f]{40}(\s|$)")
USES = re.compile(r"^\s*-?\s*uses:\s*(\S+)")
TODO = re.compile(r"\b(TODO|FIXME)\b")
TEST_FILE = re.compile(r"(^test_.*\.py$)|(_test\.\w+$)|(\.(test|spec)\.\w+$)")
TEST_DIRS = {"test", "tests", "__tests__", "spec", "specs"}


def children(folder):
    """Return the entries of folder in name order, or an empty list when folder is unreadable."""
    try:
        return sorted(folder.iterdir(), key=lambda p: p.name)
    except OSError:
        return []


def walk(root):
    """Yield every file under root in sorted order, skipping vendored and build folders.

    The walk is iterative, so a very deep tree cannot exhaust the recursion limit. Symlinks are
    never followed, and an unreadable folder is skipped on its own.
    """
    # The root itself must be readable; only folders below it are skipped on error.
    stack = sorted(root.iterdir(), key=lambda p: p.name, reverse=True)
    while stack:
        entry = stack.pop()
        try:
            if entry.is_symlink():
                continue
            if entry.is_dir():
                if entry.name not in SKIP_DIRS:
                    stack.extend(reversed(children(entry)))
            elif entry.is_file():
                yield entry
        except OSError:
            continue


def check(cid, title, status, detail):
    return {"id": cid, "title": title, "status": status, "detail": detail}


def exists_any(root, names):
    return any((root / n).is_file() for n in names)


def documentation(root, _files):
    def has(cid, title, names):
        found = exists_any(root, names)
        return check(cid, title, "pass" if found else "fail",
                     "found" if found else "none of: " + ", ".join(names))
    return [
        has("readme", "README present", ["README.md", "README.rst", "README.txt", "README"]),
        has("license", "LICENSE present", ["LICENSE", "LICENSE.md", "LICENSE.txt"]),
        has("codeowners", "CODEOWNERS present",
            ["CODEOWNERS", ".github/CODEOWNERS", "docs/CODEOWNERS"]),
        has("security", "SECURITY.md present", ["SECURITY.md", ".github/SECURITY.md"]),
    ]


def workflow_files(root):
    folder = root / ".github" / "workflows"
    if folder.is_symlink() or not folder.is_dir():
        return []
    return sorted(p for p in children(folder)
                  if p.suffix in (".yml", ".yaml") and not p.is_symlink() and p.is_file())


def read_workflow(path):
    """Read at most LARGE_FILE_BYTES of a workflow file as text."""
    with path.open("rb") as handle:
        return handle.read(LARGE_FILE_BYTES).decode("utf-8", errors="replace")


def ci(root, _files):
    workflows = workflow_files(root)
    results = [check("workflows", "CI workflows present", "pass" if workflows else "fail",
                     f"{len(workflows)} workflow file(s)" if workflows else "no .github/workflows/*.yml")]
    if not workflows:
        results.append(check("pinned", "Third-party actions pinned to full SHAs", "skipped",
                             "no workflows to inspect"))
        return results
    unpinned = []
    for path in workflows:
        try:
            text = read_workflow(path)
        except OSError:
            continue
        for number, line in enumerate(text.splitlines(), 1):
            match = USES.match(line)
            if not match:
                continue
            ref = match.group(1).strip("\"'")
            if ref.startswith("./") or ref.startswith("docker://"):
                continue
            if not PINNED.search(line[line.index("uses:"):] + " "):
                unpinned.append(f"{path.name}:{number} {ref}")
    results.append(check("pinned", "Third-party actions pinned to full SHAs",
                         "fail" if unpinned else "pass",
                         "unpinned: " + "; ".join(unpinned) if unpinned else "all pinned"))
    return results


def testing(root, files):
    dirs = sorted({p.relative_to(root).parts[0] for p in files
                   if len(p.relative_to(root).parts) > 1 and p.relative_to(root).parts[0] in TEST_DIRS})
    nested = sorted({str(p.relative_to(root).parent) for p in files
                     if any(part in TEST_DIRS for part in p.relative_to(root).parts[:-1])})
    named = sorted(str(p.relative_to(root)) for p in files if TEST_FILE.search(p.name))
    found = bool(dirs or nested or named)
    where = (nested or named)[:3]
    return [check("tests", "Tests present", "pass" if found else "fail",
                  "found: " + ", ".join(where) if found else "no tests folder or test files")]


def hygiene(root, files):
    large = []
    todos = 0
    for path in files:
        # A file that cannot be inspected is skipped on its own; the rest of the report stands.
        try:
            size = path.stat().st_size
            if size > LARGE_FILE_BYTES:
                large.append(f"{path.relative_to(root)} ({size // 1024} KiB)")
                continue
            data = path.read_bytes()
        except OSError:
            continue
        if b"\0" in data:
            continue
        todos += len(TODO.findall(data.decode("utf-8", errors="replace")))
    large.sort()
    return [
        check("large-files", "No files over 1 MB", "fail" if large else "pass",
              "; ".join(large) if large else "none"),
        check("todos", f"At most {TODO_LIMIT} TODO/FIXME markers",
              "pass" if todos <= TODO_LIMIT else "fail", f"{todos} marker(s)"),
    ]


# Checks that can be marked "not applicable": every check id, a fixed allow-list. The workflow's not-applicable input
# is checked against the same list (.github/workflows/eip-repo-health.yml, step "Check inputs").
NOT_APPLICABLE_IDS = ("readme", "license", "codeowners", "security", "workflows", "pinned", "tests", "large-files", "todos")
# Not applicable by default in a private repository (the owner's choice, documented in README.md, "Not applicable checks").
PRIVATE_DEFAULT = ("license", "codeowners")
NOT_APPLICABLE_REASONS = {
    "private-repository": "the repository is private, so by EIP's default this file is not needed: {}",
    "setting": "the workflow's `not-applicable` setting marks this check as not applicable",
}
PRIVATE_WHY = {
    "license": "a licence tells people outside the team how they may reuse the code, and only people with access can see it",
    "codeowners": "a CODEOWNERS file names who must review each part of the code, which matters most when outsiders "
                  "can propose changes; in a private team it matters only if branch rules require a code owner's review",
}


class SettingError(ValueError):
    pass


def parse_not_applicable(value):
    """The not-applicable setting: "default", "none" or a tuple of check ids from NOT_APPLICABLE_IDS.

    Spaces around the commas are allowed; any other character, an empty item, a repeated id or an id that is not on the
    allow-list is refused with SettingError, so no free text reaches the report."""
    text = (value if value is not None else "").replace(" ", "")
    if text in ("", "default"):
        return "default"
    if text == "none":
        return "none"
    if not re.fullmatch(r"[a-z, -]{1,200}", text):
        raise SettingError("use default, none or check ids separated by commas: " + ", ".join(NOT_APPLICABLE_IDS))
    ids = text.split(",")
    for cid in ids:
        if cid not in NOT_APPLICABLE_IDS:
            raise SettingError("a check id is not on the allow-list; use: " + ", ".join(NOT_APPLICABLE_IDS))
    if len(set(ids)) != len(ids):
        raise SettingError("a check id is listed twice")
    return tuple(ids)


def resolve_not_applicable(setting, private):
    """The checks that do not apply, as {check id: reason code}, from the setting and the repository's private flag
    (True, False or None when it could not be read)."""
    if setting == "none":
        return {}
    if setting == "default":
        return {cid: "private-repository" for cid in PRIVATE_DEFAULT} if private is True else {}
    return {cid: "setting" for cid in setting}


def not_applicable_text(cid, reason):
    if reason == "private-repository":
        return NOT_APPLICABLE_REASONS[reason].format(PRIVATE_WHY[cid])
    return NOT_APPLICABLE_REASONS[reason]


CATEGORIES = [
    ("documentation", "Documentation", documentation),
    ("ci", "CI", ci),
    ("testing", "Testing", testing),
    ("hygiene", "Hygiene", hygiene),
]


def category_score(checks):
    """The share of a category's checks that pass, over the checks that apply: skipped and not applicable checks are
    left out. None when no check of the category applies."""
    scored = [c for c in checks if c["status"] not in ("skipped", "not-applicable")]
    if not scored:
        return None
    return round(100 * sum(c["status"] == "pass" for c in scored) / len(scored))


def build(root, setting="default", private=None):
    """The file checks and the Repo hygiene score. `setting` is parse_not_applicable's result and `private` the
    repository's private flag (None when unknown). A check that does not apply has the status "not-applicable", its
    reason as the detail, and a notApplicable object with the reason code and text."""
    files = list(walk(root))
    skip = resolve_not_applicable(setting, private)
    categories, marked = [], []
    for cid, name, fn in CATEGORIES:
        checks = fn(root, files)
        for c in checks:
            if c["id"] in skip:
                text = not_applicable_text(c["id"], skip[c["id"]])
                c.update(status="not-applicable", detail=text, notApplicable={"reason": skip[c["id"]], "text": text})
                marked.append({"id": c["id"], "category": cid, "title": c["title"], "reason": skip[c["id"]], "text": text})
        categories.append({"id": cid, "name": name, "score": category_score(checks), "checks": checks})
    scores = [c["score"] for c in categories if c["score"] is not None]
    overall = round(sum(scores) / len(scores)) if scores else None
    return {"title": f"Repo health: {root.name} ({score_text(overall)})", "repository": root.name,
            "score": overall, "categories": categories, "private": private,
            "notApplicableSetting": setting if isinstance(setting, str) else "list",
            "notApplicableChecks": [] if isinstance(setting, str) else list(setting),
            "notApplicable": marked}


MARK = {"pass": "pass", "fail": "FAIL", "skipped": "skipped", "not-applicable": "not applicable"}


def score_text(score):
    return "n/a" if score is None else f"{score}/100"


def markdown(report):
    lines = [f"# {report['title']}", "", f"Overall score: {score_text(report['score'])}", "",
             "| Category | Score |", "| --- | --- |"]
    lines += [f"| {c['name']} | {score_text(c['score'])} |" for c in report["categories"]]
    lines += ["", "Each category has a detail comment below. Checks are deterministic and run on the "
              "checked-out files only.", ""]
    return "\n".join(lines)


def detail(category):
    lines = [f"## {category['name']}: {score_text(category['score'])}", "",
             "| Check | Result | Detail |", "| --- | --- | --- |"]
    lines += [f"| {c['title']} | {MARK[c['status']]} | {c['detail'].replace('|', '/')} |"
              for c in category["checks"]]
    return "\n".join(lines) + "\n"


def write_details(report, folder):
    folder.mkdir(parents=True, exist_ok=True)
    for number, category in enumerate(report["categories"], 1):
        (folder / f"{number:02d}-{category['id']}.md").write_text(detail(category), encoding="utf-8")


def _load(name, path):
    import importlib.util
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def flow_report(report, snapshot, options, docs_url=None, history=None):
    """The Markdown report with headline, two scores, delivery flow, blockages, quality and stability, and the week document.
    `history` is the saved list of the report's earlier issues (delivery_flow.load_history), for the stored weeks."""
    flow = _load("delivery_flow", HERE / "delivery_flow.py")
    escape = _load("eip_markdown", HERE.parents[1] / ".github" / "scripts" / "eip_markdown.py").md_escape
    docs_url = docs_url or flow.DEFAULT_DOCS_URL  # the report's own page, which its links point to
    week = flow.analyse(snapshot, report, dict(options, docs_url=docs_url), history=history)
    # The issue body must stay under the 60,000-byte budget of publish-repo-health.sh: long, heavily escaped titles
    # shorten the pull request lists (in the issue and the JSON alike) until it fits.
    for cap in (flow.MAX_LISTED, 10, 5, 3, 2, 1, 0):
        flow.cap_lists(week, cap)
        body = _flow_body(report, week, flow, escape, docs_url)
        if len(body.encode("utf-8")) <= flow.BODY_BUDGET:
            break
    return body, week


def _flow_body(report, week, flow, escape, docs_url):
    delivery = week["scores"]["delivery"]["score"]
    title = "Repo health: {} (delivery {}, hygiene {})".format(
        report["repository"], "n/a" if delivery is None else f"{delivery}/100", score_text(report["score"]))
    return "\n".join([f"# {title}", "", flow.render_sections(week, escape, docs_url),
                      hygiene_section(report, escape, docs_url, flow.LIGHT_MARK), flow.hidden_block(week)])


MAX_DETAIL = 200  # characters of one check's detail in the issue, before escaping


def hygiene_summary(report):
    """The one line that stays visible above the folded file checks: the score and how many checks fail."""
    checks = [c for cat in report["categories"] for c in cat["checks"]]
    applies = [c for c in checks if c["status"] in ("pass", "fail")]
    failing = sum(c["status"] == "fail" for c in applies)
    marked = sum(c["status"] == "not-applicable" for c in checks)
    score = report["score"]
    skipped = sum(c["status"] == "skipped" for c in checks)
    if score is None:
        text = "Repo hygiene: not scored, because no file check applies"
        if skipped:
            text += (" and the pinned actions check could not run" if skipped == 1
                     else " and {} checks could not run".format(skipped))
    else:
        text = "Repo hygiene {}/100 ({}): {} of {} file checks fail".format(score, score_light(score), failing, len(applies))
    if marked:
        text += ", {} not applicable".format(marked)
    return text + " (select to open each check)"


def score_light(score):
    return None if score is None else ("green" if score >= 80 else "amber" if score >= 50 else "red")


def setting_line(report):
    """One sentence on which checks apply: the setting, or the private flag under the default setting. Each check the
    setting lists is named by its title and its id, both fixed text."""
    titles = {c["id"]: c["title"] for cat in report["categories"] for c in cat["checks"]}
    setting = report.get("notApplicableSetting", "default")
    if setting == "list":
        return "The workflow's `not-applicable` setting lists the checks that do not apply here: {}.".format(
            ", ".join("{} (`{}`)".format(titles.get(cid, cid), cid) for cid in report.get("notApplicableChecks", [])))
    if setting == "none":
        return "The workflow's `not-applicable` setting is `none`, so every check applies."
    private = report.get("private")
    if private is True:
        return "GitHub reports this repository as private, so LICENSE and CODEOWNERS are not applicable by EIP's default."
    if private is False:
        return "GitHub reports this repository as public, so every check applies."
    return "Whether the repository is private could not be read this week, so every check applies."


def detail_cell(check, escape):
    """A check's detail for the table: the fixed reason of a not applicable check, or the detail cut to MAX_DETAIL
    characters and escaped, because it can name files in the repository (untrusted text)."""
    text = check["detail"]
    if check["status"] != "not-applicable":
        text = escape(text if len(text) <= MAX_DETAIL else text[:MAX_DETAIL - 1] + "\u2026")
    return text.replace("|", "/")


def category_tables(report, escape):
    lines = []
    for category in report["categories"]:
        lines += [f"### {category['name']}: {score_text(category['score'])}", "",
                  "| Check | Result | Detail |", "| --- | --- | --- |"]
        lines += [f"| {c['title']} | {MARK[c['status']]} | {detail_cell(c, escape)} |" for c in category["checks"]]
        lines.append("")
    return lines


def hygiene_section(report, escape, docs_url, marks=None):
    """The file checks behind Repo hygiene as a folded section at the end of the issue. Each check's detail can hold
    file names from the repository, so it is shortened and escaped; every other word is fixed text."""
    marks = marks or {}
    light = score_light(report["score"])
    lines = ["## Repo hygiene", "", "<details><summary>{}{}</summary>".format(
        (marks[light] + " ") if light in marks else "", hygiene_summary(report)), "",
        "Whether the repository has its basic files and safe settings. Every check runs on the checked-out files only, "
        "with no AI. CI stands for continuous integration: the automatic build and test runs, here the workflows in "
        "`.github/workflows`. A full SHA is the 40-character commit id that fixes the exact code a third-party action runs. "
        "TODO and FIXME are notes left in the code to mark unfinished work.", "",
        setting_line(report),
        "A check marked not applicable neither counts nor costs points. To change which checks apply, set the "
        "workflow's `not-applicable` input; see [not applicable checks]({}#not-applicable-checks).".format(docs_url), "",
        "| Category | Score |", "| --- | --- |"]
    lines += [f"| {c['name']} | {score_text(c['score'])} |" for c in report["categories"]]
    lines += ["", "Repo hygiene is the mean of these category scores, {}. A category score is the share of its checks "
              "that pass, counting only the checks that apply; a category where no check applies has no score and is "
              "left out of the mean.".format(score_text(report["score"])), ""]
    lines += category_tables(report, escape)
    lines += ["</details>", ""]
    return "\n".join(lines)


def not_applicable_arg(value):
    try:
        return parse_not_applicable(value)
    except SettingError as err:
        raise argparse.ArgumentTypeError(str(err))


def private_arg(value):
    """The --private value: True, False or None (unknown). An empty value counts as unknown."""
    words = {"true": True, "false": False, "unknown": None, "": None}
    if value not in words:
        raise argparse.ArgumentTypeError("use true, false or unknown")
    return words[value]


def snapshot_private(snapshot, flow):
    """The repository's private flag from a delivery flow snapshot, or None when it is not there or not a boolean."""
    if isinstance(snapshot, dict) and snapshot.get("schema") == flow.SNAPSHOT_SCHEMA and isinstance(snapshot.get("private"), bool):
        return snapshot["private"]
    return None


def main(argv):
    parser = argparse.ArgumentParser(description="Default repo health report generator")
    parser.add_argument("--repo", default=".", help="repository root (default: current folder)")
    parser.add_argument("--details-dir", help="write one Markdown file per category here (not with --flow-snapshot)")
    parser.add_argument("--format", choices=["markdown", "json"], default="markdown")
    parser.add_argument("--not-applicable", type=not_applicable_arg, default="default",
                        help="default, none, or check ids separated by commas from: " + ", ".join(NOT_APPLICABLE_IDS))
    parser.add_argument("--private", default=None, metavar="true|false|unknown",
                        help="the repository's private flag, without --flow-snapshot (default: unknown)")
    parser.add_argument("--flow-snapshot", help="delivery flow snapshot from delivery_flow.py collect (adds delivery flow)")
    parser.add_argument("--week-json", help="with --flow-snapshot: write the week's numbers (eip-repo-health-week) here")
    parser.add_argument("--stuck-after-days", type=int, default=5, help="an open pull request older than this is stuck (1 to 90)")
    parser.add_argument("--exclude-author-reviews", action="store_true", help="ignore reviews and verdicts by the author")
    parser.add_argument("--docs-url", default=None,
                        help="the page the report links to for its rules (default: DEFAULT_DOCS_URL of delivery_flow.py)")
    parser.add_argument("--history", help="with --flow-snapshot: the earlier report issues that delivery_flow.py history saved")
    parser.add_argument("--issue-label", default="repo-health", help="the label the earlier report issues carry (default repo-health)")
    args = parser.parse_args(argv[1:])
    if args.details_dir and args.flow_snapshot is not None:
        parser.error("--details-dir is not used with --flow-snapshot: the file checks are in the folded Repo hygiene section")
    if args.private is not None and args.flow_snapshot is not None:  # any value given, even "unknown" or empty
        parser.error("--private is not used with --flow-snapshot: the private flag comes from the snapshot")
    try:
        args.private = private_arg(args.private if args.private is not None else "unknown")
    except argparse.ArgumentTypeError as err:
        parser.error("argument --private: " + str(err))
    try:
        root = pathlib.Path(args.repo).resolve()
        if args.flow_snapshot is not None and args.format == "markdown":
            flow = _load("delivery_flow", HERE / "delivery_flow.py")
            snapshot = flow.load_snapshot(args.flow_snapshot)
            report = build(root, args.not_applicable, snapshot_private(snapshot, flow))
            options = flow.options_from(args.stuck_after_days, "", args.exclude_author_reviews, issue_label=args.issue_label)
            body, week = flow_report(report, snapshot, options, args.docs_url, history=flow.load_history(args.history))
            if args.week_json:
                out = pathlib.Path(args.week_json)
                out.parent.mkdir(parents=True, exist_ok=True)
                out.write_text(json.dumps(week, indent=2, sort_keys=True) + "\n", encoding="utf-8")
            sys.stdout.write(body)
            return 0
        report = build(root, args.not_applicable, args.private)
        if args.details_dir:
            write_details(report, pathlib.Path(args.details_dir))
        if args.format == "json":
            sys.stdout.write(json.dumps(report, indent=2) + "\n")
        else:
            sys.stdout.write(markdown(report))
    except Exception as err:  # noqa: BLE001 - the report never fails, whatever goes wrong
        # The report never blocks a pull request: describe the problem in the report and exit 0.
        sys.stdout.write(f"# Repo health: report unavailable\n\nThe generator could not read the repository: {err}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
