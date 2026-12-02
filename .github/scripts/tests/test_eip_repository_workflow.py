"""Structure and behaviour test for the `eip-repository` and `eip-signer-repository` inputs.

Both the reusable workflow (eip-pr-review.yml) and the composite action (action.yml) take the repository that supplies EIP
(`eip-repository`) and the repository whose release workflow must have signed the prebuilt Review Host (`eip-signer-repository`).
Both default to the upstream repository. The values are validated as owner/name before any checkout, reach scripts through env only,
and attestation verification cannot be switched off from either entry point.
"""
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW_TEXT = (ROOT / ".github/workflows/eip-pr-review.yml").read_text()
ACTION_TEXT = (ROOT / "action.yml").read_text()
WORKFLOW = yaml.safe_load(WORKFLOW_TEXT)
ACTION = yaml.safe_load(ACTION_TEXT)
UPSTREAM = "IcodeNet/icode-engineering-intelligence-platform"
STEP_NAME = "Validate EIP repository inputs"
JOBS = ("review", "publish-baseline")
INPUT_EXPRESSIONS = ("${{ inputs.eip-repository }}", "${{ inputs.eip-signer-repository }}")


def workflow_inputs():
    return WORKFLOW.get("on", WORKFLOW.get(True))["workflow_call"]["inputs"]


def all_steps():
    for job in JOBS:
        for step in WORKFLOW["jobs"][job]["steps"]:
            yield job, step


def run_validation(job, repository, signer, ref="0" * 40):
    step = next(s for s in WORKFLOW["jobs"][job]["steps"] if s.get("name") == STEP_NAME)
    env = {"PATH": os.environ["PATH"], "EIP_REPOSITORY": repository, "EIP_SIGNER_REPOSITORY": signer, "EIP_REF": ref, "EIP_UPSTREAM": UPSTREAM}
    return subprocess.run(["bash", "-c", step["run"]], env=env, capture_output=True, text=True)


class InputDefinitionTests(unittest.TestCase):
    def test_workflow_inputs_are_optional_strings_defaulting_to_upstream(self):
        for name in ("eip-repository", "eip-signer-repository"):
            spec = workflow_inputs()[name]
            self.assertEqual(spec["type"], "string", name)
            self.assertEqual(spec["default"], UPSTREAM, name)
            self.assertFalse(spec["required"], name)

    def test_action_inputs_are_optional_and_default_to_upstream(self):
        for name in ("eip-repository", "eip-signer-repository"):
            spec = ACTION["inputs"][name]
            self.assertEqual(spec["default"], UPSTREAM, name)
            self.assertFalse(spec["required"], name)

    def test_descriptions_say_what_the_signer_input_does_and_that_verification_stays_on(self):
        text = workflow_inputs()["eip-signer-repository"]["description"]
        self.assertIn("always verified", text)
        self.assertIn("mirror", text)
        self.assertIn("fork", text)
        self.assertIn("always verified", ACTION["inputs"]["eip-signer-repository"]["description"])


class WorkflowStructureTests(unittest.TestCase):
    def test_upstream_name_is_a_default_only_in_the_input_block_and_in_messages(self):
        for number, line in enumerate(WORKFLOW_TEXT.splitlines(), 1):
            if UPSTREAM not in line:
                continue
            self.assertTrue(line.strip().startswith(("default:", "EIP_UPSTREAM:", 'echo "::error title=eip-ref is empty')), f"line {number}: {line.strip()[:80]}")

    def test_every_checkout_of_eip_names_the_input(self):
        checkouts = [(job, s) for job, s in all_steps() if "EIP" in s.get("name", "") and str(s.get("uses", "")).startswith("actions/checkout")]
        self.assertEqual(len(checkouts), 3)
        for job, step in checkouts:
            self.assertEqual(step["with"]["repository"], "${{ inputs.eip-repository }}", step["name"])
            self.assertIs(step["with"]["persist-credentials"], False, step["name"])

    def test_the_download_step_gets_both_repositories_through_env(self):
        steps = [(job, s) for job, s in all_steps() if s.get("name") == "Download and verify prebuilt Review Host"]
        self.assertEqual(len(steps), 2)
        for job, step in steps:
            self.assertEqual(step["env"]["EIP_REPOSITORY"], "${{ inputs.eip-repository }}", job)
            self.assertEqual(step["env"]["EIP_SIGNER_REPOSITORY"], "${{ inputs.eip-signer-repository }}", job)
            self.assertEqual(step["env"]["EIP_VERIFY_ATTESTATION"], "true", job)
            self.assertEqual(step["env"]["EIP_LOCAL_ASSET_DIR"], "", job)

    def test_inputs_never_appear_in_a_run_body(self):
        for job, step in all_steps():
            run = step.get("run", "")
            self.assertNotIn("inputs.eip-repository", run, step.get("name"))
            self.assertNotIn("inputs.eip-signer-repository", run, step.get("name"))
        self.assertEqual(WORKFLOW_TEXT.count('EIP_VERIFY_ATTESTATION: "true"'), WORKFLOW_TEXT.count("EIP_VERIFY_ATTESTATION"), "the only use of the switch is the pin")

    def test_inputs_are_used_only_in_with_and_env(self):
        for job, step in all_steps():
            for key, value in step.items():
                if key in ("with", "env"):
                    continue
                self.assertFalse(any(expr in str(value) for expr in INPUT_EXPRESSIONS), f"{job}: {step.get('name')}: {key}")

    def test_each_job_validates_before_the_first_checkout_and_before_any_step_that_uses_a_repository(self):
        for job in JOBS:
            steps = WORKFLOW["jobs"][job]["steps"]
            names = [s.get("name", "") for s in steps]
            index = names.index(STEP_NAME)
            for earlier in steps[:index]:
                self.assertNotIn("uses", earlier, f"{job}: {earlier.get('name')}")
            step = steps[index]
            self.assertNotIn("${{", step["run"])
            self.assertEqual(step["env"], {"EIP_REPOSITORY": "${{ inputs.eip-repository }}", "EIP_SIGNER_REPOSITORY": "${{ inputs.eip-signer-repository }}",
                                           "EIP_REF": "${{ inputs.eip-ref }}", "EIP_UPSTREAM": UPSTREAM})


class WorkflowValidationTests(unittest.TestCase):
    def test_valid_values_pass_in_both_jobs(self):
        for job in JOBS:
            for repository, signer in ((UPSTREAM, UPSTREAM), ("acme-co/eip-mirror", UPSTREAM), ("acme-co/eip-fork", "acme-co/eip-fork"), ("acme-co/.github", UPSTREAM), ("a_b/e.i_p-1", "x/y")):
                result = run_validation(job, repository, signer)
                self.assertEqual(result.returncode, 0, f"{job} {repository} {signer}: {result.stdout}")

    def test_malformed_values_fail_and_are_not_echoed(self):
        bad = ("", "eip", "acme-co/", "/eip", "acme-co/eip/extra", "acme co/eip", "acme-co/eip;id", "acme-co/$(id)", "acme-co/..", "acme-co/.",
               "-acme/eip", "https://github.com/acme-co/eip", "acme-co/eip\n::set-output name=x::y", "acme-co/eip\n")
        for job in JOBS:
            for value in bad:
                for repository, signer, name in ((value, UPSTREAM, "eip-repository"), (UPSTREAM, value, "eip-signer-repository")):
                    result = run_validation(job, repository, signer)
                    self.assertEqual(result.returncode, 1, f"{job} {name} {value!r}")
                    self.assertIn(f"{name} must look like owner/name", result.stdout)
                    for token in ("set-output", "$(id)", ";id", "acme-co/eip", "acme co"):
                        self.assertNotIn(token, result.stdout, f"{job} {name} {value!r} is echoed")


    def test_a_mirror_or_fork_needs_a_full_commit_sha_as_eip_ref(self):
        for job in JOBS:
            for ref in ("", "main", "v1.3.0", "abc1234", "A" * 40, "a" * 41, "a" * 39):
                result = run_validation(job, "acme-co/eip-mirror", UPSTREAM, ref)
                self.assertEqual(result.returncode, 1, f"{job} {ref!r}")
                self.assertIn("eip-ref must be a full 40-character", result.stdout)
            self.assertEqual(run_validation(job, "acme-co/eip-mirror", UPSTREAM, "a" * 40).returncode, 0)
            # The upstream repository keeps accepting any ref, including an empty one.
            for ref in ("", "main", "v1.3.0"):
                self.assertEqual(run_validation(job, UPSTREAM, UPSTREAM, ref).returncode, 0, ref)

    def test_names_are_length_capped(self):
        for job in JOBS:
            self.assertEqual(run_validation(job, "a" * 39 + "/" + "b" * 100, UPSTREAM).returncode, 0)
            self.assertEqual(run_validation(job, "a" * 40 + "/eip", UPSTREAM).returncode, 1)
            self.assertEqual(run_validation(job, "acme-co/" + "b" * 101, UPSTREAM).returncode, 1)


def stub_gh_bin(directory):
    """A gh that logs its arguments, serves release downloads from $STUB_ASSETS and fails every attestation verification."""
    path = Path(directory) / "bin"
    path.mkdir()
    (path / "gh").write_text('#!/bin/sh\necho "$@" >> "$STUB_LOG"\n[ "$3" = "--help" ] && exit 0\n'
                            'if [ "$1 $2" = "release download" ]; then\n  for a in "$@"; do [ "$p" = "--dir" ] && d="$a"; p="$a"; done\n  cp "$STUB_ASSETS"/* "$d"/ && exit 0\nfi\nexit 1\n')
    (path / "gh").chmod(0o755)
    return path


def make_archive(directory):
    src = Path(directory) / "src"
    src.mkdir()
    (src / "ReviewHost").write_text("#!/bin/sh\necho hi\n")
    (src / "ReviewHost").chmod(0o755)
    archive = Path(directory) / "assets" / "eip-review-host-linux-x64.tar.gz"
    archive.parent.mkdir()
    subprocess.run(["tar", "-czf", str(archive), "-C", str(src), "ReviewHost"], check=True)
    digest = subprocess.run(["sha256sum", archive.name], cwd=archive.parent, capture_output=True, text=True, check=True).stdout
    Path(str(archive) + ".sha256").write_text(digest)
    return archive.parent


def resolve_templates(env, values):
    return {key: re.sub(r"\$\{\{\s*([^}]+?)\s*\}\}", lambda m: values.get(m.group(1), ""), str(value)) for key, value in env.items()}


class InheritedEnvironmentTests(unittest.TestCase):
    """A composite action step and a workflow step inherit the job environment; the step's own env wins. A caller-style
    EIP_VERIFY_ATTESTATION=false or EIP_LOCAL_ASSET_DIR must have no effect on the download step."""

    def download_steps(self):
        steps = [("workflow " + job, step) for job, step in all_steps() if step.get("name") == "Download and verify prebuilt Review Host"]
        steps.append(("action", next(s for s in ACTION["runs"]["steps"] if s.get("name") == "Download and verify prebuilt Review Host")))
        return steps

    def test_inherited_switches_do_not_skip_verification(self):
        values = {"inputs.eip-version": "v1.2.3", "inputs.eip-repository": "acme-co/eip-mirror", "inputs.eip-signer-repository": UPSTREAM,
                  "inputs.eip-repo-token": "tok", "secrets.eip-repo-token || github.token": "tok", "github.token": "tok",
                  "steps.release.outputs.commit": "a" * 40, "steps.tagcheck.outputs.tag-sha": "a" * 40, "runner.temp": "", "github.action_path": str(ROOT)}
        for label, step in self.download_steps():
            with tempfile.TemporaryDirectory() as tmp:
                assets = make_archive(tmp)
                bin_dir = stub_gh_bin(tmp)
                log = Path(tmp) / "gh.log"
                step_env = resolve_templates(step["env"], {**values, "runner.temp": tmp})
                # The workflow runs the script from its EIP checkout, the action from its own ref; here both are this repository.
                script = str(ROOT / ".github/scripts/fetch-review-host.sh")
                # What the job hands the step: the caller's job env, then the step's own env on top.
                inherited = {"EIP_VERIFY_ATTESTATION": "false", "EIP_LOCAL_ASSET_DIR": str(assets)}
                env = {"PATH": f"{bin_dir}:{os.environ['PATH']}", "STUB_LOG": str(log), "STUB_ASSETS": str(assets), "RUNNER_ARCH": "X64", **inherited, **step_env}
                done = subprocess.run(["bash", script], env=env, capture_output=True, text=True)
                self.assertNotEqual(done.returncode, 0, f"{label}: verification was skipped\n{done.stdout}")
                self.assertFalse((Path(tmp) / "eip-host" / "ReviewHost").exists(), label)
                calls = log.read_text() if log.exists() else ""
                self.assertIn("release download v1.2.3 --repo acme-co/eip-mirror", calls, label)
                self.assertIn(f"attestation verify", calls, label)
                self.assertIn(f"--signer-workflow {UPSTREAM}/.github/workflows/release.yml", calls, label)

    def test_without_the_pin_the_inherited_switches_would_skip(self):
        # The control for the test above: the same inherited environment without the pinned values skips the check.
        with tempfile.TemporaryDirectory() as tmp:
            assets = make_archive(tmp)
            bin_dir = stub_gh_bin(tmp)
            env = {"PATH": f"{bin_dir}:{os.environ['PATH']}", "STUB_LOG": str(Path(tmp) / "gh.log"), "RUNNER_ARCH": "X64", "EIP_VERSION": "v1.2.3",
                   "EIP_DEST_DIR": str(Path(tmp) / "dest"), "EIP_VERIFY_ATTESTATION": "false", "EIP_LOCAL_ASSET_DIR": str(assets)}
            done = subprocess.run(["bash", str(ROOT / ".github/scripts/fetch-review-host.sh")], env=env, capture_output=True, text=True)
            self.assertEqual(done.returncode, 0, done.stdout)


class ActionStructureTests(unittest.TestCase):
    def steps(self):
        return ACTION["runs"]["steps"]

    def test_upstream_name_appears_only_as_an_input_default(self):
        for number, line in enumerate(ACTION_TEXT.splitlines(), 1):
            if UPSTREAM in line:
                self.assertTrue(line.strip().startswith("default:"), f"line {number}: {line.strip()[:80]}")

    def test_source_checkout_names_the_input(self):
        step = next(s for s in self.steps() if s.get("name") == "Checkout EIP (Review Host source)")
        self.assertEqual(step["with"]["repository"], "${{ inputs.eip-repository }}")

    def test_release_steps_get_the_repositories_through_env(self):
        resolve = next(s for s in self.steps() if s.get("name") == "Resolve the release commit and default policy")
        self.assertEqual(resolve["env"]["EIP_REPOSITORY"], "${{ inputs.eip-repository }}")
        fetch = next(s for s in self.steps() if s.get("name") == "Download and verify prebuilt Review Host")
        self.assertEqual(fetch["env"]["EIP_REPOSITORY"], "${{ inputs.eip-repository }}")
        self.assertEqual(fetch["env"]["EIP_SIGNER_REPOSITORY"], "${{ inputs.eip-signer-repository }}")
        self.assertEqual(fetch["env"]["EIP_VERIFY_ATTESTATION"], "true")
        self.assertEqual(fetch["env"]["EIP_LOCAL_ASSET_DIR"], "")
        self.assertEqual(ACTION_TEXT.count('EIP_VERIFY_ATTESTATION: "true"'), ACTION_TEXT.count("EIP_VERIFY_ATTESTATION"))

    def test_inputs_never_appear_in_a_run_body_and_are_validated_by_the_script(self):
        for step in self.steps():
            self.assertNotIn("inputs.eip-repository", step.get("run", ""))
            self.assertNotIn("inputs.eip-signer-repository", step.get("run", ""))
        validate = next(s for s in self.steps() if s.get("id") == "validate")
        self.assertEqual(validate["env"]["EIP_REPOSITORY_INPUT"], "${{ inputs.eip-repository }}")
        self.assertEqual(validate["env"]["EIP_SIGNER_REPOSITORY_INPUT"], "${{ inputs.eip-signer-repository }}")


if __name__ == "__main__":
    unittest.main()
