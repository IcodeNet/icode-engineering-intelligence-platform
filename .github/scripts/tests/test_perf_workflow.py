"""Structure test for .github/workflows/eip-perf.yml.

The performance run builds and runs the host on a generated repository. The test reads the file as text and as YAML and fails when:
  - a trigger is missing (workflow_dispatch, a weekly schedule, a path-filtered pull_request) or another trigger appears,
  - the pull request filter leaves out the host sources or the perf scripts,
  - the permissions are anything but contents: read,
  - an action is not pinned to a full commit SHA with its version as a comment, or a checkout keeps its credentials,
  - an expression is written inside a run script (inputs reach scripts through environment variables),
  - a secret is used,
  - the host is not built in locked mode, or does not run with the reusable workflow's environment,
  - the budget assertion, the run-summary upload or the job summary is missing.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github" / "workflows" / "eip-perf.yml"
TEXT = PATH.read_text(encoding="utf-8")
CODE = "\n".join(line for line in TEXT.splitlines() if not line.lstrip().startswith("#"))
WORKFLOW = yaml.safe_load(TEXT)
ON = WORKFLOW.get("on", WORKFLOW.get(True))
JOB = WORKFLOW["jobs"]["perf"]
STEPS = {step["name"]: step for step in JOB["steps"]}


def run_scripts():
    return [step["run"] for step in JOB["steps"] if "run" in step]


class PerfWorkflowTests(unittest.TestCase):
    def test_triggers(self):
        self.assertEqual(sorted(ON), ["pull_request", "schedule", "workflow_dispatch"])
        self.assertEqual(len(ON["schedule"]), 1)
        self.assertRegex(ON["schedule"][0]["cron"], r"^\d+ \d+ \* \* \d$", "a weekly schedule")

    def test_the_pull_request_filter_covers_the_host_and_the_perf_scripts(self):
        paths = ON["pull_request"]["paths"]
        self.assertIn("review-host/src/**", paths)
        self.assertIn(".github/scripts/perf/**", paths)
        self.assertIn(".github/workflows/eip-perf.yml", paths)

    def test_the_budget_and_sizes_are_dispatch_inputs_with_defaults(self):
        inputs = ON["workflow_dispatch"]["inputs"]
        self.assertEqual(sorted(inputs), ["budget-seconds", "changed", "files"])
        self.assertEqual(inputs["files"]["default"], "20000")
        self.assertEqual(inputs["changed"]["default"], "600")
        self.assertRegex(inputs["budget-seconds"]["default"], r"^[1-9]\d*$")

    def test_permissions_are_contents_read_only(self):
        self.assertEqual(WORKFLOW["permissions"], {"contents": "read"})
        self.assertNotIn("permissions", JOB)
        self.assertNotRegex(CODE, r":\s*write\b")

    def test_every_action_is_pinned_to_a_full_commit_sha_with_its_version(self):
        uses = [line for line in CODE.splitlines() if re.match(r"^\s*(?:- )?uses:", line)]
        self.assertGreaterEqual(len(uses), 3)
        for line in uses:
            self.assertRegex(line, r"uses: [A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+@[0-9a-f]{40} # v\d+(\.\d+)*$", line)

    def test_the_checkout_keeps_no_credentials(self):
        checkout = STEPS["Checkout"]
        self.assertEqual(checkout["with"]["persist-credentials"], False)

    def test_inputs_reach_scripts_only_through_the_environment(self):
        scripts = run_scripts()
        self.assertTrue(scripts)
        for script in scripts:
            self.assertNotIn("${{", script)
        env = JOB["env"]
        self.assertEqual(env["EIP_PERF_FILES"], "${{ inputs.files || '20000' }}")
        self.assertEqual(env["EIP_PERF_CHANGED"], "${{ inputs.changed || '600' }}")
        self.assertRegex(env["EIP_PERF_BUDGET_SECONDS"], r"^\$\{\{ inputs\.budget-seconds \|\| '\d+' \}\}$")
        self.assertRegex(STEPS["Check the inputs"]["run"], r"\^\[1-9\]\[0-9\]\{0,6\}\$")

    def test_no_secret_is_used(self):
        self.assertNotIn("secrets.", CODE)
        self.assertNotIn("github.token", CODE)

    def test_the_host_is_built_in_locked_mode_like_the_self_test(self):
        build = STEPS["Build Review Host"]["run"]
        self.assertIn("dotnet publish src/ReviewHost/ReviewHost.csproj", build)
        self.assertIn("-p:RestoreLockedMode=true", build)
        self.assertEqual(STEPS["Build Review Host"]["working-directory"], "${{ runner.temp }}/eip/review-host")

    def test_the_host_runs_with_the_reusable_workflows_environment(self):
        env = STEPS["Run Review Host"]["env"]
        for name in ("EIP_POLICY_PATH", "EIP_BASE_POLICY_PATH", "EIP_POLICY_SOURCE", "EIP_ADVISORY_ONLY", "EIP_REF", "EIP_COMMIT",
                     "EIP_HOST_DLL", "EIP_OUTPUT", "EIP_BASE_SHA", "EIP_HEAD_SHA", "GITHUB_RUN_ID", "GITHUB_REPOSITORY",
                     "GITHUB_EVENT_PULL_REQUEST_NUMBER", "GITHUB_HEAD_REF", "EIP_PR_TITLE", "EIP_PR_BODY"):
            self.assertIn(name, env)
        self.assertEqual(env["EIP_POLICY_SOURCE"], "base")
        self.assertTrue(JOB["steps"][0]["run"].count("EIP_JOB_STARTED_AT=") == 1, "the job start reaches the Cost block")
        for provider in ("AZURE_AI_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "EIP_AI_API_KEY", "EIP_AZURE_DEVOPS_PAT"):
            self.assertNotIn(provider, env)
        # The runner sets GITHUB_WORKSPACE and a step cannot override it: the workspace is the generated repository, and the EIP checkout,
        # the policy and the output sit outside it.
        self.assertNotIn("GITHUB_WORKSPACE", env)
        self.assertIn("runner.temp", env["EIP_OUTPUT"])
        self.assertIn("runner.temp", env["EIP_POLICY_PATH"])
        self.assertIn("runner.temp", env["EIP_HOST_DLL"])
        self.assertIn('"${GITHUB_WORKSPACE}"', STEPS["Generate the synthetic repository"]["run"])
        self.assertRegex(STEPS["Move the EIP checkout outside the workspace"]["run"], r'mv eip "\$\{EIP_DIR\}"')

    def test_the_host_run_is_timed_and_a_crash_fails_it(self):
        run = STEPS["Run Review Host"]["run"]
        self.assertIn("date +%s%N", run)
        self.assertIn("wall-ms=", run)
        self.assertRegex(run, r"code > 1")

    def test_the_budget_is_asserted_on_wall_time_and_host_duration(self):
        step = STEPS["Assert the budget"]
        self.assertIn("check-perf-budget.py", step["env"]["EIP_SCRIPT"])
        self.assertIn("EIP_SCRIPT", step["run"])
        self.assertIn("--budget-seconds", step["run"])
        self.assertIn("EIP_PERF_BUDGET_SECONDS", step["run"])
        self.assertIn("--wall-ms", step["run"])
        self.assertIn("GITHUB_STEP_SUMMARY", step["run"])
        self.assertIn("steps.host.outputs.wall-ms", step["env"]["EIP_PERF_WALL_MS"])
        checker = (ROOT / ".github" / "scripts" / "perf" / "check-perf-budget.py").read_text(encoding="utf-8")
        self.assertIn("HostDurationMs", checker)
        self.assertIn("Limits", checker)

    def test_run_summary_is_uploaded_even_when_the_budget_fails(self):
        upload = STEPS["Upload run-summary.json"]
        self.assertEqual(upload["if"], "${{ !cancelled() }}")
        self.assertIn("run-summary.json", upload["with"]["path"])
        steps = [s["name"] for s in JOB["steps"]]
        self.assertLess(steps.index("Assert the budget"), steps.index("Upload run-summary.json"))

    def test_the_job_has_a_timeout_and_skips_forks(self):
        self.assertLessEqual(JOB["timeout-minutes"], 30)
        self.assertIn("fork", JOB["if"])


if __name__ == "__main__":
    unittest.main()
