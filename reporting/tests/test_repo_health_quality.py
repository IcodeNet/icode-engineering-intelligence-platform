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
        # Default branch this week: 9001 and 8001 passed first time, 9004 was cancelled and restarted (counts as passing),
        # 9002 failed.
        self.assertEqual((ci["defaultBranch"]["thisWeek"], ci["defaultBranch"]["passedFirstTime"], ci["defaultBranch"]["runs"]), (75, 3, 4))
        # Pull requests: the cancelled run 7300 and the fork runs 7051 and 7052 are left out; 7041 is flaky, 7146 and 7241
        # failed.
        self.assertEqual((ci["pullRequests"]["thisWeek"], ci["pullRequests"]["passedFirstTime"], ci["pullRequests"]["runs"]), (67, 6, 9))
        self.assertEqual(ci["forkRunsLeftOut"], 2)
        self.assertEqual(ci["defaultBranch"]["averageWeeks"], 4)
        self.assertEqual([r["url"].rsplit("/", 1)[1] for r in ci["failedThisWeek"]], ["9002", "7146", "7241"])
        self.assertEqual(ci["failedThisWeek"][1]["pullRequest"], {"number": 46, "url": "https://github.com/acme-co/acme-orders-web/pull/46"})

    def test_cancelled_runs_other_events_and_runs_before_the_window_are_left_out(self):
        branch = copy.deepcopy(API[BRANCH_RUNS])
        branch["workflow_runs"] += [dict(branch["workflow_runs"][0], id=7301, event="schedule"),
                                    dict(branch["workflow_runs"][0], id=7302, head_branch="feature/search")]
        _, snap, _ = quality(api_with(**{BRANCH_RUNS: branch}))
        ids = {r["runId"] for r in snap["quality"]["runs"]}
        for left_out in (7300, 7301, 7302, 7001, 7051, 7052):  # cancelled, schedule, feature branch, before the window, forks
            self.assertNotIn(left_out, ids)
        self.assertIn(9002, ids)

    def test_fork_runs_leave_only_their_time(self):
        _, snap, _ = quality()
        self.assertEqual(snap["quality"]["forkRuns"], ["2026-11-21T22:00:00Z", "2026-11-22T00:00:00Z"])
        doc = week(snap)
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        for text in (json.dumps(snap), json.dumps(doc), body):
            self.assertNotIn("intruder", text)
            self.assertNotIn("Fork <b>", text)
        self.assertIn("2 runs on pull requests from forks were left out", body)
        # A pull request run whose head repository is unknown is treated like a fork's.
        runs = copy.deepcopy(API[RUNS])
        del runs["workflow_runs"][2]["head_repository"]
        _, snap, _ = quality(api_with(**{RUNS: runs}))
        self.assertEqual(len(snap["quality"]["forkRuns"]), 3)

    def test_a_merged_pull_request_missing_from_its_run_is_found_by_its_commits(self):
        _, snap, _ = quality()
        # 7140 ran on #40's head commit; 7241 failed on an earlier commit of #41 that its timeline lists.
        runs = {r["runId"]: r for r in snap["quality"]["runs"]}
        self.assertEqual((runs[7140]["pullRequest"], runs[7241]["pullRequest"]), (40, 41))
        text = json.dumps(snap)
        for kept_out in ("_sha", "_commits", "41a141a1"):  # an earlier commit of #41 is never written
            self.assertNotIn(kept_out, text)
        self.assertNotIn("4040404040", json.dumps(snap["quality"]["runs"]))
        # A commit that several pull requests share names none of them.
        api = api_with()
        api[RUNS] = copy.deepcopy(API[RUNS])
        api[RUNS]["workflow_runs"][-1]["head_sha"] = "a" * 40
        runs = {r["runId"]: r for r in quality(api)[1]["quality"]["runs"]}
        self.assertIsNone(runs[7241]["pullRequest"])

    def test_the_snapshot_keeps_no_login_branch_name_or_commit_message(self):
        _, snap, _ = quality()
        self.assertEqual(set(snap["quality"]["runs"][0]),
                         {"runId", "workflow", "where", "conclusion", "attempt", "previousAttempt", "createdAt", "pullRequest"})
        text = json.dumps(snap["quality"])
        for words in ("dev-one", "Ping", "totals", "dependabot/", "address"):
            self.assertNotIn(words, text)

    def test_the_default_branch_rule_is_not_counted_twice(self):
        # 75% of 4 runs: under 85%, but too few runs, and the failing default branch already took points.
        doc, _, _ = quality()
        self.assertNotIn("ci-default-branch", [d["rule"] for d in doc["scores"]["delivery"]["deductions"]])
        branch = copy.deepcopy(API[BRANCH_RUNS])
        extra = [dict(branch["workflow_runs"][1], id=9500 + i, created_at="2026-11-20T0{}:00:00Z".format(i)) for i in range(3)]
        branch["workflow_runs"] = extra + branch["workflow_runs"]
        api = api_with(**{BRANCH_RUNS: branch})
        snap = snapshot(gh=FakeGh(api))[0]
        self.assertEqual(week(snap)["quality"]["ci"]["defaultBranch"]["runs"], 7)
        self.assertNotIn("ci-default-branch", [d["rule"] for d in week(snap)["scores"]["delivery"]["deductions"]])
        snap["defaultBranchRuns"] = [r for r in snap["defaultBranchRuns"] if r["conclusion"] == "success"]
        rules = {d["rule"]: d for d in week(snap)["scores"]["delivery"]["deductions"]}
        self.assertNotIn("default-branch-failing", rules)
        # 6 of 7 passed first time (86%), so the rule still does not apply; one more failure takes it under 85%.
        self.assertNotIn("ci-default-branch", rules)
        branch["workflow_runs"][0]["conclusion"] = "failure"
        snap = snapshot(gh=FakeGh(api_with(**{BRANCH_RUNS: branch})))[0]
        snap["defaultBranchRuns"] = [r for r in snap["defaultBranchRuns"] if r["conclusion"] == "success"]
        rules = {d["rule"]: d for d in week(snap)["scores"]["delivery"]["deductions"]}
        self.assertEqual((rules["ci-default-branch"]["points"], rules["ci-default-branch"]["percent"], rules["ci-default-branch"]["count"]), (10, 71, 7))

    def test_pull_requests_have_their_own_lower_threshold(self):
        runs = copy.deepcopy(API[RUNS])
        extra = [dict(runs["workflow_runs"][2], id=31000 + i, conclusion="failure", run_attempt=1) for i in range(4)]
        runs["workflow_runs"] = extra + runs["workflow_runs"]
        doc, _, _ = quality(api_with(**{RUNS: runs}))
        prs = doc["quality"]["ci"]["pullRequests"]
        self.assertEqual((prs["passedFirstTime"], prs["runs"]), (6, 13))  # 46%, under 60% with at least 10 runs
        rules = {d["rule"]: d for d in doc["scores"]["delivery"]["deductions"]}
        self.assertEqual((rules["ci-pull-requests"]["points"], rules["ci-pull-requests"]["percent"]), (5, 46))

    def test_fewer_runs_than_the_minimum_take_no_points(self):
        branch = {"workflow_runs": [r for r in API[BRANCH_RUNS]["workflow_runs"] if r["id"] in (9002, 9001)]}
        runs = {"workflow_runs": [r for r in API[RUNS]["workflow_runs"] if r["id"] in (7146, 7041)]}
        doc, _, _ = quality(api_with(**{RUNS: runs, BRANCH_RUNS: branch}))
        rules = [d["rule"] for d in doc["scores"]["delivery"]["deductions"]]
        self.assertFalse({"ci-default-branch", "ci-pull-requests", "flaky-runs"} & set(rules))
        self.assertEqual(doc["quality"]["flaky"]["thisWeekCount"], 1)

    def test_an_unreadable_run_list_is_reported_not_guessed(self):
        doc, snap, _ = quality(api_with(**{RUNS: None}))
        self.assertIn("runs-list-unreadable", snap["incomplete"])
        self.assertIsNone(doc["quality"]["ci"])
        self.assertIsNone(doc["quality"]["flaky"])
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("| CI passed first time | not available |", body)
        self.assertIn("the list of workflow runs could not be read", body)

    def test_a_run_list_at_its_page_limit_gives_shares_from_the_newest_runs(self):
        # Ten full pages of pull request runs, from 12 to 21 November: the list stops at its page limit.
        template = dict(API[RUNS]["workflow_runs"][2], run_attempt=1)
        pages = {}
        for n in range(1, 11):
            pages[RUNS.replace("&page=1", "&page={}".format(n))] = {"workflow_runs": [
                dict(template, id=20000 + n * 100 + i, created_at="2026-11-{}T12:00:00Z".format(21 - (n - 1)),
                     conclusion="failure" if i == 0 else "success") for i in range(100)]}
        doc, snap, gh = quality(api_with(**pages))
        self.assertIn("runs-list-truncated", snap["incomplete"])
        self.assertEqual(sum(1 for p in gh.paths if "event=pull_request&status=completed" in p), 10)
        self.assertEqual(snap["quality"]["runsReadFrom"], {"default-branch": None, "pull-request": "2026-11-12T12:00:00Z"})
        ci = doc["quality"]["ci"]
        self.assertFalse(ci["partial"], "this week is read in full")
        self.assertEqual(ci["readFrom"], {"defaultBranch": None, "pullRequests": "2026-11-12T12:00:00Z"})
        # This week (from 16 November 06:17): pages 1 to 6, one failure per page.
        self.assertEqual((ci["pullRequests"]["runs"], ci["pullRequests"]["thisWeek"]), (600, 99))
        # The week before is only partly read: its share is measured on the runs read; its flaky share is left out.
        self.assertEqual(ci["pullRequests"]["averageWeeks"], 1)
        self.assertEqual(doc["quality"]["flaky"]["ratePercent"]["averageWeeks"], 0)
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("**Only the newest runs were read** (pull requests from 2026-11-12 12:00 UTC)", body)
        self.assertNotIn("at least the numbers shown", body)
        for n in range(1, 11):
            for run in pages[RUNS.replace("&page=1", "&page={}".format(n))]["workflow_runs"]:
                run["created_at"] = "2026-11-21T{:02d}:00:00Z".format(23 - n)
        doc, snap, _ = quality(api_with(**pages))
        self.assertTrue(doc["quality"]["ci"]["partial"])
        self.assertTrue(doc["quality"]["flaky"]["partial"])
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("This week was only partly read, so this week's counts are at least the numbers shown.", body)

    def test_runs_are_counted_once_when_they_move_between_pages(self):
        page = {"workflow_runs": [dict(API[RUNS]["workflow_runs"][2], id=40000 + i, run_attempt=1) for i in range(100)]}
        doc, _, _ = quality(api_with(**{RUNS: page, RUNS.replace("&page=1", "&page=2"): {"workflow_runs": page["workflow_runs"][:10]}}))
        self.assertEqual(doc["quality"]["ci"]["pullRequests"]["runs"], 100)


class FlakyTests(unittest.TestCase):
    def test_only_a_failed_earlier_attempt_makes_a_run_flaky(self):
        doc, _, gh = quality()
        flaky = doc["quality"]["flaky"]
        # 7041 (attempt 1 failed) is flaky; 9004 (attempt 1 cancelled) was restarted and takes no points.
        self.assertEqual((flaky["thisWeekCount"], flaky["finishedThisWeek"], flaky["ratePercent"]["thisWeek"]), (1, 13, 7.7))
        self.assertEqual([(r["url"].rsplit("/", 1)[1], r["attempt"]) for r in flaky["thisWeek"]], [("7041", 2)])
        self.assertEqual([r["url"].rsplit("/", 1)[1] for r in flaky["restartedThisWeek"]], ["9004"])
        self.assertEqual((flaky["restartedCount"], flaky["uncheckedCount"]), (1, 0))
        self.assertEqual(flaky["byWorkflow"], [{"workflow": "CI", "count": 1}])
        # The attempt just before the passing one is read: attempt 2 for 7133, which passed on attempt 3 (cancelled,
        # failed, passed), so it counts as flaky in its week.
        for run_id, attempt in ((7041, 1), (9004, 1), (7133, 2)):
            self.assertIn("repos/{}/actions/runs/{}/attempts/{}".format(REPO, run_id, attempt), gh.paths)
        self.assertEqual(flaky["ratePercent"]["average"], 6.2)
        # One flaky run is 7.7% of 13 runs, but a single flaky run takes no points.
        self.assertNotIn("flaky-runs", [d["rule"] for d in doc["scores"]["delivery"]["deductions"]])

    def test_two_flaky_runs_over_two_per_cent_take_points(self):
        runs = copy.deepcopy(API[RUNS])
        runs["workflow_runs"].append(dict(runs["workflow_runs"][3], id=7042, run_attempt=2, created_at="2026-11-20T10:00:00Z"))
        api = api_with(**{RUNS: runs, "repos/{}/actions/runs/7042/attempts/1".format(REPO): {"conclusion": "timed_out"}})
        doc, _, _ = quality(api)
        rules = {d["rule"]: d for d in doc["scores"]["delivery"]["deductions"]}
        self.assertEqual((rules["flaky-runs"]["points"], rules["flaky-runs"]["count"], rules["flaky-runs"]["percent"]), (5, 2, 14.3))
        self.assertIn("14.3% of CI runs passed only after a failed attempt", doc["headline"][0])

    def test_a_passing_earlier_attempt_counts_as_passing_first_time(self):
        api = api_with(**{"repos/{}/actions/runs/7041/attempts/1".format(REPO): {"conclusion": "success"}})
        doc, _, _ = quality(api)
        self.assertEqual(doc["quality"]["flaky"]["thisWeekCount"], 0)
        self.assertEqual(doc["quality"]["ci"]["pullRequests"]["passedFirstTime"], 7)
        self.assertNotIn("flaky-runs", [d["rule"] for d in doc["scores"]["delivery"]["deductions"]])

    def test_an_unchecked_earlier_attempt_is_left_out_of_the_shares(self):
        doc, snap, _ = quality(api_with(**{"repos/{}/actions/runs/7041/attempts/1".format(REPO): None}))
        self.assertIn("attempts-not-checked", snap["incomplete"])
        flaky = doc["quality"]["flaky"]
        self.assertEqual((flaky["uncheckedCount"], flaky["thisWeekCount"]), (1, 0))
        self.assertEqual(doc["quality"]["ci"]["pullRequests"]["runs"], 8)
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("1 run passed on a later attempt but was not checked", body)

    def test_the_checks_stop_at_their_cap(self):
        runs = copy.deepcopy(API[RUNS])
        extra = [dict(runs["workflow_runs"][2], id=32000 + i, run_attempt=2) for i in range(25)]
        runs["workflow_runs"] = extra + runs["workflow_runs"]
        doc, snap, gh = quality(api_with(**{RUNS: runs}))
        self.assertEqual(sum(1 for p in gh.paths if "/attempts/" in p), flow.MAX_ATTEMPT_CHECKS)
        self.assertIn("attempts-not-checked", snap["incomplete"])

    def test_the_rate_needs_more_than_two_per_cent(self):
        runs = copy.deepcopy(API[RUNS])
        extra = [dict(runs["workflow_runs"][2], id=33000 + i, run_attempt=1) for i in range(40)]
        runs["workflow_runs"] = extra + runs["workflow_runs"]
        doc, _, _ = quality(api_with(**{RUNS: runs}))
        self.assertEqual(doc["quality"]["flaky"]["ratePercent"]["thisWeek"], 1.9)  # 1 of 53
        self.assertNotIn("flaky-runs", [d["rule"] for d in doc["scores"]["delivery"]["deductions"]])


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
    def test_new_findings_from_the_review_result_of_each_merged_pull_request(self):
        doc, snap, gh = quality()
        findings = doc["quality"]["findings"]
        self.assertTrue(findings["available"])
        self.assertEqual(findings["new"]["thisWeek"], 4)
        # Week 2 (#34: 1 new) and week 3 (#30: 2 new); week 1 has only a fork's result, week 4 none.
        self.assertEqual((findings["new"]["average"], findings["new"]["averageWeeks"]), (1.5, 2))
        self.assertEqual(findings["coverage"], {"merged": 3, "withResults": 2, "noBaseline": 1})
        self.assertEqual([(f["number"], f["new"]) for f in findings["thisWeek"]], [(41, 4), (40, 0)])
        rules = {d["rule"]: d for d in doc["scores"]["delivery"]["deductions"]}
        self.assertEqual((rules["new-findings"]["points"], rules["new-findings"]["count"]), (5, 4))
        self.assertEqual(doc["settings"]["reviewArtifact"], "eip-run-summary")
        self.assertEqual({r["number"]: r["status"] for r in snap["quality"]["reviewResults"]},
                         {41: "read", 40: "read", 38: "no-baseline", 35: "fork", 34: "read", 30: "read"})

    def test_only_the_newest_trusted_unexpired_artefact_in_the_window_is_downloaded(self):
        _, _, gh = quality()
        downloads = sorted(p for p in gh.paths if p.endswith("/zip") and "/artifacts/65" not in p)  # 65xx: the baselines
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
        self.assertNotIn("new-findings", [d["rule"] for d in doc["scores"]["delivery"]["deductions"]])
        body, _ = base.report_module.flow_report(base.hygiene(), quality(api_with(**{ARTEFACTS: {"artifacts": []}}))[1], flow.options_from())
        self.assertIn("| New EIP findings | not available |", body)
        self.assertIn("**EIP findings:** not available: no EIP review result was found", body)

    def test_results_without_a_baseline_cannot_tell_new_from_old(self):
        api = api_with()
        for artefact_id in (6041, 6140, 6334, 6330):
            api[zip_path(artefact_id)] = api[zip_path(6238)]
        findings = quality(api)[0]["quality"]["findings"]
        self.assertFalse(findings["available"])
        self.assertIn("none was compared with a baseline", findings["reason"])
        self.assertIn("`publish-baseline` and `use-baseline`", findings["reason"])

    def test_resolved_count_is_never_read_as_findings_fixed(self):
        # #41's review reports ResolvedCount 40: baseline findings in files the pull request did not touch, which a
        # pull request review cannot see. That number is never read; findings fixed come only from the default branch's
        # own baselines (2: two fingerprints of the start of the week are gone at its end).
        self.assertEqual(API[zip_path(6041)]["__zip__"]["run-summary.json"]["Baseline"]["ResolvedCount"], 40)
        doc, snap, _ = quality()
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        settings = dict(doc["settings"], repeatedRules=None)  # its sharedFiles name the lock file Package.resolved
        for text in (json.dumps(snap["quality"]), json.dumps(doc["quality"]), json.dumps(settings)):
            self.assertNotIn("esolved", text)
        self.assertEqual(doc["quality"]["findings"]["new"]["thisWeek"], 4)
        self.assertEqual(doc["quality"]["findingsFixed"]["fixed"]["thisWeek"], 2)
        section = body.split("## Quality and stability")[1].split("## How the scores are worked out")[0]
        self.assertIn("| EIP findings fixed on the default branch | 2 |", section)

    def test_new_findings_take_points_from_three(self):
        def with_new(new41):
            api = api_with()
            api[zip_path(6041)] = {"__zip__": {"run-summary.json": {"SchemaVersion": "1.8", "Baseline": {
                "Provided": True, "NewFindings": new41, "ResolvedCount": 99}}}}
            return quality(api)[0]
        for new41, applies in ((2, False), (3, True)):
            with self.subTest(new=new41):
                doc = with_new(new41)
                rules = {d["rule"]: d for d in doc["scores"]["delivery"]["deductions"]}
                self.assertEqual("new-findings" in rules, applies)
                if applies:
                    self.assertIn("3 new EIP findings", doc["headline"][0])

    def test_the_not_available_reason_follows_the_incomplete_codes(self):
        listing = copy.deepcopy(API[ARTEFACTS])
        for item in listing["artifacts"]:
            item["size_in_bytes"] = flow.ARCHIVE_CAP + 1 if item["id"] == 6041 else item["size_in_bytes"]
        # Mixed: #41 unreadable, #40 and #34 and #30 without a baseline, #38 without a baseline, #35 from a fork.
        api = api_with(**{ARTEFACTS: listing})
        for artefact_id in (6140, 6334, 6330):
            api[zip_path(artefact_id)] = api[zip_path(6238)]
        doc, snap, _ = quality(api)
        self.assertEqual(sorted({r["status"] for r in snap["quality"]["reviewResults"]}), ["fork", "no-baseline", "unreadable"])
        self.assertIn("could not be read safely", doc["quality"]["findings"]["reason"])
        # Without the unreadable one, the baseline reason names the inputs and who can turn them on.
        api[zip_path(6041)] = api[zip_path(6238)]
        doc, _, _ = quality(api_with(**{zip_path(i): api[zip_path(6238)] for i in (6041, 6140, 6334, 6330)}))
        self.assertIn("ask whoever set up the EIP review to turn on `publish-baseline` and `use-baseline` (inputs of the "
                      "review workflow)", doc["quality"]["findings"]["reason"])
        # With nothing found, the reason names the retention input of the review workflow.
        doc, _, _ = quality(api_with(**{ARTEFACTS: dict(listing, artifacts=[])}))
        self.assertIn("`artifact-retention-days`", doc["quality"]["findings"]["reason"])
        self.assertIn("35 or more", doc["quality"]["findings"]["reason"])
        # A list that stops at its page limit before it reaches the merged pull requests says so instead.
        other = dict(listing["artifacts"][0], workflow_run=dict(listing["artifacts"][0]["workflow_run"], head_sha="ab" * 20))
        pages = {ARTEFACTS.replace("&page=1", "&page={}".format(n)): {"artifacts": [dict(other, id=70000 + n * 100 + i) for i in range(100)]}
                 for n in range(1, 4)}
        doc, snap, _ = quality(api_with(**pages))
        self.assertIn("findings-list-truncated", snap["incomplete"])
        self.assertIn("stopped at its page limit", doc["quality"]["findings"]["reason"])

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
        _, snap, gh = quality(budget=20)
        self.assertEqual(snap["apiCalls"], 20)
        self.assertEqual(sum(1 for p in gh.paths if p.endswith("/zip") and "/artifacts/65" not in p), 5,
                         "the calls for the review results are kept back")
        self.assertIn("budget", snap["incomplete"])
        # 6 calls for the lists, 3 earlier attempts, 1 for the list of review results and 5 for the default branch's
        # baselines: none is left to read a result.
        doc, snap, gh = quality(budget=15)
        self.assertEqual(snap["apiCalls"], 15)
        self.assertIn("findings-budget", snap["incomplete"])
        self.assertIn("findings-budget", doc["limits"]["incomplete"])
        body, _ = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertIn("the budget of API calls ran out before every EIP review result was read", body)
        self.assertEqual(doc["quality"]["findings"]["reason"], "the budget of API calls ran out before the EIP review results were read")


class RenderAndSchemaTests(unittest.TestCase):
    def test_the_section_links_runs_and_pull_requests_and_says_what_it_took_off(self):
        body, _ = base.report_module.flow_report(base.hygiene(), snapshot()[0], flow.options_from())
        section = body.split("## Quality and stability")[1].split("## How the scores are worked out")[0]
        self.assertIn("| CI passed first time: default branch | 75% (3 of 4 runs) | 88% | \u2193 down (worse) |", section)
        self.assertIn("| Flaky runs (passed only after a failed attempt) | 7.7% (1 of 13 runs) | 6.2% | \u2191 up (worse) |", section)
        self.assertIn("| Reverts merged | 1 | 0 a week | \u2191 up (worse) |", section)
        self.assertIn("| [open the run](https://github.com/acme-co/acme-orders-web/actions/runs/7041) | attempt 2 | pull request "
                      "[#41](https://github.com/acme-co/acme-orders-web/pull/41) |", section)
        self.assertIn("Runs stopped and started again this week (1, no points)", section)
        self.assertIn("the EIP (Engineering Intelligence Platform) code review", section)
        self.assertIn("(the `eip-run-summary` artefact, a file the review run saves)", section)
        self.assertIn("- [#38](https://github.com/acme-co/acme-orders-web/pull/38) 'Revert \"Cache product images\"'", section)
        self.assertIn("This section took 10 points off Delivery health", section)
        self.assertIn("| [#41](https://github.com/acme-co/acme-orders-web/pull/41) \"Show order totals with tax\" | 4 |", section)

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
