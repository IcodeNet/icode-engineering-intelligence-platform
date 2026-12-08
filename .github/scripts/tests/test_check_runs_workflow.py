"""Structure test for eip-check-runs.yml.

The workflow's one job has `checks: write`, enough to create check runs on a commit. So: nothing at the top level, only `checks: write`
and `contents: read` on the job, no other workflow has `checks: write`, no checkout of the pull request, no expression in a `run:` line,
every event value only through `env:`, pinned actions, fork pull requests skipped, and the review workflow gains no scope.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-check-runs.yml"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOB = WORKFLOW["jobs"]["check-runs"]
TEMPLATE_TEXT = (ROOT / "docs/workflow-template.yml").read_text()
PIN = re.compile(r"^[\w.-]+/[\w./-]+@[0-9a-f]{40}$")
EIP_REPO = "IcodeNet/icode-engineering-intelligence-platform"


def on(doc):
    return doc.get("on", doc.get(True))


class CheckRunsWorkflowTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only_so_it_is_opt_in(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])

    def test_inputs_and_secrets(self):
        call = on(WORKFLOW)["workflow_call"]
        self.assertEqual(sorted(call["inputs"]), ["artifact-prefix", "eip-ref", "review-wrote-record"])
        self.assertEqual(call["inputs"]["artifact-prefix"]["default"], "eip")
        self.assertEqual(list(call["secrets"]), ["eip-repo-token"])

    def test_one_job_with_only_checks_write_and_contents_read(self):
        self.assertEqual(WORKFLOW["permissions"], {})
        self.assertEqual(list(WORKFLOW["jobs"]), ["check-runs"])
        self.assertEqual(JOB["permissions"], {"checks": "write", "contents": "read"})

    def test_no_other_workflow_has_checks_write_except_the_self_test_caller_job(self):
        for path in sorted((ROOT / ".github/workflows").glob("*.yml")):
            if path in (PATH, ROOT / ".github/workflows/eip-self-test.yml"):
                continue
            self.assertNotRegex(path.read_text(), r"checks:\s*write", path.name)
        doc = yaml.safe_load((ROOT / ".github/workflows/eip-self-test.yml").read_text())
        self.assertNotIn("checks", doc["permissions"])
        writers = [name for name, job in doc["jobs"].items() if job.get("permissions", {}).get("checks") == "write"]
        self.assertEqual(writers, ["check-runs"])
        self.assertEqual(doc["jobs"]["check-runs"]["uses"], "./.github/workflows/eip-check-runs.yml")

    def test_the_review_workflow_gains_no_scope(self):
        doc = yaml.safe_load((ROOT / ".github/workflows/eip-pr-review.yml").read_text())
        text = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
        self.assertNotIn("check-runs", text)
        for job in doc["jobs"].values():
            self.assertNotIn("checks", job.get("permissions", {}))

    def test_job_skips_forks_and_serves_only_pull_request_and_merge_queue(self):
        cond = " ".join(JOB["if"].split())
        self.assertIn("github.event_name == 'pull_request'", cond)
        self.assertIn("github.event.pull_request.head.repo.full_name == github.repository", cond)
        self.assertIn("github.event_name == 'merge_group'", cond)
        self.assertNotIn("pull_request_target", TEXT)

    def test_every_action_is_pinned_with_a_version_comment(self):
        uses = [s["uses"] for s in JOB["steps"] if "uses" in s]
        self.assertEqual([u.split("@")[0] for u in uses], ["actions/checkout", "actions/download-artifact"])
        for u in uses:
            self.assertRegex(u, PIN, u)
        for line in TEXT.splitlines():
            if re.match(r"^\s*(?:- )?uses:", line):
                self.assertRegex(line, r"@[0-9a-f]{40} # v\d+(\.\d+)*$", line)

    def test_the_only_checkout_is_the_eip_script_at_the_input_ref(self):
        checkouts = [s for s in JOB["steps"] if s.get("uses", "").startswith("actions/checkout@")]
        self.assertEqual(len(checkouts), 1)
        with_ = checkouts[0]["with"]
        self.assertEqual(with_["repository"], EIP_REPO)
        self.assertEqual(with_["ref"], "${{ inputs.eip-ref }}")
        self.assertEqual(with_["sparse-checkout"], ".github/scripts")
        self.assertIs(with_["persist-credentials"], False)

    def test_no_pull_request_code_is_checked_out_fetched_or_run(self):
        for forbidden in ("head.ref", "refs/pull", "github.head_ref", "pull_request.head.ref", "merge_commit_sha"):
            self.assertNotIn(forbidden, TEXT, forbidden)
        for step in JOB["steps"]:
            run = step.get("run", "")
            self.assertNotRegex(run, r"\bgit\s+(fetch|checkout|clone|push|switch)\b", run)

    def test_the_download_reads_only_an_artefact_of_the_current_run(self):
        step = next(s for s in JOB["steps"] if s.get("uses", "").startswith("actions/download-artifact@"))
        self.assertEqual(step["with"], {"name": "${{ inputs.artifact-prefix }}-run-summary", "path": "${{ runner.temp }}/eip-check-runs"})
        self.assertIs(step["continue-on-error"], True)
        for key in ("github-token", "run-id", "repository"):
            self.assertNotIn(key, step["with"])

    def test_run_step_has_no_expression_and_calls_only_the_script(self):
        runs = [s for s in JOB["steps"] if "run" in s]
        self.assertEqual(len(runs), 1)
        self.assertNotIn("${{", runs[0]["run"])
        self.assertEqual(runs[0]["run"], "python3 -I .eip-repo/.github/scripts/eip-check-runs.py")

    def test_event_values_reach_the_script_only_through_env(self):
        step = next(s for s in JOB["steps"] if "run" in s)
        self.assertEqual(step["env"], {
            "GH_TOKEN": "${{ github.token }}", "EIP_REPOSITORY": "${{ github.repository }}", "EIP_EVENT_NAME": "${{ github.event_name }}",
            "EIP_PR_HEAD_REPO": "${{ github.event.pull_request.head.repo.full_name }}",
            "EIP_PR_HEAD_SHA": "${{ github.event.pull_request.head.sha }}",
            "EIP_MERGE_GROUP_HEAD_SHA": "${{ github.event.merge_group.head_sha }}", "EIP_RUN_ID": "${{ github.run_id }}",
            "EIP_SERVER_URL": "${{ github.server_url }}", "EIP_SUMMARY_DIR": "${{ runner.temp }}/eip-check-runs",
            "EIP_REVIEW_WROTE_RECORD": "${{ inputs.review-wrote-record }}"})

    def test_the_head_commit_never_comes_from_the_artefact_step(self):
        self.assertNotIn("steps.", TEXT.replace("# ", ""))
        self.assertNotIn("outputs", JOB)

    def test_no_secret_other_than_the_eip_repo_token(self):
        self.assertEqual(sorted(set(re.findall(r"secrets\.([A-Za-z0-9-]+)", TEXT))), ["eip-repo-token"])
        self.assertNotIn("secrets: inherit", TEXT)


class CallerJobTests(unittest.TestCase):
    """The commented caller job of docs/workflow-template.yml, with its comment markers removed."""

    @classmethod
    def setUpClass(cls):
        start = TEMPLATE_TEXT.index("  # pre-merge-check-runs:")
        block = [line for line in TEMPLATE_TEXT[start:].splitlines()]
        end = next((i for i, l in enumerate(block) if i and l and not l.startswith("  #")), len(block))
        lines = [re.sub(r"^  # ?", "  ", l) if l.startswith("  #") else l for l in block[:end]]
        cls.job = yaml.safe_load("jobs:\n" + "\n".join(lines))["jobs"]["pre-merge-check-runs"]

    def test_permissions_are_the_two_scopes_of_the_called_job(self):
        self.assertEqual(self.job["permissions"], JOB["permissions"])

    def test_it_runs_after_the_review_also_when_it_was_cancelled_but_not_when_it_was_skipped(self):
        self.assertEqual(self.job["needs"], "eip")
        cond = " ".join(self.job["if"].split())
        for part in ("always()", "needs.eip.result != 'skipped'"):
            self.assertIn(part, cond)
        # A cancelled review leaves no record; the job must still run so that earlier results are set to failure.
        self.assertNotIn("cancelled", cond)

    def test_it_calls_the_workflow_with_known_inputs(self):
        self.assertRegex(self.job["uses"], rf"^{EIP_REPO}/\.github/workflows/eip-check-runs\.yml@EIP_REF$")
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        for key in self.job["with"]:
            self.assertIn(key, inputs)
        self.assertEqual(self.job["with"]["eip-ref"], "EIP_REF")
        self.assertEqual(self.job["with"]["artifact-prefix"], "eip")


class ReviewWorkflowOutputLocationTests(unittest.TestCase):
    """Nothing that the pull request's checkout holds can be uploaded as a review artefact or feed a workflow output."""

    REVIEW = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
    DOC = yaml.safe_load(REVIEW)
    STEPS = DOC["jobs"]["review"]["steps"] if "review" in DOC["jobs"] else next(iter(DOC["jobs"].values()))["steps"]

    def step(self, name):
        return next(s for s in self.STEPS if s.get("name") == name)

    def test_the_host_writes_outside_the_checkout(self):
        env = self.step("Run Review Host")["env"]
        self.assertEqual(env["EIP_OUTPUT"], "${{ runner.temp }}/eip-out")
        self.assertNotIn(".eip-out", self.REVIEW.replace("# ", ""))

    def test_the_copy_step_removes_checkout_files_before_copying_from_the_output_folder(self):
        step = self.step("Copy Review Host artefacts to workspace root")
        run = step["run"]
        self.assertLess(run.index('rm -rf -- "${f}"'), run.index("cp --"))
        self.assertEqual(step["env"]["EIP_OUT_DIR"], "${{ runner.temp }}/eip-out")
        for name in ("findings.json", "report.md", "results.sarif", "routing.json", "run-summary.json", "dashboard-record.json"):
            self.assertIn(name, run)

    def test_the_workflow_outputs_never_read_a_file_of_the_checkout(self):
        run = self.step("Expose run summary as workflow outputs")["run"]
        self.assertIn('f="${EIP_OUT_DIR}/run-summary.json"', run)
        self.assertNotIn("|| f=run-summary.json", run)

    def test_the_bootstrap_engine_removes_the_report_files_it_does_not_write(self):
        step = self.step("Remove report files that the bootstrap engine does not write")
        for name in ("routing.json", "run-summary.json", "dashboard-record.json", "results.sarif"):
            self.assertIn(name, step["run"])
        names = [s.get("name") for s in self.STEPS]
        self.assertLess(names.index("Run bootstrap deterministic checks"), names.index(step["name"]))
        self.assertLess(names.index(step["name"]), names.index("Upload findings artifact"))

    def test_every_upload_comes_after_the_copy_step(self):
        names = [s.get("name") for s in self.STEPS]
        copy = names.index("Copy Review Host artefacts to workspace root")
        for index, step in enumerate(self.STEPS):
            if str(step.get("uses", "")).startswith("actions/upload-artifact@") and step["with"]["path"] in (
                    "findings.json", "report.md", "routing.json", "run-summary.json", "dashboard-record.json", "results.sarif"):
                self.assertGreater(index, copy, step["name"])


if __name__ == "__main__":
    unittest.main()
