"""Structure test for eip-publish-fork-comment.yml: the trust boundary of the fork comment publisher."""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-publish-fork-comment.yml"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOB = WORKFLOW["jobs"]["publish"]
STEPS = JOB["steps"]
PIN = re.compile(r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
EXPECTED_PERMISSIONS = {"actions": "read", "pull-requests": "write"}


def on():
    return WORKFLOW.get("on", WORKFLOW.get(True))


class ForkCommentWorkflowTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only(self):
        self.assertEqual(list(on()), ["workflow_call"])

    def test_permissions_are_exactly_actions_read_and_pull_requests_write(self):
        self.assertEqual(WORKFLOW["permissions"], EXPECTED_PERMISSIONS)
        self.assertEqual(JOB["permissions"], EXPECTED_PERMISSIONS)

    def test_only_one_job(self):
        self.assertEqual(list(WORKFLOW["jobs"]), ["publish"])

    def test_job_runs_only_for_fork_pull_request_runs(self):
        cond = JOB["if"]
        self.assertIn("github.event_name == 'workflow_run'", cond)
        self.assertIn("github.event.workflow_run.event == 'pull_request'", cond)
        self.assertIn("github.event.workflow_run.head_repository.full_name != github.repository", cond)

    def test_every_action_is_pinned_to_a_full_sha(self):
        uses = [s["uses"] for s in STEPS if "uses" in s]
        self.assertTrue(uses)
        for u in uses:
            self.assertRegex(u, PIN, u)

    def test_checkout_pin_has_a_version_comment(self):
        self.assertRegex(TEXT, r"uses: actions/checkout@[0-9a-f]{40} # v\d+\.\d+\.\d+\n")

    def test_the_only_checkout_is_the_eip_repository_at_the_input_ref(self):
        checkouts = [s for s in STEPS if s.get("uses", "").startswith("actions/checkout@")]
        self.assertEqual(len(checkouts), 1)
        with_ = checkouts[0]["with"]
        self.assertEqual(with_["repository"], "IcodeNet/icode-engineering-intelligence-platform")
        self.assertEqual(with_["ref"], "${{ inputs.eip-ref }}")
        self.assertIs(with_["persist-credentials"], False)
        self.assertEqual(with_["sparse-checkout"], ".github/scripts")
        self.assertNotIn("workflow_run", yaml.safe_dump(with_))
        self.assertNotIn("pull_request", yaml.safe_dump(with_))

    def test_no_fork_ref_is_used_anywhere_in_a_checkout_or_run(self):
        for forbidden in ("head_sha", "head_branch", "pull_request.head", "refs/pull"):
            for s in STEPS:
                self.assertNotIn(forbidden, str(s.get("with", "")), forbidden)
                self.assertNotIn(forbidden, str(s.get("run", "")), forbidden)

    def test_run_steps_have_no_expressions(self):
        runs = [s["run"] for s in STEPS if "run" in s]
        self.assertTrue(runs)
        for r in runs:
            self.assertNotIn("${{", r)

    def test_inputs_reach_the_script_through_env(self):
        step = next(s for s in STEPS if "run" in s)
        env = step["env"]
        for key in ("EIP_RUN_ID", "EIP_RUN_EVENT", "EIP_HEAD_SHA", "EIP_HEAD_REPO_ID", "EIP_HEAD_REPO_FULL_NAME", "EIP_HEAD_OWNER",
                    "EIP_HEAD_BRANCH", "EIP_REF", "EIP_ARTIFACT_PREFIX", "EIP_REPOSITORY", "EIP_REPOSITORY_ID", "EIP_WORK_DIR", "GH_TOKEN"):
            self.assertIn(key, env)
        self.assertEqual(env["GH_TOKEN"], "${{ github.token }}")

    def test_script_runs_isolated_from_the_pinned_checkout(self):
        run = next(s["run"] for s in STEPS if "run" in s)
        self.assertEqual(run.strip(), "python3 -I .eip-repo/.github/scripts/publish-fork-comment.py")

    def test_the_only_secret_is_the_optional_eip_repo_token(self):
        secrets = on()["workflow_call"]["secrets"]
        self.assertEqual(list(secrets), ["eip-repo-token"])
        self.assertFalse(secrets["eip-repo-token"]["required"])
        step = next(s for s in STEPS if "run" in s)
        self.assertNotIn("secrets.", str(step))

    def test_inputs(self):
        inputs = on()["workflow_call"]["inputs"]
        self.assertTrue(inputs["eip-ref"]["required"])
        self.assertEqual(inputs["artifact-prefix"]["default"], "eip")

    def test_no_check_is_reported_and_nothing_is_run_from_the_fork(self):
        for needle in ("dotnet", "ReviewHost", "upload-sarif", "checks:", "statuses", "contents: write", "pull_request_target", "unzip"):
            self.assertNotIn(needle, TEXT.replace("Review Host", ""), needle)

    def test_artefact_names_match_the_review_workflow(self):
        review = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
        script = (ROOT / ".github/scripts/publish-fork-comment.py").read_text()
        for suffix, member in (("report", "report.md"), ("run-summary", "run-summary.json")):
            self.assertIn("name: ${{ inputs.artifact-prefix }}-" + suffix, review)
            self.assertIn("-" + suffix + '"', script)
            self.assertIn(member, script)
        # The publisher and the review job build the marker by the same rule (eip_comment_marker.py, upsert-sticky-comment.js).
        self.assertIn("MARKER = marker_module.DEFAULT_MARKER", script)
        self.assertIn("upsert-sticky-comment.js", review)

    def test_the_comment_key_reaches_the_publisher(self):
        inputs = on()["workflow_call"]["inputs"]
        self.assertEqual(inputs["comment-key"]["default"], "")
        self.assertIn("EIP_COMMENT_KEY: ${{ inputs.comment-key }}", TEXT)


class CallerTemplateTests(unittest.TestCase):
    """The caller template of the wiki page parses and keeps the trust boundary."""

    @classmethod
    def setUpClass(cls):
        page = (ROOT / "docs/wiki/Fork-pull-requests.md").read_text()
        blocks = re.findall(r"```yaml\n(.*?)```", page, re.S)
        cls.template_text = next(b for b in blocks if "workflow_run" in b)
        cls.template = yaml.safe_load(cls.template_text)

    def test_trigger_is_workflow_run_completed(self):
        trigger = self.template.get("on", self.template.get(True))
        self.assertEqual(list(trigger), ["workflow_run"])
        self.assertEqual(trigger["workflow_run"]["types"], ["completed"])
        self.assertTrue(trigger["workflow_run"]["workflows"])

    def test_permissions_are_exactly_the_two(self):
        self.assertEqual(self.template["permissions"], EXPECTED_PERMISSIONS)

    def test_uses_and_eip_ref_are_the_same_full_sha_with_a_version_comment(self):
        job = self.template["jobs"]["publish"]
        uses, ref = job["uses"], job["with"]["eip-ref"]
        self.assertTrue(uses.startswith("IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-publish-fork-comment.yml@"))
        self.assertEqual(uses.split("@")[1], ref)
        self.assertRegex(ref, r"^[0-9a-f]{40}$")
        self.assertRegex(self.template_text, r"eip-publish-fork-comment\.yml@[0-9a-f]{40} # v\d+\.\d+\.\d+")

    def test_inputs_exist_in_the_reusable_workflow(self):
        job = self.template["jobs"]["publish"]
        declared = on()["workflow_call"]["inputs"]
        for key in job["with"]:
            self.assertIn(key, declared)


if __name__ == "__main__":
    unittest.main()
