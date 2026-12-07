"""Tests for reporting/repo-health/default_report.py.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import contextlib
import importlib.util
import io
import json
import os
import pathlib
import subprocess
import sys
import tempfile
import unittest

import yaml

REPO_HEALTH = pathlib.Path(__file__).resolve().parents[1] / "repo-health"
SCRIPT = REPO_HEALTH / "default_report.py"
SAMPLE = REPO_HEALTH / "sample-report.json"
FIXTURE = pathlib.Path(__file__).resolve().parent / "fixtures" / "acme-orders-web"


def load_module():
    spec = importlib.util.spec_from_file_location("default_report", SCRIPT)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def run_report(repo, *args):
    return subprocess.run(
        [sys.executable, "-I", str(SCRIPT), "--repo", str(repo), *args],
        capture_output=True,
        text=True,
        check=False,
    )


def scores(report):
    return {c["id"]: c["score"] for c in report["categories"]}


class DefaultReportTests(unittest.TestCase):
    def test_fixture_gives_the_expected_categories_and_scores(self):
        result = run_report(FIXTURE, "--format", "json")
        self.assertEqual(result.returncode, 0, result.stderr)
        report = json.loads(result.stdout)
        self.assertEqual(
            scores(report),
            {"documentation": 25, "ci": 50, "testing": 100, "hygiene": 100},
        )
        self.assertEqual(report["score"], 69)
        ci = next(c for c in report["categories"] if c["id"] == "ci")
        pinned = next(c for c in ci["checks"] if c["id"] == "pinned")
        self.assertEqual(pinned["status"], "fail")
        self.assertIn("actions/setup-python@v5", pinned["detail"])

    def test_markdown_title_is_line_one_and_details_are_numbered(self):
        with tempfile.TemporaryDirectory() as tmp:
            result = run_report(FIXTURE, "--details-dir", tmp)
            names = sorted(p.name for p in pathlib.Path(tmp).iterdir())
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.splitlines()[0], "# Repo health: acme-orders-web (69/100)")
        self.assertEqual(
            names,
            ["01-documentation.md", "02-ci.md", "03-testing.md", "04-hygiene.md"],
        )

    def test_sample_matches_the_generator(self):
        result = run_report(FIXTURE, "--format", "json")
        self.assertEqual(json.loads(SAMPLE.read_text(encoding="utf-8")), json.loads(result.stdout))

    def test_empty_repo_scores_zero_and_still_exits_zero(self):
        with tempfile.TemporaryDirectory() as tmp:
            result = run_report(tmp, "--format", "json")
        self.assertEqual(result.returncode, 0, result.stderr)
        report = json.loads(result.stdout)
        self.assertEqual(scores(report)["documentation"], 0)
        self.assertEqual(scores(report)["testing"], 0)
        self.assertEqual(scores(report)["hygiene"], 100)
        # No workflows: the pinning check is skipped, so CI scores on the one remaining check.
        self.assertEqual(scores(report)["ci"], 0)

    def test_large_file_and_todo_flood_are_flagged(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            (root / "blob.bin").write_bytes(b"\0" * (1024 * 1024 + 1))
            (root / "notes.txt").write_text("TODO fix\n" * 11, encoding="utf-8")
            result = run_report(root, "--format", "json")
        report = json.loads(result.stdout)
        hygiene = next(c for c in report["categories"] if c["id"] == "hygiene")
        self.assertEqual({c["id"]: c["status"] for c in hygiene["checks"]},
                         {"large-files": "fail", "todos": "fail"})
        self.assertEqual(hygiene["score"], 0)

    def test_unreadable_file_is_skipped_and_the_report_is_still_produced(self):
        module = load_module()
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            (root / "README.md").write_text("# acme\n", encoding="utf-8")
            (root / "good.txt").write_text("TODO one\n", encoding="utf-8")
            (root / "broken.txt").write_text("TODO two\nTODO three\n", encoding="utf-8")
            # The walk lists the file; the entry then breaks before the hygiene checks inspect it.
            listed = list(module.walk(root))
            self.assertIn(root / "broken.txt", listed)
            module.walk = lambda _root: iter(listed)
            real_stat = pathlib.Path.stat

            def flaky_stat(self, *args, **kwargs):
                if self.name == "broken.txt":
                    raise OSError("entry vanished")
                return real_stat(self, *args, **kwargs)

            pathlib.Path.stat = flaky_stat
            try:
                report = module.build(root)
                out = io.StringIO()
                with contextlib.redirect_stdout(out):
                    code = module.main(["default_report.py", "--repo", str(root)])
            finally:
                pathlib.Path.stat = real_stat
        self.assertEqual(code, 0)
        self.assertNotIn("unavailable", out.getvalue())
        self.assertTrue(out.getvalue().startswith("# Repo health:"))
        hygiene = next(c for c in report["categories"] if c["id"] == "hygiene")
        todos = next(c for c in hygiene["checks"] if c["id"] == "todos")
        self.assertEqual(todos["detail"], "1 marker(s)")

    def test_symlinked_workflow_file_is_not_read(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp) / "repo"
            workflows = root / ".github" / "workflows"
            workflows.mkdir(parents=True)
            outside = pathlib.Path(tmp) / "outside.yml"
            outside.write_text("steps:\n  - uses: acme-co/tool@v1\n", encoding="utf-8")
            (workflows / "ci.yml").write_text("steps:\n  - uses: ./local\n", encoding="utf-8")
            try:
                (workflows / "linked.yml").symlink_to(outside)
            except OSError:
                self.skipTest("symlinks are not available")
            module = load_module()
            self.assertEqual([p.name for p in module.workflow_files(root)], ["ci.yml"])
            result = run_report(root, "--format", "json")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn("acme-co/tool", result.stdout)

    def test_unreadable_subdirectory_skips_only_that_directory(self):
        if hasattr(os, "geteuid") and os.geteuid() == 0:
            self.skipTest("permissions are not enforced for root")
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            (root / "README.md").write_text("# acme\n", encoding="utf-8")
            locked = root / "locked"
            locked.mkdir()
            (locked / "test_hidden.py").write_text("x = 1\n", encoding="utf-8")
            os.chmod(locked, 0)
            try:
                try:
                    os.listdir(locked)
                    self.skipTest("chmod has no effect here")
                except PermissionError:
                    pass
                result = run_report(root, "--format", "json")
            finally:
                os.chmod(locked, 0o700)
        self.assertEqual(result.returncode, 0, result.stderr)
        report = json.loads(result.stdout)
        self.assertEqual(scores(report)["documentation"], 25)
        self.assertNotIn("unavailable", result.stdout)

    def test_oversized_workflow_file_is_read_only_up_to_the_cap(self):
        module = load_module()
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp) / "big.yml"
            path.write_bytes(b"#" * (module.LARGE_FILE_BYTES + 4096) + b"\n- uses: acme-co/tail@v1\n")
            text = module.read_workflow(path)
        self.assertEqual(len(text), module.LARGE_FILE_BYTES)
        self.assertNotIn("acme-co/tail", text)

    def test_unexpected_error_still_exits_zero_with_fallback_output(self):
        module = load_module()

        def boom(*_args):
            raise ValueError("unexpected failure")

        module.build = boom
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = module.main(["default_report.py", "--repo", str(FIXTURE)])
        self.assertEqual(code, 0)
        self.assertTrue(out.getvalue().startswith("# Repo health: report unavailable"))
        self.assertIn("unexpected failure", out.getvalue())

    def test_very_deep_tree_does_not_raise_recursion_error(self):
        depth = 1300
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            start = os.getcwd()
            try:
                os.chdir(root)
                for _ in range(depth):
                    os.mkdir("d")
                    os.chdir("d")
            except OSError:
                self.skipTest("path is too deep for this file system")
            finally:
                os.chdir(start)
            result = run_report(root, "--format", "json")
            # Remove the deep tree from the bottom so cleanup does not hit path limits.
            try:
                os.chdir(root)
                for _ in range(depth):
                    os.chdir("d")
                for _ in range(depth):
                    os.chdir("..")
                    os.rmdir("d")
            finally:
                os.chdir(start)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn("unavailable", result.stdout)

    def test_unreadable_repo_path_still_exits_zero(self):
        result = run_report(FIXTURE / "does-not-exist")
        self.assertEqual(result.returncode, 0)
        self.assertTrue(result.stdout.startswith("# Repo health: report unavailable"))


class DefaultWorkflowTests(unittest.TestCase):
    def render_default(self):
        return subprocess.run(
            [sys.executable, "-I", str(REPO_HEALTH / "render.py"), "--default"],
            capture_output=True,
            text=True,
            check=False,
        )

    def test_default_workflow_renders_without_pnpm(self):
        result = self.render_default()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertNotIn("pnpm", result.stdout)
        workflow = yaml.safe_load(result.stdout)
        params = json.loads((REPO_HEALTH / "params-default.json").read_text(encoding="utf-8"))
        generate = next(s for s in workflow["jobs"]["health"]["steps"] if s.get("name") == "Generate report")
        self.assertIn(params["REPORT_COMMAND"], generate["run"])
        self.assertEqual(workflow["permissions"], {"contents": "read", "issues": "write"})

    def test_report_output_feeds_the_workflow_publish_step(self):
        # The publish step takes the issue title from line 1 and one comment per detail file.
        with tempfile.TemporaryDirectory() as tmp:
            result = run_report(FIXTURE, "--details-dir", tmp)
            title = result.stdout.splitlines()[0]
            self.assertTrue(title.startswith("# "))
            self.assertEqual(len(list(pathlib.Path(tmp).glob("*.md"))), 4)


if __name__ == "__main__":
    unittest.main()
