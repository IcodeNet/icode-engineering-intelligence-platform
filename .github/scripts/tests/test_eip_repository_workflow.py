"""Structure and behaviour test for the `eip-repository` and `eip-signer-repository` inputs.

Both the reusable workflow (eip-pr-review.yml) and the composite action (action.yml) take the repository that supplies EIP
(`eip-repository`) and the repository whose release workflow must have signed the prebuilt Review Host (`eip-signer-repository`).
Both default to the upstream repository. The values are validated as owner/name before any checkout, reach scripts through env only,
and attestation verification cannot be switched off from either entry point.
"""
import os
import re
import subprocess
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW_TEXT = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
ACTION_TEXT = (ROOT / "action.yml").read_text()
WORKFLOW = yaml.safe_load(WORKFLOW_TEXT)
ACTION = yaml.safe_load(ACTION_TEXT)
UPSTREAM = "IcodeNet/icode-engineering-intelligence-platform"
STEP_NAME = "Validate EIP repository inputs"
JOBS = ("review", "publish-baseline")
INPUT_EXPRESSIONS = ("${{ inputs.eip-repository }}", "${{ inputs.eip-signer-repository }}")


def workflow_inputs():
    return WORKFLOW.get("on", WORKFLOW.get(True))["workflow_call"]["inputs"]


def all_steps():
    for job in JOBS:
        for step in WORKFLOW["jobs"][job]["steps"]:
            yield job, step


def run_validation(job, repository, signer):
    step = next(s for s in WORKFLOW["jobs"][job]["steps"] if s.get("name") == STEP_NAME)
    env = {"PATH": os.environ["PATH"], "EIP_REPOSITORY": repository, "EIP_SIGNER_REPOSITORY": signer}
    return subprocess.run(["bash", "-c", step["run"]], env=env, capture_output=True, text=True)


class InputDefinitionTests(unittest.TestCase):
    def test_workflow_inputs_are_optional_strings_defaulting_to_upstream(self):
        for name in ("eip-repository", "eip-signer-repository"):
            spec = workflow_inputs()[name]
            self.assertEqual(spec["type"], "string", name)
            self.assertEqual(spec["default"], UPSTREAM, name)
            self.assertFalse(spec["required"], name)

    def test_action_inputs_are_optional_and_default_to_upstream(self):
        for name in ("eip-repository", "eip-signer-repository"):
            spec = ACTION["inputs"][name]
            self.assertEqual(spec["default"], UPSTREAM, name)
            self.assertFalse(spec["required"], name)

    def test_descriptions_say_what_the_signer_input_does_and_that_verification_stays_on(self):
        text = workflow_inputs()["eip-signer-repository"]["description"]
        self.assertIn("always verified", text)
        self.assertIn("mirror", text)
        self.assertIn("fork", text)
        self.assertIn("always verified", ACTION["inputs"]["eip-signer-repository"]["description"])


class WorkflowStructureTests(unittest.TestCase):
    def test_upstream_name_is_a_default_only_in_the_input_block_and_in_messages(self):
        for number, line in enumerate(WORKFLOW_TEXT.splitlines(), 1):
            if UPSTREAM not in line:
                continue
            self.assertTrue(line.strip().startswith(("default:", 'echo "::error title=eip-ref is empty')), f"line {number}: {line.strip()[:80]}")

    def test_every_checkout_of_eip_names_the_input(self):
        checkouts = [(job, s) for job, s in all_steps() if "EIP" in s.get("name", "") and str(s.get("uses", "")).startswith("actions/checkout")]
        self.assertEqual(len(checkouts), 3)
        for job, step in checkouts:
            self.assertEqual(step["with"]["repository"], "${{ inputs.eip-repository }}", step["name"])
            self.assertIs(step["with"]["persist-credentials"], False, step["name"])

    def test_the_download_step_gets_both_repositories_through_env(self):
        steps = [(job, s) for job, s in all_steps() if s.get("name") == "Download and verify prebuilt Review Host"]
        self.assertEqual(len(steps), 2)
        for job, step in steps:
            self.assertEqual(step["env"]["EIP_REPOSITORY"], "${{ inputs.eip-repository }}", job)
            self.assertEqual(step["env"]["EIP_SIGNER_REPOSITORY"], "${{ inputs.eip-signer-repository }}", job)
            self.assertNotIn("EIP_VERIFY_ATTESTATION", step["env"], job)

    def test_inputs_never_appear_in_a_run_body(self):
        for job, step in all_steps():
            run = step.get("run", "")
            self.assertNotIn("inputs.eip-repository", run, step.get("name"))
            self.assertNotIn("inputs.eip-signer-repository", run, step.get("name"))
        self.assertNotIn("EIP_VERIFY_ATTESTATION", WORKFLOW_TEXT)

    def test_inputs_are_used_only_in_with_and_env(self):
        for job, step in all_steps():
            for key, value in step.items():
                if key in ("with", "env"):
                    continue
                self.assertFalse(any(expr in str(value) for expr in INPUT_EXPRESSIONS), f"{job}: {step.get('name')}: {key}")

    def test_each_job_validates_before_the_first_checkout_and_before_any_step_that_uses_a_repository(self):
        for job in JOBS:
            steps = WORKFLOW["jobs"][job]["steps"]
            names = [s.get("name", "") for s in steps]
            index = names.index(STEP_NAME)
            for earlier in steps[:index]:
                self.assertNotIn("uses", earlier, f"{job}: {earlier.get('name')}")
            step = steps[index]
            self.assertNotIn("${{", step["run"])
            self.assertEqual(step["env"], {"EIP_REPOSITORY": "${{ inputs.eip-repository }}", "EIP_SIGNER_REPOSITORY": "${{ inputs.eip-signer-repository }}"})


class WorkflowValidationTests(unittest.TestCase):
    def test_valid_values_pass_in_both_jobs(self):
        for job in JOBS:
            for repository, signer in ((UPSTREAM, UPSTREAM), ("acme-co/eip-mirror", UPSTREAM), ("acme-co/eip-fork", "acme-co/eip-fork"), ("acme-co/.github", UPSTREAM), ("a_b/e.i_p-1", "x/y")):
                result = run_validation(job, repository, signer)
                self.assertEqual(result.returncode, 0, f"{job} {repository} {signer}: {result.stdout}")

    def test_malformed_values_fail_and_are_not_echoed(self):
        bad = ("", "eip", "acme-co/", "/eip", "acme-co/eip/extra", "acme co/eip", "acme-co/eip;id", "acme-co/$(id)", "acme-co/..", "acme-co/.",
               "-acme/eip", "https://github.com/acme-co/eip", "acme-co/eip\n::set-output name=x::y", "acme-co/eip\n")
        for job in JOBS:
            for value in bad:
                for repository, signer, name in ((value, UPSTREAM, "eip-repository"), (UPSTREAM, value, "eip-signer-repository")):
                    result = run_validation(job, repository, signer)
                    self.assertEqual(result.returncode, 1, f"{job} {name} {value!r}")
                    self.assertIn(f"{name} must look like owner/name", result.stdout)
                    for token in ("set-output", "$(id)", ";id", "acme-co/eip", "acme co"):
                        self.assertNotIn(token, result.stdout, f"{job} {name} {value!r} is echoed")


class ActionStructureTests(unittest.TestCase):
    def steps(self):
        return ACTION["runs"]["steps"]

    def test_upstream_name_appears_only_as_an_input_default(self):
        for number, line in enumerate(ACTION_TEXT.splitlines(), 1):
            if UPSTREAM in line:
                self.assertTrue(line.strip().startswith("default:"), f"line {number}: {line.strip()[:80]}")

    def test_source_checkout_names_the_input(self):
        step = next(s for s in self.steps() if s.get("name") == "Checkout EIP (Review Host source)")
        self.assertEqual(step["with"]["repository"], "${{ inputs.eip-repository }}")

    def test_release_steps_get_the_repositories_through_env(self):
        resolve = next(s for s in self.steps() if s.get("name") == "Resolve the release commit and default policy")
        self.assertEqual(resolve["env"]["EIP_REPOSITORY"], "${{ inputs.eip-repository }}")
        fetch = next(s for s in self.steps() if s.get("name") == "Download and verify prebuilt Review Host")
        self.assertEqual(fetch["env"]["EIP_REPOSITORY"], "${{ inputs.eip-repository }}")
        self.assertEqual(fetch["env"]["EIP_SIGNER_REPOSITORY"], "${{ inputs.eip-signer-repository }}")
        self.assertNotIn("EIP_VERIFY_ATTESTATION", ACTION_TEXT)

    def test_inputs_never_appear_in_a_run_body_and_are_validated_by_the_script(self):
        for step in self.steps():
            self.assertNotIn("inputs.eip-repository", step.get("run", ""))
            self.assertNotIn("inputs.eip-signer-repository", step.get("run", ""))
        validate = next(s for s in self.steps() if s.get("id") == "validate")
        self.assertEqual(validate["env"]["EIP_REPOSITORY_INPUT"], "${{ inputs.eip-repository }}")
        self.assertEqual(validate["env"]["EIP_SIGNER_REPOSITORY_INPUT"], "${{ inputs.eip-signer-repository }}")


if __name__ == "__main__":
    unittest.main()
