"""Tests for the weekly trends (stored weeks) and the EIP findings fixed on the default branch in the weekly repo health
report (reporting/repo-health/delivery_flow.py).

The recorded reply of the one call that lists the report's earlier issues is
reporting/tests/fixtures/repo-health-flow/history.json (the invented repository acme-co/acme-orders-web). It holds three
usable reports (1, 2 and 4 weeks old) and forged or unusable ones: a report by a person with a perfect score, a pull
request, a newer major schema version, another repository, a block dated two weeks before its issue, two blocks in one
body, an issue without the label and an earlier report of this same week. Every stored headline holds hostile text.
The default branch's baselines are the `eip-baseline` artefacts in reporting/tests/fixtures/repo-health-flow/api.json.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import copy
import importlib.util
import json
import os
import pathlib
import tempfile
import unittest

HERE = pathlib.Path(__file__).resolve().parent


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


base = load("test_delivery_flow_for_trend", HERE / "test_delivery_flow.py")
flow, API, REPO, FakeGh, snapshot, week, HISTORY = base.flow, base.API, base.REPO, base.FakeGh, base.snapshot, base.week, base.HISTORY
BASELINES = "repos/{}/actions/artifacts?name=eip-baseline&per_page=100&page=1".format(REPO)
HOSTILE = ("example.invalid", "click here", "acme-ops", "<b>x</b>")


def zip_path(artefact):
    return "repos/{}/actions/artifacts/{}/zip".format(REPO, artefact)


def run_path(run):
    return "repos/{}/actions/runs/{}".format(REPO, run)


def render(snap=None, history=None):
    snap = snap if snap is not None else snapshot()[0]
    return base.report_module.flow_report(base.hygiene(), snap, flow.options_from(), history=history)


def issue(number):
    return copy.deepcopy(next(i for i in HISTORY if i["number"] == number))


def with_doc(item, change, marker="1.2"):
    """The issue with its block's document changed by `change` (a function of the document) and written back under the
    marker line of version `marker`."""
    doc = flow.block_of(item["body"])
    change(doc)
    item["body"] = "# Repo health\n\n" + flow.hidden_block(doc).replace(" " + flow.SCHEMA_VERSION + "\n", " " + marker + "\n", 1)
    return item


def used(history):
    return {w["weeksAgo"]: w["issue"]["number"] for w in history["weeks"] if w["found"]}


class StoredWeeksTests(unittest.TestCase):
    def test_only_the_workflows_own_reports_are_used(self):
        doc = week(history=HISTORY)
        history = doc["history"]
        self.assertTrue(history["available"])
        self.assertEqual(used(history), {1: 70, 2: 67, 4: 61})
        self.assertEqual((history["listed"], history["used"], history["apiCalls"]), (11, 3, 1))
        self.assertEqual(history["skipped"], {"same-week": 1, "not-the-workflow": 1, "not-an-issue": 1, "no-block": 2,
                                              "other-repository": 1, "time-mismatch": 1, "no-label": 1})
        self.assertEqual(history["weeks"][0]["issue"]["url"], "https://github.com/acme-co/acme-orders-web/issues/70")

    def test_the_score_trends_come_from_the_stored_scores(self):
        scores = week(history=HISTORY)["scores"]
        # Delivery: 66, 72 and 80 stored (3 weeks ago is missing); the forged report's 100 is never read.
        self.assertEqual(scores["delivery"]["trend"], {"thisWeek": 58, "average": 73, "averageWeeks": 3, "storedWeeks": 3,
                                                       "direction": "down", "better": False})
        self.assertEqual((scores["hygiene"]["trend"]["average"], scores["hygiene"]["trend"]["direction"]), (65, "steady"))

    def test_the_issue_shows_the_trend_names_missing_weeks_and_keeps_three_sentences(self):
        body, doc = render(history=HISTORY)
        head = body.split("## Delivery flow")[0]
        self.assertEqual(len(doc["headline"]), 3)
        self.assertTrue(doc["headline"][0].startswith("Delivery health is 58/100 (amber, down from its 4-week average of 73): "))
        self.assertIn("(the 4-week average is 1 a week, so this is up)", doc["headline"][0])
        self.assertTrue(doc["headline"][2].startswith("Repo hygiene is 69/100 (amber, about the same as its 4-week average of 65): "))
        self.assertIn("| Delivery health | \U0001F7E1 58/100 (amber) | 73/100 (3 of 4 earlier weekly reports found) | ↓ down (worse) |", head)
        self.assertIn("3 weeks ago: no report found", head)
        self.assertIn("1 week ago: [#70](https://github.com/acme-co/acme-orders-web/issues/70)", head)
        self.assertIn("1 not opened by `github-actions[bot]`", head)

    def test_no_text_of_an_earlier_issue_reaches_the_issue_or_the_document(self):
        body, doc = render(history=HISTORY)
        visible = body.split("<!-- eip-repo-health-week")[0]
        for text in HOSTILE:
            self.assertNotIn(text, visible)
            self.assertNotIn(text, json.dumps(doc))
        self.assertNotIn("forged", json.dumps(doc), "issue links are built from the number, never taken from html_url")

    def test_a_full_page_says_the_missing_week_is_not_in_the_newest_issues(self):
        page = [issue(70)] + [dict(issue(62), number=200 + i) for i in range(29)]  # 29 bot issues without the label
        body, doc = render(history=page)
        self.assertEqual(doc["history"]["listed"], 30)
        self.assertIn("2 weeks ago: no report in the newest 30 issues with the label", body)
        self.assertIn("3 weeks ago: no report found", render(history=HISTORY)[0])

    def test_a_forged_report_never_moves_a_number(self):
        forged = [issue(69)]
        for login, kind in (("github-actions[bot]", "User"), ("github-actions", "Bot"), ("GitHub-Actions[bot]", "Bot")):
            item = issue(70)
            item["user"] = {"login": login, "type": kind}
            forged.append(item)
        doc = week(history=forged)
        self.assertEqual(doc["history"]["skipped"], {"not-the-workflow": 4})
        self.assertIsNone(doc["scores"]["delivery"]["trend"]["average"])

    def test_a_bad_schema_version_or_schema_is_refused_and_a_later_minor_version_is_read(self):
        later = with_doc(issue(70), lambda d: d.update(schemaVersion="1.9", newField={"x": 1}), marker="1.9")
        self.assertEqual(used(week(history=[later])["history"]), {1: 70})
        for change in (lambda d: d.update(schemaVersion="2.0"), lambda d: d.update(schemaVersion="1"),
                       lambda d: d.update(schemaVersion=1.2), lambda d: d.update(schema="eip-repo-health-weak")):
            with self.subTest():
                self.assertEqual(week(history=[with_doc(issue(70), change)])["history"]["skipped"], {"schema-version": 1})
        # A marker line of another major version is not a block at all.
        item = issue(70)
        item["body"] = item["body"].replace("<!-- eip-repo-health-week 1.2", "<!-- eip-repo-health-week 2.0")
        self.assertEqual(week(history=[item])["history"]["skipped"], {"no-block": 1})

    def test_each_number_is_checked_for_type_and_range(self):
        doc = flow.block_of(issue(61)["body"])
        values = flow.stored_values(doc)
        self.assertNotIn("flow.merged", values)  # true, not a number
        self.assertNotIn("quality.ci.pullRequests", values)  # 1000%, out of range
        self.assertEqual(values["scores.delivery"], 80)
        for bad in (-1, 101, "70", None, [70], {"x": 70}, False, 1e309, 10 ** 400, -(10 ** 400)):
            with self.subTest(value=bad):
                self.assertNotIn("scores.delivery", flow.stored_values({"scores": {"delivery": {"score": bad}}}))
        # A share whose own week was only partly read is not used.
        partial = {"quality": {"ci": {"partial": True, "defaultBranch": {"thisWeek": 90}}}}
        self.assertEqual(flow.stored_values(partial), {})
        self.assertEqual(flow.stored_values({"quality": {"ci": {"defaultBranch": {"thisWeek": 90}}}}), {})

    def test_times_outside_the_calendar_are_refused_without_stopping_the_report(self):
        for generated, created in (("0001-01-01T00:00:00+01:00", "2026-11-16T06:21:00Z"),
                                   ("9999-12-31T23:59:59-01:00", "2026-11-16T06:21:00Z"),
                                   ("0001-01-01T00:00:00Z", "0001-01-01T00:00:00Z")):
            item = with_doc(issue(70), lambda d: d.update(generatedAt=generated))
            item["created_at"] = created
            with self.subTest(generated=generated, created=created):
                body, doc = render(history=[item])
                self.assertIn("## Delivery flow", body)
                self.assertEqual(doc["history"]["skipped"], {"time-mismatch": 1})
        self.assertIsNone(flow.parse_time("0001-01-01T00:00:00+01:00"))

    def test_unreadable_blocks_are_refused(self):
        def body(text):
            item = issue(70)
            item["body"] = text
            return item
        good = issue(70)["body"]
        cases = {
            "not JSON": good.replace('{"flow"', '{flow', 1),
            "NaN": good.replace('"score":66', '"score":NaN', 1),
            "no closing line": good.replace("\n-->", "\n--", 1),
            "not an object": "<!-- eip-repo-health-week 1.2\n[1, 2]\n-->\n",
            "deeply nested": "<!-- eip-repo-health-week 1.2\n" + "[" * 100000 + "]" * 100000 + "\n-->\n",
            "a JSON line over its cap": "<!-- eip-repo-health-week 1.2\n" + json.dumps({"x": "a" * flow.HISTORY_LINE_CAP}) + "\n-->\n",
            "a body over its cap": good + " " * flow.HISTORY_BODY_CAP,
            "not text": None,
        }
        for name, text in cases.items():
            with self.subTest(case=name):
                self.assertEqual(week(history=[body(text)])["history"]["skipped"], {"no-block": 1})
        # CRLF line ends are read like LF.
        self.assertEqual(used(week(history=[body(good.replace("\n", "\r\n"))])["history"]), {1: 70})

    def test_reports_outside_the_four_weeks_and_second_reports_of_a_week(self):
        def at(number, generated, created):
            item = with_doc(issue(number), lambda d: d.update(generatedAt=generated))
            item["created_at"] = created
            item["number"] += 100
            return item
        items = [at(70, "2026-11-15T10:00:00Z", "2026-11-15T10:01:00Z"),  # 7 days 20 hours old: within 36 hours of 1 week
                 issue(70),                                                 # 7 days old: closer, so this one is used
                 at(67, "2026-11-04T06:17:00Z", "2026-11-04T06:18:00Z"),  # 2.5 weeks old
                 at(61, "2026-10-19T06:17:00Z", "2026-10-19T06:18:00Z"),  # 5 weeks old
                 at(70, "2026-11-24T06:17:00Z", "2026-11-24T06:18:00Z")]  # a day in the future: this week, not an earlier one
        history = week(history=items)["history"]
        self.assertEqual(used(history), {1: 70})
        self.assertEqual(history["skipped"], {"duplicate": 1, "outside-the-weeks": 2, "same-week": 1})

    def test_missing_or_unreadable_lists_are_reported_honestly(self):
        cases = {None: "the earlier weekly reports were not read (the step that lists them did not run)",
                 "error": "the earlier weekly reports could not be listed: HTTP 403: Resource not accessible <b>x</b>",
                 "object": "the list of earlier weekly reports is not a list"}
        for case, reason in cases.items():
            raw = {"error": "HTTP 403: Resource not accessible\n<b>x</b>", "apiCalls": 1} if case == "error" else (
                {} if case == "object" else None)
            if case == "object":
                raw = {"items": []}
            with self.subTest(case=case):
                body, doc = render(history=raw)
                if case == "object":
                    self.assertTrue(doc["history"]["reason"].startswith("the earlier weekly reports could not be listed"))
                else:
                    self.assertEqual(doc["history"]["reason"], reason)
                self.assertFalse(doc["history"]["available"])
                self.assertIsNone(doc["scores"]["delivery"]["trend"]["average"])
                self.assertIn("| Delivery health | \U0001F7E1 58/100 (amber) | no earlier weekly report | no comparison |", body)
                self.assertNotIn("<b>", body.split("<!-- eip-repo-health-week")[0])
                self.assertTrue(doc["headline"][0].startswith("Delivery health is 58/100 (amber): "))
        self.assertEqual(week(history="not a list")["history"]["reason"], "the list of earlier weekly reports is not a list")

    def test_without_delivery_data_the_repository_is_unknown_so_no_earlier_report_is_trusted(self):
        doc = week({}, history=HISTORY)
        self.assertEqual(doc["history"]["reason"], "the repository's name is not known, because the delivery data is "
                                                   "missing, so no earlier report can be checked against it")
        self.assertEqual(doc["scores"]["delivery"]["trend"]["direction"], "none")
        self.assertIsNone(doc["scores"]["hygiene"]["trend"]["average"])
        self.assertNotIn("_weeks", json.dumps(doc))
        # With the delivery data, the same list gives the hygiene trend.
        self.assertEqual(week(history=HISTORY)["scores"]["hygiene"]["trend"]["average"], 65)


class FillTests(unittest.TestCase):
    def test_earlier_weeks_the_api_cannot_show_are_filled_and_complete_api_weeks_win(self):
        doc = week(history=HISTORY)
        findings = doc["quality"]["findings"]["new"]
        # The API has weeks 2 and 3 (1 and 2 new); week 1 had only a fork's result and stored null, week 4 stored 2.
        self.assertEqual((findings["averageWeeks"], findings["storedWeeks"], findings["average"]), (3, 1, 1.7))
        rework = doc["repeated"]["rework"]["ratePercent"]
        # The API covers weeks 1 and 2 only; the report of 4 weeks ago stored 10%.
        self.assertEqual((rework["averageWeeks"], rework["storedWeeks"]), (3, 1))
        # The run lists are complete, so the stored CI shares (100% and 75%) are not used.
        ci = doc["quality"]["ci"]["defaultBranch"]
        self.assertEqual((ci["storedWeeks"], ci["average"]), (0, week()["quality"]["ci"]["defaultBranch"]["average"]))
        self.assertEqual(doc["flow"]["merged"]["storedWeeks"], 0)
        # Findings fixed: this week from the baselines; no earlier report stored it (they are version 1.2).
        self.assertEqual((doc["quality"]["findingsFixed"]["fixed"]["thisWeek"], doc["quality"]["findingsFixed"]["fixed"]["averageWeeks"]), (2, 0))

    def test_a_truncated_list_of_pull_requests_takes_its_earlier_weeks_from_stored_reports(self):
        snap = copy.deepcopy(snapshot()[0])
        snap["incomplete"] = ["closed-list-truncated"]
        merged = week(snap)["flow"]["merged"]
        self.assertEqual((merged["average"], merged["averageWeeks"]), (None, 0))
        merged = week(snap, history=HISTORY)["flow"]["merged"]
        # Weeks 1 and 2 stored 1 each; week 4's stored value is true, not a number, so it is left out.
        self.assertEqual((merged["average"], merged["averageWeeks"], merged["storedWeeks"]), (1, 2, 2))
        body = base.report_module.flow_report(base.hygiene(), snap, flow.options_from(), history=HISTORY)[0]
        self.assertIn("| Pull requests merged | 3 | 1 (2 of 4 weeks had data, 2 from earlier weekly reports) |", body)

    def test_a_partly_read_week_of_runs_takes_the_stored_share(self):
        snap = copy.deepcopy(snapshot()[0])
        # The run lists stopped inside the week 2 weeks ago: that week and the ones before it are only partly read.
        snap["quality"]["runsReadFrom"] = {"default-branch": "2026-11-05T00:00:00Z", "pull-request": None}
        ci = week(snap, history=HISTORY)["quality"]["ci"]["defaultBranch"]
        self.assertEqual(ci["storedWeeks"], 2)  # 2 weeks ago (75%) and 4 weeks ago (100%); 3 weeks ago has no report


class FetchTests(unittest.TestCase):
    def test_the_reply_is_saved_as_received_with_one_call(self):
        gh = FakeGh({flow.history_path(REPO, "repo-health"): HISTORY})
        raw = flow.fetch_history(REPO, "repo-health", gh=gh)
        self.assertEqual(json.loads(raw), HISTORY)
        self.assertEqual(gh.paths, ["repos/acme-co/acme-orders-web/issues?labels=repo-health&state=all&sort=created&direction=desc&per_page=30"])
        # Not parsed while the token is held: any bytes are saved as they came.
        self.assertEqual(flow.fetch_history(REPO, "repo-health", gh=lambda _a: b"\xff not json"), b"\xff not json")

    def test_failures_and_bad_values_write_an_error_and_never_raise(self):
        self.assertEqual(json.loads(flow.fetch_history(REPO, "repo-health", gh=FakeGh({}))),
                         {"error": "HTTP 404: Not Found (repos/acme-co/acme-orders-web/issues?labels=repo-health&state=all&sort=created&direction=desc&per_page=30)",
                          "apiCalls": 1})
        big = flow.fetch_history(REPO, "repo-health", gh=lambda _a: b" " * (flow.HISTORY_CAP + 1))
        self.assertIn("larger than", json.loads(big)["error"])
        for repo, label in (("not a repo", "repo-health"), (REPO, "a,b"), (REPO, ""), (REPO, "-x"), (REPO, "x\ny"), (REPO, "x" * 51)):
            calls = []
            raw = json.loads(flow.fetch_history(repo, label, gh=lambda a: calls.append(a) or b"[]"))
            self.assertEqual((raw["apiCalls"], calls), (0, []))
        label = flow.history_path(REPO, "repo health/weekly")
        self.assertIn("labels=repo%20health%2Fweekly&", label)

    def test_the_saved_file_is_loaded_only_when_safe(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp, "issues.json")
            self.assertIsNone(flow.load_history(str(path)))
            self.assertIsNone(flow.load_history(None))
            path.write_text(json.dumps(HISTORY))
            self.assertEqual(flow.load_history(str(path)), HISTORY)
            link = pathlib.Path(tmp, "link.json")
            os.symlink(path, link)
            self.assertIn("error", flow.load_history(str(link)))
            self.assertIn("error", flow.load_history(str(path), limit=10))
            for text in (b"[NaN]", b"\xff", b"[1,"):
                path.write_bytes(text)
                self.assertEqual(flow.load_history(str(path)), {"error": "the saved list of earlier reports is not JSON"})
            # Deep nesting never raises: some Python versions refuse it, others read it, and then no entry is an issue.
            path.write_bytes(b"[" * 100000 + b"]" * 100000)
            raw = flow.load_history(str(path))
            self.assertIn(raw if isinstance(raw, dict) else "list", ({"error": "the saved list of earlier reports is not JSON"}, "list"))
            history = week(history=raw)["history"]
            self.assertEqual(history["used"], 0)

    def test_the_label_option_must_match(self):
        doc = flow.analyse(snapshot()[0], base.hygiene(), flow.options_from(issue_label="weekly-health"), history=HISTORY)
        self.assertEqual(doc["history"]["skipped"].get("no-label"), 9)  # the 11 listed but the pull request and the person's
        self.assertEqual(flow.options_from(issue_label="a,b")["issue_label"], "repo-health")


class FindingsFixedTests(unittest.TestCase):
    def test_the_baselines_of_the_week_give_the_findings_fixed(self):
        snap, gh = snapshot()
        raw = snap["quality"]["baseline"]
        self.assertEqual((raw["status"], raw["fixed"], raw["added"]), ("read", 2, 1))
        self.assertEqual((raw["start"]["artifactId"], raw["end"]["artifactId"]), (6540, 6550))
        self.assertNotIn("a" * 32, json.dumps(snap), "only counts are kept, never the fingerprints")
        for refused in (6560, 6555, 6530, 6520):  # a pull request branch, a fork's main, older, expired
            self.assertNotIn(zip_path(refused), gh.paths)
        self.assertIn(run_path(9540), gh.paths)
        self.assertIn(run_path(9550), gh.paths)
        fixed = week(snap)["quality"]["findingsFixed"]
        self.assertEqual({k: fixed[k] for k in ("available", "added", "sameBaseline", "artifact")},
                         {"available": True, "added": 1, "sameBaseline": False, "artifact": "eip-baseline"})
        self.assertEqual(fixed["start"], {"count": 6, "at": "2026-11-12T09:05:00Z",
                                          "run": {"id": 9540, "url": "https://github.com/acme-co/acme-orders-web/actions/runs/9540"}})
        self.assertEqual(fixed["fixed"]["thisWeek"], 2)

    def test_it_takes_no_points(self):
        without = copy.deepcopy(API)
        without[BASELINES] = {"artifacts": []}
        self.assertEqual(week(snapshot(gh=FakeGh(without))[0])["scores"]["delivery"], week()["scores"]["delivery"])

    def test_no_new_baseline_this_week_counts_nothing_with_one_download(self):
        api = copy.deepcopy(API)
        api[BASELINES]["artifacts"] = [a for a in api[BASELINES]["artifacts"] if a["id"] != 6550]
        snap, gh = snapshot(gh=FakeGh(api))
        self.assertEqual(sum(1 for p in gh.paths if "/artifacts/65" in p and p.endswith("/zip")), 1)
        fixed = week(snap)["quality"]["findingsFixed"]
        self.assertEqual((fixed["sameBaseline"], fixed["fixed"]["thisWeek"], fixed["added"]), (True, 0, 0))
        self.assertIn("No push to the default branch published a new one this week", render(snap)[0])

    def baseline(self, **changes):
        api = copy.deepcopy(API)
        for path, value in changes.items():
            api[path] = value
        snap, gh = snapshot(gh=FakeGh(api))
        return snap["quality"]["baseline"]["status"], week(snap)["quality"]["findingsFixed"], gh

    def test_runs_that_are_not_trusted_are_not_read(self):
        for change in ({"event": "pull_request_target"}, {"event": "pull_request"}, {"head_branch": "feature/x"},
                       {"head_repository": {"id": 9999}}, {"head_repository": None}, {"workflow_id": None}):
            run = dict(API[run_path(9540)], **change)
            with self.subTest(change=change):
                status, fixed, gh = self.baseline(**{run_path(9540): run})
                self.assertEqual(status, "untrusted")
                self.assertFalse(any("/artifacts/65" in p and p.endswith("/zip") for p in gh.paths))
                self.assertIn("did not come from a push, a manual or a scheduled run", fixed["reason"])
        status, fixed, _ = self.baseline(**{run_path(9540): dict(API[run_path(9540)], workflow_id=8)})
        self.assertEqual(status, "different-workflows")

    def test_a_run_or_download_that_fails_is_reported_and_never_stops_the_report(self):
        for path, status in ((run_path(9540), "run-unreadable"), (run_path(9550), "run-unreadable"), (zip_path(6550), "unreadable")):
            with self.subTest(path=path):
                api = copy.deepcopy(API)
                del api[path]
                snap = snapshot(gh=FakeGh(api))[0]
                self.assertIsNone(snap["error"])
                self.assertEqual(snap["quality"]["baseline"]["status"], status)
                self.assertEqual(snap["pulls"], snapshot()[0]["pulls"], "the pull request detail is still read")
                fixed = week(snap)["quality"]["findingsFixed"]
                self.assertFalse(fixed["available"])
        self.assertIn("could not be read, so it cannot be checked", flow.BASELINE_REASONS["run-unreadable"])

    def test_unsafe_archives_are_refused(self):
        good = API[zip_path(6550)]["__zip__"]["baseline.json"]
        cases = {
            "two members": {"__zip__": {"baseline.json": good, "extra.json": good}},
            "another name": {"__zip__": {"findings.json": good}},
            "not a zip": [1, 2],
            "another kind": {"__zip__": {"baseline.json": dict(good, kind="eip-baseline-decisions")}},
            "version 2": {"__zip__": {"baseline.json": dict(good, schemaVersion="2.0")}},
            "another repository": {"__zip__": {"baseline.json": dict(good, repository="acme-co/other")}},
            "another branch": {"__zip__": {"baseline.json": dict(good, branch="develop")}},
            "a long fingerprint": {"__zip__": {"baseline.json": dict(good, fingerprints=["a" * 33])}},
            "not a v2 fingerprint": {"__zip__": {"baseline.json": dict(good, fingerprints=["v2-" + "a" * 29])}},
            "upper case": {"__zip__": {"baseline.json": dict(good, fingerprints=["A" * 32])}},
            "a number as fingerprint": {"__zip__": {"baseline.json": dict(good, fingerprints=[7])}},
            "NaN": {"__zip__": {"baseline.json": json.dumps(good).replace('"kind"', '"x": NaN, "kind"')}},
        }
        for name, value in cases.items():
            with self.subTest(case=name):
                status, fixed, _ = self.baseline(**{zip_path(6550): value})
                self.assertEqual(status, "unreadable")
                self.assertFalse(fixed["available"])
        listing = copy.deepcopy(API[BASELINES])
        listing["artifacts"][2]["size_in_bytes"] = flow.BASELINE_ARCHIVE_CAP + 1
        status, _, gh = self.baseline(**{BASELINES: listing})
        self.assertEqual(status, "unreadable")
        self.assertNotIn(zip_path(6550), gh.paths)

    def test_each_reason_is_given_in_plain_english(self):
        listing = copy.deepcopy(API[BASELINES])
        newer = [a for a in listing["artifacts"] if a["id"] in (6550,)]
        full = {"artifacts": [dict(newer[0], id=7000 + i) for i in range(100)]}
        cases = {"none": {BASELINES: {"artifacts": []}},
                 "no-start": {BASELINES: {"artifacts": newer}},
                 "list-truncated": {BASELINES: full},
                 "list-unreadable": {BASELINES: None}}
        for status, change in cases.items():
            with self.subTest(status=status):
                api = copy.deepcopy(API)
                for path, value in change.items():
                    if value is None:
                        del api[path]
                    else:
                        api[path] = value
                snap = snapshot(gh=FakeGh(api))[0]
                self.assertEqual(snap["quality"]["baseline"]["status"], status)
                body, doc = render(snap)
                fixed = doc["quality"]["findingsFixed"]
                self.assertFalse(fixed["available"])
                self.assertIn("| EIP findings fixed on the default branch | not available |", body)
                self.assertIn("**EIP findings fixed on the default branch:** not available: " + fixed["reason"], body)
        self.assertIn("`publish-baseline` input is true", flow.BASELINE_REASONS["none"])
        self.assertIn("`baseline-retention-days`", flow.BASELINE_REASONS["no-start"])

    def test_the_baselines_wait_for_their_budget(self):
        # 6 calls for the lists and 3 earlier attempts and 1 list of review results leave fewer than 5.
        snap, gh = snapshot(budget=13)
        self.assertEqual(snap["quality"]["baseline"]["status"], "budget")
        self.assertIn("baseline-budget", snap["incomplete"])
        self.assertNotIn(BASELINES, gh.paths)
        body, doc = render(snap)
        self.assertEqual(doc["quality"]["findingsFixed"]["reason"],
                         "the budget of API calls ran out before the default branch's EIP baselines were read")
        self.assertIn("before the default branch's EIP baselines were read, so the findings fixed on it are not counted", body)

    def test_an_old_snapshot_without_baselines_is_read(self):
        snap = copy.deepcopy(snapshot()[0])
        del snap["quality"]["baseline"]
        fixed = week(snap)["quality"]["findingsFixed"]
        self.assertEqual(fixed["reason"], "the default branch's EIP baselines were not collected")
        forged = copy.deepcopy(snapshot()[0])
        forged["quality"]["baseline"].update(fixed=-3)
        self.assertFalse(week(forged)["quality"]["findingsFixed"]["available"])


class SchemaTests(unittest.TestCase):
    def test_documents_validate(self):
        schema = json.loads(base.SCHEMA_FILE.read_text(encoding="utf-8"))
        api = copy.deepcopy(API)
        api[BASELINES] = {"artifacts": []}
        documents = {"stored weeks": week(history=HISTORY), "no history": week(history={"error": "x"}),
                     "no baselines": week(snapshot(gh=FakeGh(api))[0])}
        for name, doc in documents.items():
            with self.subTest(document=name):
                self.assertEqual(base.validate(schema, schema, json.loads(json.dumps(doc))), [])


if __name__ == "__main__":
    unittest.main()
