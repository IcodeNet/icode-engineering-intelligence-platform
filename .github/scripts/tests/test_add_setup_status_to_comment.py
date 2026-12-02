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


def run(comments, needs="2", body=BODY, link=False):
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
        out = subprocess.run([sys.executable, "-I", str(SCRIPT)], env=env, check=True, capture_output=True, text=True).stdout
        return (t / ("real.md" if link else "pr-comment.md")).read_text(), out


class FirstComment(unittest.TestCase):
    def test_first_comment_gets_the_block(self):
        text, _ = run([{"userType": "User", "body": "looks good"}])
        self.assertTrue(text.startswith(BODY.rstrip()))
        self.assertTrue(text.endswith(BLOCK))

    def test_existing_eip_comment_by_marker_or_legacy_signature(self):
        for existing in ({"userType": "Bot", "body": MARKER + " old"}, {"userType": "Bot", "body": "EIP Review Report"}):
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


if __name__ == "__main__":
    unittest.main()
