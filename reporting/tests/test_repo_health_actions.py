"""Tests for the recommended actions of the weekly repo health report (reporting/repo-health/delivery_flow.py).

The week comes from the recorded REST replies in reporting/tests/fixtures/repo-health-flow/api.json (the invented
repository acme-co/acme-orders-web), where seven rules trigger. The earlier weeks come from
reporting/tests/fixtures/repo-health-flow/history-actions.json: the reports of 1, 2 and 4 weeks ago with stored action
codes (3 weeks ago has no report), each stored action holding hostile text, and a forged report by a person that claims
other actions.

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


base = load("test_delivery_flow_for_actions", HERE / "test_delivery_flow.py")
flow, snapshot, week, by_number, escape = base.flow, base.snapshot, base.week, base.by_number, base.escape
STORED = json.loads((HERE / "fixtures" / "repo-health-flow" / "history-actions.json").read_text(encoding="utf-8"))
SERVER = "https://github.com/acme-co/acme-orders-web/"
HOSTILE_TITLE = "Fix [it](https://evil.example/x) for @acme-ops <script>alert(1)</script> --> `x` | y"
HOSTILE_WORKFLOW = "CI [now](https://evil.example/run) @acme-ops <b>bold</b>"


def render(snap=None, history=None):
    snap = snap if snap is not None else snapshot()[0]
    return base.report_module.flow_report(base.hygiene(), snap, flow.options_from(), history=history)


def actions_text(body):
    return body[body.index("## Recommended actions"):body.index("## Delivery flow")]


def quiet_snapshot():
    """A week where no rule triggers: nothing open, the default branch passing, no workflow runs read."""
    snap = snapshot()[0]
    snap["pulls"] = [p for p in snap["pulls"] if p["state"] == "merged"]
    snap["defaultBranchRuns"] = [r for r in snap["defaultBranchRuns"] if r["workflow"] == "Docs"]
    snap["quality"] = None
    by_number(snap["pulls"])[38]["title"] = "Tidy the README"
    return snap


def codes(doc):
    return [a["code"] for a in doc["actions"]]


class NoActionTests(unittest.TestCase):
    def test_a_quiet_week_says_no_action_stands_out(self):
        body, doc = render(quiet_snapshot())
        self.assertEqual((doc["actions"], doc["actionsNotShown"]), ([], []))
        self.assertIn("No action stands out this week: none of [the action rules]", actions_text(body))
        self.assertEqual(len(doc["headline"]), 3)

    def test_missing_delivery_data_recommends_nothing_and_says_why(self):
        body, doc = render({})
        self.assertEqual(doc["actions"], [])
        self.assertIn("Not worked out this week, because the delivery data is missing: the delivery data was not collected",
                      actions_text(body))

    def test_stored_actions_alone_never_bring_an_action_back(self):
        doc = week(quiet_snapshot(), history=STORED)
        self.assertEqual(doc["actions"], [], "a problem that is gone is not repeated, whatever earlier reports said")


class RankingTests(unittest.TestCase):
    def test_more_than_three_triggered_shows_the_three_highest_priorities(self):
        doc = week(history=base.HISTORY)
        self.assertEqual(codes(doc), ["fix-default-branch", "decide-stuck-pull-requests", "fix-recurring-failure"])
        self.assertEqual([a["priority"] for a in doc["actions"]], [1, 2, 4])
        self.assertEqual(doc["actionsNotShown"], ["learn-from-reverts", "handle-new-findings", "close-dependency-updates",
                                                  "check-delivery-drop"])
        self.assertEqual(doc["settings"]["actionRules"]["order"], [code for code, _, _, _ in flow.ACTION_RULES])

    def test_the_issue_lists_three_names_the_rest_and_says_the_order_is_eips_own(self):
        body, _ = render(history=base.HISTORY)
        text = actions_text(body)
        self.assertEqual(sum(1 for line in text.split("\n") if line[:3] in ("1. ", "2. ", "3. ")), 3)
        self.assertNotIn("\n4. ", text)
        self.assertIn("Priority 1 of 11 in EIP's own order; rule: Fix the failing default branch (`fix-default-branch`).", text)
        self.assertIn("4 more rules also triggered and are not shown, to keep the list to 3: Learn from reverted changes "
                      "(`learn-from-reverts`); Handle new EIP findings (`handle-new-findings`)", text)
        self.assertIn("The order is EIP's own choice", text)
        self.assertLess(body.index("## Headline"), body.index("## Recommended actions"))
        self.assertLess(body.index("## Recommended actions"), body.index("## Delivery flow"))

    def test_each_action_names_its_trigger_value_and_links(self):
        actions = {a["code"]: a for a in week(history=base.HISTORY)["actions"]}
        stuck = actions["decide-stuck-pull-requests"]
        self.assertEqual(stuck["trigger"], {"value": 2, "threshold": 1, "unit": "pull requests"})
        self.assertIn("2 pull requests from the team, not drafts, have been open longer than 5 days; the oldest, #45, for "
                      "12.9 days: nobody has reviewed it yet.", stuck["why"])
        self.assertEqual([link["number"] for link in stuck["links"]], [45, 49], "drafts and outside pull requests are left out")
        branch = actions["fix-default-branch"]
        self.assertEqual(branch["do"], "Get the default branch main passing again before merging more changes.")
        self.assertEqual(branch["links"][0]["url"], SERVER + "actions/runs/9002")
        recurring = actions["fix-recurring-failure"]
        self.assertEqual(recurring["trigger"], {"value": 3, "threshold": 3, "unit": "failed runs"})
        self.assertEqual([link["pullRequest"] for link in recurring["links"]], [None, 46, 41])

    def test_every_rule_triggers_on_its_own_number(self):
        doc = week(history=base.HISTORY)
        doc["scores"]["delivery"]["deductions"] += [
            {"rule": "waiting-for-review", "points": 5, "count": 1},
            {"rule": "flaky-runs", "points": 5, "count": 3, "percent": 4.5},
            {"rule": "ci-pull-requests", "points": 5, "count": 12, "percent": 50.0},
            {"rule": "cycle-time-slow", "points": 30, "count": 1}]
        doc["blockages"]["waitingForReview"] = [dict(doc["blockages"]["waitingForReview"][0], number=52, longWait=True,
                                                     external=False, waitingHours=30.0, url=SERVER + "pull/52")]
        doc["flow"]["cycleTimeHours"]["total"]["thisWeek"] = 200.0
        doc["flow"]["cycleTimeHours"]["pickup"]["thisWeek"] = 150.0
        shown, hidden = flow.analyse_actions(doc, {})
        every = shown + [None] * len(hidden)
        self.assertEqual(len(every), len(flow.ACTION_RULES), "every rule triggered once")
        self.assertEqual(codes({"actions": shown}) + hidden, [code for code, _, _, _ in flow.ACTION_RULES])
        old = flow.MAX_ACTIONS
        try:
            flow.MAX_ACTIONS = len(flow.ACTION_RULES)
            actions = {a["code"]: a for a in flow.analyse_actions(doc, {})[0]}
        finally:
            flow.MAX_ACTIONS = old
        self.assertEqual(actions["review-waiting-pull-requests"]["links"][0]["number"], 52)
        self.assertIn("the longest has waited 30 hours", actions["review-waiting-pull-requests"]["why"])
        self.assertEqual(actions["fix-flaky-runs"]["trigger"], {"value": 4.5, "threshold": 2, "unit": "percent"})
        self.assertIn("Only 50.0% of this week's 12 finished runs on pull requests passed first time, under EIP's limit of 60%.",
                      actions["reduce-ci-failures"]["why"])
        self.assertEqual(actions["learn-from-reverts"]["links"][0]["number"], 38)
        self.assertEqual([link["number"] for link in actions["handle-new-findings"]["links"]], [41], "only pull requests with new findings")
        self.assertEqual(actions["shorten-cycle-time"]["do"], "Shorten the waiting for a first review stage, the longest part of "
                                                              "this week's cycle time.")
        self.assertEqual(actions["close-dependency-updates"]["links"][0]["number"], 48)
        drop = actions["check-delivery-drop"]
        self.assertEqual(drop["trigger"], {"value": 15, "threshold": 15, "unit": "points"})
        self.assertEqual(drop["links"], [{"kind": "issue", "number": 70, "url": SERVER + "issues/70", "workflow": None,
                                          "where": None, "pullRequest": None}])

    def test_the_delivery_drop_needs_two_earlier_reports_and_15_points(self):
        doc = week(history=base.HISTORY)
        trend = doc["scores"]["delivery"]["trend"]
        for average, weeks, expected in ((72.0, 3, False), (73.0, 1, False), (73.0, 2, True)):
            trend.update(average=average, averageWeeks=weeks)
            shown, hidden = flow.analyse_actions(doc, {})
            self.assertEqual("check-delivery-drop" in hidden, expected, (average, weeks))


class PersistenceTests(unittest.TestCase):
    def test_an_action_shown_in_the_weeks_before_says_for_how_many_weeks_running(self):
        doc = week(history=STORED)
        self.assertEqual(doc["history"]["skipped"], {"not-the-workflow": 1})
        running = {a["code"]: (a["weeksRunning"], [i["number"] for i in a["earlierIssues"]]) for a in doc["actions"]}
        self.assertEqual(running, {"fix-default-branch": (3, [70, 67]),
                                   "decide-stuck-pull-requests": (2, [70]),  # 2 weeks ago did not show it: the count stops
                                   "fix-recurring-failure": (2, [70])})

    def test_the_issue_says_the_nth_week_running_with_links_to_the_reports(self):
        text = actions_text(render(history=STORED)[0])
        self.assertIn("Recommended for the 3rd week running: the reports [#70](" + SERVER + "issues/70), [#67](" + SERVER
                      + "issues/67) recommended it too.", text)
        self.assertIn("Recommended for the 2nd week running: the report [#70](" + SERVER + "issues/70) recommended it too.", text)

    def test_a_gap_ends_the_count(self):
        only_two_weeks_ago = [copy.deepcopy(i) for i in STORED if i["number"] == 67]
        doc = week(history=only_two_weeks_ago)
        self.assertEqual({a["code"]: a["weeksRunning"] for a in doc["actions"]},
                         {"fix-default-branch": 1, "decide-stuck-pull-requests": 1, "fix-recurring-failure": 1})

    def test_reports_written_before_the_actions_give_no_count(self):
        self.assertEqual({a["weeksRunning"] for a in week(history=base.HISTORY)["actions"]}, {1})

    def test_only_known_codes_of_the_first_three_entries_are_read_and_no_stored_text(self):
        values = flow.stored_values(flow.block_of(next(i for i in STORED if i["number"] == 67)["body"]))
        self.assertEqual(values["actions"], frozenset({"fix-default-branch"}))
        values = flow.stored_values(flow.block_of(next(i for i in STORED if i["number"] == 70)["body"]))
        self.assertNotIn("learn-from-reverts", values["actions"], "a fourth entry is past what a report shows")
        body, doc = render(history=STORED)
        for text in ("example.invalid", "click here", "acme-ops", "forged text", "rm -rf"):
            self.assertNotIn(text, body)
            self.assertNotIn(text, json.dumps(doc))


class HostileTextTests(unittest.TestCase):
    def hostile(self):
        snap = snapshot()[0]
        for number in (38, 41, 45, 48, 49):
            by_number(snap["pulls"])[number]["title"] = HOSTILE_TITLE
        for run in snap["defaultBranchRuns"] + snap["quality"]["runs"]:
            if run.get("workflow") == "CI":
                run["workflow"] = HOSTILE_WORKFLOW
        return snap

    def test_titles_never_reach_an_action_and_links_are_built_from_numbers(self):
        body, doc = render(self.hostile(), history=base.HISTORY)
        actions = json.dumps({"actions": doc["actions"]})
        for part in ("evil.example/x", "<script>", "Fix [it]", "--> `x`"):
            self.assertNotIn(part, actions)
        links = [link["url"] for action in doc["actions"] for link in action["links"]]
        self.assertTrue(links)
        self.assertTrue(all(url.startswith(SERVER) for url in links), links)

    def test_workflow_names_are_escaped_in_the_issue(self):
        body, doc = render(self.hostile(), history=base.HISTORY)
        text = actions_text(body)
        self.assertIn(HOSTILE_WORKFLOW, doc["actions"][2]["do"], "the JSON keeps the raw name, documented as untrusted")
        for part in ("](https://evil.example", "<b>", "@acme-ops", "<script>"):
            self.assertNotIn(part, text)
        self.assertIn(escape(HOSTILE_WORKFLOW) + " run on the default branch](" + SERVER + "actions/runs/9002)", text)
        self.assertEqual(flow.read_hidden_block(body), json.loads(json.dumps(doc)))


class SchemaTests(unittest.TestCase):
    def test_documents_with_actions_validate(self):
        schema = json.loads(base.SCHEMA_FILE.read_text(encoding="utf-8"))
        for name, doc in {"stored actions": week(history=STORED), "quiet week": week(quiet_snapshot()),
                          "missing data": week({}, history=STORED)}.items():
            with self.subTest(document=name):
                self.assertEqual(base.validate(schema, schema, json.loads(json.dumps(doc))), [])


if __name__ == "__main__":
    unittest.main()
