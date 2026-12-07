"""Structure test for eip-dashboard-issue.yml, its caller template and its self-test: called only, four fixed scopes,
EIP outside the caller's checkout, every value through env, pinned actions, a dry run on EIP's own pull requests, and the
same not applicable rules as eip-repo-health.yml (the same fixed list of check ids, checked the same way)."""
import importlib.util
import json
import os
import re
import subprocess
import tempfile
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
REPO_HEALTH = yaml.safe_load((ROOT / ".github/workflows/eip-repo-health.yml").read_text(encoding="utf-8"))
FIXTURE = ROOT / "reporting/tests/fixtures/acme-orders-web"


def _load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


REPORT = _load("default_report", ROOT / "reporting/repo-health/default_report.py")
DASH = _load("eip_dashboard_issue", ROOT / ".github/scripts/eip-dashboard-issue.py")


def on(doc):
    return doc.get("on", doc.get(True))


class WorkflowTests(unittest.TestCase):
    def test_called_only_with_documented_inputs(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        self.assertEqual(list(inputs), ["eip-ref", "eip-repository", "issue-label", "pin", "review-workflow",
                                        "artifact-prefix", "lookback-days", "not-applicable", "controls", "dry-run"])
        self.assertEqual((inputs["review-workflow"]["default"], inputs["artifact-prefix"]["default"],
                          inputs["lookback-days"]["default"]), (".github/workflows/eip-review.yml", "eip", 30))
        self.assertTrue(inputs["eip-ref"]["required"])
        self.assertEqual((inputs["issue-label"]["default"], inputs["pin"]["default"], inputs["dry-run"]["default"]),
                         ("eip-dashboard", True, False))
        self.assertIs(inputs["controls"]["default"], False)
        self.assertEqual((inputs["not-applicable"]["default"], inputs["not-applicable"]["required"]), ("default", False))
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


def step(name, job=JOB):
    return next(s for s in job["steps"] if s.get("name") == name)


def run_step(name, values, extra_env=None, tmp=None):
    """Run a step's run script in bash, with each `${{ ... }}` of its env replaced from `values` (missing: empty).
    Returns (exit code, combined output)."""
    s = step(name)
    env = {"PATH": os.environ["PATH"], "HOME": tmp, "RUNNER_TEMP": os.path.join(tmp, "temp"),
           "GITHUB_WORKSPACE": str(FIXTURE)}
    for key, expr in (s.get("env") or {}).items():
        inner = re.fullmatch(r"\$\{\{\s*(.+?)\s*\}\}(.*)", str(expr))
        env[key] = values.get(inner.group(1), "") + inner.group(2) if inner else str(expr)
    env.update(extra_env or {})
    os.makedirs(os.path.join(env["RUNNER_TEMP"], "eip-dashboard-issue"), exist_ok=True)
    result = subprocess.run(["bash", "-e", "-c", s["run"]], env=env, capture_output=True, text=True, check=False)
    return result.returncode, result.stdout + result.stderr


def validation_block(run):
    """The not-applicable check of a Check inputs step: from the comment above `allowed=` to the closing `fi`."""
    match = re.search(r"(?ms)^( *)# not-applicable: .*?^\1fi$", run)
    return match.group(0) if match else None


class NotApplicableTests(unittest.TestCase):
    """The dashboard issue scores the file checks with the rules of the weekly repo health report."""

    def check(self, value):
        values = {"inputs.eip-ref": "0" * 40, "inputs.eip-repository": "acme-co/eip", "inputs.not-applicable": value}
        with tempfile.TemporaryDirectory() as tmp:
            return run_step("Check inputs", values, tmp=tmp)

    def test_the_two_workflows_allow_the_same_check_ids_and_check_them_the_same_way(self):
        ours = validation_block(step("Check inputs")["run"])
        theirs = validation_block(step("Check inputs", REPO_HEALTH["jobs"]["health"])["run"])
        self.assertIsNotNone(ours)
        for part in ('allowed="', "seen=", "done"):
            self.assertIn(part, ours, "the whole check is compared, up to the closing fi of the outer if")
        self.assertEqual(ours, theirs, "copy the not-applicable check of eip-repo-health.yml unchanged")
        allowed = re.search(r'allowed="([a-z -]+)"', ours).group(1).split(" ")
        self.assertEqual(tuple(allowed), REPORT.NOT_APPLICABLE_IDS)
        ours_input = on(WORKFLOW)["workflow_call"]["inputs"]["not-applicable"]
        theirs_input = on(REPO_HEALTH)["workflow_call"]["inputs"]["not-applicable"]
        self.assertEqual((ours_input["default"], ours_input["type"]), (theirs_input["default"], theirs_input["type"]))
        self.assertIn(", ".join(REPORT.NOT_APPLICABLE_IDS), ours_input["description"])

    def test_the_input_takes_only_default_none_or_allowed_check_ids(self):
        for value in ("", "default", "none", "license", "license, codeowners", ",".join(REPORT.NOT_APPLICABLE_IDS)):
            code, output = self.check(value)
            self.assertEqual(code, 0, output)
        for value in ("licence", "license,license", "LICENSE", "license;rm -rf /", "license\ncodeowners", "$(id)", "all"):
            code, output = self.check(value)
            self.assertNotEqual(code, 0, repr(value))
            self.assertIn("::error::", output)
            self.assertNotIn("$(id)", output.replace("::error::", ""), "the value is never printed")

    def test_the_build_step_passes_the_private_flag_and_the_setting_through_env(self):
        build = step("Build the issue body")
        self.assertEqual(build["env"]["REPO_PRIVATE"], "${{ github.event.repository.private }}")
        self.assertEqual(build["env"]["NOT_APPLICABLE"], "${{ inputs.not-applicable }}")
        self.assertIn('--private "${private}" --not-applicable "${NOT_APPLICABLE}"', build["run"])
        self.assertIn('> "${out}/repo-health.json"', build["run"])
        # the event payload already gives the default branch, so the flag needs no API call and no permission
        self.assertEqual(step("Read the review records")["env"]["DEFAULT_BRANCH"],
                         "${{ github.event.repository.default_branch }}")

    def score(self, private, setting):
        """Run the build step's default_report.py command (the script up to and including it) on the fixture."""
        run = step("Build the issue body")["run"]
        command = run[:run.index('/repo-health.json"') + len('/repo-health.json"')]
        with tempfile.TemporaryDirectory() as tmp:
            os.makedirs(os.path.join(tmp, "eip"))
            values = {"github.event.repository.private": private, "inputs.not-applicable": setting}
            env = {"PATH": os.environ["PATH"], "HOME": tmp, "RUNNER_TEMP": tmp, "GITHUB_WORKSPACE": str(FIXTURE),
                   "EIP_DIR": str(ROOT)}
            for key, expr in step("Build the issue body")["env"].items():
                inner = re.fullmatch(r"\$\{\{\s*(.+?)\s*\}\}(.*)", str(expr))
                if inner and key in ("REPO_PRIVATE", "NOT_APPLICABLE"):
                    env[key] = values.get(inner.group(1), "")
            os.makedirs(os.path.join(tmp, "eip-dashboard-issue"))
            result = subprocess.run(["bash", "-e", "-c", command], env=env, capture_output=True, text=True, check=False)
            path = Path(tmp, "eip-dashboard-issue", "repo-health.json")
            report = json.loads(path.read_text()) if result.returncode == 0 else None
            return result.returncode, result.stdout + result.stderr, report

    def marked(self, report):
        return sorted(item["id"] for item in report["notApplicable"])

    def test_a_private_repository_leaves_out_license_and_codeowners_by_default(self):
        code, output, report = self.score("true", "default")
        self.assertEqual(code, 0, output)
        self.assertEqual(self.marked(report), ["codeowners", "license"])
        self.assertIs(report["private"], True)
        self.assertEqual(report, REPORT.build(FIXTURE, "default", True), "the same score as the weekly report's rules")

    def test_a_public_repository_counts_every_check(self):
        code, output, report = self.score("false", "")
        self.assertEqual(code, 0, output)
        self.assertEqual(self.marked(report), [])
        self.assertIs(report["private"], False)

    def test_a_missing_private_flag_warns_and_counts_every_check(self):
        code, output, report = self.score("", "default")
        self.assertEqual(code, 0, output)
        self.assertIn("::warning title=Private flag not read::", output)
        self.assertIsNone(report["private"])
        self.assertEqual(self.marked(report), [])

    def test_the_input_replaces_the_private_default(self):
        code, output, report = self.score("true", "none")
        self.assertEqual(code, 0, output)
        self.assertEqual(self.marked(report), [])
        code, output, report = self.score("false", "security, todos")
        self.assertEqual(code, 0, output)
        self.assertEqual(self.marked(report), ["security", "todos"])
        self.assertEqual(report, REPORT.build(FIXTURE, ("security", "todos"), False))

    def test_a_category_with_no_check_that_counts_is_not_scored(self):
        # workflows and pinned are the two CI checks: with both not applicable, the CI category has no score
        code, output, report = self.score("false", "workflows,pinned")
        self.assertEqual(code, 0, output)
        ci = next(c for c in report["categories"] if c["id"] == "ci")
        self.assertIsNone(ci["score"])
        text = "\n".join(DASH.section_repo_health(report, "https://docs/README.md"))
        self.assertIn("CI not scored (no check counts: each was skipped or not applicable)", text)
        self.assertIn("| CI | not scored (no check counts: each was skipped or not applicable) | 0 of 0 |", text)
        self.assertIn("because the workflow's `not-applicable` input lists them: ", text)

    def test_a_bad_value_stops_the_build_too(self):
        # Python checks the setting again (parse_not_applicable), so a value that slips past bash still stops the run
        code, output, report = self.score("true", "licence")
        self.assertEqual(code, 2, output)
        self.assertIsNone(report)
        code, output, report = self.score("yes", "default")
        self.assertNotEqual(code, 0)
        self.assertIn("::error::", output)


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
