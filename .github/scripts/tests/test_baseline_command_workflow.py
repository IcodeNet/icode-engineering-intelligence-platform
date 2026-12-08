"""Structure test for eip-baseline-command.yml and its caller template: the trust boundary of the baseline command.

The workflow runs on `issue_comment` in the base repository with its token, so it must never check out or run the pull
request, must keep write permissions on the one job that opens the decisions pull request, must pass untrusted values to
scripts through env only and must pin every action to a full commit SHA.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-baseline-command.yml"
TEMPLATE_PATH = ROOT / "docs/baseline-command-template.yml"
DOC_PATH = ROOT / "docs/baseline-decisions.md"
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


class BaselineCommandWorkflowTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only_so_it_is_opt_in(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])

    def test_inputs_and_secrets(self):
        call = on(WORKFLOW)["workflow_call"]
        self.assertEqual(sorted(call["inputs"]), ["artifact-prefix", "decisions-path", "eip-ref", "review-workflow"])
        self.assertEqual(list(call["secrets"]), ["eip-repo-token"])

    def test_review_workflow_input_is_optional_and_matches_the_caller_template(self):
        spec = on(WORKFLOW)["workflow_call"]["inputs"]["review-workflow"]
        self.assertFalse(spec["required"])
        self.assertEqual(spec["default"], ".github/workflows/eip-review.yml")
        caller = (ROOT / "docs/workflow-template.yml").read_text()
        self.assertIn("as .github/workflows/eip-review.yml", caller)
        self.assertEqual(TEMPLATE["jobs"]["baseline-command"]["with"]["review-workflow"], spec["default"])
        env = JOBS["check"]["steps"][-1]["env"]
        self.assertEqual(env["EIP_REVIEW_WORKFLOW"], "${{ inputs.review-workflow }}")

    def test_top_level_permissions_are_empty(self):
        self.assertEqual(WORKFLOW["permissions"], {})

    def test_job_permissions_are_least_privilege(self):
        self.assertEqual(list(JOBS), ["check", "record", "reply-rejected", "explain", "confirm-override"])
        self.assertEqual(JOBS["check"]["permissions"], {"actions": "read", "contents": "read", "pull-requests": "read"})
        self.assertEqual(JOBS["record"]["permissions"], {"contents": "write", "pull-requests": "write"})
        self.assertEqual(JOBS["reply-rejected"]["permissions"], {"pull-requests": "write"})
        self.assertEqual(JOBS["explain"]["permissions"], {"pull-requests": "write"})
        # The override adds no permission: its reply job is as small as the other reply jobs.
        self.assertEqual(JOBS["confirm-override"]["permissions"], {"pull-requests": "write"})
        writers = [name for name, job in JOBS.items() if job["permissions"].get("contents") == "write"]
        self.assertEqual(writers, ["record"])

    def test_check_runs_only_for_new_pull_request_comments_from_users(self):
        cond = JOBS["check"]["if"]
        for part in ("github.event_name == 'issue_comment'", "github.event.action == 'created'",
                     "github.event.issue.pull_request", "github.event.comment.user.type == 'User'",
                     "!endsWith(github.event.comment.user.login, '[bot]')", "startsWith(github.event.comment.body, '/eip ')"):
            self.assertIn(part, cond)

    def test_writing_jobs_depend_on_the_check_outcome(self):
        self.assertEqual(JOBS["record"]["needs"], "check")
        self.assertEqual(JOBS["record"]["if"], "${{ needs.check.outputs.outcome == 'accepted' }}")
        self.assertEqual(JOBS["reply-rejected"]["needs"], "check")
        self.assertEqual(JOBS["reply-rejected"]["if"], "${{ needs.check.outputs.outcome == 'rejected' }}")
        self.assertEqual(JOBS["explain"]["needs"], "check")
        self.assertEqual(JOBS["explain"]["if"], "${{ needs.check.outputs.outcome == 'explain' }}")

    def test_explain_reply_gets_only_check_outputs_through_env(self):
        step = next(s for s in JOBS["explain"]["steps"] if "run" in s)
        expected = {"GH_TOKEN": "${{ github.token }}", "EIP_REPOSITORY": "${{ github.repository }}"}
        for name, output in (("EIP_PR_NUMBER", "pr"), ("EIP_FINGERPRINT", "fingerprint"), ("EIP_HEAD_SHA", "head-sha"),
                             ("EIP_EXPLAIN_KEY", "explain-key"), ("EIP_SEVERITY", "severity"), ("EIP_FILE", "file"),
                             ("EIP_LINE", "line"), ("EIP_STATUS", "status"), ("EIP_SUPPRESSED", "suppressed"),
                             ("EIP_ADVISORY", "advisory"), ("EIP_BLOCKS_ANY_SEVERITY", "blocks-any-severity"), ("EIP_DISMISSABLE", "dismissable"), ("EIP_MESSAGE", "message")):
            expected[name] = f"${{{{ needs.check.outputs.{output} }}}}"
            self.assertEqual(JOBS["check"]["outputs"][output], f"${{{{ steps.check.outputs.{output} }}}}")
        self.assertEqual(step["env"], expected)
        self.assertNotIn("github.event", str(JOBS["explain"]["steps"]))

    def test_override_confirmation_runs_only_for_an_accepted_override_and_gets_check_outputs_through_env(self):
        job = JOBS["confirm-override"]
        self.assertEqual(job["needs"], "check")
        self.assertEqual(job["if"], "${{ needs.check.outputs.outcome == 'override' || needs.check.outputs.outcome == 'override-clear' }}")
        step = next(s for s in job["steps"] if "run" in s)
        self.assertTrue(step["run"].endswith("eip-baseline-command.py confirm"))
        expected = {"GH_TOKEN": "${{ github.token }}", "EIP_REPOSITORY": "${{ github.repository }}"}
        for name, output in (("EIP_PR_NUMBER", "pr"), ("EIP_VERB", "verb"), ("EIP_COMMENTER", "login"),
                             ("EIP_OVERRIDE_CHECK", "override-check"), ("EIP_COMMENT_ID", "comment-id"), ("EIP_HEAD_SHA", "head-sha")):
            expected[name] = f"${{{{ needs.check.outputs.{output} }}}}"
            self.assertEqual(JOBS["check"]["outputs"][output], f"${{{{ steps.check.outputs.{output} }}}}")
        self.assertEqual(step["env"], expected)
        self.assertNotIn("github.event", str(job["steps"]))
        # Only the check job reads the comment number from the event; it is a number that GitHub assigns.
        check = next(s for s in JOBS["check"]["steps"] if "run" in s)
        self.assertEqual(check["env"]["EIP_COMMENT_ID"], "${{ github.event.comment.id }}")

    def test_the_check_job_stays_read_only_and_no_other_job_gains_write_for_the_override(self):
        self.assertEqual(JOBS["check"]["permissions"], {"actions": "read", "contents": "read", "pull-requests": "read"})
        self.assertNotIn("write", str(JOBS["check"]["permissions"]))
        for name, job in JOBS.items():
            for permission in job["permissions"]:
                self.assertIn(permission, ("actions", "contents", "pull-requests"), name)

    def test_no_job_level_concurrency_so_no_pending_reply_is_cancelled(self):
        # A shared job-level group keeps one pending job and cancels the others, which would drop replies. The caller's
        # group, keyed on the comment id, gives one reply per comment.
        for name, job in JOBS.items():
            self.assertNotIn("concurrency", job, name)
        self.assertNotIn("concurrency", WORKFLOW)

    def test_rejected_reply_knows_the_verb(self):
        step = next(s for s in JOBS["reply-rejected"]["steps"] if "run" in s)
        self.assertEqual(step["env"]["EIP_VERB"], "${{ needs.check.outputs.verb }}")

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
            self.assertNotIn(forbidden, TEXT, forbidden)
        for step in all_steps():
            run = step.get("run", "")
            self.assertNotRegex(run, r"\bgit\s+(fetch|checkout|clone|push|switch)\b", run)
            self.assertNotRegex(run, r"\bgh\s+pr\s+checkout\b", run)

    def test_run_steps_have_no_expressions_and_untrusted_values_reach_scripts_through_env(self):
        runs = [s for s in all_steps() if "run" in s]
        self.assertEqual(len(runs), 5)
        for step in runs:
            self.assertNotIn("${{", step["run"])
            self.assertRegex(step["run"], r"^python3 -I \.eip-repo/\.github/scripts/eip-baseline-command\.py (check|open-pr|reply|explain|confirm)$")
            self.assertEqual(step["env"]["GH_TOKEN"], "${{ github.token }}")
        check = next(s for s in JOBS["check"]["steps"] if "run" in s)
        self.assertEqual(check["env"]["EIP_COMMENT_BODY"], "${{ github.event.comment.body }}")
        record = next(s for s in JOBS["record"]["steps"] if "run" in s)
        self.assertEqual(record["env"]["EIP_REASON"], "${{ needs.check.outputs.reason }}")
        self.assertEqual(record["env"]["EIP_HEAD_SHA"], "${{ needs.check.outputs.head-sha }}")
        self.assertEqual(record["env"]["EIP_RUN_ATTEMPT"], "${{ github.run_attempt }}")
        self.assertEqual(JOBS["check"]["outputs"]["head-sha"], "${{ steps.check.outputs.head-sha }}")

    def test_comment_body_appears_only_in_env_and_the_job_condition(self):
        lines = [line.strip() for line in TEXT.splitlines() if "github.event.comment.body" in line]
        self.assertEqual(lines, ["&& startsWith(github.event.comment.body, '/eip ') }}", "EIP_COMMENT_BODY: ${{ github.event.comment.body }}"])

    def test_no_secret_other_than_the_eip_repo_token(self):
        self.assertEqual(sorted(set(re.findall(r"secrets\.([A-Za-z0-9_-]+)", TEXT))), ["eip-repo-token"])
        self.assertNotIn("secrets: inherit", TEXT)


class CallerTemplateTests(unittest.TestCase):
    def test_trigger_is_new_issue_comments(self):
        self.assertEqual(on(TEMPLATE), {"issue_comment": {"types": ["created"]}})

    def test_concurrency_is_per_comment(self):
        self.assertEqual(TEMPLATE["concurrency"], {"group": "eip-baseline-command-${{ github.event.comment.id }}"})

    def test_permissions_are_the_ceiling_of_the_called_jobs(self):
        self.assertEqual(TEMPLATE["permissions"], {"actions": "read", "contents": "write", "pull-requests": "write"})

    def test_calls_the_reusable_workflow_pinned_with_known_inputs(self):
        job = TEMPLATE["jobs"]["baseline-command"]
        self.assertRegex(job["uses"], rf"^{EIP_REPO}/\.github/workflows/eip-baseline-command\.yml@[0-9a-f]{{40}}$")
        self.assertRegex(TEMPLATE_TEXT, r"eip-baseline-command\.yml@[0-9a-f]{40} # v\d+\.\d+\.\d+\n")
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        for key in job["with"]:
            self.assertIn(key, inputs)
        self.assertIn("github.event.issue.pull_request", job["if"])
        self.assertNotIn("secrets: inherit", TEMPLATE_TEXT)

    def test_the_documentation_shows_the_template_as_it_is(self):
        doc = DOC_PATH.read_text()
        block = re.search(r"```yaml\n(name: EIP Baseline Command\n.*?)```", doc, re.S)
        self.assertIsNotNone(block)
        self.assertEqual(block.group(1), TEMPLATE_TEXT)


if __name__ == "__main__":
    unittest.main()
