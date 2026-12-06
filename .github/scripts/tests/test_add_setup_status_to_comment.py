"""Tests for add-setup-status-to-comment.py: the block goes into the first EIP comment of a pull request only."""
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / ".github/scripts/add-setup-status-to-comment.py"
MARKER = "<!-- REVIEW_HOST_REPORT -->"
BODY = MARKER + "\n## EIP\nWhat is EIP?\n"
BLOCK = "<!-- EIP_SETUP_STATUS -->\n<details>\n</details>\n"


def run(comments, needs="2", body=BODY, link=False, key=None):
    with tempfile.TemporaryDirectory() as tmp:
        t = Path(tmp)
        (t / "comments.json").write_text(json.dumps(comments))
        (t / "block.md").write_text(BLOCK)
        if link:
            (t / "real.md").write_text(body)
            (t / "pr-comment.md").symlink_to(t / "real.md")
        else:
            (t / "pr-comment.md").write_text(body)
        env = {"PATH": os.environ["PATH"], "EIP_SS_COMMENTS_PATH": str(t / "comments.json"), "EIP_SS_COMMENT_PATH": str(t / "pr-comment.md"),
               "EIP_SS_MD_PATH": str(t / "block.md"), "EIP_SS_NEEDS_ATTENTION": needs}
        if key is not None:
            env["EIP_SS_COMMENT_KEY"] = key
        out = subprocess.run([sys.executable, "-I", str(SCRIPT)], env=env, check=True, capture_output=True, text=True).stdout
        return (t / ("real.md" if link else "pr-comment.md")).read_text(), out


class FirstComment(unittest.TestCase):
    def test_first_comment_gets_the_block(self):
        text, _ = run([{"userType": "User", "body": "looks good"}])
        self.assertTrue(text.startswith(BODY.rstrip()))
        self.assertTrue(text.endswith(BLOCK))

    def test_existing_eip_comment_by_marker_or_legacy_signature(self):
        for existing in ({"userType": "Bot", "login": "github-actions[bot]", "body": MARKER + " old"}, {"userType": "Bot", "login": "github-actions[bot]", "body": "EIP Review Report"}):
            self.assertEqual(run([existing])[0], BODY)
        # a human quoting the legacy text is not an EIP comment
        self.assertTrue(run([{"userType": "User", "body": "EIP Review Report"}])[0].endswith(BLOCK))

    def test_nothing_needs_attention(self):
        self.assertEqual(run([], needs="0")[0], BODY)
        self.assertEqual(run([], needs="x")[0], BODY)

    def test_missing_marker_size_and_symlink(self):
        self.assertEqual(run([], body="no marker")[0], "no marker")
        big = MARKER + "x" * 59990
        self.assertEqual(run([], body=big)[0], big)
        self.assertEqual(run([], link=True)[0], BODY)


class CommentKey(unittest.TestCase):
    KEYED = "<!-- REVIEW_HOST_REPORT:self-test -->"
    KEYED_BODY = KEYED + "\n## EIP\nWhat is EIP?\n"

    def test_the_default_key_counts_the_comment_of_an_earlier_release(self):
        self.assertEqual(run([{"userType": "Bot", "login": "github-actions[bot]", "body": MARKER + " old"}], key="")[0], BODY)

    def test_a_keyed_review_counts_only_its_own_comment(self):
        # The comment of another review (default marker or the oldest layout) does not stop the first keyed comment.
        others = [{"userType": "Bot", "login": "github-actions[bot]", "body": MARKER + " released review"}, {"userType": "Bot", "login": "github-actions[bot]", "body": "EIP Review Report"}]
        text, _ = run(others, body=self.KEYED_BODY, key="self-test")
        self.assertTrue(text.endswith(BLOCK))
        self.assertEqual(run([{"userType": "Bot", "login": "github-actions[bot]", "body": self.KEYED + " old"}], body=self.KEYED_BODY, key="self-test")[0], self.KEYED_BODY)

    def test_a_default_review_ignores_a_keyed_comment(self):
        self.assertTrue(run([{"userType": "Bot", "login": "github-actions[bot]", "body": self.KEYED + " x"}], key="")[0].endswith(BLOCK))

    def test_the_body_must_carry_the_marker_of_its_key(self):
        self.assertEqual(run([], body=BODY, key="self-test")[0], BODY)

    def test_a_keyed_report_with_the_old_title_is_not_the_default_reviews_comment(self):
        # A keyed comment carries a marker, so the oldest-layout rule does not apply to it even if a title slipped through.
        keyed = {"userType": "Bot", "login": "github-actions[bot]", "body": self.KEYED + "\n# EIP Review Report\n"}
        self.assertTrue(run([keyed], key="")[0].endswith(BLOCK))

    def test_only_github_actions_comments_that_start_with_the_marker_count(self):
        for other in ({"userType": "User", "login": "dev-user", "body": MARKER + " quoted"},
                      {"userType": "Bot", "login": "other-app[bot]", "body": MARKER + " x"},
                      {"userType": "Bot", "login": "github-actions[bot]", "body": "quote: " + MARKER}):
            self.assertTrue(run([other], key="")[0].endswith(BLOCK), other)

    def test_an_invalid_key_adds_nothing(self):
        text, out = run([], key="a b")
        self.assertEqual(text, BODY)
        self.assertIn("comment key is not valid", out)


if __name__ == "__main__":
    unittest.main()
