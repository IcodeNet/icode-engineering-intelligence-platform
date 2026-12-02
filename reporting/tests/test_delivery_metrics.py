"""Tests for the delivery metrics in reporting/trend/delivery.py.

Run from the repository root:
    python3 -m pip install pyyaml
    python3 -m unittest discover -s reporting/tests -v
"""
import json
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import unittest

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[2]
TREND = ROOT / "reporting" / "trend"
FIX = pathlib.Path(__file__).resolve().parent / "fixtures"
RUNS = FIX / "trend-runs"
DELIVERY = FIX / "delivery"
SAMPLES = ROOT / "docs" / "samples"
WORKFLOW = ROOT / ".github" / "workflows" / "eip-delivery-metrics.yml"
TREND_WORKFLOW = ROOT / ".github" / "workflows" / "eip-trend-report.yml"
NOW = "2026-11-23T09:00:00Z"
SAMPLE_ARGS = ["--days", "42", "--now", NOW, "--repository", "acme-co/acme-orders-web",
               "--deployments", "deployments.json", "--incidents", "incidents.json",
               "--events-root", str(DELIVERY)]

sys.path.insert(0, str(TREND))
import aggregate  # noqa: E402
import delivery  # noqa: E402
import fetch_artifacts  # noqa: E402
import render_delivery  # noqa: E402

when = aggregate.parse_timestamp


def build_report(prs_path=None, runs=RUNS, deployments=None, incidents=None, environment="production", days=42):
    now = when(NOW)
    prs, meta = delivery.load_pull_requests(str(prs_path or DELIVERY / "pull-requests.json"), now, days)
    loaded, skipped, _, _ = aggregate.load_runs(str(runs), now, days)
    dep = delivery.load_deployments(str(DELIVERY / deployments)) if deployments else None
    inc = delivery.load_incidents(str(DELIVERY / incidents)) if incidents else None
    return delivery.compute(prs, meta, loaded, skipped, now, days, dep, inc, environment)


class StatisticsTests(unittest.TestCase):
    def test_nearest_rank_percentile(self):
        self.assertEqual(delivery.percentile([], 90), None)
        self.assertEqual(delivery.percentile([5], 90), 5)
        self.assertEqual(delivery.percentile(list(range(1, 11)), 90), 9)
        self.assertEqual(delivery.percentile(list(range(1, 12)), 90), 10)
        self.assertEqual(delivery.percentile([30, 10, 20], 90), 30)

    def test_median(self):
        self.assertEqual(delivery.median([]), None)
        self.assertEqual(delivery.median([3, 1, 2]), 2)
        self.assertEqual(delivery.median([4, 1, 2, 3]), 2.5)

    def test_distribution_scales_and_rounds(self):
        d = delivery.distribution([3600, 7200, 5400], 3600)
        self.assertEqual(d, {"samples": 3, "median": 1.5, "p90": 2.0})
        self.assertEqual(delivery.distribution([]), {"samples": 0, "median": None, "p90": None})

    def test_size_buckets(self):
        self.assertEqual([delivery.size_bucket(n) for n in (0, 10, 11, 50, 51, 250, 251, 1000, 1001)],
                         ["XS", "XS", "S", "S", "M", "M", "L", "L", "XL"])


class FixtureTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.report = build_report()

    def test_pull_request_counts_and_exclusions(self):
        prs = self.report["pullRequests"]
        self.assertEqual((prs["analysed"], prs["merged"], prs["closedUnmerged"]), (6, 5, 1))
        excluded = {e["reason"]: e["pullRequests"] for e in prs["excluded"]}
        self.assertEqual(excluded, {"bot": 1, "report-output": 1, "outside-window": 1})

    def test_lead_time_and_first_review(self):
        self.assertEqual(self.report["leadTimeHours"], {"samples": 5, "median": 56.0, "p90": 78.0})
        review = self.report["firstReviewHours"]
        self.assertEqual((review["samples"], review["median"], review["p90"]), (4, 14.5, 24.0))
        self.assertEqual((review["checked"], review["reviewedShare"]), (5, 80.0))

    def test_size_and_buckets(self):
        size = self.report["size"]
        self.assertEqual((size["lines"]["median"], size["lines"]["p90"], size["lines"]["samples"]), (150.0, 1200.0, 5))
        self.assertEqual((size["files"]["median"], size["files"]["p90"]), (6.0, 25.0))
        self.assertEqual({b["bucket"]: b["pullRequests"] for b in size["buckets"]},
                         {"XS": 1, "S": 1, "M": 1, "L": 1, "XL": 1})

    def test_merge_rate(self):
        self.assertEqual(self.report["mergeRate"], {"merged": 5, "closed": 6, "rate": 83.3})

    def test_runs_join_to_pull_requests_by_head_branch(self):
        gate, sup, found = self.report["gate"], self.report["suppression"], self.report["findingsPerPullRequest"]
        self.assertEqual((gate["runs"], gate["passed"], gate["passRate"]), (14, 10, 71.4))
        self.assertEqual(gate["runsWithoutPullRequest"], 6)
        self.assertEqual((sup["suppressed"], sup["findings"], sup["rate"], sup["pullRequests"]), (2, 9, 22.2, 5))
        self.assertEqual((found["median"], found["p90"], found["total"]), (1.0, 3.0, 7))

    def test_weeks_are_continuous_and_carry_pull_request_measures(self):
        starts = [w["weekStart"] for w in self.report["weeks"]]
        self.assertEqual(starts[0], "2026-10-12")
        self.assertEqual(starts[-1], "2026-11-16")
        self.assertEqual(len(starts), 6)
        week = self.report["weeks"][1]
        self.assertEqual((week["merged"], week["closedUnmerged"], week["mergeRate"]), (1, 1, 50.0))
        empty = self.report["weeks"][4]
        self.assertEqual((empty["merged"], empty["mergeRate"], empty["leadTimeHours"]["median"]), (0, None, None))

    def test_report_is_json_serialisable(self):
        json.dumps(self.report)


class BotAndRunTests(unittest.TestCase):
    def test_runs_of_a_bot_pull_request_are_not_counted(self):
        with tempfile.TemporaryDirectory() as tmp:
            run = pathlib.Path(tmp, "1")
            run.mkdir()
            (run / "run-summary.json").write_text(json.dumps({
                "SchemaVersion": "1.3", "Timestamp": "2026-11-09T09:30:00Z", "GatePassed": False,
                "ActiveFindings": 4, "SuppressedFindings": 0, "Branch": "x"}))
            (run / "run-meta.json").write_text(json.dumps({"headBranch": "deps/bump-acme-lib", "headRepositoryId": "1000001"}))
            report = build_report(runs=tmp)
        self.assertEqual(report["gate"]["runs"], 0)
        self.assertEqual(report["gate"]["runsOfExcludedPullRequests"], 1)
        self.assertEqual(report["findingsPerPullRequest"]["pullRequests"], 0)

    def test_exclusion_reason(self):
        self.assertEqual(delivery.exclusion_reason({"authorType": "Bot"}), "bot")
        self.assertEqual(delivery.exclusion_reason({"authorType": "bot"}), "bot")
        self.assertEqual(delivery.exclusion_reason({"authorType": "User", "labels": ["EIP-Trend-Report"]}), "report-output")
        self.assertIsNone(delivery.exclusion_reason({"authorType": "User", "labels": ["bug"]}))

    def test_a_pull_request_with_no_runs_or_no_data_still_reports_an_empty_report(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp, "prs.json")
            path.write_text(json.dumps({"schemaVersion": "1.0", "pullRequests": []}))
            report = build_report(prs_path=path, runs=tmp)
            text = render_delivery.render_markdown(report)
        self.assertEqual(report["pullRequests"]["analysed"], 0)
        self.assertEqual(report["weeks"], [])
        self.assertIn("No closed pull requests", text)

    def test_bad_records_are_counted_not_fatal(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp, "prs.json")
            path.write_text(json.dumps({"schemaVersion": "1.0", "pullRequests": [
                "x", {"number": "a"}, {"number": 1, "createdAt": "2026-11-10T10:00:00Z", "closedAt": "2026-11-10T09:00:00Z"}]}))
            report = build_report(prs_path=path)
        self.assertEqual(report["pullRequests"]["excluded"], [{"reason": "invalid", "pullRequests": 3}])

    def test_pull_request_file_is_read_by_major_only(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp, "prs.json")
            path.write_text(json.dumps({"schemaVersion": "1.99", "pullRequests": []}))
            records, _meta = delivery.load_pull_requests(str(path), when(NOW), 28)
        self.assertEqual(records, [])

    def test_unsupported_pull_request_file_is_an_error(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp, "prs.json")
            path.write_text(json.dumps({"schemaVersion": "2.0", "pullRequests": []}))
            with self.assertRaises(delivery.DeliveryError):
                delivery.load_pull_requests(str(path), when(NOW), 28)
            with self.assertRaises(delivery.DeliveryError):
                delivery.load_pull_requests(str(pathlib.Path(tmp, "missing.json")), when(NOW), 28)


class DoraTests(unittest.TestCase):
    def status(self, report):
        return {d["key"]: d["status"] for d in report["dora"]}

    def test_without_events_two_keys_are_not_covered_and_lead_time_is_a_proxy(self):
        report = build_report()
        self.assertEqual(self.status(report), {
            "deploymentFrequency": "not covered", "leadTimeForChanges": "proxy",
            "changeFailureRate": "not covered", "failedDeploymentRecoveryTime": "not covered"})
        self.assertIsNone(report["deliveryEvents"]["changeFailureRate"])
        text = render_delivery.render_markdown(report)
        self.assertIn("Not covered", text)
        self.assertNotIn("## Deployments and incidents", text)
        self.assertNotIn("Deployments |", text)

    def test_deployments_alone_cover_frequency_only(self):
        report = build_report(deployments="deployments.json")
        self.assertEqual(self.status(report)["deploymentFrequency"], "covered")
        self.assertEqual(self.status(report)["changeFailureRate"], "not covered")
        self.assertIsNone(report["deliveryEvents"]["changeFailureRate"])
        self.assertEqual(report["deliveryEvents"]["deployments"]["succeeded"], 6)

    def test_deployments_and_incidents_cover_change_failure_rate(self):
        report = build_report(deployments="deployments.json", incidents="incidents.json")
        events = report["deliveryEvents"]
        self.assertEqual(self.status(report)["changeFailureRate"], "covered")
        self.assertEqual(self.status(report)["failedDeploymentRecoveryTime"], "not covered")
        # d3 failed itself; d4 and d7 have an incident; the staging deployment and the unlinked incident do not count.
        self.assertEqual((events["deployments"]["total"], events["deployments"]["causedFailure"]), (7, 3))
        self.assertEqual(events["changeFailureRate"], 42.9)
        self.assertEqual((events["incidents"]["inWindow"], events["incidents"]["linkedToDeployments"],
                          events["incidents"]["notLinked"]), (3, 2, 1))
        self.assertEqual(events["deployments"]["perWeek"], 1.0)
        self.assertEqual(sum(w["deployments"] for w in report["weeks"]), 6)

    def test_environment_filter(self):
        report = build_report(deployments="deployments.json", incidents="incidents.json", environment="staging")
        self.assertEqual(report["deliveryEvents"]["deployments"]["total"], 1)
        self.assertEqual(report["deliveryEvents"]["changeFailureRate"], 0.0)


class EventFileTests(unittest.TestCase):
    def write(self, tmp, name, data):
        path = pathlib.Path(tmp, name)
        path.write_text(data if isinstance(data, str) else json.dumps(data))
        return str(path)

    def test_invalid_entries_are_counted(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = self.write(tmp, "d.json", {"schemaVersion": "1.2", "deployments": [
                {"id": "a", "deployedAt": "2026-11-01T00:00:00Z", "status": "success"},
                {"id": "a", "deployedAt": "2026-11-02T00:00:00Z", "status": "success"},
                {"id": "b", "deployedAt": "not a time", "status": "success"},
                {"id": "c", "deployedAt": "2026-11-02T00:00:00Z", "status": "rolled-back"},
                {"deployedAt": "2026-11-02T00:00:00Z", "status": "success"}, 7]})
            entries, invalid = delivery.load_deployments(path)
        self.assertEqual(([e["id"] for e in entries], invalid), (["a"], 5))

    def test_schema_and_shape_errors(self):
        with tempfile.TemporaryDirectory() as tmp:
            for data in ({"schemaVersion": "2.0", "deployments": []}, {"schemaVersion": "1.0"}, "[]", "{"):
                with self.assertRaises(delivery.DeliveryError):
                    delivery.load_deployments(self.write(tmp, "d.json", data))

    def test_paths_are_confined_to_the_root(self):
        with tempfile.TemporaryDirectory() as tmp:
            for bad in ("../x.json", "/etc/passwd", "a/../../x", "a b.json", "", "a//b.json", "./x.json"):
                with self.assertRaises(delivery.DeliveryError, msg=bad):
                    delivery.safe_event_file(tmp, bad)
            with self.assertRaises(delivery.DeliveryError):
                delivery.safe_event_file(None, "x.json")
            os.symlink("/etc", os.path.join(tmp, "link"))
            with self.assertRaises(delivery.DeliveryError):
                delivery.safe_event_file(tmp, "link/passwd")
            self.assertTrue(delivery.safe_event_file(tmp, "events/d.json").endswith("events/d.json"))

    def test_a_symlinked_events_file_is_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            target = self.write(tmp, "real.json", {"schemaVersion": "1.0", "deployments": []})
            os.symlink(target, os.path.join(tmp, "d.json"))
            with self.assertRaises(delivery.DeliveryError):
                delivery.load_deployments(os.path.join(tmp, "d.json"))


class FakeGh:
    """Serves the pull request, single pull request and review endpoints like gh api would."""

    def __init__(self, pulls, singles=None, reviews=None, fail=()):
        self.pulls, self.singles, self.reviews, self.fail = pulls, singles or {}, reviews or {}, set(fail)
        self.calls = []

    def __call__(self, args):
        path = args[-1]
        self.calls.append(path)
        if any(path.startswith(prefix) for prefix in self.fail):
            raise fetch_artifacts.FetchError("HTTP 500")
        if "/pulls?" in path:
            page = int(re.search(r"[&?]page=(\d+)", path).group(1))
            size = delivery.PAGE_SIZE
            return json.dumps(self.pulls[(page - 1) * size:page * size]).encode()
        review = re.search(r"/pulls/(\d+)/reviews", path)
        if review:
            page = int(re.search(r"[&?]page=(\d+)", path).group(1))
            items = self.reviews.get(int(review.group(1)), [])
            return json.dumps(items[(page - 1) * delivery.PAGE_SIZE:page * delivery.PAGE_SIZE]).encode()
        single = re.search(r"/pulls/(\d+)$", path)
        if single:
            return json.dumps(self.singles[int(single.group(1))]).encode()
        raise AssertionError(path)


def listed(number, closed, created="2026-11-10T09:00:00Z", merged=None, login="ada", utype="User", labels=(),
           updated=None, ref="feature/x"):
    return {"number": number, "created_at": created, "closed_at": closed, "merged_at": merged,
            "updated_at": updated or closed, "draft": False, "user": {"login": login, "type": utype},
            "labels": [{"name": n} for n in labels], "head": {"ref": ref, "repo": {"id": 42}}}


def review(login, state, at, utype="User"):
    return {"user": {"login": login, "type": utype}, "state": state, "submitted_at": at}


class PullRequestFetchTests(unittest.TestCase):
    now = when(NOW)

    def fetch(self, gh, **kwargs):
        logs = []
        doc = delivery.fetch_pull_requests("acme-co/acme-orders-web", 28, self.now, gh, logs.append, **kwargs)
        return doc, logs

    def test_reads_size_and_first_review_with_rest_only(self):
        gh = FakeGh(
            [listed(7, "2026-11-12T09:00:00Z", merged="2026-11-12T09:00:00Z")],
            singles={7: {"additions": 30, "deletions": 5, "changed_files": 2}},
            reviews={7: [review("ada", "COMMENTED", "2026-11-10T09:30:00Z"),
                         review("build-bot", "APPROVED", "2026-11-10T10:00:00Z", utype="Bot"),
                         review("lin", "PENDING", "2026-11-10T10:30:00Z"),
                         review("lin", "COMMENTED", "2026-11-10T13:00:00Z"),
                         review("sam", "APPROVED", "2026-11-11T09:00:00Z"),
                         review("kim", "APPROVED", "2026-11-13T09:00:00Z")]})
        doc, logs = self.fetch(gh)
        record = doc["pullRequests"][0]
        self.assertEqual((record["additions"], record["deletions"], record["changedFiles"]), (30, 5, 2))
        self.assertEqual(record["firstReviewAt"], "2026-11-10T13:00:00Z")
        self.assertTrue(record["reviewsChecked"])
        self.assertEqual((record["headRepositoryId"], record["headRef"], record["mergedAt"]),
                         ("42", "feature/x", "2026-11-12T09:00:00Z"))
        self.assertEqual(logs, [])
        self.assertTrue(all("graphql" not in c for c in gh.calls))
        self.assertTrue(all(c.startswith("repos/acme-co/acme-orders-web/") for c in gh.calls))
        self.assertNotIn("login", json.dumps(doc))

    def test_a_review_after_the_pull_request_closed_is_not_a_first_review(self):
        gh = FakeGh([listed(7, "2026-11-12T09:00:00Z")], singles={7: {"additions": 1, "deletions": 1, "changed_files": 1}},
                    reviews={7: [review("kim", "APPROVED", "2026-11-13T09:00:00Z")]})
        doc, _ = self.fetch(gh)
        self.assertIsNone(doc["pullRequests"][0]["firstReviewAt"])
        self.assertTrue(doc["pullRequests"][0]["reviewsChecked"])

    def test_bots_and_report_pull_requests_are_listed_without_detail_calls(self):
        gh = FakeGh([listed(1, "2026-11-12T09:00:00Z", utype="Bot"),
                     listed(2, "2026-11-12T10:00:00Z", labels=["eip-trend-report"])])
        doc, _ = self.fetch(gh)
        self.assertEqual(len(doc["pullRequests"]), 2)
        self.assertEqual([c for c in gh.calls if "/pulls?" not in c], [])

    def test_listing_stops_at_the_window_and_skips_pull_requests_closed_outside_it(self):
        gh = FakeGh([listed(3, "2026-11-20T09:00:00Z"), listed(2, "2026-10-01T09:00:00Z", updated="2026-11-18T09:00:00Z"),
                     listed(1, "2026-10-01T09:00:00Z", updated="2026-10-01T09:00:00Z")],
                    singles={3: {"additions": 1, "deletions": 0, "changed_files": 1}})
        doc, logs = self.fetch(gh)
        self.assertEqual([r["number"] for r in doc["pullRequests"]], [3])
        self.assertFalse(doc["listTruncated"])
        self.assertEqual(logs, [])

    def test_page_cap_is_a_warning(self):
        pulls = [listed(n, "2026-11-20T09:00:00Z") for n in range(1, 6)]
        pulls = (pulls * 40)[:200]
        gh = FakeGh([dict(p, user={"login": "x", "type": "Bot"}) for p in pulls])
        doc, logs = self.fetch(gh, max_pages=2)
        self.assertTrue(doc["listTruncated"])
        self.assertTrue(any("stopped at 200" in line for line in logs))

    def test_detail_limit_keeps_the_newest(self):
        pulls = [listed(n, "2026-11-{:02d}T09:00:00Z".format(n + 10)) for n in (3, 2, 1)]
        singles = {n: {"additions": n, "deletions": 0, "changed_files": 1} for n in (1, 2, 3)}
        doc, logs = self.fetch(FakeGh(pulls, singles), max_detail=2)
        by_number = {r["number"]: r for r in doc["pullRequests"]}
        self.assertTrue(by_number[3]["reviewsChecked"] and by_number[2]["reviewsChecked"])
        self.assertFalse(by_number[1]["reviewsChecked"])
        self.assertIsNone(by_number[1]["additions"])
        self.assertTrue(any("newest 2 of 3" in line for line in logs))

    def test_failed_detail_is_a_warning_and_stops_after_repeated_failures(self):
        pulls = [listed(n, "2026-11-{:02d}T09:00:00Z".format(n + 10)) for n in (6, 5, 4, 3, 2, 1)]
        gh = FakeGh(pulls, fail=("repos/acme-co/acme-orders-web/pulls/",))
        doc, logs = self.fetch(gh)
        self.assertEqual(len(doc["pullRequests"]), 6)
        self.assertTrue(all(not r["reviewsChecked"] for r in doc["pullRequests"]))
        self.assertEqual(sum(1 for line in logs if "could not be read" in line), 1)
        self.assertEqual(len([c for c in gh.calls if "/pulls?" not in c]), delivery.MAX_DETAIL_FAILURES)
        stopped = [line for line in logs if "Reading stopped" in line]
        self.assertEqual(len(stopped), 1)
        self.assertIn("remaining 3 pull requests", stopped[0])

    def test_list_failure_is_an_error_and_arguments_are_checked(self):
        with self.assertRaises(fetch_artifacts.FetchError):
            self.fetch(FakeGh([], fail=("repos/",)))
        for repo, days in (("bad", 28), ("acme-co/acme-orders-web", 0), ("acme-co/acme-orders-web", 91)):
            with self.assertRaises(delivery.DeliveryError):
                delivery.fetch_pull_requests(repo, days, self.now, FakeGh([]))

    def test_fetched_document_feeds_the_build(self):
        gh = FakeGh([listed(7, "2026-11-12T09:00:00Z", merged="2026-11-12T09:00:00Z")],
                    singles={7: {"additions": 30, "deletions": 5, "changed_files": 2}},
                    reviews={7: [review("lin", "APPROVED", "2026-11-10T13:00:00Z")]})
        doc, _ = self.fetch(gh)
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp, "prs.json")
            path.write_text(json.dumps(doc))
            report = build_report(prs_path=path, runs=tmp)
        self.assertEqual(report["leadTimeHours"]["median"], 48.0)
        self.assertEqual(report["firstReviewHours"]["median"], 4.0)
        self.assertEqual(report["size"]["lines"]["median"], 35.0)


class RenderTests(unittest.TestCase):
    EVIL = "x`<img src=a onerror=alert(1)>|@octocat #1 [l](http://e)\n# h"

    def render(self):
        report = build_report(deployments="deployments.json", incidents="incidents.json")
        report["deliveryEvents"]["environment"] = self.EVIL
        return (render_delivery.render_markdown(report, "Delivery metrics", self.EVIL),
                render_delivery.render_html_page(report, "Delivery metrics", self.EVIL))

    def test_markdown_only_shows_untrusted_text_inside_code_spans(self):
        text, _ = self.render()
        outside = re.sub(r"`[^`\n]*`", "", text)
        for fragment in ("<img", "onerror", "@octocat", "[l](", "http://e"):
            self.assertIn(fragment, text)
            self.assertNotIn(fragment, outside)
        self.assertNotIn("\n# h", text)

    def test_markdown_title_is_escaped_and_on_one_line(self):
        report = build_report()
        text = render_delivery.render_markdown(report, "Flow\n## Injected `x` [l](http://e) <b>@octocat</b>")
        first = text.split("\n")[0]
        self.assertTrue(first.startswith("# Flow "))
        for raw in ("[l](", "<b>", "`x`", " @octocat"):
            self.assertNotIn(raw, first)
        self.assertNotIn("\n## Injected", text)
        self.assertEqual(render_delivery.heading("\n"), "Delivery metrics")

    def test_html_escapes_untrusted_text_and_has_no_active_content(self):
        _, page = self.render()
        self.assertNotIn("<img", page)
        self.assertIn("&lt;img", page)
        self.assertNotIn("<script", page)
        self.assertNotIn("style=", page)
        self.assertNotRegex(page, r"(?i)(src|href)=\"https?:")
        self.assertIn("Content-Security-Policy", page)

    def test_both_outputs_state_the_dora_coverage(self):
        report = build_report()
        text, page = render_delivery.render_markdown(report), render_delivery.render_html_page(report)
        for output in (text, page):
            for name in ("Deployment frequency", "Lead time for changes", "Change failure rate",
                         "Failed deployment recovery time"):
                self.assertIn(name, output)
            self.assertIn("Not covered", output)
            self.assertIn("Proxy only", output)

    def test_markdown_tables_keep_their_cell_count(self):
        text, _ = self.render()
        block = []
        for line in text.splitlines() + [""]:
            if line.startswith("|"):
                block.append(len(re.findall(r"(?<!\\)\|", line)))
            else:
                self.assertEqual(len(set(block)), 1 if block else 0, block)
                block = []


class SampleAndCliTests(unittest.TestCase):
    def build(self, out):
        return subprocess.run(
            [sys.executable, "-I", str(TREND / "delivery.py"), "build", "--runs", str(RUNS), "--prs",
             str(DELIVERY / "pull-requests.json"), "--out", out, *SAMPLE_ARGS], capture_output=True, text=True, check=False)

    def test_committed_sample_matches_a_fresh_build(self):
        regenerate = ("python3 -I reporting/trend/delivery.py build --runs reporting/tests/fixtures/trend-runs "
                      "--prs reporting/tests/fixtures/delivery/pull-requests.json --out docs/samples --days 42 "
                      "--now {} --repository acme-co/acme-orders-web --deployments deployments.json "
                      "--incidents incidents.json --events-root reporting/tests/fixtures/delivery".format(NOW))
        with tempfile.TemporaryDirectory() as first, tempfile.TemporaryDirectory() as second:
            done = self.build(first)
            self.assertEqual(done.returncode, 0, done.stderr)
            self.assertEqual(self.build(second).returncode, 0)
            for name in ("delivery-metrics.md", "delivery-metrics.html", "delivery.json"):
                fresh = pathlib.Path(first, name).read_bytes()
                self.assertEqual(fresh, pathlib.Path(second, name).read_bytes(), name + " is not deterministic")
                self.assertEqual(fresh, (SAMPLES / name).read_bytes(),
                                 "docs/samples/{} is out of date; regenerate with: {}".format(name, regenerate))

    def test_json_schema_version_and_keys(self):
        data = json.loads((SAMPLES / "delivery.json").read_text())
        self.assertEqual(data["schemaVersion"], delivery.SCHEMA_VERSION)
        for key in ("leadTimeHours", "firstReviewHours", "size", "mergeRate", "gate", "suppression",
                    "findingsPerPullRequest", "weeks", "deliveryEvents", "dora"):
            self.assertIn(key, data)

    def test_sample_holds_no_real_names(self):
        text = "".join(p.read_text(encoding="utf-8") for p in SAMPLES.glob("delivery*"))
        self.assertIn("acme-co/acme-orders-web", text)
        self.assertNotRegex(text, r"@(?!media)[A-Za-z]")

    def test_cli_rejects_bad_arguments(self):
        base = [sys.executable, "-I", str(TREND / "delivery.py"), "build", "--runs", str(RUNS), "--prs",
                str(DELIVERY / "pull-requests.json"), "--out", tempfile.gettempdir()]
        for extra in (["--now", "yesterday"], ["--days", "0"], ["--deployments", "../x.json", "--events-root", str(DELIVERY)],
                      ["--deployments", "deployments.json"]):
            done = subprocess.run(base + extra, capture_output=True, text=True)
            self.assertNotEqual(done.returncode, 0, extra)


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.text = WORKFLOW.read_text(encoding="utf-8")
        cls.data = yaml.safe_load(cls.text)

    def test_permissions_are_the_three_reads_and_no_write(self):
        self.assertEqual(self.data["permissions"], {"contents": "read"})
        self.assertEqual(list(self.data["jobs"]), ["report"])
        self.assertEqual(self.data["jobs"]["report"]["permissions"],
                         {"contents": "read", "actions": "read", "pull-requests": "read"})
        self.assertNotRegex(self.text, r"(?m)^\s+[a-z-]+: write\s*$")

    def test_trend_workflow_stays_free_of_pull_request_access(self):
        trend = TREND_WORKFLOW.read_text(encoding="utf-8")
        self.assertNotIn("pull-requests", trend)
        self.assertEqual(yaml.safe_load(trend)["jobs"]["report"]["permissions"], {"contents": "read", "actions": "read"})

    def test_inputs_and_outputs(self):
        call = self.data[True]["workflow_call"]
        self.assertEqual(list(call["inputs"]), ["days", "artifact-prefix", "eip-ref", "deployments-path",
                                                "incidents-path", "deployment-environment"])
        self.assertEqual(list(call["outputs"]), ["pull-requests-analysed"])
        self.assertEqual(list(self.data[True]), ["workflow_call", "workflow_dispatch"])

    def test_third_party_actions_are_pinned_by_full_sha(self):
        uses = re.findall(r"^\s*(?:-\s*)?uses:\s*(\S+)", self.text, re.M)
        self.assertTrue(uses)
        for item in uses:
            self.assertRegex(item, r"^[\w./-]+@[0-9a-f]{40}$")

    def test_scripts_run_isolated_and_inputs_reach_them_through_env(self):
        self.assertIn("python3 -I .eip-repo/reporting/trend/delivery.py fetch-prs", self.text)
        self.assertIn("python3 -I .eip-repo/reporting/trend/delivery.py build", self.text)
        self.assertNotRegex(self.text, r"run:[^\n]*\$\{\{\s*inputs\.")
        for block in re.findall(r"run: \|\n((?:          .*\n)+)", self.text):
            self.assertNotIn("${{", block)
        env = self.data["jobs"]["report"]["env"]
        for name in ("EIP_DAYS", "EIP_PREFIX", "EIP_DEPLOYMENTS", "EIP_INCIDENTS", "EIP_ENVIRONMENT"):
            self.assertIn(name, env)

    def test_event_files_are_checked_out_only_when_supplied_without_credentials(self):
        step = next(s for s in self.data["jobs"]["report"]["steps"] if s["name"] == "Checkout event files")
        self.assertIn("inputs.deployments-path", step["if"])
        self.assertIs(step["with"]["persist-credentials"], False)
        self.assertIn("sparse-checkout", step["with"])

    def test_event_files_come_from_the_default_branch(self):
        step = next(s for s in self.data["jobs"]["report"]["steps"] if s["name"] == "Checkout event files")
        self.assertEqual(step["with"]["ref"], "${{ github.event.repository.default_branch }}")
        self.assertNotIn("repository", step["with"])

    def test_event_paths_are_validated_before_any_checkout(self):
        steps = self.data["jobs"]["report"]["steps"]
        names = [s["name"] for s in steps]
        self.assertEqual(names[0], "Validate event paths")
        self.assertLess(names.index("Validate event paths"), names.index("Checkout event files"))
        script = steps[0]["run"]
        self.assertNotIn("${{", script)

        def run(deployments, incidents=""):
            env = dict(os.environ, EIP_DEPLOYMENTS=deployments, EIP_INCIDENTS=incidents)
            return subprocess.run(["bash", "-c", script], env=env, capture_output=True, text=True).returncode

        for good in ("", "events/deployments.json", "a.b/c_d-e/f.json"):
            self.assertEqual(run(good), 0, good)
        self.assertEqual(run("", "ops/incidents.json"), 0)
        for bad in ("*", "events/*.json", "../x.json", "a/../b.json", "/etc/x", "a//b", "a/", "./x.json", "a/./b",
                    "a b.json", "x.json\n*", "a" * 201, "$(id)", "x;y"):
            self.assertEqual(run(bad), 1, repr(bad))
            self.assertEqual(run("ok.json", bad), 1, repr(bad))


if __name__ == "__main__":
    unittest.main()
