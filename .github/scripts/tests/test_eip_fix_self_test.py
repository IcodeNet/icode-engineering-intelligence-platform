"""Unit tests of .github/scripts/eip-fix-self-test.py, the harness of the live self-test of the AI fix command.

A fake GitHub client records every call. The tests cover the fixture (one commit, the branch, the pull request opened with
the App's client only), the wait for the review run, the assertions on fix-proposals.json and the posted suggestions, and the
cleanup, which touches only the fixture branch.
"""
import hashlib
import importlib.util
import io
import json
import os
import tempfile
import unittest
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
SCRIPTS = HERE.parent


def _load(name, filename):
    spec = importlib.util.spec_from_file_location(name, SCRIPTS / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


st = _load("eip_fix_self_test", "eip-fix-self-test.py")
fix = _load("eip_fix_command_for_self_test", "eip-fix-command.py")

REPO = "acme-co/acme-orders-web"
BASE = "a" * 40
HEAD = "b" * 40
OTHER = "c" * 40
BRANCH_REF = "heads/eip-fix-self-test/fixture"
SERVER = "https://github.com"


class FakeGh:
    def __init__(self, routes=None, name="gh"):
        self.routes = dict(routes or {})
        self.calls = []
        self.downloads = {}
        self.name = name

    def request(self, path, method="GET", payload=None):
        self.calls.append((method, path, payload))
        answer = self.routes.get((method, path))
        if callable(answer):
            answer = answer(payload)
        if answer is None:
            return 404, None
        return answer

    def api(self, path, method="GET", payload=None):
        status, answer = self.request(path, method, payload)
        if not 200 <= status < 300:
            raise RuntimeError(f"{method} {path} {status}")
        return answer

    def download(self, path, dest):
        Path(dest).write_bytes(self.downloads[path])


def zipped(name, data):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        zf.writestr(name, data)
    return buf.getvalue()


def proposals(fixable=("accepted", None), denied=("rejected", "path-denied"), status="completed"):
    return {"SchemaVersion": "1.0", "Status": status, "Reason": None, "Findings": [
        {"FindingId": "1" * 32, "Status": fixable[0], "Reason": fixable[1], "File": st.FIXABLE_PATH, "Line": 2},
        {"FindingId": "2" * 32, "Status": denied[0], "Reason": denied[1], "File": st.DENIED_PATH, "Line": 2},
    ]}


def suggestion(path=st.FIXABLE_PATH, sha=HEAD, login="github-actions[bot]", ai=True):
    text = "**EIP AI fix** for finding" if ai else "**EIP fix**"
    return {"user": {"login": login, "type": "Bot"}, "path": path, "commit_id": sha,
            "body": f"<!-- eip-suggestion:{sha}:k1 -->\n\n{text}\n\n```suggestion\nconst greeting = 1;\n```"}


class ParseIncludedTests(unittest.TestCase):
    def test_status_and_body(self):
        self.assertEqual(st.parse_included('HTTP/2.0 201 Created\r\nX: y\r\n\r\n{"a": 1}'), (201, '{"a": 1}'))

    def test_no_status(self):
        self.assertEqual(st.parse_included("garbage"), (None, ""))

    def test_lines_split_on_newline_only(self):
        # A line separator (U+2028) or a lone carriage return in the body is not a line break.
        text = "HTTP/1.1 200 OK\n\nx\u2028y\rz"
        self.assertEqual(st.parse_included(text), (200, "x\u2028y\rz"))


class FixtureTests(unittest.TestCase):
    def routes(self, branch_exists=False):
        return {
            ("GET", f"repos/{REPO}/git/ref/{BRANCH_REF}"): (200, {"object": {"sha": OTHER}}) if branch_exists else None,
            ("DELETE", f"repos/{REPO}/git/refs/{BRANCH_REF}"): (204, None),
            ("GET", f"repos/{REPO}/git/ref/heads/master"): (200, {"object": {"sha": BASE}}),
            ("GET", f"repos/{REPO}/git/commits/{BASE}"): (200, {"tree": {"sha": "t" * 40}}),
            ("POST", f"repos/{REPO}/git/trees"): (201, {"sha": "d" * 40}),
            ("POST", f"repos/{REPO}/git/commits"): (201, {"sha": HEAD}),
            ("POST", f"repos/{REPO}/git/refs"): (201, {"ref": "refs/heads/eip-fix-self-test/fixture"}),
        }

    def app(self, head=HEAD):
        return FakeGh({("POST", f"repos/{REPO}/pulls"): (201, {"number": 7, "head": {"sha": head}})}, "app")

    def test_pushes_one_commit_with_both_files_with_the_workflow_token(self):
        gh = FakeGh(self.routes())
        self.assertEqual(st.push_fixture(gh, REPO, "master", SERVER), {"head-sha": HEAD})
        tree = next(p for m, path, p in gh.calls if m == "POST" and path.endswith("git/trees"))
        self.assertEqual(tree["base_tree"], "t" * 40)
        self.assertEqual(sorted(e["path"] for e in tree["tree"]), sorted([st.FIXABLE_PATH, st.DENIED_PATH]))
        commit = next(p for m, path, p in gh.calls if m == "POST" and path.endswith("git/commits"))
        self.assertEqual(commit["parents"], [BASE])
        ref = next(p for m, path, p in gh.calls if m == "POST" and path.endswith("git/refs"))
        self.assertEqual(ref, {"ref": "refs/heads/eip-fix-self-test/fixture", "sha": HEAD})
        # The workflow token never opens the pull request.
        self.assertFalse(any(path.endswith("/pulls") for _, path, _ in gh.calls))

    def test_opens_the_pull_request_with_the_app_token_only(self):
        app = self.app()
        out = st.open_fixture_pull(app, REPO, "master", HEAD, "https://github.com/acme-co/acme-orders-web/actions/runs/1", SERVER)
        self.assertEqual(out, {"pr": "7"})
        self.assertEqual([(m, path) for m, path, _ in app.calls], [("POST", f"repos/{REPO}/pulls")])
        pull = app.calls[0][2]
        self.assertEqual((pull["head"], pull["base"], pull["draft"]), ("eip-fix-self-test/fixture", "master", False))

    def test_removes_a_leftover_branch_first(self):
        gh = FakeGh(self.routes(branch_exists=True))
        st.push_fixture(gh, REPO, "master", SERVER)
        methods = [(m, path) for m, path, _ in gh.calls]
        self.assertLess(methods.index(("DELETE", f"repos/{REPO}/git/refs/{BRANCH_REF}")),
                        methods.index(("POST", f"repos/{REPO}/git/refs")))

    def test_pull_request_on_another_commit_is_an_error(self):
        with self.assertRaises(RuntimeError):
            st.open_fixture_pull(self.app(head=OTHER), REPO, "master", HEAD, "https://github.com/x/y/actions/runs/1", SERVER)

    def test_fixture_files_each_have_one_var_line_and_the_denied_one_is_a_ci_pipeline_file(self):
        for path, text in st.FIXTURE_FILES.items():
            self.assertTrue(path.startswith("eip-fix-self-test-fixture/"))
            self.assertEqual(sum(1 for line in text.split("\n") if line.startswith("var ")), 1, path)
        self.assertEqual(Path(st.DENIED_PATH).name, "Jenkinsfile")


class CleanupTests(unittest.TestCase):
    def test_closes_only_pull_requests_of_the_fixture_branch_of_this_repository(self):
        pulls = [
            {"number": 7, "head": {"ref": "eip-fix-self-test/fixture", "repo": {"full_name": REPO}}},
            {"number": 8, "head": {"ref": "eip-fix-self-test/fixture", "repo": {"full_name": "someone/fork"}}},
            {"number": 9, "head": {"ref": "feature", "repo": {"full_name": REPO}}},
        ]
        gh = FakeGh({
            ("GET", f"repos/{REPO}/pulls?state=open&head=acme-co%3Aeip-fix-self-test%2Ffixture&per_page=100"): (200, pulls),
            ("PATCH", f"repos/{REPO}/pulls/7"): (200, {}),
            ("GET", f"repos/{REPO}/git/ref/{BRANCH_REF}"): (200, {}),
            ("DELETE", f"repos/{REPO}/git/refs/{BRANCH_REF}"): (204, None),
        })
        self.assertEqual(st.cleanup(gh, REPO), ([7], True))
        self.assertEqual([p for m, p, _ in gh.calls if m in ("PATCH", "DELETE")],
                         [f"repos/{REPO}/pulls/7", f"repos/{REPO}/git/refs/{BRANCH_REF}"])

    def test_nothing_left_is_fine(self):
        gh = FakeGh({("GET", f"repos/{REPO}/pulls?state=open&head=acme-co%3Aeip-fix-self-test%2Ffixture&per_page=100"): (200, [])})
        self.assertEqual(st.cleanup(gh, REPO), ([], False))

    def test_a_refused_delete_with_status_422_is_an_error_when_the_branch_remains(self):
        gh = FakeGh({("GET", f"repos/{REPO}/git/ref/{BRANCH_REF}"): (200, {}),
                     ("DELETE", f"repos/{REPO}/git/refs/{BRANCH_REF}"): (422, None)})
        with self.assertRaises(RuntimeError):
            st.delete_branch(gh, REPO)

    def test_status_422_for_a_branch_already_gone_is_fine(self):
        answers = iter([(200, {}), None])
        gh = FakeGh({("GET", f"repos/{REPO}/git/ref/{BRANCH_REF}"): lambda payload: next(answers),
                     ("DELETE", f"repos/{REPO}/git/refs/{BRANCH_REF}"): (422, None)})
        self.assertFalse(st.delete_branch(gh, REPO))

    def test_a_failed_delete_is_an_error(self):
        gh = FakeGh({("GET", f"repos/{REPO}/git/ref/{BRANCH_REF}"): (200, {}),
                     ("DELETE", f"repos/{REPO}/git/refs/{BRANCH_REF}"): (403, None)})
        with self.assertRaises(RuntimeError):
            st.delete_branch(gh, REPO)


class WaitTests(unittest.TestCase):
    PATH = f"repos/{REPO}/actions/workflows/eip-review.yml/runs?head_sha={HEAD}&event=pull_request&per_page=20"

    def run_entry(self, **kw):
        entry = {"id": 42, "path": ".github/workflows/eip-review.yml", "head_sha": HEAD, "event": "pull_request", "status": "completed"}
        entry.update(kw)
        return entry

    def test_returns_the_completed_run(self):
        gh = FakeGh({("GET", self.PATH): (200, {"workflow_runs": [self.run_entry()]})})
        self.assertEqual(st.wait_for_review(gh, REPO, HEAD, 60, SERVER, sleep=lambda s: None), {"review-run-id": "42"})

    def test_ignores_runs_of_other_workflows_events_and_commits(self):
        runs = [self.run_entry(path=".github/workflows/ci.yml"), self.run_entry(event="push"),
                self.run_entry(head_sha=OTHER), self.run_entry(status="in_progress")]
        self.assertIsNone(st.completed_review_run(FakeGh({("GET", self.PATH): (200, {"workflow_runs": runs})}), REPO, HEAD))

    def test_times_out_with_a_plain_message(self):
        clock = iter([0, 10, 70])
        gh = FakeGh({("GET", self.PATH): (200, {"workflow_runs": []})})
        with self.assertRaises(st.ConfigError) as ctx:
            st.wait_for_review(gh, REPO, HEAD, 60, SERVER, sleep=lambda s: None, clock=lambda: next(clock))
        self.assertIn("completed on the fixture commit within 1 minute(s)", str(ctx.exception))


class AssessTests(unittest.TestCase):
    def passed(self, results):
        return {name: ok for name, ok, _ in results}

    def test_expected_proposals_pass(self):
        self.assertTrue(all(self.passed(st.assess_proposals(proposals())).values()))

    def test_denied_path_accepted_fails(self):
        results = self.passed(st.assess_proposals(proposals(denied=("accepted", None))))
        self.assertFalse(results["The CI pipeline file was refused as a denied path"])
        self.assertFalse(results["Exactly one patch was accepted"])

    def test_denied_path_refused_for_another_reason_fails(self):
        results = self.passed(st.assess_proposals(proposals(denied=("rejected", "no-patch"))))
        self.assertFalse(results["The CI pipeline file was refused as a denied path"])

    def test_fixable_rejected_fails(self):
        results = self.passed(st.assess_proposals(proposals(fixable=("rejected", "no-patch"))))
        self.assertFalse(results["The fix for the fixable file was accepted"])

    def test_refused_run_fails(self):
        self.assertFalse(self.passed(st.assess_proposals(proposals(status="refused")))["The Review Host completed the fix run"])

    def test_one_ai_suggestion_passes(self):
        comments = [suggestion(), suggestion(ai=False), suggestion(login="someone"), suggestion(sha=OTHER)]
        self.assertTrue(all(self.passed(st.assess_suggestions(comments, HEAD)).values()))

    def test_two_suggestions_fail(self):
        results = self.passed(st.assess_suggestions([suggestion(), suggestion(path=st.DENIED_PATH)], HEAD))
        self.assertFalse(results["Exactly one AI fix suggestion was posted"])
        self.assertFalse(results["No suggestion changes the CI pipeline file"])

    def test_no_suggestion_fails(self):
        self.assertFalse(self.passed(st.assess_suggestions([], HEAD))["Exactly one AI fix suggestion was posted"])

    def test_a_comment_without_a_suggestion_block_does_not_count(self):
        plain = suggestion()
        plain["body"] = plain["body"].replace("```suggestion", "```text")
        self.assertEqual(st.ai_fix_comments([plain], HEAD), [])

    def test_marker_only_on_the_first_line_counts(self):
        quoted = suggestion()
        quoted["body"] = "quoted:\n" + quoted["body"]
        self.assertEqual(st.ai_fix_comments([quoted], HEAD), [])

    def test_reply_marker(self):
        reply = {"user": {"login": "github-actions[bot]"}, "body": fix.RUN_MARKER.format(head=HEAD, key="0" * 16) + "\n\ntext"}
        self.assertTrue(st.has_reply([reply], HEAD, fix.RUN_MARKER_PATTERN))
        self.assertFalse(st.has_reply([reply], OTHER, fix.RUN_MARKER_PATTERN))
        self.assertFalse(st.has_reply([dict(reply, user={"login": "someone"})], HEAD, fix.RUN_MARKER_PATTERN))

    def test_table_never_shows_none_and_explains_reasons(self):
        for doc in (proposals(), proposals(fixable=("rejected", "no-patch")), proposals(denied=("accepted", None)),
                    proposals(status="refused")):
            results = st.assess_proposals(doc, fix.finding_reason_text, fix.RUN_REASONS)
            table = st.summary_table(results, "https://github.com/x/y/pull/7")
            self.assertNotIn("None", table)
            self.assertNotIn("null", table)
        results = dict((n, d) for n, _, d in st.assess_proposals(proposals(), fix.finding_reason_text, fix.RUN_REASONS))
        self.assertIn(f"`{st.FIXABLE_PATH}`: accepted.", results["The fix for the fixable file was accepted"])
        self.assertIn(fix.FINDING_REASONS["path-denied"] + " (`path-denied`)", results["The CI pipeline file was refused as a denied path"])
        self.assertEqual(results["The Review Host completed the fix run"], "the run completed")

    def test_a_refused_run_shows_its_reason_in_words(self):
        doc = dict(proposals(status="refused"), Reason="autofix-disabled")
        detail = st.assess_proposals(doc, fix.finding_reason_text, fix.RUN_REASONS)[0][2]
        self.assertIn(fix.RUN_REASONS["autofix-disabled"], detail)

    def test_http_text_explains_the_status(self):
        self.assertEqual(st.http_text(422), "HTTP status 422 (GitHub refused the request)")
        self.assertEqual(st.http_text(500), "HTTP status 500")

    def test_summary_table_escapes_pipes(self):
        table = st.summary_table([("A check", False, "x | y")], "https://github.com/x/y/pull/7")
        self.assertIn("| A check | FAIL | x / y |", table)
        self.assertIn("[fixture pull request](https://github.com/x/y/pull/7)", table)


class VerifyTests(unittest.TestCase):
    def env(self, **kw):
        environ = {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_HEAD_SHA": HEAD, "EIP_RUN_ID": "99",
                   "EIP_ARTIFACT_PREFIX": "eip-released", "EIP_CHECK_OUTCOME": "accepted", "EIP_PROPOSE_OUTCOME": "proposed",
                   "EIP_PROPOSALS_ARTIFACT_ID": "55"}
        environ.update(kw)
        return environ

    def gh(self, data, run_id=99, comments=None):
        gh = FakeGh({
            ("GET", f"repos/{REPO}/actions/artifacts/55"): (200, {"id": 55, "name": "eip-released-fix-proposals", "expired": False,
                                                               "workflow_run": {"id": run_id}, "size_in_bytes": 100}),
            ("GET", f"repos/{REPO}/pulls/7/comments?per_page=100&page=1"): (200, comments if comments is not None else [suggestion()]),
            ("GET", f"repos/{REPO}/issues/7/comments?per_page=100&page=1"): (200, [
                {"user": {"login": "github-actions[bot]"}, "body": fix.RUN_MARKER.format(head=HEAD, key="0" * 16)}]),
        })
        gh.downloads[f"repos/{REPO}/actions/artifacts/55/zip"] = zipped("fix-proposals.json", data)
        return gh

    def test_all_checks_pass(self):
        data = json.dumps(proposals()).encode()
        results = st.run_verify(self.gh(data), self.env(EIP_PROPOSALS_SHA256=hashlib.sha256(data).hexdigest()), fix)
        self.assertTrue(all(ok for _, ok, _ in results), results)

    def test_checksum_mismatch_fails_without_trusting_the_file(self):
        data = json.dumps(proposals()).encode()
        results = st.run_verify(self.gh(data), self.env(EIP_PROPOSALS_SHA256="f" * 64), fix)
        names = {name: ok for name, ok, _ in results}
        self.assertFalse(names["fix-proposals.json is this run's file"])
        self.assertNotIn("The fix for the fixable file was accepted", names)

    def test_artefact_of_another_run_fails(self):
        data = json.dumps(proposals()).encode()
        results = st.run_verify(self.gh(data, run_id=98), self.env(EIP_PROPOSALS_SHA256=hashlib.sha256(data).hexdigest()), fix)
        self.assertFalse(dict((n, ok) for n, ok, _ in results)["fix-proposals.json is this run's file"])

    def test_a_failed_download_is_a_failed_row_not_a_crash(self):
        data = json.dumps(proposals()).encode()
        gh = self.gh(data)
        def broken(path, dest):
            raise RuntimeError("gh api download gave no answer within 180 seconds")
        gh.download = broken
        results = st.run_verify(gh, self.env(EIP_PROPOSALS_SHA256=hashlib.sha256(data).hexdigest()), fix)
        row = dict((n, (ok, d)) for n, ok, d in results)["fix-proposals.json is this run's file"]
        self.assertFalse(row[0])
        self.assertIn("the download failed", row[1])

    def test_rejected_check_is_explained(self):
        results = st.run_verify(self.gh(b"{}", comments=[]), self.env(EIP_CHECK_OUTCOME="rejected", EIP_CHECK_CODE="no-review-run",
                                                                     EIP_PROPOSE_OUTCOME=""), fix)
        first = results[0]
        self.assertFalse(first[1])
        self.assertIn(fix.REJECTIONS["no-review-run"], first[2])

    def test_main_writes_the_summary_and_fails_on_a_failed_check(self):
        data = json.dumps(proposals(denied=("accepted", None))).encode()
        with tempfile.TemporaryDirectory() as work:
            summary = Path(work) / "summary.md"
            environ = self.env(EIP_PROPOSALS_SHA256=hashlib.sha256(data).hexdigest(), EIP_SERVER_URL="https://github.com",
                               GITHUB_STEP_SUMMARY=str(summary), GH_TOKEN="x")
            gh = self.gh(data)
            code = st.main(["verify"], environ, make_gh=lambda token: gh)
            self.assertEqual(code, 1)
            self.assertIn("| The CI pipeline file was refused as a denied path | FAIL |", summary.read_text())


class MainTests(unittest.TestCase):
    def test_unknown_mode(self):
        self.assertEqual(st.main(["nope"], {"EIP_REPOSITORY": REPO}, make_gh=lambda t: FakeGh()), 1)

    def test_gh_turns_a_timeout_into_a_runtime_error(self):
        import subprocess
        from unittest import mock
        gh = st.Gh("x")
        with mock.patch.object(st.subprocess, "run", side_effect=subprocess.TimeoutExpired("gh", 120)):
            with self.assertRaises(RuntimeError):
                gh.request("repos/x/y")
            with tempfile.TemporaryDirectory() as work:
                with self.assertRaises(RuntimeError):
                    gh.download("repos/x/y/zip", str(Path(work) / "a.zip"))

    def test_missing_token_is_a_config_error(self):
        with self.assertRaises(st.ConfigError):
            st.Gh("")

    def test_gh_drops_the_inherited_tokens_and_sets_its_own(self):
        old = dict(os.environ)
        try:
            os.environ["GITHUB_TOKEN"] = "inherited"
            gh = st.Gh("mine")
            self.assertEqual(gh.env["GH_TOKEN"], "mine")
            self.assertNotIn("GITHUB_TOKEN", gh.env)
        finally:
            os.environ.clear()
            os.environ.update(old)

    def test_outputs_refuse_line_breaks(self):
        with tempfile.TemporaryDirectory() as work:
            with self.assertRaises(st.ConfigError):
                st.write_outputs(str(Path(work) / "out"), {"pr": "7\nx=y"})


if __name__ == "__main__":
    unittest.main()
