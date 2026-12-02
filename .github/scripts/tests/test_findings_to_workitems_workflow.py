"""Structure test for eip-findings-to-workitems.yml: an opt-in follow-on workflow that is never in the merge path."""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-findings-to-workitems.yml"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOBS = WORKFLOW["jobs"]
PIN = re.compile(r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
CHECKOUT = "actions/checkout@34e114876b0b11c390a56381ad16ebd13914f8d5"
DOWNLOAD = "actions/download-artifact@d3f86a106a0bac45b974a628896c90dbdf5c8093"


def on():
    return WORKFLOW.get("on", WORKFLOW.get(True))


def steps(job):
    return JOBS[job]["steps"]


def step(job, name):
    return next(s for s in steps(job) if s.get("name") == name)


def script_step(job):
    return next(s for s in steps(job) if "findings-to-" in s.get("run", ""))


class TriggerAndInputTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only(self):
        self.assertEqual(list(on()), ["workflow_call"])

    def test_inputs(self):
        inputs = on()["workflow_call"]["inputs"]
        self.assertEqual(list(inputs), ["eip-ref", "target", "artifact-prefix", "min-severity", "max-issues", "label",
                                        "trusted-author", "dry-run", "azure-devops-org-url", "azure-devops-project", "work-item-type"])
        self.assertTrue(inputs["eip-ref"]["required"])
        self.assertTrue(inputs["target"]["required"])
        for name, default in (("artifact-prefix", "eip"), ("min-severity", "Major"), ("max-issues", 20), ("label", "eip"),
                              ("trusted-author", "github-actions[bot]"), ("dry-run", False), ("work-item-type", "Bug")):
            self.assertEqual(inputs[name]["default"], default, name)
            self.assertFalse(inputs[name]["required"], name)
        self.assertEqual(inputs["dry-run"]["type"], "boolean")

    def test_the_only_secret_is_the_optional_azure_devops_pat(self):
        secrets = on()["workflow_call"]["secrets"]
        self.assertEqual(list(secrets), ["azure-devops-pat"])
        self.assertFalse(secrets["azure-devops-pat"]["required"])

    def test_two_jobs(self):
        self.assertEqual(list(JOBS), ["issues", "boards"])


class PermissionTests(unittest.TestCase):
    def test_exact_permissions(self):
        self.assertEqual(WORKFLOW["permissions"], {"contents": "read"})
        self.assertEqual(JOBS["issues"]["permissions"], {"contents": "read", "issues": "write"})
        self.assertEqual(JOBS["boards"]["permissions"], {"contents": "read"})

    def test_no_actions_scope_and_no_write_scope_beyond_issues(self):
        for needle in ("actions:", "pull-requests:", "security-events:", "checks:", "statuses:", "contents: write", "id-token"):
            self.assertNotIn(needle, TEXT.replace("# ", "#"), needle)


class NeverInTheMergePathTests(unittest.TestCase):
    def test_jobs_continue_on_error_and_are_bounded(self):
        for job in JOBS.values():
            self.assertIs(job["continue-on-error"], True)
            self.assertLessEqual(job["timeout-minutes"], 10)

    def test_no_merge_gate_hooks(self):
        for needle in ("pull_request_target", "workflow_run", "merge_group:", "upload-sarif", "dotnet"):
            self.assertNotIn(needle, "\n".join(l for l in TEXT.splitlines() if not l.lstrip().startswith("#")), needle)

    def test_fork_and_merge_queue_skip(self):
        for name, target in (("issues", "issues"), ("boards", "boards")):
            cond = JOBS[name]["if"]
            self.assertIn(f"inputs.target == '{target}'", cond)
            self.assertIn("github.event_name != 'merge_group'", cond)
            self.assertIn("github.event_name != 'pull_request'", cond)
            self.assertIn("github.event.pull_request.head.repo.full_name == github.repository", cond)

    def test_serialised_per_repository_without_cancelling(self):
        for name in JOBS:
            conc = JOBS[name]["concurrency"]
            self.assertIn("github.repository", conc["group"])
            self.assertIs(conc["cancel-in-progress"], False)
        self.assertNotEqual(JOBS["issues"]["concurrency"]["group"], JOBS["boards"]["concurrency"]["group"])

    def test_a_missing_artefact_is_a_warning_not_a_failure(self):
        for job in JOBS:
            download = step(job, "Download the findings artefact")
            self.assertIs(download["continue-on-error"], True)
            self.assertEqual(download["id"], "download")
            warn = step(job, "Warn that there are no findings to read")
            self.assertIn("steps.download.outcome != 'success'", warn["if"])
            self.assertIn("::warning::", warn["run"])
            for s in steps(job):
                if s.get("name") in ("Checkout the EIP scripts", "Open issues for new findings", "Open work items for new findings"):
                    self.assertIn("steps.download.outcome == 'success'", s["if"], s["name"])


class FailureVisibilityTests(unittest.TestCase):
    def test_the_last_step_warns_when_a_step_failed(self):
        for job in JOBS:
            last = steps(job)[-1]
            self.assertEqual(last["name"], "Warn that the job failed")
            self.assertEqual(last["if"], "${{ failure() }}")
            self.assertIn("::warning::", last["run"])
            self.assertNotIn("env", last)


class StepTests(unittest.TestCase):
    def test_every_action_is_pinned_to_a_full_sha(self):
        uses = [s["uses"] for j in JOBS for s in steps(j) if "uses" in s]
        self.assertEqual(len(uses), 4)
        for u in uses:
            self.assertRegex(u, PIN, u)
            self.assertIn(u.split("@")[0], ("actions/checkout", "actions/download-artifact"))

    def test_pins_have_version_comments_and_reuse_the_existing_pins(self):
        self.assertEqual(len(re.findall(re.escape(CHECKOUT) + r" # v4\.3\.1\n", TEXT)), 2)
        self.assertEqual(len(re.findall(re.escape(DOWNLOAD) + r" # v4\.3\.0\n", TEXT)), 2)
        for other in (ROOT / ".github/workflows/eip-publish-fork-comment.yml", ROOT / ".github/workflows/eip-pr-review.yml"):
            body = other.read_text()
            self.assertTrue(CHECKOUT in body or DOWNLOAD in body)

    def test_download_reads_this_run_only(self):
        for job in JOBS:
            download = step(job, "Download the findings artefact")
            self.assertEqual(download["with"]["name"], "${{ inputs.artifact-prefix }}-findings")
            for key in ("run-id", "github-token", "repository", "pattern"):
                self.assertNotIn(key, download["with"])

    def test_checkout_is_the_eip_repository_sparse_at_the_input_ref_without_credentials(self):
        for job in JOBS:
            checkouts = [s for s in steps(job) if s.get("uses", "").startswith("actions/checkout@")]
            self.assertEqual(len(checkouts), 1)
            w = checkouts[0]["with"]
            self.assertEqual(w["repository"], "IcodeNet/icode-engineering-intelligence-platform")
            self.assertEqual(w["ref"], "${{ inputs.eip-ref }}")
            self.assertIs(w["persist-credentials"], False)
            self.assertEqual(w["sparse-checkout"].split(), ["tools/integrations", ".github/scripts"])
            self.assertEqual(w["path"], ".eip-repo")
            self.assertNotIn("token", w)
            self.assertNotIn("pull_request.head", yaml_dump(w))

    def test_run_steps_have_no_expressions(self):
        runs = [s["run"] for j in JOBS for s in steps(j) if "run" in s]
        self.assertGreaterEqual(len(runs), 6)
        for r in runs:
            self.assertNotIn("${{", r)

    def test_every_input_reaches_a_script_through_env(self):
        names = {"issues": {"EIP_MIN_SEVERITY": "inputs.min-severity", "EIP_MAX_ISSUES": "inputs.max-issues", "EIP_LABEL": "inputs.label",
                            "EIP_TRUSTED_AUTHOR": "inputs.trusted-author", "EIP_DRY_RUN": "inputs.dry-run"},
                 "boards": {"EIP_MIN_SEVERITY": "inputs.min-severity", "EIP_ORG_URL": "inputs.azure-devops-org-url",
                            "EIP_PROJECT": "inputs.azure-devops-project", "EIP_WORK_ITEM_TYPE": "inputs.work-item-type",
                            "EIP_DRY_RUN": "inputs.dry-run"}}
        for job, expected in names.items():
            env = script_step(job)["env"]
            for key, expr in expected.items():
                self.assertEqual(env[key], "${{ " + expr + " }}", key)
        # Outside `with:` and `env:` and `if:` an input expression is used nowhere else.
        for job in JOBS:
            for s in steps(job):
                self.assertNotIn("inputs.", s.get("run", ""))

    def test_scripts_run_from_the_pinned_checkout(self):
        self.assertIn("bash .eip-repo/tools/integrations/findings-to-issues.sh", script_step("issues")["run"])
        self.assertIn("bash .eip-repo/tools/integrations/findings-to-boards.sh", script_step("boards")["run"])

    def test_validation_runs_first_and_checks_the_sha_and_prefix(self):
        for job in JOBS:
            first = steps(job)[0]
            self.assertEqual(first["name"], "Validate the inputs")
            self.assertIn("[0-9a-f]{40}", first["run"])
            self.assertIn("EIP_ARTIFACT_PREFIX", first["run"])


class SecretTests(unittest.TestCase):
    def test_the_pat_is_read_in_exactly_one_place_the_boards_script_step(self):
        self.assertEqual(TEXT.count("secrets.azure-devops-pat"), 1)
        self.assertEqual(len(re.findall(r"\bsecrets\.", TEXT)), 1)
        env = script_step("boards")["env"]
        self.assertEqual(env["AZURE_DEVOPS_EXT_PAT"], "${{ secrets.azure-devops-pat }}")
        others = [s for s in steps("boards") if s is not script_step("boards")]
        for s in others:
            self.assertNotIn("AZURE_DEVOPS", yaml_dump(s))

    def test_the_issues_job_has_no_secret_and_no_azure_reference(self):
        text = yaml_dump(JOBS["issues"])
        self.assertNotIn("secrets", text)
        self.assertNotIn("AZURE_DEVOPS", text)
        self.assertNotIn("az ", text)

    def test_the_token_of_the_issues_script_is_the_workflow_token(self):
        self.assertEqual(script_step("issues")["env"]["GH_TOKEN"], "${{ github.token }}")
        self.assertNotIn("GH_TOKEN", script_step("boards")["env"])

    def test_the_extension_step_has_no_credential_and_skips_a_dry_run(self):
        ext = step("boards", "Add the Azure DevOps extension")
        self.assertNotIn("env", ext)
        self.assertIn("!inputs.dry-run", ext["if"])

    def test_a_missing_pat_fails_the_step_unless_dry_run(self):
        run = script_step("boards")["run"]
        self.assertIn('-z "${AZURE_DEVOPS_EXT_PAT}"', run)
        self.assertIn('"${EIP_DRY_RUN}" != "true"', run)


class ScriptContractTests(unittest.TestCase):
    """The options the workflow passes exist in the scripts."""

    def test_options_exist(self):
        issues = (ROOT / "tools/integrations/findings-to-issues.sh").read_text()
        boards = (ROOT / ".github/scripts/create-ado-work-items.sh").read_text()
        for opt in ("--repo", "--findings", "--min-severity", "--max-issues", "--label", "--trusted-author", "--pr-url", "--dry-run"):
            self.assertIn(opt, issues)
            self.assertIn(opt, script_step("issues")["run"] + "--repo")
        for opt in ("--findings", "--min-severity", "--type", "--org-url", "--project", "--pr-url", "--dry-run"):
            self.assertIn(opt, boards)
            self.assertIn(opt, script_step("boards")["run"])

    def test_artefact_name_matches_the_review_workflow(self):
        review = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
        self.assertIn("name: ${{ inputs.artifact-prefix }}-findings", review)


class DocExampleTests(unittest.TestCase):
    """The caller example of docs/integrations.md parses and uses declared inputs."""

    @classmethod
    def setUpClass(cls):
        page = (ROOT / "docs/integrations.md").read_text()
        blocks = re.findall(r"```yaml\n(.*?)```", page, re.S)
        cls.examples = [yaml.safe_load(b) for b in blocks if "eip-findings-to-workitems.yml" in b]

    def test_examples_exist_and_use_declared_inputs_and_secrets(self):
        self.assertGreaterEqual(len(self.examples), 2)
        self.assertIn("@<sha> # v<version>", (ROOT / "docs/integrations.md").read_text())
        declared, secrets = on()["workflow_call"]["inputs"], on()["workflow_call"]["secrets"]
        calls = []
        for ex in self.examples:
            for job in (ex.get("jobs") or ex).values():
                if "eip-findings-to-workitems.yml" in job.get("uses", ""):
                    calls.append(job)
        self.assertEqual({j["with"]["target"] for j in calls}, {"issues", "boards"})
        for job in calls:
            self.assertEqual(job["needs"], "eip")
            self.assertIn("!cancelled()", job["if"])
            self.assertEqual(job["permissions"], {"contents": "read", "issues": "write"})
            self.assertEqual(job["uses"].split("@")[1].split()[0], job["with"]["eip-ref"])
            for key in job["with"]:
                self.assertIn(key, declared)
            for key in job.get("secrets", {}):
                self.assertIn(key, secrets)

    def test_the_example_passes_the_pat_only_for_boards(self):
        for ex in self.examples:
            for job in (ex.get("jobs") or ex).values():
                if job.get("with", {}).get("target") == "issues":
                    self.assertNotIn("secrets", job)


def yaml_dump(obj):
    return yaml.safe_dump(obj)


if __name__ == "__main__":
    unittest.main()
