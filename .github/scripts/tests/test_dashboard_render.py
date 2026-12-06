"""Offline tests for eip-dashboard-render.py, the fleet view, and its step in eip-dashboard-aggregate.yml.

Covered: rendering from a synthetic dataset (structure, not full-text equality), escaping of hostile repository names
and versions, no external URL except validated GitHub repository links, the Content-Security-Policy, no finding
details, the stale badge, the trend from trusted runs only, an empty dataset, determinism with an injected time, an
unchanged page left as it is, the CLI checks and the workflow input and step.
"""
import contextlib
import datetime
import importlib.util
import io
import json
import re
import tempfile
import unittest
from unittest import mock
from html.parser import HTMLParser
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent.parent
SPEC = importlib.util.spec_from_file_location("eip_dashboard_render", HERE.parent / "eip-dashboard-render.py")
render = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(render)
WORKFLOW = ROOT / ".github" / "workflows" / "eip-dashboard-aggregate.yml"
DOC = ROOT / "docs" / "dashboard-aggregate.md"

NOW = datetime.datetime(2030, 1, 31, 12, 0, 0, tzinfo=datetime.timezone.utc)
ORDERS, CATALOG = "acme-co/acme-orders-web", "acme-co/acme-catalog-api"
CSP = "default-src 'none'; style-src 'unsafe-inline'; img-src data:"


def index_entry(repo, created="2030-01-30T09:00:00Z", gate="pass", source="default-branch", version="1.6.0",
                tier="Low", records=3, fork=0, totals=(2, 1, 0)):
    return {"repository": repo, "records": records, "forkRecords": fork,
            "lastRun": None if created is None else {"runId": "1", "runAttempt": 1, "runCreatedAt": created,
                                                       "timestamp": created, "event": "other", "pullRequest": None,
                                                       "headSha": "a" * 40},
            "lastGateSource": source, "eipVersion": version,
            "lastGate": None if gate is None else {"result": gate, "gatePassed": gate != "fail"},
            "lastRiskTier": tier,
            "totals": {"gatePass": totals[0], "gateFail": totals[1], "gateAdvisory": totals[2], "activeFindings": 9,
                       "totalFindings": 12, "suppressedFindings": 3}}


def run_file(repo, run_id, gate, kind, created, attempt=1):
    event = {"merge-queue": "merge_group", "pull-request": "pull_request", "fork": "pull_request"}.get(kind, "other")
    return {"record": {"repository": repo, "runId": str(run_id), "runAttempt": attempt, "event": event,
                       "gate": {"result": gate, "gatePassed": gate != "fail"}, "riskTier": "Low",
                       "details": [{"rule": "ARCH-DETAIL-RULE", "file": "src/detail-only-file.ts",
                                    "message": "finding detail text"}]},
            "source": {"repository": repo, "runId": str(run_id), "latestAttempt": attempt, "runCreatedAt": created,
                       "runUpdatedAt": created, "headSha": "a" * 40, "event": event, "kind": kind,
                       "headRepository": repo, "headBranch": "main"}}


class Links(HTMLParser):
    """Collects every attribute value and every href; links to the EIP docs go to docs, apart from hrefs."""

    def __init__(self):
        super().__init__()
        self.hrefs, self.values, self.tags, self.docs = [], [], [], []

    def handle_starttag(self, tag, attrs):
        self.tags.append(tag)
        for name, value in attrs:
            self.values.append(value or "")
            if name in ("href", "src", "xlink:href", "action"):
                if (value or "").startswith(render.DOCS_REPO + render.DEFAULT_EIP_REF + "/docs/"):
                    self.docs.append(value)
                else:
                    self.hrefs.append(value or "")


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.data = self.root / "data"
        self.data.mkdir()

    def write_index(self, entries):
        (self.data / "index.json").write_text(json.dumps({"schemaVersion": "1.0", "repositories": entries}),
                                              encoding="utf-8")

    def add_run(self, repo, run_id, gate, kind, created, attempt=1):
        folder = self.data.joinpath(*repo.split("/"))
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "{}-{}.json".format(run_id, attempt)).write_text(
            json.dumps(run_file(repo, run_id, gate, kind, created, attempt)), encoding="utf-8")

    def page(self, **kwargs):
        return render.render(self.data, NOW, **kwargs)

    def rows(self, page):
        """Rows of the fleet table (the first table)."""
        return re.findall(r"<tr>(.*?)</tr>", page.split("<tbody>")[1].split("</tbody>")[0], re.S) \
            if "<tbody>" in page else []

    def runs_rows(self, page):
        """Rows of the Runs table."""
        section = page.split("<h2>Runs</h2>", 1)[1].split("<h2>Outcomes</h2>", 1)[0]
        return re.findall(r"<tr>(.*?)</tr>", section.split("<tbody>")[1].split("</tbody>")[0], re.S) \
            if "<tbody>" in section else []

    def fixture(self):
        self.write_index([index_entry(ORDERS), index_entry(CATALOG, created="2030-01-01T09:00:00Z", gate="fail",
                                                           source="pull-request", tier="High", fork=2)])
        self.add_run(ORDERS, 101, "pass", "default-branch", "2030-01-28T09:00:00Z")
        self.add_run(ORDERS, 102, "fail", "merge-queue", "2030-01-29T09:00:00Z")
        self.add_run(ORDERS, 103, "advisory", "default-branch", "2030-01-30T09:00:00Z")
        self.add_run(CATALOG, 201, "fail", "pull-request", "2030-01-01T09:00:00Z")


class RenderTests(Base):
    def test_structure_from_fixture(self):
        self.fixture()
        page = self.page()
        self.assertTrue(page.startswith("<!DOCTYPE html>"))
        self.assertIn('<p class="generated">Generated 2030-01-31 12:00:00 UTC</p>', page)
        heads = re.findall(r'<th scope="col">([^<]*)</th>', page.split("<h2>Runs</h2>")[0])
        self.assertEqual(heads, ["Repository", "EIP version", "Last run", "Last gate", "Gate from", "Risk tier",
                                 "Records", "Pass", "Fail", "Advisory", "Fork records", "Gate trend"])
        rows = self.rows(page)
        self.assertEqual(len(rows), 2)
        self.assertIn(">acme-co/acme-catalog-api</a>", rows[0])   # sorted by name
        orders = rows[1]
        self.assertIn("1.6.0", orders)
        self.assertIn('<time datetime="2030-01-30T09:00:00Z">2030-01-30 09:00 UTC</time>', orders)
        self.assertIn('<span class="badge pass">pass</span>', orders)
        self.assertIn("<td>default-branch</td>", orders)
        self.assertIn("<td>Low</td>", orders)
        self.assertEqual(re.findall(r'<td class="num">([^<]*)</td>', orders), ["3", "2", "1", "0", "0"])
        self.assertIn("<td>pull-request</td>", rows[0])
        self.assertIn('<td class="num">2</td><td><svg', rows[0])  # fork records before the trend
        for tag in ("<script", "<link", "<iframe", "<img", "<object", "@import", "url("):
            self.assertNotIn(tag, page.lower())

    def test_no_finding_details(self):
        self.fixture()
        page = self.page()
        for text in ("ARCH-DETAIL-RULE", "detail-only-file", "finding detail text", "activeFindings", ">9<", ">12<"):
            self.assertNotIn(text, page)

    def test_csp_present(self):
        self.fixture()
        page = self.page()
        self.assertIn('<meta http-equiv="Content-Security-Policy" content="{}">'.format(
            CSP.replace("'", "&#x27;")), page)
        self.assertLess(page.index("Content-Security-Policy"), page.index("<style>"))

    def test_hostile_names_and_versions_escaped(self):
        hostile = ['<script>alert(1)</script>', 'acme-co/"onmouseover="x', "javascript:alert(1)",
                   "acme-co/x'><img src=x>"]
        self.write_index([index_entry(name, version=name, tier='<b>High</b>', source="javascript:x", gate="<i>")
                          for name in hostile] + [index_entry(ORDERS, version='"><script>alert(2)</script>')])
        page = self.page()
        parser = Links()
        parser.feed(page)
        self.assertNotIn("script", parser.tags)
        self.assertNotIn("img", parser.tags)
        self.assertNotIn("<script>", page)
        self.assertNotIn("<img", page)
        self.assertNotIn("<b>", page)
        self.assertIn("&lt;script&gt;alert(1)&lt;/script&gt;", page)
        self.assertIn("&quot;&gt;&lt;script&gt;alert(2)&lt;/script&gt;", page)
        self.assertIn("acme-co/&quot;onmouseover=&quot;x", page)
        self.assertEqual(parser.hrefs, ["https://github.com/acme-co/acme-orders-web"])
        for value in parser.values:
            self.assertNotIn("javascript:", value.lower())
        self.assertEqual(len(self.rows(page)), 5)

    def test_only_validated_github_links(self):
        self.fixture()
        page = self.page()
        parser = Links()
        parser.feed(page)
        self.assertEqual(sorted(parser.hrefs), ["https://github.com/" + CATALOG, "https://github.com/" + ORDERS])
        urls = set(re.findall(r"[a-z][a-z0-9+.-]*://[^\s\"'<>]+", page, re.I))
        # Besides the repositories, only the EIP docs page that explains the policy setting dashboard.details.
        self.assertEqual(urls, {"https://github.com/" + CATALOG, "https://github.com/" + ORDERS,
                                render.DOCS_REPO + render.DEFAULT_EIP_REF + "/docs/dashboard-record.md#details"})
        self.assertEqual(parser.docs, [render.DOCS_REPO + render.DEFAULT_EIP_REF + "/docs/dashboard-record.md#details"])
        self.assertNotIn("//", page.replace("https://github.com/", ""))

    def test_stale_badge(self):
        self.write_index([index_entry(ORDERS, created="2030-01-20T12:00:00Z"),
                          index_entry(CATALOG, created="2030-01-10T12:00:00Z"),
                          index_entry("acme-co/acme-none", created=None, gate=None, source=None)])
        rows = self.rows(self.page())
        stale = [("badge stale" in r) for r in rows]
        self.assertEqual(stale, [True, False, False])    # catalog, none, orders
        rows = self.rows(self.page(stale_days=7))
        self.assertEqual([("badge stale" in r) for r in rows], [True, False, True])
        self.assertIn("older than 7 days", rows[2])

    def test_trend_uses_trusted_runs(self):
        self.fixture()
        self.add_run(ORDERS, 104, "fail", "pull-request", "2030-01-31T09:00:00Z")
        self.add_run(ORDERS, 105, "fail", "fork", "2030-01-31T10:00:00Z")
        self.add_run(ORDERS, 106, "fail", "other", "2030-01-31T11:00:00Z")
        self.add_run(ORDERS, 101, "fail", "default-branch", "2030-01-28T09:00:00Z", attempt=2)
        self.assertEqual(render.trend_runs(self.data, ORDERS, 20), ["fail", "fail", "advisory"])
        self.assertEqual(render.trend_runs(self.data, ORDERS, 2), ["fail", "advisory"])
        # Pull request runs only when there is no default-branch or merge-queue run; forks never count.
        self.add_run(CATALOG, 202, "pass", "fork", "2030-01-02T09:00:00Z")
        self.assertEqual(render.trend_runs(self.data, CATALOG, 20), ["fail"])
        self.assertEqual(render.trend_runs(self.data, "acme-co/acme-missing", 20), [])
        rows = self.rows(self.page())
        svg = re.search(r"<svg.*?</svg>", rows[1]).group(0)
        self.assertEqual(re.findall(r'<rect class="(\w+)"', svg), ["fail", "fail", "advisory"])
        self.assertIn("last 3 trusted runs, oldest first: fail, fail, advisory", svg)

    def test_trend_skips_bad_files(self):
        self.write_index([index_entry(ORDERS)])
        self.add_run(ORDERS, 101, "pass", "default-branch", "2030-01-28T09:00:00Z")
        folder = self.data / "acme-co" / "acme-orders-web"
        (folder / "102-1.json").write_text("{not json", encoding="utf-8")
        (folder / "103-1.json").write_text(json.dumps(run_file(ORDERS, 999, "fail", "default-branch",
                                                               "2030-01-29T09:00:00Z")), encoding="utf-8")
        (folder / "104-1.json").write_text(json.dumps(run_file(ORDERS, 104, "<script>", "default-branch",
                                                               "2030-01-29T09:00:00Z")), encoding="utf-8")
        (folder / "notes.txt").write_text("x", encoding="utf-8")
        target = self.root / "outside.json"
        target.write_text(json.dumps(run_file(ORDERS, 105, "fail", "default-branch", "2030-01-30T09:00:00Z")))
        (folder / "105-1.json").symlink_to(target)
        self.assertEqual(render.trend_runs(self.data, ORDERS, 20), ["pass"])

    def test_trend_keeps_newest_runs_over_the_file_cap(self):
        self.write_index([index_entry(ORDERS)])
        # Run ids 8 to 15: by name "10-1.json" sorts before "8-1.json", by number it is newer.
        for run_id in range(8, 16):
            self.add_run(ORDERS, run_id, "pass" if run_id < 13 else "fail", "default-branch",
                         "2030-01-{:02d}T09:00:00Z".format(run_id))
        with mock.patch.object(render.agg, "MAX_RECORDS", 4):
            self.assertEqual(render.trend_runs(self.data, ORDERS, 20), ["pass", "fail", "fail", "fail"])
            self.assertEqual(render.trend_runs(self.data, ORDERS, 2), ["fail", "fail"])
        self.assertEqual(len(render.trend_runs(self.data, ORDERS, 20)), 8)

    def test_trend_ignores_symlinked_folders(self):
        self.write_index([index_entry(ORDERS), index_entry(CATALOG)])
        elsewhere = self.root / "elsewhere"
        self.add_run(ORDERS, 101, "pass", "default-branch", "2030-01-28T09:00:00Z")
        real = self.data / "acme-co"
        real.rename(elsewhere)
        (self.data / "acme-co").symlink_to(elsewhere, target_is_directory=True)
        self.assertEqual(render.trend_runs(self.data, ORDERS, 20), [])   # owner folder is a link
        (self.data / "acme-co").unlink()
        (self.data / "acme-co").mkdir()
        (self.data / "acme-co" / "acme-orders-web").symlink_to(elsewhere / "acme-orders-web", target_is_directory=True)
        self.assertEqual(render.trend_runs(self.data, ORDERS, 20), [])   # repository folder is a link
        self.assertIn("no trusted runs", self.rows(self.page())[1])

    def test_empty_dataset(self):
        page = self.page()
        self.assertIn("No repositories in the dataset yet.", page)
        self.assertNotIn("<table>", page)
        self.assertIn("Content-Security-Policy", page)
        self.write_index([])
        self.assertIn("No repositories in the dataset yet.", self.page())
        (self.data / "index.json").write_text("[1, 2]", encoding="utf-8")
        self.assertIn("No repositories in the dataset yet.", self.page())
        self.assertIn("No repositories in the dataset yet.", render.render(self.root / "missing", NOW))

    def test_deterministic_with_injected_time(self):
        self.fixture()
        self.assertEqual(self.page(), self.page())
        later = render.render(self.data, NOW + datetime.timedelta(hours=1))
        self.assertNotEqual(self.page(), later)
        self.assertEqual(render.GENERATED.sub("", self.page()), render.GENERATED.sub("", later))


class CliTests(Base):
    def test_writes_and_leaves_unchanged_page(self):
        self.fixture()
        out = self.root / "site" / "index.html"
        args = ["--data", str(self.data), "--out", str(out), "--now", "2030-01-31T12:00:00Z"]
        self.assertEqual(render.main(args), 0)
        first = out.read_text(encoding="utf-8")
        self.assertIn("Generated 2030-01-31 12:00:00 UTC", first)
        self.assertEqual(render.main(args[:-1] + ["2030-01-31T13:00:00Z"]), 0)
        self.assertEqual(out.read_text(encoding="utf-8"), first)   # only the generated-at line differs
        self.assertEqual(render.main(args[:-1] + ["2030-03-31T13:00:00Z"]), 0)
        self.assertIn("badge stale", out.read_text(encoding="utf-8"))

    def test_refuses_bad_arguments(self):
        out = str(self.root / "site" / "index.html")
        for extra in (["--now", "yesterday"], ["--stale-days", "0"], ["--trend-runs", "101"],
                      ["--out", str(self.data / "index.html")]):
            self.assertEqual(render.main(["--data", str(self.data), "--out", out] + extra), 1, extra)

    def test_refuses_dataset_overlapping_the_site_folder(self):
        site = self.root / "site"
        for data in (site, site / "data"):
            data.mkdir(parents=True, exist_ok=True)
            buffer = io.StringIO()
            with contextlib.redirect_stdout(buffer):
                code = render.main(["--data", str(data), "--out", str(site / "index.html")])
            self.assertEqual(code, 1, data)
            self.assertIn("overlap; set output-dir to a folder outside", buffer.getvalue())
            self.assertFalse((site / "index.html").exists())

    def test_refuses_symlinked_page(self):
        (self.root / "site").mkdir()
        (self.root / "other").mkdir()
        target = self.root / "other" / "elsewhere.html"
        target.write_text("x", encoding="utf-8")
        (self.root / "site" / "index.html").symlink_to(target)
        self.assertEqual(render.main(["--data", str(self.data), "--out", str(self.root / "site" / "index.html")]), 1)
        self.assertEqual(target.read_text(encoding="utf-8"), "x")


def runs_doc(repo, runs, listed="2030-01-31T11:00:00Z", capped=False):
    return {"schemaVersion": "1.0", "repository": repo, "listedAt": listed, "days": 30, "capped": capped,
            "runs": [{"id": str(i), "attempt": 1, "status": status, "conclusion": conclusion,
                      "createdAt": "2030-01-{:02d}T09:00:00Z".format(28 - n), "updatedAt": "2030-01-{:02d}T09:00:00Z".format(28 - n)}
                     for n, (i, status, conclusion) in enumerate(runs)]}


class RunsSectionTests(Base):
    def write_runs(self, repo, doc):
        folder = self.data.joinpath(*repo.split("/"))
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "runs.json").write_text(doc if isinstance(doc, str) else json.dumps(doc), encoding="utf-8")

    def test_counts_links_and_last_updated(self):
        self.fixture()
        self.write_runs(ORDERS, runs_doc(ORDERS, [(901, "queued", None), (902, "in_progress", None),
                                                  (903, "in_progress", None), (904, "completed", "failure"),
                                                  (905, "completed", "cancelled"), (906, "completed", "success"),
                                                  (907, "completed", "timed_out"), (908, "completed", "startup_failure"),
                                                  (909, "completed", "skipped")], capped=True))
        self.write_runs(CATALOG, runs_doc(CATALOG, [(950, "completed", "success")], listed="2030-01-30T08:00:00Z"))
        page = self.page()
        section = page.split("<h2>Runs</h2>", 1)[1].split("<h2>Outcomes</h2>", 1)[0]
        self.assertIn('Last updated <time datetime="2030-01-31T11:00:00Z">2030-01-31 11:00 UTC</time>', section)
        self.assertIn("it is not live", section)
        heads = re.findall(r'<th scope="col">([^<]*)</th>', section)
        self.assertEqual(heads, ["Repository", "Queued", "In progress", "Failures (count)", "Newest failed runs", "Runs listed",
                                 "Listed at"])
        catalog, orders = self.runs_rows(page)
        self.assertEqual(re.findall(r'<td class="num">([^<]*)</td>', orders), ["1", "2", "4", "9 (more not shown)"])
        self.assertEqual(re.findall(r'<td class="num">([^<]*)</td>', catalog), ["0", "0", "0", "1"])
        self.assertIn('<time datetime="2030-01-30T08:00:00Z">', catalog)
        parser = Links()
        parser.feed(section)
        self.assertEqual(parser.hrefs, ["https://github.com/{}/actions/runs/{}".format(ORDERS, i)
                                        for i in (904, 905, 907, 908)])
        self.assertEqual(re.findall(r'rel="noreferrer">([^<]*)</a>', orders),
                         ["Run #904 (failed)", "Run #905 (cancelled)", "Run #907 (timed out)",
                          "Run #908 (failed to start)"])
        for code in ("timed_out", "startup_failure", ">failure", "aggregate&#x27;s schedule"):
            self.assertNotIn(code, section)
        self.assertIn("daily by default", section)
        self.assertIn("newest {} runs".format(render.agg.MAX_RECENT_RUNS), section)
        for tag in ("<script", "<link", "<iframe", "<img", "<object", "@import", "url("):
            self.assertNotIn(tag, page.lower())
        self.assertIn('content="{}"'.format(CSP.replace("'", "&#x27;")), page)

    def test_hostile_run_lists_are_not_shown(self):
        self.fixture()
        bad_runs = runs_doc(ORDERS, [(1, "completed", "failure")])
        bad_runs["runs"][0]["id"] = "javascript:alert(1)"
        self.write_runs(ORDERS, bad_runs)
        self.write_runs(CATALOG, '{"schemaVersion": "1.0", "schemaVersion": "1.0"}')
        page = self.page()
        parser = Links()
        parser.feed(page)
        self.assertEqual(sorted(parser.hrefs), ["https://github.com/" + CATALOG, "https://github.com/" + ORDERS])
        self.assertNotIn("javascript:", page)
        for row in self.runs_rows(page):
            self.assertIn("not listed", row)
        self.assertIn('Last updated <span class="none">none</span>', page)

    def test_hostile_repository_names_get_no_runs_row(self):
        hostile = ['<script>alert(1)</script>', 'acme-co/"onmouseover="x', "acme-co/acme\u200bweb"]
        self.write_index([index_entry(name) for name in hostile] + [index_entry(ORDERS)])
        self.write_runs(ORDERS, runs_doc(ORDERS, [(77, "completed", "failure")]))
        page = self.page()
        rows = self.runs_rows(page)
        self.assertEqual(len(rows), 1)
        self.assertIn("<td>acme-co/acme-orders-web</td>", rows[0])
        self.assertNotIn("<script>", page)
        self.assertIn("https://github.com/acme-co/acme-orders-web/actions/runs/77", page)

    def test_run_url_only_for_valid_parts(self):
        self.assertEqual(render.run_url(ORDERS, "123"), "https://github.com/acme-co/acme-orders-web/actions/runs/123")
        for repo, run_id in ((ORDERS, "12a"), (ORDERS, 123), (ORDERS, "1" * 21), (ORDERS, "-1"), ("x", "1"),
                             ("acme-co/../x", "1"), (ORDERS, "1\u200b")):
            self.assertIsNone(render.run_url(repo, run_id), (repo, run_id))

    def test_no_run_lists_and_doc(self):
        self.fixture()
        page = self.page()
        self.assertEqual(len(self.runs_rows(page)), 2)
        self.write_index([])
        self.assertIn("No repositories in the dataset yet.", self.page().split("<h2>Runs</h2>", 1)[1])
        section = DOC.read_text(encoding="utf-8").split("### Runs", 1)[1]
        self.assertIn("not live", section)
        self.assertIn("runs.json", section)


def outcomes(findings=None, truncated=False, **counts):
    base = {"pullRequests": 3, "pullRequestsWithoutDetails": 1, "caught": 4, "fixed": 1, "dismissed": 1, "silenced": 1,
            "other": 0, "open": 1, "noFingerprint": 0, "reviewEstimates": 2, "reviewMinutes": 65, "aiRuns": 3, "aiCostUnknown": 1,
            "aiCost": {"USD": 0.3}}
    base.update(counts)
    if findings is not None:
        base["findings"], base["findingsTruncated"] = findings, truncated
    return base


def finding(rule="SecretScan", fid="SecretScan-1", outcome="fixed", pr=7, severity="Major", file="src/app.ts", line=3):
    return {"pullRequest": pr, "id": fid, "rule": rule, "severity": severity, "file": file, "line": line,
            "outcome": outcome}


class OutcomesSectionTests(Base):
    def write(self, entries, fleet):
        (self.data / "index.json").write_text(json.dumps({"schemaVersion": "1.1", "outcomes": fleet,
                                                          "repositories": entries}), encoding="utf-8")

    def section(self, page):
        return page.split("<h2>Outcomes</h2>", 1)[1]

    def test_counts_rate_time_and_cost(self):
        entry = dict(index_entry(ORDERS), outcomes=outcomes())
        self.write([entry, dict(index_entry(CATALOG))], dict(outcomes(), days=30))
        section = self.section(self.page())
        heads = re.findall(r'<th scope="col">([^<]*)</th>', section)
        self.assertEqual(heads, ["Repository", "Pull requests", "Without details", "Caught", "Fixed", "Dismissed",
                                 "Silenced", "Other", "Still open", "False-positive rate", "Estimated review time",
                                 "AI cost (estimate)"])
        self.assertIn('<tr class="fleet"><th scope="row">All repositories</th>', section)
        rows = re.findall(r"<tr>(.*?)</tr>", section.split("<tbody>")[1], re.S)
        orders = [r for r in rows if ORDERS in r][0]
        self.assertEqual(re.findall(r'<td class="num">([^<]*)</td>', orders),
                         ["3", "1", "4", "1", "1", "1", "0", "1", "25% (1 of 4)"])
        self.assertIn("<td>1 h 5 min over 2 pull requests</td>", orders)
        self.assertIn("<td>0.30 USD over 3 AI runs, 1 without a cost</td>", orders)
        catalog = [r for r in rows if CATALOG in r][0]   # an index without outcomes shows dashes
        self.assertEqual(catalog.count('<span class="none">-</span>'), 11)
        self.assertIn('<a href="https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/'
                      'dashboard-record.md#details" rel="noreferrer">the policy setting dashboard.details</a>', section)
        self.assertIn("when first raised", section)
        self.assertIn("the last 30 days", section)
        for term in ("False-positive rate", "it does not measure them", "an estimate", "not time saved",
                     "fingerprint", "not a bill"):
            self.assertIn(term, section)
        self.assertNotIn("<details>", section)   # no findings list without details

    def test_drill_down_labels_and_links(self):
        findings = [finding(), finding(rule="Custom-NoTodo", fid="Custom-NoTodo-1", outcome="dismissed", severity="Info"),
                    finding(rule="acme-unknown-rule", fid="u-1", outcome="silenced", file=None, line=None),
                    finding(rule="R", fid="r-1", outcome="open", pr="8"), finding(outcome="exploded")]
        self.write([dict(index_entry(ORDERS), outcomes=outcomes(findings, truncated=True))], dict(outcomes(), days=30))
        section = self.section(self.page())
        drill = section.split("<details>", 1)[1]
        self.assertIn("<summary>Findings of acme-co/acme-orders-web (4 shown, more not shown)</summary>", drill)
        rows = re.findall(r"<tr>(.*?)</tr>", drill.split("<tbody>")[1], re.S)
        self.assertEqual(len(rows), 4)   # the unknown outcome is not shown
        self.assertIn('<a href="https://github.com/acme-co/acme-orders-web/pull/7" rel="noreferrer">#7</a>', rows[0])
        self.assertIn('<code>SecretScan</code> <a href="https://github.com/IcodeNet/icode-engineering-intelligence-'
                      'platform/blob/master/docs/', rows[0])
        self.assertIn("Major (high impact)", rows[0])
        self.assertIn("<td>src/app.ts:3</td>", rows[0])
        self.assertIn("Fixed: gone from the latest run", rows[0])
        self.assertIn("A custom rule from the repository policy", rows[1])
        self.assertIn("Dismissed with /eip dismiss", rows[1])
        self.assertIn("A rule outside the built-in list", rows[2])
        self.assertIn('<span class="none">no file</span>', rows[2])
        self.assertIn('<span class="none">-</span>', rows[3])   # pull request number that is not a whole number
        for code in ("<td>fixed</td>", "<td>open</td>", "<td>silenced</td>", "<td>Major</td>"):
            self.assertNotIn(code, drill)

    def test_hostile_values_escaped_and_not_linked(self):
        bad = "<script>alert(1)</script>"
        findings = [finding(rule=bad, fid=bad, file='"><img src=x>', line=-1, severity=bad)] * 80
        fleet = dict(outcomes(), days=True, caught=-1, aiCost={"<b>": 5, "USD": "1", "EUR": -2})
        self.write([dict(index_entry(ORDERS), outcomes=outcomes(findings, aiCost={"usd": 1, "GBP": 10 ** 12})),
                    dict(index_entry('acme-co/"><x'), outcomes=outcomes(findings))], fleet)
        page = self.page()
        section = self.section(page)
        self.assertNotIn("<script", page.lower())
        self.assertNotIn("<img", page.lower())
        self.assertIn("&lt;script&gt;alert(1)&lt;/script&gt;", section)
        self.assertIn("&quot;&gt;&lt;img src=x&gt;", section)
        self.assertEqual(section.count("<details>"), 1)   # the invalid repository name gets no row and no list
        self.assertIn("(50 shown)", section)
        self.assertIn("the lookback window", section)
        fleet_row = section.split('<tr class="fleet">', 1)[1].split("</tr>", 1)[0]
        self.assertIn("no cost reported over 3 AI runs", fleet_row)
        links = Links()
        links.feed(page)
        self.assertTrue(links.docs)
        for href in links.hrefs + links.docs:
            self.assertRegex(href, r"^https://github\.com/(acme-co/acme-orders-web(/pull/7)?|IcodeNet/icode-"
                                   r"engineering-intelligence-platform/blob/master/docs/[\w./#-]+)$")

    def test_other_outcome_pinned_docs_and_dropped_cost_totals(self):
        findings = [finding(outcome="other")]
        self.write([dict(index_entry(ORDERS), outcomes=outcomes(findings))],
                   dict(outcomes(), days=30, aiCostSumsDropped=2))
        page = render.render(self.data, NOW, eip_ref="v1.8.0")
        section = self.section(page)
        self.assertIn("Suppressed for a reason this page does not know", section)
        self.assertIn("2 currency totals not shown", section.split('<tr class="fleet">', 1)[1].split("</tr>", 1)[0])
        links = Links()
        links.feed(page)
        docs = [h for h in links.hrefs if "/blob/" in h]
        self.assertTrue(docs)
        for href in docs:
            self.assertTrue(href.startswith(render.DOCS_REPO + "v1.8.0/docs/"), href)
        for ref in ("../x", "-x", "a b", "", "x" * 101, "v1..2", "/x"):
            with self.assertRaises(render.RenderError):
                render.docs_base(ref)

    def test_workflow_pins_the_docs_links_to_eip_ref(self):
        commit = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))["jobs"]["commit"]
        step = [s for s in commit["steps"] if "eip-dashboard-render.py" in s.get("run", "")][0]
        self.assertEqual(step["env"], {"EIP_REF": "${{ inputs.eip-ref }}"})
        self.assertIn('--eip-ref "${EIP_REF}"', step["run"])

    def test_empty_dataset_and_missing_catalogue(self):
        self.assertIn("No repositories in the dataset yet.", self.section(self.page()))
        empty = render.load_catalogue(self.root / "missing.json")
        self.assertEqual(render.rule_html({"rule": "X", "id": "X"}, empty),
                         "<code>X</code> A rule outside the built-in list")

    def test_doc_describes_the_section(self):
        doc = DOC.read_text(encoding="utf-8").split("### Outcomes", 1)[1]
        for word in ("Caught", "Fixed", "Dismissed", "Silenced", "Still open", "False-positive rate",
                     "Estimated review time", "AI cost", "cannot", str(render.agg.MAX_OUTCOME_FINDINGS)):
            self.assertIn(word, doc)


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.wf = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))

    def test_render_input_and_step(self):
        trigger = self.wf.get("on", self.wf.get(True))["workflow_call"]
        self.assertEqual(trigger["inputs"]["render"]["type"], "boolean")
        self.assertIs(trigger["inputs"]["render"]["default"], True)
        commit = self.wf["jobs"]["commit"]
        self.assertEqual(commit["permissions"], {"contents": "write"})
        step = [s for s in commit["steps"] if "eip-dashboard-render.py" in s.get("run", "")][0]
        self.assertEqual(step["if"], "inputs.render")
        self.assertIn("--out site/index.html", step["run"])
        self.assertIn("python3 -I", step["run"])
        push = [s for s in commit["steps"] if "git add" in s.get("run", "")][0]
        self.assertIn("git add -- site/index.html", push["run"])
        self.assertIn('"${EIP_RENDER}" = "true"', push["run"])
        names = [s.get("name") for s in commit["steps"]]
        self.assertLess(names.index("Write the dataset"), names.index(step["name"]))
        self.assertLess(names.index(step["name"]), names.index(push["name"]))

    def test_doc_matches_the_page_and_pins_the_pages_job(self):
        doc = DOC.read_text(encoding="utf-8")
        section = doc.split("## Fleet view", 1)[1]
        self.assertIn(render.CSP, section)
        self.assertIn("last {} trusted runs".format(render.DEFAULT_TREND_RUNS), section)
        self.assertIn("more than {} days".format(render.DEFAULT_STALE_DAYS), section)
        warning = [line for line in section.splitlines() if "Do not publish a public Pages site" in line]
        self.assertEqual(len(warning), 1)
        for word in ("Free", "Team", "public", "do not enable Pages"):
            self.assertIn(word, warning[0])
        snippet = re.search(r"```yaml\n(.*?)```", section, re.S).group(1)
        job = yaml.safe_load(snippet)["pages"]
        self.assertEqual(job["needs"], "aggregate")
        self.assertEqual(job["permissions"], {"contents": "read", "pages": "write", "id-token": "write"})
        uses = [step["uses"] for step in job["steps"]]
        self.assertEqual([u.split("@")[0] for u in uses],
                         ["actions/checkout", "actions/upload-pages-artifact", "actions/deploy-pages"])
        for line in snippet.splitlines():
            if "uses:" in line:
                self.assertRegex(line, r"uses: [\w./-]+@[0-9a-f]{40} # v\d")
        self.assertEqual(job["steps"][0]["with"]["ref"], "${{ github.ref_name }}")
        self.assertEqual(job["steps"][1]["with"]["path"], "site")

if __name__ == "__main__":
    unittest.main()
