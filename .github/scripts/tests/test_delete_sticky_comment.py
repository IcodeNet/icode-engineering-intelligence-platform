"""Tests for post-comment false: delete-sticky-comment.js deletes only this review's own comments, and eip-pr-review.yml posts no
comment, keeps the body as an artefact and runs the delete step only then. The self-test reviews set post-comment false, so a
pull request of this repository gets one EIP comment, from the review with the released EIP.

The JavaScript test runs with node and a stub of the github-script objects; it is skipped when node is not installed.
"""
import json
import pathlib
import shutil
import subprocess
import unittest

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[3]
SCRIPT = ROOT / ".github" / "scripts" / "delete-sticky-comment.js"
WORKFLOW = ROOT / ".github" / "workflows" / "eip-pr-review.yml"
SELF_TEST = ROOT / ".github" / "workflows" / "eip-self-test.yml"
NODE = shutil.which("node")

DRIVER = """
const remove = require(process.argv[1]);
const input = JSON.parse(process.argv[2]);
const calls = [];
const github = {
  rest: { issues: { listComments: function listComments() {}, deleteComment: async (p) => { calls.push(p.comment_id); } } },
  paginate: async () => input.comments,
};
const context = { repo: { owner: "acme-co", repo: "acme-orders-web" }, payload: { pull_request: { number: 42 } } };
remove({ github, context, key: input.key }).then((n) => console.log(JSON.stringify({ n, calls })));
"""


def _bot(cid, body):
    return {"id": cid, "user": {"login": "github-actions[bot]", "type": "Bot"}, "body": body}


def _steps():
    workflow = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    for job in workflow["jobs"].values():
        for step in job.get("steps", []):
            yield step


def _step(name):
    return next(s for s in _steps() if s.get("name") == name)


class DeleteScriptTests(unittest.TestCase):
    @unittest.skipUnless(NODE, "node is not installed")
    def test_deletes_only_this_reviews_comments(self):
        comments = [
            _bot(1, "<!-- REVIEW_HOST_REPORT:self-test -->\nold self-test report"),
            _bot(2, "<!-- REVIEW_HOST_REPORT -->\nthe released review's report"),
            {"id": 3, "user": {"login": "byron", "type": "User"}, "body": "<!-- REVIEW_HOST_REPORT:self-test --> quoted by a person"},
            _bot(4, "<!-- REVIEW_HOST_REPORT:other -->\nanother review"),
            _bot(5, "<!-- REVIEW_HOST_REPORT:self-test -->\na duplicate"),
        ]
        out = subprocess.run([NODE, "-e", DRIVER, str(SCRIPT), json.dumps({"key": "self-test", "comments": comments})],
                             capture_output=True, text=True, check=True)
        self.assertEqual({"n": 2, "calls": [1, 5]}, json.loads(out.stdout.strip().splitlines()[-1]))


class WorkflowWiringTests(unittest.TestCase):
    def test_post_comment_defaults_to_true(self):
        workflow = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
        inputs = workflow.get(True, workflow.get("on"))["workflow_call"]["inputs"]
        self.assertEqual("boolean", inputs["post-comment"]["type"])
        self.assertIs(True, inputs["post-comment"]["default"])

    def test_the_comment_steps_follow_post_comment(self):
        self.assertIn("inputs.post-comment &&", _step("Upsert sticky PR comment")["if"])
        self.assertIn("inputs.post-comment &&", _step("List pull request comments for Setup status")["if"])
        self.assertIn("!inputs.post-comment", _step("Upload comment body artifact")["if"])
        self.assertEqual("${{ inputs.artifact-prefix }}-comment", _step("Upload comment body artifact")["with"]["name"])
        self.assertIn("!inputs.post-comment", _step("Delete this review's earlier PR comment")["if"])

    def test_the_self_test_reviews_post_no_comment(self):
        jobs = yaml.safe_load(SELF_TEST.read_text(encoding="utf-8"))["jobs"]
        for name in ("review", "review-shallow"):
            self.assertIs(False, jobs[name]["with"]["post-comment"], name)


if __name__ == "__main__":
    unittest.main()
