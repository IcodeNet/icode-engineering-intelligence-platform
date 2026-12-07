"""Tests for the quality and stability section of the weekly repo health report (reporting/repo-health/delivery_flow.py).

The recorded REST replies are in reporting/tests/fixtures/repo-health-flow/api.json (the invented repository
acme-co/acme-orders-web): every completed workflow run of the five weeks, the list of `eip-run-summary` artefacts and
the zipped run-summary.json of each, written as {"__zip__": {member: JSON}}.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import copy
import importlib.util
import io
import json
import pathlib
import stat
import unittest
import zipfile

HERE = pathlib.Path(__file__).resolve().parent


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


base = load("test_delivery_flow_for_quality", HERE / "test_delivery_flow.py")
flow, API, REPO, FakeGh, snapshot, week = base.flow, base.API, base.REPO, base.FakeGh, base.snapshot, base.week
BRANCH_RUNS = "repos/{}/actions/runs?branch=main&event=push&status=completed&created=%3E%3D2026-10-19&per_page=100&page=1".format(REPO)
RUNS = "repos/{}/actions/runs?event=pull_request&status=completed&created=%3E%3D2026-10-19&per_page=100&page=1".format(REPO)
ARTEFACTS = "repos/{}/actions/artifacts?name=eip-run-summary&per_page=100&page=1".format(REPO)


def zip_path(artefact_id):
    return "repos/{}/actions/artifacts/{}/zip".format(REPO, artefact_id)


def api_with(**changes):
    api = copy.deepcopy(API)
    for path, value in changes.items():
        if value is None:
            api.pop(path, None)
        else:
            api[path] = value
    return api


def quality(api=None, **kwargs):
    snap, gh = snapshot(gh=FakeGh(api) if api is not None else None, **kwargs)
    return week(snap), snap, gh


class CiPassRateTests(unittest.TestCase):
    def test_first_attempt_passes_out_of_passed_or_failed_runs(self):
        doc, _, _ = quality()
        ci = doc["quality"]["ci"]
        # Default branch this week: 9001 and 8001 passed first time, 9004 passed on attempt 2, 9002 failed.
        self.assertEqual((ci["defaultBranch"]["thisWeek"], ci["defaultBranch"]["passedFirstTime"], ci["defaultBranch"]["runs"]), (50, 2, 4))
        # Pull requests: the cancelled run 7300 is left out; 7041 needed a re-run and 7146 failed.
        self.assertEqual((ci["pullRequests"]["thisWeek"], ci["pullRequests"]["passedFirstTime"], ci["pullRequests"]["runs"]), (78, 7, 9))
        self.assertEqual((ci["all"]["thisWeek"], ci["all"]["runs"]), (69, 13))
        self.assertEqual((ci["defaultBranch"]["average"], ci["defaultBranch"]["direction"], ci["defaultBranch"]["better"]), (88, "down", False))
        self.assertEqual(ci["defaultBranch"]["averageWeeks"], 4)
        self.assertEqual([r["url"].rsplit("/", 1)[1] for r in ci["failedThisWeek"]], ["9002", "7146"])
        self.assertEqual(ci["failedThisWeek"][1]["pullRequest"], {"number": 46, "url": "https://github.com/acme-co/acme-orders-web/pull/46"})

    def test_cancelled_runs_other_events_and_runs_before_the_window_are_left_out(self):
        branch = copy.deepcopy(API[BRANCH_RUNS])
        branch["workflow_runs"] += [dict(branch["workflow_runs"][0], id=7301, event="schedule"),
                                    dict(branch["workflow_runs"][0], id=7302, head_branch="feature/search")]
        _, snap, _ = quality(api_with(**{BRANCH_RUNS: branch}))
        ids = {r["runId"] for r in snap["quality"]["runs"]}
        for left_out in (7300, 7301, 7302, 7001):  # cancelled, schedule, push to a feature branch, before the window
            self.assertNotIn(left_out, ids)
        self.assertIn(9002, ids)

    def test_the_snapshot_keeps_no_login_branch_name_or_commit_message(self):
        _, snap, _ = quality()
        self.assertEqual(set(snap["quality"]["runs"][0]), {"runId", "workflow", "where", "conclusion", "attempt", "createdAt", "pullRequest"})
        text = json.dumps(snap["quality"])
        for words in ("dev-one", "Ping", "totals", "dependabot/", "address"):
            self.assertNotIn(words, text)

    def test_the_rules_take_points_once_by_the_pass_rate(self):
        doc, _, _ = quality()
        self.assertIn(("ci-unreliable", 10, 69), [(d["rule"], d["points"], d["count"]) for d in doc["scores"]["delivery"]["deductions"]])
        runs = copy.deepcopy(API[RUNS])
        for run in runs["workflow_runs"]:
            if run["created_at"] > "2026-11-19" and run["conclusion"] == "success" and run["id"] in (7045, 7046, 7047, 7048):
                run["conclusion"] = "failure"
        doc, _, _ = quality(api_with(**{RUNS: runs}))
        rules = {d["rule"]: d for d in doc["scores"]["delivery"]["deductions"]}
        self.assertEqual(doc["quality"]["ci"]["all"]["thisWeek"], 38)
        self.assertEqual(rules["ci-very-unreliable"]["points"], 20)
        self.assertNotIn("ci-unreliable", rules)

    def test_fewer_than_five_runs_take_no_points(self):
        branch = {"workflow_runs": [r for r in API[BRANCH_RUNS]["workflow_runs"] if r["id"] in (9002, 9001)]}
        runs = {"workflow_runs": [r for r in API[RUNS]["workflow_runs"] if r["id"] == 7146]}
        doc, _, _ = quality(api_with(**{RUNS: runs, BRANCH_RUNS: branch}))
        self.assertEqual(doc["quality"]["ci"]["all"]["runs"], 3)
        rules = [d["rule"] for d in doc["scores"]["delivery"]["deductions"]]
        self.assertFalse({"ci-unreliable", "ci-very-unreliable"} & set(rules))

    def test_an_unreadable_run_list_is_reported_not_guessed(self):
        doc, snap, _ = quality(api_with(**{RUNS: None}))
        self.assertIn("runs-list-unreadable", snap["incomplete"])
        self.assertIsNone(doc["quality"]["ci"])
        self.assertIsNone(doc["quality"]["rerunPassed"])
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("| CI passed first time | not available |", body)
        self.assertIn("the list of workflow runs could not be read", body)

    def test_a_run_list_at_its_page_limit_gives_shares_from_the_newest_runs(self):
        # Ten full pages of pull request runs, from 12 to 21 November: the list stops at its page limit.
        template = API[RUNS]["workflow_runs"][1]
        pages = {}
        for n in range(1, 11):
            pages[RUNS.replace("&page=1", "&page={}".format(n))] = {"workflow_runs": [
                dict(template, id=20000 + n * 100 + i, created_at="2026-11-{}T12:00:00Z".format(21 - (n - 1)), run_attempt=1 + (i == 0))
                for i in range(100)]}
        doc, snap, gh = quality(api_with(**pages))
        self.assertIn("runs-list-truncated", snap["incomplete"])
        self.assertEqual(sum(1 for p in gh.paths if "event=pull_request&status=completed" in p), 10)
        self.assertEqual(snap["quality"]["runsReadFrom"], {"default-branch": None, "pull-request": "2026-11-12T12:00:00Z"})
        ci = doc["quality"]["ci"]
        self.assertFalse(ci["partial"], "this week is read in full")
        self.assertEqual(ci["readFrom"], {"defaultBranch": None, "pullRequests": "2026-11-12T12:00:00Z"})
        # This week (from 16 November 06:17): pages 1 to 5 (21 to 17 November), and page 6 (16 November 12:00).
        self.assertEqual((ci["pullRequests"]["runs"], ci["pullRequests"]["thisWeek"]), (600, 99))
        # The week before is only partly read: its share is measured on the runs read; its re-run count is left out.
        self.assertEqual(ci["pullRequests"]["averageWeeks"], 1)
        rerun = doc["quality"]["rerunPassed"]
        self.assertFalse(rerun["partial"])
        # One re-run per page of this week, and 9004 on the default branch.
        self.assertEqual((rerun["count"]["thisWeek"], rerun["count"]["averageWeeks"]), (7, 0))
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("**Only the newest runs were read** (pull requests from 2026-11-12 12:00 UTC)", body)
        self.assertNotIn("at least the numbers shown", body)
        # When even this week is only partly read, its counts are lower bounds.
        for n in range(1, 11):
            for run in pages[RUNS.replace("&page=1", "&page={}".format(n))]["workflow_runs"]:
                run["created_at"] = "2026-11-21T{:02d}:00:00Z".format(23 - n)
        doc, snap, _ = quality(api_with(**pages))
        self.assertTrue(doc["quality"]["ci"]["partial"])
        self.assertTrue(doc["quality"]["rerunPassed"]["partial"])
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("this week's counts of failed runs and of runs that passed only on a re-run are at least the numbers shown", body)

    def test_runs_are_counted_once_when_they_move_between_pages(self):
        page = {"workflow_runs": [dict(API[RUNS]["workflow_runs"][1], id=40000 + i) for i in range(100)]}
        doc, snap, _ = quality(api_with(**{RUNS: page, RUNS.replace("&page=1", "&page=2"): {"workflow_runs": page["workflow_runs"][:10]}}))
        self.assertEqual(doc["quality"]["ci"]["pullRequests"]["runs"], 100)


class RerunTests(unittest.TestCase):
    def test_runs_that_passed_only_on_a_re_run(self):
        doc, _, _ = quality()
        rerun = doc["quality"]["rerunPassed"]
        self.assertEqual((rerun["count"]["thisWeek"], rerun["thisWeekCount"]), (2, 2))
        self.assertEqual([(r["url"].rsplit("/", 1)[1], r["attempt"], r["where"]) for r in rerun["thisWeek"]],
                         [("7041", 2, "pull-request"), ("9004", 2, "default-branch")])
        self.assertEqual(rerun["byWorkflow"], [{"workflow": "CI", "count": 2}])
        # One run in the four earlier weeks (7133, attempt 3): an average of 0.25 a week.
        self.assertEqual((rerun["count"]["average"], rerun["count"]["better"]), (0.2, False))
        rules = {d["rule"]: d for d in doc["scores"]["delivery"]["deductions"]}
        self.assertEqual((rules["flaky-run"]["points"], rules["flaky-run"]["count"]), (4, 2))

    def test_the_re_run_rule_is_capped(self):
        runs = copy.deepcopy(API[RUNS])
        extra = [dict(runs["workflow_runs"][4], id=30000 + i, run_attempt=2) for i in range(8)]
        runs["workflow_runs"] = extra + runs["workflow_runs"]
        doc, _, _ = quality(api_with(**{RUNS: runs}))
        rules = {d["rule"]: d for d in doc["scores"]["delivery"]["deductions"]}
        self.assertEqual((rules["flaky-run"]["count"], rules["flaky-run"]["points"]), (10, 10))


class RevertTests(unittest.TestCase):
    def test_merged_pull_requests_titled_revert(self):
        doc, _, _ = quality()
        reverts = doc["quality"]["reverts"]
        self.assertEqual((reverts["count"]["thisWeek"], reverts["count"]["average"], reverts["thisWeekCount"]), (1, 0, 1))
        self.assertEqual(reverts["thisWeek"], [{"number": 38, "title": 'Revert "Cache product images"',
                                                "url": "https://github.com/acme-co/acme-orders-web/pull/38"}])
        self.assertIn(("reverted", 5), [(d["rule"], d["points"]) for d in doc["scores"]["delivery"]["deductions"]])

    def test_only_a_title_that_starts_with_the_word_revert_counts(self):
        for title, counted in (('Revert "Add search"', True), ("revert: undo the cache", True), ("Reverting the cache", False),
                               ("Fix the revert button", False)):
            with self.subTest(title=title):
                self.assertEqual(bool(flow.REVERT_TITLE.match(title)), counted)


class FindingsTests(unittest.TestCase):
    def test_new_and_fixed_from_the_review_result_of_each_merged_pull_request(self):
        doc, snap, gh = quality()
        findings = doc["quality"]["findings"]
        self.assertTrue(findings["available"])
        self.assertEqual((findings["new"]["thisWeek"], findings["fixed"]["thisWeek"]), (4, 3))
        # Week 2 (#34: 1 new, 1 fixed) and week 3 (#30: 2 new, 0 fixed); week 1 has only a fork's result, week 4 none.
        self.assertEqual((findings["new"]["average"], findings["new"]["averageWeeks"]), (1.5, 2))
        self.assertEqual(findings["coverage"], {"merged": 3, "withResults": 2, "noBaseline": 1})
        self.assertEqual([(f["number"], f["new"], f["fixed"]) for f in findings["thisWeek"]], [(41, 4, 1), (40, 0, 2)])
        self.assertIn(("findings-growing", 5), [(d["rule"], d["points"]) for d in doc["scores"]["delivery"]["deductions"]])
        self.assertEqual(doc["settings"]["reviewArtifact"], "eip-run-summary")
        self.assertEqual({r["number"]: r["status"] for r in snap["quality"]["reviewResults"]},
                         {41: "read", 40: "read", 38: "no-baseline", 35: "fork", 34: "read", 30: "read"})

    def test_only_the_newest_trusted_unexpired_artefact_in_the_window_is_downloaded(self):
        _, _, gh = quality()
        downloads = sorted(p for p in gh.paths if p.endswith("/zip"))
        self.assertEqual(downloads, sorted(zip_path(i) for i in (6041, 6140, 6238, 6334, 6330)))
        for refused in (6040, 6039, 6335, 6001, 6100):  # older, expired, from a fork, before the window, no merged pull request
            self.assertNotIn(zip_path(refused), gh.paths)

    def test_no_review_results_says_not_available_plainly(self):
        doc, _, _ = quality(api_with(**{ARTEFACTS: {"artifacts": []}}))
        findings = doc["quality"]["findings"]
        self.assertFalse(findings["available"])
        self.assertIn("no EIP review result was found", findings["reason"])
        self.assertIn("`eip-run-summary` artefact", findings["reason"])
        self.assertIsNone(findings["new"]["thisWeek"])
        self.assertNotIn("findings-growing", [d["rule"] for d in doc["scores"]["delivery"]["deductions"]])
        body, _ = base.report_module.flow_report(base.hygiene(), quality(api_with(**{ARTEFACTS: {"artifacts": []}}))[1], flow.options_from())
        self.assertIn("| New EIP findings | not available |", body)
        self.assertIn("**EIP findings:** not available: no EIP review result was found", body)

    def test_results_without_a_baseline_cannot_tell_new_from_fixed(self):
        api = api_with()
        for artefact_id in (6041, 6140, 6334, 6330):
            api[zip_path(artefact_id)] = api[zip_path(6238)]
        findings = quality(api)[0]["quality"]["findings"]
        self.assertFalse(findings["available"])
        self.assertIn("none was compared with a baseline", findings["reason"])
        self.assertIn("`publish-baseline` and `use-baseline`", findings["reason"])

    def test_an_unreadable_artefact_list_is_reported(self):
        doc, snap, _ = quality(api_with(**{ARTEFACTS: None}))
        self.assertIn("findings-list-unreadable", snap["incomplete"])
        self.assertEqual(doc["quality"]["findings"]["reason"], "the list of EIP review results could not be read")

    def test_another_review_prefix_reads_its_artefact(self):
        api = api_with(**{ARTEFACTS: None})
        renamed = copy.deepcopy(API[ARTEFACTS])
        for item in renamed["artifacts"]:
            item["name"] = "acme-review-run-summary"
        api[ARTEFACTS.replace("eip-run-summary", "acme-review-run-summary")] = renamed
        doc, _, _ = quality(api, review_prefix="acme-review")
        self.assertEqual(doc["quality"]["findings"]["new"]["thisWeek"], 4)
        self.assertEqual(doc["settings"]["reviewArtifact"], "acme-review-run-summary")
        _, _, gh = quality(review_prefix="../../evil")
        self.assertIn(ARTEFACTS, gh.paths, "an invalid prefix falls back to the default")

    def test_unsafe_or_malformed_archives_are_refused(self):
        def archive(members, link=False):
            buffer = io.BytesIO()
            with zipfile.ZipFile(buffer, "w") as handle:
                for name, content in members.items():
                    info = zipfile.ZipInfo(name)
                    if link:
                        info.external_attr = (stat.S_IFLNK | 0o777) << 16
                    handle.writestr(info, content)
            return buffer.getvalue()
        good = json.dumps({"SchemaVersion": "1.8", "Baseline": {"Provided": True, "NewFindings": 9, "ResolvedCount": 0}})
        cases = {
            "not a zip": b"{}",
            "two members": archive({"run-summary.json": good, "extra.txt": "x"}),
            "wrong name": archive({"findings.json": good}),
            "a link": archive({"run-summary.json": good}, link=True),
            "version 2": archive({"run-summary.json": good.replace("1.8", "2.0")}),
            "not JSON": archive({"run-summary.json": "not json"}),
            "a negative count": archive({"run-summary.json": good.replace("9", "-9")}),
        }
        for name, raw in cases.items():
            with self.subTest(case=name):
                gh = FakeGh()
                original = gh.__call__

                def answer(args, raw=raw, original=original):
                    return raw if args[-1] == zip_path(6041) else original(args)
                snap = flow.collect(REPO, flow.parse_time(base.NOW), gh=answer, log=lambda _m: None)
                self.assertEqual({r["number"]: r["status"] for r in snap["quality"]["reviewResults"]}[41], "unreadable")
                self.assertIn("findings-unreadable", snap["incomplete"])
                findings = week(snap)["quality"]["findings"]
                # This week's numbers are not complete, so they are not shown; the earlier weeks still are.
                self.assertIsNone(findings["new"]["thisWeek"])
                self.assertEqual(findings["new"]["averageWeeks"], 2)

    def test_an_oversized_artefact_is_not_downloaded(self):
        listing = copy.deepcopy(API[ARTEFACTS])
        listing["artifacts"][0]["size_in_bytes"] = flow.ARCHIVE_CAP + 1
        _, snap, gh = quality(api_with(**{ARTEFACTS: listing}))
        self.assertNotIn(zip_path(6041), gh.paths)
        self.assertEqual({r["number"]: r["status"] for r in snap["quality"]["reviewResults"]}[41], "unreadable")

    def test_review_results_are_kept_back_from_the_budget_and_reported_when_it_runs_out(self):
        _, snap, gh = quality(budget=12)
        self.assertEqual(snap["apiCalls"], 12)
        self.assertEqual(sum(1 for p in gh.paths if p.endswith("/zip")), 5, "the calls for the review results are kept back")
        self.assertIn("budget", snap["incomplete"])
        doc, snap, gh = quality(budget=8)
        self.assertLessEqual(snap["apiCalls"], 8)
        self.assertIn("findings-budget", snap["incomplete"])
        self.assertIn("findings-budget", doc["limits"]["incomplete"])
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("the budget of API calls ran out before every EIP review result was read", body)


class RenderAndSchemaTests(unittest.TestCase):
    def test_the_section_links_runs_and_pull_requests_and_says_what_it_took_off(self):
        body, _ = base.report_module.flow_report(base.hygiene(), snapshot()[0], flow.options_from())
        section = body.split("## Quality and stability")[1].split("## How the scores are worked out")[0]
        self.assertIn("| CI passed first time: default branch | 50% (2 of 4 runs) | 88% | ↓ down (worse) |", section)
        self.assertIn("| Runs that passed only on a re-run | 2 | 0.2 | ↑ up (worse) |", section)
        self.assertIn("| [open the run](https://github.com/acme-co/acme-orders-web/actions/runs/7041) | attempt 2 | pull request "
                      "[#41](https://github.com/acme-co/acme-orders-web/pull/41) |", section)
        self.assertIn("This section took 24 points off Delivery health", section)
        self.assertIn("| [#41](https://github.com/acme-co/acme-orders-web/pull/41) \"Show order totals with tax\" | 4 | 1 |", section)

    def test_workflow_names_are_redacted_and_escaped(self):
        runs = copy.deepcopy(API[RUNS])
        runs["workflow_runs"][4]["name"] = "Build <b>@acme-ops</b> | [x](https://example.invalid)"
        runs["workflow_runs"][4]["conclusion"] = "failure"
        snap = snapshot(gh=FakeGh(api_with(**{RUNS: runs})))[0]
        self.assertNotIn("@acme-ops", json.dumps(snap))
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        visible = body.split("<!-- eip-repo-health-week")[0]
        self.assertNotIn("<b>", visible)
        self.assertNotIn("](https://example.invalid)", visible)

    def test_documents_validate(self):
        schema = json.loads(base.SCHEMA_FILE.read_text(encoding="utf-8"))
        documents = {"no review results": quality(api_with(**{ARTEFACTS: {"artifacts": []}}))[0],
                     "no runs": quality(api_with(**{RUNS: None}))[0],
                     "old snapshot without quality": week(dict(snapshot()[0], quality=None))}
        for name, doc in documents.items():
            with self.subTest(document=name):
                self.assertEqual(base.validate(schema, schema, json.loads(json.dumps(doc))), [])
        self.assertFalse(documents["old snapshot without quality"]["quality"]["available"])


if __name__ == "__main__":
    unittest.main()
