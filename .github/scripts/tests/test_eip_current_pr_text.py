"""Tests for eip-current-pr-text.py and for the rerun step of eip-pr-review.yml that uses it.

A rerun reads the pull request's current title and description. The text is untrusted, so it must reach the Review Host through
files and the host step's own variables, never through a command line, GITHUB_ENV or GITHUB_OUTPUT.
"""
import importlib.util
import io
import subprocess
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
SPEC = importlib.util.spec_from_file_location("eip_current_pr_text", HERE.parent / "eip-current-pr-text.py")
mod = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(mod)

REPO = "acme-co/acme-orders-web"
HEAD = "a" * 40
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/eip-pr-review.yml").read_text())
STEPS = WORKFLOW["jobs"]["review"]["steps"]


def env(out, **extra):
    values = {"EIP_REPOSITORY": REPO, "EIP_PR_NUMBER": "7", "EIP_HEAD_SHA": HEAD, "EIP_RUN_ATTEMPT": "2", "EIP_OUT_DIR": str(out)}
    values.update(extra)
    return values


def pull(**extra):
    item = {"number": 7, "title": "Add retry to the order export", "body": "## Summary\nEdited text", "head": {"sha": HEAD}}
    item.update(extra)
    return item


def run(out, fetch, **extra):
    with redirect_stdout(io.StringIO()):
        return mod.run(env(out, **extra), fetch)


class ScriptTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.out = Path(self._tmp.name) / "eip-pr-text"
        self.addCleanup(self._tmp.cleanup)

    def test_a_rerun_writes_the_current_text(self):
        calls = []
        self.assertEqual(run(self.out, lambda path: calls.append(path) or pull()), "written")
        self.assertEqual(calls, [f"repos/{REPO}/pulls/7"])
        self.assertEqual((self.out / "title.txt").read_text(), "Add retry to the order export")
        self.assertEqual((self.out / "body.txt").read_text(), "## Summary\nEdited text")

    def test_the_first_attempt_writes_nothing_and_calls_nothing(self):
        calls = []
        self.assertEqual(run(self.out, lambda path: calls.append(path) or pull(), EIP_RUN_ATTEMPT="1"), "first-attempt")
        self.assertEqual(calls, [])
        self.assertFalse(self.out.exists())

    def test_the_body_is_cut_to_8192_characters_and_the_title_to_1024(self):
        run(self.out, lambda path: pull(body="b" * 20000, title="t" * 5000))
        self.assertEqual(len((self.out / "body.txt").read_text()), 8192)
        self.assertEqual(len((self.out / "title.txt").read_text()), 1024)

    def test_hostile_text_is_written_as_it_is_and_only_to_files(self):
        hostile = "line\nEOF\nEIP_PR_TITLE=x\n::set-output name=a::b\n$(id) `id` ${{ secrets.X }}\x00end"
        run(self.out, lambda path: pull(title=hostile, body=hostile))
        expected = hostile.replace("\x00", "")
        self.assertEqual((self.out / "body.txt").read_text(), expected)
        self.assertEqual(sorted(p.name for p in self.out.iterdir()), ["body.txt", "title.txt"])

    def test_a_null_body_is_empty_and_non_text_is_empty(self):
        run(self.out, lambda path: pull(body=None, title=12))
        self.assertEqual((self.out / "body.txt").read_text(), "")
        self.assertEqual((self.out / "title.txt").read_text(), "")

    def test_a_lone_surrogate_does_not_crash(self):
        run(self.out, lambda path: pull(body="a\ud800b"))
        self.assertTrue((self.out / "body.txt").exists())

    def test_a_newer_head_commit_keeps_the_event_text(self):
        self.assertEqual(run(self.out, lambda path: pull(head={"sha": "b" * 40})), "head-moved")
        self.assertFalse((self.out / "title.txt").exists())

    def test_another_pull_request_in_the_answer_is_refused(self):
        self.assertEqual(run(self.out, lambda path: pull(number=8)), "head-moved")

    def test_an_unreadable_pull_request_keeps_the_event_text_and_warns(self):
        def boom(path):
            raise RuntimeError("HTTP 502")
        buf = io.StringIO()
        with redirect_stdout(buf):
            self.assertEqual(mod.run(env(self.out), boom), "unreadable")
        self.assertIn("::warning", buf.getvalue())
        self.assertFalse((self.out / "title.txt").exists())

    def test_old_files_are_removed_before_anything_is_read(self):
        self.out.mkdir()
        (self.out / "title.txt").write_text("stale")
        (self.out / "body.txt").write_text("stale")
        run(self.out, lambda path: pull(head={"sha": "b" * 40}))
        self.assertFalse((self.out / "title.txt").exists())
        self.assertFalse((self.out / "body.txt").exists())

    def test_wiring_faults(self):
        for name, value in (("EIP_REPOSITORY", "a/b/c"), ("EIP_PR_NUMBER", "7; id"), ("EIP_HEAD_SHA", "abc"),
                            ("EIP_RUN_ATTEMPT", "0"), ("EIP_OUT_DIR", "relative/dir"), ("EIP_OUT_DIR", "")):
            with self.assertRaises(mod.ConfigError, msg=(name, value)):
                mod.run(env(self.out, **{name: value}), lambda path: pull())
        with redirect_stdout(io.StringIO()):
            self.assertEqual(mod.main(env(self.out, EIP_PR_NUMBER="x"), lambda path: pull()), 1)


class WorkflowWiringTests(unittest.TestCase):
    STEP = next(s for s in STEPS if s.get("name") == "Read the current title and description on a rerun")
    HOST = next(s for s in STEPS if s.get("name") == "Run Review Host")

    def test_the_step_runs_only_on_a_rerun_of_a_pull_request_run(self):
        cond = self.STEP["if"]
        for part in ("github.run_attempt > 1", "github.event.pull_request.number != null", "inputs.eip-ref != ''"):
            self.assertIn(part, cond)

    def test_the_step_is_before_the_host_and_never_stops_the_run(self):
        names = [s.get("name") for s in STEPS]
        self.assertLess(names.index(self.STEP["name"]), names.index("Run Review Host"))
        self.assertIs(self.STEP["continue-on-error"], True)
        self.assertEqual(self.STEP["timeout-minutes"], 2)

    def test_the_step_takes_everything_through_env_and_has_no_expression_in_run(self):
        self.assertNotIn("${{", self.STEP["run"])
        self.assertEqual(self.STEP["env"]["EIP_PR_NUMBER"], "${{ github.event.pull_request.number }}")
        self.assertEqual(self.STEP["env"]["EIP_HEAD_SHA"], "${{ github.event.pull_request.head.sha || github.event.merge_group.head_sha }}")
        self.assertEqual(self.STEP["env"]["EIP_OUT_DIR"], "${{ runner.temp }}/eip-pr-text")
        self.assertNotIn("pull_request.title", str(self.STEP))
        self.assertNotIn("pull_request.body", str(self.STEP))

    def test_the_text_never_goes_through_github_env_or_output(self):
        for step in (self.STEP, self.HOST):
            self.assertNotIn("GITHUB_ENV", str(step))
        script = (ROOT / ".github/scripts/eip-current-pr-text.py").read_text()
        self.assertNotIn("GITHUB_ENV", script.split('"""', 2)[2])
        self.assertNotIn("GITHUB_OUTPUT", script.split('"""', 2)[2])

    def test_the_host_step_reads_the_files_into_its_own_variables(self):
        self.assertEqual(self.HOST["env"]["EIP_RUN_ATTEMPT"], "${{ github.run_attempt }}")
        self.assertIn('"${EIP_RUN_ATTEMPT}" -gt 1', self.HOST["run"])
        self.assertEqual(self.HOST["env"]["EIP_PR_TEXT_DIR"], "${{ runner.temp }}/eip-pr-text")
        self.assertEqual(self.HOST["env"]["EIP_PR_TITLE"], "${{ github.event.pull_request.title }}")
        run = self.HOST["run"]
        self.assertIn('EIP_PR_TITLE="$(<"${EIP_PR_TEXT_DIR}/title.txt")"', run)
        self.assertIn('EIP_PR_BODY="$(<"${EIP_PR_TEXT_DIR}/body.txt")"', run)
        self.assertLess(run.index("title.txt"), run.index("${#EIP_PR_BODY}"), "the 8,192 character cut stays after the read")

    def test_the_host_step_run_script_uses_the_files_when_present_and_the_event_otherwise(self):
        with tempfile.TemporaryDirectory() as tmp:
            script = ('if [[ "${EIP_RUN_ATTEMPT}" -gt 1 && -f "${EIP_PR_TEXT_DIR}/title.txt" && -f "${EIP_PR_TEXT_DIR}/body.txt" ]]; then\n'
                      '  EIP_PR_TITLE="$(<"${EIP_PR_TEXT_DIR}/title.txt")"\n  EIP_PR_BODY="$(<"${EIP_PR_TEXT_DIR}/body.txt")"\n'
                      '  export EIP_PR_TITLE EIP_PR_BODY\nfi\nprintf "%s|%s" "$EIP_PR_TITLE" "$EIP_PR_BODY"\n')
            for files, expected in ((False, "event title|event body"), (True, '$(id) `x`|line1\nEOF')):
                if files:
                    (Path(tmp) / "title.txt").write_text("$(id) `x`")
                    (Path(tmp) / "body.txt").write_text("line1\nEOF\n")
                done = subprocess.run(["bash", "-c", script], capture_output=True, text=True, check=True,
                                      env={"PATH": "/usr/bin:/bin", "EIP_PR_TEXT_DIR": tmp, "EIP_PR_TITLE": "event title", "EIP_PR_BODY": "event body", "EIP_RUN_ATTEMPT": "2"})
                self.assertEqual(done.stdout, expected)


if __name__ == "__main__":
    unittest.main()
