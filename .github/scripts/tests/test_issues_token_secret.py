"""Structure test for the tokens of the linked issue state check (prHygiene.linkedIssue).

The run's own token reaches the Review Host step as EIP_ISSUES_TOKEN, and the optional issues-token secret (reusable workflow) or
input (composite action) as EIP_ISSUES_OTHER_TOKEN, on pull request runs only: both carry the guard of the AI keys, so a merge
queue run gets neither. No other step, job or composite action step reads the secret, the input or the two variables, and the
publish-baseline job never gets them.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/eip-pr-review.yml").read_text())
ACTION_TEXT = (ROOT / "action.yml").read_text()
ACTION = yaml.safe_load(ACTION_TEXT)
GUARD = "github.event.pull_request.number != null"
SECRET = "issues-token"
RUN_VARIABLE = "EIP_ISSUES_TOKEN"
OTHER_VARIABLE = "EIP_ISSUES_OTHER_TOKEN"
HOST_STEP = "Run Review Host"


def workflow_on():
    # PyYAML reads the key `on` as the boolean True.
    return WORKFLOW.get("on", WORKFLOW.get(True))


def mentions_a_token(step):
    text = yaml.safe_dump(step)
    return (re.search(r"(secrets|inputs)\.%s\b" % re.escape(SECRET), text) is not None
            or RUN_VARIABLE in text or OTHER_VARIABLE in text)


class WorkflowIssuesTokenTests(unittest.TestCase):
    def test_the_secret_is_optional_and_described(self):
        spec = workflow_on()["workflow_call"]["secrets"][SECRET]
        self.assertFalse(spec["required"])
        for word in ("Issues: read", OTHER_VARIABLE, "pull request runs only", "no-access"):
            self.assertIn(word, spec["description"])

    def test_the_host_step_maps_both_tokens_with_the_pull_request_guard(self):
        step = next(s for s in WORKFLOW["jobs"]["review"]["steps"] if s["name"] == HOST_STEP)
        self.assertEqual(step["env"][RUN_VARIABLE], "${{ %s && github.token || '' }}" % GUARD)
        self.assertEqual(step["env"][OTHER_VARIABLE], "${{ %s && secrets.%s || '' }}" % (GUARD, SECRET))

    def test_no_other_step_or_job_reads_the_secret_or_the_variables(self):
        readers = []
        for job_name, job in WORKFLOW["jobs"].items():
            for step in job.get("steps", []):
                if mentions_a_token(step):
                    readers.append((job_name, step.get("name")))
        self.assertEqual(readers, [("review", HOST_STEP)])

    def test_the_baseline_job_never_gets_them(self):
        text = yaml.safe_dump(WORKFLOW["jobs"]["publish-baseline"])
        for name in (SECRET, RUN_VARIABLE, OTHER_VARIABLE):
            self.assertNotIn(name, text)

    def test_the_secret_is_not_a_workflow_input_or_output(self):
        self.assertNotIn(SECRET, workflow_on()["workflow_call"].get("inputs", {}))
        self.assertNotRegex(yaml.safe_dump(workflow_on()["workflow_call"].get("outputs", {})), SECRET)

    def test_the_permission_comment_names_the_linked_issue_check(self):
        text = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
        line = next(l for l in text.splitlines() if l.strip().startswith("issues: write"))
        self.assertIn("linked issue", line)


class ActionIssuesTokenTests(unittest.TestCase):
    def test_the_input_is_optional_and_empty_by_default(self):
        spec = ACTION["inputs"][SECRET]
        self.assertFalse(spec["required"])
        self.assertEqual(spec["default"], "")
        self.assertIn("issues: read", spec["description"])

    def test_the_host_step_maps_both_tokens_with_the_pull_request_guard(self):
        step = next(s for s in ACTION["runs"]["steps"] if s.get("name") == HOST_STEP)
        self.assertEqual(step["env"][RUN_VARIABLE], "${{ %s && github.token || '' }}" % GUARD)
        self.assertEqual(step["env"][OTHER_VARIABLE], "${{ %s && inputs.%s || '' }}" % (GUARD, SECRET))

    def test_no_other_step_reads_the_input_or_the_variables(self):
        readers = [s.get("name", s.get("id")) for s in ACTION["runs"]["steps"] if mentions_a_token(s)]
        self.assertEqual(readers, [HOST_STEP])

    def test_the_input_is_not_an_output(self):
        self.assertNotRegex(yaml.safe_dump(ACTION.get("outputs", {})), SECRET)


if __name__ == "__main__":
    unittest.main()
