"""Offline tests for eip-differential.py: the comparison of the released review's findings with the pull request's own.

Covered: matching by version 2 fingerprint in both directions, suppressed, AI review, configuration-note and fingerprint-less findings, missing, oversized
and malformed files, hostile values (Markdown, HTML, mentions, workflow commands, bad paths, lines and severities), the list
caps of the Markdown and JSON summaries, the plain-words rendering, and the fetch mode's lookup, wait and notices with a fake
GitHub client.
"""
import importlib.util
import io
import json
import tempfile
import unittest
import zipfile
from contextlib import redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("eip_differential", HERE.parent / "eip-differential.py")
diff = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(diff)

REPO = "acme-co/acme-orders-web"
HEAD = "a" * 40
BASE = "b" * 40
DEFAULT_SHA = "f" * 40
CATALOGUE = diff.bc.load_catalogue()


def fp(n):
    return f"{n:032x}"


def finding(n, rule="SecretScan", file="src/app.ts", line=3, severity="Major", **extra):
    f = {"Id": rule, "Rule": rule, "File": file, "Line": line, "severity": severity, "fingerprintV2": fp(n),
         "Message": "synthetic", "IsSuppressed": False}
    f.update(extra)
    return f


class Files:
    def __init__(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)

    def write(self, name, findings=None, raw=None, eip=None):
        path = self.dir / name
        if raw is not None:
            path.write_bytes(raw if isinstance(raw, bytes) else raw.encode("utf-8"))
        else:
            doc = {"schemaVersion": "1.6", "findings": findings}
            if eip is not None:
                doc["eip"] = eip
            path.write_text(json.dumps(doc), encoding="utf-8")
        return str(path)


class CompareTests(unittest.TestCase):
    def setUp(self):
        self.files = Files()
        self.addCleanup(self.files.tmp.cleanup)

    def run_compare(self, released, candidate, reason=None):
        r = self.files.write("released.json", released) if isinstance(released, list) else released
        c = self.files.write("candidate.json", candidate) if isinstance(candidate, list) else candidate
        return diff.compare(r, c, CATALOGUE, reason)

    def test_matches_by_fingerprint_in_both_directions(self):
        s = self.run_compare([finding(1), finding(2, rule="Arch", line=9)], [finding(1, line=40), finding(3, rule="TestExpectation")])
        self.assertEqual(s["status"], "compared")
        self.assertEqual(s["counts"]["both"], 1)  # the line moved, the v2 fingerprint did not
        self.assertEqual([i["fingerprint"] for i in s["onlyReleased"]], [fp(2)])
        self.assertEqual([i["fingerprint"] for i in s["onlyCandidate"]], [fp(3)])
        self.assertEqual((s["counts"]["onlyReleased"], s["counts"]["onlyCandidate"]), (1, 1))

    def test_identical_findings_have_no_difference(self):
        s = self.run_compare([finding(1)], [finding(1)])
        self.assertEqual((s["counts"]["onlyReleased"], s["counts"]["onlyCandidate"], s["counts"]["both"]), (0, 0, 1))
        self.assertIn("Both versions report the same findings.", diff.render_markdown(s))

    def test_suppressed_findings_are_left_out_and_missing_fingerprints_are_counted(self):
        s = self.run_compare([finding(1, IsSuppressed=True), finding(2, fingerprintV2=None), "not an object"],
                             [finding(1), finding(4, fingerprintV2="ABC")])
        self.assertEqual(s["counts"]["released"], 0)
        self.assertEqual(s["counts"]["notComparedReleased"], 2)
        self.assertEqual(s["counts"]["notComparedCandidate"], 1)
        self.assertEqual([i["fingerprint"] for i in s["onlyCandidate"]], [fp(1)])

    def test_ai_review_findings_are_left_out_on_both_sides(self):
        ai = finding(5, rule="AI-Security", sourcePlugin="AICodeReview")
        by_rule = finding(6, rule="AI-General")
        by_plugin = finding(7, rule="Correctness", sourcePlugin="aicodereview")
        stub = finding(8, rule="Reasoning", sourcePlugin="ReasoningStub")
        s = self.run_compare([finding(1), ai, by_rule, stub], [finding(1), by_plugin])
        self.assertEqual((s["counts"]["released"], s["counts"]["candidate"], s["counts"]["both"]), (1, 1, 1))
        self.assertEqual((s["counts"]["onlyReleased"], s["counts"]["onlyCandidate"]), (0, 0))
        self.assertEqual((s["counts"]["notComparedReleased"], s["counts"]["notComparedCandidate"]), (0, 0))
        # A deterministic rule whose name merely contains "AI" is still compared.
        s = self.run_compare([finding(2, rule="EmailAIConfig", sourcePlugin="SecretScan")], [])
        self.assertEqual(s["counts"]["onlyReleased"], 1)
        self.assertIn("AI review findings and EIP configuration notes are not compared", diff.render_markdown(s))

    def test_configuration_notes_are_left_out_on_both_sides(self):
        key_note = finding(5, rule="EIP-Config", file=None, line=None, severity="Info")
        by_id = {"Id": "EIP-Config", "Rule": None, "severity": "Info", "fingerprintV2": fp(6), "IsSuppressed": False}
        s = self.run_compare([finding(1)], [finding(1), key_note, by_id])
        self.assertEqual((s["counts"]["released"], s["counts"]["candidate"], s["counts"]["both"]), (1, 1, 1))
        self.assertEqual((s["counts"]["onlyCandidate"], s["counts"]["notComparedCandidate"]), (0, 0))
        # Another rule from the host is still compared.
        s = self.run_compare([finding(2, rule="EIP-ConfigX")], [])
        self.assertEqual(s["counts"]["onlyReleased"], 1)

    def test_title_link_and_severity_come_from_the_catalogue_and_fixed_words(self):
        s = self.run_compare([finding(1, rule="SecretScan", severity="Blocker")], [])
        item = s["onlyReleased"][0]
        self.assertEqual(item["title"], CATALOGUE["rules"]["SecretScan"]["title"])
        self.assertTrue(item["doc"].startswith(diff.DOC_BASE + "docs/"))
        self.assertIn("Blocker (", item["severityWords"])
        s = self.run_compare([finding(2, rule="Custom-no-console-log", severity="Minor")], [])
        self.assertEqual(s["onlyReleased"][0]["title"].lower(), "a custom rule from the repository policy")
        s = self.run_compare([finding(3, rule="Unknown-rule", severity="Loud")], [])
        self.assertEqual(s["onlyReleased"][0]["severityWords"], "severity not stated")

    def test_missing_files_give_a_notice(self):
        s = self.run_compare(str(self.files.dir / "absent.json"), [finding(1)])
        self.assertEqual((s["status"], s["reason"], s["side"]), ("not-compared", "missing", "released"))
        md = diff.render_markdown(s)
        self.assertIn("Not compared", md)
        self.assertIn("the released version", md)
        s = self.run_compare([finding(1)], str(self.files.dir / "absent.json"))
        self.assertEqual((s["reason"], s["side"]), ("missing", "candidate"))
        s = self.run_compare([finding(1)], "")
        self.assertEqual(s["reason"], "missing")

    def test_fetch_reason_wins_and_unknown_reasons_are_ignored(self):
        s = self.run_compare([finding(1)], [finding(1)], reason="review-workflow-changed")
        self.assertEqual((s["status"], s["reason"]), ("not-compared", "review-workflow-changed"))
        self.assertIn(diff.REASONS["review-workflow-changed"], diff.render_markdown(s))
        s = self.run_compare([finding(1)], [finding(1)], reason="<script>")
        self.assertEqual(s["status"], "compared")

    def test_malformed_and_oversized_files_are_not_read(self):
        for raw in ("not json", "[1, 2]", '{"findings": {}}', '{"findings": [NaN]}', "\xff", "[" * 100000):
            path = self.files.write("bad.json", raw=raw.encode("latin-1") if raw == "\xff" else raw)
            s = self.run_compare(path, [finding(1)])
            self.assertEqual((s["status"], s["reason"]), ("not-compared", "unreadable"), raw[:20])
        old = diff.FINDINGS_CAP
        diff.FINDINGS_CAP = 50
        try:
            s = self.run_compare([finding(1)], [finding(1)])
        finally:
            diff.FINDINGS_CAP = old
        self.assertEqual(s["reason"], "too-large")

    def test_hostile_values_never_reach_the_summary(self):
        hostile = finding(
            9, rule="x`](https://evil.example)<img src=x>", file="../`$(rm -rf)`/a b.ts", line=-1, severity="<b>Major</b>",
            Id="@admin ::set-output name=x::", Message="::error::@team [click](https://evil.example) <script>")
        s = self.run_compare([hostile], [])
        item = s["onlyReleased"][0]
        self.assertEqual((item["rule"], item["file"], item["line"], item["severity"]), (None, None, None, None))
        md = diff.render_markdown(s)
        text = md + json.dumps(s)
        for bad in ("evil.example", "<img", "<script", "@admin", "@team", "::error", "set-output", "rm -rf", "<b>"):
            self.assertNotIn(bad, text)
        self.assertIn("a rule whose id could not be read", md)
        s = self.run_compare([finding(1, line=True), finding(2, line=1.5), finding(3, line=diff.bc.LINE_MAX + 1)], [])
        self.assertTrue(all(i["line"] is None for i in s["onlyReleased"]))

    def test_lists_are_capped(self):
        released = [finding(n, line=n) for n in range(1, diff.JSON_LIST_MAX + 11)]
        s = self.run_compare(released, [])
        self.assertEqual(s["counts"]["onlyReleased"], diff.JSON_LIST_MAX + 10)
        self.assertEqual(len(s["onlyReleased"]), diff.JSON_LIST_MAX)
        self.assertTrue(s["truncated"]["onlyReleased"])
        md = diff.render_markdown(s)
        self.assertEqual(md.count("\n- `SecretScan`"), diff.MARKDOWN_LIST_MAX)
        self.assertIn(f"And {diff.JSON_LIST_MAX + 10 - diff.MARKDOWN_LIST_MAX} more", md)

    def test_findings_beyond_the_cap_are_not_read_and_the_summary_says_so(self):
        old = diff.FINDINGS_MAX
        diff.FINDINGS_MAX = 2
        try:
            s = self.run_compare([finding(1), finding(2), finding(3)], [finding(1)])
        finally:
            diff.FINDINGS_MAX = old
        self.assertEqual(s["counts"]["released"], 2)
        self.assertEqual(s["partial"], ["released"])
        self.assertIn("only the first", diff.render_markdown(s))

    def test_markdown_uses_plain_words(self):
        s = self.run_compare([finding(1, rule="SecretScan", file="", line=None, severity="Blocker")],
                             [finding(2, rule="Arch", file="src/core/a.cs", line=None, severity="Info")])
        md = diff.render_markdown(s)
        self.assertIn("### No longer reported since the release", md)
        self.assertIn("### New since the release", md)
        self.assertNotIn("Possible regression", md)
        self.assertIn("version 2 fingerprint, the finding id that stays the same when lines move", md)
        self.assertIn("No file (the finding is about the whole pull request)", md)
        self.assertIn("(no line: the finding is about the whole file)", md)
        self.assertIn("Info (for information only)", md)
        self.assertIn(diff.HOW_TO_READ, md)


class SideNameTests(unittest.TestCase):
    def setUp(self):
        self.files = Files()
        self.addCleanup(self.files.tmp.cleanup)

    def test_summary_names_the_release_and_the_head_commit_and_says_since_the_release(self):
        commit = "ee6d29104b661cd4f525cf352383602bd8030d89"
        r = self.files.write("r.json", [finding(1)], eip={"version": "1.7.0+ee6d29104b66", "commit": commit})
        c = self.files.write("c.json", [finding(2)])
        s = diff.compare(r, c, CATALOGUE, None, HEAD)
        self.assertEqual(s["released"], {"version": "1.7.0+ee6d29104b66", "commit": commit})
        self.assertEqual(s["candidate"], {"headSha": HEAD})
        md = diff.render_markdown(s)
        self.assertIn("the released version 1.7.0 (commit `ee6d29104b66`)", md)
        self.assertIn(f"this pull request's version (head commit `{HEAD[:12]}`)", md)
        self.assertIn("every change to the checks that the default branch holds and the release does not", md)

    def test_hostile_or_missing_stamps_are_left_out(self):
        r = self.files.write("r.json", [finding(1)], eip={"version": "1.7.0`<img src=x>", "commit": "@admin"})
        s = diff.compare(r, self.files.write("c.json", []), CATALOGUE, None, "not-a-sha")
        self.assertEqual((s["released"], s["candidate"]), ({"version": None, "commit": None}, {"headSha": None}))
        md = diff.render_markdown(s)
        self.assertNotIn("<img", md)
        self.assertNotIn("@admin", md)
        self.assertIn("the released version, run by", md)
        self.assertIn("this pull request's version, both", md)
        s = diff.compare(str(self.files.dir / "none.json"), self.files.write("c.json", []), CATALOGUE, None, HEAD)
        self.assertIn("not available", diff.render_markdown(s))


class FakeGh:
    def __init__(self, answers, artefact=None):
        self.answers, self.artefact, self.calls = answers, artefact, []

    def _answer(self, path):
        self.calls.append(path)
        for prefix, value in self.answers.items():
            if path.startswith(prefix):
                value = value() if callable(value) else value
                if isinstance(value, Exception):
                    raise value
                return value
        return None

    def api(self, path, method="GET", payload=None):
        return self._answer(path)

    def get_optional(self, path):
        return self._answer(path)

    def download(self, path, dest):
        self.calls.append(path)
        Path(dest).write_bytes(self.artefact)


def zipped(findings):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        zf.writestr("findings.json", json.dumps({"findings": findings}))
    return buf.getvalue()


CONTENTS = f"repos/{REPO}/contents/.github/workflows/eip-review.yml?ref="
BLOB = {"type": "file", "sha": "d" * 40}


def released_run(**extra):
    run = {"id": 5, "head_sha": HEAD, "path": ".github/workflows/eip-review.yml", "event": "pull_request", "status": "completed",
           "head_repository": {"full_name": REPO},
           "pull_requests": [{"number": 7, "base": {"ref": "master", "sha": BASE}}]}
    run.update(extra)
    return run


def fake_gh(runs=None, artefacts=None, head_blob=BLOB):
    return FakeGh({
        f"repos/{REPO}/git/ref/heads/master": {"ref": "refs/heads/master", "object": {"type": "commit", "sha": DEFAULT_SHA}},
        CONTENTS + HEAD: head_blob,
        CONTENTS + DEFAULT_SHA: BLOB,
        CONTENTS + BASE: BLOB,
        f"repos/{REPO}/actions/runs?head_sha={HEAD}": runs if callable(runs) else {"workflow_runs": [released_run()] if runs is None else runs},
        f"repos/{REPO}/actions/runs/5/artifacts": {"artifacts": [
            {"id": 11, "name": "eip-released-findings", "expired": False, "size_in_bytes": 300,
             "created_at": "2030-01-01T00:00:00Z", "workflow_run": {"id": 5, "head_sha": HEAD}}] if artefacts is None else artefacts},
    }, zipped([finding(1)]))


ENV = {"GITHUB_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_HEAD_SHA": HEAD, "EIP_DEFAULT_BRANCH": "master",
       "EIP_BASE_REF": "master", "EIP_WAIT_SECONDS": "60", "EIP_POLL_SECONDS": "10"}


class Clock:
    def __init__(self):
        self.now, self.sleeps = 0.0, []

    def sleep(self, seconds):
        self.sleeps.append(seconds)
        self.now += seconds

    def __call__(self):
        return self.now


class FetchTests(unittest.TestCase):
    def fetch(self, gh, env=ENV):
        clock = Clock()
        with tempfile.TemporaryDirectory() as work:
            out = Path(work) / "released" / "findings.json"
            reason = diff.fetch(gh, env, str(out), sleep=clock.sleep, clock=clock)
            data = out.read_bytes() if out.exists() else None
        return reason, data, clock

    def test_finds_the_released_run_and_writes_its_findings(self):
        reason, data, clock = self.fetch(fake_gh())
        self.assertIsNone(reason)
        self.assertEqual(json.loads(data)["findings"][0]["fingerprintV2"], fp(1))
        self.assertEqual(clock.sleeps, [])

    def test_waits_for_a_run_that_has_not_completed(self):
        answers = iter([{"workflow_runs": []}, {"workflow_runs": []}, {"workflow_runs": [released_run()]}])
        reason, data, clock = self.fetch(fake_gh(runs=lambda: next(answers)))
        self.assertIsNone(reason)
        self.assertEqual(clock.sleeps, [10, 10])

    def test_gives_up_after_the_wait(self):
        reason, data, clock = self.fetch(fake_gh(runs=[]))
        self.assertEqual(reason, "no-review-run")
        self.assertIsNone(data)
        self.assertLessEqual(sum(clock.sleeps), 60)

    def test_other_workflows_forks_and_other_pull_requests_do_not_count(self):
        for run in (released_run(path=".github/workflows/eip-review.yml@evil.yml"), released_run(event="push"),
                    released_run(head_repository={"full_name": "evil-co/acme-orders-web"}),
                    released_run(pull_requests=[{"number": 8, "base": {"ref": "master", "sha": BASE}}]),
                    released_run(pull_requests=[])):
            reason, data, _ = self.fetch(fake_gh(runs=[run]))
            self.assertEqual(reason, "no-review-run", run)
            self.assertIsNone(data)

    def test_a_changed_review_workflow_is_not_trusted(self):
        reason, data, _ = self.fetch(fake_gh(head_blob={"type": "file", "sha": "e" * 40}))
        self.assertEqual(reason, "review-workflow-changed")
        self.assertIsNone(data)

    def test_a_run_without_the_artefact_gives_up_after_a_few_tries(self):
        reason, data, clock = self.fetch(fake_gh(artefacts=[]))
        self.assertEqual(reason, "no-artefact")
        self.assertEqual(len(clock.sleeps), diff.NO_ARTEFACT_RETRIES)

    def test_another_base_branch_and_api_failures(self):
        reason, _, clock = self.fetch(fake_gh(), dict(ENV, EIP_BASE_REF="release/1.x"))
        self.assertEqual((reason, clock.sleeps), ("base-not-default", []))
        reason, _, clock = self.fetch(fake_gh(runs=lambda: RuntimeError("boom")))
        self.assertEqual(reason, "api-failed")
        self.assertEqual(len(clock.sleeps), diff.API_FAILED_RETRIES - 1)  # gives up after consecutive failures

    def test_a_single_api_failure_is_retried(self):
        answers = iter([RuntimeError("boom"), {"workflow_runs": [released_run()]}])
        reason, data, clock = self.fetch(fake_gh(runs=lambda: next(answers)))
        self.assertIsNone(reason)
        self.assertEqual(clock.sleeps, [10])

    def test_wiring_faults(self):
        for name, value in (("EIP_HEAD_SHA", "main"), ("EIP_PR_NUMBER", "0"), ("EIP_REVIEW_WORKFLOW", "../x.yml"),
                            ("EIP_ARTEFACT", "a b"), ("EIP_WAIT_SECONDS", "-1")):
            with self.assertRaises(diff.ConfigError, msg=name):
                self.fetch(fake_gh(), dict(ENV, **{name: value}))


class MainTests(unittest.TestCase):
    def test_compare_writes_both_summaries_and_never_fails_on_differences(self):
        files = Files()
        self.addCleanup(files.tmp.cleanup)
        r = files.write("r.json", [finding(1)])
        c = files.write("c.json", [finding(2)])
        md, js = files.dir / "s.md", files.dir / "s.json"
        with redirect_stdout(io.StringIO()) as out:
            code = diff.main(["compare", "--released", r, "--candidate", c, "--markdown", str(md), "--json", str(js)])
        self.assertEqual(code, 0)
        self.assertIn("Since the release: 1 no longer reported, 1 new, 0 reported by both.", out.getvalue())
        self.assertEqual(json.loads(js.read_text())["kind"], "eip-differential")
        self.assertTrue(md.read_text().startswith("## EIP differential signal"))

    def test_compare_reads_the_fetch_status(self):
        files = Files()
        self.addCleanup(files.tmp.cleanup)
        status = files.dir / "status.txt"
        status.write_text("no-artefact\n")
        md, js = files.dir / "s.md", files.dir / "s.json"
        with redirect_stdout(io.StringIO()) as out:
            code = diff.main(["compare", "--released", str(files.dir / "none.json"), "--candidate", str(files.dir / "none.json"),
                              "--released-status", str(status), "--markdown", str(md), "--json", str(js)])
        self.assertEqual(code, 0)
        self.assertIn("Not compared: the released review run uploaded no findings.", out.getvalue())
        self.assertEqual(json.loads(js.read_text())["reason"], "no-artefact")

    def test_fetch_writes_the_status(self):
        with tempfile.TemporaryDirectory() as work:
            status = Path(work) / "status.txt"
            with redirect_stdout(io.StringIO()):
                code = diff.main(["fetch", "--out", str(Path(work) / "f.json"), "--status", str(status)],
                                 environ=dict(ENV, EIP_BASE_REF="other"), gh=fake_gh())
            self.assertEqual((code, status.read_text().strip()), (0, "base-not-default"))

    def test_fetch_wiring_fault_exits_1(self):
        with tempfile.TemporaryDirectory() as work, redirect_stdout(io.StringIO()):
            import contextlib
            with contextlib.redirect_stderr(io.StringIO()):
                code = diff.main(["fetch", "--out", str(Path(work) / "f.json"), "--status", str(Path(work) / "s")],
                                 environ={}, gh=fake_gh())
        self.assertEqual(code, 1)


if __name__ == "__main__":
    unittest.main()
