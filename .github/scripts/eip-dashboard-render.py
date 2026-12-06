#!/usr/bin/env python3
"""Render the dashboard fleet view, one self-contained HTML page, from the aggregated dataset.

Reads ``<data>/index.json`` and ``<data>/<owner>/<repo>/<runId>-<attempt>.json`` (written by
eip-dashboard-aggregate.py) and writes ``site/index.html``: one row per repository with the EIP version, the last
run, the last gate and where it came from, the risk tier, record and gate counts, fork records, a gate trend over the
last trusted runs and a stale badge. A Runs section reads ``<data>/<owner>/<repo>/runs.json`` and shows, per
repository, the queued and in-progress runs and the failed runs of the review workflow, with the time the runs
were listed. The page shows counts only, never finding details.

The dataset is untrusted: every string is escaped, no link or markup is taken from it, links to GitHub are built only
from repository names that match ``owner/name`` and run ids that are digits only, and the page carries a Content-Security-Policy that blocks scripts,
fonts and every network request. Python 3 standard library only; nothing is fetched.
"""
import argparse
import datetime
import html
import importlib.util
import json
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
_SPEC = importlib.util.spec_from_file_location("eip_dashboard_aggregate", HERE / "eip-dashboard-aggregate.py")
agg = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(agg)

CSP = "default-src 'none'; style-src 'unsafe-inline'; img-src data:"
INDEX_CAP = 16 * 1024 * 1024
MAX_ROWS = 1000
DEFAULT_TREND_RUNS = 20
DEFAULT_STALE_DAYS = 14
GATES = ("pass", "fail", "advisory")
SOURCES = ("default-branch", "merge-queue", "pull-request")
TIERS = ("Low", "Medium", "High", "Critical")
TOTALS = ("gatePass", "gateFail", "gateAdvisory")
MAX_FAILURE_LINKS = 5
# Plain words for the conclusions that count as failures; the codes stay in the data only.
FAILURE_LABELS = {"failure": "failed", "cancelled": "cancelled", "timed_out": "timed out",
                  "startup_failure": "failed to start"}
GENERATED = re.compile(r'<p class="generated">[^<]*</p>')

STYLE = """
body{font-family:system-ui,-apple-system,"Segoe UI",sans-serif;margin:2rem;color:#1f2328;background:#fff}
h1{font-size:1.4rem;margin:0 0 .25rem}
p.generated,p.note{color:#59636e;font-size:.85rem;margin:.25rem 0}
table{border-collapse:collapse;margin-top:1rem;font-size:.9rem}
th,td{border-bottom:1px solid #d1d9e0;padding:.4rem .6rem;text-align:left;vertical-align:middle}
th{background:#f6f8fa;font-weight:600}
td.num{text-align:right;font-variant-numeric:tabular-nums}
.badge{display:inline-block;border-radius:1em;padding:0 .5em;font-size:.8rem;font-weight:600}
.pass{background:#dafbe1;color:#116329}.fail{background:#ffebe9;color:#a40e26}
.advisory{background:#fff8c5;color:#7d4e00}.stale{background:#eaeef2;color:#59636e;margin-left:.4em}
.none{color:#59636e}
h2{font-size:1.1rem;margin:2rem 0 .25rem}
svg.trend rect.pass{fill:#1a7f37}svg.trend rect.fail{fill:#cf222e}svg.trend rect.advisory{fill:#bf8700}
""".strip()


class RenderError(Exception):
    """An argument or a path is invalid."""


def esc(value):
    """Escape any value as HTML text or a quoted attribute value, after removing invisible and control characters."""
    return html.escape(agg.clean(str(value)), quote=True)


def count(value):
    """A whole number from the dataset, or None."""
    return value if isinstance(value, int) and not isinstance(value, bool) and 0 <= value <= agg.MAX_INT else None


def load_json(path, cap):
    """Parse a JSON file that is a regular file (not a symbolic link) of at most cap bytes, or return None."""
    try:
        if path.is_symlink() or not path.is_file():
            return None
        with path.open("rb") as handle:
            raw = handle.read(cap + 1)
        if len(raw) > cap:
            return None
        return json.loads(raw, object_pairs_hook=agg._no_duplicates, parse_constant=agg._no_constants)
    except (OSError, ValueError, RecursionError, agg.Refused):
        return None


def load_index(data):
    """Return the index entries as a list of dicts (missing or invalid index: empty list)."""
    index = load_json(Path(data) / "index.json", INDEX_CAP)
    entries = index.get("repositories") if isinstance(index, dict) else None
    if not isinstance(entries, list):
        return []
    return [e for e in entries if isinstance(e, dict)][:MAX_ROWS]


def valid_repo(name):
    """True for an owner/name that the aggregator accepts as a repository folder and a GitHub path."""
    return isinstance(name, str) and bool(agg.REPO_PATTERN.match(name))


def trend_runs(data, repo, limit):
    """Gate results of the last limit trusted runs of repo, oldest first.

    Trusted runs follow the index: default-branch and merge-queue runs, or same-repository pull request runs when
    there are none; fork and other runs never count. Runs are ordered by the API's creation time, and only the
    highest attempt of a run is kept."""
    owner, name = repo.split("/")
    folder = Path(data) / owner / name
    if not folder.is_dir() or folder.is_symlink() or Path(data, owner).is_symlink():
        return []
    files = []
    for path in folder.iterdir():
        match = agg.FILE_PATTERN.match(path.name)
        if match:
            files.append((int(match.group(1)), int(match.group(2)), path, match))
    # Newest first by run id and attempt, so that the cap drops the oldest runs.
    files.sort(key=lambda f: (f[0], f[1]), reverse=True)
    runs = {}
    for _, _, path, match in files[:agg.MAX_RECORDS]:
        entry = load_json(path, agg.FILE_CAP)
        if not isinstance(entry, dict) or not isinstance(entry.get("source"), dict) or not isinstance(entry.get("record"), dict):
            continue
        source, record = entry["source"], entry["record"]
        gate = record.get("gate")
        result = gate.get("result") if isinstance(gate, dict) else None
        created = agg.parse_time(source.get("runCreatedAt"))
        kind = source.get("kind")
        if (result not in GATES or created is None or kind not in SOURCES or source.get("runId") != match.group(1)
                or not isinstance(source.get("repository"), str) or source["repository"].lower() != repo.lower()):
            continue
        attempt = int(match.group(2))
        key = match.group(1)
        if key not in runs or attempt > runs[key]["attempt"]:
            runs[key] = {"created": created, "run": int(key), "attempt": attempt, "kind": kind, "result": result}
    items = list(runs.values())
    pool = [r for r in items if r["kind"] in ("default-branch", "merge-queue")] or \
        [r for r in items if r["kind"] == "pull-request"]
    pool.sort(key=lambda r: (r["created"], r["run"], r["attempt"]))
    return [r["result"] for r in pool[-limit:]] if limit > 0 else []


def trend_svg(results):
    """An inline SVG with one bar per run: full height for pass and fail, half height for advisory."""
    if not results:
        return '<span class="none">no trusted runs</span>'
    width, gap, height = 6, 2, 18
    label = "Gate over the last {} trusted {}, oldest first: {}".format(
        len(results), "run" if len(results) == 1 else "runs", ", ".join(results))
    bars = []
    for i, result in enumerate(results):
        h = height if result != "advisory" else height // 2
        bars.append('<rect class="{}" x="{}" y="{}" width="{}" height="{}"/>'.format(
            result, i * (width + gap), height - h, width, h))
    return ('<svg class="trend" width="{w}" height="{h}" viewBox="0 0 {w} {h}" '
            'role="img" aria-label="{label}"><title>{label}</title>{bars}</svg>').format(
                w=len(results) * (width + gap) - gap, h=height, label=esc(label), bars="".join(bars))


def fmt_time(value):
    when = agg.parse_time(value)
    if when is None:
        return None, '<span class="none">none</span>'
    when = when.astimezone(datetime.timezone.utc)
    return when, '<time datetime="{}">{}</time>'.format(esc(when.strftime("%Y-%m-%dT%H:%M:%SZ")),
                                                        esc(when.strftime("%Y-%m-%d %H:%M UTC")))


def cell_num(value):
    value = count(value)
    return '<td class="num">{}</td>'.format('<span class="none">-</span>' if value is None else value)


def render_row(entry, data, now, stale_days, limit):
    repo = entry.get("repository")
    ok = valid_repo(repo)
    if ok:
        name = '<a href="https://github.com/{0}" rel="noreferrer">{0}</a>'.format(esc(repo))
    else:
        name = esc(repo if isinstance(repo, str) else "(invalid repository)")
    version = entry.get("eipVersion")
    version = esc(version) if isinstance(version, str) and version else '<span class="none">-</span>'
    last_run = entry.get("lastRun") if isinstance(entry.get("lastRun"), dict) else {}
    when, when_html = fmt_time(last_run.get("runCreatedAt"))
    badge = ""
    if when is not None and now - when > datetime.timedelta(days=stale_days):
        badge = '<span class="badge stale" title="Last trusted run is older than {} days">stale</span>'.format(stale_days)
    gate = entry.get("lastGate") if isinstance(entry.get("lastGate"), dict) else {}
    result = gate.get("result")
    gate_html = ('<span class="badge {0}">{0}</span>'.format(result) if result in GATES
                 else '<span class="none">-</span>')
    source = entry.get("lastGateSource")
    source_html = esc(source) if source in SOURCES else '<span class="none">-</span>'
    tier = entry.get("lastRiskTier")
    tier_html = esc(tier) if tier in TIERS else '<span class="none">-</span>'
    totals = entry.get("totals") if isinstance(entry.get("totals"), dict) else {}
    trend = trend_svg(trend_runs(data, repo, limit) if ok else [])
    cells = ["<td>{}</td>".format(name), "<td>{}</td>".format(version), "<td>{}{}</td>".format(when_html, badge),
             "<td>{}</td>".format(gate_html), "<td>{}</td>".format(source_html), "<td>{}</td>".format(tier_html),
             cell_num(entry.get("records"))] + [cell_num(totals.get(k)) for k in TOTALS] + \
        [cell_num(entry.get("forkRecords")), "<td>{}</td>".format(trend)]
    return "<tr>" + "".join(cells) + "</tr>"


def run_url(repo, run_id):
    """The Actions page of a run, built only from a validated repository name and an id of digits; else None."""
    if not valid_repo(repo) or not isinstance(run_id, str) or not agg.ID_PATTERN.match(run_id):
        return None
    return "https://github.com/{}/actions/runs/{}".format(repo, run_id)


def render_runs_row(repo, doc):
    name = esc(repo)
    if doc is None:
        return ('<tr><td>{}</td><td class="num"><span class="none">-</span></td>'
                '<td class="num"><span class="none">-</span></td><td class="num"><span class="none">-</span></td>'
                '<td><span class="none">not listed</span></td><td class="num"><span class="none">-</span></td>'
                '<td><span class="none">none</span></td></tr>').format(name)
    runs = doc["runs"]
    queued = sum(1 for r in runs if r["status"] == "queued")
    running = sum(1 for r in runs if r["status"] == "in_progress")
    failures = [r for r in runs if r["status"] == "completed" and r["conclusion"] in agg.FAILURES]
    links = []
    for run in failures[:MAX_FAILURE_LINKS]:
        url = run_url(repo, run["id"])
        if url:
            links.append('<a href="{}" rel="noreferrer">Run #{} ({})</a>'.format(
                esc(url), esc(run["id"]), esc(FAILURE_LABELS[run["conclusion"]])))
    links_html = ", ".join(links) if links else '<span class="none">none</span>'
    listed = len(runs)
    listed_html = "{}{}".format(listed, " (more not shown)" if doc["capped"] else "")
    _, when_html = fmt_time(doc["listedAt"])
    return ('<tr><td>{}</td><td class="num">{}</td><td class="num">{}</td><td class="num">{}</td><td>{}</td>'
            '<td class="num">{}</td><td>{}</td></tr>').format(name, queued, running, len(failures), links_html,
                                                             esc(listed_html), when_html)


def render_runs(entries, data):
    """The Runs section: one row per index entry with a valid repository name."""
    rows, newest = [], None
    for entry in entries:
        repo = entry.get("repository")
        if not valid_repo(repo):
            continue
        owner, name = repo.split("/")
        doc = None if Path(data, owner).is_symlink() else agg.load_runs(Path(data) / owner / name / agg.RUNS_FILE,
                                                                        repo, quiet=True)
        if doc is not None:
            when = agg.parse_time(doc["listedAt"])
            newest = when if newest is None or when > newest else newest
        rows.append(render_runs_row(repo, doc))
    _, updated = fmt_time(newest.strftime("%Y-%m-%dT%H:%M:%SZ") if newest else None)
    note = ('<p class="note">Last updated {updated}: when the runs were last read from GitHub. This section is '
            'refreshed with the rest of the dashboard data (daily by default); it is not live. For each repository it '
            'lists the newest {cap} runs of the review workflow started in the lookback window; where there are more '
            '(&quot;more not shown&quot;), older runs are not counted. Failures counts the listed runs that failed, '
            'were cancelled, timed out or failed to start (stopped before any job began). Newest failed runs links '
            'the newest {links} of them to their page on GitHub.</p>').format(
                updated=updated, cap=agg.MAX_RECENT_RUNS, links=MAX_FAILURE_LINKS)
    if not rows:
        return '<h2>Runs</h2>\n{}\n<p class="empty">No repositories in the dataset yet.</p>'.format(note)
    head = ["Repository", "Queued", "In progress", "Failures (count)", "Newest failed runs", "Runs listed", "Listed at"]
    return ('<h2>Runs</h2>\n{}\n<table class="runs">\n<thead><tr>{}</tr></thead>\n<tbody>\n{}\n</tbody>\n'
            '</table>').format(note, "".join('<th scope="col">{}</th>'.format(esc(h)) for h in head), "\n".join(rows))


def render(data, now, stale_days=DEFAULT_STALE_DAYS, limit=DEFAULT_TREND_RUNS):
    """Return the page as a string. now is an aware datetime; the output depends only on the dataset and now."""
    entries = load_index(data)
    entries.sort(key=lambda e: (agg.clean(str(e.get("repository"))).lower(), agg.clean(str(e.get("repository")))))
    head = ["Repository", "EIP version", "Last run", "Last gate", "Gate from", "Risk tier", "Records", "Pass",
            "Fail", "Advisory", "Fork records", "Gate trend"]
    if entries:
        body = ('<table>\n<thead><tr>{}</tr></thead>\n<tbody>\n{}\n</tbody>\n</table>').format(
            "".join('<th scope="col">{}</th>'.format(esc(h)) for h in head),
            "\n".join(render_row(e, data, now, stale_days, limit) for e in entries))
    else:
        body = '<p class="empty">No repositories in the dataset yet.</p>'
    body += "\n" + render_runs(entries, data)
    generated = now.astimezone(datetime.timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC")
    return """<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="{csp}">
<meta name="referrer" content="no-referrer">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>EIP fleet view</title>
<style>
{style}
</style>
</head>
<body>
<h1>EIP fleet view</h1>
<p class="generated">Generated {generated}</p>
<p class="note">Last run, gate and trend come from default-branch and merge-queue runs, or from same-repository pull request runs when a repository has none. Stale: the last such run is older than {days} days. Pass, fail and advisory count every record except fork records. The trend shows up to {limit} runs, oldest first.</p>
{body}
</body>
</html>
""".format(csp=esc(CSP), style=STYLE, generated=esc(generated), days=stale_days, limit=limit, body=body)


def write_page(page, out):
    """Write the page unless the file already holds it apart from the generated-at line. Returns True on a write."""
    out = Path(out)
    if out.is_file() and not out.is_symlink():
        old = out.read_text(encoding="utf-8", errors="replace")
        if GENERATED.sub("", old) == GENERATED.sub("", page):
            return False
    return agg.write_if_changed(out, page.encode("utf-8"), out.parent)


def parse_now(value):
    if not value:
        return datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0)
    when = agg.parse_time(value)
    if when is None:
        raise RenderError("--now must be an ISO 8601 time with a zone, for example 2030-01-31T12:00:00Z")
    return when


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--data", default="data", help="dataset folder (default data)")
    parser.add_argument("--out", default="site/index.html", help="page to write (default site/index.html)")
    parser.add_argument("--stale-days", type=int, default=DEFAULT_STALE_DAYS,
                        help="days after which the last trusted run is stale (default 14)")
    parser.add_argument("--trend-runs", type=int, default=DEFAULT_TREND_RUNS,
                        help="trusted runs in the trend (default 20)")
    parser.add_argument("--now", default="", help="time the page is generated at (default: the current time)")
    args = parser.parse_args(argv)
    try:
        if not 1 <= args.stale_days <= 365:
            raise RenderError("--stale-days must be a whole number from 1 to 365")
        if not 1 <= args.trend_runs <= 100:
            raise RenderError("--trend-runs must be a whole number from 1 to 100")
        data, out = Path(args.data).resolve(), Path(args.out).resolve()
        if out.parent == data or data in out.parents or out.parent in data.parents:
            raise RenderError("the dataset folder ({}) and the page's folder ({}) overlap; set output-dir to a "
                              "folder outside {}, such as data".format(agg.clean(args.data)[:100],
                                                                      agg.clean(str(Path(args.out).parent))[:100],
                                                                      agg.clean(str(Path(args.out).parent))[:100]))
        page = render(args.data, parse_now(args.now), args.stale_days, args.trend_runs)
        changed = write_page(page, args.out)
    except (RenderError, agg.AggregateError) as error:
        print("::error title=EIP dashboard::{}".format(agg.clean(str(error))[:300]))
        return 1
    print("EIP dashboard: {} {}".format(args.out, "written" if changed else "unchanged"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
