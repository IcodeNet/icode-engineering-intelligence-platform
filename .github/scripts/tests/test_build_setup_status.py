"""Unit tests for build-setup-status.py: every row state, key presence without values, escaping, and the docs anchors."""
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / ".github/scripts/build-setup-status.py"
WIKI = (ROOT / "docs/wiki/Troubleshooting.md").read_text()

BASE = {
    "EIP_SS_EVENT_NAME": "pull_request", "EIP_SS_SARIF_OUTCOME": "success", "EIP_SS_REPO_PRIVATE": "false",
    "EIP_SS_REPO_FORK": "false", "EIP_SS_EIP_REF": "v1.2.3", "EIP_SS_EIP_VERSION": "v1.2.3",
    "EIP_SS_EIP_COMMIT": "0123456789abcdef0123", "EIP_SS_FETCH_OUTCOME": "success",
    "EIP_SS_POLICY_PATH": ".github/eip/policy.yml", "EIP_SS_POLICY_SOURCE": "base", "EIP_SS_ADVISORY_ONLY": "true",
    "EIP_SS_USE_BASELINE": "false", "EIP_SS_PUBLISH_BASELINE": "false", "EIP_SS_BASELINE_FOUND": "false",
}


def run(overrides=None, ai=None):
    with tempfile.TemporaryDirectory() as tmp:
        env = {"PATH": os.environ["PATH"], **BASE, **(overrides or {})}
        env["EIP_SS_MD_PATH"] = os.path.join(tmp, "s.md")
        env["EIP_SS_JSON_PATH"] = os.path.join(tmp, "s.json")
        env["EIP_SS_WORKSPACE"] = tmp
        env["GITHUB_OUTPUT"] = os.path.join(tmp, "out")
        if ai is not None:
            summary = os.path.join(tmp, "run-summary.json")
            Path(summary).write_text(json.dumps({"Ai": ai}))
            env["EIP_SS_RUN_SUMMARY_PATH"] = summary
        subprocess.run([sys.executable, "-I", str(SCRIPT)], env=env, check=True, capture_output=True, cwd=tmp)
        data = json.loads(Path(env["EIP_SS_JSON_PATH"]).read_text())
        return data, Path(env["EIP_SS_MD_PATH"]).read_text(), Path(env["GITHUB_OUTPUT"]).read_text()


def status(data, row_id):
    return next(r for r in data["rows"] if r["id"] == row_id)


class RowStates(unittest.TestCase):
    def test_all_rows_exist_and_block_is_collapsed(self):
        data, md, out = run(ai={"Enabled": False, "Status": "disabled"})
        self.assertEqual([r["id"] for r in data["rows"]], ["code-scanning", "policy-file", "policy-source", "baseline", "ai-review", "org-policy", "eip-version"])
        self.assertIn("<details>", md)
        self.assertIn("Setup status", md)
        self.assertIn("<!-- EIP_SETUP_STATUS -->", md)
        self.assertEqual(data["needsAttention"], 0)
        self.assertIn("needs-attention=0", out)

    def test_code_scanning(self):
        self.assertEqual(status(run()[0], "code-scanning")["status"], "ok")
        failed = status(run({"EIP_SS_SARIF_OUTCOME": "failure", "EIP_SS_REPO_PRIVATE": "true"})[0], "code-scanning")
        self.assertEqual(failed["status"], "attention")
        self.assertIn("Advanced Security", failed["detail"])
        public = status(run({"EIP_SS_SARIF_OUTCOME": "failure"})[0], "code-scanning")
        self.assertNotIn("Advanced Security", public["detail"])
        for extra in ({"EIP_SS_SARIF_OUTCOME": "skipped", "EIP_SS_REPO_FORK": "true"},
                      {"EIP_SS_SARIF_OUTCOME": "skipped", "EIP_SS_EVENT_NAME": "merge_group"},
                      {"EIP_SS_SARIF_OUTCOME": "skipped", "EIP_SS_EIP_REF": ""}):
            self.assertEqual(status(run(extra)[0], "code-scanning")["status"], "not-used")

    def test_policy_rows(self):
        data = run()[0]
        self.assertEqual(status(data, "policy-file")["status"], "ok")
        self.assertEqual(status(data, "policy-source")["status"], "ok")
        self.assertIn("advisory", status(data, "policy-source")["detail"])
        fallback = run({"EIP_SS_POLICY_SOURCE": "head-fallback"})[0]
        self.assertEqual(status(fallback, "policy-source")["status"], "attention")
        self.assertEqual(status(fallback, "policy-file")["status"], "attention")  # no file in the empty workspace
        head_gating = run({"EIP_SS_POLICY_SOURCE": "head", "EIP_SS_ADVISORY_ONLY": "false"})[0]
        self.assertEqual(status(head_gating, "policy-source")["status"], "attention")
        self.assertIn("gating", status(head_gating, "policy-source")["detail"])
        head_advisory = run({"EIP_SS_POLICY_SOURCE": "head"})[0]
        self.assertEqual(status(head_advisory, "policy-source")["status"], "ok")

    def test_policy_file_present_in_head_workspace(self):
        with tempfile.TemporaryDirectory() as tmp:
            (Path(tmp) / ".github/eip").mkdir(parents=True)
            (Path(tmp) / ".github/eip/policy.yml").write_text("x: 1\n")
            data = run({"EIP_SS_POLICY_SOURCE": "head", "EIP_SS_WORKSPACE": tmp})[0]
            # run() overrides the workspace with its own temp dir, so check the absent case here and the present case below
            self.assertEqual(status(data, "policy-file")["status"], "attention")
        env = {"PATH": os.environ["PATH"], **BASE, "EIP_SS_POLICY_SOURCE": "head"}
        with tempfile.TemporaryDirectory() as tmp:
            (Path(tmp) / ".github/eip").mkdir(parents=True)
            (Path(tmp) / ".github/eip/policy.yml").write_text("x: 1\n")
            env.update(EIP_SS_WORKSPACE=tmp, EIP_SS_MD_PATH=os.path.join(tmp, "m"), EIP_SS_JSON_PATH=os.path.join(tmp, "j"))
            subprocess.run([sys.executable, "-I", str(SCRIPT)], env=env, check=True, capture_output=True, cwd=tmp)
            data = json.loads(Path(env["EIP_SS_JSON_PATH"]).read_text())
            self.assertEqual(status(data, "policy-file")["status"], "ok")

    def test_baseline(self):
        self.assertEqual(status(run()[0], "baseline")["status"], "not-used")
        self.assertEqual(status(run({"EIP_SS_USE_BASELINE": "true", "EIP_SS_BASELINE_FOUND": "true"})[0], "baseline")["status"], "ok")
        missing = status(run({"EIP_SS_USE_BASELINE": "true"})[0], "baseline")
        self.assertEqual(missing["status"], "attention")
        self.assertIn("publish-baseline", missing["fix"])
        self.assertEqual(status(run({"EIP_SS_USE_BASELINE": "true", "EIP_SS_EIP_REF": ""})[0], "baseline")["status"], "attention")
        self.assertIn("use-baseline", status(run({"EIP_SS_PUBLISH_BASELINE": "true"})[0], "baseline")["fix"])

    def test_ai(self):
        self.assertEqual(status(run(ai={"Enabled": False, "Status": "disabled"})[0], "ai-review")["status"], "not-used")
        self.assertEqual(status(run(ai={"Enabled": True, "Status": "completed", "Provider": "azure-openai"})[0], "ai-review")["status"], "ok")
        skipped = status(run({"EIP_SS_AI_KEYS": "openai"}, ai={"Enabled": True, "Status": "skipped", "Reason": "no-key"})[0], "ai-review")
        self.assertEqual(skipped["status"], "attention")
        self.assertIn("no-key", skipped["detail"])
        self.assertIn("openai", skipped["detail"])
        self.assertEqual(status(run()[0], "ai-review")["status"], "not-used")  # no run summary

    def test_ai_reports_key_presence_only(self):
        data, md, _ = run({"EIP_SS_AI_KEYS": "anthropic,bogus", "AZURE_AI_KEY": "sk-secret-value", "OPENAI_API_KEY": "sk-secret-value"},
                          ai={"Enabled": False, "Status": "disabled"})
        self.assertIn("anthropic", status(data, "ai-review")["detail"])
        self.assertNotIn("sk-secret-value", md + json.dumps(data))

    def test_org_policy(self):
        self.assertEqual(status(run()[0], "org-policy")["status"], "not-used")
        self.assertEqual(status(run({"EIP_SS_ORG_POLICY_REPO": "acme-co/policies", "EIP_SS_ORG_POLICY_SOURCE": "acme-co/policies@abc:eip/org-policy.yml"})[0], "org-policy")["status"], "ok")
        self.assertEqual(status(run({"EIP_SS_ORG_POLICY_REPO": "acme-co/policies"})[0], "org-policy")["status"], "attention")

    def test_version(self):
        verified = status(run()[0], "eip-version")
        self.assertEqual(verified["status"], "ok")
        self.assertIn("verified", verified["detail"])
        self.assertEqual(status(run({"EIP_SS_FETCH_OUTCOME": "failure"})[0], "eip-version")["status"], "attention")
        source = status(run({"EIP_SS_EIP_VERSION": "", "EIP_SS_FETCH_OUTCOME": ""})[0], "eip-version")
        self.assertEqual(source["status"], "ok")
        self.assertIn("Built from source", source["detail"])
        branch = status(run({"EIP_SS_EIP_VERSION": "", "EIP_SS_EIP_REF": "master"})[0], "eip-version")
        self.assertEqual(branch["status"], "attention")
        self.assertEqual(status(run({"EIP_SS_EIP_VERSION": "", "EIP_SS_EIP_REF": ""})[0], "eip-version")["status"], "attention")

    def test_attention_count(self):
        data, _, out = run({"EIP_SS_SARIF_OUTCOME": "failure", "EIP_SS_POLICY_SOURCE": "head-fallback"})
        self.assertEqual(data["needsAttention"], 3)  # sarif, policy file (absent), policy source
        self.assertIn("needs-attention=3", out)


class Escaping(unittest.TestCase):
    def test_values_are_escaped(self):
        evil = "<img src=x onerror=1>[a](https://example.test)|`@acme-co`\n# h"
        data, md, _ = run({"EIP_SS_EIP_VERSION": evil, "EIP_SS_ORG_POLICY_REPO": "acme-co/p", "EIP_SS_ORG_POLICY_SOURCE": evil,
                           "EIP_SS_POLICY_PATH": evil, "EIP_SS_POLICY_SOURCE": "head-fallback"},
                          ai={"Enabled": True, "Status": "failed", "Reason": evil, "Provider": evil})
        for needle in ("<img", "](https://example.test)", "@acme-co", "\n# h"):
            self.assertNotIn(needle, md)
        self.assertIn("&lt;img", md)
        # only the structural tags of the block itself are present
        tags = set(re.findall(r"</?[a-z]+>", md))
        self.assertTrue(tags <= {"<details>", "</details>", "<summary>", "</summary>"}, tags)
        # every table row keeps five cells
        for line in md.splitlines():
            if line.startswith("| ") and not line.startswith("| Check"):
                self.assertEqual(len(re.findall(r"(?<!\\)\|", line)), 6, line)

    def test_long_values_are_capped(self):
        data, md, _ = run({"EIP_SS_EIP_VERSION": "v" * 5000})
        self.assertLess(len(md), 6000)


class DocsLinks(unittest.TestCase):
    def test_every_row_anchor_is_a_heading_of_the_troubleshooting_page(self):
        data = run()[0]
        headings = {re.sub(r"[^a-z0-9 -]", "", h.lower()).replace(" ", "-") for h in re.findall(r"^#{2,4} (.+)$", WIKI, re.M)}
        for r in data["rows"]:
            anchor = r["docs"].split("#", 1)[1]
            self.assertIn(anchor, headings, r["id"])


if __name__ == "__main__":
    unittest.main()
