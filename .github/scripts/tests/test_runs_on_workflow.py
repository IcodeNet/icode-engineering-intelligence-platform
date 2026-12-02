"""Structure test for the `runs-on` input of the reusable workflow.

Both jobs read their runner from the input, which is a label or a JSON array of labels given as a string. A step that
runs before any checkout fails the run when the prebuilt Review Host (linux-x64 or linux-arm64) is selected on another platform.
"""
import json
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/eip-pr-review.yml").read_text())
EXPRESSION = "${{ startsWith(inputs.runs-on, '[') && fromJSON(inputs.runs-on) || inputs.runs-on }}"
JOBS = ("review", "publish-baseline")
CHECK = "Check the runner"


def workflow_on():
    # PyYAML reads the key `on` as the boolean True.
    return WORKFLOW.get("on", WORKFLOW.get(True))


def evaluate(expression, value):
    """Evaluate the runs-on expression the way Actions does: `a && b || c` yields b when a and b are truthy (an array is always truthy)."""
    match = re.fullmatch(r"\$\{\{ startsWith\(inputs\.runs-on, '(.)'\) && fromJSON\(inputs\.runs-on\) \|\| inputs\.runs-on \}\}", expression)
    assert match, expression
    if value.startswith(match.group(1)):
        # Arrays are truthy in Actions expressions, even an empty one: '[]' yields runs-on: [] and the job fails to start.
        return json.loads(value)
    return value


class RunsOnWorkflowTests(unittest.TestCase):
    def test_input_is_an_optional_string_defaulting_to_ubuntu_latest(self):
        spec = workflow_on()["workflow_call"]["inputs"]["runs-on"]
        self.assertEqual(spec["type"], "string")
        self.assertEqual(spec["default"], "ubuntu-latest")
        self.assertFalse(spec["required"])

    def test_both_jobs_use_the_expression(self):
        for job in JOBS:
            self.assertEqual(WORKFLOW["jobs"][job]["runs-on"], EXPRESSION, job)

    def test_no_other_job_hard_codes_a_runner_for_the_reusable_jobs(self):
        self.assertEqual(sorted(WORKFLOW["jobs"]), sorted(JOBS))

    def test_expression_for_a_label(self):
        self.assertEqual(evaluate(EXPRESSION, "ubuntu-latest"), "ubuntu-latest")
        self.assertEqual(evaluate(EXPRESSION, "my-runner"), "my-runner")

    def test_expression_for_an_array_of_labels(self):
        self.assertEqual(evaluate(EXPRESSION, '["self-hosted","linux","x64"]'), ["self-hosted", "linux", "x64"])
        self.assertEqual(evaluate(EXPRESSION, '["self-hosted"]'), ["self-hosted"])

    def test_runner_check_step_exists_before_any_checkout(self):
        for job in JOBS:
            steps = WORKFLOW["jobs"][job]["steps"]
            names = [s["name"] for s in steps]
            self.assertIn(CHECK, names, job)
            first_checkout = next(i for i, s in enumerate(steps) if str(s.get("uses", "")).startswith("actions/checkout"))
            self.assertLess(names.index(CHECK), first_checkout, job)

    def test_runner_check_requires_linux_x64_or_arm64_with_eip_version(self):
        for job in JOBS:
            step = next(s for s in WORKFLOW["jobs"][job]["steps"] if s["name"] == CHECK)
            self.assertEqual(step["env"]["EIP_VERSION"], "${{ inputs.eip-version }}")
            self.assertEqual(step["env"]["EIP_RUNNER_OS"], "${{ runner.os }}")
            self.assertEqual(step["env"]["EIP_RUNNER_ARCH"], "${{ runner.arch }}")
            self.assertNotIn("if", step, "the check decides on eip-version in the script, so the step always runs")
            run = step["run"]
            os_check = run.index('"${EIP_RUNNER_OS}" != "Linux"')
            arch_check = run.index('"${EIP_RUNNER_ARCH}" != "X64"')
            self.assertIn('"${EIP_RUNNER_ARCH}" != "ARM64"', run)
            self.assertLess(os_check, arch_check)
            # Linux is required in every mode: the OS test is not conditioned on eip-version.
            self.assertNotIn("EIP_VERSION", run[os_check - 20:os_check + 40])
            self.assertIn('-n "${EIP_VERSION}" && "${EIP_RUNNER_ARCH}" != "X64" && "${EIP_RUNNER_ARCH}" != "ARM64"', run)
            self.assertIn("::error::", run)
            self.assertIn("exit 1", run)

    def test_expression_for_an_empty_array_yields_an_empty_runner_list(self):
        self.assertEqual(evaluate(EXPRESSION, "[]"), [])

    def test_runner_check_behaviour(self):
        import subprocess
        step = next(s for s in WORKFLOW["jobs"]["review"]["steps"] if s["name"] == CHECK)
        cases = [("v1.2.0", "Linux", "X64", 0), ("v1.2.0", "Linux", "ARM64", 0), ("v1.2.0", "Linux", "X86", 1), ("v1.2.0", "Linux", "ARM", 1),
                 ("", "Linux", "ARM64", 0), ("", "Linux", "X86", 0), ("", "macOS", "ARM64", 1), ("", "Windows", "X64", 1), ("v1.2.0", "macOS", "ARM64", 1)]
        for version, os_name, arch, code in cases:
            env = {"EIP_VERSION": version, "EIP_RUNNER_OS": os_name, "EIP_RUNNER_ARCH": arch, "PATH": "/usr/bin:/bin"}
            result = subprocess.run(["bash", "-c", step["run"]], env=env, capture_output=True, text=True)
            self.assertEqual(result.returncode, code, (version, os_name, arch))

    def test_no_runs_on_value_reaches_a_script_through_interpolation(self):
        for job in JOBS:
            for step in WORKFLOW["jobs"][job]["steps"]:
                self.assertNotIn("inputs.runs-on", str(step.get("run", "")), step["name"])


if __name__ == "__main__":
    unittest.main()
