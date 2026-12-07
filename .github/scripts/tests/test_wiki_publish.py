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
                     "[root](/docs/quickstart.md)", "[out](../../../elsewhere.md)", "[pr](https://github.com/acme-co/acme-orders-web/pull/9)"):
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
