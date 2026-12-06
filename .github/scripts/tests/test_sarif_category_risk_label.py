"""Tests for the sarif-category and risk-label inputs of eip-pr-review.yml and their use in the self-test.

sarif-category names the Code Scanning category of the SARIF upload (default eip-review) and is validated in an early step;
risk-label (default true) gates the label step. The self-test reviews use their own categories and no label, so the review of
this repository with the newest release keeps its annotations and label.
"""
import os
import pathlib
import subprocess
import unittest

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[3]
WORKFLOW = ROOT / ".github" / "workflows" / "eip-pr-review.yml"
SELF_TEST = ROOT / ".github" / "workflows" / "eip-self-test.yml"


def load(path):
    doc = yaml.safe_load(path.read_text(encoding="utf-8"))
    doc["on"] = doc.pop(True, doc.get("on"))
    return doc


class ReviewWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.doc = load(WORKFLOW)
        cls.inputs = cls.doc["on"]["workflow_call"]["inputs"]
        cls.steps = {s.get("name"): s for s in cls.doc["jobs"]["review"]["steps"]}

    def test_the_defaults_keep_the_behaviour_of_earlier_releases(self):
        self.assertEqual(self.inputs["sarif-category"]["default"], "eip-review")
        self.assertEqual(self.inputs["sarif-category"]["type"], "string")
        self.assertIs(self.inputs["risk-label"]["default"], True)
        self.assertEqual(self.inputs["risk-label"]["type"], "boolean")

    def test_the_upload_uses_the_category(self):
        self.assertEqual(self.steps["Upload SARIF to Code Scanning"]["with"]["category"], "${{ inputs.sarif-category }}")

    def test_the_label_step_needs_risk_label(self):
        self.assertIn("&& inputs.risk-label &&", self.steps["Apply EIP risk label to PR"]["if"])

    def test_the_category_is_validated_through_env_before_the_checkout(self):
        names = list(self.steps)
        step = self.steps["Validate sarif-category"]
        self.assertLess(names.index("Validate sarif-category"), names.index("Checkout PR merge ref"))
        self.assertEqual(step["env"]["EIP_SARIF_CATEGORY"], "${{ inputs.sarif-category }}")
        self.assertNotIn("${{", step["run"])

    def test_the_validation_step(self):
        run = self.steps["Validate sarif-category"]["run"]
        for value, ok in [("eip-review", True), ("eip-self-test", True), ("team/eip_review.v2", True), ("x" * 100, True),
                          ("", False), ("a b", False), ("a\n", False), ("x" * 101, False), ("café", False), ("a;b", False)]:
            env = {"PATH": os.environ["PATH"], "EIP_SARIF_CATEGORY": value}
            done = subprocess.run(["bash", "-c", run], env=env, capture_output=True, text=True, check=False)
            self.assertEqual(done.returncode == 0, ok, (value, done.stdout))


class SelfTestTests(unittest.TestCase):
    def test_self_test_reviews_keep_off_the_released_reviews_category_and_label(self):
        jobs = load(SELF_TEST)["jobs"]
        calls = {name: job for name, job in jobs.items() if str(job.get("uses", "")).endswith("eip-pr-review.yml")}
        self.assertTrue(calls)
        categories = set()
        for name, job in calls.items():
            inputs = job.get("with", {})
            self.assertIs(inputs.get("risk-label"), False, name)
            self.assertNotEqual(inputs.get("sarif-category", "eip-review"), "eip-review", name)
            categories.add(inputs["sarif-category"])
        self.assertEqual(len(categories), len(calls), "each self-test review has its own category")


if __name__ == "__main__":
    unittest.main()
