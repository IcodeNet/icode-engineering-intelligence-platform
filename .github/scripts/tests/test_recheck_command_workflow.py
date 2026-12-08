"""Structure test for eip-recheck-command.yml, its caller template and the page that shows the template.

The workflow runs on `issue_comment` in the base repository, and one of its jobs has `actions: write`, enough to run workflow runs
again. So: nothing at the top level, `actions: write` on exactly one job, no checkout of the pull request, no expression in a
`run:` line, the comment only through `env:`, pinned actions, and the baseline command workflow gains no `actions` scope.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-recheck-command.yml"
BASELINE = ROOT / ".github/workflows/eip-baseline-command.yml"
TEMPLATE_PATH = ROOT / "docs/recheck-command-template.yml"
DOC_PATH = ROOT / "docs/eip-commands.md"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOBS = WORKFLOW["jobs"]
TEMPLATE_TEXT = TEMPLATE_PATH.read_text()
TEMPLATE = yaml.safe_load(TEMPLATE_TEXT)
PIN = re.compile(r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
EIP_REPO = "IcodeNet/icode-engineering-intelligence-platform"


def on(doc):
    return doc.get("on", doc.get(True))


def all_steps():
    return [step for job in JOBS.values() for step in job["steps"]]


class RecheckWorkflowTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only_so_it_is_opt_in(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])

    def test_inputs_and_secrets(self):
        call = on(WORKFLOW)["workflow_call"]
        self.assertEqual(sorted(call["inputs"]), ["eip-ref", "review-workflow"])
        self.assertEqual(list(call["secrets"]), ["eip-repo-token"])
        self.assertEqual(call["inputs"]["review-workflow"]["default"], ".github/workflows/eip-review.yml")

    def test_top_level_permissions_are_empty(self):
        self.assertEqual(WORKFLOW["permissions"], {})

    def test_job_permissions_are_least_privilege(self):
        self.assertEqual(list(JOBS), ["check", "rerun", "reply-rejected"])
        self.assertEqual(JOBS["check"]["permissions"], {"actions": "read", "pull-requests": "read"})
        self.assertEqual(JOBS["rerun"]["permissions"], {"actions": "write", "pull-requests": "write"})
        self.assertEqual(JOBS["reply-rejected"]["permissions"], {"pull-requests": "write"})

    def test_actions_write_is_on_the_one_job_that_starts_the_rerun(self):
        writers = [name for name, job in JOBS.items() if job["permissions"].get("actions") == "write"]
        self.assertEqual(writers, ["rerun"])
        for name, job in JOBS.items():
            self.assertNotIn("contents", job["permissions"], name)
        reruns = [s for s in all_steps() if "rerun" in s.get("run", "")]
        self.assertEqual(len(reruns), 1)
        self.assertIn(reruns[0], JOBS["rerun"]["steps"])

    def test_the_reading_job_cannot_write(self):
        self.assertTrue(all(v == "read" for v in JOBS["check"]["permissions"].values()))

    def test_check_runs_only_for_new_pull_request_comments_from_users_with_the_command(self):
        cond = JOBS["check"]["if"]
        for part in ("github.event_name == 'issue_comment'", "github.event.action == 'created'",
                     "github.event.issue.pull_request", "github.event.comment.user.type == 'User'",
                     "!endsWith(github.event.comment.user.login, '[bot]')", "startsWith(github.event.comment.body, '/eip recheck')"):
            self.assertIn(part, cond)

    def test_the_writing_jobs_depend_on_the_check_outcome(self):
        for name in ("rerun", "reply-rejected"):
            self.assertEqual(JOBS[name]["needs"], "check")
        self.assertEqual(JOBS["rerun"]["if"], "${{ needs.check.outputs.outcome == 'accepted' }}")
        self.assertEqual(JOBS["reply-rejected"]["if"], "${{ needs.check.outputs.outcome == 'rejected' }}")

    def test_one_recheck_per_pull_request_at_a_time_without_cancelling_one_that_runs(self):
        concurrency = JOBS["rerun"]["concurrency"]
        self.assertIn("needs.check.outputs.pr", concurrency["group"])
        self.assertIn("github.repository", concurrency["group"])
        self.assertIs(concurrency["cancel-in-progress"], False)
        self.assertNotIn("concurrency", WORKFLOW)

    def test_the_rerun_step_gets_only_validated_values_through_env(self):
        step = next(s for s in JOBS["rerun"]["steps"] if "run" in s)
        self.assertEqual(step["env"], {
            "GH_TOKEN": "${{ github.token }}", "EIP_REPOSITORY": "${{ github.repository }}", "EIP_SERVER_URL": "${{ github.server_url }}",
            "EIP_PR_NUMBER": "${{ needs.check.outputs.pr }}", "EIP_COMMENTER": "${{ needs.check.outputs.login }}",
            "EIP_HEAD_SHA": "${{ needs.check.outputs.head-sha }}", "EIP_RUN_ID": "${{ needs.check.outputs.run-id }}",
            "EIP_REVIEW_WORKFLOW": "${{ inputs.review-workflow }}"})
        for output in ("outcome", "code", "pr", "login", "head-sha", "run-id"):
            self.assertEqual(JOBS["check"]["outputs"][output], f"${{{{ steps.check.outputs.{output} }}}}")
        self.assertEqual(sorted(JOBS["check"]["outputs"]), ["code", "head-sha", "login", "outcome", "pr", "run-id"])

    def test_the_run_id_of_the_rerun_comes_from_the_check_job_never_from_the_comment(self):
        self.assertNotIn("comment.body", str(JOBS["rerun"]))
        self.assertNotIn("github.event", str(JOBS["rerun"]["steps"]).replace("github.event_name", ""))

    def test_every_action_is_pinned_with_a_version_comment(self):
        uses = [s["uses"] for s in all_steps() if "uses" in s]
        self.assertTrue(uses)
        for u in uses:
            self.assertRegex(u, PIN, u)
        for line in TEXT.splitlines():
            if re.match(r"^\s*(?:- )?uses:", line):
                self.assertRegex(line, r"@[0-9a-f]{40} # v\d+(\.\d+)*$", line)

    def test_the_only_checkout_is_the_eip_scripts_at_the_input_ref(self):
        for name, job in JOBS.items():
            checkouts = [s for s in job["steps"] if s.get("uses", "").startswith("actions/checkout@")]
            self.assertEqual(len(checkouts), 1, name)
            with_ = checkouts[0]["with"]
            self.assertEqual(with_["repository"], EIP_REPO)
            self.assertEqual(with_["ref"], "${{ inputs.eip-ref }}")
            self.assertEqual(with_["sparse-checkout"], ".github/scripts")
            self.assertIs(with_["persist-credentials"], False)

    def test_no_pull_request_head_is_checked_out_or_fetched(self):
        for forbidden in ("pull_request.head", "head.sha", "head.ref", "refs/pull", "github.head_ref", "github.event.pull_request"):
            self.assertNotIn(forbidden, TEXT.replace("head-sha", "").replace("EIP_HEAD_SHA", ""), forbidden)
        for step in all_steps():
            run = step.get("run", "")
            self.assertNotRegex(run, r"\bgit\s+(fetch|checkout|clone|push|switch)\b", run)
            self.assertNotRegex(run, r"\bgh\s+(pr\s+checkout|run\s+rerun)\b", run)

    def test_run_steps_have_no_expressions_and_call_only_the_recheck_script(self):
        runs = [s for s in all_steps() if "run" in s]
        self.assertEqual(len(runs), 3)
        for step in runs:
            self.assertNotIn("${{", step["run"])
            self.assertRegex(step["run"], r"^python3 -I \.eip-repo/\.github/scripts/eip-recheck-command\.py (check|rerun|reply)$")
            self.assertEqual(step["env"]["GH_TOKEN"], "${{ github.token }}")

    def test_the_comment_appears_only_in_env_and_the_job_condition(self):
        lines = [line.strip() for line in TEXT.splitlines() if "github.event.comment.body" in line and not line.strip().startswith("#")]
        self.assertEqual(lines, ["&& startsWith(github.event.comment.body, '/eip recheck') }}", "EIP_COMMENT_BODY: ${{ github.event.comment.body }}"])

    def test_no_secret_other_than_the_eip_repo_token(self):
        self.assertEqual(sorted(set(re.findall(r"secrets\.([A-Za-z0-9-]+)", TEXT))), ["eip-repo-token"])
        self.assertNotIn("secrets: inherit", TEXT)


class BaselineWorkflowGainsNoScopeTests(unittest.TestCase):
    def test_no_actions_write_anywhere_in_the_baseline_command_workflow(self):
        text = BASELINE.read_text()
        doc = yaml.safe_load(text)
        self.assertEqual(doc["permissions"], {})
        for name, job in doc["jobs"].items():
            self.assertNotEqual(job["permissions"].get("actions"), "write", name)
        self.assertNotIn("actions: write", text)
        self.assertNotIn("/rerun", text)

    def test_the_baseline_caller_template_still_asks_for_actions_read_only(self):
        template = yaml.safe_load((ROOT / "docs/baseline-command-template.yml").read_text())
        self.assertEqual(template["permissions"]["actions"], "read")


class CallerTemplateTests(unittest.TestCase):
    def test_trigger_is_new_issue_comments(self):
        self.assertEqual(on(TEMPLATE), {"issue_comment": {"types": ["created"]}})

    def test_concurrency_is_per_comment(self):
        self.assertEqual(TEMPLATE["concurrency"], {"group": "eip-recheck-command-caller-${{ github.event.comment.id }}"})

    def test_permissions_are_the_ceiling_of_the_called_jobs(self):
        self.assertEqual(TEMPLATE["permissions"], {"actions": "write", "pull-requests": "write"})
        for job in JOBS.values():
            for scope, level in job["permissions"].items():
                self.assertIn(scope, TEMPLATE["permissions"])
                if level == "write":
                    self.assertEqual(TEMPLATE["permissions"][scope], "write")

    def test_calls_the_reusable_workflow_pinned_with_known_inputs(self):
        job = TEMPLATE["jobs"]["recheck-command"]
        self.assertRegex(job["uses"], rf"^{EIP_REPO}/\.github/workflows/eip-recheck-command\.yml@[0-9a-f]{{40}}$")
        self.assertRegex(TEMPLATE_TEXT, r"eip-recheck-command\.yml@[0-9a-f]{40} # v\d+\.\d+\.\d+\n")
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        for key in job["with"]:
            self.assertIn(key, inputs)
        self.assertEqual(job["with"]["review-workflow"], inputs["review-workflow"]["default"])
        self.assertIn("github.event.issue.pull_request", job["if"])
        self.assertIn("startsWith(github.event.comment.body, '/eip recheck')", job["if"])
        self.assertNotIn("secrets: inherit", TEMPLATE_TEXT)

    def test_the_documentation_shows_the_template_as_it_is(self):
        doc = DOC_PATH.read_text()
        block = re.search(r"```yaml\n(name: EIP Recheck Command\n.*?)```", doc, re.S)
        self.assertIsNotNone(block)
        self.assertEqual(block.group(1), TEMPLATE_TEXT)


if __name__ == "__main__":
    unittest.main()
