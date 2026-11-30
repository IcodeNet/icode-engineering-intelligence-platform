"""Tests for reporting/repo-health/render.py.

Run from the repository root:
    python3 -m pip install pyyaml
    python3 -m unittest discover -s reporting/tests -v
"""
import json
import pathlib
import re
import subprocess
import sys
import tempfile
import unittest

import yaml

REPO_HEALTH = pathlib.Path(__file__).resolve().parents[1] / "repo-health"
RENDER = REPO_HEALTH / "render.py"
PARAMS = REPO_HEALTH / "params.json"
PLACEHOLDER = re.compile(r"\{\{([A-Z_]+)\}\}")


def run_render(*args):
    return subprocess.run(
        [sys.executable, "-I", str(RENDER), *args],
        capture_output=True,
        text=True,
        check=False,
    )


class RenderTests(unittest.TestCase):
    def test_fails_when_a_parameter_is_missing(self):
        params = json.loads(PARAMS.read_text(encoding="utf-8"))
        del params["CRON"]
        with tempfile.TemporaryDirectory() as tmp:
            partial = pathlib.Path(tmp) / "params.json"
            partial.write_text(json.dumps(params), encoding="utf-8")
            result = run_render(str(partial))

        self.assertNotEqual(result.returncode, 0)
        self.assertIn("missing params", result.stderr)
        self.assertIn("CRON", result.stderr)
        self.assertEqual(result.stdout, "", "no partial workflow should be printed")

    def test_renders_a_valid_workflow(self):
        result = run_render()
        self.assertEqual(result.returncode, 0, result.stderr)
        rendered = result.stdout

        # GitHub expressions (${{ ... }}) are expected; template placeholders ({{NAME}}) are not.
        self.assertIsNone(PLACEHOLDER.search(rendered), "every placeholder should be filled")

        workflow = yaml.safe_load(rendered)
        params = json.loads(PARAMS.read_text(encoding="utf-8"))

        # PyYAML (YAML 1.1) reads the bare key `on` as boolean True.
        triggers = workflow.get("on", workflow.get(True))
        self.assertEqual(workflow["name"], params["WORKFLOW_NAME"])
        self.assertEqual(triggers["schedule"][0]["cron"], params["CRON"])
        self.assertIn("workflow_dispatch", triggers)

        # Never blocks PRs: no pull_request trigger, and only read code / write issues.
        self.assertNotIn("pull_request", triggers)
        self.assertEqual(workflow["permissions"], {"contents": "read", "issues": "write"})

        job = workflow["jobs"]["health"]
        self.assertEqual(job["name"], params["JOB_NAME"])
        steps = job["steps"]
        self.assertTrue(any(s.get("uses") == params["SETUP_ACTION_PATH"] for s in steps))
        publish = next(s for s in steps if s.get("name", "").startswith("Open issue"))
        self.assertIn(f"--label {params['ISSUE_LABEL']}", publish["run"])
        self.assertIn(f"{params['DETAILS_DIR']}/*.md", publish["run"])
        generate = next(s for s in steps if s.get("name") == "Generate report")
        self.assertIn(params["SCANNER_ID_VAR"], generate["env"])
        self.assertIn(params["SCANNER_SECRET_VAR"], generate["env"])

    def render_with(self, **overrides):
        params = json.loads(PARAMS.read_text(encoding="utf-8"))
        params.update(overrides)
        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp) / "params.json"
            path.write_text(json.dumps(params), encoding="utf-8")
            return run_render(str(path))

    def assert_names_survive(self, workflow_name, job_name):
        result = self.render_with(WORKFLOW_NAME=workflow_name, JOB_NAME=job_name)
        self.assertEqual(result.returncode, 0, result.stderr)
        workflow = yaml.safe_load(result.stdout)
        self.assertEqual(workflow["name"], workflow_name)
        self.assertEqual(workflow["jobs"]["health"]["name"], job_name)

    def test_names_with_double_quotes_stay_valid_yaml(self):
        self.assert_names_survive('Repo "health" report', 'The "weekly" job')

    def test_names_with_colon_space_stay_valid_yaml(self):
        self.assert_names_survive("Repo health: weekly", "Health: score # not a comment")

    def test_multiline_value_is_rejected(self):
        result = self.render_with(CRON_NOTE="line one\nline two")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("single-line", result.stderr)
        self.assertEqual(result.stdout, "")

    def test_missing_params_file_gives_a_clear_message(self):
        with tempfile.TemporaryDirectory() as tmp:
            result = run_render(str(pathlib.Path(tmp) / "does-not-exist.json"))
        self.assertEqual(result.returncode, 1)
        self.assertIn("params file not found", result.stderr)
        self.assertNotIn("Traceback", result.stderr)
        self.assertEqual(result.stdout, "")

    def test_detail_loop_tolerates_an_empty_folder(self):
        result = run_render()
        publish = next(
            s for s in yaml.safe_load(result.stdout)["jobs"]["health"]["steps"]
            if s.get("name", "").startswith("Open issue")
        )
        self.assertIn("shopt -s nullglob", publish["run"])

    def test_actions_are_pinned_to_commit_shas(self):
        result = run_render()
        for step in yaml.safe_load(result.stdout)["jobs"]["health"]["steps"]:
            uses = step.get("uses", "")
            if uses and not uses.startswith("./"):
                self.assertRegex(uses, r"@[0-9a-f]{40}$", uses)

    def test_shipped_params_cover_every_placeholder(self):
        template = (REPO_HEALTH / "repo-health.template.yml").read_text(encoding="utf-8")
        params = json.loads(PARAMS.read_text(encoding="utf-8"))
        used = set(PLACEHOLDER.findall(template))
        self.assertEqual(sorted(used - params.keys()), [])


if __name__ == "__main__":
    unittest.main()
