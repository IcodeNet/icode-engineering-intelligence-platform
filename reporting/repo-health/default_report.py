#!/usr/bin/env python3
"""Default repo health report generator (Python 3 standard library only).

Usage: default_report.py [--repo PATH] [--details-dir DIR] [--format markdown|json]
                         [--flow-snapshot FILE [--week-json FILE] [--history FILE] [--issue-label LABEL] [--stuck-after-days N]
                          [--exclude-author-reviews] [--docs-url URL]]

Inspects the checked-out repository with simple, deterministic, language-agnostic checks and
prints the report to standard output. Line 1 of the Markdown report is the issue title
(`# Title`). With `--details-dir`, one Markdown file per category is written as `01-xxx.md`,
`02-xxx.md` and so on, which the weekly workflow posts as issue comments.

With `--flow-snapshot` (the file that `delivery_flow.py collect` writes), the Markdown report opens with a
three-sentence headline and two scores, Delivery health and Repo hygiene, then the delivery flow, blockages, and quality
and stability sections, and ends with the week's numbers as a hidden JSON block; `--week-json` also writes those numbers to a file.
The file checks below make up the Repo hygiene score. A missing or unreadable snapshot gives the same layout with
the delivery parts marked as not available. Without `--flow-snapshot` the report holds the file checks only.

The script always exits 0 (a report never blocks a pull request) and makes no network calls.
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


CATEGORIES = [
    ("documentation", "Documentation", documentation),
    ("ci", "CI", ci),
    ("testing", "Testing", testing),
    ("hygiene", "Hygiene", hygiene),
]


def category_score(checks):
    scored = [c for c in checks if c["status"] != "skipped"]
    if not scored:
        return None
    return round(100 * sum(c["status"] == "pass" for c in scored) / len(scored))


def build(root):
    files = list(walk(root))
    categories = []
    for cid, name, fn in CATEGORIES:
        checks = fn(root, files)
        categories.append({"id": cid, "name": name, "score": category_score(checks), "checks": checks})
    scores = [c["score"] for c in categories if c["score"] is not None]
    overall = round(sum(scores) / len(scores)) if scores else None
    return {"title": f"Repo health: {root.name} ({overall}/100)", "repository": root.name,
            "score": overall, "categories": categories}


MARK = {"pass": "pass", "fail": "FAIL", "skipped": "skipped"}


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
    for cap in (flow.MAX_LISTED, 10, 5, 3, 0):
        flow.cap_lists(week, cap)
        body = _flow_body(report, week, flow, escape, docs_url)
        if len(body.encode("utf-8")) <= flow.BODY_BUDGET:
            break
    return body, week


def _flow_body(report, week, flow, escape, docs_url):
    delivery = week["scores"]["delivery"]["score"]
    title = "Repo health: {} (delivery {}, hygiene {})".format(
        report["repository"], "n/a" if delivery is None else f"{delivery}/100", score_text(report["score"]))
    hygiene = ["## Repo hygiene", "", f"Repo hygiene score: {score_text(report['score'])}", "",
               "| Category | Score |", "| --- | --- |"]
    hygiene += [f"| {c['name']} | {score_text(c['score'])} |" for c in report["categories"]]
    hygiene += ["", "Each category has a detail comment below. Checks are deterministic and run on the checked-out files only. "
                "CI stands for continuous integration: the automatic build and test runs, here the workflows in "
                "`.github/workflows`.", ""]
    return "\n".join([f"# {title}", "", flow.render_sections(week, escape, docs_url), "\n".join(hygiene), flow.hidden_block(week)])


def main(argv):
    parser = argparse.ArgumentParser(description="Default repo health report generator")
    parser.add_argument("--repo", default=".", help="repository root (default: current folder)")
    parser.add_argument("--details-dir", help="write one Markdown file per category here")
    parser.add_argument("--format", choices=["markdown", "json"], default="markdown")
    parser.add_argument("--flow-snapshot", help="delivery flow snapshot from delivery_flow.py collect (adds delivery flow)")
    parser.add_argument("--week-json", help="with --flow-snapshot: write the week's numbers (eip-repo-health-week) here")
    parser.add_argument("--stuck-after-days", type=int, default=5, help="an open pull request older than this is stuck (1 to 90)")
    parser.add_argument("--exclude-author-reviews", action="store_true", help="ignore reviews and verdicts by the author")
    parser.add_argument("--docs-url", default=None,
                        help="the page the report links to for its rules (default: DEFAULT_DOCS_URL of delivery_flow.py)")
    parser.add_argument("--history", help="with --flow-snapshot: the earlier report issues that delivery_flow.py history saved")
    parser.add_argument("--issue-label", default="repo-health", help="the label the earlier report issues carry (default repo-health)")
    args = parser.parse_args(argv[1:])
    try:
        report = build(pathlib.Path(args.repo).resolve())
        if args.details_dir:
            write_details(report, pathlib.Path(args.details_dir))
        if args.flow_snapshot is not None and args.format == "markdown":
            flow = _load("delivery_flow", HERE / "delivery_flow.py")
            options = flow.options_from(args.stuck_after_days, "", args.exclude_author_reviews, issue_label=args.issue_label)
            body, week = flow_report(report, flow.load_snapshot(args.flow_snapshot), options, args.docs_url,
                                     history=flow.load_history(args.history))
            if args.week_json:
                out = pathlib.Path(args.week_json)
                out.parent.mkdir(parents=True, exist_ok=True)
                out.write_text(json.dumps(week, indent=2, sort_keys=True) + "\n", encoding="utf-8")
            sys.stdout.write(body)
        elif args.format == "json":
            sys.stdout.write(json.dumps(report, indent=2) + "\n")
        else:
            sys.stdout.write(markdown(report))
    except Exception as err:  # noqa: BLE001 - the report never fails, whatever goes wrong
        # The report never blocks a pull request: describe the problem in the report and exit 0.
        sys.stdout.write(f"# Repo health: report unavailable\n\nThe generator could not read the repository: {err}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
