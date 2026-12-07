"""Structure test for eip-dashboard-issue.yml, its caller template and its self-test: called only, four fixed scopes,
EIP outside the caller's checkout, every value through env, pinned actions, and a dry run on EIP's own pull requests."""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
TEXT = (ROOT / ".github/workflows/eip-dashboard-issue.yml").read_text(encoding="utf-8")
WORKFLOW = yaml.safe_load(TEXT)
JOB = WORKFLOW["jobs"]["dashboard"]
TEMPLATE = yaml.safe_load((ROOT / "docs/dashboard-issue-template.yml").read_text(encoding="utf-8"))
SELF_TEST = yaml.safe_load((ROOT / ".github/workflows/eip-dashboard-issue-self-test.yml").read_text(encoding="utf-8"))
SCOPES = {"contents": "read", "issues": "write", "actions": "read", "pull-requests": "read"}


def on(doc):
    return doc.get("on", doc.get(True))


class WorkflowTests(unittest.TestCase):
    def test_called_only_with_documented_inputs(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        self.assertEqual(list(inputs), ["eip-ref", "eip-repository", "issue-label", "pin", "review-workflow",
                                        "artifact-prefix", "lookback-days", "controls", "dry-run"])
        self.assertEqual((inputs["review-workflow"]["default"], inputs["artifact-prefix"]["default"],
                          inputs["lookback-days"]["default"]), (".github/workflows/eip-review.yml", "eip", 30))
        self.assertTrue(inputs["eip-ref"]["required"])
        self.assertEqual((inputs["issue-label"]["default"], inputs["pin"]["default"], inputs["dry-run"]["default"]),
                         ("eip-dashboard", True, False))
        self.assertIs(inputs["controls"]["default"], False)
        self.assertEqual(list(on(WORKFLOW)["workflow_call"]["outputs"]), ["issue-url", "controls-issue-url", "dry-run"])

    def test_controls_steps_run_only_with_controls_and_see_no_secret_value(self):
        secrets = on(WORKFLOW)["workflow_call"]["secrets"]
        self.assertEqual(list(secrets), ["azure-ai-endpoint", "azure-ai-key", "azure-ai-deployment", "openai-api-key",
                                         "ai-api-key", "anthropic-api-key"])
        self.assertTrue(all(s["required"] is False for s in secrets.values()))
        steps = [s for s in JOB["steps"] if "controls" in s.get("run", "") and "eip-dashboard-controls-issue.py" in s["run"]]
        self.assertEqual([s["name"] for s in steps], ["Read the controls facts",
                                                      "Find or create the controls issue, edit it when the controls change"])
        names = [s["name"] for s in JOB["steps"]]
        self.assertLess(names.index("Find or create the issue, edit it when the content changes"), names.index(steps[0]["name"]))
        for step in steps:
            self.assertEqual(step["if"], "${{ inputs.controls }}")
            self.assertIn('python3 -I "${EIP_DIR}/.github/scripts/eip-dashboard-controls-issue.py"', step["run"])
            self.assertIn('${RUNNER_TEMP}/eip-dashboard-issue', step["run"])
        env = steps[0]["env"]
        for name in secrets:
            key = "SECRET_PRESENT_" + name.upper().replace("-", "_")
            self.assertEqual(env[key], "${{ secrets.%s && 'true' || 'false' }}" % name)
        self.assertEqual(sum("secrets." in str(v) for s in JOB["steps"] for v in (s.get("env") or {}).values()), len(secrets))
        self.assertEqual(steps[1]["env"]["DRY_RUN"], "${{ steps.publish.outputs.dry-run }}")

    def test_permissions_are_minimal_and_fixed(self):
        self.assertEqual(WORKFLOW["permissions"], {})
        self.assertEqual(JOB["permissions"], SCOPES)
        self.assertNotIn("if", JOB)

    def test_no_expression_in_run_scripts(self):
        for step in JOB["steps"]:
            self.assertNotIn("${{", step.get("run", ""), step.get("name"))

    def test_actions_are_pinned(self):
        for step in JOB["steps"]:
            if "uses" in step:
                self.assertRegex(step["uses"], r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
        self.assertRegex(TEXT, r"actions/checkout@[0-9a-f]{40} # v")

    def test_eip_is_checked_out_first_and_moved_out(self):
        names = [s["name"] for s in JOB["steps"]]
        self.assertLess(names.index("Move EIP outside the workspace"), names.index("Checkout repository"))
        for step in JOB["steps"]:
            if step.get("uses", "").startswith("actions/checkout@"):
                self.assertFalse(step["with"]["persist-credentials"])

    def test_scripts_run_isolated_from_the_eip_checkout(self):
        runs = "\n".join(s.get("run", "") for s in JOB["steps"])
        self.assertIn('python3 -I "${EIP_DIR}/.github/scripts/eip-dashboard-issue.py" build', runs)
        self.assertIn('python3 -I "${EIP_DIR}/.github/scripts/eip-dashboard-issue.py" publish', runs)
        self.assertIn("default_report.py", runs)
        self.assertIn('eip-dashboard-issue.py" collect --out', runs)
        self.assertIn('--records "${out}/records.json"', runs)
        # the base and organisation policy layers are for the controls act job only: these facts are uploaded
        self.assertNotIn("--with-layers", TEXT)
        names = [s["name"] for s in JOB["steps"]]
        self.assertLess(names.index("Read the review records"), names.index("Build the issue body"))
        collect = next(s for s in JOB["steps"] if s.get("name") == "Read the review records")
        self.assertEqual(collect["env"]["GH_TOKEN"], "${{ github.token }}")
        self.assertEqual(collect["env"]["REVIEW_WORKFLOW"], "${{ inputs.review-workflow }}")
        self.assertEqual(collect["env"]["DEFAULT_BRANCH"], "${{ github.event.repository.default_branch }}")
        self.assertEqual(collect["env"]["EIP_REPOSITORY"], "${{ inputs.eip-repository }}")
        self.assertIn("eip_gh_host_setup", collect["run"])
        publish = next(s for s in JOB["steps"] if s.get("id") == "publish")
        self.assertEqual(publish["env"]["EVENT_NAME"], "${{ github.event_name }}")
        self.assertEqual(publish["env"]["DRY_RUN"], "${{ inputs.dry-run }}")

    def test_publishing_runs_share_one_concurrency_group(self):
        self.assertIn("'publish'", JOB["concurrency"]["group"])
        self.assertFalse(JOB["concurrency"]["cancel-in-progress"])


class TemplateTests(unittest.TestCase):
    def test_schedule_and_dispatch_with_exact_scopes(self):
        self.assertEqual(set(on(TEMPLATE)), {"schedule", "workflow_dispatch"})
        self.assertEqual(TEMPLATE["permissions"], SCOPES)
        call = TEMPLATE["jobs"]["dashboard"]
        self.assertRegex(call["uses"], r"/\.github/workflows/eip-dashboard-issue\.yml@<sha>$")
        self.assertEqual(call["with"], {"eip-ref": "<sha>"})
        self.assertNotIn("secrets", call)  # no secret is passed unless controls are turned on

    def test_commented_secrets_block_passes_only_defined_secrets_when_uncommented(self):
        text = (ROOT / "docs/dashboard-issue-template.yml").read_text(encoding="utf-8")
        self.assertIn("# Uncomment the secrets block below together with controls: true.", text)
        uncommented = re.sub(r"(?m)^(\s*)# ((?:controls|secrets|  [a-z-]+-key): )", r"\1\2", text)
        uncommented = re.sub(r"(?m)^(\s*)# (secrets:)$", r"\1\2", uncommented)
        call = yaml.safe_load(uncommented)["jobs"]["dashboard"]
        self.assertIs(call["with"]["controls"], True)
        self.assertEqual(set(call["secrets"]), {"anthropic-api-key", "openai-api-key"})
        self.assertTrue(set(call["secrets"]) <= set(on(WORKFLOW)["workflow_call"]["secrets"]))


class SelfTestTests(unittest.TestCase):
    def test_dry_run_from_the_pull_request_head(self):
        self.assertEqual(list(on(SELF_TEST)), ["pull_request"])
        self.assertEqual(SELF_TEST["permissions"], SCOPES)
        call = SELF_TEST["jobs"]["dashboard"]
        self.assertEqual(call["uses"], "./.github/workflows/eip-dashboard-issue.yml")
        self.assertIs(call["with"]["dry-run"], True)
        self.assertIs(call["with"]["controls"], True)
        self.assertEqual(call["with"]["artifact-prefix"], "eip-released")
        self.assertIn("dependabot[bot]", call["if"])
        self.assertEqual(SELF_TEST["jobs"]["assert"]["permissions"], {})


if __name__ == "__main__":
    unittest.main()
