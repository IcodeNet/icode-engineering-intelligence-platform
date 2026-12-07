"""Tests for the folded Repo hygiene section and the "not applicable" file checks of the weekly repo health report.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import importlib.util
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[2]
REPO_HEALTH = ROOT / "reporting" / "repo-health"
FIXTURE = ROOT / "reporting" / "tests" / "fixtures" / "acme-orders-web"
SCHEMA = json.loads((ROOT / "schemas" / "repo-health-week.schema.json").read_text(encoding="utf-8"))


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


report_module = load("default_report", REPO_HEALTH / "default_report.py")
flow = load("delivery_flow", REPO_HEALTH / "delivery_flow.py")
escape = load("eip_markdown", ROOT / ".github" / "scripts" / "eip_markdown.py").md_escape
tests = load("test_delivery_flow", ROOT / "reporting" / "tests" / "test_delivery_flow.py")


def statuses(report):
    return {c["id"]: c["status"] for cat in report["categories"] for c in cat["checks"]}


def scores(report):
    return {c["id"]: c["score"] for c in report["categories"]}


def week(report, snap=None):
    return flow.analyse(snap if snap is not None else tests.snapshot()[0], report, flow.options_from())


def body(report, snap=None):
    return report_module.flow_report(report, snap if snap is not None else tests.snapshot()[0], flow.options_from())


def run_cli(*args):
    return subprocess.run([sys.executable, "-I", str(REPO_HEALTH / "default_report.py"), "--repo", str(FIXTURE), *args],
                          capture_output=True, text=True, check=False)


class ParseTests(unittest.TestCase):
    def test_default_none_and_lists_from_the_allow_list(self):
        parse = report_module.parse_not_applicable
        self.assertEqual(parse(""), "default")
        self.assertEqual(parse(None), "default")
        self.assertEqual(parse("default"), "default")
        self.assertEqual(parse("none"), "none")
        self.assertEqual(parse("license,codeowners"), ("license", "codeowners"))
        self.assertEqual(parse(" security , todos "), ("security", "todos"))
        self.assertEqual(parse(",".join(report_module.NOT_APPLICABLE_IDS)), report_module.NOT_APPLICABLE_IDS)

    def test_an_unknown_repeated_or_malformed_check_id_is_refused(self):
        for value in ("licence", "LICENSE", "license,", ",license", "license,,todos", "license,license", "all",
                      "default,security", "none,license", "license;id", "license\ncodeowners", "license\tcodeowners",
                      "x" * 201, "<b>readme</b>", "@team"):
            with self.assertRaises(report_module.SettingError, msg=repr(value)):
                report_module.parse_not_applicable(value)

    def test_the_command_line_refuses_an_unknown_check_id_and_prints_no_report(self):
        result = run_cli("--not-applicable", "licence", "--format", "json")
        self.assertEqual(result.returncode, 2)
        self.assertEqual(result.stdout, "")
        self.assertIn("not on the allow-list", result.stderr)

    def test_the_lists_in_both_modules_agree(self):
        self.assertEqual(report_module.NOT_APPLICABLE_IDS, flow.NOT_APPLICABLE_IDS)
        self.assertEqual(report_module.PRIVATE_DEFAULT, flow.PRIVATE_DEFAULT)
        ids = [c["id"] for cat in report_module.build(FIXTURE)["categories"] for c in cat["checks"]]
        self.assertEqual(tuple(ids), report_module.NOT_APPLICABLE_IDS, "every check id is on the allow-list, in report order")


class PublicAndPrivateTests(unittest.TestCase):
    def test_a_public_repository_counts_every_check(self):
        report = report_module.build(FIXTURE, "default", False)
        self.assertNotIn("not-applicable", statuses(report).values())
        self.assertEqual(report["score"], 69)
        self.assertEqual(report["notApplicable"], [])
        self.assertIn("GitHub reports this repository as public, so every check applies.",
                      report_module.hygiene_section(report, escape, "https://docs"))

    def test_an_unknown_private_flag_counts_every_check(self):
        report = report_module.build(FIXTURE, "default", None)
        self.assertEqual(report["score"], 69)
        self.assertIn("could not be read this week", report_module.hygiene_section(report, escape, "https://docs"))

    def test_a_private_repository_leaves_out_license_and_codeowners(self):
        report = report_module.build(FIXTURE, "default", True)
        marked = {cid for cid, status in statuses(report).items() if status == "not-applicable"}
        self.assertEqual(marked, {"license", "codeowners"})
        self.assertEqual(scores(report)["documentation"], 50)  # README passes, SECURITY.md fails
        self.assertEqual(report["score"], 75)  # (50 + 50 + 100 + 100) / 4
        doc = week(report)
        self.assertIs(doc["hygiene"]["private"], True)
        self.assertEqual(doc["hygiene"]["checks"], 7)
        self.assertEqual(doc["hygiene"]["failing"], 2)
        self.assertEqual([(n["id"], n["reason"]) for n in doc["hygiene"]["notApplicable"]],
                         [("license", "private-repository"), ("codeowners", "private-repository")])
        self.assertEqual(doc["settings"]["notApplicable"]["setting"], "default")
        self.assertEqual(doc["scores"]["hygiene"]["score"], 75)

    def test_the_private_flag_comes_from_the_snapshot(self):
        snap, _ = tests.snapshot()
        self.assertIs(snap["private"], False)
        api = json.loads(json.dumps(tests.API))
        api["repos/acme-co/acme-orders-web"]["private"] = True
        private, _ = tests.snapshot(gh=tests.FakeGh(api))
        self.assertIs(private["private"], True)
        api["repos/acme-co/acme-orders-web"]["private"] = "yes"
        self.assertIsNone(tests.snapshot(gh=tests.FakeGh(api))[0]["private"], "only a true or false is kept")
        self.assertIs(report_module.snapshot_private(private, flow), True)
        self.assertIsNone(report_module.snapshot_private(dict(private, schema="other"), flow))
        self.assertIsNone(report_module.snapshot_private(None, flow))

    def test_the_command_line_reads_the_private_flag_and_the_setting(self):
        api = json.loads(json.dumps(tests.API))
        api["repos/acme-co/acme-orders-web"]["private"] = True
        snap, _ = tests.snapshot(gh=tests.FakeGh(api))
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp) / "snapshot.json"
            path.write_text(json.dumps(snap), encoding="utf-8")
            out = pathlib.Path(tmp) / "week.json"
            result = run_cli("--flow-snapshot", str(path), "--week-json", str(out))
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("hygiene 75/100)", result.stdout.split("\n")[0])
            self.assertEqual(len(json.loads(out.read_text(encoding="utf-8"))["hygiene"]["notApplicable"]), 2)
            result = run_cli("--flow-snapshot", str(path), "--week-json", str(out), "--not-applicable", "none")
            self.assertIn("hygiene 69/100)", result.stdout.split("\n")[0])
            self.assertEqual(json.loads(out.read_text(encoding="utf-8"))["settings"]["notApplicable"]["setting"], "none")


class PrivateArgumentTests(unittest.TestCase):
    """--private gives the flag without a snapshot, for the dashboard issue's JSON report."""

    def marked(self, *args):
        result = run_cli("--format", "json", *args)
        self.assertEqual(result.returncode, 0, result.stderr)
        report = json.loads(result.stdout)
        return report["private"], sorted(n["id"] for n in report["notApplicable"]), report["score"]

    def test_true_false_unknown_and_empty(self):
        self.assertEqual(self.marked("--private", "true"), (True, ["codeowners", "license"], 75))
        self.assertEqual(self.marked("--private", "false"), (False, [], 69))
        self.assertEqual(self.marked("--private", "unknown"), (None, [], 69))
        self.assertEqual(self.marked("--private", ""), (None, [], 69))
        self.assertEqual(self.marked(), (None, [], 69))

    def test_the_setting_still_wins_over_the_private_default(self):
        self.assertEqual(self.marked("--private", "true", "--not-applicable", "none"), (True, [], 69))
        self.assertEqual(self.marked("--private", "false", "--not-applicable", "license")[1], ["license"])

    def test_a_bad_value_and_a_snapshot_are_refused(self):
        for args in (("--private", "yes"), ("--private", "True"), ("--private", "true", "--flow-snapshot", "x.json"),
                     ("--private", "unknown", "--flow-snapshot", "x.json"), ("--private", "", "--flow-snapshot", "x.json")):
            result = run_cli(*args)
            self.assertEqual(result.returncode, 2, args)
            self.assertEqual(result.stdout, "")


class SettingTests(unittest.TestCase):
    def test_none_opts_license_and_codeowners_back_in_for_a_private_repository(self):
        report = report_module.build(FIXTURE, "none", True)
        self.assertNotIn("not-applicable", statuses(report).values())
        self.assertEqual(report["score"], 69)
        self.assertIn("setting is `none`, so every check applies", report_module.hygiene_section(report, escape, "https://docs"))

    def test_a_list_opts_checks_out_in_a_public_repository(self):
        report = report_module.build(FIXTURE, ("security", "pinned"), False)
        marked = {cid for cid, status in statuses(report).items() if status == "not-applicable"}
        self.assertEqual(marked, {"security", "pinned"})
        self.assertEqual(scores(report), {"documentation": 33, "ci": 100, "testing": 100, "hygiene": 100})
        self.assertEqual(report["score"], 83)  # (33 + 100 + 100 + 100) / 4 = 83.25
        doc = week(report)
        self.assertEqual(doc["settings"]["notApplicable"]["setting"], "list")
        self.assertEqual(doc["settings"]["notApplicable"]["checks"], ["security", "pinned"])
        self.assertEqual({n["reason"] for n in doc["hygiene"]["notApplicable"]}, {"setting"})
        section = report_module.hygiene_section(report, escape, "https://docs")
        self.assertIn("lists the checks that do not apply here: SECURITY.md present (`security`), Third-party actions pinned "
                      "to full SHAs (`pinned`).", section)
        self.assertIn("| SECURITY.md present | not applicable | the workflow's `not-applicable` setting marks", section)

    def test_a_list_replaces_the_private_default(self):
        report = report_module.build(FIXTURE, ("security",), True)
        marked = {cid for cid, status in statuses(report).items() if status == "not-applicable"}
        self.assertEqual(marked, {"security"}, "license and codeowners count again unless they are listed")

    def test_every_check_not_applicable(self):
        report = report_module.build(FIXTURE, report_module.NOT_APPLICABLE_IDS, False)
        self.assertEqual(set(statuses(report).values()), {"not-applicable"})
        self.assertIsNone(report["score"])
        self.assertEqual(set(scores(report).values()), {None})
        text, doc = body(report)
        self.assertEqual(text.split("\n")[0], "# Repo health: acme-orders-web (delivery 58/100, hygiene n/a)")
        self.assertIsNone(doc["scores"]["hygiene"]["score"])
        self.assertIsNone(doc["scores"]["hygiene"]["light"])
        self.assertEqual(doc["hygiene"]["checks"], 0)
        self.assertEqual(len(doc["hygiene"]["notApplicable"]), 9)
        self.assertEqual(len(doc["headline"]), 3)
        self.assertEqual(doc["headline"][2], "Repo hygiene is not scored this week: the team marked every file check not "
                                             "applicable in the workflow's not-applicable setting.")
        self.assertIn("Repo hygiene: not scored, because no file check applies, 9 not applicable", text)


class NoApplicableCheckTests(unittest.TestCase):
    def test_skipped_and_not_applicable_checks_only_do_not_say_every_check_is_not_applicable(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = pathlib.Path(tmp) / "acme-orders-web"
            shutil.copytree(FIXTURE, repo)
            shutil.rmtree(repo / ".github" / "workflows")  # the pinned actions check is then skipped
            ids = tuple(i for i in report_module.NOT_APPLICABLE_IDS if i != "pinned")
            report = report_module.build(repo, ids, False)
        self.assertEqual(statuses(report)["pinned"], "skipped")
        self.assertIsNone(report["score"])
        doc = week(report)
        self.assertEqual(doc["hygiene"]["skipped"], 1)
        self.assertNotIn("every file check", doc["headline"][2])
        self.assertTrue(doc["headline"][2].startswith("Repo hygiene is not scored this week: no file check applies; README, "))
        self.assertTrue(doc["headline"][2].endswith(", and the pinned actions check could not run."))
        self.assertIn("not scored, because no file check applies and the pinned actions check could not run, 8 not applicable",
                      report_module.hygiene_summary(report))
        self.assertEqual(len(doc["headline"]), 3)


class TrendSetupTests(unittest.TestCase):
    """Repo hygiene is compared only with earlier weeks scored over the same checks."""

    def stored(self, version, marked):
        doc = {"schemaVersion": version, "scores": {"hygiene": {"score": 69}}}
        if marked is not None:
            doc["hygiene"] = {"notApplicable": marked}
        return flow.stored_values(doc)

    def test_the_setup_of_a_stored_week(self):
        self.assertEqual(self.stored("1.4", None)["hygieneSetup"], frozenset(), "before 1.5 no check could be marked")
        self.assertEqual(self.stored("1.5", [])["hygieneSetup"], frozenset())
        self.assertEqual(self.stored("1.5", [{"id": "license"}, {"id": "codeowners"}])["hygieneSetup"],
                         frozenset({"license", "codeowners"}))
        self.assertNotIn("hygieneSetup", self.stored("1.5", None))
        self.assertNotIn("hygieneSetup", self.stored("1.5", [{"id": "<b>"}]))
        self.assertNotIn("hygieneSetup", self.stored("1.6", "license"))

    def fill(self, report, stored):
        doc = week(report)
        doc["history"] = {"available": True}
        flow.fill_from_history(doc, stored)
        return doc

    def test_weeks_with_another_setup_are_left_out_of_the_hygiene_average(self):
        old = self.stored("1.4", None)  # an earlier report, before 1.5: every check counted
        same = self.stored("1.5", [{"id": "license"}, {"id": "codeowners"}])
        unknown = self.stored("1.5", None)
        stored = {1: dict(old, **{"scores.hygiene": 69}), 2: dict(same, **{"scores.hygiene": 80}),
                  3: dict(unknown, **{"scores.hygiene": 10})}
        doc = self.fill(report_module.build(FIXTURE, "default", True), stored)
        trend = doc["scores"]["hygiene"]["trend"]
        self.assertEqual((trend["average"], trend["averageWeeks"]), (80, 1))
        self.assertEqual(doc["history"]["hygieneDifferentSetupWeeks"], 2)
        public = self.fill(report_module.build(FIXTURE, "default", False), stored)
        self.assertEqual((public["scores"]["hygiene"]["trend"]["average"], public["history"]["hygieneDifferentSetupWeeks"]), (69, 2))

    def test_the_trend_note_says_how_many_weeks_were_left_out(self):
        snap = tests.snapshot()[0]
        report = report_module.build(FIXTURE, "default", True)
        text, doc = report_module.flow_report(report, snap, flow.options_from(), history=tests.HISTORY)
        # The fixture's earlier reports are before 1.5, so every check counted: none is compared with a private week.
        self.assertEqual(doc["history"]["hygieneDifferentSetupWeeks"], 3)
        self.assertIsNone(doc["scores"]["hygiene"]["trend"]["average"])
        self.assertIn("The Repo hygiene average leaves out 3 earlier weeks scored with a different set of checks marked "
                      "not applicable, so it compares like with like.", text)
        row = next(line for line in text.split("\n") if line.startswith("| Repo hygiene |"))
        self.assertIn("| no earlier week scored over the same checks (3 left out; see the note below) |", row)
        self.assertEqual(len(doc["headline"]), 3)
        public, public_doc = report_module.flow_report(report_module.build(FIXTURE, "default", False), snap, flow.options_from(),
                                                       history=tests.HISTORY)
        self.assertEqual(public_doc["history"]["hygieneDifferentSetupWeeks"], 0)
        self.assertEqual(public_doc["scores"]["hygiene"]["trend"]["average"], 65)
        self.assertNotIn("Repo hygiene average leaves out", public)
        row = next(line for line in public.split("\n") if line.startswith("| Repo hygiene |"))
        self.assertIn("| 65/100 (3 of 4 earlier weeks scored over the same checks) |", row)
        delivery = next(line for line in public.split("\n") if line.startswith("| Delivery health |"))
        self.assertIn("(3 of 4 earlier weekly reports found)", delivery)


class ScoreTests(unittest.TestCase):
    def test_a_category_score_counts_only_the_checks_that_apply(self):
        score = report_module.category_score
        check = lambda status: {"status": status}
        self.assertEqual(score([check("pass"), check("fail"), check("not-applicable")]), 50)
        self.assertEqual(score([check("pass"), check("skipped"), check("not-applicable")]), 100)
        self.assertEqual(score([check("fail"), check("not-applicable")]), 0)
        self.assertIsNone(score([check("not-applicable"), check("skipped")]))
        self.assertEqual(score([check("pass"), check("pass"), check("fail")]), 67)

    def test_a_category_without_applicable_checks_is_left_out_of_the_mean(self):
        report = report_module.build(FIXTURE, ("readme", "license", "codeowners", "security"), False)
        self.assertIsNone(scores(report)["documentation"])
        self.assertEqual(report["score"], 83)  # (50 + 100 + 100) / 3 = 83.3, not (0 + 50 + 100 + 100) / 4
        section = report_module.hygiene_section(report, escape, "https://docs")
        self.assertIn("| Documentation | n/a |", section)
        self.assertIn("### Documentation: n/a", section)
        self.assertIn("Repo hygiene is the mean of these category scores, 83/100.", section)

    def test_a_check_marked_not_applicable_never_lowers_the_score(self):
        base = report_module.build(FIXTURE, "none", False)["score"]
        for cid in report_module.NOT_APPLICABLE_IDS:
            report = report_module.build(FIXTURE, (cid,), False)
            status = next(c["status"] for cat in base_categories() for c in cat["checks"] if c["id"] == cid)
            if status == "fail":
                self.assertGreaterEqual(report["score"], base, cid)


def base_categories():
    return report_module.build(FIXTURE, "none", False)["categories"]


class SectionAndHeadlineTests(unittest.TestCase):
    def test_the_file_checks_are_folded_at_the_end_with_a_one_line_summary(self):
        text, doc = body(report_module.build(FIXTURE, "default", True))
        hygiene = text.split("\n## Repo hygiene\n")[1]
        self.assertTrue(text.index("## How the scores are worked out") < text.index("## Repo hygiene"))
        lines = hygiene.split("\n")
        self.assertEqual(lines[1], "<details><summary>\U0001F7E1 Repo hygiene 75/100 (amber): 2 of 7 file checks fail, "
                                   "2 not applicable (select to open each check)</summary>")
        self.assertLess(hygiene.index("</details>"), hygiene.index("<!-- eip-repo-health-week"))
        self.assertEqual(flow.read_hidden_block(text), json.loads(json.dumps(doc)))
        self.assertIn("| LICENSE present | not applicable | the repository is private, so by EIP's default", hygiene)
        self.assertIn("[not applicable checks](", hygiene)

    def test_the_headline_stays_three_sentences_and_names_the_reason(self):
        doc = week(report_module.build(FIXTURE, "default", True))
        self.assertEqual(len(doc["headline"]), 3)
        self.assertEqual(doc["headline"][2], "Repo hygiene is 75/100 (amber): 2 of 7 file checks fail, most in Documentation "
                                             "(50/100); LICENSE and CODEOWNERS are not applicable, because the repository is private; the "
                                             "folded Repo hygiene section at the end lists them.")
        self.assertEqual(doc["headline"][2].count(". "), 0)
        passing = week(report_module.build(FIXTURE, ("license", "codeowners", "security", "pinned"), False))
        self.assertEqual(passing["headline"][2], "Repo hygiene is 100/100 (green): all 5 file checks pass; LICENSE, CODEOWNERS, "
                                                 "SECURITY.md and the pinned actions check are not applicable, because the team "
                                                 "marked them not applicable in the workflow's not-applicable setting.")
        one = week(report_module.build(FIXTURE, ("license",), False))
        self.assertIn("; LICENSE is not applicable, because the team marked it not applicable", one["headline"][2])
        markdown = flow.headline(passing, markdown=True, escape=escape)[2]
        self.assertIn("in the workflow's `not-applicable` setting.", markdown)
        for doc in (passing, one, week(report_module.build(FIXTURE, report_module.NOT_APPLICABLE_IDS, False))):
            self.assertEqual(len(doc["headline"]), 3)
            self.assertEqual(doc["headline"][2].count(". "), 0, "one sentence")

    def test_a_hostile_file_name_is_cut_and_escaped_in_the_folded_section(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = pathlib.Path(tmp) / "acme-orders-web"
            shutil.copytree(FIXTURE, repo)
            folder = repo / ("y" * 100) / ("z" * 100)
            folder.mkdir(parents=True)
            (folder / "big-@team-<!--x-->|[a](http:..evil)").write_bytes(b"x" * (1024 * 1024 + 1))
            report = report_module.build(repo, "default", False)
            section = report_module.hygiene_section(report, escape, "https://docs")
        row = next(line for line in section.split("\n") if line.startswith("| No files over 1 MB |"))
        self.assertNotIn("@team", row)
        self.assertNotIn("<!--", row)
        self.assertNotIn("](", row)
        self.assertIn("…", row, "a long detail is cut")
        self.assertEqual(row.count(" | "), 2, "the detail stays in its cell")

    def test_the_documents_follow_the_schema(self):
        for report in (report_module.build(FIXTURE, "default", True), report_module.build(FIXTURE, ("todos",), False),
                       report_module.build(FIXTURE, report_module.NOT_APPLICABLE_IDS, False)):
            doc = json.loads(json.dumps(week(report)))
            self.assertEqual(tests.validate(SCHEMA, SCHEMA, doc), [])
            self.assertEqual(doc["schemaVersion"], "1.5")
        pattern = SCHEMA["properties"]["hygiene"]["properties"]["notApplicable"]["items"]["properties"]["reason"]["pattern"]
        self.assertEqual(pattern, "^(" + "|".join(report_module.NOT_APPLICABLE_REASONS) + ")$")


if __name__ == "__main__":
    unittest.main()
