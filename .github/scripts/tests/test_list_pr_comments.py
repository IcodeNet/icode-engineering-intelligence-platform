"""Tests for .github/scripts/list-pr-comments.js, the script behind the "List pull request comments for Setup status" step.

It runs the script with node and a stub of the github-script objects: a paginating client, the event context and core.
Skipped when node is not installed.
"""
import json
import pathlib
import re
import shutil
import subprocess
import tempfile
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[3]
SCRIPT = ROOT / ".github" / "scripts" / "list-pr-comments.js"
WORKFLOW = ROOT / ".github" / "workflows" / "eip-pr-review.yml"
NODE = shutil.which("node")

DRIVER = """
const list = require(process.argv[1]);
const input = JSON.parse(process.argv[3]);
const calls = [], outputs = {};
const listComments = function listComments() {};
const github = {
  rest: { issues: { listComments } },
  paginate: async (fn, params) => { calls.push({ sameFn: fn === listComments, params }); return input.comments; },
};
const context = { repo: { owner: "acme-co", repo: "acme-orders-web" }, payload: { pull_request: { number: 42 } } };
const core = { setOutput: (k, v) => { outputs[k] = v; } };
list({ github, context, core, dir: process.argv[2] }).then(() => console.log(JSON.stringify({ calls, outputs })));
"""


@unittest.skipUnless(NODE, "node is not installed")
class ListPrCommentsTests(unittest.TestCase):
    def run_script(self, comments):
        with tempfile.TemporaryDirectory() as tmp:
            target = pathlib.Path(tmp, "nested", "eip-setup-status")  # the directory does not exist yet
            done = subprocess.run([NODE, "-e", DRIVER, "--", str(SCRIPT), str(target), json.dumps({"comments": comments})],
                                  capture_output=True, text=True, check=False)
            self.assertEqual(done.returncode, 0, done.stderr)
            info = json.loads(done.stdout)
            written = json.loads((target / "comments.json").read_text(encoding="utf-8"))
            self.assertEqual(info["outputs"], {"path": str(target / "comments.json")})
            return info, written

    def test_lists_the_comments_of_the_pull_request_with_pagination(self):
        info, _ = self.run_script([])
        self.assertEqual(len(info["calls"]), 1)
        self.assertTrue(info["calls"][0]["sameFn"])
        self.assertEqual(info["calls"][0]["params"],
                         {"owner": "acme-co", "repo": "acme-orders-web", "issue_number": 42, "per_page": 100})

    def test_keeps_only_the_author_type_login_and_the_body(self):
        _, written = self.run_script([
            {"id": 1, "html_url": "https://github.example/c/1", "user": {"login": "someone", "type": "User"}, "body": "hello"},
            {"id": 2, "user": {"login": "github-actions[bot]", "type": "Bot"}, "body": "<!-- REVIEW_HOST_REPORT -->"},
        ])
        self.assertEqual(written, [{"userType": "User", "login": "someone", "body": "hello"},
                                   {"userType": "Bot", "login": "github-actions[bot]", "body": "<!-- REVIEW_HOST_REPORT -->"}])

    def test_a_deleted_author_and_an_empty_body_become_empty_strings(self):
        _, written = self.run_script([{"user": None, "body": None}, {"body": "x"}])
        self.assertEqual(written, [{"userType": "", "login": "", "body": ""}, {"userType": "", "login": "", "body": "x"}])

    def test_no_comments_writes_an_empty_list(self):
        _, written = self.run_script([])
        self.assertEqual(written, [])


class WorkflowWiringTests(unittest.TestCase):
    def test_the_step_runs_the_script_from_the_pinned_eip_checkout(self):
        text = WORKFLOW.read_text(encoding="utf-8")
        step = text.split("- name: List pull request comments for Setup status", 1)[1].split("- name:", 1)[0]
        self.assertIn('.eip-repo/.github/scripts/list-pr-comments.js', step)
        self.assertIn('RUNNER_TEMP + "/eip-setup-status"', step)
        self.assertNotIn("listComments", step)
        self.assertTrue(SCRIPT.is_file())

    def test_the_step_runs_only_when_setup_status_needs_attention(self):
        text = WORKFLOW.read_text(encoding="utf-8")
        step = text.split("- name: List pull request comments for Setup status", 1)[1].split("- name:", 1)[0]
        condition = re.search(r"^\s+if:\s*(.+)$", step, re.MULTILINE)
        self.assertIsNotNone(condition, "the listing step has an if:")
        self.assertIn("steps.setupstatus.outputs.needs-attention", condition.group(1))


if __name__ == "__main__":
    unittest.main()
