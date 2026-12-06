"""Offline tests for post-suggestions.py with a stub `gh`.

The stub records every call and every request body, and serves the list of existing review comments from a fixture.
Covered: one batched review with suggestion blocks, fork pull requests, the two opt-ins, the policy source, the head commit,
idempotency per head commit, fence escaping, the cap, secret and suppressed findings, escaping of finding text, a refused
batch, a read-only token and multi-line fixes.
"""

import contextlib
import importlib.util
import io
import json
import os
import stat
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("post_suggestions", HERE.parent / "post-suggestions.py")
post = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(post)

SHA = "a" * 40
OTHER_SHA = "b" * 40
REPO = "acme-co/acme-orders-web"

STUB = """#!/usr/bin/env bash
echo "$*" >> "$STUB_DIR/calls.log"
save() { # save <prefix>: the request body, numbered so tests read them in call order
  local n=$(( $(cat "$STUB_DIR/n" 2>/dev/null || echo 0) + 1 ))
  echo "$n" > "$STUB_DIR/n"
  cat > "$STUB_DIR/$1-$(printf '%03d' "$n").json"
}
case "$*" in
  *"--method POST"*"/reviews"*)
    save review
    if [[ -n "${STUB_REVIEW_FAIL:-}" ]]; then echo "$STUB_REVIEW_FAIL" >&2; exit 1; fi
    echo '{}' ;;
  *"--method POST"*"/comments"*)
    save comment
    if [[ -n "${STUB_COMMENT_FAIL:-}" ]]; then echo "HTTP 422" >&2; exit 1; fi
    echo '{}' ;;
  *"/comments"*)
    if [[ -n "${STUB_LIST_FAIL:-}" ]]; then echo "HTTP 500" >&2; exit 1; fi
    cat "$STUB_DIR/comments.json" ;;
  "api user"*)
    if [[ -n "${STUB_USER:-}" ]]; then echo "$STUB_USER"; else echo "HTTP 403: Resource not accessible by integration" >&2; exit 1; fi ;;
  *) echo "unexpected: $*" >&2; exit 1 ;;
esac
"""


def finding(rule="Custom-no-var", file="src/orders/total.ts", line=4, text="  let sum = 0;", **extra):
    item = {
        "Id": rule, "severity": "Minor", "Rule": rule, "Message": "Use let or const instead of var.", "File": file,
        "Category": "CustomRule", "Line": line, "IsSuppressed": False, "sourcePlugin": "CustomRules",
        "fix": {"startLine": line, "endLine": line, "replacementText": text, "description": "Use let."},
    }
    item.update(extra)
    return item


def document(findings, **extra):
    doc = {
        "schemaVersion": "1.4", "headSha": SHA, "policy": {"source": "base"}, "suggestions": {"enabled": True},
        "changedFiles": ["src/orders/total.ts", "src/orders/other.ts"], "findings": findings,
    }
    doc.update(extra)
    return doc


class PostSuggestionsTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)
        bin_dir = self.dir / "bin"
        bin_dir.mkdir()
        stub = bin_dir / "gh"
        stub.write_text(STUB)
        stub.chmod(stub.stat().st_mode | stat.S_IXUSR)
        (self.dir / "comments.json").write_text("[]")
        self.env = {
            "PATH": f"{bin_dir}{os.pathsep}{os.environ['PATH']}", "STUB_DIR": str(self.dir), "GITHUB_REPOSITORY": REPO,
            "EIP_HEAD_REPO": REPO, "EIP_PR_NUMBER": "7", "EIP_HEAD_SHA": SHA, "EIP_FINDINGS_PATH": str(self.dir / "findings.json"),
        }

    def run_script(self, doc, **env):
        (self.dir / "findings.json").write_text(json.dumps(doc))
        out = io.StringIO()
        with mock.patch.dict(os.environ, {**self.env, **env}, clear=False), contextlib.redirect_stdout(out):
            code = post.main()
        return code, out.getvalue()

    def put_comments(self, *items):
        """Existing review comments: (login, body) pairs, or a bare body for one written by the Actions bot."""
        listed = [{"user": {"login": i[0]}, "body": i[1]} if isinstance(i, tuple) else {"user": {"login": "github-actions[bot]"}, "body": i} for i in items]
        (self.dir / "comments.json").write_text(json.dumps(listed))

    def calls(self):
        log = self.dir / "calls.log"
        return log.read_text().splitlines() if log.exists() else []

    def reviews(self):
        return [json.loads(p.read_text()) for p in sorted(self.dir.glob("review-*.json"))]

    def comments(self):
        return [json.loads(p.read_text()) for p in sorted(self.dir.glob("comment-*.json"))]

    def test_posts_one_batched_review_with_a_suggestion_block(self):
        code, out = self.run_script(document([finding(), finding(rule="Custom-no-debugger", line=7, text="")]))
        self.assertEqual(code, 0)
        review = self.reviews()[0]
        self.assertEqual(len(self.reviews()), 1)
        self.assertEqual(review["commit_id"], SHA)
        self.assertEqual(review["event"], "COMMENT")
        self.assertIn(f"<!-- eip-suggestions:{SHA} -->", review["body"])
        first, second = review["comments"]
        self.assertEqual((first["path"], first["line"], first["side"]), ("src/orders/total.ts", 4, "RIGHT"))
        self.assertNotIn("start_line", first)
        self.assertIn("```suggestion\n  let sum = 0;\n```", first["body"])
        self.assertIn("<!-- eip-suggestion:" + SHA + ":", first["body"])
        # An empty replacement removes the line: an empty suggestion block.
        self.assertTrue(second["body"].endswith("```suggestion\n```"))
        self.assertIn("Posted 2 suggestions", out)
        self.assertEqual(self.comments(), [])

    def test_fork_pull_request_posts_nothing_and_calls_nothing(self):
        code, out = self.run_script(document([finding()]), EIP_HEAD_REPO="someone/acme-orders-web")
        self.assertEqual((code, self.calls()), (0, []))
        self.assertIn("does not come from this repository", out)

    def test_unknown_head_repository_is_treated_as_a_fork(self):
        code, _ = self.run_script(document([finding()]), EIP_HEAD_REPO="")
        self.assertEqual((code, self.calls()), (0, []))

    def test_policy_must_enable_suggestions(self):
        for doc in (document([finding()], suggestions=None), document([finding()], suggestions={"enabled": False}),
                    document([finding()], suggestions={"enabled": "true"})):
            code, out = self.run_script(doc)
            self.assertEqual((code, self.calls()), (0, []))
            self.assertIn("review.suggestions.enabled is not true", out)

    def test_policy_must_come_from_the_base_commit(self):
        for source in ("head", "head-fallback", None):
            code, out = self.run_script(document([finding()], policy={"source": source}))
            self.assertEqual((code, self.calls()), (0, []))
            self.assertIn("not read from the base commit", out)

    def test_head_commit_must_match_the_event(self):
        code, out = self.run_script(document([finding()], headSha=OTHER_SHA))
        self.assertEqual((code, self.calls()), (0, []))
        self.assertIn("another head commit", out)

    def test_missing_or_broken_findings_file(self):
        out = io.StringIO()
        with mock.patch.dict(os.environ, {**self.env, "EIP_FINDINGS_PATH": str(self.dir / "none.json")}), contextlib.redirect_stdout(out):
            self.assertEqual(post.main(), 0)
        (self.dir / "findings.json").write_text("{not json")
        with mock.patch.dict(os.environ, self.env), contextlib.redirect_stdout(out):
            self.assertEqual(post.main(), 0)
        self.assertEqual(self.calls(), [])

    def test_rerun_for_the_same_head_commit_posts_nothing(self):
        doc = document([finding()])
        self.run_script(doc)
        posted = self.reviews()[0]["comments"][0]["body"]
        self.assertEqual(len(self.reviews()), 1)
        self.put_comments("unrelated comment", posted)
        code, out = self.run_script(doc)
        self.assertEqual(code, 0)
        self.assertEqual(len(self.reviews()), 1)
        self.assertIn("already on the pull request", out)

    def test_marker_of_another_commit_does_not_block_a_new_review(self):
        self.run_script(document([finding()]))
        old = self.reviews()[0]["comments"][0]["body"].replace(SHA, OTHER_SHA)
        self.put_comments(old)
        self.run_script(document([finding()]))
        self.assertEqual(len(self.reviews()), 2)

    def test_only_new_fixes_are_posted_on_a_partial_rerun(self):
        self.run_script(document([finding()]))
        posted = self.reviews()[0]["comments"][0]["body"]
        self.put_comments(posted)
        self.run_script(document([finding(), finding(rule="Custom-other", file="src/orders/other.ts", line=2, text="x")]))
        second = self.reviews()[1]
        self.assertEqual([c["path"] for c in second["comments"]], ["src/orders/other.ts"])

    def test_a_marker_in_another_users_comment_does_not_suppress_the_suggestion(self):
        doc = document([finding()])
        self.run_script(doc)
        posted = self.reviews()[0]["comments"][0]["body"]
        self.put_comments(("some-author", posted))
        self.run_script(doc)
        self.assertEqual(len(self.reviews()), 2)

    def test_a_marker_below_the_first_line_of_a_bot_comment_does_not_count(self):
        doc = document([finding()])
        self.run_script(doc)
        marker = self.reviews()[0]["comments"][0]["body"].split("\n", 1)[0]
        self.put_comments("<!-- eip-suggestion:" + SHA + ":ffffffffffffffff -->\n\n```suggestion\n" + marker + "\n```")
        self.run_script(doc)
        self.assertEqual(len(self.reviews()), 2)

    def test_a_marker_from_the_tokens_user_counts_as_the_bots(self):
        doc = document([finding()])
        self.run_script(doc)
        posted = self.reviews()[0]["comments"][0]["body"]
        self.put_comments(("acme-review-bot", posted))
        code, out = self.run_script(doc, STUB_USER="acme-review-bot")
        self.assertEqual(len(self.reviews()), 1)
        self.assertIn("already on the pull request", out)

    def test_existing_comments_that_cannot_be_listed_post_nothing(self):
        code, out = self.run_script(document([finding()]), STUB_LIST_FAIL="1")
        self.assertEqual((code, self.reviews()), (0, []))
        self.assertIn("could not be read", out)

    def test_fence_is_longer_than_any_backtick_run_in_the_text(self):
        for text, fence in (("a ``` b", "````"), ("x\n````\ny", "`````"), ("plain `code`", "```"), ("`", "```")):
            for stale in self.dir.glob("review-*.json"):
                stale.unlink()
            self.run_script(document([finding(text=text)]))
            body = self.reviews()[0]["comments"][0]["body"]
            self.assertIn(f"\n{fence}suggestion\n{text}\n{fence}", body)
            # No line of the text, outside the opening and closing fence, is a run of backticks as long as the fence.
            inner = body.split(f"{fence}suggestion\n", 1)[1].rsplit(f"\n{fence}", 1)[0]
            self.assertEqual(inner, text)
            self.assertNotIn(fence, inner)

    def test_block_text_cannot_inject_through_other_markdown(self):
        self.run_script(document([finding(Message="@acme-co/owners <img src=x> [link](https://example.test) `tick`", text="ok")]))
        body = self.reviews()[0]["comments"][0]["body"]
        self.assertIn("&#64;acme-co/owners", body)
        self.assertIn("&lt;img src=x&gt;", body)
        self.assertNotIn("@acme-co", body)
        self.assertNotIn("<img", body)
        self.assertIn("\\[link\\]\\(https\\://example.test\\)", body)

    def test_cap_limits_the_review_and_says_how_many_were_left_out(self):
        findings = [finding(rule=f"Custom-r{i}", line=i + 1, text=f"line {i}") for i in range(25)]
        self.run_script(document(findings))
        review = self.reviews()[0]
        self.assertEqual(len(review["comments"]), 20)
        self.assertIn("5 more fixes not shown", review["body"])
        self.assertEqual([c["line"] for c in review["comments"]], list(range(1, 21)))

    def test_cap_can_be_lowered_but_not_raised(self):
        findings = [finding(rule=f"Custom-r{i}", line=i + 1, text=f"line {i}") for i in range(30)]
        self.run_script(document(findings), EIP_MAX_SUGGESTIONS="3")
        self.assertEqual(len(self.reviews()[0]["comments"]), 3)
        for stale in self.dir.glob("review-*.json"):
            stale.unlink()
        self.run_script(document(findings), EIP_MAX_SUGGESTIONS="500")
        self.assertEqual(len(self.reviews()[0]["comments"]), 20)

    def test_suppressed_and_secret_findings_get_no_suggestion(self):
        findings = [
            finding(rule="Custom-suppressed", line=1, IsSuppressed=True),
            finding(rule="SecretScan", line=2, text="const key = 'x';", sourcePlugin="SecretScan"),
            finding(rule="Custom-on-secret-line", line=3, text="line with a secret"),
            {"Id": "SecretScan-token", "Rule": "SecretScan", "File": "src/orders/total.ts", "Line": 3, "IsSuppressed": True, "sourcePlugin": "SecretScan"},
            finding(rule="Custom-in-secret-file", file="src/orders/other.ts", line=5, text="x"),
            {"Id": "SecretScan-file", "Rule": "SecretScan", "File": "src/orders/other.ts", "sourcePlugin": "SecretScan"},
            finding(rule="Custom-ok", line=9, text="fine"),
        ]
        self.run_script(document(findings))
        comments = self.reviews()[0]["comments"]
        self.assertEqual([(c["path"], c["line"]) for c in comments], [("src/orders/total.ts", 9)])

    def test_an_ingested_secret_finding_guards_its_line_like_secretscan(self):
        findings = [
            finding(rule="gitleaks.generic-api-key", line=4, text="const key = 'x';", sourcePlugin="SarifIngest", secret=True),
            finding(rule="Custom-on-secret-line", line=4, text="same line"),
            finding(rule="deps.DEP-0001", line=5, text="ordinary ingested finding", sourcePlugin="SarifIngest"),
            finding(rule="Custom-ok", line=9, text="fine"),
        ]
        self.run_script(document(findings))
        comments = self.reviews()[0]["comments"]
        self.assertEqual([c["line"] for c in comments], [5, 9])

    def test_malformed_fixes_and_files_outside_the_pull_request_are_skipped(self):
        bad = [
            finding(line=1, fix={"startLine": 0, "endLine": 0, "replacementText": "x"}),
            finding(line=2, fix={"startLine": 5, "endLine": 4, "replacementText": "x"}),
            finding(line=3, fix={"startLine": 3, "endLine": 3, "replacementText": 5}),
            finding(line=4, fix={"startLine": True, "endLine": True, "replacementText": "x"}),
            finding(line=5, text="\n".join(["l"] * 11)),
            finding(line=6, text="y" * 4001),
            finding(line=7, file="../outside.ts"),
            finding(line=8, file="/abs.ts"),
            finding(line=9, file="src/not/in/the/pr.ts"),
            finding(line=10, fix="not a map"),
            finding(line=11, text="good"),
        ]
        self.run_script(document(bad))
        self.assertEqual([c["line"] for c in self.reviews()[0]["comments"]], [11])

    def test_multi_line_fix_sets_start_line(self):
        item = finding(line=4, fix={"startLine": 4, "endLine": 6, "replacementText": "a\nb"})
        self.run_script(document([item]))
        comment = self.reviews()[0]["comments"][0]
        self.assertEqual((comment["start_line"], comment["line"], comment["start_side"]), (4, 6, "RIGHT"))
        self.assertIn("```suggestion\na\nb\n```", comment["body"])

    def test_overlapping_fixes_keep_the_first(self):
        first = finding(rule="Custom-a", line=4, fix={"startLine": 4, "endLine": 5, "replacementText": "a"})
        second = finding(rule="Custom-b", line=5, text="b")
        self.run_script(document([first, second]))
        self.assertEqual([c["line"] for c in self.reviews()[0]["comments"]], [5])
        self.assertIn("Custom-a", self.reviews()[0]["comments"][0]["body"])

    def test_refused_batch_falls_back_to_single_comments(self):
        code, out = self.run_script(document([finding(), finding(rule="Custom-b", line=8, text="z")]), STUB_REVIEW_FAIL="HTTP 422 line must be part of the diff")
        self.assertEqual(code, 0)
        singles = self.comments()
        self.assertEqual([c["line"] for c in singles], [4, 8])
        self.assertTrue(all(c["commit_id"] == SHA for c in singles))
        self.assertIn("posted 2 of 2", out)

    def test_read_only_token_is_a_notice_not_a_failure(self):
        code, out = self.run_script(document([finding()]), STUB_REVIEW_FAIL="HTTP 403: Resource not accessible by integration")
        self.assertEqual((code, self.comments()), (0, []))
        self.assertIn("cannot write pull requests", out)

    def test_other_errors_are_notices_too(self):
        code, out = self.run_script(document([finding()]), STUB_REVIEW_FAIL="HTTP 500")
        self.assertEqual((code, self.comments()), (0, []))
        self.assertIn("GitHub refused the review", out)

    def test_no_fixes_means_no_calls(self):
        item = finding()
        del item["fix"]
        code, out = self.run_script(document([item]))
        self.assertEqual((code, self.calls()), (0, []))
        self.assertIn("No finding carries a fix", out)

    def test_suggestion_block_helper(self):
        self.assertEqual(post.suggestion_block("a"), "```suggestion\na\n```")
        self.assertEqual(post.suggestion_block(""), "```suggestion\n```")
        self.assertEqual(post.suggestion_block("a\r\nb"), "```suggestion\na\nb\n```")
        # The line ending of the file is not recorded, so the block always uses line feeds.
        self.assertNotIn("\r", post.suggestion_block("let a = 1;\r"))
        self.assertEqual(post.suggestion_block("```"), "````suggestion\n```\n````")


if __name__ == "__main__":
    unittest.main()
