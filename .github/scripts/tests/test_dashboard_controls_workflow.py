"""Structure test for eip-dashboard-controls.yml (step 4, part 3, of docs/design/eip-dashboard-issue.md) and its caller
template: called only, least-privilege permissions per job, no concurrency group, pinned actions, every value through
env, EIP outside the workspace, and no checkout of the caller's repository."""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
TEXT = (ROOT / ".github/workflows/eip-dashboard-controls.yml").read_text(encoding="utf-8")
WORKFLOW = yaml.safe_load(TEXT)
TEMPLATE_TEXT = (ROOT / "docs/dashboard-controls-template.yml").read_text(encoding="utf-8")
TEMPLATE = yaml.safe_load(TEMPLATE_TEXT)
JOBS = WORKFLOW["jobs"]


def on(doc):
    return doc.get("on", doc.get(True))


class WorkflowTests(unittest.TestCase):
    def test_called_only_with_documented_inputs(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        self.assertEqual(list(inputs), ["eip-ref", "eip-repository", "review-workflow", "dashboard-workflow"])
        self.assertTrue(inputs["eip-ref"]["required"])
        self.assertEqual(inputs["review-workflow"]["default"], ".github/workflows/eip-review.yml")
        self.assertEqual(inputs["dashboard-workflow"]["default"], ".github/workflows/eip-dashboard-issue.yml")
        self.assertNotIn("secrets", on(WORKFLOW)["workflow_call"])

    def test_least_privilege_per_job(self):
        self.assertEqual(WORKFLOW["permissions"], {})
        self.assertEqual(JOBS["check"]["permissions"], {"contents": "read"})
        self.assertEqual(JOBS["act"]["permissions"], {"issues": "write", "actions": "write"})

    def test_no_concurrency_group_anywhere(self):
        self.assertNotIn("concurrency", WORKFLOW)
        self.assertNotIn("concurrency", TEMPLATE)
        for job in JOBS.values():
            self.assertNotIn("concurrency", job)

    def test_only_body_edits_by_people_on_the_bots_issue(self):
        condition = JOBS["check"]["if"]
        for part in ("github.event.action == 'edited'", "github.event.changes.body",
                     "github.event.issue.user.login == 'github-actions[bot]'", "github.event.sender.type == 'User'"):
            self.assertIn(part, condition)
        condition = JOBS["act"]["if"]
        self.assertEqual(sorted(re.findall(r"needs\.check\.outputs\.outcome == '([a-z]+)'", condition)),
                         ["act", "go", "refuse"])
        self.assertNotIn("!=", condition)
        self.assertEqual(len(re.findall(r"needs\.check\.outputs\.outcome", condition)), 3)  # no other test of it
        self.assertIn("!cancelled()", condition)  # a cancelled run never starts a workflow
        self.assertNotIn("always()", condition)

    def test_values_through_env_only_and_actions_pinned(self):
        for job in JOBS.values():
            for step in job["steps"]:
                self.assertNotIn("${{", step.get("run", ""), step.get("name"))
                if "uses" in step:
                    self.assertRegex(step["uses"], r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
                    self.assertFalse(step["with"]["persist-credentials"])
                    self.assertEqual(step["with"]["repository"], "${{ inputs.eip-repository }}")  # never the caller

    def test_scripts_run_isolated_and_write_outside_the_checkout(self):
        runs = "\n".join(s.get("run", "") for j in JOBS.values() for s in j["steps"])
        for command in ("eip-dashboard-controls-act.py\" check", "eip-dashboard-controls-act.py\" ticks",
                        "eip-dashboard-controls-act.py\" act", "eip-dashboard-controls-issue.py\" collect"):
            self.assertIn('python3 -I "${EIP_DIR}/.github/scripts/' + command, runs)
        self.assertIn('--out "${RUNNER_TEMP}/eip-dashboard-controls/controls-facts.json"', runs)
        names = [s.get("name") for s in JOBS["check"]["steps"]]
        self.assertLess(names.index("Check the edit and the sender"), names.index("Read the controls facts"))
        self.assertLess(names.index("Read the controls facts"), names.index("Run the tamper check and find the new ticks"))

    def test_act_job_gets_only_checked_outputs(self):
        env = JOBS["act"]["steps"][-1]["env"]
        for name in ("OUTCOME", "CODE", "CONTROLS", "SETTING"):
            self.assertTrue(env[name].startswith("${{ needs.check.outputs."), name)


class TemplateTests(unittest.TestCase):
    def test_issues_edited_with_exact_scopes(self):
        self.assertEqual(on(TEMPLATE), {"issues": {"types": ["edited"]}})
        self.assertEqual(TEMPLATE["permissions"], {"contents": "read", "issues": "write", "actions": "write"})
        call = TEMPLATE["jobs"]["controls"]
        self.assertRegex(call["uses"], r"/\.github/workflows/eip-dashboard-controls\.yml@<sha>$")
        self.assertEqual(call["with"], {"eip-ref": "<sha>"})
        self.assertIn("github-actions[bot]", call["if"])


if __name__ == "__main__":
    unittest.main()
