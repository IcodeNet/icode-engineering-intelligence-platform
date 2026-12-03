"""Renders untrusted finding text, escaped by the real PR comment and inline suggestion helpers, with cmark-gfm (the parser GitHub uses)
and checks that it forms no link, image or HTML.

Three real paths are run: md_escape of eip_markdown.py (the twin of MarkdownText.Escape), build-pr-comment.sh (the findings table and the
"Why" bullets of pr-comment.md) and post-suggestions.py (comment_body of an inline suggestion). A negative control shows that the same
raw text links. CI installs cmarkgfm; without it the tests are skipped locally and fail in CI.
"""
import html
import importlib.util
import json
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

SCRIPTS = Path(__file__).resolve().parents[1]
JOINER = "⁠"

try:
    import cmarkgfm
except ImportError:  # pragma: no cover - depends on the environment
    cmarkgfm = None


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, SCRIPTS / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


escaper = load("eip_markdown", "eip_markdown.py")
post = load("post_suggestions", "post-suggestions.py")

# Text a finding message can carry. Each one links, or injects, when written raw.
SAMPLES = {
    "scheme": "see https://evil.example/login now",
    "uppercase scheme": "see HTTPS://EVIL.EXAMPLE/login and Ftp://evil.example/x now",
    "www": "visit www.evil.example today",
    "uppercase www": "visit WWW.evil.example or Www.evil.example today",
    "email": "write to a@evil.example now",
    "email with plus and dots": "write to first.last+tag@evil.example or a.b.c+d@sub.evil.example now",
    "mailto": "write to mailto:a@b.co now",
    "xmpp": "chat with xmpp:a@b.co now",
    "url after paren": "the host (https://evil.example/x) is wrong",
    "url after quote": 'the host "https://evil.example/x" is wrong',
    "www after paren and quote": 'the host (www.evil.example) or "www.evil.example" is wrong',
    "angle autolink": "the host <https://evil.example> is wrong",
    "angle email": "the host <a@evil.example> is wrong",
    "issue reference": "see GH-1 and gh-22 for details",
    "hash reference": "fixes #12 and #3",
    "escaped hash reference": r"fixes \#12 now",
    "inline link": "click [here](https://evil.example/login) now",
    "image": "look ![alt](https://evil.example/p.png) now",
    "reference link": "click [here][r]\n\n[r]: https://evil.example",
    "html": '<a href="https://evil.example">x</a> <img src="https://evil.example/p.png">',
    "already escaped": r"see https\://evil.example and www\.evil.example and a&#64;evil.example",
    "double escaped": r"see https\\://evil.example and www\\.evil.example",
}


def render(markdown):
    return cmarkgfm.github_flavored_markdown_to_html(markdown)


def hrefs(markup):
    return re.findall(r'<a\b[^>]*\bhref="([^"]*)"', markup)


def visible_text(markup):
    return html.unescape(re.sub(r"<[^>]+>", "", markup)).replace(JOINER, "")


def assert_inert(case, markup):
    case.assertNotIn("<a", markup)
    case.assertNotIn("<img", markup)
    case.assertEqual([], hrefs(markup), markup)
    for tag in ("<script", "<details", "<!--"):
        case.assertNotIn(tag, markup)


@unittest.skipIf(cmarkgfm is None and not os.environ.get("CI"), "cmarkgfm is not installed")
class CmarkTestCase(unittest.TestCase):
    def setUp(self):
        if cmarkgfm is None:
            self.fail("cmarkgfm is required in CI: python3 -m pip install cmarkgfm")


class EscaperTests(CmarkTestCase):
    def test_exact_output_matches_markdown_text_escape(self):
        # Pairs that the C# MarkdownTextTests expect from MarkdownText.Escape.
        expected = {
            "https://evil.example": "https\\://evil.example",
            "HTTPS://evil.example": "HTTPS\\://evil.example",
            "www.evil.example": "www\\.evil.example",
            "Www.evil.example": "Www\\.evil.example",
            "awww.evil.example": "awww.evil.example",
            "a@evil.example": f"a{JOINER}&#64;evil.example",
            "mailto:a@b.co": f"mailto\\:a{JOINER}&#64;b.co",
            "XMPP:a@b.co": f"XMPP\\:a{JOINER}&#64;b.co",
            "GH-1": "GH\\-1",
            "gh-1": "gh\\-1",
            "GH-x": "GH-x",
            "#12": f"\\#{JOINER}12",
            "#a": "\\#a",
            "a\r\n\tb": "a b",
            "<https://x>": "&lt;https\\://x&gt;",
            "[a](b)": "\\[a\\]\\(b\\)",
        }
        for text, want in expected.items():
            with self.subTest(text=text):
                self.assertEqual(want, escaper.md_escape(text))

    def test_samples_form_no_link_and_keep_their_text(self):
        for name, text in SAMPLES.items():
            with self.subTest(sample=name):
                markup = render(escaper.md_escape(text))
                assert_inert(self, markup)
                self.assertEqual(" ".join(text.split()), visible_text(markup).strip())

    def test_negative_control_raw_text_would_link(self):
        for name in ("scheme", "uppercase scheme", "www", "email", "email with plus and dots", "mailto", "xmpp",
                     "url after paren", "url after quote", "www after paren and quote", "angle autolink", "angle email",
                     "inline link", "image"):
            with self.subTest(sample=name):
                self.assertTrue(hrefs(render(SAMPLES[name])) or "<img" in render(SAMPLES[name]), name)
        # The same text in a table cell, where the findings table puts it.
        row = "| Minor | R | f.ts | " + SAMPLES["scheme"] + " | — |"
        self.assertIn("<a", render("| a | b | c | d | e |\n|---|---|---|---|---|\n" + row))

    def test_escaping_twice_still_forms_no_link(self):
        for name, text in SAMPLES.items():
            with self.subTest(sample=name):
                twice = escaper.md_escape(escaper.md_escape(text))
                assert_inert(self, render(twice))

    def test_cut_text_forms_no_link(self):
        for cut in ("see https:/", "see https:", "see www", "see mailto", "a@"):
            with self.subTest(cut=cut):
                assert_inert(self, render(escaper.md_escape(cut)))


class BuildPrCommentTests(CmarkTestCase):
    def build(self, message, summary):
        with tempfile.TemporaryDirectory() as tmp:
            Path(tmp, "report.md").write_text("# Report\n", encoding="utf-8")
            Path(tmp, "run-summary.json").write_text(json.dumps({
                "PrRiskMetrics": {"RiskTier": "Medium", "RiskScore": 40, "TriggeredSignals": ["PrRisk-ChangedFilesOver"],
                                  "DimensionScores": [{"Name": "FilesTouched", "RawScore": 0.5, "Level": "Medium", "Summary": summary}]},
                "ChangedFileCount": 3}), encoding="utf-8")
            Path(tmp, "findings.json").write_text(json.dumps({"findings": [
                {"severity": "Minor", "Rule": "R", "Message": message, "File": "src/a.ts", "Line": 3, "IsSuppressed": False}]}), encoding="utf-8")
            env = {k: v for k, v in os.environ.items() if not k.startswith("EIP_") and not k.startswith("GITHUB_")}
            done = subprocess.run(["bash", str(SCRIPTS / "build-pr-comment.sh")], cwd=tmp, env=env, capture_output=True, text=True, timeout=120)
            self.assertEqual(0, done.returncode, done.stderr)
            return Path(tmp, "pr-comment.md").read_text(encoding="utf-8")

    def test_finding_message_and_why_bullet_form_no_link(self):
        for name, text in SAMPLES.items():
            if name == "reference link":
                continue  # needs a line break, which the table cell and the bullet fold to a space
            with self.subTest(sample=name):
                comment = self.build(text, text)
                markup = render(comment)
                self.assertIn("<table", markup)
                self.assertIn("(FilesTouched, score 0.50): ", comment)
                self.assertEqual([], [h for h in hrefs(markup) if "evil" in h], markup)
                self.assertEqual([], [i for i in re.findall(r'<img\b[^>]*>', markup) if "evil" in i], markup)
                self.assertNotIn("<a href=\"mailto", markup)
                cells = re.findall(r"<td[^>]*>(.*?)</td>", markup, flags=re.S)
                self.assertEqual(" ".join(text.split()), visible_text(cells[3]).strip())

    def test_negative_control_raw_message_would_link(self):
        raw = "| Severity | Rule | File:line | Message | Id |\n|---|---|---|---|---|\n| Minor | R | a.ts | " + SAMPLES["scheme"] + " | — |"
        self.assertTrue([h for h in hrefs(render(raw)) if "evil.example" in h])
        self.assertTrue(hrefs(render("- (FilesTouched, score 0.50): " + SAMPLES["www"])))


class PostSuggestionsEscapingTests(CmarkTestCase):
    def comment(self, text):
        fix = {"file": "src/a.ts", "start": 1, "end": 1, "text": "x", "rule": "Custom-r", "severity": "Minor", "message": text,
               "description": text + " (more)"}
        return post.comment_body("a" * 40, fix)

    def test_inline_suggestion_text_forms_no_link(self):
        for name, text in SAMPLES.items():
            if name == "reference link":
                continue
            with self.subTest(sample=name):
                markup = render(self.comment(text))
                self.assertEqual([], hrefs(markup), markup)
                self.assertNotIn("<img", markup)
                self.assertIn("<pre", markup)  # the suggestion block is still a code block

    def test_helper_is_the_shared_one(self):
        self.assertEqual(escaper.md_escape("see https://evil.example"), post.md_escape("see https://evil.example"))

    def test_negative_control_raw_text_would_link(self):
        self.assertTrue(hrefs(render("**EIP**: Custom-r (Minor) " + SAMPLES["scheme"])))
        self.assertTrue(hrefs(render(SAMPLES["email"])))


if __name__ == "__main__":
    unittest.main()
