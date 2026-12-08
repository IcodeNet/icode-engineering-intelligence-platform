"""Tests for .github/scripts/eip-dashboard-issue.py: ownership selection, body hygiene, truncation, change detection,
line splitting and the publish plan against a fake GitHub client. Synthetic names only (acme-co/acme-orders-web)."""
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_dashboard_issue", HERE.parent / "eip-dashboard-issue.py")
dash = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(dash)

REPO = "acme-co/acme-orders-web"
SERVER = "https://github.com"
ENV = {"EIP_REPO": REPO, "DEFAULT_BRANCH": "main", "RUN_ID": "1001", "SERVER_URL": SERVER,
       "EIP_REPOSITORY": "acme-co/eip", "EIP_REF": "a" * 40, "BUILD_TIME": "2026-01-05T06:17:00Z"}
BOT = {"login": "github-actions[bot]", "type": "Bot"}
PERSON = {"login": "dev-one", "type": "User"}
OTHER_APP = {"login": "acme-helper[bot]", "type": "Bot"}


def report(detail="found", checks=1):
    return {"title": "Repo health: acme-orders-web (75/100)", "score": 75, "categories": [
        {"id": "documentation", "name": "Documentation", "score": 75,
         "checks": [{"id": "c%d" % i, "title": "Check %d" % i, "status": "pass" if i % 4 else "fail", "detail": detail}
                    for i in range(checks)]}]}


def issue(number, user=BOT, body=None, title=dash.TITLE, state="open", labels=("eip-dashboard",)):
    return {"number": number, "user": user, "title": title, "state": state, "node_id": "I_%d" % number,
            "body": dash.MARKER + "\nold" if body is None else body, "labels": [{"name": l} for l in labels],
            "html_url": "%s/%s/issues/%d" % (SERVER, REPO, number)}


class FakeGitHub:
    def __init__(self, issues=(), label_exists=True, comments=None, pin_ok=True, fail=()):
        self.fail = set(fail)
        self.issues, self.label_exists, self.comments, self.pin_ok = list(issues), label_exists, comments or {}, pin_ok
        self.calls = []

    def pages(self, path):
        self.calls.append(("GET", path))
        if path.endswith("/comments"):
            return self.comments.get(int(path.split("/")[-2]), [])
        return self.issues

    def request(self, method, url, body=None):
        self.calls.append((method, url, body))
        if method == "GET" and "/labels/" in url:
            return (200 if self.label_exists else 404), {}
        if (method, url.rsplit("/", 1)[-1]) in self.fail:
            return 403, None
        if method == "POST" and url.endswith("/issues"):
            return 201, issue(99, body=body["body"])
        if method == "POST" and url.endswith("/labels") and "/issues/" in url:
            return 200, []
        return (201 if method == "POST" else 200), {}

    def graphql(self, query, variables):
        self.calls.append(("GRAPHQL", variables["id"]))
        return (200, {"data": {}}) if self.pin_ok else (200, {"errors": [{"message": "limit"}]})

    def writes(self):
        return [c for c in self.calls if c[0] in ("POST", "PATCH", "GRAPHQL")]


def body_for(rep=None, **env):
    return dash.build_body(rep or report(), dict(ENV, **env))[0]


class PagesTests(unittest.TestCase):
    class Client(dash.GitHub):
        def __init__(self, sizes):
            super().__init__("t", "https://api.example", "https://api.example/graphql")
            self.sizes = list(sizes)

        def request(self, method, url, body=None):
            return 200, [{}] * self.sizes.pop(0)

    def test_stops_at_a_short_page(self):
        self.assertEqual(len(self.Client([100, 3]).pages("/x")), 103)

    def test_fails_loudly_at_the_page_cap(self):
        with self.assertRaises(RuntimeError):
            self.Client([100] * dash.MAX_PAGES).pages("/x")


class LineSplittingTests(unittest.TestCase):
    def test_crlf_then_lf_only(self):
        self.assertEqual(dash.split_lines("a\r\nb\nc"), ["a", "b", "c"])

    def test_no_generic_line_breaks(self):
        for sep in ("\r", "\x0b", "\x0c", "\x1c", "\x1d", "\x1e", "\x85", " ", " "):
            self.assertEqual(dash.split_lines("a" + sep + "b"), ["a" + sep + "b"], repr(sep))

    def test_marker_hidden_behind_a_line_separator_is_not_a_first_line(self):
        self.assertFalse(dash.has_marker("x " + dash.MARKER))
        self.assertTrue(dash.has_marker(dash.MARKER + "\r\nrest"))

    def test_script_never_uses_splitlines(self):
        self.assertNotIn(".splitlines(", (HERE.parent / "eip-dashboard-issue.py").read_text(encoding="utf-8"))


class OwnershipTests(unittest.TestCase):
    def test_marker_or_exact_title_from_the_bot(self):
        issues = [issue(5, body="no marker", title="EIP dashboard"), issue(3), issue(7, body="x", title="EIP dashboard!")]
        self.assertEqual([i["number"] for i in dash.owned_issues(issues)], [3, 5])

    def test_issues_of_people_and_other_apps_are_ignored(self):
        issues = [issue(1, user=PERSON), issue(2, user=OTHER_APP), issue(3, user={"login": "github-actions[bot]", "type": "User"})]
        self.assertEqual(dash.owned_issues(issues), [])

    def test_pull_requests_are_ignored(self):
        pr = issue(4)
        pr["pull_request"] = {}
        self.assertEqual(dash.owned_issues([pr]), [])

    def test_forged_marker_on_a_persons_issue_is_ignored(self):
        steps = dash.plan([issue(2, user=PERSON, body=dash.MARKER + "\nforged")], body_for(), "eip-dashboard")
        self.assertEqual(steps, [("create", None)])


class PlanTests(unittest.TestCase):
    def test_create_when_none(self):
        self.assertEqual(dash.plan([], body_for(), "eip-dashboard"), [("create", None)])

    def test_no_edit_when_only_the_build_time_and_run_differ(self):
        old = body_for(BUILD_TIME="2026-01-01T00:00:00Z", RUN_ID="7")
        self.assertEqual(dash.plan([issue(3, body=old)], body_for(), "eip-dashboard"), [])

    def test_no_edit_when_the_stored_body_has_crlf(self):
        stored = body_for(RUN_ID="7").replace("\n", "\r\n")
        self.assertEqual(dash.plan([issue(3, body=stored)], body_for(), "eip-dashboard"), [])

    def test_edit_when_content_changes(self):
        old = body_for(report(detail="missing"))
        self.assertEqual(dash.plan([issue(3, body=old)], body_for(), "eip-dashboard"), [("edit", 3)])

    def test_closed_issue_is_reopened_and_missing_label_added(self):
        steps = dash.plan([issue(3, body=body_for(), state="closed", labels=())], body_for(), "eip-dashboard")
        self.assertEqual(steps, [("reopen", 3), ("label", 3)])

    def test_label_matches_ignoring_case(self):
        self.assertEqual(dash.plan([issue(3, body=body_for(), labels=("EIP-Dashboard",))], body_for(), "eip-dashboard"), [])

    def test_duplicates_use_the_oldest(self):
        steps = dash.plan([issue(9, body=body_for()), issue(4, body=body_for()), issue(6, body=body_for())],
                          body_for(), "eip-dashboard")
        self.assertEqual(steps, [("duplicate", 6), ("duplicate", 9)])


class PublishTests(unittest.TestCase):
    def run_publish(self, gh, pin=True):
        notes = []
        url, action = dash.publish(gh, REPO, body_for(), "eip-dashboard", pin, notes)
        return url, action, notes

    def test_create_adds_label_then_issue_and_pins(self):
        gh = FakeGitHub(label_exists=False)
        url, action, _ = self.run_publish(gh)
        self.assertEqual(action, "created")
        self.assertTrue(url.endswith("/issues/99"))
        kinds = [(c[0], c[1].rsplit("/", 1)[-1]) for c in gh.writes()]
        self.assertEqual(kinds, [("POST", "labels"), ("POST", "issues"), ("GRAPHQL", "I_99")])
        create = gh.writes()[1][2]
        self.assertEqual((create["title"], create["labels"]), ("EIP dashboard", ["eip-dashboard"]))

    def test_unchanged_makes_no_write(self):
        gh = FakeGitHub([issue(3, body=body_for(RUN_ID="5"))])
        url, action, _ = self.run_publish(gh)
        self.assertEqual((action, gh.writes()), ("unchanged", []))
        self.assertTrue(url.endswith("/issues/3"))

    def test_lists_issues_of_the_bot_in_every_state(self):
        gh = FakeGitHub()
        self.run_publish(gh)
        self.assertIn(("GET", "/repos/%s/issues?state=all&sort=created&direction=asc&creator=github-actions%%5Bbot%%5D" % REPO),
                      gh.calls)

    def test_failed_reopen_or_label_stops_without_pinning(self):
        for fail, state, labels in ((("PATCH", "3"), "closed", ("eip-dashboard",)), (("POST", "labels"), "open", ())):
            gh = FakeGitHub([issue(3, body=body_for(), state=state, labels=labels)], fail=[fail])
            with self.assertRaises(RuntimeError):
                self.run_publish(gh)
            self.assertNotIn("GRAPHQL", [c[0] for c in gh.calls])

    def test_edit_only_body(self):
        gh = FakeGitHub([issue(3)])
        _, action, _ = self.run_publish(gh)
        self.assertEqual(action, "updated")
        (method, url, payload), = gh.writes()
        self.assertEqual((method, url.rsplit("/", 2)[-2:], list(payload)), ("PATCH", ["issues", "3"], ["body"]))

    def test_reopen_pins_and_never_creates(self):
        gh = FakeGitHub([issue(3, body=body_for(), state="closed")])
        _, action, _ = self.run_publish(gh)
        self.assertEqual(action, "reopened")
        self.assertEqual(gh.writes()[0][2], {"state": "open", "state_reason": "reopened"})
        self.assertNotIn("POST", [c[0] for c in gh.writes() if c[1].endswith("/issues")])
        self.assertIn(("GRAPHQL", "I_3"), gh.writes())

    def test_pin_failure_is_a_note_not_an_error(self):
        gh = FakeGitHub(pin_ok=False)
        _, action, notes = self.run_publish(gh)
        self.assertEqual(action, "created")
        self.assertIn("pin it by hand", notes[-1])

    def test_pin_off(self):
        gh = FakeGitHub()
        self.run_publish(gh, pin=False)
        self.assertNotIn("GRAPHQL", [c[0] for c in gh.calls])

    def test_duplicate_gets_one_comment_and_is_not_closed(self):
        gh = FakeGitHub([issue(3, body=body_for()), issue(8, body=body_for())])
        _, action, notes = self.run_publish(gh)
        (method, url, payload), = gh.writes()
        self.assertTrue(url.endswith("/issues/8/comments"))
        self.assertIn("/issues/3", payload["body"])
        self.assertTrue(payload["body"].startswith(dash.DUPLICATE_MARKER))
        gh2 = FakeGitHub([issue(3, body=body_for()), issue(8, body=body_for())],
                         comments={8: [{"user": BOT, "body": payload["body"]}]})
        self.run_publish(gh2)
        self.assertEqual(gh2.writes(), [])
        self.assertEqual(action, "unchanged")
        self.assertIn("#8", notes[0])


class HygieneTests(unittest.TestCase):
    def test_relative_links_become_absolute_blob_links(self):
        text = "[a](docs/x.md) [b](./y.md#z) ![c](/img/p.png) [d](https://e.example/f) [g](#h) `[i](j.md)`"
        out = dash.absolute_links(text, SERVER, REPO, "release/1")
        self.assertIn("[a](https://github.com/acme-co/acme-orders-web/blob/release/1/docs/x.md)", out)
        self.assertIn("[b](https://github.com/acme-co/acme-orders-web/blob/release/1/y.md#z)", out)
        self.assertIn("![c](https://github.com/acme-co/acme-orders-web/blob/release/1/img/p.png)", out)
        self.assertIn("[d](https://e.example/f)", out)
        self.assertIn("[g](#h)", out)
        self.assertIn("`[i](j.md)`", out)

    def test_links_in_code_fences_stay(self):
        text = "```\n[a](b.md)\n```"
        self.assertEqual(dash.absolute_links(text, SERVER, REPO, "main"), text)

    def test_every_checkbox_is_escaped(self):
        text = "- [ ] a\n  * [x] b\n> - [X] c\n1. [ ] d\n- - [ ] e\n+ [ ] f\nnot - [ ] g\n```\n- [ ] code\n```"
        out = dash.escape_tasks(text)
        for line in ("- \\[ ] a", "  * \\[x] b", "> - \\[X] c", "1. \\[ ] d", "- - \\[ ] e", "+ \\[ ] f",
                     "not - [ ] g", "- [ ] code"):
            self.assertIn(line, dash.split_lines(out))

    def test_body_has_no_checkbox_even_from_hostile_report_text(self):
        body = body_for(report(detail="- [ ] tick me [x](rel.md)"))
        self.assertNotIn("- [ ]", body.replace("\\[", ""))
        self.assertNotIn("](rel.md)", body)


class TruncationTests(unittest.TestCase):
    NOTICE = "(cut)"

    def assert_closed(self, out):
        state = dash.CLOSED
        for line in dash.split_lines(out):
            state = dash._line_state(line, state)
        self.assertEqual(state, dash.CLOSED)

    def test_never_cuts_a_link_across_lines(self):
        text = "intro\n\n[a link that\nspans lines](https://e.example/x)\nmore\n" + "z" * 200
        out = dash.safe_truncate(text, 60, self.NOTICE)
        self.assertNotIn("[a link that", out)
        self.assertTrue(out.rstrip().endswith(self.NOTICE))

    def test_never_cuts_a_code_span_or_bold(self):
        for opener, closer in (("`code\n", "span`"), ("**bold\n", "text**")):
            text = "ok line\n\nstart " + opener + closer + "\n" + "z" * 200
            out = dash.safe_truncate(text, 40, self.NOTICE)
            self.assertNotIn("start", out)
            self.assert_closed(out)

    def test_never_cuts_inside_a_code_fence(self):
        text = "a\n```\ncode\ncode\n```\n" + "z" * 100
        out = dash.safe_truncate(text, 25, self.NOTICE)
        self.assertEqual(out.count("```") % 2, 0)

    def test_open_details_are_closed(self):
        text = "<details>\n<summary>s</summary>\n\nrow\n" + "row\n" * 100 + "</details>\n"
        out = dash.safe_truncate(text, 80, self.NOTICE)
        self.assertEqual(out.count("<details>"), out.count("</details>"))
        self.assertLessEqual(len(out.encode("utf-8")), 80)

    def test_short_text_is_unchanged(self):
        self.assertEqual(dash.safe_truncate("a\nb", 100, self.NOTICE), "a\nb")

    def test_size_budget_drops_check_tables_then_the_section(self):
        big = report(detail="d" * 400, checks=200)
        body, full = dash.build_body(big, ENV)
        self.assertLessEqual(len(body.encode("utf-8")), dash.MAX_BYTES)
        self.assertTrue("table of checks by category" in body)
        self.assertIn("Checks by category", full)
        huge = report(checks=0)
        huge["categories"] *= 3000
        body, _ = dash.build_body(huge, ENV)
        self.assertTrue("repo health section" in body)
        self.assertLessEqual(len(body.encode("utf-8")), dash.MAX_BYTES)

    def test_multibyte_text_counts_bytes(self):
        out = dash.safe_truncate("é" * 30 + "\n" + "é" * 30 + "\n", 70, self.NOTICE)
        self.assertLessEqual(len(out.encode("utf-8")), 70)


class BodyTests(unittest.TestCase):
    def test_layout(self):
        lines = dash.split_lines(body_for())
        self.assertEqual(lines[0], dash.MARKER)
        self.assertEqual(lines[2], "## Needs you now")
        self.assertIn("<summary><b>Repo health: 75/100</b> (Documentation 75/100)</summary>", lines)
        self.assertLess(lines.index("## Needs you now"), lines.index("<details>"))
        build = next(l for l in lines if l.endswith(dash.RUN_MARKER))
        self.assertIn("[workflow run 1001](https://github.com/acme-co/acme-orders-web/actions/runs/1001)", build)
        self.assertIn("05 Jan 2026 at 06:17 UTC", build)

    def test_no_html_comment_starts_a_line_with_visible_text(self):
        # A line that starts with "<!--" opens a raw HTML block in CommonMark and GFM: the rest shows as literal text.
        big = report(detail="d" * 400, checks=200)
        for body in (body_for(), dash.build_body(big, ENV)[0], dash.safe_truncate(body_for(), 900, "x " + dash.RUN_MARKER)):
            for line in dash.split_lines(body):
                if line.lstrip().startswith("<!--"):
                    self.assertRegex(line.strip(), r"^<!--[^>]*-->$")

    def test_the_body_renders_its_links(self):
        try:
            from markdown_it import MarkdownIt
        except ImportError:
            self.skipTest("markdown-it-py is not installed")
        html = MarkdownIt("commonmark").render(body_for())
        self.assertIn('<a href="https://github.com/acme-co/acme-orders-web/actions/runs/1001">workflow run 1001</a>', html)
        self.assertNotIn("[workflow run", html)

    def test_says_that_checks_arrive_later(self):
        self.assertIn("No review records were given (the --records option)", body_for())

    def test_scores_are_explained_and_linked(self):
        body = body_for()
        self.assertIn("runs from 0 to 100", body)
        self.assertIn("https://github.com/acme-co/eip/blob/%s/reporting/repo-health/README.md" % ("a" * 40), body)
        self.assertIn("| Documentation | 75/100 | 3 of 4 |", body_for(report(checks=4)))

    def test_hostile_text_is_escaped_in_cells(self):
        body = body_for(report(detail="x | y <img src=z> @dev-one"))
        self.assertIn("x \\| y &lt;img src=z&gt; \u2060&#64;dev-one", body)

    def test_unscored_category_has_words(self):
        rep = report()
        rep["score"] = None
        rep["categories"][0]["score"] = None
        self.assertIn("not scored (no check counts: each was skipped or not applicable)", body_for(rep))


class CommandLineTests(unittest.TestCase):
    def run_main(self, args, **env):
        with tempfile.TemporaryDirectory() as tmp:
            paths = {k: os.path.join(tmp, k) for k in ("report", "body", "full", "out", "summary")}
            Path(paths["report"]).write_text(json.dumps(report()), encoding="utf-8")
            full_env = dict(ENV, GITHUB_OUTPUT=paths["out"], GITHUB_STEP_SUMMARY=paths["summary"], **env)
            dash.main(["build", "--report", paths["report"], "--body", paths["body"], "--full", paths["full"]], full_env)
            if args:
                dash.main(args + ["--body", paths["body"], "--full", paths["full"]], full_env)
            read = lambda k: Path(paths[k]).read_text(encoding="utf-8") if os.path.exists(paths[k]) else ""
            return read("out"), read("summary"), read("body")

    def test_pull_request_event_is_a_dry_run(self):
        out, summary, body = self.run_main(["publish"], EVENT_NAME="pull_request")
        self.assertIn("dry-run=true", out)
        self.assertIn(body, summary)

    def test_dry_run_input_wins_on_schedule(self):
        out, _, _ = self.run_main(["publish"], EVENT_NAME="schedule", DRY_RUN="true")
        self.assertIn("dry-run=true", out)

    def test_schedule_publishes_and_the_summary_holds_the_full_text(self):
        fake = FakeGitHub()
        original = dash.GitHub
        dash.GitHub = lambda *args: fake
        try:
            out, summary, _ = self.run_main(["publish"], EVENT_NAME="schedule", PIN="false")
        finally:
            dash.GitHub = original
        self.assertIn("dry-run=false", out)
        self.assertIn("issue-url=https://github.com/acme-co/acme-orders-web/issues/99", out)
        self.assertIn("action=created", out)
        self.assertIn("## Full text", summary)
        self.assertIn("Checks by category", summary)

    def test_malformed_build_values_are_refused(self):
        for env in ({"RUN_ID": "1 2"}, {"EIP_REPOSITORY": "x"}, {"SERVER_URL": "http://e.example"}, {"EIP_REF": ""},
                    {"DEFAULT_BRANCH": "a b"}):
            with self.assertRaises(SystemExit):
                self.run_main([], **env)

    def test_bad_label_and_repo_are_refused(self):
        for env in ({"ISSUE_LABEL": "a,b"}, {"ISSUE_LABEL": "-x"}, {"ISSUE_LABEL": "a\nb"}, {"EIP_REPO": "bad repo"}):
            with self.assertRaises(SystemExit):
                self.run_main(["publish"], EVENT_NAME="pull_request", **env)


class NotApplicableSectionTests(unittest.TestCase):
    """The repo health section leaves not applicable checks out of the counts and names them with the reason."""

    def health(self, marked):
        checks = [{"id": "readme", "title": "README present", "status": "pass", "detail": "found"},
                  {"id": "license", "title": "LICENSE present", "status": "not-applicable", "detail": "private"},
                  {"id": "security", "title": "SECURITY.md present", "status": "fail", "detail": "missing"}]
        return {"title": "Repo health: acme-orders-web (50/100)", "score": 50, "private": True,
                "categories": [{"id": "documentation", "name": "Documentation", "score": 50, "checks": checks}],
                "notApplicable": marked}

    def test_counts_and_names_the_checks_with_the_reason(self):
        marked = [{"id": "license", "category": "documentation", "title": "LICENSE present", "reason": "private-repository"}]
        text = "\n".join(dash.section_repo_health(self.health(marked), "https://docs/README.md"))
        self.assertIn("| Documentation | 50/100 | 1 of 2 |", text)
        self.assertIn("| LICENSE present | not applicable | private |", text)
        self.assertIn("Not applicable, so left out of the scores, because the repository is private (GitHub's private "
                      "flag), and by default these files are not needed there: LICENSE present (`license`) "
                      "([not applicable checks](https://docs/README.md#not-applicable-checks)).", text)
        self.assertIn("so the overall repo health score here is the weekly report's Repo hygiene score.", text)

    def test_the_setting_reason_and_an_unknown_reason(self):
        marked = [{"id": "license", "title": "LICENSE present", "reason": "setting"},
                  {"id": "readme", "title": "README present", "reason": "<b>made up</b>"}]
        text = "\n".join(dash.section_repo_health(self.health(marked), "https://docs/README.md"))
        self.assertIn("because the workflow's `not-applicable` input lists them: LICENSE present (`license`)", text)
        self.assertNotIn("made up", text)
        self.assertNotIn("README present (`readme`)", text)

    def test_no_line_when_every_check_applies(self):
        text = "\n".join(dash.section_repo_health(self.health([]), "https://docs/README.md"))
        self.assertNotIn("Not applicable, so left out", text)


if __name__ == "__main__":
    unittest.main()
