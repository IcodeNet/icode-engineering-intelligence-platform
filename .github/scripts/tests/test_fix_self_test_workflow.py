"""Structure test for eip-fix-self-test.yml, the live self-test of the AI fix command (step 3e of docs/design/ai-autofix.md).

The self-test repeats the check, propose and reply jobs of eip-fix-command.yml, because that workflow runs only on an
`issue_comment` event. These tests keep the copies honest: the same permissions, the same environment values for the
script steps (apart from the listed differences), the AI key only in the Review Host step, a manual trigger only, the
protected environment, pinned actions, and a cleanup job that always runs.

The guard compares the copies with eip-fix-command.yml on this commit (master), while the self-test runs the scripts of the
release that its eip-version input names (v1.9.0 by default). The two agree while that release's fix path equals master's;
when master's eip-fix-command.yml changes, the copies follow it here, and the release under test moves with the review pin.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
TEXT = (ROOT / ".github/workflows/eip-fix-self-test.yml").read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOBS = WORKFLOW["jobs"]
COMMAND = yaml.safe_load((ROOT / ".github/workflows/eip-fix-command.yml").read_text())["jobs"]
REVIEW = yaml.safe_load((ROOT / ".github/workflows/eip-review.yml").read_text())
ENVIRONMENT = "eip-fix-self-test"
COPIED_JOBS = ("check", "propose", "reply")
# Steps of eip-fix-command.yml that the self-test leaves out on purpose: the tag check (the fixture job checks out the
# release by its tag and passes that commit on) and the organisation policy steps (the self-test uses no organisation policy).
DROPPED_STEPS = {
    "Check eip-ref matches eip-version",
    "Check org-policy inputs", "Validate org-policy inputs", "Checkout organisation policy",
    "Copy organisation policy outside the checkout",
}
# Values of eip-fix-command.yml that the self-test replaces, in every `with` of a shared step.
SWAPS = {
    "${{ inputs.eip-ref }}": "${{ needs.fixture.outputs.eip-ref }}",
    "${{ inputs.artifact-prefix }}": "eip-released",
    "${{ secrets.eip-repo-token || github.token }}": "${{ github.token }}",
}


def swapped(value):
    if isinstance(value, str):
        for old, new in SWAPS.items():
            value = value.replace(old, new)
    return value


def on(doc):
    return doc.get("on", doc.get(True))


def step(jobs, job, name):
    return next(s for s in jobs[job]["steps"] if s.get("name") == name)


def all_steps():
    return [(job, s) for job, spec in JOBS.items() for s in spec["steps"]]


class FixSelfTestWorkflowTests(unittest.TestCase):
    def test_manual_trigger_only(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_dispatch"])
        self.assertEqual(list(on(WORKFLOW)["workflow_dispatch"]["inputs"]), ["eip-version"])

    def test_default_version_is_the_release_that_eip_review_pins(self):
        pinned = REVIEW["jobs"]["eip"]["with"]["eip-version"]
        self.assertEqual(on(WORKFLOW)["workflow_dispatch"]["inputs"]["eip-version"]["default"], pinned)

    def test_runs_only_on_the_default_branch_of_this_repository(self):
        cond = JOBS["fixture"]["if"]
        self.assertIn("github.repository == 'IcodeNet/icode-engineering-intelligence-platform'", cond)
        self.assertIn("github.ref == format('refs/heads/{0}', github.event.repository.default_branch)", cond)
        for job in ("check", "propose", "reply", "verify", "cleanup"):
            needs = JOBS[job]["needs"]
            self.assertIn("fixture", needs if isinstance(needs, list) else [needs], job)

    def test_one_run_at_a_time_never_cancelled(self):
        self.assertEqual(WORKFLOW["concurrency"], {"group": "eip-fix-self-test", "cancel-in-progress": False})

    def test_permissions(self):
        self.assertEqual(WORKFLOW["permissions"], {})
        self.assertEqual(list(JOBS), ["fixture", "check", "propose", "reply", "verify", "cleanup"])
        self.assertEqual(JOBS["fixture"]["permissions"], {"contents": "write", "actions": "read"})
        for job in ("check", "propose", "reply"):
            self.assertEqual(JOBS[job]["permissions"], COMMAND[job]["permissions"], job)
        self.assertEqual(JOBS["verify"]["permissions"], {"actions": "read", "pull-requests": "read"})
        self.assertEqual(JOBS["cleanup"]["permissions"], {"contents": "write", "pull-requests": "write"})

    def test_protected_environment_holds_the_app_and_ai_secrets(self):
        for job in ("fixture", "propose"):
            self.assertEqual(JOBS[job]["environment"], ENVIRONMENT, job)
        for job in ("check", "reply", "verify", "cleanup"):
            self.assertNotIn("environment", JOBS[job], job)

    def test_ai_key_only_in_the_review_host_step_without_a_github_token(self):
        host = step(JOBS, "propose", "Propose fixes with the Review Host")
        self.assertEqual(host["env"]["ANTHROPIC_API_KEY"], "${{ secrets.ANTHROPIC_API_KEY }}")
        self.assertNotIn("GH_TOKEN", host["env"])
        self.assertEqual(TEXT.count("secrets.ANTHROPIC_API_KEY"), 1)
        for job, s in all_steps():
            if s is not host:
                self.assertNotIn("ANTHROPIC", repr(s), f"{job}: {s.get('name')}")

    def test_app_secrets_only_in_the_fixture_job_and_its_token_only_opens_the_pull_request(self):
        app_steps = [(job, s) for job, s in all_steps() if "FIX_SELF_TEST_APP" in repr(s)]
        self.assertEqual([(job, s["name"]) for job, s in app_steps],
                         [("fixture", "Check the self-test App secrets"), ("fixture", "Create a short-lived token for the self-test App")])
        mint = step(JOBS, "fixture", "Create a short-lived token for the self-test App")
        self.assertEqual(mint["with"]["permission-pull-requests"], "write")
        self.assertEqual([k for k in mint["with"] if k.startswith("permission-")], ["permission-pull-requests"])
        users = [(job, s["name"]) for job, s in all_steps() if "steps.app-token.outputs.token" in repr(s)]
        self.assertEqual(users, [("fixture", "Open the fixture pull request")])

    def test_each_fixture_step_holds_one_token(self):
        push = step(JOBS, "fixture", "Push the fixture commit")["env"]
        opener = step(JOBS, "fixture", "Open the fixture pull request")["env"]
        self.assertEqual(push["GH_TOKEN"], "${{ github.token }}")
        self.assertEqual(opener["GH_TOKEN"], "${{ steps.app-token.outputs.token }}")
        for env in (push, opener):
            self.assertEqual(sum(1 for v in env.values() if "token" in v.lower() and "${{" in v), 1)

    def test_script_steps_match_eip_fix_command(self):
        # Each pair: the step here and the step of eip-fix-command.yml, with the values that differ on purpose.
        pairs = [
            ("check", "Check the command, the commenter and the findings", {
                "EIP_PR_NUMBER": "${{ needs.fixture.outputs.pr }}", "EIP_COMMENT_BODY": "/eip fix",
                "EIP_COMMENTER": "${{ github.triggering_actor }}", "EIP_COMMENTER_TYPE": "User",
                "EIP_ARTIFACT_PREFIX": "eip-released", "EIP_REVIEW_WORKFLOW": ".github/workflows/eip-review.yml"}, set()),
            ("propose", "Download and verify the prebuilt Review Host", {
                "EIP_EXPECTED_COMMIT": "${{ needs.fixture.outputs.eip-ref }}", "GH_TOKEN": "${{ github.token }}"}, set()),
            ("propose", "Fetch the findings and the base policy", {
                "EIP_ARTIFACT_PREFIX": "eip-released", "EIP_POLICY_REPO_PATH": ".github/eip-self-test/fix-policy.yml"}, set()),
            ("propose", "Propose fixes with the Review Host", {"ANTHROPIC_API_KEY": "${{ secrets.ANTHROPIC_API_KEY }}"},
             {"EIP_ORG_POLICY_PATH", "EIP_ORG_POLICY_SOURCE", "AZURE_AI_ENDPOINT", "AZURE_AI_KEY", "AZURE_AI_DEPLOYMENT",
              "OPENAI_API_KEY", "EIP_AI_API_KEY"}),
            ("reply", "Post the suggestions and the reply", {"EIP_ARTIFACT_PREFIX": "eip-released"}, set()),
        ]
        for job, name, changed, dropped in pairs:
            ours, theirs = step(JOBS, job, name), step(COMMAND, job, name)
            self.assertEqual(ours["run"], theirs["run"], name)
            expected = {k: v for k, v in theirs["env"].items() if k not in dropped}
            expected.update(changed)
            self.assertEqual(ours["env"], expected, name)
            self.assertEqual(ours.get("if"), theirs.get("if"), name)
            self.assertEqual(ours.get("id"), theirs.get("id"), name)

    def test_copied_jobs_keep_the_commands_steps_in_order(self):
        for job in COPIED_JOBS:
            ours = [s["name"] for s in JOBS[job]["steps"]]
            theirs = [s["name"] for s in COMMAND[job]["steps"] if s["name"] not in DROPPED_STEPS]
            self.assertEqual(ours, theirs, job)
        dropped_seen = {s["name"] for job in COPIED_JOBS for s in COMMAND[job]["steps"]} & DROPPED_STEPS
        self.assertEqual(dropped_seen, DROPPED_STEPS)

    def test_shared_action_steps_have_the_same_inputs(self):
        for job in COPIED_JOBS:
            for theirs in COMMAND[job]["steps"]:
                if "uses" not in theirs or theirs["name"] in DROPPED_STEPS:
                    continue
                ours = step(JOBS, job, theirs["name"])
                self.assertEqual(ours["uses"], theirs["uses"], theirs["name"])
                self.assertEqual(ours.get("if"), theirs.get("if"), theirs["name"])
                self.assertEqual(ours.get("id"), theirs.get("id"), theirs["name"])
                # sparse-checkout is part of `with`, so the checked-out folders are compared too.
                self.assertEqual(ours.get("with"), {k: swapped(v) for k, v in theirs.get("with", {}).items()}, theirs["name"])

    def test_copied_jobs_have_the_same_time_limits(self):
        for job in COPIED_JOBS:
            self.assertEqual(JOBS[job]["timeout-minutes"], COMMAND[job]["timeout-minutes"], job)

    def test_step_names_are_unique_within_each_job(self):
        for job, spec in JOBS.items():
            names = [s["name"] for s in spec["steps"]]
            self.assertEqual(len(names), len(set(names)), job)

    def test_job_conditions_match_eip_fix_command(self):
        self.assertEqual(JOBS["propose"]["if"], COMMAND["propose"]["if"])
        self.assertEqual(JOBS["reply"]["if"], COMMAND["reply"]["if"])
        self.assertEqual(JOBS["propose"]["outputs"], COMMAND["propose"]["outputs"])
        self.assertEqual(JOBS["check"]["outputs"], COMMAND["check"]["outputs"])

    def test_fix_scripts_come_from_the_release_commit_and_the_harness_from_this_commit(self):
        for job in COPIED_JOBS:
            checkout = JOBS[job]["steps"][0]
            self.assertEqual(checkout["with"]["ref"], "${{ needs.fixture.outputs.eip-ref }}", job)
            self.assertEqual(checkout["with"]["path"], ".eip-repo", job)
        for job, s in all_steps():
            run = s.get("run", "")
            if "eip-fix-command.py" in run:
                self.assertIn(".eip-repo/.github/scripts/eip-fix-command.py", run)
            if "eip-fix-self-test.py" in run:
                self.assertIn(".eip-harness/.github/scripts/eip-fix-self-test.py", run)

    def test_outputs_stay_outside_the_checkouts(self):
        host = step(JOBS, "propose", "Propose fixes with the Review Host")["env"]
        for key in ("EIP_FIX_DIR", "EIP_FIX_OUTPUT", "EIP_HOST_BIN"):
            self.assertTrue(host[key].startswith("${{ runner.temp }}/"), key)
        for job, s in all_steps():
            path = (s.get("with") or {}).get("path", "")
            if "upload-artifact" in s.get("uses", ""):
                self.assertTrue(path.startswith("${{ runner.temp }}/"), f"{job}: {s['name']}")

    def test_every_checkout_drops_its_credentials_and_actions_are_pinned(self):
        for job, s in all_steps():
            uses = s.get("uses")
            if not uses:
                continue
            self.assertRegex(uses, r"^[\w.-]+/[\w.-]+@[0-9a-f]{40}$", f"{job}: {s['name']}")
            if uses.startswith("actions/checkout@"):
                self.assertFalse(s["with"]["persist-credentials"], f"{job}: {s['name']}")
        self.assertEqual(len(re.findall(r"uses: \S+@[0-9a-f]{40} # v", TEXT)), sum(1 for _, s in all_steps() if s.get("uses")))

    def test_inputs_reach_scripts_through_env_only(self):
        for job, s in all_steps():
            self.assertNotIn("${{", s.get("run", ""), f"{job}: {s['name']}")

    def test_cleanup_always_runs_after_every_job(self):
        self.assertEqual(JOBS["cleanup"]["if"], "${{ always() && needs.fixture.result != 'skipped' }}")
        self.assertEqual(JOBS["cleanup"]["needs"], ["fixture", "check", "propose", "reply", "verify"])
        self.assertIn("eip-fix-self-test.py cleanup", JOBS["cleanup"]["steps"][-1]["run"])

    def test_verify_runs_whenever_a_fixture_exists(self):
        self.assertEqual(JOBS["verify"]["if"], "${{ always() && needs.fixture.result == 'success' }}")


if __name__ == "__main__":
    unittest.main()
