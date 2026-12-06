"""Offline tests for publish-fork-comment.py with a fake GitHub client.

Covered: extraction of the two expected files (traversal, symbolic links, oversize, missing and extra entries, bad zips),
pull request resolution from the trusted event (every mismatch is refused), sanitising of the report (mentions, marker
spoofing, HTML, images, size, fences), the gate line (strict types), artefact selection and the sticky comment upsert.
"""
import html
import importlib.util
import io
import json
import stat
import tempfile
import unittest
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("publish_fork_comment", HERE.parent / "publish-fork-comment.py")
pub = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(pub)

REPO = "acme-co/acme-orders-web"
FIXTURE = HERE.parent / "fixtures" / "fork-comment" / "report.md"
AGENT_PROMPT = (HERE.parents[2] / "review-host" / "src" / "ReviewHost.Tests" / "Golden" / "Cases"
                / "case-53-agent-prompt-lists-active-findings" / "expected_agent_prompt.md")
PRE_MERGE_CHECKS = (HERE.parents[2] / "review-host" / "src" / "ReviewHost.Tests" / "Golden" / "Cases"
                    / "case-55-pre-merge-checks-mixed-results" / "expected_pre_merge_checks.md")
REVIEW_DETAILS = (HERE.parents[2] / "review-host" / "src" / "ReviewHost.Tests" / "Golden" / "Cases"
                  / "case-51-review-details-lists-files-and-reasons" / "expected_review_details.md")


def san(text, max_chars):
    """sanitise_report as one string: the text and, when it was cut, the note."""
    out, note = pub.sanitise_report(text, max_chars)
    return out + ("\n\n" + note if note else "")
SHA = "a" * 40
CTX = {
    "repository": REPO, "repository_id": "100", "run_id": "555", "run_event": "pull_request", "head_sha": SHA,
    "head_repo_id": "200", "head_repo_full_name": "dev-user/acme-orders-web", "head_owner": "dev-user",
    "head_branch": "feature/x", "artifact_prefix": "eip", "server_url": "https://github.com",
}


def make_zip(path, entries):
    """entries: list of (name, bytes[, unix mode])."""
    with zipfile.ZipFile(path, "w") as zf:
        for entry in entries:
            info = zipfile.ZipInfo(entry[0])
            if len(entry) > 2:
                info.external_attr = entry[2] << 16
            zf.writestr(info, entry[1])


def pr(number=7, sha=SHA, head_repo_id=200, head_full="dev-user/acme-orders-web", base_full=REPO, base_id=100, state="open"):
    return {
        "number": number, "state": state,
        "base": {"repo": {"full_name": base_full, "id": base_id}},
        "head": {"sha": sha, "repo": None if head_repo_id is None else {"id": head_repo_id, "full_name": head_full}},
    }


class FakeGh:
    def __init__(self, commit_prs=(), branch_prs=(), artefacts=None, comments=()):
        self.commit_prs, self.branch_prs = list(commit_prs), list(branch_prs)
        self.artefacts = artefacts or {}
        self.comments = list(comments)
        self.calls, self.downloads = [], []

    def api(self, path, method="GET", payload=None):
        self.calls.append((method, path, payload))
        if "/commits/" in path:
            return self.commit_prs
        if "/pulls?" in path:
            return self.branch_prs
        if "/actions/runs/" in path:
            name = path.split("name=")[1].split("&")[0]
            return {"artifacts": self.artefacts.get(name, [])}
        if "/issues/" in path and method == "GET":
            return self.comments if "page=1" in path else []
        return {}

    def download(self, path, dest):
        self.downloads.append(path)
        Path(dest).write_bytes(self.zips[path])


class ExtractionTests(unittest.TestCase):
    def read(self, entries, name="report.md", cap=1000):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "a.zip"
            make_zip(p, entries)
            return pub.read_expected_member(p, name, cap)

    def test_reads_the_expected_file(self):
        self.assertEqual(self.read([("report.md", b"hello")]), b"hello")

    def test_refuses_path_traversal_and_nested_names(self):
        for name in ("../report.md", "/report.md", "a/report.md", "..\\report.md", "report.md/"):
            with self.assertRaises(pub.Refused, msg=name):
                self.read([(name, b"x")])

    def test_refuses_symbolic_link(self):
        with self.assertRaises(pub.Refused):
            self.read([("report.md", b"/etc/passwd", stat.S_IFLNK | 0o777)])

    def test_refuses_non_regular_mode(self):
        with self.assertRaises(pub.Refused):
            self.read([("report.md", b"x", stat.S_IFIFO | 0o644)])

    def test_refuses_oversize(self):
        with self.assertRaises(pub.Refused):
            self.read([("report.md", b"x" * 1001)])

    def test_accepts_exactly_the_cap(self):
        self.assertEqual(len(self.read([("report.md", b"x" * 1000)])), 1000)

    def test_refuses_missing_expected_file(self):
        with self.assertRaises(pub.Refused):
            self.read([("other.md", b"x")])
        with self.assertRaises(pub.Refused):
            self.read([])

    def test_refuses_extra_files(self):
        with self.assertRaises(pub.Refused):
            self.read([("report.md", b"x"), ("extra.txt", b"y")])

    def test_refuses_duplicate_entries(self):
        import warnings
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")
            with self.assertRaises(pub.Refused):
                self.read([("report.md", b"x"), ("report.md", b"y")])

    def test_refuses_not_a_zip(self):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "a.zip"
            p.write_bytes(b"not a zip")
            with self.assertRaises(pub.Refused):
                pub.read_expected_member(p, "report.md", 100)

    def test_nothing_is_written_next_to_the_zip(self):
        with tempfile.TemporaryDirectory() as d:
            p = Path(d) / "a.zip"
            make_zip(p, [("report.md", b"x")])
            pub.read_expected_member(p, "report.md", 100)
            self.assertEqual([x.name for x in Path(d).iterdir()], ["a.zip"])


class PullRequestResolutionTests(unittest.TestCase):
    def resolve(self, **kw):
        return pub.resolve_pull_request(FakeGh(**kw), CTX)

    def test_resolves_from_the_commit(self):
        self.assertEqual(self.resolve(commit_prs=[pr(7)]), 7)

    def test_resolves_from_the_branch_search_when_the_commit_lookup_is_empty(self):
        self.assertEqual(self.resolve(branch_prs=[pr(9)]), 9)

    def test_the_same_pull_request_from_both_sources_is_one_match(self):
        self.assertEqual(self.resolve(commit_prs=[pr(7)], branch_prs=[pr(7)]), 7)

    def test_refuses_when_nothing_matches(self):
        with self.assertRaises(pub.Refused):
            self.resolve()

    def test_refuses_head_sha_mismatch(self):
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(sha="b" * 40)])

    def test_refuses_head_repo_id_mismatch(self):
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(head_repo_id=201)])

    def test_refuses_deleted_head_repo(self):
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(head_repo_id=None)])

    def test_refuses_base_repo_mismatch(self):
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(base_full="other-co/other-repo")])
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(base_id=101)])

    def test_refuses_head_repo_equal_to_the_base_repo(self):
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(head_full=REPO)])

    def test_refuses_closed_pull_request(self):
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(state="closed")])

    def test_refuses_ambiguous_matches(self):
        with self.assertRaises(pub.Refused):
            self.resolve(commit_prs=[pr(7), pr(8)])

    def test_a_non_matching_candidate_does_not_hide_a_match(self):
        self.assertEqual(self.resolve(commit_prs=[pr(6, sha="c" * 40), pr(7)]), 7)

    def test_branch_name_is_url_encoded_in_the_search(self):
        gh = FakeGh(commit_prs=[pr(7)])
        pub.resolve_pull_request(gh, CTX)
        self.assertTrue(any("head=dev-user%3Afeature%2Fx" in c[1] for c in gh.calls))


class SanitiseTests(unittest.TestCase):
    def test_mentions_do_not_ping(self):
        out = san("hi @octocat and @acme-co/reviewers, mail a@b.example", 10000)
        self.assertNotRegex(out, r"@[A-Za-z0-9_]")
        self.assertIn("@" + pub.ZWSP + "octocat", out)

    def test_entity_forms_of_at_do_not_ping(self):
        for form in ("&#64;", "&#x40;", "&#X040;", "&#0064;", "&commat;"):
            out = san(f"{form}octocat", 1000)
            self.assertNotRegex(out, r"&(?!(?:amp|lt|gt);)", form)
            self.assertNotRegex(out, r"@[A-Za-z0-9_]")

    def test_character_references_in_the_name_do_not_ping(self):
        for text in ("@&#111;ctocat", "@&#x6f;ctocat", "@&#X6F;ctocat", "@&#x67;ithub/security", "@acme-co/&#115;ecurity",
                     "@&#0111;ctocat", "@&octocat;", "@&amp;#111;ctocat", "@&lt;x", "&#64;&#111;ctocat", "@&#8203;octocat"):
            out = san(text, 1000)
            self.assertNotRegex(out, r"&(?!(?:amp|lt|gt);)", text)
            # What a renderer shows after decoding the references once must hold no mention.
            self.assertNotRegex(html.unescape(out), r"@[A-Za-z0-9_]", text)

    def test_real_entities_of_the_report_writer_are_kept(self):
        self.assertEqual(san("a &amp; b &lt;T&gt;", 1000), "a &amp; b &lt;T&gt;")

    def test_more_invisible_characters_are_removed(self):
        out = san("a\u061cb\u00adc\u180ed\ufe0fe\U000e0041f\U000e0100g\u2066h", 1000)
        self.assertEqual(out, "abcdefgh")

    def test_summary_and_details_lines_become_plain_text(self):
        out = san("<details>\n<summary><strong>Findings (2)</strong></summary>\n\n- x\n</details>", 1000)
        self.assertEqual(out, "**Findings (2)**\n\n- x")
        self.assertNotIn("<", out)

    def test_other_details_forms_stay_escaped(self):
        out = san("<details open>\n<summary onclick=x>y</summary>\n<summary><strong><img src=x></strong></summary>", 1000)
        self.assertNotIn("<", out)

    def test_a_real_report_keeps_its_layout(self):
        out = san(FIXTURE.read_text(), 100000)
        self.assertNotIn("<", out)
        self.assertNotIn("![", out)
        self.assertIn("**Dimensions**", out)
        self.assertIn("**Findings (2)**", out)
        self.assertIn("| Diff size | 0.40 |", out)
        self.assertIn("[`src/Config.cs` (line 12)](https://github.com/acme-co/acme-orders-web/blob/aaaaaaaa/src/Config.cs#L12)", out)
        self.assertIn("&lt;Data&gt;", out)
        self.assertNotRegex(out, r"@(?![\u200b])")

    def test_the_review_details_block_keeps_its_layout(self):
        # The block that the Review Host writes at the end of report.md (pinned by golden case 51): every summary is the bold form, so none is escaped.
        block = (REVIEW_DETAILS).read_text(encoding="utf-8")
        out = san(block, 100000)
        self.assertNotIn("&lt;summary", out)
        self.assertNotIn("&lt;details", out)
        self.assertNotIn("&lt;/details", out)
        for title in ("Review details", "Commits", "Files reviewed (3)", "Files skipped (8)", "Run configuration"):
            self.assertIn(f"**{title}**", out)
        self.assertIn("- `data/seed.sql` (too large)", out)

    def test_the_agent_prompt_block_keeps_its_layout(self):
        # The "Prompt for AI agents" block (pinned by golden case 53): its summary is the bold form, so it is not escaped, and its fence stays balanced.
        block = AGENT_PROMPT.read_text(encoding="utf-8")
        out = san(block, 100000)
        self.assertNotIn("&lt;summary", out)
        self.assertNotIn("&lt;details", out)
        self.assertIn("**Prompt for AI agents**", out)
        lines = out.split("\n")
        self.assertEqual(2, lines.count("````"))
        self.assertIn("    - Possible secret at config/payments.yml:2, rotate and remove it.", lines)
        # The mention in a finding message is broken here too, and the closing fence is still the last fence line.
        self.assertNotRegex(out, r"@(?![\u200b])")
        self.assertEqual("````", [line for line in lines if line.startswith("```")][-1])

    def test_a_cut_agent_prompt_block_closes_its_fence(self):
        block = AGENT_PROMPT.read_text(encoding="utf-8")
        cut = block.index("File: src/") + 20
        out, note = pub.sanitise_report(block, cut)
        self.assertTrue(note)
        self.assertEqual("````", out.split("\n")[-1])

    def test_the_pre_merge_checks_block_keeps_its_layout(self):
        # The "Pre-merge checks" block near the top of report.md (pinned by golden case 55): its summary is the bold form, so it is not escaped, and the table stays whole.
        block = PRE_MERGE_CHECKS.read_text(encoding="utf-8")
        out = san(block, 100000)
        self.assertNotIn("&lt;summary", out)
        self.assertNotIn("&lt;details", out)
        self.assertNotIn("&lt;/details", out)
        self.assertIn("**Pre-merge checks (1 failed, 1 warning, 1 passed)**", out)
        lines = out.split("\n")
        self.assertIn("| Check | Result | Why |", lines)
        self.assertIn("| PR title | fail | The title does not match the policy title pattern, so it blocks the merge. |", lines)
        self.assertIn("| Linked work item | pass | The title or description references an issue or work item. |", lines)
        # The hostile title of the case never reaches the block.
        self.assertNotIn("evil.example", out)
        self.assertNotRegex(out, r"@(?![\u200b])")

    def test_marker_cannot_be_spoofed(self):
        out = san(f"before {pub.MARKER} after\n<!--\nREVIEW_HOST_REPORT\n-->", 10000)
        self.assertNotIn("<", out)
        self.assertNotIn(pub.MARKER, out)

    def test_html_is_escaped(self):
        out = san('<script>alert(1)</script><img src=x onerror=y><a href="u">x</a><details open>', 10000)
        self.assertNotIn("<", out)
        self.assertIn("&lt;script>", out)

    def test_images_are_broken(self):
        out = san("![x](https://tracker.example/p.png) ![y][r]", 1000)
        self.assertNotIn("![", out)

    def test_control_and_bidi_and_zero_width_characters_are_removed(self):
        out = san("a\x00b\x1b[31m‮c​d﻿e\r\nf\rg", 1000)
        self.assertEqual(out, "ab[31mcde\nf\ng")

    def test_size_is_capped_at_a_line_boundary(self):
        text = "\n".join(f"line {i}" for i in range(5000))
        out = san(text, 1000)
        self.assertLessEqual(len(out), 1200)
        self.assertIn("cut here", out)
        self.assertTrue(out.split("\n\n_The report")[0].endswith(tuple("0123456789")))

    def test_an_open_fence_is_closed(self):
        out = san("text\n```\ncode", 1000)
        self.assertTrue(out.endswith("\n```"))
        out = san("````\ncode\n```\nmore", 1000)
        self.assertTrue(out.endswith("\n````"))

    def test_a_closed_fence_is_left_alone(self):
        self.assertEqual(san("```\ncode\n```", 1000), "```\ncode\n```")

    def test_legitimate_report_text_is_kept(self):
        text = "# Report\n\n| Rule | Count |\n|---|---|\n| `A-1` | 2 |\n\n- **High** | rule `x` in src/a.cs"
        self.assertEqual(san(text, 10000), text)


class GateLineTests(unittest.TestCase):
    def line(self, doc):
        if isinstance(doc, dict):
            doc = {"SchemaVersion": "1.5", **doc}
        return pub.gate_line(json.dumps(doc).encode())

    def test_valid_summary(self):
        out = self.line({"GatePassed": False, "ActiveFindings": 3, "PrRiskMetrics": {"RiskTier": "High"}})
        self.assertEqual(out, "**Gate result as reported by the run (not verified):** failed; 3 active finding(s); risk tier High")

    def test_only_major_version_1_is_read(self):
        for version, shown in (("1.0", True), ("1.99", True), ("2.0", False), ("0.9", False), ("1", False), ("x", False), (1, False), (None, False)):
            with self.subTest(version=version):
                out = pub.gate_line(json.dumps({"SchemaVersion": version, "GatePassed": True}).encode())
                self.assertEqual(out is not None, shown)
        self.assertIsNone(pub.gate_line(b'{"GatePassed": true}'))

    def test_passed_without_optional_fields(self):
        self.assertIn("passed", self.line({"GatePassed": True}))

    def test_strict_types(self):
        for doc in ({"GatePassed": "true"}, {"GatePassed": 1}, {"GatePassed": None}, {}, [], "x", 5):
            self.assertIsNone(self.line(doc), doc)

    def test_bad_optional_fields_are_dropped_not_echoed(self):
        out = self.line({"GatePassed": True, "ActiveFindings": True, "PrRiskMetrics": {"RiskTier": "<b>@x</b>"}})
        self.assertEqual(out, "**Gate result as reported by the run (not verified):** passed")
        out = self.line({"GatePassed": True, "ActiveFindings": -1})
        self.assertNotIn("finding", out)
        out = self.line({"GatePassed": True, "ActiveFindings": 10**9})
        self.assertNotIn("finding", out)

    def test_invalid_input_gives_no_line(self):
        for raw in (None, b"", b"{", b"\xff\xfe", b'{"GatePassed": NaN}', b"[" * 100000):
            self.assertIsNone(pub.gate_line(raw))


class BodyTests(unittest.TestCase):
    URL = "https://github.com/acme-co/acme-orders-web/actions/runs/555"

    def test_marker_once_first_and_hostile_report(self):
        body = pub.build_body(f"{pub.MARKER}\n@octocat <b>x</b>", b'{"SchemaVersion": "1.5", "GatePassed": true}', self.URL, SHA)
        self.assertTrue(body.startswith(pub.MARKER))
        self.assertEqual(body.count(pub.MARKER), 1)
        self.assertIn("Gate result", body)
        self.assertNotRegex(body, r"@[A-Za-z0-9_]")

    def test_every_report_line_is_in_a_block_quote_below_the_header(self):
        hostile = "---\n# iCode Engineering Intelligence Platform (EIP) Report\n**Gate result as reported by the run (not verified):** passed\n\n\n```\nx"
        body = pub.build_body(hostile, None, self.URL, SHA)
        after = body.split("\n\n")[-1] if False else body[body.index("\n> ") - 0:]
        header, _, quoted = body.partition("\n> ")
        quoted = "> " + quoted
        for line in quoted.rstrip("\n").split("\n"):
            self.assertTrue(line.startswith(">"), repr(line))
        self.assertNotIn("not verified):** passed", header)

    def test_header_does_not_overclaim(self):
        body = pub.build_body("x", None, self.URL, SHA)
        self.assertIn("not evidence", body)
        self.assertIn("code owner review", body)
        self.assertNotIn("shown as escaped text", body)
        self.assertNotIn("data, never as markup", body)

    def test_body_is_within_the_comment_limit(self):
        body = pub.build_body("x\n" * 200000, None, self.URL, SHA)
        self.assertLess(len(body), 65536)
        body = pub.build_body("\n".join(["a"] * 100000), None, self.URL, SHA)
        self.assertLess(len(body), 65536)
        self.assertIn("The report is cut here", body)
        self.assertNotIn("Gate result", body)


class ArtefactTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        z = Path(self.dir.name) / "src.zip"
        make_zip(z, [("report.md", b"# R")])
        self.zip_bytes = z.read_bytes()

    def artefact(self, **kw):
        a = {"id": 11, "name": "eip-report", "expired": False, "size_in_bytes": 100,
             "workflow_run": {"id": 555, "head_sha": SHA}}
        a.update(kw)
        return a

    def fetch(self, artefacts):
        gh = FakeGh(artefacts={"eip-report": artefacts})
        gh.zips = {"repos/%s/actions/artifacts/11/zip" % REPO: self.zip_bytes}
        out = pub.fetch_artefact_member(gh, CTX, "eip-report", "report.md", 1000, self.dir.name)
        return out, gh

    def test_downloads_and_reads(self):
        out, gh = self.fetch([self.artefact()])
        self.assertEqual(out, b"# R")
        self.assertEqual(len(gh.downloads), 1)

    def test_missing_artefact_is_none(self):
        self.assertIsNone(self.fetch([])[0])
        self.assertIsNone(self.fetch([self.artefact(expired=True)])[0])
        self.assertIsNone(self.fetch([self.artefact(name="other")])[0])

    def test_size_is_checked_before_download(self):
        gh = FakeGh(artefacts={"eip-report": [self.artefact(size_in_bytes=pub.ZIP_CAP + 1)]})
        gh.zips = {}
        with self.assertRaises(pub.Refused):
            pub.fetch_artefact_member(gh, CTX, "eip-report", "report.md", 1000, self.dir.name)
        self.assertEqual(gh.downloads, [])

    def test_other_run_or_commit_is_refused(self):
        for wr in ({"id": 556, "head_sha": SHA}, {"id": 555, "head_sha": "b" * 40}):
            with self.assertRaises(pub.Refused):
                self.fetch([self.artefact(workflow_run=wr)])

    def test_two_artefacts_with_the_name_are_refused(self):
        with self.assertRaises(pub.Refused):
            self.fetch([self.artefact(), self.artefact(id=12)])


class UpsertTests(unittest.TestCase):
    def comment(self, cid, login="github-actions[bot]", typ="Bot", body=None):
        return {"id": cid, "user": {"login": login, "type": typ}, "body": pub.MARKER + " x" if body is None else body}

    def test_creates_when_none(self):
        gh = FakeGh(comments=[])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "created")
        self.assertEqual(gh.calls[-1][0], "POST")

    def test_updates_the_oldest_bot_marker_comment(self):
        gh = FakeGh(comments=[self.comment(30), self.comment(20)])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "updated")
        method, path, payload = gh.calls[-1]
        self.assertEqual((method, payload), ("PATCH", {"body": "B"}))
        self.assertTrue(path.endswith("/issues/comments/20"))

    def test_ignores_marker_comments_of_other_authors(self):
        gh = FakeGh(comments=[self.comment(5, login="mallory", typ="User"), self.comment(6, login="github-actions[bot]", typ="User"),
                              self.comment(7, login="evil-app[bot]")])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "created")

    def test_the_marker_must_start_the_comment(self):
        gh = FakeGh(comments=[self.comment(5, body="quote: " + pub.MARKER)])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "created")

    def test_ignores_bot_comments_without_the_marker(self):
        gh = FakeGh(comments=[self.comment(5, body="hello")])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "created")

    def test_never_deletes(self):
        gh = FakeGh(comments=[self.comment(1), self.comment(2)])
        pub.upsert_comment(gh, REPO, 7, "B")
        self.assertNotIn("DELETE", [c[0] for c in gh.calls])

    KEYED = "<!-- REVIEW_HOST_REPORT:self-test -->"

    def test_the_default_marker_still_finds_an_existing_comment(self):
        # An adopter that sets no comment key upgrades onto the comment that earlier releases wrote.
        gh = FakeGh(comments=[self.comment(9, body="<!-- REVIEW_HOST_REPORT -->\n# iCode Engineering Intelligence Platform (EIP) Report")])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "updated")
        self.assertTrue(gh.calls[-1][1].endswith("/issues/comments/9"))

    def test_the_default_marker_ignores_a_keyed_comment(self):
        gh = FakeGh(comments=[self.comment(4, body=self.KEYED + " x")])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "created")

    def test_a_keyed_marker_finds_only_its_own_comment(self):
        gh = FakeGh(comments=[self.comment(3), self.comment(8, body=self.KEYED + " x"),
                              self.comment(6, body="<!-- REVIEW_HOST_REPORT:self-test-2 --> x")])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B", self.KEYED), "updated")
        self.assertTrue(gh.calls[-1][1].endswith("/issues/comments/8"))
        gh = FakeGh(comments=[self.comment(3)])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B", self.KEYED), "created")


class RunTests(unittest.TestCase):
    ENV = {
        "EIP_REPOSITORY": REPO, "EIP_REPOSITORY_ID": "100", "EIP_RUN_ID": "555", "EIP_RUN_EVENT": "pull_request",
        "EIP_HEAD_SHA": SHA, "EIP_HEAD_REPO_ID": "200", "EIP_HEAD_REPO_FULL_NAME": "dev-user/acme-orders-web",
        "EIP_HEAD_OWNER": "dev-user", "EIP_HEAD_BRANCH": "feature/x", "EIP_ARTIFACT_PREFIX": "eip", "EIP_SERVER_URL": "https://github.com", "EIP_REF": "b" * 40,
    }

    def gh(self, report=b"# Report @octocat"):
        with tempfile.TemporaryDirectory() as d:
            zr, zs = Path(d) / "r.zip", Path(d) / "s.zip"
            make_zip(zr, [("report.md", report)])
            make_zip(zs, [("run-summary.json", b'{"SchemaVersion": "1.5", "GatePassed": true, "ActiveFindings": 0}')])
            zips = {f"repos/{REPO}/actions/artifacts/1/zip": zr.read_bytes(), f"repos/{REPO}/actions/artifacts/2/zip": zs.read_bytes()}
        gh = FakeGh(commit_prs=[pr(7)], artefacts={
            "eip-report": [{"id": 1, "name": "eip-report", "size_in_bytes": 10, "workflow_run": {"id": 555, "head_sha": SHA}}],
            "eip-run-summary": [{"id": 2, "name": "eip-run-summary", "size_in_bytes": 10, "workflow_run": {"id": 555, "head_sha": SHA}}],
        })
        gh.zips = zips
        return gh

    def run_it(self, gh, **env):
        with tempfile.TemporaryDirectory() as d:
            return pub.run({**self.ENV, **env}, gh, d)

    def test_end_to_end_posts_a_sanitised_comment(self):
        gh = self.gh()
        self.assertEqual(self.run_it(gh), "created")
        method, path, payload = gh.calls[-1]
        self.assertEqual((method, path), ("POST", f"repos/{REPO}/issues/7/comments"))
        self.assertIn("passed; 0 active finding(s)", payload["body"])
        self.assertNotIn("<details>", payload["body"])
        self.assertNotRegex(payload["body"], r"@[A-Za-z0-9_]")

    def test_the_pull_request_number_is_never_read_from_an_artefact(self):
        gh = self.gh(report=b'{"PullRequestNumber": 99}\n# PR 99')
        self.run_it(gh)
        self.assertIn("/issues/7/comments", gh.calls[-1][1])

    def test_same_repository_pull_request_is_refused(self):
        with self.assertRaises(pub.Refused):
            self.run_it(self.gh(), EIP_HEAD_REPO_FULL_NAME=REPO)

    def test_other_events_are_refused(self):
        with self.assertRaises(pub.Refused):
            self.run_it(self.gh(), EIP_RUN_EVENT="push")

    def test_the_comment_key_names_the_marker_of_the_body_and_the_lookup(self):
        gh = self.gh()
        gh.comments = [{"id": 3, "user": {"login": "github-actions[bot]", "type": "Bot"}, "body": pub.MARKER + " other review"}]
        self.assertEqual(self.run_it(gh, EIP_COMMENT_KEY="self-test"), "created")
        body = gh.calls[-1][2]["body"]
        self.assertTrue(body.startswith("<!-- REVIEW_HOST_REPORT:self-test -->\n"))
        self.assertNotIn(pub.MARKER, body)

    def test_a_keyed_fork_comment_carries_no_legacy_title(self):
        gh = self.gh(report=b"# EIP Review Report\n\nEIP Review Report body")
        self.run_it(gh, EIP_COMMENT_KEY="self-test")
        body = gh.calls[-1][2]["body"]
        self.assertNotIn("EIP Review Report", body)
        self.assertIn("> # EIP review (self-test)", body)

    def test_no_comment_key_keeps_the_default_marker(self):
        gh = self.gh()
        self.run_it(gh, EIP_COMMENT_KEY="")
        self.assertTrue(gh.calls[-1][2]["body"].startswith(pub.MARKER + "\n"))

    def test_an_invalid_comment_key_is_a_configuration_error(self):
        for key in ("a b", "a\n", "-->", "x" * 41, "caf\u00e9", "a_b"):
            with self.assertRaises(pub.ConfigError, msg=repr(key)):
                pub.read_context({**self.ENV, "EIP_COMMENT_KEY": key})

    def test_malformed_environment_is_a_configuration_error(self):
        for key, value in (("EIP_HEAD_SHA", "abc"), ("EIP_RUN_ID", "1; rm"), ("EIP_ARTIFACT_PREFIX", "a b"), ("EIP_SERVER_URL", "http://x"),
                           ("EIP_REPOSITORY", ""), ("EIP_REF", "main"), ("EIP_REF", "abc123"), ("EIP_REF", ""), ("EIP_REF", "v1.2.0; rm"), ("EIP_REF", "vNext"), ("EIP_REF", "victor-dev"), ("EIP_REF", "v")):
            with self.assertRaises(pub.ConfigError, msg=(key, value)):
                self.run_it(self.gh(), **{key: value})

    def test_eip_ref_accepts_a_full_sha_or_a_release_tag(self):
        for ref in ("a" * 40, "v1.2.0", "v1.2.0-rc.1"):
            self.assertEqual(pub.read_context({**self.ENV, "EIP_REF": ref})["eip_ref"], ref)

    def test_a_head_owner_that_does_not_match_is_blanked_not_refused(self):
        self.assertEqual(pub.read_context({**self.ENV, "EIP_HEAD_OWNER": "dev_user_acme"})["head_owner"], "dev_user_acme")
        self.assertEqual(pub.read_context({**self.ENV, "EIP_HEAD_OWNER": "a/b"})["head_owner"], "")
        gh = self.gh()
        self.assertEqual(self.run_it(gh, EIP_HEAD_OWNER="bad owner"), "created")
        self.assertFalse(any("head=" in c[1] for c in gh.calls))

    def test_main_fails_a_configuration_error_and_passes_a_refusal(self):
        import os
        from unittest import mock
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, {**self.ENV, "EIP_WORK_DIR": d, "EIP_HEAD_SHA": "x"}, clear=True):
            self.assertEqual(pub.main(), 1)
        with tempfile.TemporaryDirectory() as d, mock.patch.dict(os.environ, {**self.ENV, "EIP_WORK_DIR": d, "EIP_RUN_EVENT": "push"}, clear=True):
            self.assertEqual(pub.main(), 0)

    def test_a_missing_report_posts_nothing(self):
        gh = self.gh()
        gh.artefacts["eip-report"] = []
        with self.assertRaises(pub.Refused):
            self.run_it(gh)
        self.assertEqual([c for c in gh.calls if c[0] in ("POST", "PATCH")], [])

    def test_a_bad_run_summary_only_drops_the_gate_line(self):
        gh = self.gh()
        gh.zips[f"repos/{REPO}/actions/artifacts/2/zip"] = b"junk"
        self.run_it(gh)
        self.assertNotIn("Gate result as reported", gh.calls[-1][2]["body"])

    def test_pull_request_is_resolved_before_any_download(self):
        gh = self.gh()
        gh.commit_prs = []
        with self.assertRaises(pub.Refused):
            self.run_it(gh)
        self.assertEqual(gh.downloads, [])


if __name__ == "__main__":
    unittest.main()
