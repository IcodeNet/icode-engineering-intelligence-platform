"""Tests for reporting/repo-health/default_report.py.

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import json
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
