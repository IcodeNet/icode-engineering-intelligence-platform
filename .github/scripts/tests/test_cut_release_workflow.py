"""Structure test for .github/workflows/cut-release.yml.

The Cut release workflow creates release tags, so its shape is pinned here. The test reads the file as text and fails when:
  - it starts from anything but a manual run, or the tag and sha inputs are not both required,
  - the workflow grants a permission at the top level, or either job holds more than contents: read and checks: read (no write
    permission and no actions permission anywhere: the GITHUB_TOKEN never writes),
  - the tag job does not run in the `release` environment, does not need the preflight job, or the preflight job runs in an environment,
  - either job skips .github/scripts/cut-release-checks.sh, or the tag job does not run, in order: the checks, the secrets check (fail
    closed), the App token minted for this repository only with Contents write, and the tag creation,
  - the App secrets are read anywhere but the tag job, the App token is used anywhere but the step that creates the tag, or the tag is
    created other than through POST git/refs (no git push, no dispatch of release.yml: the tag push starts it),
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
        self.assertEqual(permissions_of(self.tag), {"contents": "read", "checks": "read"})
        writes = [line.strip() for line in self.lines if re.match(r"^\s+[a-z-]+: write\b", line)]
        self.assertEqual(writes, ["permission-contents: write"], "only the App token asks for a write permission")
        self.assertNotRegex(self.text, r"(?m)^\s+actions: (read|write)")
        self.assertRegex(self.text, r"(?m)^run-name: Cut \$\{\{ inputs\.tag \}\} on \$\{\{ inputs\.sha \}\}$")

    def test_only_the_tag_job_runs_in_the_release_environment(self):
        self.assertRegex(self.tag, r"(?m)^    environment: release$")
        self.assertNotIn("environment:", self.preflight)
        self.assertEqual(len(re.findall(r"(?m)^\s+environment:", self.text)), 1)

    def steps_of_tag(self):
        names = step_names(self.tag)
        steps = re.split(r"(?m)^      - name: ", self.tag)[1:]
        return dict(zip(names, steps)), names

    def test_both_jobs_run_the_checks_and_the_tag_job_checks_then_mints_then_tags(self):
        self.assertIn("bash .github/scripts/cut-release-checks.sh", self.preflight)
        steps, names = self.steps_of_tag()
        self.assertEqual(names, ["Checkout scripts", "Check the tag can be cut", "Check the release App secrets", "Mint the release App token", "Create the tag"])
        self.assertIn("bash .github/scripts/cut-release-checks.sh", steps["Check the tag can be cut"])
        self.assertIn("GH_TOKEN: ${{ github.token }}", steps["Check the tag can be cut"])
        create = steps["Create the tag"]
        self.assertIn('-X POST "repos/${GH_REPO}/git/refs"', create)
        self.assertIn('-f "ref=refs/tags/${TAG}"', create)
        self.assertNotIn("dispatches", self.text)
        self.assertNotRegex(self.text, r"gh workflow run")

    def test_the_secrets_check_fails_closed(self):
        steps, _ = self.steps_of_tag()
        check = steps["Check the release App secrets"]
        self.assertIn('[[ -z "${RELEASE_APP_CLIENT_ID}" || -z "${RELEASE_APP_PRIVATE_KEY}" ]]', check)
        self.assertIn("exit 1", check)
        self.assertNotIn("if:", self.tag, "no step of the tag job is conditional, so a failed check stops it")
        self.assertNotIn("continue-on-error", self.text)

    def test_the_app_secrets_are_read_in_the_tag_job_only(self):
        self.assertNotIn("secrets.", self.preflight)
        secrets = sorted(set(re.findall(r"secrets\.([A-Za-z0-9_]+)", self.text)))
        self.assertEqual(secrets, ["RELEASE_APP_CLIENT_ID", "RELEASE_APP_PRIVATE_KEY"])
        self.assertNotIn("secrets: inherit", self.text)

    def test_the_app_token_covers_this_repository_with_contents_write_only(self):
        steps, _ = self.steps_of_tag()
        mint = steps["Mint the release App token"]
        self.assertRegex(mint, r"uses: actions/create-github-app-token@[0-9a-f]{40} # v\d+(\.\d+)*\n")
        self.assertIn("client-id: ${{ secrets.RELEASE_APP_CLIENT_ID }}", mint)
        self.assertIn("private-key: ${{ secrets.RELEASE_APP_PRIVATE_KEY }}", mint)
        self.assertIn("owner: ${{ github.repository_owner }}", mint)
        self.assertIn("repositories: ${{ github.event.repository.name }}", mint)
        self.assertEqual(re.findall(r"permission-[a-z-]+: \w+", mint), ["permission-contents: write"])
        self.assertNotIn("skip-token-revoke", mint)

    def test_the_app_token_is_used_only_in_the_step_that_creates_the_tag(self):
        steps, _ = self.steps_of_tag()
        users = [name for name, body in steps.items() if "steps.app-token.outputs" in body]
        self.assertEqual(users, ["Create the tag"])
        self.assertEqual(self.text.count("steps.app-token.outputs.token"), 1)
        self.assertIn("GH_TOKEN: ${{ steps.app-token.outputs.token }}", steps["Create the tag"])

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
        checkouts = [line for line in uses if "actions/checkout@" in line]
        self.assertEqual(self.text.count("persist-credentials: false"), len(checkouts))

    def test_job_names_carry_the_prefix_the_checks_leave_out(self):
        prefix = re.search(r'EIP_IGNORE_CHECK_PREFIX:-([^}]+)\}', CHECKS.read_text(encoding="utf-8")).group(1)
        names = re.findall(r"^    name: (.*)$", self.text, re.M)
        self.assertEqual(len(names), 2)
        for name in names:
            self.assertTrue(name.startswith(prefix), name)

    def test_release_yml_starts_on_the_tag_push(self):
        release = RELEASE.read_text(encoding="utf-8")
        self.assertRegex(release, r'(?m)^  push:\n    tags: \["v\*"\]$')
        self.assertIn('"${GITHUB_REF}" != "refs/tags/${tag}"', release)

    def test_the_checks_require_the_eip_ci_jobs(self):
        checks = CHECKS.read_text(encoding="utf-8")
        ci = (ROOT / ".github" / "workflows" / "ci.yml").read_text(encoding="utf-8")
        default = re.search(r'EIP_REQUIRED_CHECKS:-([^}]+)\}', checks).group(1).split(";")
        self.assertEqual(default, re.findall(r"(?m)^    name: (.*)$", ci))
        self.assertNotIn("EIP_REQUIRED_CHECKS", self.text)

    def test_the_checks_use_the_tag_pattern_of_release_yml(self):
        pattern = r"^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$"
        self.assertIn(pattern, RELEASE.read_text(encoding="utf-8"))
        self.assertIn(pattern, CHECKS.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
