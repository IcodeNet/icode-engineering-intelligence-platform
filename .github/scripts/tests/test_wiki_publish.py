"""Tests for wiki-publish.py: link rewriting for the GitHub Wiki, the generated sidebar, and the sync that deletes pages
docs/wiki no longer has while leaving the wiki checkout's .git folder alone."""
import importlib.util
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / ".github" / "scripts" / "wiki-publish.py"
spec = importlib.util.spec_from_file_location("wiki_publish", SCRIPT)
wp = importlib.util.module_from_spec(spec)
spec.loader.exec_module(wp)

BASE = "https://github.com/acme-co/acme-orders-web"


class Repo:
    """A synthetic repository with docs/wiki pages, a doc, a folder and an image."""

    def __init__(self, root):
        self.root = Path(root)
        (self.root / "docs" / "wiki").mkdir(parents=True)
        (self.root / "docs" / "samples").mkdir()
        (self.root / "docs" / "images").mkdir()
        (self.root / "docs" / "quickstart.md").write_text("# Quickstart\n", encoding="utf-8")
        (self.root / "docs" / "images" / "flow.png").write_bytes(b"png")
        (self.root / "README.md").write_text("# acme-orders-web\n", encoding="utf-8")

    def page(self, name, text):
        (self.root / "docs" / "wiki" / name).write_text(text, encoding="utf-8")


class LinkRewriting(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.repo = Repo(self.tmp.name)
        self.links = wp.WikiLinks("docs/wiki", self.repo.root, {"Home", "FAQ", "Policy-cookbook"}, BASE, "master")

    def tearDown(self):
        self.tmp.cleanup()

    def rewrite(self, text):
        return self.links.rewrite(text)

    def test_a_link_to_another_wiki_page_drops_md(self):
        self.assertEqual(self.rewrite("See [FAQ](FAQ.md)."), "See [FAQ](FAQ).")
        self.assertEqual(self.rewrite("[FAQ](./FAQ.md)"), "[FAQ](FAQ)")
        self.assertEqual(self.rewrite("[FAQ](../wiki/FAQ.md)"), "[FAQ](FAQ)")

    def test_a_wiki_page_link_keeps_its_anchor(self):
        self.assertEqual(self.rewrite("[overlay](Policy-cookbook.md#how-the-overlay-works)"),
                         "[overlay](Policy-cookbook#how-the-overlay-works)")

    def test_a_link_to_another_repository_file_becomes_an_absolute_blob_link(self):
        self.assertEqual(self.rewrite("[Quickstart](../quickstart.md#3-add-a-policy)"),
                         f"[Quickstart]({BASE}/blob/master/docs/quickstart.md#3-add-a-policy)")
        self.assertEqual(self.rewrite("[README](../../README.md)"), f"[README]({BASE}/blob/master/README.md)")

    def test_a_link_to_a_folder_becomes_a_tree_link_and_an_image_a_raw_link(self):
        self.assertEqual(self.rewrite("[samples](../samples)"), f"[samples]({BASE}/tree/master/docs/samples)")
        self.assertEqual(self.rewrite("![flow](../images/flow.png)"), f"![flow]({BASE}/raw/master/docs/images/flow.png)")

    def test_a_markdown_file_in_docs_wiki_that_is_not_a_page_links_to_the_repository(self):
        self.assertEqual(self.rewrite("[gone](Missing.md)"), f"[gone]({BASE}/blob/master/docs/wiki/Missing.md)")

    def test_external_links_anchors_and_climbing_links_are_kept(self):
        for text in ("[site](https://example.com/a.md)", "[mail](mailto:team@example.com)", "[here](#booleans)",
                     "[out](../../../elsewhere.md)", "[net](//example.com/a.md)", "[query](?tab=readme)", "[pr](https://github.com/acme-co/acme-orders-web/pull/9)"):
            self.assertEqual(self.rewrite(text), text)

    def test_titles_and_angle_brackets_are_kept(self):
        self.assertEqual(self.rewrite('[FAQ](FAQ.md "Questions")'), '[FAQ](FAQ "Questions")')
        self.assertEqual(self.rewrite("[q](<../quickstart.md>)"), f"[q](<{BASE}/blob/master/docs/quickstart.md>)")

    def test_code_is_left_alone(self):
        text = "Write `[FAQ](FAQ.md)` like this:\n\n```markdown\n[FAQ](FAQ.md)\n```\n\nthen [FAQ](FAQ.md)."
        self.assertEqual(self.rewrite(text),
                         "Write `[FAQ](FAQ.md)` like this:\n\n```markdown\n[FAQ](FAQ.md)\n```\n\nthen [FAQ](FAQ).")

    def test_a_link_whose_text_is_code_is_rewritten(self):
        self.assertEqual(self.rewrite("[`FAQ.md`](FAQ.md) and [`policy`](../quickstart.md)"),
                         f"[`FAQ.md`](FAQ) and [`policy`]({BASE}/blob/master/docs/quickstart.md)")

    def test_several_links_on_one_line(self):
        self.assertEqual(self.rewrite("[a](FAQ.md) and [b](../quickstart.md)"),
                         f"[a](FAQ) and [b]({BASE}/blob/master/docs/quickstart.md)")


class LinkRewritingEdges(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.repo = Repo(self.tmp.name)
        self.warnings = []
        self.links = wp.WikiLinks("docs/wiki", self.repo.root, {"Home", "FAQ"}, BASE, "master", warn=self.warnings.append)

    def tearDown(self):
        self.tmp.cleanup()

    def rewrite(self, text):
        return self.links.rewrite(text)

    def test_a_fence_closes_only_on_the_same_character_and_at_least_the_same_length(self):
        text = "````\n```\n[a](FAQ.md)\n````\n[b](FAQ.md)"
        self.assertEqual(self.rewrite(text), "````\n```\n[a](FAQ.md)\n````\n[b](FAQ)")
        text = "~~~\n```\n[a](FAQ.md)\n~~~\n[b](FAQ.md)"
        self.assertEqual(self.rewrite(text), "~~~\n```\n[a](FAQ.md)\n~~~\n[b](FAQ)")
        text = "```\n``` not a close\n[a](FAQ.md)\n```\n[b](FAQ.md)"
        self.assertEqual(self.rewrite(text), "```\n``` not a close\n[a](FAQ.md)\n```\n[b](FAQ)")

    def test_an_indented_code_block_is_left_alone_but_an_indented_list_paragraph_is_not(self):
        text = "Text\n\n    [a](FAQ.md)\n\tb [b](FAQ.md)\n\n- item\n\n    [c](FAQ.md)\n\nAfter\n\n    [d](FAQ.md)"
        self.assertEqual(self.rewrite(text),
                         "Text\n\n    [a](FAQ.md)\n\tb [b](FAQ.md)\n\n- item\n\n    [c](FAQ)\n\nAfter\n\n    [d](FAQ.md)")

    def test_a_query_is_kept_with_the_anchor(self):
        self.assertEqual(self.rewrite("[q](../quickstart.md?plain=1#L3)"), f"[q]({BASE}/blob/master/docs/quickstart.md?plain=1#L3)")
        self.assertEqual(self.rewrite("[f](FAQ.md?x=1#top)"), "[f](FAQ?x=1#top)")

    def test_a_link_from_the_repository_root_is_read_as_github_reads_it(self):
        self.assertEqual(self.rewrite("[q](/docs/quickstart.md)"), f"[q]({BASE}/blob/master/docs/quickstart.md)")
        self.assertEqual(self.rewrite("[f](/docs/wiki/FAQ.md#a)"), "[f](FAQ#a)")
        self.assertEqual(self.rewrite("[r](/)"), f"[r]({BASE}/tree/master)")

    def test_a_page_name_in_another_letter_case_matches_with_a_warning(self):
        self.assertEqual(self.rewrite("[f](faq.md)"), "[f](FAQ)")
        self.assertEqual(len(self.warnings), 1)
        self.assertIn("faq.md", self.warnings[0])
        self.rewrite("[f](FAQ.md)")
        self.assertEqual(len(self.warnings), 1, "no warning when the case matches")

    def test_reference_definitions_are_rewritten(self):
        self.assertEqual(self.rewrite("See [the FAQ][faq].\n\n[faq]: FAQ.md#top"), "See [the FAQ][faq].\n\n[faq]: FAQ#top")
        self.assertEqual(self.rewrite('[q]: ../quickstart.md "Quickstart"'), f'[q]: {BASE}/blob/master/docs/quickstart.md "Quickstart"')
        self.assertEqual(self.rewrite("[q]: <../quickstart.md>"), f"[q]: <{BASE}/blob/master/docs/quickstart.md>")
        for text in ("[^1]: FAQ.md", "[x]: https://example.com/FAQ.md", "```\n[faq]: FAQ.md\n```", "Text\n\n    [faq]: FAQ.md"):
            self.assertEqual(self.rewrite(text), text)

    def test_code_written_with_two_or_more_backticks_is_left_alone(self):
        self.assertEqual(self.rewrite("Use ``[q](../quickstart.md)`` here"), "Use ``[q](../quickstart.md)`` here")
        self.assertEqual(self.rewrite("``a `[f](FAQ.md)` b`` then [f](FAQ.md)"), "``a `[f](FAQ.md)` b`` then [f](FAQ)")
        self.assertEqual(self.rewrite("```[f](FAQ.md)``` and [g](FAQ.md)"), "```[f](FAQ.md)``` and [g](FAQ)")
        # A run of backticks closes a span only when it is exactly as long as the opening run.
        self.assertEqual(self.rewrite("`a``[f](FAQ.md)`` b` [g](FAQ.md)"), "`a``[f](FAQ.md)`` b` [g](FAQ)")
        # Backticks that never close are plain text, so the link after them is rewritten.
        self.assertEqual(self.rewrite("unclosed `` [f](FAQ.md)"), "unclosed `` [f](FAQ)")

    def test_a_page_link_inside_angle_brackets_keeps_them(self):
        links = wp.WikiLinks("docs/wiki", self.repo.root, {"Home", "Release notes"}, BASE, "master", warn=self.warnings.append)
        self.assertEqual(links.rewrite("[r](<Release notes.md>)"), "[r](<Release notes>)")
        self.assertEqual(links.rewrite("[r](<Release notes.md#top>)"), "[r](<Release notes#top>)")
        self.assertEqual(links.rewrite("[r]: <Release notes.md>"), "[r]: <Release notes>")
        self.assertEqual(links.rewrite("[r](<../wiki/Home.md>)"), "[r](<Home>)")

    def test_a_fence_indented_four_spaces_in_a_list_item_is_a_known_limit(self):
        text = "1. Run it:\n\n    ```bash\n    [f](FAQ.md)\n    ```"
        self.assertEqual(self.rewrite(text), "1. Run it:\n\n    ```bash\n    [f](FAQ)\n    ```")

    def test_a_fence_indented_four_spaces_in_a_nested_list_item_is_a_known_limit(self):
        for indent in ("    ", "      "):
            text = f"- item\n  - nested\n\n{indent}```\n{indent}[f](FAQ.md)\n{indent}```"
            self.assertEqual(self.rewrite(text), text.replace("FAQ.md", "FAQ"), repr(indent))

    def test_a_fence_indented_four_spaces_outside_a_list_is_an_indented_code_block_and_kept(self):
        text = "Run it:\n\n    ```bash\n    [f](FAQ.md)\n    ```\n\n[g](FAQ.md)"
        self.assertEqual(self.rewrite(text), "Run it:\n\n    ```bash\n    [f](FAQ.md)\n    ```\n\n[g](FAQ)")

    def test_a_fence_indented_as_far_as_a_top_level_item_text_is_code(self):
        for text in ("- item\n\n  ```bash\n  [f](FAQ.md)\n  ```", "1. item\n\n   ```\n   [f](FAQ.md)\n   ```"):
            self.assertEqual(self.rewrite(text), text)

    def test_inline_code_across_a_line_break_is_a_known_limit_and_its_link_is_rewritten(self):
        self.assertEqual(self.rewrite("Use `code that\n[f](FAQ.md) ends` here"), "Use `code that\n[f](FAQ) ends` here")

    def test_an_escaped_backtick_is_a_known_limit_and_starts_inline_code(self):
        # The escaped backtick pairs with the next backtick on the line, so the real link between them is kept as written.
        text = "An escaped \\` backtick, then [f](FAQ.md) and `x`"
        self.assertEqual(self.rewrite(text), text)
        # With no later backtick on the line nothing pairs with it, so the link is rewritten.
        self.assertEqual(self.rewrite("An escaped \\` backtick, then [f](FAQ.md)"), "An escaped \\` backtick, then [f](FAQ)")

    def test_an_escaped_backtick_moves_the_pairing_of_later_backticks_so_a_later_link_is_kept(self):
        # The escaped backtick pairs with the opening backtick of `x`, so the closing one of `x` opens a span up to `y`.
        text = "An escaped \\` a, `x` then [f](FAQ.md) and `y`"
        self.assertEqual(self.rewrite(text), text)

    def test_inline_code_across_a_line_break_moves_the_pairing_so_a_later_link_is_kept(self):
        # The closing backtick of the span from the line before opens a span on this line, up to the backtick of `z`.
        text = "Use `code that\nends` here [f](FAQ.md) and `z`"
        self.assertEqual(self.rewrite(text), text)

    def test_a_reference_style_image_is_a_known_limit_and_gets_a_blob_link(self):
        self.assertEqual(self.rewrite("![flow][f]\n\n[f]: ../images/flow.png"),
                         f"![flow][f]\n\n[f]: {BASE}/blob/master/docs/images/flow.png")
        self.assertEqual(self.rewrite("![flow](../images/flow.png)"), f"![flow]({BASE}/raw/master/docs/images/flow.png)")

    def test_html_links_are_a_known_limit_and_left_as_written(self):
        text = '<a href="FAQ.md">FAQ</a> and <img src="../images/flow.png">'
        self.assertEqual(self.rewrite(text), text)


class PlanAndSidebar(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.repo = Repo(self.tmp.name)
        self.repo.page("Home.md", "# EIP wiki\n\n[FAQ](FAQ.md)\n")
        self.repo.page("FAQ.md", "# Frequently asked questions\n")
        self.repo.page("Adoption-1-Observe.md", "No heading here.\n")

    def tearDown(self):
        self.tmp.cleanup()

    def plan(self):
        return wp.plan(self.repo.root / "docs" / "wiki", self.repo.root, "docs/wiki", BASE, "master")

    def test_home_is_the_wiki_home_page_and_links_are_rewritten(self):
        wanted = self.plan()
        self.assertEqual(sorted(wanted), ["Adoption-1-Observe.md", "FAQ.md", "Home.md", "_Sidebar.md"])
        self.assertEqual(wanted["Home.md"], "# EIP wiki\n\n[FAQ](FAQ)\n")

    def test_the_sidebar_lists_home_first_then_pages_by_name_with_their_titles(self):
        lines = self.plan()["_Sidebar.md"].splitlines()
        self.assertEqual([l for l in lines if l.startswith("- ")],
                         ["- [Home](Home)", "- [Adoption 1 Observe](Adoption-1-Observe)", "- [Frequently asked questions](FAQ)"])
        self.assertIn(f"[docs/wiki]({BASE}/tree/master/docs/wiki)", lines[-1])

    def test_a_page_that_is_a_symbolic_link_is_refused(self):
        outside = Path(self.tmp.name) / "outside.md"
        outside.write_text("# Not a wiki page\n", encoding="utf-8")
        (self.repo.root / "docs" / "wiki" / "Linked.md").symlink_to(outside)
        with self.assertRaises(wp.SourceError) as caught:
            self.plan()
        self.assertIn("Linked.md", str(caught.exception))

    def test_the_sidebar_says_when_the_pages_are_published(self):
        self.assertIn("on every merge that changes docs/wiki", self.plan()["_Sidebar.md"])

    def test_a_sidebar_in_docs_wiki_is_used_instead_of_the_generated_one(self):
        self.repo.page("_Sidebar.md", "[Start](Home.md)\n")
        self.assertEqual(self.plan()["_Sidebar.md"], "[Start](Home)\n")


class Sync(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.wiki = Path(self.tmp.name)
        (self.wiki / ".git").mkdir()
        (self.wiki / ".git" / "HEAD").write_text("ref: refs/heads/master\n", encoding="utf-8")

    def tearDown(self):
        self.tmp.cleanup()

    def test_pages_missing_from_docs_wiki_are_deleted_and_git_is_kept(self):
        (self.wiki / "Home.md").write_text("edited in the Wiki tab\n", encoding="utf-8")
        (self.wiki / "Old-page.md").write_text("old\n", encoding="utf-8")
        (self.wiki / "notes").mkdir()
        (self.wiki / "notes" / "Draft.md").write_text("draft\n", encoding="utf-8")
        written, deleted = wp.sync({"Home.md": "# Home\n", "FAQ.md": "# FAQ\n"}, self.wiki)
        self.assertEqual(written, ["FAQ.md", "Home.md"])
        self.assertEqual(deleted, ["Old-page.md", "notes/Draft.md"])
        self.assertEqual(sorted(p.name for p in self.wiki.iterdir()), [".git", "FAQ.md", "Home.md"])
        self.assertEqual((self.wiki / "Home.md").read_text(encoding="utf-8"), "# Home\n")
        self.assertTrue((self.wiki / ".git" / "HEAD").is_file())

    def test_symbolic_links_in_the_checkout_are_replaced_and_never_followed(self):
        with tempfile.TemporaryDirectory() as outside_dir:
            outside = Path(outside_dir)
            (outside / "target.md").write_text("outside\n", encoding="utf-8")
            (outside / "folder").mkdir()
            (outside / "folder" / "kept.md").write_text("outside folder\n", encoding="utf-8")
            (self.wiki / "Home.md").symlink_to(outside / "target.md")
            (self.wiki / "notes").symlink_to(outside / "folder", target_is_directory=True)
            (self.wiki / "Dangling.md").symlink_to(outside / "missing.md")
            written, deleted = wp.sync({"Home.md": "# Home\n"}, self.wiki)
            self.assertEqual(written, ["Home.md"])
            self.assertEqual(deleted, ["Dangling.md", "Home.md", "notes"])
            self.assertFalse((self.wiki / "Home.md").is_symlink())
            self.assertEqual((self.wiki / "Home.md").read_text(encoding="utf-8"), "# Home\n")
            self.assertEqual((outside / "target.md").read_text(encoding="utf-8"), "outside\n")
            self.assertEqual((outside / "folder" / "kept.md").read_text(encoding="utf-8"), "outside folder\n")
            self.assertEqual(sorted(p.name for p in outside.iterdir()), ["folder", "target.md"])
            self.assertEqual(sorted(p.name for p in self.wiki.iterdir()), [".git", "Home.md"])

    def test_a_wiki_that_already_matches_is_not_written(self):
        (self.wiki / "Home.md").write_text("# Home\n", encoding="utf-8")
        self.assertEqual(wp.sync({"Home.md": "# Home\n"}, self.wiki), ([], []))


class CommandLine(unittest.TestCase):
    def test_a_run_against_a_synthetic_repository_and_wiki(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Repo(Path(tmp) / "repo")
            repo.page("Home.md", "# Home\n\n[Quickstart](../quickstart.md)\n")
            wiki = Path(tmp) / "wiki"
            subprocess.run(["git", "init", "-q", str(wiki)], check=True)
            (wiki / "Home.md").write_text("first page\n", encoding="utf-8")
            result = subprocess.run([sys.executable, str(SCRIPT), "--source", "docs/wiki", "--wiki", str(wiki),
                                     "--repo", "acme-co/acme-orders-web"], cwd=repo.root, capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("written: 2; deleted: 0", result.stdout)
            self.assertEqual((wiki / "Home.md").read_text(encoding="utf-8"),
                             f"# Home\n\n[Quickstart]({BASE}/blob/master/docs/quickstart.md)\n")

    def test_a_symbolic_link_in_docs_wiki_fails_the_run(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Repo(Path(tmp) / "repo")
            repo.page("Home.md", "# Home\n")
            (repo.root / "docs" / "wiki" / "Linked.md").symlink_to(repo.root / "README.md")
            wiki = Path(tmp) / "wiki"
            subprocess.run(["git", "init", "-q", str(wiki)], check=True)
            result = subprocess.run([sys.executable, str(SCRIPT), "--source", "docs/wiki", "--wiki", str(wiki),
                                     "--repo", "acme-co/acme-orders-web"], cwd=repo.root, capture_output=True, text=True)
            self.assertEqual(result.returncode, 2)
            self.assertIn("::error::docs/wiki holds symbolic links", result.stderr)
            self.assertEqual(sorted(p.name for p in wiki.iterdir()), [".git"])

    def test_a_malformed_repository_name_or_a_missing_checkout_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo = Repo(Path(tmp) / "repo")
            for repo_arg, wiki in (("acme-co/acme orders", str(repo.root)), ("acme-co/acme-orders-web", str(Path(tmp) / "none"))):
                result = subprocess.run([sys.executable, str(SCRIPT), "--source", "docs/wiki", "--wiki", wiki, "--repo", repo_arg],
                                        cwd=repo.root, capture_output=True, text=True)
                self.assertEqual(result.returncode, 2)
                self.assertIn("::error::", result.stderr)


if __name__ == "__main__":
    unittest.main()
