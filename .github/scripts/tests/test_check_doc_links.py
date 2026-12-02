"""Tests for .github/scripts/check-doc-links.py (relative links and anchors)."""
import importlib.util
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[1] / "check-doc-links.py"
spec = importlib.util.spec_from_file_location("check_doc_links", SCRIPT)
checker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checker)


class CheckDocLinksTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)

    def tearDown(self):
        self._tmp.cleanup()

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        return path

    def check(self, name):
        return checker.check_file((self.root / name), {})

    def test_slug_follows_github_rules(self):
        self.assertEqual(checker.slug("Ollama (local models)"), "ollama-local-models")
        self.assertEqual(checker.slug("The `ai.provider` key: a/b"), "the-aiprovider-key-ab")
        self.assertEqual(checker.slug("Failures and the audit block"), "failures-and-the-audit-block")

    def test_valid_links_and_anchors_pass(self):
        self.write("a.md", "# A\n\n## Part one\n\n## Part one\n")
        self.write("b.md", "[x](a.md) [y](a.md#part-one) [z](a.md#part-one-1) [self](#b) [ext](https://example.com/x)\n\n# B\n")
        self.assertEqual(self.check("b.md"), [])

    def test_missing_file_and_anchor_are_reported(self):
        self.write("a.md", "# A\n")
        self.write("b.md", "[x](nope.md)\n[y](a.md#missing)\n[z](#absent)\n")
        problems = self.check("b.md")
        self.assertEqual(len(problems), 3)
        self.assertIn("missing file nope.md", problems[0])
        self.assertIn("'#missing'", problems[1])
        self.assertIn("'#absent'", problems[2])

    def test_code_fences_and_inline_code_are_ignored(self):
        self.write("b.md", "```\n[x](nope.md)\n```\n\nInline `[y](nope.md)` text.\n")
        self.assertEqual(self.check("b.md"), [])

    def test_directory_and_non_markdown_targets(self):
        (self.root / "images").mkdir()
        (self.root / "images" / "p.png").write_bytes(b"x")
        self.write("b.md", "![p](images/p.png) [d](images/) [t](images/q.png)\n")
        problems = self.check("b.md")
        self.assertEqual(len(problems), 1)
        self.assertIn("images/q.png", problems[0])

    def test_reference_definitions_are_checked(self):
        self.write("a.md", "# A\n\n## Part\n")
        self.write("b.md", "See [x][one], [y][two] and [z][three].\n\n[one]: a.md#part\n[two]: <nope.md>\n[three]: a.md#absent \"Title\"\n[four]: https://example.com/x\n[^1]: a footnote, not a link\n")
        problems = self.check("b.md")
        self.assertEqual(len(problems), 2)
        self.assertIn("missing file nope.md", problems[0])
        self.assertIn("'#absent'", problems[1])


if __name__ == "__main__":
    unittest.main()
