"""Guard tests for .github/workflows/eip-review.yml, the review of this repository with its newest EIP release.

The `uses:` pin is a full commit SHA with a `# v<x.y.z>` comment that names a release of CHANGELOG.md, eip-ref is the same
SHA and eip-version the same tag; the caller keeps the shape of docs/workflow-template.yml and passes only the Anthropic key
secret, and the policy keeps AI review to Anthropic under a cost cap; and the self-test reviews use a
comment key, so the released review (default marker) and the self-test keep a sticky comment each. When the release tag is in
the local clone, the SHA must be its commit.
"""
import pathlib
import re
import subprocess
import unittest

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[3]
WORKFLOW = ROOT / ".github" / "workflows" / "eip-review.yml"
TEMPLATE = ROOT / "docs" / "workflow-template.yml"
SELF_TEST = ROOT / ".github" / "workflows" / "eip-self-test.yml"
CHANGELOG = ROOT / "CHANGELOG.md"
CALLED = "IcodeNet/icode-engineering-intelligence-platform/.github/workflows/eip-pr-review.yml"
USES = re.compile(r"^\s*uses:\s*" + re.escape(CALLED) + r"@(?P<ref>\S+)(?:\s+#\s*(?P<comment>\S.*?))?\s*$")


def load(path):
    doc = yaml.safe_load(path.read_text(encoding="utf-8"))
    # PyYAML reads the key `on` as True.
    doc["on"] = doc.pop(True, doc.get("on"))
    return doc


def releases():
    return set(re.findall(r"^## \[(\d+\.\d+\.\d+)\]", CHANGELOG.read_text(encoding="utf-8"), re.M))


class PinTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.text = WORKFLOW.read_text(encoding="utf-8")
        cls.pins = [m for m in (USES.match(line) for line in cls.text.splitlines()) if m]
        cls.job = load(WORKFLOW)["jobs"]["eip"]

    def test_one_pin_to_a_full_sha_with_a_version_comment(self):
        self.assertEqual(len(self.pins), 1, "eip-review.yml calls eip-pr-review.yml exactly once")
        pin = self.pins[0]
        self.assertRegex(pin.group("ref"), r"^[0-9a-f]{40}$", "the pin is a full 40-character lower-case commit SHA")
        self.assertRegex(pin.group("comment") or "", r"^v\d+\.\d+\.\d+$", "the pin carries its release as `# v<x.y.z>`")

    def test_the_version_comment_names_a_release_of_the_changelog(self):
        version = (self.pins[0].group("comment") or "")[1:]
        self.assertIn(version, releases(), f"CHANGELOG.md has no `## [{version}]` section")

    def test_eip_ref_and_eip_version_match_the_pin(self):
        pin = self.pins[0]
        self.assertEqual(self.job["with"]["eip-ref"], pin.group("ref"))
        self.assertEqual(self.job["with"]["eip-version"], pin.group("comment"))

    def test_the_sha_is_the_commit_of_the_tag_when_the_tag_is_known(self):
        pin = self.pins[0]
        done = subprocess.run(["git", "-C", str(ROOT), "rev-parse", "--verify", "--quiet", pin.group("comment") + "^{commit}"],
                              capture_output=True, text=True, check=False)
        if done.returncode != 0:
            self.skipTest("the release tag is not in this clone")
        self.assertEqual(done.stdout.strip(), pin.group("ref"))


class CallerShapeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.doc = load(WORKFLOW)
        cls.template = load(TEMPLATE)
        cls.job = cls.doc["jobs"]["eip"]

    def test_runs_on_every_pull_request_to_master_and_in_the_merge_queue(self):
        on = self.doc["on"]
        self.assertEqual(on["pull_request"]["branches"], ["master"])
        self.assertNotIn("paths", on["pull_request"])
        self.assertNotIn("paths-ignore", on["pull_request"])
        self.assertIn("merge_group", on)
        self.assertNotIn("pull_request_target", on)

    def test_permissions_and_job_name_follow_the_template(self):
        self.assertEqual(self.doc["permissions"], self.template["permissions"])
        self.assertEqual(self.job["name"], self.template["jobs"]["eip"]["name"])
        # The template's draft rule, plus a skip for Dependabot, whose read-only token makes the pinned release's comment step fail.
        template_if = self.template["jobs"]["eip"]["if"].strip()[3:-2].strip()
        self.assertEqual(self.job["if"], "${{ " + template_if + " && github.actor != 'dependabot[bot]' }}")

    def test_passes_only_the_anthropic_key_secret(self):
        # The one secret of the advisory AI review; `secrets: inherit` would hand every repository secret to the release.
        self.assertEqual(self.job.get("secrets"), {"anthropic-api-key": "${{ secrets.ANTHROPIC_API_KEY }}"})

    def test_advisory_with_the_base_policy_of_this_repository(self):
        inputs = self.job["with"]
        self.assertIs(inputs["advisory-only"], True)
        self.assertEqual(inputs["policy-source"], "base")
        self.assertEqual(inputs["policy-path"], self.template["jobs"]["eip"]["with"]["policy-path"])
        self.assertTrue((ROOT / inputs["policy-path"]).is_file())
        policy = yaml.safe_load((ROOT / inputs["policy-path"]).read_text(encoding="utf-8"))
        self.assertIs(policy["gate"]["advisoryOnly"], True)

    def test_ai_review_is_anthropic_only_with_a_cost_cap(self):
        policy = yaml.safe_load((ROOT / self.job["with"]["policy-path"]).read_text(encoding="utf-8"))
        ai = policy["ai"]
        if ai.get("enabled") is False:
            self.skipTest("AI review is off in the policy")
        self.assertEqual(ai["provider"], "anthropic")
        self.assertEqual(ai["allowedProviders"], ["anthropic"])
        self.assertEqual(ai["allowedModels"], [ai["model"]])
        self.assertEqual(ai["allowedHosts"], ["api.anthropic.com"])
        self.assertEqual(ai.get("costCurrency", "USD"), "USD")
        self.assertLessEqual(ai["maxCostPerRun"], 0.25)
        # The cap needs both rates; without them no call is made (cost-rates-missing).
        self.assertGreater(ai["costPerMillionInputTokens"], 0)
        self.assertGreater(ai["costPerMillionOutputTokens"], 0)
        self.assertIs(ai.get("autofix", {}).get("enabled", False), False)

    def test_its_own_artefacts_and_the_default_comment_marker(self):
        inputs = self.job["with"]
        self.assertEqual(inputs["artifact-prefix"], "eip-released")
        # The pinned release predates comment-key, so the input must not be passed to it.
        self.assertNotIn("comment-key", inputs)


class SelfTestKeyTests(unittest.TestCase):
    def test_every_self_test_review_uses_a_comment_key(self):
        jobs = load(SELF_TEST)["jobs"]
        calls = {name: job for name, job in jobs.items() if str(job.get("uses", "")).endswith("eip-pr-review.yml")}
        self.assertTrue(calls)
        for name, job in calls.items():
            key = job.get("with", {}).get("comment-key", "")
            self.assertRegex(key, r"^[A-Za-z0-9-]{1,40}$", f"{name}: a self-test review sets comment-key")


if __name__ == "__main__":
    unittest.main()
