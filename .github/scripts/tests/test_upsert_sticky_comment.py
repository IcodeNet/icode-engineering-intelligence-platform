"""Tests for the comment key: the marker of the sticky comment and the lookup of each review's own comment.

upsert-sticky-comment.js (the "Upsert sticky PR comment" step) runs with node and a stub of the github-script objects; the
JavaScript tests are skipped when node is not installed. The marker rule is checked against eip_comment_marker.py and
build-pr-comment.sh, and the wiring of the comment-key input against eip-pr-review.yml.
"""
import importlib.util
import json
import os
import pathlib
import shutil
import subprocess
import tempfile
import unittest

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[3]
SCRIPTS = ROOT / ".github" / "scripts"
SCRIPT = SCRIPTS / "upsert-sticky-comment.js"
WORKFLOW = ROOT / ".github" / "workflows" / "eip-pr-review.yml"
NODE = shutil.which("node")
DEFAULT = "<!-- REVIEW_HOST_REPORT -->"

SPEC = importlib.util.spec_from_file_location("eip_comment_marker", SCRIPTS / "eip_comment_marker.py")
marker_module = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(marker_module)

VALID = ["", "self-test", "A-9", "x" * 40]
INVALID = ["a b", "a\n", "-->", "x" * 41, "café", "a_b", "a:b", "<!--"]

DRIVER = """
const upsert = require(process.argv[1]);
const input = JSON.parse(process.argv[2]);
const calls = [];
const listComments = function listComments() {};
const github = {
  rest: { issues: {
    listComments,
    updateComment: async (p) => { calls.push(["update", p.comment_id, p.body]); },
    createComment: async (p) => { calls.push(["create", p.issue_number, p.body]); },
    deleteComment: async (p) => { calls.push(["delete", p.comment_id]); },
  } },
  paginate: async () => input.comments,
};
const context = { repo: { owner: "acme-co", repo: "acme-orders-web" },
                  payload: { pull_request: { number: 42, head: { repo: { fork: false } } } } };
upsert({ github, context, core: {}, key: input.key, bodyPath: input.bodyPath })
  .then((action) => console.log(JSON.stringify({ action, calls })))
  .catch((err) => { console.log(JSON.stringify({ error: err.message, calls })); });
"""

MARKERS = """
const { markerFor } = require(process.argv[1]);
const out = JSON.parse(process.argv[2]).map((k) => { try { return markerFor(k); } catch (e) { return null; } });
console.log(JSON.stringify(out));
"""


# The comment rule of EIP 1.7.0, copied unchanged from .github/workflows/eip-pr-review.yml at the v1.7.0 tag commit
# ee6d29104b661cd4f525cf352383602bd8030d89 (lines 1204, 1205 and 1234). That release cannot change, and a review that pins it
# runs next to the self-test, so a keyed comment must not match it.
V170_SOURCE_SHA = "ee6d29104b661cd4f525cf352383602bd8030d89"
V170_IS_EIP = """
const marker = "<!-- REVIEW_HOST_REPORT -->";
const legacySignature = "EIP Review Report";
const isEip = (c) => c.body && (c.body.includes(marker) || (c.user && c.user.type === "Bot" && c.body.includes(legacySignature)));
const comments = JSON.parse(process.argv[1]);
console.log(JSON.stringify(comments.map((c) => !!isEip(c))));
"""

# A report.md as the Review Host writes it: the title line "# EIP Review Report" (ArtifactWriter.cs) and sections below.
REPORT = ("# EIP Review Report\n\n**Gate:** passed\n\n<details>\n<summary><strong>Findings (1)</strong></summary>\n\n"
          "- **Minor** `PrRisk` src/orders/view.tsx:12: Hotspot detected.\n\n</details>\n")


def bot(cid, body):
    return {"id": cid, "user": {"login": "github-actions[bot]", "type": "Bot"}, "body": body}


def human(cid, body):
    return {"id": cid, "user": {"login": "dev-user", "type": "User"}, "body": body}


def built_comment(key, report=REPORT):
    """The full comment body that build-pr-comment.sh writes for a report with this key."""
    with tempfile.TemporaryDirectory() as tmp:
        pathlib.Path(tmp, "report.md").write_text(report, encoding="utf-8")
        env = {"PATH": os.environ["PATH"], "EIP_COMMENT_KEY": key}
        subprocess.run(["bash", str(SCRIPTS / "build-pr-comment.sh")], cwd=tmp, env=env, check=True, capture_output=True)
        return pathlib.Path(tmp, "pr-comment.md").read_text(encoding="utf-8")


@unittest.skipUnless(NODE, "node is not installed")
class UpsertStickyCommentTests(unittest.TestCase):
    def run_script(self, comments, key="", marker=None):
        marker = marker or marker_module.marker(key)
        with tempfile.TemporaryDirectory() as tmp:
            body_path = pathlib.Path(tmp, "pr-comment.md")
            body_path.write_text(marker + "\n# Report\n<summary>What is EIP?</summary>\n", encoding="utf-8")
            done = subprocess.run([NODE, "-e", DRIVER, "--", str(SCRIPT), json.dumps({"comments": comments, "key": key, "bodyPath": str(body_path)})],
                                  capture_output=True, text=True, check=False)
        self.assertEqual(done.returncode, 0, done.stderr)
        return json.loads(done.stdout.strip().splitlines()[-1])

    def test_the_default_key_updates_the_comment_of_an_earlier_release(self):
        # An adopter with no comment key upgrades onto the comment that every earlier release wrote, and its text is unchanged.
        out = self.run_script([bot(20, DEFAULT + "\n# iCode Engineering Intelligence Platform (EIP) Report"), bot(30, DEFAULT + " later")])
        self.assertEqual(out["action"], "updated")
        self.assertEqual(out["calls"][0][:2], ["update", 20])
        self.assertTrue(out["calls"][0][2].startswith(DEFAULT + "\n"))
        self.assertEqual(out["calls"][1], ["delete", 30])

    def test_the_default_key_finds_the_oldest_layout_and_ignores_keyed_comments(self):
        out = self.run_script([bot(5, "<!-- REVIEW_HOST_REPORT:self-test -->\nx"), bot(9, "## EIP Review Report\nold layout")])
        self.assertEqual(out["calls"], [["update", 9, out["calls"][0][2]]])

    def test_a_key_updates_only_its_own_comment(self):
        out = self.run_script([bot(3, DEFAULT + "\nreleased review"), bot(4, "## EIP Review Report"),
                               bot(6, "<!-- REVIEW_HOST_REPORT:self-test-2 -->"), bot(8, "<!-- REVIEW_HOST_REPORT:self-test -->\nx")],
                              key="self-test")
        self.assertEqual([c[:2] for c in out["calls"]], [["update", 8]])
        self.assertTrue(out["calls"][0][2].startswith("<!-- REVIEW_HOST_REPORT:self-test -->\n"))

    def test_a_key_creates_its_comment_beside_the_default_one(self):
        out = self.run_script([bot(3, DEFAULT + "\nreleased review")], key="self-test")
        self.assertEqual(out["action"], "created")
        self.assertEqual([c[:2] for c in out["calls"]], [["create", 42]])

    def test_a_body_without_the_marker_of_its_key_is_not_posted(self):
        out = self.run_script([], key="self-test", marker=DEFAULT)
        self.assertEqual((out["action"], out["calls"]), ("skipped", []))

    def test_an_invalid_key_fails_before_any_call(self):
        out = self.run_script([bot(3, DEFAULT)], key="a b", marker=DEFAULT)
        self.assertIn("comment key", out["error"])
        self.assertEqual(out["calls"], [])

    def test_the_default_review_leaves_a_real_keyed_comment_alone(self):
        keyed = built_comment("self-test")
        out = self.run_script([bot(5, keyed), bot(7, built_comment(""))])
        self.assertEqual([c[:2] for c in out["calls"]], [["update", 7]])
        out = self.run_script([bot(5, keyed)])
        self.assertEqual([c[:2] for c in out["calls"]], [["create", 42]])

    def test_a_keyed_review_leaves_a_real_default_comment_alone(self):
        out = self.run_script([bot(5, built_comment("")), bot(6, built_comment("other"))], key="self-test")
        self.assertEqual([c[:2] for c in out["calls"]], [["create", 42]])

    def test_a_person_quoting_a_marker_is_never_edited_or_deleted(self):
        for key in ("", "self-test"):
            quoted = human(2, marker_module.marker(key) + "\nI copied the EIP Review Report here.")
            out = self.run_script([quoted, bot(9, marker_module.marker(key) + "\nx")], key=key)
            self.assertEqual([c[:2] for c in out["calls"]], [["update", 9]], key)
            self.assertNotIn(["delete", 2], out["calls"])

    def test_a_bot_comment_that_only_quotes_the_marker_is_not_taken(self):
        out = self.run_script([bot(2, "see " + DEFAULT), {"id": 3, "user": {"login": "other-app[bot]", "type": "Bot"}, "body": DEFAULT}])
        self.assertEqual([c[:2] for c in out["calls"]], [["create", 42]])

    def test_eip_1_7_0_does_not_claim_a_keyed_comment(self):
        keyed, default = built_comment("self-test"), built_comment("")
        self.assertNotIn(marker_module.LEGACY_SIGNATURE, keyed)
        self.assertIn("# EIP review (self-test)", keyed)
        comments = [bot(1, keyed), bot(2, default), bot(3, REPORT)]
        done = subprocess.run([NODE, "-e", V170_IS_EIP, "--", json.dumps(comments)], capture_output=True, text=True, check=True)
        # The keyed comment is not EIP 1.7.0's; its own comment and an oldest-layout comment are (the rule is unchanged).
        self.assertEqual(json.loads(done.stdout), [False, True, True], V170_SOURCE_SHA)

    def test_eip_1_7_0_does_not_claim_a_keyed_comment_whose_report_names_a_marker_file(self):
        # A pull request can add a file named after a marker; report.md writes the path as a code span that keeps "<".
        report = REPORT.replace("src/orders/view.tsx", "`<!-- REVIEW_HOST_REPORT -->.cs` and `<!-- REVIEW_HOST_REPORT:other -->.cs`")
        keyed = built_comment("self-test", report)
        self.assertTrue(keyed.startswith("<!-- REVIEW_HOST_REPORT:self-test -->\n"))
        self.assertEqual(keyed.count(marker_module.MARKER_PREFIX), 1)
        self.assertIn("&lt;!-- REVIEW_HOST_REPORT -->.cs", keyed)
        done = subprocess.run([NODE, "-e", V170_IS_EIP, "--", json.dumps([bot(1, keyed)])], capture_output=True, text=True, check=True)
        self.assertEqual(json.loads(done.stdout), [False], V170_SOURCE_SHA)
        # The default comment is left as it is.
        self.assertIn("`<!-- REVIEW_HOST_REPORT -->.cs`", built_comment("", report))

    def test_javascript_and_python_build_the_same_markers(self):
        keys = VALID + INVALID
        done = subprocess.run([NODE, "-e", MARKERS, "--", str(SCRIPT), json.dumps(keys)], capture_output=True, text=True, check=True)
        expected = [marker_module.marker(k) if marker_module.valid_key(k) else None for k in keys]
        self.assertEqual(json.loads(done.stdout), expected)


class MarkerRuleTests(unittest.TestCase):
    def test_python_markers(self):
        self.assertEqual(marker_module.marker(""), DEFAULT)
        self.assertEqual(marker_module.marker("self-test"), "<!-- REVIEW_HOST_REPORT:self-test -->")
        for key in INVALID:
            self.assertFalse(marker_module.valid_key(key), repr(key))
            with self.assertRaises(ValueError):
                marker_module.marker(key)

    def test_the_default_comment_text_is_unchanged(self):
        self.assertIn("# EIP Review Report", built_comment(""))
        self.assertEqual(marker_module.without_legacy_signature(REPORT, ""), REPORT)
        self.assertEqual(marker_module.without_legacy_signature(REPORT, "k").splitlines()[0], "# EIP review (k)")

    def test_no_marker_contains_another(self):
        markers = [marker_module.marker(k) for k in ("", "a", "a-b", "ab", "self-test")]
        for one in markers:
            for other in markers:
                if one != other:
                    self.assertNotIn(one, other)

    def test_build_pr_comment_builds_the_same_markers(self):
        for key in VALID + INVALID:
            with tempfile.TemporaryDirectory() as tmp:
                pathlib.Path(tmp, "report.md").write_text("# Report\n", encoding="utf-8")
                env = {"PATH": os.environ["PATH"], "EIP_COMMENT_KEY": key}
                done = subprocess.run(["bash", str(SCRIPTS / "build-pr-comment.sh")], cwd=tmp, env=env, capture_output=True, text=True, check=False)
                comment = pathlib.Path(tmp, "pr-comment.md")
                if marker_module.valid_key(key):
                    self.assertEqual(done.returncode, 0, done.stderr)
                    self.assertEqual(comment.read_text(encoding="utf-8").splitlines()[0], marker_module.marker(key))
                else:
                    self.assertNotEqual(done.returncode, 0, repr(key))
                    self.assertFalse(comment.exists(), repr(key))


class WorkflowWiringTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.text = WORKFLOW.read_text(encoding="utf-8")
        cls.doc = yaml.safe_load(cls.text)
        cls.steps = {s.get("name"): s for s in cls.doc["jobs"]["review"]["steps"]}

    def test_the_input_defaults_to_the_marker_of_earlier_releases(self):
        inputs = self.doc[True]["workflow_call"]["inputs"] if True in self.doc else self.doc["on"]["workflow_call"]["inputs"]
        self.assertEqual(inputs["comment-key"]["default"], "")
        self.assertEqual(inputs["comment-key"]["type"], "string")

    def test_the_key_is_validated_through_env_before_the_checkout(self):
        names = list(self.steps)
        step = self.steps["Validate comment-key"]
        self.assertLess(names.index("Validate comment-key"), names.index("Checkout PR merge ref"))
        self.assertEqual(step["env"]["EIP_COMMENT_KEY"], "${{ inputs.comment-key }}")
        self.assertNotIn("${{", step["run"])

    def test_every_step_that_builds_or_finds_the_comment_gets_the_key(self):
        self.assertEqual(self.steps["Prepare PR comment body"]["env"]["EIP_COMMENT_KEY"], "${{ inputs.comment-key }}")
        self.assertEqual(self.steps["Add Setup status to the first EIP comment on the pull request"]["env"]["EIP_SS_COMMENT_KEY"], "${{ inputs.comment-key }}")
        upsert = self.steps["Upsert sticky PR comment"]
        self.assertEqual(upsert["env"]["EIP_COMMENT_KEY"], "${{ inputs.comment-key }}")
        self.assertIn("upsert-sticky-comment.js", upsert["with"]["script"])
        self.assertNotIn("REVIEW_HOST_REPORT", upsert["with"]["script"])

    def test_the_validation_step_refuses_bad_keys(self):
        run = self.steps["Validate comment-key"]["run"]
        for key, engine, ok in [("", "bootstrap", True), ("self-test", "reviewhost", True), ("a b", "reviewhost", False),
                                ("a\n", "reviewhost", False), ("x" * 41, "reviewhost", False), ("self-test", "bootstrap", False)]:
            env = {"PATH": os.environ["PATH"], "EIP_COMMENT_KEY": key, "EIP_ENGINE": engine}
            done = subprocess.run(["bash", "-c", run], env=env, capture_output=True, text=True, check=False)
            self.assertEqual(done.returncode == 0, ok, (key, engine, done.stdout))


if __name__ == "__main__":
    unittest.main()
