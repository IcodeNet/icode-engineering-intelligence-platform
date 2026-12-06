"""Structure test for eip-fix-command.yml and its caller template: the trust boundary of the AI fix command.

The workflow runs on `issue_comment` in the base repository with its token. It must keep the AI keys in the one step that
runs the prebuilt Review Host, never give a job contents: write, never build or run the pull request, pass the comment and
every other value to scripts through env only, keep one run at a time per pull request without cancelling, and pin every
action to a full commit SHA.
"""
import re
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-fix-command.yml"
TEMPLATE_PATH = ROOT / "docs/fix-command-template.yml"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOBS = WORKFLOW["jobs"]
TEMPLATE = yaml.safe_load(TEMPLATE_PATH.read_text())
EIP_REPO = "IcodeNet/icode-engineering-intelligence-platform"
AI_SECRETS = ["ai-api-key", "anthropic-api-key", "azure-ai-deployment", "azure-ai-endpoint", "azure-ai-key", "openai-api-key"]


def on(doc):
    return doc.get("on", doc.get(True))


def all_steps():
    return [step for job in JOBS.values() for step in job["steps"]]


def step(job, step_id):
    return next(s for s in JOBS[job]["steps"] if s.get("id") == step_id)


class FixCommandWorkflowTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only_so_it_is_opt_in(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])

    def test_inputs_and_secrets(self):
        call = on(WORKFLOW)["workflow_call"]
        self.assertEqual(sorted(call["inputs"]), ["artifact-prefix", "eip-ref", "eip-version", "org-policy-path", "org-policy-ref",
                                                "org-policy-repo", "policy-path", "review-workflow"])
        self.assertEqual(sorted(call["secrets"]), sorted(AI_SECRETS + ["eip-repo-token", "org-policy-token"]))
        self.assertTrue(call["inputs"]["eip-version"]["required"])

    def test_top_level_permissions_are_empty_and_no_job_writes_contents(self):
        self.assertEqual(WORKFLOW["permissions"], {})
        self.assertEqual(list(JOBS), ["check", "propose", "reply"])
        self.assertEqual(JOBS["check"]["permissions"], {"actions": "read", "contents": "read", "pull-requests": "read"})
        self.assertEqual(JOBS["propose"]["permissions"], {"contents": "read", "actions": "read", "pull-requests": "read"})
        self.assertEqual(JOBS["reply"]["permissions"], {"actions": "read", "pull-requests": "write"})
        self.assertNotIn("contents: write", TEXT)

    def test_one_propose_job_per_pull_request_without_cancelling(self):
        # The group is on propose, after the permission check, so an outsider's comment never displaces a maintainer's waiting run.
        self.assertNotIn("concurrency", WORKFLOW)
        self.assertEqual(JOBS["propose"]["concurrency"], {"group": "eip-fix-command-propose-${{ github.event.issue.number }}", "cancel-in-progress": False})
        self.assertNotIn("concurrency", JOBS["check"])
        self.assertNotIn("concurrency", JOBS["reply"])
        # The caller's group is keyed on the comment, so it never shares the called workflow's group.
        self.assertIn("github.event.comment.id", TEMPLATE["concurrency"]["group"])

    def test_check_runs_only_for_new_fix_comments_from_users(self):
        cond = JOBS["check"]["if"]
        for part in ("github.event_name == 'issue_comment'", "github.event.action == 'created'", "github.event.issue.pull_request",
                     "github.event.comment.user.type == 'User'", "!endsWith(github.event.comment.user.login, '[bot]')",
                     "startsWith(github.event.comment.body, '/eip fix')"):
            self.assertIn(part, cond)

    def test_job_order_and_conditions(self):
        self.assertEqual(JOBS["propose"]["needs"], "check")
        self.assertEqual(JOBS["propose"]["if"], "${{ needs.check.outputs.outcome == 'accepted' }}")
        self.assertEqual(JOBS["reply"]["needs"], ["check", "propose"])
        self.assertEqual(JOBS["reply"]["if"], "${{ always() && (needs.check.outputs.outcome == 'accepted' || needs.check.outputs.outcome == 'rejected') }}")

    def test_ai_secrets_reach_only_the_review_host_step(self):
        host = step("propose", "propose")
        for s in all_steps():
            refs = set(re.findall(r"secrets\.([A-Za-z0-9_-]+)", str(s)))
            if s is host:
                self.assertEqual(sorted(refs), AI_SECRETS)
            elif s.get("name") == "Checkout organisation policy":
                self.assertEqual(refs, {"org-policy-token"})
            else:
                self.assertLessEqual(refs, {"eip-repo-token"}, s.get("name"))
        self.assertNotIn("GH_TOKEN", host["env"])
        self.assertNotIn("github.token", str(host))

    def test_the_review_host_is_the_verified_prebuilt_binary(self):
        names = [s.get("name") for s in JOBS["propose"]["steps"]]
        fetch = next(s for s in JOBS["propose"]["steps"] if "fetch-review-host.sh" in s.get("run", ""))
        self.assertEqual(fetch["env"]["EIP_VERIFY_ATTESTATION"], "true")
        self.assertEqual(fetch["env"]["EIP_LOCAL_ASSET_DIR"], "")
        self.assertEqual(fetch["env"]["EIP_EXPECTED_COMMIT"], "${{ steps.tagcheck.outputs.tag-sha }}")
        self.assertEqual(step("propose", "propose")["env"]["EIP_HOST_BIN"], "${{ runner.temp }}/eip-host/ReviewHost")
        self.assertNotIn("dotnet", TEXT)
        self.assertNotIn("setup-dotnet", TEXT)
        # The pull request is checked out after the binary, the findings and the policy are in place.
        head = names.index("Checkout the pull request head as data")
        self.assertLess(names.index("Download and verify the prebuilt Review Host"), head)
        self.assertLess(names.index("Fetch the findings and the base policy"), head)
        self.assertLess(names.index("Copy organisation policy outside the checkout"), head)

    def test_secret_redaction_keeps_eip_base_policy(self):
        # EIP's base policy holds the built-in secret patterns; prepare copies it outside the checkout and refuses without it.
        checkout = JOBS["propose"]["steps"][0]
        self.assertIn("review-host/policy", checkout["with"]["sparse-checkout"])
        self.assertEqual(step("propose", "prepare")["env"]["EIP_RELEASE_BASE_POLICY"],
                         "${{ github.workspace }}/.eip-repo/review-host/policy/policy.yml")
        self.assertEqual(step("propose", "prepare")["env"]["EIP_POLICY_SHA"], "${{ needs.check.outputs.policy-sha }}")

    def test_a_repeat_is_refused_inside_the_concurrency_group_before_the_model_is_called(self):
        # prepare runs in the propose job (under its concurrency group) and reads the replies and the other runs' claims;
        # the claim is uploaded before the pull request is checked out and before the Review Host step that calls the model.
        steps = JOBS["propose"]["steps"]
        names = [s.get("name") for s in steps]
        prepare = step("propose", "prepare")["env"]
        self.assertEqual(prepare["EIP_SELECTION_KEY"], "${{ needs.check.outputs.selection-key }}")
        self.assertEqual(prepare["EIP_PR_NUMBER"], "${{ needs.check.outputs.pr }}")
        self.assertEqual(prepare["EIP_RUN_ID"], "${{ github.run_id }}")
        self.assertEqual(prepare["GH_TOKEN"], "${{ github.token }}")
        claim = steps[names.index("Claim the head commit and finding set")]
        self.assertEqual(claim["if"], "${{ steps.prepare.outputs.outcome == 'ready' }}")
        self.assertEqual(claim["with"]["name"], "${{ steps.prepare.outputs.claim-name }}")
        self.assertEqual(claim["with"]["path"], "${{ runner.temp }}/eip-fix/claim.txt")
        self.assertEqual(claim["with"]["retention-days"], 1)
        # A re-run of a failed propose job is a new attempt of the same run: it replaces its own claim, which prepare ignores.
        self.assertIs(claim["with"]["overwrite"], True)
        self.assertLess(names.index("Fetch the findings and the base policy"), names.index("Claim the head commit and finding set"))
        self.assertLess(names.index("Claim the head commit and finding set"), names.index("Propose fixes with the Review Host"))
        self.assertNotIn("EIP_EIP_POLICY_SOURCE", TEXT)

    def test_the_organisation_policy_layer_reaches_the_review_host(self):
        env = step("propose", "propose")["env"]
        self.assertEqual(env["EIP_ORG_POLICY_PATH"], "${{ steps.orgpolicy.outputs.path }}")
        self.assertEqual(env["EIP_ORG_POLICY_SOURCE"], "${{ steps.orgpolicy.outputs.source }}")
        finish = step("propose", "orgpolicy")
        self.assertEqual(finish["env"]["EIP_ORG_ADVISORY"], "false")
        self.assertEqual(finish["env"]["EIP_ORG_DEST_DIR"], "${{ runner.temp }}/eip-org-policy")
        self.assertEqual(finish["run"], "bash .eip-repo/.github/scripts/prepare-org-policy.sh finish")
        self.assertEqual(step("propose", "orgvalidate")["env"]["EIP_ORG_REF"], "${{ inputs.org-policy-ref }}")

    def test_every_job_checks_that_eip_ref_is_the_release_tag_before_running_scripts(self):
        for name, job in JOBS.items():
            names = [s.get("name") for s in job["steps"]]
            tag = names.index("Check eip-ref matches eip-version")
            self.assertEqual(names[tag - 1], "Checkout the EIP scripts", name)
            first_script = next(i for i, s in enumerate(job["steps"]) if ".eip-repo/.github/scripts/" in s.get("run", ""))
            self.assertLess(tag, first_script, name)

    def test_the_pull_request_is_checked_out_once_as_data_in_its_own_folder(self):
        heads = [s for s in all_steps() if s.get("uses", "").startswith("actions/checkout@") and "repository" not in s["with"]]
        self.assertEqual(len(heads), 1)
        self.assertEqual(heads[0]["with"], {"ref": "${{ needs.check.outputs.head-sha }}", "path": "head", "persist-credentials": False})
        self.assertIn(heads[0], JOBS["propose"]["steps"])
        propose = step("propose", "propose")["env"]
        self.assertEqual(propose["EIP_CHECKOUT"], "${{ github.workspace }}/head")
        self.assertTrue(propose["EIP_FIX_DIR"].startswith("${{ runner.temp }}/"))
        self.assertTrue(propose["EIP_FIX_OUTPUT"].startswith("${{ runner.temp }}/"))
        self.assertEqual(step("propose", "prepare")["env"]["EIP_FIX_DIR"], propose["EIP_FIX_DIR"])

    def test_other_checkouts_are_the_eip_scripts_at_the_input_ref(self):
        for s in all_steps():
            if s.get("uses", "").startswith("actions/checkout@") and s.get("name") == "Checkout the EIP scripts":
                self.assertEqual(s["with"]["repository"], EIP_REPO)
                self.assertEqual(s["with"]["ref"], "${{ inputs.eip-ref }}")
                self.assertIs(s["with"]["persist-credentials"], False)
                self.assertIn(".github/scripts", s["with"]["sparse-checkout"])

    def test_nothing_of_the_pull_request_runs(self):
        for s in all_steps():
            run = s.get("run", "")
            self.assertNotRegex(run, r"(^|\s)(\./)?head/", run)
            self.assertNotRegex(run, r"\b(npm|yarn|pnpm|make|dotnet|pip|mvn|gradle)\b", run)
            self.assertNotRegex(run, r"\bgit\s+(checkout|clone|push|switch|apply|am)\b", run)

    def test_run_steps_have_no_expressions_and_values_reach_scripts_through_env(self):
        runs = [s for s in all_steps() if "run" in s]
        for s in runs:
            self.assertNotIn("${{", s["run"], s.get("name"))
        scripts = [s["run"] for s in runs if "eip-fix-command.py" in s["run"]]
        self.assertEqual(scripts, [f"python3 -I .eip-repo/.github/scripts/eip-fix-command.py {m}" for m in ("check", "prepare", "propose", "reply")])
        check = step("check", "check")["env"]
        self.assertEqual(check["EIP_COMMENT_BODY"], "${{ github.event.comment.body }}")
        self.assertEqual(check["EIP_REVIEW_WORKFLOW"], "${{ inputs.review-workflow }}")
        self.assertEqual(step("propose", "prepare")["env"]["EIP_POLICY_REPO_PATH"], "${{ inputs.policy-path }}")

    def test_comment_body_appears_only_in_env_and_the_job_condition(self):
        lines = [line.strip() for line in TEXT.splitlines() if "github.event.comment.body" in line]
        self.assertEqual(lines, ["&& startsWith(github.event.comment.body, '/eip fix') }}", "EIP_COMMENT_BODY: ${{ github.event.comment.body }}"])

    def test_proposals_artefact_id_and_checksum_are_job_outputs_and_reach_the_reply(self):
        outputs = JOBS["propose"]["outputs"]
        self.assertEqual(outputs["proposals-artifact-id"], "${{ steps.upload.outputs.artifact-id }}")
        self.assertEqual(outputs["proposals-sha256"], "${{ steps.propose.outputs.proposals-sha256 }}")
        upload = step("propose", "upload")
        self.assertEqual(upload["with"]["name"], "${{ inputs.artifact-prefix }}-fix-proposals")
        env = JOBS["reply"]["steps"][-1]["env"]
        self.assertEqual(env["EIP_PROPOSALS_ARTIFACT_ID"], "${{ needs.propose.outputs.proposals-artifact-id }}")
        self.assertEqual(env["EIP_PROPOSALS_SHA256"], "${{ needs.propose.outputs.proposals-sha256 }}")
        self.assertEqual(env["EIP_PROPOSE_RESULT"], "${{ needs.propose.result }}")
        self.assertEqual(env["EIP_RUN_ID"], "${{ github.run_id }}")
        self.assertEqual(env["EIP_HEAD_SHA"], "${{ needs.check.outputs.head-sha }}")
        self.assertEqual(env["EIP_FINDINGS_SHA256"], "${{ needs.check.outputs.findings-sha256 }}")
        self.assertIn("schemas", JOBS["reply"]["steps"][0]["with"]["sparse-checkout"])

    def test_every_action_is_pinned_with_a_version_comment(self):
        for line in TEXT.splitlines():
            if re.match(r"^\s*(?:- )?uses:", line):
                self.assertRegex(line, r"@[0-9a-f]{40} # v\d+(\.\d+)*$", line)


class FixCommandTemplateTests(unittest.TestCase):
    def test_template_calls_the_workflow_on_new_comments_with_read_scopes_and_no_contents_write(self):
        self.assertEqual(on(TEMPLATE), {"issue_comment": {"types": ["created"]}})
        self.assertEqual(TEMPLATE["permissions"], {"actions": "read", "contents": "read", "pull-requests": "write"})
        job = TEMPLATE["jobs"]["fix-command"]
        self.assertRegex(job["uses"], r"^IcodeNet/icode-engineering-intelligence-platform/\.github/workflows/eip-fix-command\.yml@[0-9a-f]{40}$")
        self.assertIn("startsWith(github.event.comment.body, '/eip fix')", job["if"])

    def test_template_passes_only_known_inputs_and_secrets(self):
        call = on(WORKFLOW)["workflow_call"]
        job = TEMPLATE["jobs"]["fix-command"]
        self.assertLessEqual(set(job["with"]), set(call["inputs"]))
        self.assertLessEqual(set(job.get("secrets", {})), set(call["secrets"]))
        self.assertEqual(job["with"]["review-workflow"], call["inputs"]["review-workflow"]["default"])


if __name__ == "__main__":
    unittest.main()
