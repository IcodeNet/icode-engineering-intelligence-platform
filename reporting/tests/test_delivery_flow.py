"""Tests for reporting/repo-health/delivery_flow.py and the delivery flow layout of default_report.py.

The fixture reporting/tests/fixtures/repo-health-flow/api.json holds REST replies for the invented repository
acme-co/acme-orders-web, keyed by the API path that the collector asks for.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import importlib.util
import io
import json
import os
import pathlib
import subprocess
import sys
import tempfile
import unittest
import zipfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
REPO_HEALTH = ROOT / "reporting" / "repo-health"
FIXTURES = pathlib.Path(__file__).resolve().parent / "fixtures"
API = json.loads((FIXTURES / "repo-health-flow" / "api.json").read_text(encoding="utf-8"))
# The recorded reply of the one call that lists the report's earlier issues (delivery_flow.py history).
HISTORY = json.loads((FIXTURES / "repo-health-flow" / "history.json").read_text(encoding="utf-8"))
HYGIENE_FIXTURE = FIXTURES / "acme-orders-web"
SCHEMA_FILE = ROOT / "schemas" / "repo-health-week.schema.json"
SAMPLE = ROOT / "docs" / "samples" / "repo-health-week.json"
REPO = "acme-co/acme-orders-web"
NOW = "2026-11-23T06:17:00Z"


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


flow = load("delivery_flow", REPO_HEALTH / "delivery_flow.py")
report_module = load("default_report", REPO_HEALTH / "default_report.py")
escape = load("eip_markdown", ROOT / ".github" / "scripts" / "eip_markdown.py").md_escape


class FakeGh:
    """Answers `gh api <path>` from a dict; records the paths asked for."""

    def __init__(self, api=None, fail=()):
        self.api = API if api is None else api
        self.fail = set(fail)
        self.paths = []

    def __call__(self, args):
        path = args[-1]
        self.paths.append(path)
        if path in self.fail or path not in self.api:
            raise flow.FetchError("HTTP 404: Not Found ({})".format(path))
        return reply(self.api[path])


def reply(value):
    """The bytes of a recorded reply: JSON, or a zip built from {"__zip__": {member: JSON}} for an artefact download."""
    if isinstance(value, dict) and "__zip__" in value:
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w") as archive:
            for member, content in value["__zip__"].items():
                archive.writestr(member, content if isinstance(content, str) else json.dumps(content))
        return buffer.getvalue()
    return json.dumps(value).encode()


def snapshot(**kwargs):
    gh = kwargs.pop("gh", None) or FakeGh()
    return flow.collect(REPO, flow.parse_time(NOW), gh=gh, log=lambda _m: None, **kwargs), gh


def hygiene(setting="default", private=False):
    return report_module.build(HYGIENE_FIXTURE, setting, private)


def week(snap=None, history=None, **options):
    snap = snap if snap is not None else snapshot()[0]
    return flow.analyse(snap, hygiene(), flow.options_from(**options), history=history)


def by_number(items):
    return {item["number"]: item for item in items}


class CollectTests(unittest.TestCase):
    def test_reads_the_window_and_keeps_no_login(self):
        snap, gh = snapshot()
        self.assertIsNone(snap["error"])
        self.assertEqual(snap["incomplete"], [])
        self.assertEqual(snap["apiCalls"], len(gh.paths))
        numbers = sorted(p["number"] for p in snap["pulls"])
        # 20 was closed without merging, 10 is older than the five weeks; the listing stops at 10.
        self.assertEqual(numbers, [28, 30, 34, 35, 38, 39, 40, 41, 45, 46, 47, 48, 49, 51])
        text = json.dumps(snap)
        for login in ("dev-one", "reviewer-two", "visitor-three", "dependabot[bot]", "github-actions[bot]"):
            self.assertNotIn(login, text)
        # No comment or review text is kept, only the verdict that a first line carries.
        for words in ("tax total", "Ready for review", "Approved-ish", "Notes to self", "REVIEW_HOST_REPORT", "postcode"):
            self.assertNotIn(words, text)
        events = by_number(snap["pulls"])[41]["detail"]["events"]
        self.assertEqual([e.get("verdict") for e in events if e["kind"] == "comment"], ["changes", "approve"])
        self.assertNotIn("example.invalid", text, "links are built from the server and number, not taken from the API")
        self.assertEqual(by_number(snap["pulls"])[41]["url"], "https://github.com/acme-co/acme-orders-web/pull/41")

    def test_the_snapshot_holds_no_raw_mention(self):
        snap, _ = snapshot()
        self.assertNotIn("@acme-ops", json.dumps(snap))
        self.assertEqual(by_number(snap["pulls"])[45]["title"], "Add @\u2026 to the alerts | ping <b>team</b>")
        with tempfile.TemporaryDirectory() as tmp:
            out = pathlib.Path(tmp) / "snapshot.json"
            out.write_text(json.dumps(snap), encoding="utf-8")
            self.assertNotIn(b"acme-ops", out.read_bytes())

    def test_dependency_updates_are_marked_by_bot_or_branch(self):
        pulls = by_number(snapshot()[0]["pulls"])
        self.assertTrue(pulls[39]["dependency"])
        self.assertTrue(pulls[48]["dependency"])
        self.assertFalse(pulls[41]["dependency"])
        # A fork's branch called dependabot/... is not a dependency update; its author is outside the team.
        self.assertFalse(pulls[51]["dependency"])
        self.assertTrue(pulls[51]["external"])
        self.assertFalse(pulls[45]["external"])

    def test_the_default_branch_uses_the_newest_completed_run_of_each_workflow(self):
        runs = snapshot()[0]["defaultBranchRuns"]
        # "Retired nightly" last failed in September, outside the five weeks, so it does not keep the branch red.
        self.assertEqual([(r["workflow"], r["conclusion"], r["runId"]) for r in runs], [("CI", "failure", 9002), ("Docs", "success", 8001)])

    def test_an_old_failure_alone_does_not_make_the_branch_red(self):
        api = dict(API)
        path = "repos/{}/actions/runs?branch=main&event=push&per_page=50".format(REPO)
        api[path] = {"workflow_runs": [r for r in API[path]["workflow_runs"] if r["workflow_id"] != 1]}
        doc = week(snapshot(gh=FakeGh(api))[0])
        self.assertEqual(doc["blockages"]["defaultBranch"]["state"], "passing")

    def test_budget_stops_detail_but_keeps_the_counts(self):
        snap, gh = snapshot(budget=8)
        self.assertEqual(snap["apiCalls"], len(gh.paths))
        self.assertLessEqual(snap["apiCalls"], 8)
        self.assertIn("budget", snap["incomplete"])
        doc = week(snap)
        self.assertEqual(doc["flow"]["merged"]["thisWeek"], 3)
        self.assertLess(doc["flow"]["detailCoverage"]["withDetail"], 3)
        self.assertIn("budget", doc["limits"]["incomplete"])

    def test_a_budget_that_runs_out_before_the_lists_gives_no_delivery_data(self):
        snap, _ = snapshot(budget=2)
        self.assertEqual(snap["pulls"], [])
        self.assertIn("delivery data not available", snap["error"])
        self.assertIsNone(week(snap)["scores"]["delivery"]["score"])

    def test_a_failed_listing_is_recorded_not_raised(self):
        snap, _ = snapshot(gh=FakeGh(fail={"repos/" + REPO}))
        self.assertIn("404", snap["error"])
        doc = week(snap)
        self.assertIsNone(doc["scores"]["delivery"]["score"])
        self.assertIsNone(doc["flow"])
        self.assertTrue(doc["headline"][0].startswith("Delivery health could not be measured this week"))

    def test_unreadable_runs_leave_the_branch_unknown(self):
        path = "repos/{}/actions/runs?branch=main&event=push&per_page=50".format(REPO)
        snap, _ = snapshot(gh=FakeGh(fail={path}))
        self.assertIn("runs-unreadable", snap["incomplete"])
        self.assertEqual(week(snap)["blockages"]["defaultBranch"]["state"], "unknown")

    def test_three_detail_failures_in_a_row_stop_the_detail(self):
        fail = {"repos/{}/pulls/{}".format(REPO, n) for n in (41, 40, 39)}
        snap, gh = snapshot(gh=FakeGh(fail=fail))
        self.assertIn("detail-failures", snap["incomplete"])
        self.assertFalse(any("/pulls/45" in p for p in gh.paths))

    def test_pagination_follows_full_pages_up_to_the_cap(self):
        api = dict(API)
        page = [dict(API["repos/{}/pulls?state=closed&sort=updated&direction=desc&per_page=100&page=1".format(REPO)][0],
                     number=1000 + i, updated_at="2026-11-22T00:00:00Z") for i in range(100)]
        for n in range(1, flow.MAX_CLOSED_PAGES + 1):
            api["repos/{}/pulls?state=closed&sort=updated&direction=desc&per_page=100&page={}".format(REPO, n)] = page
        snap, gh = snapshot(gh=FakeGh(api), budget=50)
        closed_calls = [p for p in gh.paths if "state=closed" in p]
        self.assertEqual(len(closed_calls), flow.MAX_CLOSED_PAGES)
        self.assertIn("closed-list-truncated", snap["incomplete"])
        self.assertIsNone(week(snap)["flow"]["merged"]["average"], "a truncated list gives no average")

    def test_a_bad_repository_name_is_refused_without_a_call(self):
        gh = FakeGh()
        snap = flow.collect("acme-co/acme orders", flow.parse_time(NOW), gh=gh)
        self.assertEqual(gh.paths, [])
        self.assertIn("<owner>/<repo>", snap["error"])

    def test_the_command_line_writes_the_snapshot_with_gh_on_the_path(self):
        with tempfile.TemporaryDirectory() as tmp:
            stub = pathlib.Path(tmp) / "gh"
            stub.write_text("#!/usr/bin/env python3\nimport io, json, sys, zipfile\napi = json.load(open({!r}))\npath = sys.argv[-1]\n"
                            "if path not in api:\n    sys.stderr.write('HTTP 404')\n    sys.exit(1)\n"
                            "value = api[path]\n"
                            "if isinstance(value, dict) and '__zip__' in value:\n"
                            "    buffer = io.BytesIO()\n"
                            "    with zipfile.ZipFile(buffer, 'w') as archive:\n"
                            "        for member, content in value['__zip__'].items():\n"
                            "            archive.writestr(member, json.dumps(content))\n"
                            "    sys.stdout.buffer.write(buffer.getvalue())\n"
                            "else:\n"
                            "    print(json.dumps(value))\n".format(str(FIXTURES / "repo-health-flow" / "api.json")), encoding="utf-8")
            stub.chmod(0o755)
            out = pathlib.Path(tmp) / "out" / "snapshot.json"
            env = dict(os.environ, PATH="{}:{}".format(tmp, os.environ["PATH"]), GITHUB_SERVER_URL="https://github.com")
            result = subprocess.run([sys.executable, "-I", str(REPO_HEALTH / "delivery_flow.py"), "collect", "--repository", REPO,
                                     "--out", str(out), "--now", NOW], capture_output=True, text=True, env=env, check=False)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(json.loads(out.read_text(encoding="utf-8")), snapshot()[0])
            self.assertIn("14 pull requests", result.stdout)


class VerifyTests(unittest.TestCase):
    def test_a_linked_or_oversized_snapshot_is_refused(self):
        import hashlib
        with tempfile.TemporaryDirectory() as tmp:
            outside = pathlib.Path(tmp) / "outside.json"
            outside.write_text(json.dumps(snapshot()[0]), encoding="utf-8")
            data = outside.read_bytes()
            download = pathlib.Path(tmp) / "download"
            download.mkdir()
            (download / "snapshot.json").symlink_to(outside)
            out = pathlib.Path(tmp) / "out" / "snapshot.json"
            self.assertEqual(flow.verify(download, hashlib.sha256(data).hexdigest(), len(data), out), "mismatch")
            self.assertIn("not available", json.loads(out.read_text())["error"])
            (download / "snapshot.json").unlink()
            (download / "snapshot.json").write_bytes(data)
            self.assertEqual(flow.verify(download, hashlib.sha256(data).hexdigest(), len(data), out), "ok")
            self.assertEqual(out.read_bytes(), data)
            saved = flow.SNAPSHOT_CAP
            flow.SNAPSHOT_CAP = 10
            try:
                self.assertEqual(flow.verify(download, hashlib.sha256(data).hexdigest(), len(data), out), "mismatch")
            finally:
                flow.SNAPSHOT_CAP = saved


class FlowTests(unittest.TestCase):
    def setUp(self):
        self.doc = week()
        self.flow = self.doc["flow"]

    def test_merged_counts_this_week_and_the_four_week_average(self):
        self.assertEqual(self.flow["merged"], {"thisWeek": 3, "average": 1.0, "averageWeeks": 4, "direction": "up", "better": True,
                                             "storedWeeks": 0})
        self.assertEqual(self.flow["dependencyMerged"]["thisWeek"], 1)

    def test_cycle_time_and_its_stages(self):
        c = self.flow["cycleTimeHours"]
        # 41: first commit 19 Nov 09:00 to merge 22 Nov 10:00 = 73 h; 40: 08:30 to 14:00 = 5.5 h; 38: 11:00 to 13:00 = 2 h.
        self.assertEqual(c["total"]["thisWeek"], 5.5)
        # Pickup: 41 opened 09:00, first verdict comment 13:00 (the EIP comment is no verdict) = 4 h; 40: 1 h.
        self.assertEqual(c["pickup"]["thisWeek"], 2.5)
        self.assertEqual(c["total"]["average"], 61.0)
        self.assertEqual(c["total"]["direction"], "down")
        self.assertIs(c["total"]["better"], True)
        self.assertEqual(self.flow["cycleTimeBand"], "great")
        # 41 took 73 hours but only 39 working hours (21 and 22 Nov are a weekend): good, not needs attention.
        self.assertEqual(self.flow["bandCounts"], {"great": 2, "good": 1, "needs-attention": 0})

    def test_size_and_unreviewed_merges(self):
        self.assertEqual(self.flow["sizeLines"]["thisWeek"], 30)
        self.assertEqual(self.flow["smallSharePercent"]["thisWeek"], 100)
        # 38 had only a comment review from its author's own account without a verdict ("Approved by product").
        self.assertEqual(self.flow["mergedWithoutReviewPercent"]["thisWeek"], 33)
        self.assertEqual(self.flow["mergedWithoutReviewCount"], {"thisWeek": 1, "of": 3})
        merged = by_number(self.flow["mergedThisWeek"])
        self.assertIs(merged[38]["reviewed"], False)
        self.assertEqual(merged[41]["band"], "good")


class ReviewRuleTests(unittest.TestCase):
    def said(self, body, pattern=""):
        return flow.verdict_of(body, flow.options_from(verdict_pattern=pattern)["verdict"])

    def test_a_verdict_must_be_a_whole_token_at_the_start(self):
        counted = {"READY": "approve", "**CHANGES NEEDED**": "changes", "## Verdict: READY": "approve", "NOT READY: tests fail": "changes",
                   "> lgtm": "approve", "Approved.": "approve", "READY - looks good": "approve", "ready!": "approve",
                   "Blocked: waiting on the API": "changes", "CHANGES REQUESTED \u2014 see below": "changes", "`READY`": "approve",
                   "CHANGES NEEDED (3 findings)": "changes", "READY (see notes)": "approve", "**Verdict:** READY": "approve",
                   "_Verdict_: NOT READY": "changes", "Verdict: **APPROVED** (two nits)": "approve"}
        for body, verdict in counted.items():
            self.assertEqual(self.said(body), verdict, body)
        for body in ("Ready for review", "Approved by product, pending design", "Blocked by #12", "Approved-ish, one nit",
                     "Thanks! I am READY to merge", "READYING the release", "lgtm2", "Ready(ish)?", "**Verdict:** ready for review", ""):
            self.assertIsNone(self.said(body), body)

    def test_first_line_splits_on_line_feed_only(self):
        self.assertEqual(flow.first_line("\r\n  \r\nREADY\r\nmore"), "READY")
        self.assertEqual(self.said("\r\n**CHANGES NEEDED**\r\nThe total is wrong."), "changes")
        for separator in ("\u2028", "\u2029", "\x85", "\x0b", "\x0c", "\r"):
            self.assertIsNone(self.said("Thanks" + separator + "READY"), repr(separator))

    def pull(self, *events):
        return {"number": 1, "createdAt": "2026-11-20T09:00:00Z", "mergedAt": "2026-11-22T09:00:00Z", "state": "merged",
                "detail": {"events": list(events)}}

    def verdicts(self, pull, **options):
        return [v for _, v in flow.review_events(pull, flow.options_from(**options))]

    def test_which_events_count(self):
        at = "2026-11-20T10:00:00Z"
        cases = [
            ({"kind": "review", "state": "approved", "byAuthor": False, "byBot": True}, ["approve"]),
            ({"kind": "review", "state": "changes_requested", "byAuthor": False, "byBot": False}, ["changes"]),
            ({"kind": "review", "state": "commented", "verdict": None, "byAuthor": False, "byBot": False}, [None]),
            ({"kind": "review", "state": "commented", "verdict": None, "byAuthor": True, "byBot": False}, []),
            ({"kind": "review", "state": "commented", "verdict": None, "byAuthor": False, "byBot": True}, []),
            ({"kind": "review", "state": "dismissed", "verdict": None, "byAuthor": False, "byBot": True}, []),
            ({"kind": "review", "state": "commented", "verdict": "approve", "byAuthor": True, "byBot": False}, ["approve"]),
            ({"kind": "review", "state": "commented", "verdict": "changes", "byAuthor": False, "byBot": True}, ["changes"]),
            ({"kind": "comment", "verdict": "approve", "byAuthor": True, "byBot": False}, ["approve"]),
            ({"kind": "comment", "verdict": "changes", "byAuthor": False, "byBot": True}, ["changes"]),
            ({"kind": "comment", "verdict": None, "byAuthor": False, "byBot": False}, []),
        ]
        for event, expected in cases:
            self.assertEqual(self.verdicts(self.pull(dict(event, at=at))), expected, event)

    def test_a_custom_pattern_replaces_the_default(self):
        pattern = r"^Review result: (?P<verdict>approved|rework)$"
        self.assertEqual(self.said("Review result: rework", pattern), "changes")
        self.assertEqual(self.said("Review result: approved", pattern), "approve")
        self.assertIsNone(self.said("READY", pattern))

    def test_the_collector_uses_the_pattern_and_records_it(self):
        pattern = flow.options_from(verdict_pattern=r"^(?P<verdict>lgtm)$")["verdict"]
        snap = flow.collect(REPO, flow.parse_time(NOW), gh=FakeGh(), log=lambda _m: None, verdict=pattern)
        self.assertEqual(snap["verdictPattern"], r"^(?P<verdict>lgtm)$")
        self.assertEqual([e for e in by_number(snap["pulls"])[41]["detail"]["events"] if e["kind"] == "comment"], [])
        self.assertEqual(week(snap)["settings"]["verdictPattern"], r"^(?P<verdict>lgtm)$")

    def test_an_invalid_pattern_falls_back_to_the_default_with_a_warning(self):
        for bad in ("(", "^READY$"):
            messages = []
            options = flow.options_from(verdict_pattern=bad, log=messages.append)
            self.assertEqual(options["verdict"].pattern, flow.DEFAULT_VERDICT_PATTERN)
            self.assertTrue(messages and messages[0].startswith("::warning"), bad)

    def test_exclude_author_ignores_the_authors_verdicts(self):
        doc = week(exclude_author=True)
        merged = by_number(doc["flow"]["mergedThisWeek"])
        self.assertIs(merged[41]["reviewed"], False, "41's verdict comments come from the author's own account")
        self.assertIs(merged[40]["reviewed"], True)

    def test_coding_ends_when_a_draft_is_marked_ready(self):
        pull = {"number": 1, "createdAt": "2026-11-20T09:00:00Z", "mergedAt": "2026-11-22T09:00:00Z", "state": "merged",
                "detail": {"additions": 1, "deletions": 1, "events": [
                    {"kind": "commit", "at": "2026-11-20T08:00:00Z"}, {"kind": "ready", "at": "2026-11-21T09:00:00Z"},
                    {"kind": "review", "at": "2026-11-21T10:00:00Z", "state": "approved"}]}}
        s = flow.stages(pull, flow.options_from())
        self.assertEqual((s["coding"], s["pickup"]), (25.0, 1.0))


class BlockageTests(unittest.TestCase):
    def setUp(self):
        self.doc = week()
        self.blockages = self.doc["blockages"]

    def test_stuck_pull_requests_and_why(self):
        stuck = {s["number"]: s["reason"] for s in self.blockages["stuck"]}
        self.assertEqual(stuck, {47: "draft", 45: "awaiting-first-review", 51: "awaiting-first-review", 49: "conflicts"})
        self.assertEqual([s["number"] for s in self.blockages["stuck"]], [47, 45, 51, 49], "oldest first")
        # 51 comes from a fork by someone outside the team: listed, but it takes no points.
        self.assertTrue(by_number(self.blockages["stuck"])[51]["external"])

    def test_waiting_for_review_counts_a_re_review_after_new_commits(self):
        waiting = by_number(self.blockages["waitingForReview"])
        self.assertEqual(waiting[46]["reason"], "awaiting-re-review")
        self.assertEqual(waiting[46]["since"], "2026-11-22T08:00:00Z")
        self.assertIs(waiting[46]["longWait"], False)
        self.assertIs(waiting[45]["longWait"], True)
        self.assertEqual(self.blockages["waitingLongCount"], 0, "45 is already stuck")

    def test_reason_rules(self):
        options = flow.options_from()
        now = flow.parse_time(NOW)
        base = {"number": 1, "createdAt": "2026-11-20T09:00:00Z", "draft": False}

        def reason(**detail):
            events = detail.pop("events", [])
            return flow.open_reason(dict(base, detail=dict({"events": events, "mergeableState": "clean", "ci": "passing"}, **detail)),
                                    options, now)[0]
        commit = {"kind": "commit", "at": "2026-11-21T09:00:00Z"}
        changes = {"kind": "comment", "at": "2026-11-20T10:00:00Z", "verdict": "changes"}
        self.assertEqual(reason(ci="failing"), "ci-failing")
        self.assertEqual(reason(mergeableState="dirty", ci="failing"), "conflicts")
        self.assertEqual(reason(), "awaiting-first-review")
        self.assertEqual(reason(events=[changes]), "changes-requested")
        self.assertEqual(reason(events=[changes, commit]), "awaiting-re-review")
        self.assertEqual(reason(events=[{"kind": "review", "at": "2026-11-20T10:00:00Z", "state": "approved"}]), "approved-not-merged")
        self.assertEqual(reason(events=[{"kind": "review", "at": "2026-11-20T10:00:00Z", "state": "commented"}]), "reviewed-no-verdict")
        self.assertEqual(flow.open_reason(dict(base, detail=None), options, now)[0], "not-checked")
        self.assertEqual(flow.open_reason(dict(base, draft=True, detail=None), options, now)[0], "draft")
        for code in ("ci-failing", "conflicts", "awaiting-first-review", "changes-requested", "awaiting-re-review",
                     "approved-not-merged", "reviewed-no-verdict", "not-checked", "draft"):
            self.assertIn(code, flow.REASONS)

    def test_default_branch_and_dependency_updates(self):
        branch = self.blockages["defaultBranch"]
        self.assertEqual((branch["name"], branch["state"]), ("main", "failing"))
        self.assertEqual(branch["failing"], [{"workflow": "CI", "url": "https://github.com/acme-co/acme-orders-web/actions/runs/9002"}])
        self.assertEqual([d["number"] for d in self.blockages["dependencyLeftOpen"]], [48])

    def test_a_longer_stuck_threshold_clears_the_list(self):
        doc = week(stuck_days=30)
        self.assertEqual(doc["blockages"]["stuck"], [])
        self.assertEqual(doc["settings"]["stuckAfterDays"], 30)


class ScoreAndHeadlineTests(unittest.TestCase):
    def test_delivery_score_is_100_minus_the_fixed_deductions(self):
        delivery = week()["scores"]["delivery"]
        self.assertEqual([(d["rule"], d["points"], d["count"]) for d in delivery["deductions"]],
                         [("default-branch-failing", 20, 1), ("stuck", 10, 2), ("dependency-left-open", 2, 1),
                          ("reverted", 5, 1), ("new-findings", 5, 4)])
        self.assertEqual(delivery["deductions"][1]["explanation"],
                         "\u221210: 2 pull requests from the team, not drafts, open longer than 5 days (5 points each, at most 25)")
        self.assertEqual(delivery["deductions"][4]["explanation"],
                         "\u22125: the pull requests merged this week brought 4 new EIP findings")
        self.assertNotIn("percent", delivery["deductions"][0])
        self.assertEqual((delivery["score"], delivery["light"]), (58, "amber"))

    def test_caps_and_floor(self):
        self.assertEqual([flow.light(s) for s in (100, 80, 79, 50, 49, 0, None)], ["green", "green", "amber", "amber", "red", "red", None])
        snap = snapshot()[0]
        for pull in snap["pulls"]:
            if pull["state"] == "merged":
                pull["state"] = "open"
                pull["createdAt"] = "2026-09-01T09:00:00Z"
                pull["draft"] = False
        doc = week(snap)
        points = {d["rule"]: d["points"] for d in doc["scores"]["delivery"]["deductions"]}
        self.assertEqual(points["stuck"], 25)
        self.assertEqual(points["dependency-left-open"], 4)
        self.assertIn("nothing-merged", points)
        self.assertGreaterEqual(doc["scores"]["delivery"]["score"], 0)

    def test_bands_follow_swarmia(self):
        self.assertEqual(flow.band(23.9, 23.9), "great")
        self.assertEqual(flow.band(24, 24), "good")
        self.assertEqual(flow.band(200, 119.9), "good")
        self.assertEqual(flow.band(200, 120), "needs-attention")
        friday = flow.parse_time("2026-11-20T12:00:00Z")
        monday = flow.parse_time("2026-11-23T12:00:00Z")
        self.assertEqual(flow.working_hours(friday, monday), 24.0)

    def test_three_headline_sentences(self):
        first, second, third = week()["headline"]
        self.assertTrue(first.startswith("Delivery health is 58/100 (amber): 3 pull requests merged in the last 7 days"))
        self.assertIn("(the 4-week average is 1 a week, so this is up)", first)
        self.assertTrue(first.endswith(" publishes; quality and stability took 10 points off: 1 revert merged and 4 new EIP "
                                       "findings."))
        self.assertEqual(first.count(". "), 0, "the quality clause keeps the headline at three sentences")
        self.assertIn("which is 'great' in the cycle time bands that Swarmia (an engineering-metrics company) publishes", first)
        self.assertTrue(second.startswith("Blocked: 4 pull requests open longer than 5 days (the oldest that is not a draft, #45"))
        self.assertIn("the default branch main failing", second)
        self.assertEqual(third, "Repo hygiene is 69/100 (amber): 4 of 9 file checks fail, most in Documentation (25/100); "
                                "the folded Repo hygiene section at the end lists them.")

    def test_nothing_blocked_sentence(self):
        snap = snapshot()[0]
        snap["pulls"] = [p for p in snap["pulls"] if p["state"] == "merged"]
        snap["defaultBranchRuns"] = [r for r in snap["defaultBranchRuns"] if r["workflow"] == "Docs"]
        snap["quality"] = None
        by_number(snap["pulls"])[38]["title"] = "Tidy the README"
        doc = week(snap)
        self.assertEqual(doc["headline"][1], "Nothing is blocked: no pull request has been open longer than 5 days, none waits more "
                                             "than a day for a review, and the default branch main is passing.")
        self.assertEqual(doc["scores"]["delivery"]["score"], 100)


class RenderTests(unittest.TestCase):
    def render(self, snap=None):
        return report_module.flow_report(hygiene(), snap if snap is not None else snapshot()[0], flow.options_from())

    def test_title_sections_and_hidden_block(self):
        body, doc = self.render()
        lines = body.split("\n")
        self.assertEqual(lines[0], "# Repo health: acme-orders-web (delivery 58/100, hygiene 69/100)")
        headings = [line for line in lines if line.startswith("## ")]
        self.assertEqual(headings, ["## Headline", "## Recommended actions", "## Delivery flow", "## Blockages", "## Quality and stability",
                                    "## Repeated issues and hotspots", "## How the scores are worked out", "## Repo hygiene"])
        self.assertEqual(flow.read_hidden_block(body), json.loads(json.dumps(doc)))
        self.assertLess(len(body.encode("utf-8")), 60000)

    def test_untrusted_titles_are_escaped(self):
        body, _ = self.render()
        visible = body.split("<!-- eip-repo-health-week")[0]
        self.assertNotIn("@acme-ops", visible)
        self.assertNotIn("<b>", visible)
        self.assertIn("&lt;b&gt;", visible)

    def test_mentions_are_redacted_in_the_json_too(self):
        body, doc = self.render()
        self.assertNotIn("acme-ops", json.dumps(doc))
        self.assertEqual(by_number(doc["blockages"]["stuck"])[45]["title"], "Add @\u2026 to the alerts | ping <b>team</b>")
        self.assertNotIn("acme-ops", body)

    def test_links_are_rebuilt_from_server_repository_and_number(self):
        snap = snapshot()[0]
        for pull in snap["pulls"]:
            pull["url"] = "https://evil.example/phish"
        for run in snap["defaultBranchRuns"]:
            run["url"] = "https://evil.example/run"
        snap["server"] = "javascript:alert(1)"
        body, doc = self.render(snap)
        self.assertNotIn("evil.example", body)
        self.assertNotIn("javascript:", body)
        self.assertEqual(doc["blockages"]["defaultBranch"]["failing"][0]["url"], "https://github.com/acme-co/acme-orders-web/actions/runs/9002")

    def test_the_hidden_block_never_holds_a_comment_end(self):
        snap = snapshot()[0]
        snap["pulls"][0]["title"] = "Close --> the comment -- early"
        snap["repository"] = "acme-co/acme--orders"
        body, doc = self.render(snap)
        block = body[body.index("<!-- eip-repo-health-week"):]
        inner = block.split("\n")[1]
        self.assertNotIn("--", inner)
        self.assertEqual(flow.read_hidden_block(body)["repository"], "acme-co/acme--orders")
        self.assertTrue(body.endswith("\n-->\n"))

    def test_long_hostile_titles_shorten_the_lists_to_stay_under_the_budget(self):
        snap = snapshot()[0]
        stuck = next(p for p in snap["pulls"] if p["number"] == 45)
        merged = next(p for p in snap["pulls"] if p["number"] == 40)
        for i in range(300):
            for template, offset in ((stuck, 1000), (merged, 2000)):
                copy = json.loads(json.dumps(template))
                copy["number"] = offset + i
                copy["title"] = ("@<\U0001F600|`[" * 30)[:120]
                snap["pulls"].append(copy)
        body, doc = self.render(snap)
        self.assertLessEqual(len(body.encode("utf-8")), flow.BODY_BUDGET)
        self.assertLess(doc["limits"]["listCap"], flow.MAX_LISTED)
        self.assertEqual(doc["blockages"]["stuckCount"], 304)
        self.assertIn("| and ", body)
        self.assertEqual(flow.read_hidden_block(body), json.loads(json.dumps(doc)))
        empty = flow.cap_lists(json.loads(json.dumps(doc)), 0)
        self.assertTrue(flow.headline(empty, markdown=True, escape=escape)[1].startswith("Blocked: 304 pull requests open longer than 5 days,"))

    def test_every_number_row_has_a_meaning_and_no_login_reaches_the_report(self):
        body, doc = self.render()
        for login in ("dev-one", "reviewer-two"):
            self.assertNotIn(login, body)
        rows = [line for line in body.split("\n") if line.startswith("| ") and line.count("|") == 6 and not line.startswith("| ---")]
        for row in rows:
            self.assertTrue(row.rstrip(" |").split("|")[-1].strip(), row)
        self.assertIn("| Cycle time (median) | 5.5 hours | 2.5 days | ↓ down (better) |", body)

    def test_missing_data_gives_the_same_layout_marked_not_available(self):
        body, doc = self.render({})
        self.assertTrue(body.startswith("# Repo health: acme-orders-web (delivery n/a, hygiene 69/100)"))
        self.assertIn("Not available this week: the delivery data was not collected", body)
        self.assertIs(doc["limits"]["available"], False)

    def test_the_command_line_writes_the_week_json_and_no_detail_files(self):
        with tempfile.TemporaryDirectory() as tmp:
            snap = pathlib.Path(tmp) / "snapshot.json"
            snap.write_text(json.dumps(snapshot()[0]), encoding="utf-8")
            week_file = pathlib.Path(tmp) / "out" / "week.json"
            details = pathlib.Path(tmp) / "details"
            result = subprocess.run([sys.executable, "-I", str(REPO_HEALTH / "default_report.py"), "--repo", str(HYGIENE_FIXTURE),
                                     "--flow-snapshot", str(snap), "--week-json", str(week_file),
                                     "--stuck-after-days", "7", "--exclude-author-reviews"],
                                    capture_output=True, text=True, check=False)
            self.assertEqual(result.returncode, 0, result.stderr)
            written = json.loads(week_file.read_text(encoding="utf-8"))
            self.assertEqual(written, flow.read_hidden_block(result.stdout))
            self.assertEqual(written["settings"]["stuckAfterDays"], 7)
            self.assertIs(written["settings"]["excludeAuthorReviews"], True)
            # The file checks sit in the folded Repo hygiene section of the body, so no detail comment is posted, and
            # --details-dir is refused together with --flow-snapshot.
            self.assertFalse(details.exists())
            refused = subprocess.run([sys.executable, "-I", str(REPO_HEALTH / "default_report.py"), "--repo", str(HYGIENE_FIXTURE),
                                      "--details-dir", str(details), "--flow-snapshot", str(snap)],
                                     capture_output=True, text=True, check=False)
            self.assertEqual(refused.returncode, 2)
            self.assertEqual(refused.stdout, "")
            self.assertFalse(details.exists())
            self.assertIn("<details><summary>", result.stdout.split("## Repo hygiene")[1])

    def test_a_missing_snapshot_file_still_exits_zero(self):
        result = subprocess.run([sys.executable, "-I", str(REPO_HEALTH / "default_report.py"), "--repo", str(HYGIENE_FIXTURE),
                                 "--flow-snapshot", "/nonexistent/snapshot.json"], capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 0)
        self.assertIn("(delivery n/a, hygiene 69/100)", result.stdout.split("\n")[0])


def validate(schema, node, value, path="$"):
    """A small validator for the keywords the published schemas use (type, const, minimum, pattern, required,
    properties, items, $ref). Returns a list of problems."""
    import re
    if "$ref" in node:
        node = schema["$defs"][node["$ref"].split("/")[-1]]
    problems = []
    kinds = node.get("type")
    if kinds:
        kinds = kinds if isinstance(kinds, list) else [kinds]
        names = {"object": dict, "array": list, "string": str, "boolean": bool, "null": type(None)}
        ok = any((k == "integer" and isinstance(value, int) and not isinstance(value, bool))
                 or (k == "number" and isinstance(value, (int, float)) and not isinstance(value, bool))
                 or (k in names and isinstance(value, names[k])) for k in kinds)
        if not ok:
            return ["{}: {!r} is not {}".format(path, value, kinds)]
    if "const" in node and value != node["const"]:
        problems.append("{}: not {}".format(path, node["const"]))
    if "minimum" in node and isinstance(value, (int, float)) and not isinstance(value, bool) and value < node["minimum"]:
        problems.append("{}: {!r} is under {}".format(path, value, node["minimum"]))
    if "pattern" in node and isinstance(value, str) and not re.search(node["pattern"], value):
        problems.append("{}: {!r} does not match".format(path, value))
    if isinstance(value, dict):
        for name in node.get("required", []):
            if name not in value:
                problems.append("{}: missing {}".format(path, name))
        for name, sub in node.get("properties", {}).items():
            if name in value:
                problems += validate(schema, sub, value[name], path + "." + name)
    if isinstance(value, list) and isinstance(node.get("items"), dict):
        for index, item in enumerate(value):
            problems += validate(schema, node["items"], item, "{}[{}]".format(path, index))
    return problems


class SchemaTests(unittest.TestCase):
    def setUp(self):
        self.schema = json.loads(SCHEMA_FILE.read_text(encoding="utf-8"))

    def test_the_schema_version_matches_the_writer(self):
        self.assertEqual(self.schema["x-eip-schemaVersion"], flow.SCHEMA_VERSION)
        self.assertEqual(self.schema["properties"]["schema"]["const"], flow.SCHEMA)

    def test_documents_validate(self):
        documents = {"full": week(), "missing data": week({}), "budget": week(snapshot(budget=8)[0]),
                     "author excluded": week(exclude_author=True), "stored weeks": week(history=HISTORY),
                     "missing data with stored weeks": week({}, history=HISTORY)}
        for name, doc in documents.items():
            with self.subTest(document=name):
                self.assertEqual(validate(self.schema, self.schema, json.loads(json.dumps(doc))), [])

    def test_every_written_key_is_described(self):
        def keys(value, node, path):
            if "$ref" in node:
                node = self.schema["$defs"][node["$ref"].split("/")[-1]]
            if isinstance(value, dict) and "properties" in node:
                for key, sub in value.items():
                    self.assertIn(key, node["properties"], "{}.{} is not in the schema".format(path, key))
                    keys(sub, node["properties"][key], path + "." + key)
            if isinstance(value, list) and isinstance(node.get("items"), dict):
                for item in value:
                    keys(item, node["items"], path + "[]")
        keys(json.loads(json.dumps(week(history=HISTORY))), self.schema, "$")

    def test_the_sample_matches_the_generator(self):
        self.assertEqual(json.loads(SAMPLE.read_text(encoding="utf-8")), json.loads(json.dumps(week(history=HISTORY))))


if __name__ == "__main__":
    unittest.main()
