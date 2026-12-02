"""Structure test for the optional azure-devops-pat secret of the reusable workflow.

The token reaches the Review Host step as EIP_AZURE_DEVOPS_PAT on pull request runs only (the guard of the AI keys), and no
other step, job or composite action step reads it. The composite action has no secret input: the caller sets the variable.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW_PATH = ROOT / ".github/workflows/eip-pr-review.yml"
WORKFLOW = yaml.safe_load(WORKFLOW_PATH.read_text())
ACTION = yaml.safe_load((ROOT / "action.yml").read_text())
GUARD = "github.event.pull_request.number != null"
SECRET = "azure-devops-pat"
VARIABLE = "EIP_AZURE_DEVOPS_PAT"


def workflow_on():
    # PyYAML reads the key `on` as the boolean True.
    return WORKFLOW.get("on", WORKFLOW.get(True))


class AzureDevOpsSecretTests(unittest.TestCase):
    def test_the_secret_is_optional_and_described(self):
        spec = workflow_on()["workflow_call"]["secrets"][SECRET]
        self.assertFalse(spec["required"])
        for word in ("Work Items: Read", VARIABLE, "pull request runs only"):
            self.assertIn(word, spec["description"])

    def test_the_host_step_maps_it_with_the_pull_request_guard(self):
        step = next(s for s in WORKFLOW["jobs"]["review"]["steps"] if s["name"] == "Run Review Host")
        self.assertEqual(step["env"][VARIABLE], "${{ %s && secrets.%s || '' }}" % (GUARD, SECRET))

    def test_no_other_step_or_job_reads_the_secret(self):
        readers = []
        for job_name, job in WORKFLOW["jobs"].items():
            for step in job.get("steps", []):
                if re.search(r"secrets\.%s\b" % SECRET, yaml.safe_dump(step)):
                    readers.append((job_name, step["name"]))
        self.assertEqual(readers, [("review", "Run Review Host")])

    def test_the_baseline_job_never_gets_it(self):
        job = WORKFLOW["jobs"]["publish-baseline"]
        text = yaml.safe_dump(job)
        self.assertNotIn(SECRET, text)
        self.assertNotIn(VARIABLE, text)

    def test_the_secret_is_not_a_workflow_input_or_output(self):
        self.assertNotIn(SECRET, workflow_on()["workflow_call"].get("inputs", {}))
        self.assertNotRegex(yaml.safe_dump(workflow_on()["workflow_call"].get("outputs", {})), SECRET)

    def test_the_composite_action_has_no_secret_input_and_does_not_map_the_variable(self):
        self.assertNotIn(SECRET, ACTION.get("inputs", {}))
        for name in ACTION.get("inputs", {}):
            self.assertNotRegex(name, r"(?i)devops|pat$")
        for step in ACTION["runs"]["steps"]:
            self.assertNotIn(VARIABLE, step.get("env", {}), step.get("name", step.get("id")))

    def test_the_action_comment_tells_the_caller_to_set_the_variable(self):
        text = (ROOT / "action.yml").read_text()
        self.assertRegex(text, r"AI and storage credentials are not inputs")
        self.assertIn(VARIABLE, text)


if __name__ == "__main__":
    unittest.main()
