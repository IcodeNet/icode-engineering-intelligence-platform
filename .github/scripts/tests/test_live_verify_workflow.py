"""Structure test for eip-live-verify.yml: a manual, read-only workflow that checks EIP against its own repository."""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-live-verify.yml"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOBS = WORKFLOW["jobs"]
CODE = "\n".join(line for line in TEXT.splitlines() if not line.lstrip().startswith("#"))
PIN = re.compile(r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
GUARD = "github.repository == 'IcodeNet/icode-engineering-intelligence-platform'"
CHECKOUT = "actions/checkout@34e114876b0b11c390a56381ad16ebd13914f8d5"
UPLOAD = "actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02"
DOWNLOAD = "actions/download-artifact@d3f86a106a0bac45b974a628896c90dbdf5c8093"
TAG_REGEX = r"^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$"


def on():
    return WORKFLOW.get("on", WORKFLOW.get(True))


class TriggerTests(unittest.TestCase):
    def test_workflow_dispatch_only(self):
        self.assertEqual(list(on()), ["workflow_dispatch"])

    def test_inputs(self):
        inputs = on()["workflow_dispatch"]["inputs"]
        self.assertEqual(list(inputs), ["checks", "tag", "artifact-prefix", "days"])
        self.assertEqual(inputs["checks"]["default"], "all")
        self.assertEqual(inputs["checks"]["type"], "choice")
        self.assertEqual(inputs["checks"]["options"], ["all", "release", "reports", "code-scanning", "pr-artefacts"])
        self.assertEqual(inputs["tag"]["default"], "")

    def test_no_secrets_and_no_other_triggers(self):
        self.assertNotIn("secrets.", CODE)
        for needle in ("pull_request", "workflow_call", "schedule", "workflow_run"):
            self.assertNotIn(needle, CODE, needle)


class PermissionTests(unittest.TestCase):
    def test_top_level_permissions_are_empty(self):
        self.assertEqual(WORKFLOW["permissions"], {})

    def test_exact_permissions_per_job(self):
        self.assertEqual(list(JOBS), ["release", "reports", "code-scanning", "pr-artefacts", "summary"])
        self.assertEqual(JOBS["release"]["permissions"], {"contents": "read", "attestations": "read"})
        self.assertEqual(JOBS["reports"]["permissions"], {"contents": "read", "actions": "read", "pull-requests": "read"})
        self.assertEqual(JOBS["code-scanning"]["permissions"], {"contents": "read", "security-events": "read"})
        self.assertEqual(JOBS["pr-artefacts"]["permissions"], {"contents": "read", "actions": "read", "pull-requests": "read"})
        self.assertEqual(JOBS["summary"]["permissions"], {"contents": "read"})

    def test_no_write_scope_anywhere(self):
        self.assertNotRegex(CODE, r":\s*write\b")
        self.assertNotIn("id-token", CODE)


class GuardTests(unittest.TestCase):
    def test_every_job_has_the_repository_guard(self):
        for name, job in JOBS.items():
            self.assertIn(GUARD, job["if"], name)

    def test_checks_input_selects_each_job(self):
        for name, group in (("release", "release"), ("reports", "reports"), ("code-scanning", "code-scanning"), ("pr-artefacts", "pr-artefacts")):
            self.assertIn("inputs.checks == 'all'", JOBS[name]["if"])
            self.assertIn("inputs.checks == '{}'".format(group), JOBS[name]["if"])

    def test_summary_runs_always_and_needs_every_check(self):
        self.assertIn("always()", JOBS["summary"]["if"])
        self.assertEqual(JOBS["summary"]["needs"], ["release", "reports", "code-scanning", "pr-artefacts"])


class StepTests(unittest.TestCase):
    def steps(self):
        for name, job in JOBS.items():
            for step in job["steps"]:
                yield name, step

    def test_no_expression_in_run_scripts(self):
        for name, step in self.steps():
            self.assertNotIn("${{", step.get("run", ""), (name, step.get("name")))

    def test_inputs_reach_scripts_through_env_only(self):
        for name, step in self.steps():
            for key, value in (step.get("with") or {}).items():
                self.assertNotIn("inputs.", str(value), (name, key))
        for name, job in JOBS.items():
            self.assertNotIn("inputs.", str(job.get("env", "")), name)
        self.assertEqual(next(s for s in JOBS["release"]["steps"] if s["name"] == "Verify the release")["env"]["EIP_LV_TAG"], "${{ inputs.tag }}")

    def test_actions_are_pinned_with_version_comments(self):
        uses = re.findall(r"^\s*(?:- )?uses:\s*(\S+)(.*)$", CODE, re.M)
        self.assertTrue(uses)
        for ref, rest in uses:
            self.assertRegex(ref, PIN)
            self.assertRegex(rest, r"#\s*v\d+\.\d+\.\d+")
            self.assertIn(ref, (CHECKOUT, UPLOAD, DOWNLOAD))

    def test_checkouts_keep_no_credentials(self):
        count = 0
        for name, step in self.steps():
            if step.get("uses", "").startswith("actions/checkout"):
                count += 1
                self.assertIs(step["with"]["persist-credentials"], False, name)
        self.assertEqual(count, 5)

    def test_tag_is_validated_before_the_checkout(self):
        steps = JOBS["release"]["steps"]
        self.assertEqual(steps[0]["name"], "Validate the tag input")
        self.assertIn(TAG_REGEX, steps[0]["run"])
        self.assertEqual(steps[0]["env"], {"EIP_LV_TAG": "${{ inputs.tag }}"})

    def test_scripts_run_isolated_and_the_token_is_scoped_to_the_step(self):
        for name, step in self.steps():
            if "live-verify.py" in step.get("run", ""):
                self.assertTrue(step["run"].startswith("python3 -I .github/scripts/live-verify.py "), name)
        self.assertNotIn("GH_TOKEN", str(JOBS["summary"]))
        for name in ("release", "reports", "code-scanning", "pr-artefacts"):
            self.assertNotIn("env", JOBS[name])

    def test_results_are_uploaded_per_job_and_merged_by_the_summary(self):
        for name in ("release", "reports", "code-scanning", "pr-artefacts"):
            upload = JOBS[name]["steps"][-1]
            self.assertEqual(upload["with"]["name"], "eip-live-verify-result-" + name)
            self.assertEqual(upload["if"], "${{ always() }}")
        download = next(s for s in JOBS["summary"]["steps"] if s.get("uses", "").startswith("actions/download-artifact"))
        self.assertEqual(download["with"]["pattern"], "eip-live-verify-result-*")
        self.assertEqual(JOBS["summary"]["steps"][-1]["with"]["name"], "eip-live-verify")

    def test_jobs_are_bounded(self):
        for name, job in JOBS.items():
            self.assertLessEqual(job["timeout-minutes"], 15, name)


if __name__ == "__main__":
    unittest.main()
