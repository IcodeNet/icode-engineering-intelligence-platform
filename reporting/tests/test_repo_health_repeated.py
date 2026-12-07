"""Tests for the repeated issues and hotspots section of the weekly repo health report (reporting/repo-health/delivery_flow.py).

The recorded REST replies are in reporting/tests/fixtures/repo-health-flow/api.json (the invented repository
acme-co/acme-orders-web), including the list of changed files of each merged pull request
(`pulls/<n>/files?per_page=100&page=1`). Pull request #40 changes a file with a hostile name.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import copy
import importlib.util
import json
import pathlib
import unittest

HERE = pathlib.Path(__file__).resolve().parent


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


base = load("test_delivery_flow_for_repeated", HERE / "test_delivery_flow.py")
flow, API, REPO, FakeGh, snapshot, week = base.flow, base.API, base.REPO, base.FakeGh, base.snapshot, base.week
CLOSED = "repos/{}/pulls?state=closed&sort=updated&direction=desc&per_page=100&page=1".format(REPO)
HOSTILE = "docs/notes |`@acme-ops` <b>x</b>\n-->.md"


def files_path(number):
    return "repos/{}/pulls/{}/files?per_page=100&page=1".format(REPO, number)


def render(snap):
    return base.report_module.flow_report(base.hygiene(), snap, flow.options_from())[0]


def section(body):
    return body[body.index("## Repeated issues and hotspots"):body.index("## How the scores are worked out")]


def with_fork_merge(api):
    """A merged pull request #42 from a fork, by a team member, with a hostile file name and a title like a chore."""
    api = copy.deepcopy(api)
    item = copy.deepcopy(next(p for p in api[CLOSED] if p["number"] == 41))
    item.update(number=42, title="Release 9.9.9 <b>@intruder</b>", merged_at="2026-11-22T11:00:00Z", updated_at="2026-11-22T11:00:00Z")
    item["head"] = dict(item["head"], ref="feature/fork", repo={"full_name": "visitor-three/acme-orders-web", "id": 9999})
    api[CLOSED] = [item] + api[CLOSED]
    api["repos/{}/pulls/42".format(REPO)] = api["repos/{}/pulls/41".format(REPO)]
    api["repos/{}/issues/42/timeline?per_page=100&page=1".format(REPO)] = []
    api[files_path(42)] = [{"filename": "src/checkout/service.ts"}, {"filename": "intruder/<b>@intruder</b>.ts"}]
    return api


class CollectTests(unittest.TestCase):
    def test_file_lists_are_read_for_merged_team_pull_requests_only(self):
        snap, gh = snapshot()
        asked = sorted(int(p.split("/pulls/")[1].split("/")[0]) for p in gh.paths if "/files?" in p)
        # #39 is a dependency update; open pull requests have no merge to compare.
        self.assertEqual(asked, [28, 30, 34, 35, 38, 40, 41])
        pulls = base.by_number(snap["pulls"])
        self.assertEqual(pulls[41]["files"], {"paths": ["CHANGELOG.md", "src/basket/rounding.ts", "src/orders/totals.ts"],
                                              "truncated": False})
        self.assertIsNone(pulls[39]["files"])
        self.assertNotIn("patch", json.dumps(snap), "only the file name is kept, never the change itself")

    def test_a_fork_pull_request_is_never_asked_for_its_files(self):
        snap, gh = snapshot(gh=FakeGh(with_fork_merge(API)))
        self.assertNotIn(files_path(42), gh.paths)
        pull = base.by_number(snap["pulls"])[42]
        self.assertTrue(pull["fork"])
        self.assertIsNone(pull["files"])
        doc = week(snap)
        body = render(snap)
        for text in (json.dumps(doc["repeated"]), section(body)):
            self.assertNotIn("intruder", text)
        # Its title takes no part in recurring chores either.
        self.assertEqual(doc["repeated"]["chores"]["count"], 0)

    def test_accounts_are_numbers_and_no_login_is_kept(self):
        snap, _ = snapshot()
        merged = [p for p in snap["pulls"] if p["state"] == "merged"]
        self.assertEqual({p["authorKey"] for p in merged}, {1, 2})  # the team's account and the dependency bot
        self.assertTrue(all(p["authorKey"] is None for p in snap["pulls"] if p["state"] != "merged"))
        text = json.dumps(snap)
        for login in ("dev-one", "dependabot[bot]", "visitor-three"):
            self.assertNotIn(login, text)

    def test_hostile_file_names_are_one_line_and_name_no_person(self):
        snap, _ = snapshot()
        paths = base.by_number(snap["pulls"])[40]["files"]["paths"]
        self.assertIn("docs/notes |`@\u2026` <b>x</b>?-->.md", paths)
        self.assertNotIn("acme-ops", json.dumps(snap))
        self.assertEqual(flow.clean_path("a" * 5000), None)
        self.assertEqual(len(flow.clean_path("a/" + "b" * 400)), flow.MAX_PATH)

    def test_security_alerts_are_not_asked_for(self):
        _, gh = snapshot()
        for path in gh.paths:
            for kind in ("dependabot", "code-scanning", "secret-scanning"):
                self.assertNotIn(kind, path)

    def test_an_exhausted_budget_is_reported_honestly(self):
        # Enough for the lists and runs, not for the file lists: rework and hotspots say why they are missing.
        snap, gh = snapshot(budget=20)
        self.assertIn("files-budget", snap["incomplete"])
        self.assertFalse(any("/files?" in p for p in gh.paths))
        doc = week(snap)
        rework = doc["repeated"]["rework"]
        self.assertFalse(rework["available"])
        self.assertEqual(rework["reason"], "the budget of API calls ran out before the lists of changed files were read")
        self.assertIsNone(doc["repeated"]["hotspots"]["count"])
        body = render(snap)
        text = section(body)
        self.assertIn("| Files changed again within 14 days (rework) | not available |", text)
        self.assertIn("**Rework, hotspots and knowledge concentration:** not available: the budget of API calls ran out", text)
        self.assertIn("before every merged pull request's list of changed files was read", body)
        # Recurring failures come from the runs already read, so they are still there.
        self.assertTrue(doc["repeated"]["recurringFailures"]["available"])
        # A little more budget reads this week's three lists but not the weeks before: the numbers are a lower bound.
        snap, gh = snapshot(budget=23)
        self.assertEqual(sum("/files?" in p for p in gh.paths), 3)
        rework = week(snap)["repeated"]["rework"]
        self.assertEqual((rework["available"], rework["partial"], rework["lowerBound"]), (True, True, {"reworkedFiles": 1, "files": 5}))
        self.assertIn("not every list these numbers need was read in full (see the limits below)", section(render(snap)))

    def test_a_partly_read_week_gives_at_least_numbers(self):
        api = copy.deepcopy(API)
        del api[files_path(35)]  # #35, nine days before #40: this week's rework cannot be complete without it
        snap, _ = snapshot(gh=FakeGh(api))
        self.assertIn("files-unreadable", snap["incomplete"])
        rework = week(snap)["repeated"]["rework"]
        self.assertTrue(rework["partial"])
        self.assertIsNone(rework["ratePercent"]["thisWeek"])
        self.assertEqual(rework["lowerBound"], {"reworkedFiles": 2, "files": 5})
        self.assertIn("| at least 2 of 5 files |", section(render(snap)))


class AnalyseTests(unittest.TestCase):
    def setUp(self):
        self.snap, _ = snapshot()
        self.doc = week(self.snap)
        self.repeated = self.doc["repeated"]

    def test_a_workflow_failing_on_several_pull_requests_and_the_branch_recurs(self):
        rec = self.repeated["recurringFailures"]
        # CI failed on the default branch (9002), on #46 (7146) and on #41 (7241); the failing fork run 7052 is not counted.
        self.assertEqual(rec["workflows"]["thisWeek"], 1)
        self.assertEqual(rec["workflows"]["average"], 0)
        item = rec["thisWeek"][0]
        self.assertEqual((item["workflow"], item["failures"], item["pullRequests"], item["defaultBranch"], item["weeklyAverage"]),
                         ("CI", 3, 2, True, 0.5))
        self.assertEqual([r["url"].rsplit("/", 1)[1] for r in item["runs"]], ["9002", "7146", "7241"])

    def test_runs_without_a_known_pull_request_are_one_place(self):
        snap = copy.deepcopy(self.snap)
        runs = [r for r in snap["quality"]["runs"] if r["runId"] not in (9002, 7146, 7241)]
        for index in range(3):
            runs.append({"runId": 8800 + index, "workflow": "Lint", "where": "pull-request", "conclusion": "failure",
                         "attempt": 1, "previousAttempt": None, "createdAt": "2026-11-2{}T10:00:00Z".format(index), "pullRequest": None})
        snap["quality"]["runs"] = runs
        rec = week(snap)["repeated"]["recurringFailures"]
        self.assertEqual(rec["thisWeek"], [], "three unidentified runs could all be one pull request")
        runs.append(dict(runs[-1], runId=8810, pullRequest=46))
        item = week(snap)["repeated"]["recurringFailures"]["thisWeek"][0]
        self.assertEqual((item["workflow"], item["failures"], item["pullRequests"], item["unidentifiedRuns"]), ("Lint", 4, 1, 3))
        self.assertIn("| Lint | 4 | 0 | 1 pull request and 3 failed runs on pull requests that could not be identified |",
                      section(render(snap)))
        # With the default branch instead of an identified pull request, "0 pull requests" is left out.
        runs[-1].update(where="default-branch", pullRequest=None)
        row = next(l for l in section(render(snap)).split("\n") if l.startswith("| Lint |"))
        self.assertIn("| the default branch and 3 failed runs on pull requests that could not be identified |", row)
        self.assertNotIn("0 pull requests", row)

    def test_dependency_update_runs_are_left_out(self):
        snap = copy.deepcopy(self.snap)
        for run in snap["quality"]["runs"]:
            if run["runId"] == 7146:
                run["pullRequest"] = 48  # the open Dependabot update
        self.assertEqual(week(snap)["repeated"]["recurringFailures"]["thisWeek"], [])

    def test_shared_files_match_ignoring_case(self):
        for name in ("docs/changelog.md", "app/uv.lock", "infra/.terraform.lock.hcl", "ios/Package.resolved", "Bun.lockb"):
            self.assertTrue(flow.is_shared_file(name), name)
        self.assertFalse(flow.is_shared_file("src/lock.ts"))

    def test_one_pull_request_failing_three_times_is_not_recurring(self):
        snap = copy.deepcopy(self.snap)
        for run in snap["quality"]["runs"]:
            if run["runId"] in (9002, 7241):
                run.update(where="pull-request", pullRequest=46)
        self.assertEqual(week(snap)["repeated"]["recurringFailures"]["thisWeek"], [])

    def test_rework_compares_with_the_fourteen_days_before_each_merge(self):
        rework = self.repeated["rework"]
        # This week: cache.ts (#38, 13 days after #34), rounding.ts (#41 after #40) and service.ts (#40 after #35) of
        # 5 files; CHANGELOG.md is left out. Weeks 1 and 2: 1 of 2 each. Weeks 3 and 4 reach back before the five weeks.
        self.assertEqual((rework["reworkedFiles"], rework["files"], rework["ratePercent"]["thisWeek"]), (3, 5, 60))
        self.assertEqual((rework["ratePercent"]["average"], rework["ratePercent"]["averageWeeks"]), (50, 2))
        self.assertEqual(rework["ratePercent"]["direction"], "up")
        self.assertEqual([(x["path"], x["pullRequest"]["number"], x["earlier"]["number"]) for x in rework["thisWeek"]],
                         [("src/basket/rounding.ts", 41, 40), ("src/checkout/service.ts", 40, 35), ("src/images/cache.ts", 38, 34)])
        self.assertEqual(rework["thisWeek"][2]["days"], 13.2)

    def test_hotspots_leave_out_shared_files(self):
        hot = self.repeated["hotspots"]
        self.assertEqual(hot["count"], 1)
        self.assertEqual((hot["files"][0]["path"], hot["files"][0]["pullRequests"], hot["files"][0]["thisWeek"]),
                         ("src/checkout/service.ts", 4, 1))
        self.assertEqual([l["number"] for l in hot["files"][0]["links"]], [40, 35, 34, 30])
        self.assertFalse(hot["findings"]["available"])
        self.assertIn("only fingerprints", hot["findings"]["reason"])

    def test_knowledge_concentration_needs_two_accounts_and_three_hotspots(self):
        self.assertIn("fewer than 3 hotspot files", self.repeated["knowledge"]["reason"])
        snap = copy.deepcopy(self.snap)
        pulls = base.by_number(snap["pulls"])
        for number in (28, 30, 34, 35, 40, 41):
            pulls[number]["files"]["paths"] += ["src/a.ts", "src/b.ts"]
        doc = week(snap)
        self.assertIn("one account", doc["repeated"]["knowledge"]["reason"])
        # A second account opened #28 and #30; src/a.ts and src/b.ts then have 4 of 6 from one account (67%), and
        # service.ts 3 of 4 (75%).
        pulls[28]["authorKey"] = pulls[30]["authorKey"] = 7
        knowledge = week(snap)["repeated"]["knowledge"]
        self.assertEqual((knowledge["available"], knowledge["files"], knowledge["of"], knowledge["sharePercent"]), (True, 1, 3, 33))
        self.assertIn("| Knowledge concentration | 33% (1 of 3 hotspot files) |", section(render(snap)))

    def test_recurring_chores_match_titles_without_numbers(self):
        snap = copy.deepcopy(self.snap)
        pulls = base.by_number(snap["pulls"])
        for number, title in ((28, "Release 1.2.0"), (30, "Release 1.2.1"), (35, "Release v1.3.0-rc.1"), (41, "Release 1.3.0")):
            pulls[number]["title"] = title
        chores = week(snap)["repeated"]["chores"]
        self.assertEqual(chores["count"], 1)
        group = chores["groups"][0]
        self.assertEqual((group["pattern"], group["count"], group["thisWeek"], group["example"]["number"]), ("release #", 4, 1, 41))
        self.assertIn("Release 1.3.0", section(render(snap)))
        self.assertEqual(flow.chore_key("Bump to 2026-11-20 (#41)"), "bump to # (#)")
        # Numbers inside a word stay, a commit id goes, and "#123" keeps its hash sign.
        self.assertEqual(flow.chore_key("Deploy dev2 at 3f9a2c1d"), "deploy dev2 at #")
        self.assertEqual(flow.chore_key("Close #123"), "close #")
        self.assertEqual(flow.chore_key("Feed feedface to the parser"), "feed feedface to the parser")
        self.assertEqual(flow.chore_key("Refresh deadbee5cafe0123456789abcdef0123456789ab"), "refresh #")

    def test_the_section_is_information_only(self):
        self.assertFalse(self.repeated["scored"])
        self.assertEqual(self.repeated["pointsOff"], 0)
        rules = {d["rule"] for d in self.doc["scores"]["delivery"]["deductions"]}
        self.assertFalse(rules - set(flow.RULES))
        self.assertIn("**information only**", section(render(self.snap)))

    def test_security_alerts_name_the_permission_they_need(self):
        security = self.repeated["security"]
        self.assertFalse(security["available"])
        self.assertEqual([a["kind"] for a in security["alerts"]], ["dependabot", "code-scanning", "secret-scanning"])
        self.assertIn("security-events: read", security["alerts"][0]["needs"])
        self.assertIn("Secret scanning alerts", security["alerts"][2]["needs"])
        self.assertIn("repository owner's decision", section(render(self.snap)))


class RenderTests(unittest.TestCase):
    def hostile_rework(self):
        snap, _ = snapshot()
        pulls = base.by_number(snap["pulls"])
        pulls[41]["files"]["paths"].append(next(p for p in pulls[40]["files"]["paths"] if p.startswith("docs/notes")))
        return snap

    def test_a_hostile_file_name_stays_inside_its_code_span(self):
        snap = self.hostile_rework()
        body = render(snap)
        row = next(line for line in section(body).split("\n") if line.startswith("| `docs/notes"))
        # The backtick becomes a quote, the pipe is escaped for the table, and the newline is a '?', so the row is
        # one table row with four cells and the name cannot leave its code span.
        self.assertTrue(row.startswith("| `docs/notes \\|'@\u2026' <b>x</b>?-->.md` | "), row)
        self.assertEqual(row.replace("\\|", "").count("|"), 5)
        self.assertNotIn("@acme-ops", body)
        self.assertEqual(flow.read_hidden_block(body)["repeated"]["rework"]["thisWeek"][0]["path"],
                         "docs/notes |`@\u2026` <b>x</b>?-->.md")

    def test_every_number_has_a_meaning_and_a_link(self):
        text = section(render(snapshot()[0]))
        self.assertIn("| Workflows failing again and again | 1 workflow | 0 workflows a week | \u2191 up (worse) |", text)
        self.assertIn("| Files changed again within 14 days (rework) | 60% (3 of 5 files) | 50% (2 of 4 weeks had data) |", text)
        self.assertIn("| `src/checkout/service.ts` | 4 | 1 | 0.8 | [#40](https://github.com/acme-co/acme-orders-web/pull/40),", text)
        self.assertIn("[run](https://github.com/acme-co/acme-orders-web/actions/runs/7146) (pull request "
                      "[#46](https://github.com/acme-co/acme-orders-web/pull/46))", text)
        self.assertIn("#repeated-issues-and-hotspots", text)

    def test_backslashes_and_bidi_controls_cannot_break_a_row(self):
        snap, _ = snapshot()
        pulls = base.by_number(snap["pulls"])
        names = ["src/back\\|slash.ts", "src/inv\u202eoice\u2066.txt\u2069", "src/line\u2028two\x85.ts"]
        for number in (40, 41):
            pulls[number]["files"]["paths"] += [flow.clean_path(n) for n in names]
        self.assertEqual(flow.clean_path(names[0]), "src/back\u2216|slash.ts")
        self.assertEqual(flow.clean_path(names[1]), "src/inv?oice?.txt?")
        self.assertEqual(flow.clean_path(names[2]), "src/line?two?.ts")
        text = section(render(snap))
        rows = [line for line in text.split("\n") if line.startswith("| `src/back") or line.startswith("| `src/inv")
                or line.startswith("| `src/line")]
        self.assertEqual(len(rows), 3)
        for row in rows:
            # Four cells: five pipes once the escaped pipes inside the code span are taken out.
            self.assertEqual(row.replace("\\|", "").count("|"), 5, row)
            self.assertNotIn("\\\\", row)
        for bad in ("\u202e", "\u2066", "\u2069", "\u2028", "\x85"):
            self.assertNotIn(bad, text)

    def test_a_cut_file_list_makes_the_week_partial(self):
        snap = copy.deepcopy(snapshot()[0])
        base.by_number(snap["pulls"])[35]["files"]["truncated"] = True
        rework = week(snap)["repeated"]["rework"]
        self.assertTrue(rework["partial"])
        self.assertIsNone(rework["ratePercent"]["thisWeek"])

    def test_a_full_page_is_cut_only_when_the_pull_request_changed_more(self):
        page = [{"filename": "f{}.ts".format(i)} for i in range(100)]
        gh = FakeGh({files_path(7): page})
        api = flow.Api(gh, 10)
        self.assertFalse(flow.file_list(api, REPO, 7, 100)["truncated"])
        self.assertTrue(flow.file_list(api, REPO, 7, 101)["truncated"])
        self.assertTrue(flow.file_list(api, REPO, 7, None)["truncated"])
        self.assertFalse(flow.file_list(api, REPO, 7, 99)["truncated"])

    def test_long_lists_are_capped(self):
        doc = week(self.hostile_rework())
        flow.cap_lists(doc, 1)
        self.assertEqual(len(doc["repeated"]["rework"]["thisWeek"]), 1)
        self.assertEqual(len(doc["repeated"]["recurringFailures"]["thisWeek"]), 1)

    def test_missing_delivery_data_leaves_the_section_out(self):
        doc = week({})
        self.assertIsNone(doc["repeated"])


if __name__ == "__main__":
    unittest.main()
