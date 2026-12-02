"""Structure test for .github/workflows/cut-release.yml.

The Cut release workflow creates release tags, so its shape is pinned here. The test reads the file as text and fails when:
  - it starts from anything but a manual run, or the tag and sha inputs are not both required,
  - the workflow grants a permission at the top level, the preflight job can write, or the tag job holds more than contents: write,
    checks: read and actions: write,
  - the tag job does not run in the `release` environment, does not need the preflight job, or the preflight job runs in an environment,
  - either job skips .github/scripts/cut-release-checks.sh, or the tag job creates the tag before the checks or dispatches release.yml
    before the tag exists,
  - the tag is created other than through POST git/refs (no git push), or release.yml is not dispatched on the tag,
  - an action is not pinned to a full commit SHA with its version, a checkout keeps credentials, or an expression is written inside a run
    script,
  - the job names stop starting with the prefix that cut-release-checks.sh leaves out of the check runs it counts.
"""

import re
import unittest
from pathlib import Path

from test_release_workflow import code_lines, job_block, needs_of, permissions_of, run_script_lines, step_names

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = ROOT / ".github" / "workflows" / "cut-release.yml"
CHECKS = ROOT / ".github" / "scripts" / "cut-release-checks.sh"
RELEASE = ROOT / ".github" / "workflows" / "release.yml"


class CutReleaseWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.lines = code_lines(WORKFLOW)
        self.text = "\n".join(self.lines) + "\n"
        self.preflight = job_block(self.text, "preflight")
        self.tag = job_block(self.text, "tag")

    def test_the_only_trigger_is_a_manual_run_with_a_required_tag_and_sha(self):
        match = re.search(r"^on:\n((?:[ \t]+.*\n|\n)+)", self.text, re.M)
        self.assertIsNotNone(match)
        self.assertEqual(re.findall(r"^  ([a-z_]+):", match.group(1), re.M), ["workflow_dispatch"])
        self.assertEqual(re.findall(r"^      ([a-z]+):$", match.group(1), re.M), ["tag", "sha"])
        self.assertEqual(len(re.findall(r"^        required: true$", match.group(1), re.M)), 2)

    def test_the_jobs_are_preflight_then_tag(self):
        jobs = re.findall(r"^  ([a-z][a-z-]*):\n", self.text.split("\njobs:\n", 1)[1], re.M)
        self.assertEqual(jobs, ["preflight", "tag"])
        self.assertIsNone(re.search(r"^    needs:", self.preflight, re.M))
        self.assertEqual(needs_of(self.tag), ["preflight"])

    def test_permissions_are_minimal(self):
        self.assertRegex(self.text, r"(?m)^permissions: \{\}$")
        self.assertEqual(permissions_of(self.preflight), {"contents": "read", "checks": "read"})
        self.assertEqual(permissions_of(self.tag), {"contents": "write", "checks": "read", "actions": "write"})

    def test_only_the_tag_job_runs_in_the_release_environment(self):
        self.assertRegex(self.tag, r"(?m)^    environment: release$")
        self.assertNotIn("environment:", self.preflight)
        self.assertEqual(len(re.findall(r"(?m)^\s+environment:", self.text)), 1)

    def test_both_jobs_run_the_checks_and_the_tag_job_checks_then_tags_then_dispatches(self):
        self.assertIn("bash .github/scripts/cut-release-checks.sh", self.preflight)
        names = step_names(self.tag)
        self.assertEqual(names, ["Checkout scripts", "Check the tag can be cut", "Create the tag", "Start the release workflow on the tag"])
        steps = re.split(r"(?m)^      - name: ", self.tag)[1:]
        self.assertIn("bash .github/scripts/cut-release-checks.sh", steps[1])
        self.assertIn('-X POST "repos/${GH_REPO}/git/refs"', steps[2])
        self.assertIn('-f "ref=refs/tags/${TAG}"', steps[2])
        self.assertIn("actions/workflows/release.yml/dispatches", steps[3])
        self.assertIn('-f "ref=${TAG}"', steps[3])
        self.assertIn('-f "inputs[tag]=${TAG}"', steps[3])

    def test_the_tag_is_never_pushed_with_git(self):
        for line in run_script_lines(self.lines):
            self.assertNotRegex(line, r"\bgit\s+(push|tag)\b", line)

    def test_inputs_reach_scripts_through_the_environment_only(self):
        scripts = run_script_lines(self.lines)
        self.assertTrue(scripts)
        for line in scripts:
            self.assertNotIn("${{", line, line)

    def test_actions_are_pinned_and_checkouts_keep_no_credentials(self):
        uses = [line for line in self.lines if re.match(r"^\s*(?:- )?uses:", line)]
        self.assertTrue(uses)
        for line in uses:
            self.assertRegex(line, r"@[0-9a-f]{40} # v\d+(\.\d+)*$", line)
        self.assertEqual(self.text.count("persist-credentials: false"), len(uses))

    def test_job_names_carry_the_prefix_the_checks_leave_out(self):
        prefix = re.search(r'EIP_IGNORE_CHECK_PREFIX:-([^}]+)\}', CHECKS.read_text(encoding="utf-8")).group(1)
        names = re.findall(r"^    name: (.*)$", self.text, re.M)
        self.assertEqual(len(names), 2)
        for name in names:
            self.assertTrue(name.startswith(prefix), name)

    def test_release_yml_can_be_dispatched_on_a_tag(self):
        release = RELEASE.read_text(encoding="utf-8")
        self.assertIn("  workflow_dispatch:\n", release)
        self.assertIn('"${GITHUB_REF}" != "refs/tags/${tag}"', release)

    def test_the_checks_use_the_tag_pattern_of_release_yml(self):
        pattern = r"^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$"
        self.assertIn(pattern, RELEASE.read_text(encoding="utf-8"))
        self.assertIn(pattern, CHECKS.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
