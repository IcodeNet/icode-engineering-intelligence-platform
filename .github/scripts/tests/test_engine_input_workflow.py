"""Structure and behaviour test for the `engine` input of the reusable workflow.

`engine` is `reviewhost` (default) or `bootstrap` (deprecated, advisory only). The `Validate engine` step runs first, takes its
values through env only and refuses an empty eip-ref for the Review Host and a gating run for the bootstrap engine. The step's
script is run here with bash against each combination.
"""
import os
import subprocess
import unittest
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = yaml.safe_load((ROOT / ".github/workflows/eip-pr-review.yml").read_text())
STEP_NAME = "Validate engine"


def inputs():
    return WORKFLOW.get("on", WORKFLOW.get(True))["workflow_call"]["inputs"]


def steps():
    return WORKFLOW["jobs"]["review"]["steps"]


def validate_step(job="review"):
    found = [s for s in WORKFLOW["jobs"][job]["steps"] if s.get("name") == STEP_NAME]
    assert len(found) == 1, found
    return found[0]


def run_validation(engine, eip_ref, advisory, version="", job="review"):
    env = {"PATH": os.environ["PATH"], "EIP_ENGINE": engine, "EIP_REF": eip_ref, "EIP_VERSION": version, "ADVISORY_ONLY": advisory}
    return subprocess.run(["bash", "-c", validate_step(job)["run"]], env=env, capture_output=True, text=True)


class EngineInputTests(unittest.TestCase):
    def test_input_is_an_optional_string_defaulting_to_reviewhost(self):
        spec = inputs()["engine"]
        self.assertEqual(spec["type"], "string")
        self.assertEqual(spec["default"], "reviewhost")
        self.assertFalse(spec["required"])

    def test_validation_step_is_the_first_validation_and_runs_before_any_checkout(self):
        names = [s.get("name", "") for s in steps()]
        index = names.index(STEP_NAME)
        for earlier in steps()[:index]:
            self.assertNotIn("uses", earlier, earlier.get("name"))
        self.assertLess(index, names.index("Validate artifact-retention-days"))

    def test_validation_values_come_from_env_only(self):
        step = validate_step()
        self.assertNotIn("${{", step["run"])
        self.assertEqual(
            step["env"],
            {"EIP_ENGINE": "${{ inputs.engine }}", "EIP_REF": "${{ inputs.eip-ref }}", "EIP_VERSION": "${{ inputs.eip-version }}", "ADVISORY_ONLY": "${{ inputs.advisory-only }}"},
        )

    def test_reviewhost_with_a_ref_passes_in_both_modes(self):
        for advisory in ("true", "false"):
            self.assertEqual(run_validation("reviewhost", "a" * 40, advisory).returncode, 0, advisory)

    def test_reviewhost_with_an_empty_ref_fails_with_a_pointer_to_the_quickstart(self):
        for advisory in ("true", "false"):
            result = run_validation("reviewhost", "", advisory)
            self.assertEqual(result.returncode, 1, advisory)
            self.assertIn("engine 'reviewhost' needs eip-ref", result.stdout)
            self.assertIn("docs/quickstart.md", result.stdout)
            self.assertIn("engine to 'bootstrap'", result.stdout)

    def test_bootstrap_passes_only_advisory_with_an_empty_ref(self):
        self.assertEqual(run_validation("bootstrap", "", "true").returncode, 0)

    def test_bootstrap_is_refused_in_gating_mode(self):
        result = run_validation("bootstrap", "", "false")
        self.assertEqual(result.returncode, 1)
        self.assertIn("runs only with advisory-only true", result.stdout)

    def test_bootstrap_with_a_ref_is_refused(self):
        result = run_validation("bootstrap", "a" * 40, "true")
        self.assertEqual(result.returncode, 1)
        self.assertIn("empty eip-ref", result.stdout)

    def test_other_values_are_refused(self):
        for value in ("", "Reviewhost", "legacy", "bootstrap ", "reviewhost,bootstrap"):
            result = run_validation(value, "a" * 40, "true")
            self.assertEqual(result.returncode, 1, repr(value))
            self.assertIn("engine must be 'reviewhost' or 'bootstrap'", result.stdout)
            self.assertNotIn(value.strip() or "\0", result.stdout.replace("'reviewhost' or 'bootstrap'", ""))

    def test_bootstrap_with_eip_version_is_refused(self):
        result = run_validation("bootstrap", "", "true", version="v1.3.0")
        self.assertEqual(result.returncode, 1)
        self.assertIn("does not use eip-version", result.stdout)

    def test_bootstrap_messages_say_needs_and_the_true_reason(self):
        self.assertIn("A gating run needs engine 'reviewhost'", run_validation("bootstrap", "", "false").stdout)
        self.assertIn("needs an empty eip-ref", run_validation("bootstrap", "a" * 40, "true").stdout)

    def test_publish_baseline_job_validates_the_engine_first_with_the_same_script(self):
        job = WORKFLOW["jobs"]["publish-baseline"]["steps"]
        self.assertEqual(job[0]["name"], STEP_NAME)
        self.assertEqual(job[0], validate_step("review"))
        for engine, ref, advisory, version in (("reviewhost", "", "true", ""), ("bootstrap", "", "false", ""), ("nope", "a", "true", "")):
            self.assertEqual(run_validation(engine, ref, advisory, version, job="publish-baseline").returncode, 1)

    def test_documented_matrix_matches_the_script_row_by_row(self):
        doc = (ROOT / "docs/cross-repo-consumption.md").read_text().splitlines()
        start = next(n for n, l in enumerate(doc) if l.startswith("| `engine` | `eip-ref` | `advisory-only` | Result |"))
        rows = []
        for line in doc[start + 2:]:
            if not line.startswith("|"):
                break
            rows.append([c.strip() for c in line.strip("|").split("|")])
        self.assertEqual(len(rows), 6)
        for engine, ref, advisory, result in rows:
            engine = engine.strip("`")
            version = "v1.3.0" if "eip-version" in ref else ""
            refs = [""] if ref.startswith("empty") else ["a" * 40]
            advisories = ["true", "false"] if "or" in advisory or advisory == "any" else [advisory.strip("`")]
            for r in refs:
                for a in advisories:
                    code = run_validation(engine, r, a, version).returncode
                    expected = 1 if result.startswith(("The run fails", "The run fails:")) else 0
                    self.assertEqual(code, expected, (engine, ref, advisory, a))

    def test_bootstrap_steps_run_only_with_engine_bootstrap(self):
        for name in (
            "Checkout EIP (scripts for bootstrap path)",
            "Warn that the bootstrap engine is deprecated and not pinned",
            "Run bootstrap deterministic checks",
        ):
            step = next(s for s in steps() if s.get("name") == name)
            self.assertEqual(step["if"], "${{ inputs.engine == 'bootstrap' }}", name)

    def test_the_warning_names_the_deprecation(self):
        step = next(s for s in steps() if s.get("name") == "Warn that the bootstrap engine is deprecated and not pinned")
        self.assertIn("::warning", step["run"])
        self.assertIn("deprecated", step["run"])

    def test_review_host_steps_keep_their_eip_ref_condition(self):
        step = next(s for s in steps() if s.get("name") == "Checkout EIP (Review Host)")
        self.assertEqual(step["if"], "${{ inputs.eip-ref != '' }}")

    def test_the_action_has_no_engine_input(self):
        action = yaml.safe_load((ROOT / "action.yml").read_text())
        self.assertNotIn("engine", action["inputs"])


if __name__ == "__main__":
    unittest.main()
