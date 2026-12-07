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
        self.assertEqual(codes(doc), ["fix-default-branch", "decide-stuck-pull-requests", "learn-from-reverts"])
        self.assertEqual([a["priority"] for a in doc["actions"]], [1, 2, 7])
        self.assertEqual(doc["actionsNotShown"], ["handle-new-findings", "close-dependency-updates", "check-delivery-drop"])
        self.assertEqual(doc["settings"]["actionRules"]["order"], [code for code, _, _, _ in flow.ACTION_RULES])

    def test_the_issue_lists_three_names_the_rest_and_says_the_order_is_eips_own(self):
        body, _ = render(history=base.HISTORY)
        text = actions_text(body)
        self.assertEqual(sum(1 for line in text.split("\n") if line[:3] in ("1. ", "2. ", "3. ")), 3)
        self.assertNotIn("\n4. ", text)
        self.assertIn("Priority 1 of 11 in EIP's own order; rule: Fix the failing default branch (`fix-default-branch`).", text)
        self.assertIn("3 more rules also triggered and are not shown, to keep the list to 3: Handle new EIP findings "
                      "(`handle-new-findings`); Merge or close old dependency updates (`close-dependency-updates`)", text)
        self.assertIn("**Get the default branch `main` passing again before merging more changes.**", text)
        self.assertIn("The order is EIP's own choice", text)
        self.assertLess(body.index("## Headline"), body.index("## Recommended actions"))
        self.assertLess(body.index("## Recommended actions"), body.index("## Delivery flow"))

    def test_each_action_names_its_trigger_value_and_links(self):
        actions = {a["code"]: a for a in week(history=base.HISTORY)["actions"]}
        stuck = actions["decide-stuck-pull-requests"]
        self.assertEqual(stuck["trigger"], {"value": 2, "threshold": 1, "unit": "pull requests"})
        self.assertIn("2 pull requests from the team, not drafts, have been open longer than 5 days; the oldest, #45, for "
                      "12.9 days, and nobody has reviewed it yet.", stuck["why"])
        self.assertEqual(stuck["do"], "Review, merge or close each pull request from the team that has been open longer than 5 days.")
        self.assertEqual([link["number"] for link in stuck["links"]], [45, 49], "drafts and outside pull requests are left out")
        branch = actions["fix-default-branch"]
        self.assertEqual(branch["do"], "Get the default branch main passing again before merging more changes.")
        self.assertEqual([link["url"] for link in branch["links"]],
                         [SERVER + "actions/runs/9002", SERVER + "actions/runs/7146", SERVER + "actions/runs/7241"])

    def test_a_recurring_failure_of_a_failing_default_branch_workflow_is_folded_in(self):
        doc = week(history=base.HISTORY)
        self.assertNotIn("fix-recurring-failure", codes(doc) + doc["actionsNotShown"])
        self.assertIn("; the workflow \"CI\" has also failed 3 times this week, on 2 pull requests and the default branch, "
                      "so it fails again and again (3 or more failures in at least 2 places, EIP's own choice).",
                      doc["actions"][0]["why"])

    def test_a_recurring_failure_of_another_workflow_keeps_its_own_action(self):
        snap = snapshot()[0]
        for run in snap["defaultBranchRuns"]:
            if run["workflow"] == "CI":
                run["workflow"] = "Deploy"
        doc = week(snap)
        self.assertEqual(codes(doc), ["fix-default-branch", "decide-stuck-pull-requests", "fix-recurring-failure"])
        recurring = doc["actions"][2]
        self.assertNotIn("has also failed", doc["actions"][0]["why"])
        self.assertEqual(recurring["trigger"], {"value": 3, "threshold": 3, "unit": "failed runs"})
        self.assertEqual([link["pullRequest"] for link in recurring["links"]], [None, 46, 41])
        self.assertIn("a workflow counts as failing again and again at 3 or more failures in at least 2 places (different "
                      "pull requests or the default branch), EIP's own choice", recurring["why"])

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
        doc["flow"]["_medianWorkingHours"] = 130.0
        doc["scores"]["delivery"]["deductions"].append({"rule": "ci-default-branch", "points": 10, "count": 6, "percent": 66.7})
        doc["blockages"]["defaultBranch"]["failing"][0]["workflow"] = "Deploy"  # so CI failing again and again has its own action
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
        self.assertEqual(actions["reduce-ci-failures"]["why"],
                         "Only 66.7% of this week's 6 finished runs on the default branch passed first time, under EIP's limit "
                         "of 85%; and only 50.0% of this week's 12 finished runs on pull requests passed first time, under "
                         "EIP's limit of 60%.")
        self.assertEqual(actions["reduce-ci-failures"]["trigger"], {"value": 66.7, "threshold": 85, "unit": "percent"},
                         "the trigger holds the first rate")
        self.assertEqual({link["where"] for link in actions["reduce-ci-failures"]["links"]}, {"default-branch", "pull-request"})
        self.assertEqual(actions["learn-from-reverts"]["links"][0]["number"], 38)
        findings = actions["handle-new-findings"]
        self.assertEqual([link["number"] for link in findings["links"]], [None, None, 41],
                         "the two how-to links, then only pull requests with new findings")
        self.assertEqual([link["url"] for link in findings["links"][:2]],
                         ["https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/baseline-decisions.md",
                          "https://github.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/baseline-decisions.md"
                          "#caller-template"])
        self.assertIn("where the finding id is in the Id column of the EIP comment; the commands work only once the repository "
                      "has turned on the opt-in baseline command workflow", findings["do"])
        self.assertIn("was 8.3 calendar days (130 working hours, Monday to Friday in UTC)", actions["shorten-cycle-time"]["why"])
        self.assertIn("\"/eip accept <finding id>\" (the finding is valid) or \"/eip dismiss <finding id> <reason>\"", findings["do"])
        cycle = actions["shorten-cycle-time"]
        self.assertEqual(cycle["do"], flow.STAGE_STEPS["pickup"])
        self.assertEqual(cycle["trigger"], {"value": 130.0, "threshold": 120, "unit": "working hours"})
        self.assertEqual(cycle["links"][0]["url"], flow.SWARMIA_URL)
        self.assertEqual(actions["close-dependency-updates"]["links"][0]["number"], 48)
        drop = actions["check-delivery-drop"]
        self.assertEqual(drop["trigger"], {"value": 15, "threshold": 15, "unit": "points"})
        self.assertEqual(drop["links"], [{"kind": "issue", "number": 70, "url": SERVER + "issues/70", "workflow": None,
                                          "where": None, "pullRequest": None, "title": None}])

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
                                   "learn-from-reverts": (1, [])})  # past the three entries of 1 week ago, so not read

    def test_the_issue_says_the_nth_week_running_with_links_to_the_reports(self):
        text = actions_text(render(history=STORED)[0])
        self.assertIn("Recommended for the 3rd week running: the reports [#70](" + SERVER + "issues/70), [#67](" + SERVER
                      + "issues/67) recommended it too.", text)
        self.assertIn("Recommended for the 2nd week running: the report [#70](" + SERVER + "issues/70) recommended it too.", text)

    def test_a_gap_ends_the_count(self):
        only_two_weeks_ago = [copy.deepcopy(i) for i in STORED if i["number"] == 67]
        doc = week(history=only_two_weeks_ago)
        self.assertEqual({a["code"]: a["weeksRunning"] for a in doc["actions"]},
                         {"fix-default-branch": 1, "decide-stuck-pull-requests": 1, "learn-from-reverts": 1})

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
    def hostile(self, workflow=HOSTILE_WORKFLOW):
        snap = snapshot()[0]
        for number in (38, 41, 45, 48, 49):
            by_number(snap["pulls"])[number]["title"] = HOSTILE_TITLE
        for run in snap["defaultBranchRuns"] + snap["quality"]["runs"]:
            if run.get("workflow") == "CI":
                run["workflow"] = workflow
        return snap

    def test_titles_never_reach_an_action_and_links_are_built_from_numbers(self):
        body, doc = render(self.hostile(), history=base.HISTORY)
        actions = json.dumps({"actions": doc["actions"]})
        for part in ("evil.example/x", "<script>", "Fix [it]", "--> `x`"):
            self.assertNotIn(part, actions)
        links = [link["url"] for action in doc["actions"] for link in action["links"] if link["kind"] != "doc"]
        self.assertTrue(links)
        self.assertTrue(all(url.startswith(SERVER) for url in links), links)

    def test_workflow_names_are_escaped_in_the_issue(self):
        body, doc = render(self.hostile(), history=base.HISTORY)
        text = actions_text(body)
        self.assertIn("CI [now](https://evil.example/run) @\u2026 <b>bold</b>", doc["actions"][0]["why"],
                      "the JSON keeps the name with mentions redacted, documented as untrusted")
        for part in ("](https://evil.example", "<b>", "@acme-ops"):
            self.assertNotIn(part, text)
        self.assertIn(escape("CI [now](https://evil.example/run) @\u2026 <b>bold</b>") + " run on the default branch](" + SERVER
                      + "actions/runs/9002)", text)
        self.assertEqual(flow.read_hidden_block(body), json.loads(json.dumps(doc)))

    def test_line_breaking_and_bidi_characters_in_workflow_and_branch_names_become_question_marks(self):
        snap = self.hostile(workflow="CI\u202enur\u2028x\x85y\u2066z\u200ea\u200fb\u061cc")
        snap["defaultBranch"] = "main\u202e`x` [y](https://evil.example)\u2029z"
        body, doc = render(snap, history=base.HISTORY)
        for character in ("\u202e", "\u2028", "\u2029", "\x85", "\u2066", "\u200e", "\u200f", "\u061c"):
            self.assertNotIn(character, body)
            self.assertNotIn(character, json.dumps(doc, ensure_ascii=False))
        self.assertEqual(doc["blockages"]["defaultBranch"]["name"], "main?`x` [y](https://evil.example)?z")
        self.assertIn("CI?nur?x?y?z?a?b?c", doc["actions"][0]["why"])
        text = actions_text(body)
        self.assertIn("**Get the default branch `main?'x' [y](https://evil.example)?z` passing again", text)
        self.assertEqual(flow.read_hidden_block(body), json.loads(json.dumps(doc)))


class LinkCapTests(unittest.TestCase):
    def many_stuck(self, count):
        snap = snapshot()[0]
        stuck = by_number(snap["pulls"])[45]
        for i in range(count):
            item = json.loads(json.dumps(stuck))
            item["number"] = 1000 + i
            snap["pulls"].append(item)
        return snap

    def test_a_capped_link_list_says_how_many_more_and_where(self):
        body, doc = render(self.many_stuck(30))
        stuck = next(a for a in doc["actions"] if a["code"] == "decide-stuck-pull-requests")
        self.assertEqual((len(stuck["links"]), stuck["linksNotShown"], stuck["trigger"]["value"]), (5, 27, 32))
        self.assertIn(", and 27 more under Blockages.", actions_text(body))

    def test_the_waiting_list_leaves_out_every_stuck_pull_request_not_only_the_first_20(self):
        snap = self.many_stuck(30)
        doc = flow.analyse(snap, base.hygiene(), flow.options_from())
        everything_stuck = {item["number"] for item in doc["blockages"]["stuck"]} | {1000 + i for i in range(30)}
        doc["scores"]["delivery"]["deductions"].append({"rule": "waiting-for-review", "points": 5, "count": 1})
        doc["blockages"]["waitingForReview"] = [dict(doc["blockages"]["stuck"][0], number=1029, longWait=True, waitingHours=40.0,
                                                     url=SERVER + "pull/1029")]
        doc["blockages"]["_stuckNumbers"] = sorted(everything_stuck)
        old = flow.MAX_ACTIONS
        try:
            flow.MAX_ACTIONS = len(flow.ACTION_RULES)
            waiting = next(a for a in flow.analyse_actions(doc, {})[0] if a["code"] == "review-waiting-pull-requests")
        finally:
            flow.MAX_ACTIONS = old
        self.assertEqual(waiting["links"], [], "#1029 is stuck (past the 20 listed), so it is not linked again")

    def test_partly_read_data_is_said(self):
        snap = snapshot()[0]
        snap["incomplete"] = ["open-list-truncated"]
        doc = week(snap)
        stuck = next(a for a in doc["actions"] if a["code"] == "decide-stuck-pull-requests")
        self.assertTrue(stuck["why"].startswith("At least 2 pull requests from the team"), stuck["why"])
        snap = snapshot()[0]
        for run in snap["defaultBranchRuns"]:
            if run["workflow"] == "CI":
                run["workflow"] = "Deploy"
        snap["incomplete"] = ["runs-list-truncated"]
        doc = week(snap)
        recurring = next(a for a in doc["actions"] if a["code"] == "fix-recurring-failure")
        self.assertIn("failed at least 3 times this week", recurring["why"])
        doc = week(history=base.HISTORY)
        doc["scores"]["delivery"]["deductions"].append({"rule": "cycle-time-slow", "points": 30, "count": 1})
        doc["flow"]["detailCoverage"] = {"merged": 3, "withDetail": 2}
        doc["quality"]["findings"]["coverage"].update(merged=3, withResults=2)
        old = flow.MAX_ACTIONS
        try:
            flow.MAX_ACTIONS = len(flow.ACTION_RULES)
            actions = {a["code"]: a for a in flow.analyse_actions(doc, {})[0]}
        finally:
            flow.MAX_ACTIONS = old
        self.assertIn("(from 2 of 3 merged pull requests read)", actions["shorten-cycle-time"]["why"])
        self.assertIn("(from 2 of 3 merged pull requests read)", actions["handle-new-findings"]["why"])


class LinkCountTests(unittest.TestCase):
    def every_action(self, doc):
        old = flow.MAX_ACTIONS
        try:
            flow.MAX_ACTIONS = len(flow.ACTION_RULES)
            return {a["code"]: a for a in flow.analyse_actions(doc, {})[0]}
        finally:
            flow.MAX_ACTIONS = old

    def test_a_recurring_failure_links_its_listed_runs_without_a_pointer(self):
        snap = snapshot()[0]
        for run in snap["defaultBranchRuns"]:
            if run["workflow"] == "CI":
                run["workflow"] = "Deploy"
        doc = week(snap)
        top = doc["repeated"]["recurringFailures"]["thisWeek"][0]
        top["failures"] = 9  # more failures than the five runs the section lists
        top["runs"] = top["runs"] * 2
        top["runs"] = top["runs"][:5]
        recurring = self.every_action(doc)["fix-recurring-failure"]
        self.assertEqual((len(recurring["links"]), recurring["linksNotShown"]), (5, 0),
                         "the section lists at most these runs, so there is no 'and N more'")

    def test_failed_ci_runs_count_every_failed_run_of_the_week(self):
        doc = week(history=base.HISTORY)
        doc["scores"]["delivery"]["deductions"].append({"rule": "ci-pull-requests", "points": 5, "count": 12, "percent": 50.0})
        doc["quality"]["ci"]["failedCount"] = 26
        ci = self.every_action(doc)["reduce-ci-failures"]
        self.assertEqual(ci["linksNotShown"], 26 - len(ci["links"]))
        body = "\n".join(flow.render_actions(dict(doc, actions=[ci], actionsNotShown=[]), escape, "DOCS"))
        self.assertIn("and {} more under Quality and stability.".format(26 - len(ci["links"])), body)

    def test_the_baseline_decisions_link_follows_the_docs_url(self):
        mirror = "https://git.example.org/acme-co/eip/blob/v1/reporting/repo-health/README.md"
        self.assertEqual(flow.decisions_url(mirror), "https://git.example.org/acme-co/eip/blob/v1/docs/baseline-decisions.md")
        snap = snapshot()[0]
        doc = flow.analyse(snap, base.hygiene(), dict(flow.options_from(), docs_url=mirror))
        doc["scores"]["delivery"]["deductions"] = [d for d in doc["scores"]["delivery"]["deductions"] if d["rule"] == "new-findings"]
        actions = self.every_action(doc)  # without a docs URL the default page is used
        self.assertTrue(actions["handle-new-findings"]["links"][0]["url"].startswith("https://github.com/IcodeNet/"))
        old = flow.MAX_ACTIONS
        try:
            flow.MAX_ACTIONS = len(flow.ACTION_RULES)
            shown = {a["code"]: a for a in flow.analyse_actions(doc, {}, mirror)[0]}
        finally:
            flow.MAX_ACTIONS = old
        self.assertEqual(shown["handle-new-findings"]["links"][1]["url"],
                         "https://git.example.org/acme-co/eip/blob/v1/docs/baseline-decisions.md#caller-template")


class SizeTests(unittest.TestCase):
    def test_the_worst_case_with_actions_stays_under_the_body_budget(self):
        snap = snapshot()[0]
        long_name = ("@<\U0001F600|`[" * 30)[:100]
        for run in snap["defaultBranchRuns"] + snap["quality"]["runs"]:
            run["workflow"] = long_name
        snap["defaultBranch"] = ("[`<@" * 70)[:255]
        stuck = by_number(snap["pulls"])[45]
        merged = by_number(snap["pulls"])[40]
        for i in range(300):
            for template, offset in ((stuck, 1000), (merged, 2000)):
                item = json.loads(json.dumps(template))
                item["number"] = offset + i
                item["title"] = ("@<\U0001F600|`[" * 30)[:120]
                snap["pulls"].append(item)
        body, doc = render(snap, history=STORED)
        self.assertEqual(len(doc["actions"]), 3)
        self.assertTrue(all(len(a["links"]) <= flow.MAX_ACTION_LINKS for a in doc["actions"]))
        self.assertLessEqual(len(body.encode("utf-8")), flow.BODY_BUDGET)
        self.assertEqual(flow.read_hidden_block(body), json.loads(json.dumps(doc)))

    @staticmethod
    def hostile_pulls(snap, count=300):
        stuck = by_number(snap["pulls"])[45]
        merged = by_number(snap["pulls"])[40]
        for i in range(count):
            for template, offset in ((stuck, 1000), (merged, 2000)):
                item = json.loads(json.dumps(template))
                item["number"] = offset + i
                item["title"] = ("@<\U0001F600|`[" * 30)[:120]
                snap["pulls"].append(item)
        return snap

    @staticmethod
    def ampersand_report(checks=None):
        """The file checks with each detail (or the first `checks` of them) 200 ampersands long: the longest detail the
        folded section shows, and each "&" becomes "&amp;" when escaped."""
        report = base.hygiene()
        every = [c for cat in report["categories"] for c in cat["checks"]]
        for c in every[:checks]:
            c["detail"] = "&" * 200
        return report

    def test_the_worst_case_with_long_file_check_details_stays_under_the_body_budget(self):
        snap = self.hostile_pulls(snapshot()[0])
        long_name = ("@<\U0001F600|`[" * 30)[:100]
        for run in snap["defaultBranchRuns"] + snap["quality"]["runs"]:
            run["workflow"] = long_name
        snap["defaultBranch"] = ("[`<@" * 70)[:255]
        body, doc = base.report_module.flow_report(self.ampersand_report(), snap, flow.options_from(), history=STORED)
        self.assertLessEqual(len(body.encode("utf-8")), flow.BODY_BUDGET)
        self.assertEqual(flow.read_hidden_block(body), json.loads(json.dumps(doc)))
        hygiene = body.split("\n## Repo hygiene\n")[1]
        self.assertEqual(hygiene.count("&amp;" * 200), 9, "every detail is escaped in full")
        self.assertLess(hygiene.index("</details>"), hygiene.index("<!-- eip-repo-health-week"))

    def test_long_file_check_details_can_stop_the_lists_at_two_or_one_entry(self):
        snap = self.hostile_pulls(snapshot()[0])
        body, doc = base.report_module.flow_report(base.hygiene(), snap, flow.options_from())
        self.assertEqual(doc["limits"]["listCap"], 2)
        self.assertLessEqual(len(body.encode("utf-8")), flow.BODY_BUDGET)
        body, doc = base.report_module.flow_report(self.ampersand_report(5), snap, flow.options_from())
        self.assertEqual(doc["limits"]["listCap"], 1)
        self.assertLessEqual(len(body.encode("utf-8")), flow.BODY_BUDGET)
        self.assertIn("| and ", body)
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
