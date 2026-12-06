"""Structure test for merge queue (merge_group) support and artefact retention in the reusable workflow.

The review job also runs on merge_group events, where github.event.pull_request is empty. In an expression an empty
value equals false, so a step that tests `head.repo.fork == false` would run on a merge group. Every use of the pull
request context must therefore sit behind an explicit guard (`github.event.pull_request.number != null`), except the
base and head commits, which fall back to the merge group's, and the host environment values that are empty-safe.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/eip-pr-review.yml").read_text())
ACTION = yaml.safe_load((ROOT / "action.yml").read_text())
REVIEW = WORKFLOW["jobs"]["review"]
GUARD = "github.event.pull_request.number != null"
# Steps whose pull request values are empty-safe on a merge group (the host treats an empty number, title and body as absent).
EMPTY_SAFE = {"Run Review Host", "Checkout PR merge ref", "Build Setup status"}
PR_CONTEXT = re.compile(r"github\.event\.pull_request\.(?!(?:base|head)\.sha\b)|context\.payload\.pull_request")


def workflow_on():
    # PyYAML reads the key `on` as the boolean True.
    return WORKFLOW.get("on", WORKFLOW.get(True))


class MergeGroupWorkflowTests(unittest.TestCase):
    def test_review_job_runs_on_merge_group(self):
        condition = REVIEW["if"]
        self.assertIn("github.event.merge_group.head_sha != null", condition)
        self.assertIn("github.event.pull_request.number != null", condition)

    def test_pull_request_only_steps_are_guarded(self):
        unguarded = []
        for step in REVIEW["steps"]:
            body = yaml.safe_dump({k: v for k, v in step.items() if k != "if"})
            if PR_CONTEXT.search(body) and GUARD not in str(step.get("if", "")) and step["name"] not in EMPTY_SAFE:
                unguarded.append(step["name"])
        self.assertEqual(unguarded, [], "steps use the pull request context without a number guard")

    def test_known_pull_request_only_steps_carry_the_guard(self):
        names = {s["name"]: s for s in REVIEW["steps"]}
        for name in ("Upload SARIF to Code Scanning", "Request reviewers from routing.json", "Apply EIP risk label to PR",
                     "Upsert sticky PR comment", "Post fix suggestions", "List pull request comments for Setup status", "Add Setup status to the first EIP comment on the pull request"):
            self.assertIn(GUARD, names[name]["if"], name)

    def test_range_falls_back_to_the_merge_group(self):
        text = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
        review = text[text.index("\n  review:"):text.index("\n  publish-baseline:")]
        for kind, field in (("base", "base_sha"), ("head", "head_sha")):
            uses = re.findall(r"\$\{\{ ([^}]*github\.event\.pull_request\.%s\.sha[^}]*)\}\}" % kind, review)
            self.assertTrue(uses, kind)
            for use in uses:
                self.assertIn("github.event.merge_group.%s" % field, use)

    def test_checkout_uses_the_merge_group_head(self):
        step = next(s for s in REVIEW["steps"] if s["name"] == "Checkout PR merge ref")
        ref = step["with"]["ref"]
        self.assertIn("github.event.merge_group.head_sha", ref)
        self.assertIn(GUARD + " &&", ref)

    def test_every_review_upload_uses_the_retention_input(self):
        uploads = [s for s in REVIEW["steps"] if str(s.get("uses", "")).startswith("actions/upload-artifact@")]
        self.assertEqual(len(uploads), 7)
        for step in uploads:
            self.assertEqual(step["with"]["retention-days"], "${{ inputs.artifact-retention-days }}", step["name"])

    def test_retention_input_and_validation(self):
        spec = workflow_on()["workflow_call"]["inputs"]["artifact-retention-days"]
        self.assertEqual(spec["default"], 14)
        self.assertEqual(spec["type"], "number")
        first = next(s for s in REVIEW["steps"] if s["name"] == "Validate artifact-retention-days")
        self.assertIn("1 to 90", first["run"])

    def test_the_first_step_records_the_job_start_for_the_run_cost(self):
        first = REVIEW["steps"][0]
        self.assertEqual(first["name"], "Record the job start time")
        self.assertIn('EIP_JOB_STARTED_AT=$(date -u +%Y-%m-%dT%H:%M:%SZ)', first["run"])
        self.assertIn('>> "${GITHUB_ENV}"', first["run"])
        self.assertNotIn("secrets.", yaml.safe_dump(first))

    def test_ai_keys_are_not_passed_on_merge_group(self):
        step = next(s for s in REVIEW["steps"] if s["name"] == "Run Review Host")
        secrets = {"AZURE_AI_ENDPOINT": "azure-ai-endpoint", "AZURE_AI_KEY": "azure-ai-key",
                   "AZURE_AI_DEPLOYMENT": "azure-ai-deployment", "OPENAI_API_KEY": "openai-api-key",
                   "EIP_AI_API_KEY": "ai-api-key", "ANTHROPIC_API_KEY": "anthropic-api-key"}
        for var, name in secrets.items():
            self.assertEqual(step["env"][var], "${{ %s && secrets.%s || '' }}" % ("github.event.pull_request.number != null", name), var)
        # No other step reads an AI secret.
        for other in REVIEW["steps"]:
            if other is not step:
                self.assertNotRegex(yaml.safe_dump(other), r"secrets\.(azure-ai|openai-api|ai-api|anthropic)", other["name"])

    def test_composite_action_takes_the_merge_group_range(self):
        text = (ROOT / "action.yml").read_text()
        self.assertIn("github.event.pull_request.base.sha || github.event.merge_group.base_sha", text)
        self.assertIn("github.event.pull_request.head.sha || github.event.merge_group.head_sha", text)
        self.assertEqual(ACTION["runs"]["using"], "composite")

    def test_caller_template_triggers_on_merge_group(self):
        template = yaml.safe_load((ROOT / "docs/workflow-template.yml").read_text())
        self.assertIn("merge_group", template.get("on", template.get(True)))


if __name__ == "__main__":
    unittest.main()
