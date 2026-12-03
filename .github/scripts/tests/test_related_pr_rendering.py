"""Renders the related pull request lines of report.md with cmark-gfm, the parser GitHub uses, and checks that a title forms no link.
The lines of fixtures/report-autolink-lines.json (kept equal to the code by AutolinkRenderingFixtureTests) cover finding messages, suggestions and file names.

The lines come from fixtures/related-pr-lines.json, which RelatedPullRequestsRenderingFixtureTests keeps equal to what the Review Host
writes, and from the expected section of golden case 48. Each line may hold one link only: the pull request link that the host builds.
CI installs cmarkgfm; without it, the test is skipped locally and fails in CI.
"""
import json
import os
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
FIXTURE = Path(__file__).resolve().parent / "fixtures" / "related-pr-lines.json"
GOLDEN = (ROOT / "review-host" / "src" / "ReviewHost.Tests" / "Golden" / "Cases"
          / "case-48-related-prs-ranked-by-shared-files" / "expected_related_prs.md")
AUTOLINK_FIXTURE = Path(__file__).resolve().parent / "fixtures" / "report-autolink-lines.json"
PULL_LINK = re.compile(r"^https://github\.com/acme-co/acme-orders-web/pull/[1-9][0-9]*$")

try:
    import cmarkgfm
except ImportError:  # pragma: no cover - depends on the environment
    cmarkgfm = None


def render(markdown):
    return cmarkgfm.github_flavored_markdown_to_html(markdown)


def hrefs(html):
    return re.findall(r'<a\b[^>]*\bhref="([^"]*)"', html)


@unittest.skipIf(cmarkgfm is None and not os.environ.get("CI"), "cmarkgfm is not installed")
class RelatedPullRequestRenderingTests(unittest.TestCase):
    def setUp(self):
        if cmarkgfm is None:
            self.fail("cmarkgfm is required in CI: python3 -m pip install cmarkgfm")

    def assert_only_the_pull_request_link(self, line, url=None):
        html = render(line)
        links = hrefs(html)
        self.assertEqual(1, html.count("<a"), html)
        self.assertEqual(1, len(links), html)
        if url is not None:
            self.assertEqual(url, links[0], html)
        self.assertRegex(links[0], PULL_LINK)
        for tag in ("<img", "<script", "<details", "</details", "<!--"):
            self.assertNotIn(tag, html)

    def test_fixture_titles_form_no_link(self):
        items = json.loads(FIXTURE.read_text(encoding="utf-8"))
        titles = " ".join(item["title"] for item in items)
        for needed in ("https://", "HTTPS://", "ftp://", "(www.", "[WWW.", "a@b.com", "mailto:", "xmpp:", "GH-5", "#12"):
            self.assertIn(needed, titles, needed)
        self.assertTrue(any(item["line"].find("https\\://evil.") >= 0 and "…" in item["line"] for item in items),
                        "a cut https:// title is covered")
        for item in items:
            with self.subTest(title=item["title"]):
                self.assert_only_the_pull_request_link(item["line"], item["url"])

    def test_golden_section_has_only_pull_request_links(self):
        lines = [l for l in GOLDEN.read_text(encoding="utf-8").splitlines() if l.startswith("- [#")]
        self.assertEqual(5, len(lines))
        for line in lines:
            with self.subTest(line=line):
                self.assert_only_the_pull_request_link(line)

    def test_unbroken_text_would_link(self):
        # The guard is real: the same text without the breaks forms links under the same parser.
        for text in ("https://example.invalid", "HTTPS://example.invalid", "ftp://example.invalid", "(www.example.invalid)",
                     "a&#64;b.com", "mailto:a&#64;b.com", "xmpp:a&#64;b.example", "https://⁠example.invalid"):
            with self.subTest(text=text):
                self.assertIn("<a", render(text))


    def test_finding_text_and_file_names_form_no_link(self):
        # Lines of report.md that carry a finding message, a suggestion and a file name, written by the shared MarkdownText.Escape.
        lines = json.loads(AUTOLINK_FIXTURE.read_text(encoding="utf-8"))
        joined = "\n".join(lines)
        for needed in ("someone\u2060&#64;example.com", "https\\://example.com", "www\\.example.com",
                       "`docs/someone@example.com.md`", "`docs/https://example.com.md`", "`docs/www.example.com.md`"):
            self.assertIn(needed, joined, needed)
        for line in lines:
            with self.subTest(line=line):
                html = render(line)
                self.assertNotIn("<a", html)
                self.assertEqual([], hrefs(html), html)

    def test_unescaped_finding_text_would_link(self):
        for text in ("contact someone@example.com", "see https://example.com", "or www.example.com"):
            with self.subTest(text=text):
                self.assertIn("<a", render(text))


if __name__ == "__main__":
    unittest.main()
