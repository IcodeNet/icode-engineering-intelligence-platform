"""Structure test for the tokens of the one-pull-request override (prHygiene.overrides).

The run's own token reaches the Review Host step as EIP_OVERRIDE_TOKEN, and the optional org-read-token secret (reusable workflow)
or input (composite action) as EIP_ORG_READ_TOKEN. Both carry a guard: only a pull request run or a merge queue run gets them, never another event. No other step, job or composite action step reads the secret, the input or the two
variables, and the publish-baseline job never gets them. The token is only read from, so no permission is added.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW_TEXT = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
WORKFLOW = yaml.safe_load(WORKFLOW_TEXT)
ACTION = yaml.safe_load((ROOT / "action.yml").read_text())
GUARD = "(github.event_name == 'pull_request' || github.event_name == 'merge_group')"
SECRET = "org-read-token"
RUN_VARIABLE = "EIP_OVERRIDE_TOKEN"
ORG_VARIABLE = "EIP_ORG_READ_TOKEN"
HOST_STEP = "Run Review Host"


def workflow_on():
    return WORKFLOW.get("on", WORKFLOW.get(True))


def mentions_a_token(step):
    text = yaml.safe_dump(step)
    return (re.search(r"(secrets|inputs)\.%s\b" % re.escape(SECRET), text) is not None
            or RUN_VARIABLE in text or ORG_VARIABLE in text)


class WorkflowOrgReadTokenTests(unittest.TestCase):
    def test_the_secret_is_optional_and_described(self):
        spec = workflow_on()["workflow_call"]["secrets"][SECRET]
        self.assertFalse(spec["required"])
        for word in ("members read", ORG_VARIABLE, "pull request and merge queue runs only", "team-unresolved"):
            self.assertIn(word, spec["description"])

    def test_the_host_step_maps_both_tokens(self):
        step = next(s for s in WORKFLOW["jobs"]["review"]["steps"] if s["name"] == HOST_STEP)
        self.assertEqual(step["env"][ORG_VARIABLE], "${{ %s && secrets.%s || '' }}" % (GUARD, SECRET))
        # Both reach the host on pull request and merge queue runs only, never on another event.
        self.assertEqual(step["env"][RUN_VARIABLE], "${{ %s && github.token || '' }}" % GUARD)

    def test_no_other_step_or_job_reads_the_secret_or_the_variables(self):
        readers = [(job_name, step.get("name")) for job_name, job in WORKFLOW["jobs"].items()
                   for step in job.get("steps", []) if mentions_a_token(step)]
        self.assertEqual(readers, [("review", HOST_STEP)])

    def test_the_baseline_job_never_gets_them(self):
        text = yaml.safe_dump(WORKFLOW["jobs"]["publish-baseline"])
        for name in (SECRET, RUN_VARIABLE, ORG_VARIABLE):
            self.assertNotIn(name, text)

    def test_the_secret_is_not_an_input_or_an_output(self):
        self.assertNotIn(SECRET, workflow_on()["workflow_call"].get("inputs", {}))
        self.assertNotRegex(yaml.safe_dump(workflow_on()["workflow_call"].get("outputs", {})), SECRET)

    def test_the_override_adds_no_permission(self):
        self.assertEqual(WORKFLOW["permissions"], {"contents": "read", "pull-requests": "write", "issues": "write", "security-events": "write"})


class ActionOrgReadTokenTests(unittest.TestCase):
    def test_the_input_is_optional_and_empty_by_default(self):
        spec = ACTION["inputs"][SECRET]
        self.assertFalse(spec["required"])
        self.assertEqual(spec["default"], "")
        self.assertIn("team-unresolved", spec["description"])

    def test_the_host_step_maps_both_tokens(self):
        step = next(s for s in ACTION["runs"]["steps"] if s.get("name") == HOST_STEP)
        self.assertEqual(step["env"][ORG_VARIABLE], "${{ %s && inputs.%s || '' }}" % (GUARD, SECRET))
        self.assertEqual(step["env"][RUN_VARIABLE], "${{ %s && github.token || '' }}" % GUARD)

    def test_no_other_step_reads_the_input_or_the_variables(self):
        readers = [s.get("name", s.get("id")) for s in ACTION["runs"]["steps"] if mentions_a_token(s)]
        self.assertEqual(readers, [HOST_STEP])

    def test_the_input_is_not_an_output(self):
        self.assertNotRegex(yaml.safe_dump(ACTION.get("outputs", {})), SECRET)


if __name__ == "__main__":
    unittest.main()
