"""Structure test for eip-repo-health.yml, its caller template and its self-test.

The reusable workflow is informational only: it is called, never triggered by a pull request, holds two scopes, keeps
EIP outside the caller's checkout, passes every value through env and publishes through publish-repo-health.sh.
"""
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
PATH = ROOT / ".github/workflows/eip-repo-health.yml"
TEXT = PATH.read_text()
WORKFLOW = yaml.safe_load(TEXT)
JOB = WORKFLOW["jobs"]["health"]
STEPS = JOB["steps"]
FLOW = WORKFLOW["jobs"]["flow"]
FLOW_STEPS = FLOW["steps"]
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


def run_step(name, values, extra_env=None, tmp=None):
    """Run a step's run script in bash, with each `${{ ... }}` of its env replaced from `values`.

    Returns (exit code, combined output, the GITHUB_ENV text, the GITHUB_OUTPUT text).
    """
    s = step(name)
    env = {"PATH": os.environ["PATH"], "HOME": tmp, "RUNNER_TEMP": os.path.join(tmp, "temp"),
           "GITHUB_WORKSPACE": os.path.join(tmp, "ws"), "GITHUB_ENV": os.path.join(tmp, "env"),
           "GITHUB_OUTPUT": os.path.join(tmp, "out"), "GITHUB_STEP_SUMMARY": os.path.join(tmp, "summary")}
    for key, expr in (s.get("env") or {}).items():
        inner = re.fullmatch(r"\$\{\{\s*(.+?)\s*\}\}(.*)", str(expr))
        if inner:
            env[key] = values.get(inner.group(1), "") + inner.group(2)
        else:
            env[key] = str(expr)
    env.update(extra_env or {})
    os.makedirs(env["RUNNER_TEMP"], exist_ok=True)
    os.makedirs(env["GITHUB_WORKSPACE"], exist_ok=True)
    result = subprocess.run(["bash", "-e", "-c", s["run"]], env=env, capture_output=True, text=True, check=False)
    read = lambda key: Path(env[key]).read_text() if os.path.exists(env[key]) else ""
    return result.returncode, result.stdout + result.stderr, read("GITHUB_ENV"), read("GITHUB_OUTPUT")


def uses_lines(text):
    return [line.strip() for line in text.splitlines() if re.match(r"^\s*(-\s+)?uses:", line)]


class TriggerAndInputTests(unittest.TestCase):
    def test_trigger_is_workflow_call_only(self):
        self.assertEqual(list(on(WORKFLOW)), ["workflow_call"])
        self.assertNotIn("if", FLOW)  # nothing in the jobs depends on a pull request
        self.assertEqual(JOB["if"], "${{ !cancelled() }}")  # the report is built even when the flow job failed
        self.assertEqual(JOB["needs"], "flow")

    def test_inputs_and_defaults(self):
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        self.assertEqual(list(inputs), ["eip-ref", "eip-repository", "issue-label", "report-command", "details-dir",
                                        "close-previous", "stuck-after-days", "review-verdict-pattern", "exclude-author-reviews",
                                        "review-artifact-prefix", "not-applicable", "dry-run"])
        self.assertTrue(inputs["eip-ref"]["required"])
        for name, default in (("eip-repository", "IcodeNet/icode-engineering-intelligence-platform"), ("issue-label", "repo-health"),
                              ("report-command", ""), ("details-dir", ""), ("close-previous", True), ("dry-run", False),
                              ("stuck-after-days", 5), ("review-verdict-pattern", ""), ("exclude-author-reviews", False),
                              ("review-artifact-prefix", "eip"), ("not-applicable", "default")):
            self.assertFalse(inputs[name]["required"], name)
            self.assertEqual(inputs[name]["default"], default, name)
        self.assertEqual(inputs["close-previous"]["type"], "boolean")
        self.assertEqual(inputs["dry-run"]["type"], "boolean")

    def test_outputs(self):
        self.assertEqual(list(on(WORKFLOW)["workflow_call"]["outputs"]), ["title", "issue-url"])


class PermissionAndCheckoutTests(unittest.TestCase):
    def test_workflow_grants_nothing_and_each_job_only_its_scopes(self):
        self.assertEqual(WORKFLOW["permissions"], {})
        self.assertEqual(JOB["permissions"], {"contents": "read", "issues": "write"})
        # The job that reads pull requests, runs and artefacts reads only; the job that can write issues makes one API call
        # before publishing (the list of earlier report issues), in a step that only saves the reply.
        self.assertEqual(FLOW["permissions"], {"contents": "read", "pull-requests": "read", "actions": "read"})

    def test_the_flow_job_hands_a_snapshot_over_and_never_holds_issue_write(self):
        collect = next(s for s in FLOW_STEPS if s.get("name") == "Collect the delivery flow snapshot")
        self.assertEqual(collect["env"]["GH_TOKEN"], "${{ github.token }}")
        self.assertEqual(collect["env"]["REVIEW_VERDICT_PATTERN"], "${{ inputs.review-verdict-pattern }}")
        self.assertIn('--review-verdict-pattern "${REVIEW_VERDICT_PATTERN}"', collect["run"])
        self.assertEqual(collect["env"]["REVIEW_ARTIFACT_PREFIX"], "${{ inputs.review-artifact-prefix }}")
        self.assertIn('--review-artifact-prefix "${REVIEW_ARTIFACT_PREFIX}"', collect["run"])
        self.assertIn('echo "sha256=$(sha256sum', collect["run"])
        self.assertEqual(FLOW["outputs"], {"snapshot-artifact-id": "${{ steps.upload.outputs.artifact-id }}",
                                           "snapshot-sha256": "${{ steps.collect.outputs.sha256 }}",
                                           "snapshot-size": "${{ steps.collect.outputs.size }}"})
        self.assertIn('delivery_flow.py" collect --repository "${EIP_REPO}"', collect["run"])
        self.assertIn('out="${RUNNER_TEMP}/eip-repo-health-flow/snapshot.json"', collect["run"])
        self.assertIn("eip_gh_host_setup", collect["run"])
        upload = next(s for s in FLOW_STEPS if s.get("name") == "Upload the snapshot for the report job")
        self.assertEqual(upload["with"]["name"], "repo-health-flow-snapshot")
        self.assertFalse(any(str(s.get("uses", "")).startswith("actions/checkout@") and "path" not in s.get("with", {}) for s in FLOW_STEPS),
                         "the flow job does not check out the caller repository")
        download = step("Download the delivery flow snapshot")
        self.assertIs(download["continue-on-error"], True)
        self.assertNotIn("name", download["with"], "the snapshot is bound by artefact id, not by name")
        self.assertEqual(download["with"]["artifact-ids"], "${{ needs.flow.outputs.snapshot-artifact-id }}")
        check = step("Check the snapshot's size and SHA-256")
        self.assertEqual(check["env"]["SNAPSHOT_SHA256"], "${{ needs.flow.outputs.snapshot-sha256 }}")
        self.assertIn("delivery_flow.py\" verify", check["run"])
        names = [s.get("name") for s in STEPS]
        self.assertLess(names.index("Check the snapshot's size and SHA-256"), names.index("Generate report (built-in generator)"))

    def test_the_generator_gets_the_snapshot_settings_and_writes_the_week_json(self):
        generate = step("Generate report (built-in generator)")
        for flag in ("--flow-snapshot", "--week-json", "--stuck-after-days", "--docs-url", '--not-applicable "${NOT_APPLICABLE}"'):
            self.assertIn(flag, generate["run"])
        self.assertNotIn("REVIEW_VERDICT_PATTERN", generate["env"], "the pattern is applied when the data is read")
        upload = step("Upload the week's numbers")
        self.assertEqual(upload["with"]["name"], "repo-health-week")
        self.assertNotIn("retention-days", upload["with"])

    def test_the_earlier_reports_are_saved_by_a_step_of_their_own_and_parsed_without_a_token(self):
        save = step("Save the earlier weekly reports")
        generate = step("Generate report (built-in generator)")
        self.assertEqual(save["if"], "${{ inputs.report-command == '' }}")
        self.assertEqual(save["env"]["GH_TOKEN"], "${{ github.token }}")
        self.assertEqual(save["env"]["ISSUE_LABEL"], "${{ inputs.issue-label }}")
        self.assertIn('delivery_flow.py" history --repository "${EIP_REPO}"', save["run"])
        self.assertIn('--out "${RUNNER_TEMP}/eip-repo-health-history/issues.json"', save["run"])
        self.assertIn("eip_gh_host_setup", save["run"])
        self.assertNotIn("continue-on-error", save, "the command always exits 0 and writes an error file instead")
        self.assertNotIn("default_report.py", save["run"])
        names = [s.get("name") for s in STEPS]
        self.assertLess(names.index("Checkout repository"), names.index("Save the earlier weekly reports"))
        self.assertEqual(names.index("Save the earlier weekly reports") + 1, names.index("Generate report (built-in generator)"))
        self.assertIn('--history "${RUNNER_TEMP}/eip-repo-health-history/issues.json" --issue-label "${ISSUE_LABEL}"', generate["run"])
        self.assertEqual(generate["env"]["ISSUE_LABEL"], "${{ inputs.issue-label }}")
        self.assertNotIn("GH_TOKEN", generate["env"])

    def test_the_history_step_saves_the_reply_or_an_error_and_exits_0(self):
        for body, code, expect in (("[]", 0, b"[]\n"), ("HTTP 403: Resource not accessible", 1, b'"error"')):
            with self.subTest(code=code), tempfile.TemporaryDirectory() as tmp:
                bin_dir = os.path.join(tmp, "bin")
                os.makedirs(bin_dir)
                stream = ">&2" if code else ""
                Path(bin_dir, "gh").write_text("#!/usr/bin/env bash\necho \"$@\" >> \"$(dirname \"$0\")/calls\"\n"
                                               "echo '{}' {}\nexit {}\n".format(body, stream, code))
                os.chmod(os.path.join(bin_dir, "gh"), 0o755)
                values = {"runner.temp": os.path.join(tmp, "temp"), "github.token": "dummy",
                          "github.repository": "acme-co/acme-orders-web", "inputs.issue-label": "repo-health"}
                result, output, _, _ = run_step("Save the earlier weekly reports", values,
                                                {"PATH": f"{bin_dir}:{os.environ['PATH']}", "EIP_DIR": str(ROOT)}, tmp)
                self.assertEqual(result, 0, output)
                saved = Path(tmp, "temp", "eip-repo-health-history", "issues.json").read_bytes()
                self.assertIn(expect, saved)
                calls = Path(bin_dir, "calls").read_text().splitlines()
                self.assertEqual(len(calls), 1)
                self.assertIn("repos/acme-co/acme-orders-web/issues?labels=repo-health&state=all", calls[0])

    def test_every_action_is_pinned_with_a_version_comment(self):  # both jobs
        lines = uses_lines(TEXT)
        self.assertTrue(lines)
        for line in lines:
            ref = re.match(r"^(?:-\s+)?uses:\s*(\S+)", line).group(1)
            self.assertRegex(ref, PINNED, line)
            self.assertRegex(line, r"#\s*v\d+\.\d+\.\d+$", line)

    def test_checkouts_keep_no_credential(self):
        checkouts = [s for s in STEPS + FLOW_STEPS if str(s.get("uses", "")).startswith("actions/checkout@")]
        self.assertEqual(len(checkouts), 3)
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


class GenerateStepTests(unittest.TestCase):
    def generate(self, exclude="false", snapshot=True):
        with tempfile.TemporaryDirectory() as tmp:
            temp = os.path.join(tmp, "temp")
            os.makedirs(os.path.join(temp, "eip-repo-health"))
            os.makedirs(os.path.join(temp, "eip-repo-health-flow"))
            if snapshot:
                Path(temp, "eip-repo-health-flow", "snapshot.json").write_text('{"schema": "eip-repo-health-snapshot", "version": 2, '
                                                                              '"error": "HTTP 403", "pulls": []}')
            values = {"runner.temp": temp, "inputs.stuck-after-days": "7",
                      "inputs.exclude-author-reviews": exclude, "github.server_url": "https://github.com",
                      "inputs.eip-repository": "acme-co/eip-mirror", "inputs.eip-ref": "0" * 40}
            extra = {"EIP_DIR": str(ROOT), "REPO_HEALTH_DETAILS_DIR": os.path.join(temp, "eip-repo-health", "details")}
            os.makedirs(os.path.join(tmp, "ws"))
            Path(tmp, "ws", "README.md").write_text("# acme\n")
            code, output, _, _ = run_step("Generate report (built-in generator)", values, extra, tmp)
            report = Path(temp, "eip-repo-health", "report.md").read_text()
            week = Path(temp, "eip-repo-health", "repo-health-week.json")
            return code, output, report, week.read_text() if week.exists() else ""

    def test_the_built_in_generator_writes_the_report_and_the_week_json(self):
        for exclude in ("false", "true"):
            code, output, report, week = self.generate(exclude)
            self.assertEqual(code, 0, output)
            self.assertRegex(report.split("\n")[0], r"^# Repo health: ws \(delivery n/a, hygiene \d+/100\)$")
            self.assertIn("the GitHub API could not be read: HTTP 403", report)
            self.assertIn('"stuckAfterDays": 7', week)
            self.assertIn('"excludeAuthorReviews": {}'.format(exclude), week)
            self.assertIn("/reporting/repo-health/README.md#how-the-scores-are-worked-out", report)  # --docs-url

    def test_a_missing_snapshot_still_builds_the_report(self):
        code, output, report, week = self.generate(snapshot=False)
        self.assertEqual(code, 0, output)
        self.assertIn("the delivery data was not collected", report)


class CollectStepTests(unittest.TestCase):
    def test_the_collect_step_writes_the_snapshot_and_its_checksum_and_size(self):
        import hashlib
        with tempfile.TemporaryDirectory() as tmp:
            bin_dir = os.path.join(tmp, "bin")
            os.makedirs(bin_dir)
            Path(bin_dir, "gh").write_text("#!/usr/bin/env bash\necho 'HTTP 403: Resource not accessible' >&2\nexit 1\n")
            os.chmod(os.path.join(bin_dir, "gh"), 0o755)
            values = {"runner.temp": os.path.join(tmp, "temp"), "github.token": "dummy", "github.repository": "acme-co/acme-orders-web",
                      "inputs.review-verdict-pattern": ""}
            flow_steps = {s["name"]: s for s in FLOW_STEPS}
            env = {"PATH": f"{bin_dir}:{os.environ['PATH']}", "EIP_DIR": str(ROOT)}
            global STEPS
            saved, STEPS = STEPS, FLOW_STEPS
            try:
                code, output, _, outputs = run_step("Collect the delivery flow snapshot", values, env, tmp)
            finally:
                STEPS = saved
            self.assertEqual(code, 0, output)
            data = Path(tmp, "temp", "eip-repo-health-flow", "snapshot.json").read_bytes()
            self.assertIn(b"HTTP 403", data)
            self.assertIn("sha256=" + hashlib.sha256(data).hexdigest(), outputs)
            self.assertIn("size={}".format(len(data)), outputs)
            self.assertIn("Collect the delivery flow snapshot", flow_steps)


class VerifyStepTests(unittest.TestCase):
    def verify(self, layout, sha=None, size=None, content=b'{"schema": "eip-repo-health-snapshot", "version": 2, "pulls": []}\n'):
        import hashlib
        with tempfile.TemporaryDirectory() as tmp:
            temp = os.path.join(tmp, "temp")
            folder = os.path.join(temp, "eip-repo-health-flow-download", *([layout] if layout else []))
            os.makedirs(folder)
            if layout is not None:
                Path(folder, "snapshot.json").write_bytes(content)
            values = {"runner.temp": temp,
                      "needs.flow.outputs.snapshot-sha256": hashlib.sha256(content).hexdigest() if sha is None else sha,
                      "needs.flow.outputs.snapshot-size": str(len(content)) if size is None else size}
            code, output, _, _ = run_step("Check the snapshot's size and SHA-256", values, {"EIP_DIR": str(ROOT)}, tmp)
            out = Path(temp, "eip-repo-health-flow", "snapshot.json").read_bytes()
            return code, output, out

    def test_a_matching_snapshot_is_passed_on_in_either_folder_layout(self):
        for layout in ("", "repo-health-flow-snapshot"):
            code, output, out = self.verify(layout)
            self.assertEqual(code, 0, output)
            self.assertIn(b'"pulls": []', out)
            self.assertNotIn(b"error", out)

    def test_a_wrong_checksum_size_or_missing_file_means_no_delivery_data(self):
        for kwargs in ({"sha": "0" * 64}, {"size": "1"}, {"sha": ""}, {"layout": None}):
            layout = kwargs.pop("layout", "")
            code, output, out = self.verify(layout, **kwargs)
            self.assertEqual(code, 0, output)
            self.assertIn(b"delivery data not available", out, kwargs)
            self.assertIn("::warning", output)


class InjectionTests(unittest.TestCase):
    def test_no_expression_in_any_run_script(self):
        for s in STEPS + FLOW_STEPS:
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

    def publish(self, event, dry_run="false"):
        """Run the workflow's publish step with a stubbed gh; returns (exit code, gh calls, outputs)."""
        with tempfile.TemporaryDirectory() as tmp:
            bin_dir = os.path.join(tmp, "bin")
            os.makedirs(bin_dir)
            log = os.path.join(tmp, "gh.log")
            with open(os.path.join(bin_dir, "gh"), "w") as stub:
                stub.write(f"#!/usr/bin/env bash\necho \"$*\" >> {log}\n"
                           "[[ \"$1 $2\" == \"issue create\" ]] && echo https://github.com/acme-co/acme-orders-web/issues/7\nexit 0\n")
            os.chmod(os.path.join(bin_dir, "gh"), 0o755)
            temp = os.path.join(tmp, "temp", "eip-repo-health")
            os.makedirs(os.path.join(temp, "details"))
            with open(os.path.join(temp, "report.md"), "w") as report:
                report.write("# Repo health: acme-orders-web (69/100)\n\nOverall score: 69/100\n")
            values = {"github.token": "dummy", "runner.temp": os.path.join(tmp, "temp"), "github.repository": "acme-co/acme-orders-web",
                      "inputs.issue-label": "repo-health", "inputs.close-previous": "true", "inputs.dry-run": dry_run,
                      "github.event_name": event}
            extra = {"PATH": f"{bin_dir}:{os.environ['PATH']}", "EIP_DIR": str(ROOT),
                     "REPO_HEALTH_DETAILS_DIR": os.path.join(temp, "details"), "REPO_HEALTH_DETAILS_ROOT": temp}
            code, output, _, outputs = run_step("Open issue, post detail comments, close last week's issue", values, extra, tmp)
            calls = Path(log).read_text() if os.path.exists(log) else ""
            return code, calls, outputs, output

    def test_only_schedule_and_workflow_dispatch_publish(self):
        for event in ("schedule", "workflow_dispatch"):
            code, calls, outputs, output = self.publish(event)
            self.assertEqual(code, 0, output)
            self.assertIn("issue create", calls, event)
            self.assertIn("dry-run=false", outputs, event)

    def test_every_other_event_is_a_dry_run_with_no_gh_call(self):
        for event in ("pull_request", "pull_request_target", "merge_group", "workflow_run", "push", "issue_comment", "release", "repository_dispatch"):
            code, calls, outputs, output = self.publish(event)
            self.assertEqual(code, 0, output)
            self.assertEqual(calls, "", event)
            self.assertIn("dry-run=true", outputs, event)

    def test_dry_run_input_wins_on_a_scheduled_run(self):
        code, calls, outputs, output = self.publish("schedule", dry_run="true")
        self.assertEqual((code, calls), (0, ""), output)

    def test_concurrency_names_the_two_publishing_events(self):
        group = JOB["concurrency"]["group"]
        self.assertIn("github.event_name != 'schedule' && github.event_name != 'workflow_dispatch'", group)

    def test_dry_run_uploads_the_report(self):
        upload = step("Upload the report (dry run)")
        self.assertEqual(upload["if"], "${{ steps.publish.outputs.dry-run == 'true' }}")
        self.assertEqual(upload["with"]["name"], "repo-health-report")


class CheckInputsTests(unittest.TestCase):
    def check(self, **inputs):
        values = {"inputs.eip-ref": "0" * 40, "inputs.eip-repository": "acme-co/eip-mirror", "inputs.issue-label": "repo-health",
                  "inputs.details-dir": "", "inputs.report-command": "", "inputs.stuck-after-days": "5"}
        values.update({f"inputs.{k.replace('_', '-')}": v for k, v in inputs.items()})
        with tempfile.TemporaryDirectory() as tmp:
            code, output, env, _ = run_step("Check inputs", values, tmp=tmp)
            return code, output, env.replace(tmp, "<tmp>")

    def test_defaults_pass_and_use_a_fresh_folder_outside_the_checkout(self):
        code, output, env = self.check()
        self.assertEqual(code, 0, output)
        self.assertIn("REPO_HEALTH_DETAILS_DIR=<tmp>/temp/eip-repo-health/details", env)
        self.assertIn("REPO_HEALTH_DETAILS_ROOT=<tmp>/temp/eip-repo-health", env)

    def test_issue_label_shapes(self):
        for label in ("repo-health", "health report", "a" * 50):
            self.assertEqual(self.check(issue_label=label)[0], 0, label)
        for label in ("", "a,b", "-x", "--force", "a" * 51, "a\nb", "a\tb"):
            self.assertNotEqual(self.check(issue_label=label)[0], 0, repr(label))

    def test_eip_ref_empty_fails_and_a_tag_warns(self):
        self.assertNotEqual(self.check(eip_ref="")[0], 0)
        code, output, _ = self.check(eip_ref="v1.2.3")
        self.assertEqual(code, 0)
        self.assertIn("::warning", output)

    def test_stuck_after_days_is_a_whole_number_from_1_to_90(self):
        for days in ("1", "5", "90", "07"):
            self.assertEqual(self.check(stuck_after_days=days)[0], 0, days)
        for days in ("0", "91", "", "-1", "2.5", "5; rm -rf /", "100"):
            self.assertNotEqual(self.check(stuck_after_days=days)[0], 0, days)

    def test_not_applicable_takes_only_default_none_or_allowed_check_ids(self):
        for value in ("", "default", "none", "license", "license,codeowners", "license, codeowners", " todos ",
                      "readme,license,codeowners,security,workflows,pinned,tests,large-files,todos"):
            self.assertEqual(self.check(not_applicable=value)[0], 0, repr(value))
        for value in ("licence", "license,", ",license", "license,,todos", "license,license", "LICENSE", "license;rm -rf /",
                      "license\ncodeowners", "license\tcodeowners", "$(id)", "all", "default,security", "none,license"):
            code, output, _ = self.check(not_applicable=value)
            self.assertNotEqual(code, 0, repr(value))
            self.assertIn("::error::", output)
            self.assertNotIn("$(id)", output.replace("::error::", ""), "the value is never printed")

    def test_the_input_check_and_the_generator_allow_the_same_check_ids(self):
        allowed = re.search(r'allowed="([a-z -]+)"', step("Check inputs")["run"]).group(1).split(" ")
        import importlib.util
        spec = importlib.util.spec_from_file_location("default_report", ROOT / "reporting/repo-health/default_report.py")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        self.assertEqual(tuple(allowed), module.NOT_APPLICABLE_IDS)
        description = on(WORKFLOW)["workflow_call"]["inputs"]["not-applicable"]["description"]
        self.assertIn(", ".join(module.NOT_APPLICABLE_IDS), description)

    def test_details_dir_needs_report_command_and_a_safe_relative_path(self):
        self.assertNotEqual(self.check(details_dir="health-details")[0], 0)
        code, output, env = self.check(details_dir="out/health-details", report_command="make report")
        self.assertEqual(code, 0, output)
        self.assertIn("REPO_HEALTH_DETAILS_DIR=<tmp>/ws/out/health-details", env)
        self.assertIn("REPO_HEALTH_DETAILS_ROOT=<tmp>/ws", env)
        for bad in ("/etc", "../x", "a/../../x", "a b", "a;b"):
            self.assertNotEqual(self.check(details_dir=bad, report_command="make report")[0], 0, bad)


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

    def test_template_grants_exactly_what_the_jobs_request(self):
        self.assertEqual(TEMPLATE["permissions"], {**FLOW["permissions"], **JOB["permissions"]})

    def test_template_calls_the_workflow_pinned_with_eip_ref(self):
        job = TEMPLATE["jobs"]["repo-health"]
        self.assertEqual(job["uses"], f"{CALLED}@<sha>")
        self.assertEqual(job["with"], {"eip-ref": "<sha>"})
        self.assertRegex(TEMPLATE_TEXT, r"eip-repo-health\.yml@<sha> # v\d+\.\d+\.\d+\n")

    def test_template_passes_only_defined_inputs(self):
        inputs = on(WORKFLOW)["workflow_call"]["inputs"]
        for key in TEMPLATE["jobs"]["repo-health"]["with"]:
            self.assertIn(key, inputs)


class SelfTestTests(unittest.TestCase):
    def test_self_test_calls_the_local_workflow_in_dry_run(self):
        job = SELF_TEST["jobs"]["health"]
        self.assertEqual(job["uses"], "./.github/workflows/eip-repo-health.yml")
        self.assertIs(job["with"]["dry-run"], True)
        self.assertEqual(job["with"]["review-artifact-prefix"], "eip-released", "the prefix that eip-review.yml uploads with")
        self.assertIn("github.event.pull_request.head.repo.full_name == github.repository", job["if"])
        self.assertIn("dependabot[bot]", job["if"])

    def test_self_test_grants_what_the_called_jobs_request(self):
        self.assertEqual(SELF_TEST["permissions"], {**FLOW["permissions"], **JOB["permissions"]})

    def test_self_test_watches_the_workflow_script_and_generator(self):
        paths = on(SELF_TEST)["pull_request"]["paths"]
        for path in (".github/workflows/eip-repo-health.yml", ".github/scripts/publish-repo-health.sh", "reporting/repo-health/**"):
            self.assertIn(path, paths)

    def test_assert_job_checks_the_title_line_and_the_week_numbers(self):
        steps = SELF_TEST["jobs"]["assert"]["steps"]
        title = next(s for s in steps if s.get("name") == "Check the report file, its title line and the folded file checks")["run"]
        self.assertIn("<details><summary>", title)
        self.assertIn('-eq 0 ]]', title, "no detail file is written")
        self.assertIn("# Repo health: ", title)
        self.assertIn("delivery [0-9]+/100, hygiene [0-9]+/100", title)
        week = steps[-1]["run"]
        self.assertIn("eip-repo-health-week", week)
        self.assertIn('week["limits"]["available"] is True', week)
        self.assertIn('quality["ci"] is not None', week)
        self.assertIn('"## Quality and stability"', title)
        for s in steps:
            self.assertNotIn("${{", s.get("run", ""))


if __name__ == "__main__":
    unittest.main()
