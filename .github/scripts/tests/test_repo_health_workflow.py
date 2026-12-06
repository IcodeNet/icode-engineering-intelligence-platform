"""Structure test for eip-repo-health.yml, its caller template and its self-test.

The reusable workflow is informational only: it is called, never triggered by a pull request, holds two scopes, keeps
EIP outside the caller's checkout, passes every value through env and publishes through publish-repo-health.sh.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-repo-health.yml"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOB = WORKFLOW["jobs"]["health"]
STEPS = JOB["steps"]
TEMPLATE_PATH = ROOT / "docs/repo-health-template.yml"
TEMPLATE_TEXT = TEMPLATE_PATH.read_text()
TEMPLATE = yaml.safe_load(TEMPLATE_TEXT)
SELF_TEST = yaml.safe_load((ROOT / ".github/workflows/eip-repo-health-self-test.yml").read_text())
SCRIPT = (ROOT / ".github/scripts/publish-repo-health.sh").read_text()
PINNED = re.compile(r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
CALLED = "IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-repo-health.yml"


def on(doc):
    return doc.get("on", doc.get(True))


def step(name):
    return next(s for s in STEPS if s.get("name") == name)


def uses_lines(text):
    return [line.strip() for line in text.splitlines() if re.match(r"^\s*(-\s+)?uses:", line)]


class TriggerAndInputTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])
        self.assertNotIn("if", JOB)  # nothing in the job depends on a pull request

    def test_inputs_and_defaults(self):
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        self.assertEqual(list(inputs), ["eip-ref", "eip-repository", "issue-label", "report-command", "details-dir",
                                        "close-previous", "dry-run"])
        self.assertTrue(inputs["eip-ref"]["required"])
        for name, default in (("eip-repository", "IcodeNet/icode-engineering-intelligence-platform"), ("issue-label", "repo-health"),
                              ("report-command", ""), ("details-dir", ""), ("close-previous", True), ("dry-run", False)):
            self.assertFalse(inputs[name]["required"], name)
            self.assertEqual(inputs[name]["default"], default, name)
        self.assertEqual(inputs["close-previous"]["type"], "boolean")
        self.assertEqual(inputs["dry-run"]["type"], "boolean")

    def test_outputs(self):
        self.assertEqual(list(on(WORKFLOW)["workflow_call"]["outputs"]), ["title", "issue-url"])


class PermissionAndCheckoutTests(unittest.TestCase):
    def test_workflow_grants_nothing_and_the_job_two_scopes(self):
        self.assertEqual(WORKFLOW["permissions"], {})
        self.assertEqual(JOB["permissions"], {"contents": "read", "issues": "write"})

    def test_every_action_is_pinned_with_a_version_comment(self):
        lines = uses_lines(TEXT)
        self.assertTrue(lines)
        for line in lines:
            ref = re.match(r"^(?:-\s+)?uses:\s*(\S+)", line).group(1)
            self.assertRegex(ref, PINNED, line)
            self.assertRegex(line, r"#\s*v\d+\.\d+\.\d+$", line)

    def test_checkouts_keep_no_credential(self):
        checkouts = [s for s in STEPS if str(s.get("uses", "")).startswith("actions/checkout@")]
        self.assertEqual(len(checkouts), 2)
        for s in checkouts:
            self.assertIs(s["with"]["persist-credentials"], False)

    def test_eip_is_checked_out_at_eip_ref_and_moved_out_before_the_caller_checkout(self):
        names = [s.get("name") for s in STEPS]
        eip = step("Checkout EIP")
        self.assertEqual(eip["with"]["ref"], "${{ inputs.eip-ref }}")
        self.assertEqual(step("Move EIP outside the workspace")["env"]["EIP_DIR"], "${{ runner.temp }}/eip-repo")
        self.assertLess(names.index("Move EIP outside the workspace"), names.index("Checkout repository"))
        self.assertNotIn("path", step("Checkout repository")["with"])

    def test_scripts_run_from_the_eip_checkout(self):
        self.assertIn('python3 -I "${EIP_DIR}/reporting/repo-health/default_report.py"', step("Generate report (built-in generator)")["run"])
        self.assertIn('bash "${EIP_DIR}/.github/scripts/publish-repo-health.sh"', step("Open issue, post detail comments, close last week's issue")["run"])


class InjectionTests(unittest.TestCase):
    def test_no_expression_in_any_run_script(self):
        for s in STEPS:
            if "run" in s:
                self.assertNotIn("${{", s["run"], s.get("name"))

    def test_inputs_reach_scripts_through_env(self):
        self.assertEqual(step("Generate report (report-command)")["env"]["REPORT_COMMAND"], "${{ inputs.report-command }}")
        publish = step("Open issue, post detail comments, close last week's issue")["env"]
        self.assertEqual(publish["ISSUE_LABEL"], "${{ inputs.issue-label }}")
        self.assertEqual(publish["CLOSE_PREVIOUS"], "${{ inputs.close-previous }}")
        self.assertEqual(publish["GH_TOKEN"], "${{ github.token }}")

    def test_the_built_in_generator_gets_no_token(self):
        self.assertNotIn("GH_TOKEN", step("Generate report (built-in generator)").get("env", {}))

    def test_generator_steps_are_mutually_exclusive(self):
        self.assertEqual(step("Generate report (built-in generator)")["if"], "${{ inputs.report-command == '' }}")
        self.assertEqual(step("Generate report (report-command)")["if"], "${{ inputs.report-command != '' }}")


class PublishTests(unittest.TestCase):
    def test_label_is_created_when_missing(self):
        self.assertIn('gh label list', SCRIPT)
        self.assertIn('gh label create "${ISSUE_LABEL}"', SCRIPT)
        self.assertNotIn("--force", SCRIPT)

    def test_close_previous_lists_before_create_and_closes_after_comments(self):
        listed = SCRIPT.index("gh issue list")
        created = SCRIPT.index("gh issue create")
        commented = SCRIPT.index("gh issue comment")
        closed = SCRIPT.index("gh issue close")
        self.assertLess(listed, created)
        self.assertLess(created, commented)
        self.assertLess(commented, closed)
        self.assertIn('if [[ "${CLOSE_PREVIOUS}" == "true" ]]', SCRIPT)
        self.assertIn('--author "app/github-actions"', SCRIPT)
        self.assertIn('Superseded by ${issue_url}', SCRIPT)

    def test_dry_run_exits_before_any_gh_call(self):
        dry = SCRIPT.index('if [[ "${DRY_RUN}" == "true" ]]')
        self.assertLess(dry, SCRIPT.index("gh label"))
        self.assertIn("GITHUB_STEP_SUMMARY", SCRIPT[dry:SCRIPT.index("gh label")])

    def test_pull_request_events_force_a_dry_run(self):
        check = step("Check inputs")
        self.assertEqual(check["env"]["EVENT_NAME"], "${{ github.event_name }}")
        self.assertIn('"${EVENT_NAME}" == pull_request*', check["run"])
        self.assertIn("REPO_HEALTH_DRY_RUN=${dry}", check["run"])

    def test_dry_run_uploads_the_report(self):
        upload = step("Upload the report (dry run)")
        self.assertEqual(upload["if"], "${{ env.REPO_HEALTH_DRY_RUN == 'true' }}")
        self.assertEqual(upload["with"]["name"], "repo-health-report")


class TemplateTests(unittest.TestCase):
    def test_template_is_short(self):
        self.assertLessEqual(len([line for line in TEMPLATE_TEXT.splitlines() if line.strip() and not line.startswith("#")]), 15)

    def test_template_runs_weekly_off_the_hour_and_by_hand(self):
        triggers = on(TEMPLATE)
        self.assertEqual(set(triggers), {"schedule", "workflow_dispatch"})
        minute, hour, dom, month, dow = triggers["schedule"][0]["cron"].split()
        self.assertNotIn(minute, ("0", "00", "30"))
        self.assertEqual((dom, month), ("*", "*"))
        self.assertRegex(dow, r"^[0-6]$")

    def test_template_grants_exactly_what_the_job_requests(self):
        self.assertEqual(TEMPLATE["permissions"], JOB["permissions"])

    def test_template_calls_the_workflow_pinned_with_eip_ref(self):
        job = TEMPLATE["jobs"]["repo-health"]
        self.assertEqual(job["uses"], f"{CALLED}@<sha>")
        self.assertEqual(job["with"], {"eip-ref": "<sha>"})
        self.assertRegex(TEMPLATE_TEXT, r"eip-repo-health\.yml@<sha> # vX\.Y\.Z")

    def test_template_passes_only_defined_inputs(self):
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        for key in TEMPLATE["jobs"]["repo-health"]["with"]:
            self.assertIn(key, inputs)


class SelfTestTests(unittest.TestCase):
    def test_self_test_calls_the_local_workflow_in_dry_run(self):
        job = SELF_TEST["jobs"]["health"]
        self.assertEqual(job["uses"], "./.github/workflows/eip-repo-health.yml")
        self.assertIs(job["with"]["dry-run"], True)
        self.assertIn("github.event.pull_request.head.repo.full_name == github.repository", job["if"])
        self.assertIn("dependabot[bot]", job["if"])

    def test_self_test_grants_what_the_called_job_requests(self):
        self.assertEqual(SELF_TEST["permissions"], JOB["permissions"])

    def test_self_test_watches_the_workflow_script_and_generator(self):
        paths = on(SELF_TEST)["pull_request"]["paths"]
        for path in (".github/workflows/eip-repo-health.yml", ".github/scripts/publish-repo-health.sh", "reporting/repo-health/**"):
            self.assertIn(path, paths)

    def test_assert_job_checks_the_title_line(self):
        run = SELF_TEST["jobs"]["assert"]["steps"][-1]["run"]
        self.assertIn("# Repo health: ", run)
        self.assertNotIn("${{", run)


if __name__ == "__main__":
    unittest.main()
