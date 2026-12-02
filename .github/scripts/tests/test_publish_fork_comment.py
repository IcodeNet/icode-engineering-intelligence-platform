"""Offline tests for publish-fork-comment.py with a fake GitHub client.

Covered: extraction of the two expected files (traversal, symbolic links, oversize, missing and extra entries, bad zips),
pull request resolution from the trusted event (every mismatch is refused), sanitising of the report (mentions, marker
spoofing, HTML, images, size, fences), the gate line (strict types), artefact selection and the sticky comment upsert.
"""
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
        out = pub.sanitise_report("hi @octocat and @acme-co/reviewers, mail a@b.example", 10000)
        self.assertNotRegex(out, r"@[A-Za-z0-9_]")
        self.assertIn("@" + pub.ZWSP + "octocat", out)

    def test_entity_forms_of_at_do_not_ping(self):
        for form in ("&#64;", "&#x40;", "&#X040;", "&#0064;", "&commat;"):
            out = pub.sanitise_report(f"{form}octocat", 1000)
            self.assertNotIn("&", out, form)
            self.assertNotRegex(out, r"@[A-Za-z0-9_]")

    def test_marker_cannot_be_spoofed(self):
        out = pub.sanitise_report(f"before {pub.MARKER} after\n<!--\nREVIEW_HOST_REPORT\n-->", 10000)
        self.assertNotIn("<", out)
        self.assertNotIn(pub.MARKER, out)

    def test_html_is_escaped(self):
        out = pub.sanitise_report('<script>alert(1)</script><img src=x onerror=y><a href="u">x</a><details open>', 10000)
        self.assertNotIn("<", out)
        self.assertIn("&lt;script>", out)

    def test_images_are_broken(self):
        out = pub.sanitise_report("![x](https://tracker.example/p.png) ![y][r]", 1000)
        self.assertNotIn("![", out)

    def test_control_and_bidi_and_zero_width_characters_are_removed(self):
        out = pub.sanitise_report("a\x00b\x1b[31m‮c​d﻿e\r\nf\rg", 1000)
        self.assertEqual(out, "ab[31mcde\nf\ng")

    def test_size_is_capped_at_a_line_boundary(self):
        text = "\n".join(f"line {i}" for i in range(5000))
        out = pub.sanitise_report(text, 1000)
        self.assertLessEqual(len(out), 1200)
        self.assertIn("cut here", out)
        self.assertTrue(out.split("\n\n_The report")[0].endswith(tuple("0123456789")))

    def test_an_open_fence_is_closed(self):
        out = pub.sanitise_report("text\n```\ncode", 1000)
        self.assertTrue(out.endswith("\n```"))
        out = pub.sanitise_report("````\ncode\n```\nmore", 1000)
        self.assertTrue(out.endswith("\n````"))

    def test_a_closed_fence_is_left_alone(self):
        self.assertEqual(pub.sanitise_report("```\ncode\n```", 1000), "```\ncode\n```")

    def test_legitimate_report_text_is_kept(self):
        text = "# Report\n\n| Rule | Count |\n|---|---|\n| `A-1` | 2 |\n\n- **High** | rule `x` in src/a.cs"
        self.assertEqual(pub.sanitise_report(text, 10000), text)


class GateLineTests(unittest.TestCase):
    def line(self, doc):
        return pub.gate_line(json.dumps(doc).encode())

    def test_valid_summary(self):
        out = self.line({"GatePassed": False, "ActiveFindings": 3, "PrRiskMetrics": {"RiskTier": "High"}})
        self.assertEqual(out, "**Gate result of the review run:** failed; 3 active finding(s); risk tier High")

    def test_passed_without_optional_fields(self):
        self.assertIn("passed", self.line({"GatePassed": True}))

    def test_strict_types(self):
        for doc in ({"GatePassed": "true"}, {"GatePassed": 1}, {"GatePassed": None}, {}, [], "x", 5):
            self.assertIsNone(self.line(doc), doc)

    def test_bad_optional_fields_are_dropped_not_echoed(self):
        out = self.line({"GatePassed": True, "ActiveFindings": True, "PrRiskMetrics": {"RiskTier": "<b>@x</b>"}})
        self.assertEqual(out, "**Gate result of the review run:** passed")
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
        body = pub.build_body(f"{pub.MARKER}\n@octocat <b>x</b>", b'{"GatePassed": true}', self.URL, SHA)
        self.assertTrue(body.startswith(pub.MARKER))
        self.assertEqual(body.count(pub.MARKER), 1)
        self.assertIn("Gate result", body)
        self.assertNotRegex(body, r"@[A-Za-z0-9_]")

    def test_body_is_within_the_comment_limit(self):
        body = pub.build_body("x\n" * 200000, None, self.URL, SHA)
        self.assertLess(len(body), 65536)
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

    def test_ignores_bot_comments_without_the_marker(self):
        gh = FakeGh(comments=[self.comment(5, body="hello")])
        self.assertEqual(pub.upsert_comment(gh, REPO, 7, "B"), "created")

    def test_never_deletes(self):
        gh = FakeGh(comments=[self.comment(1), self.comment(2)])
        pub.upsert_comment(gh, REPO, 7, "B")
        self.assertNotIn("DELETE", [c[0] for c in gh.calls])


class RunTests(unittest.TestCase):
    ENV = {
        "EIP_REPOSITORY": REPO, "EIP_REPOSITORY_ID": "100", "EIP_RUN_ID": "555", "EIP_RUN_EVENT": "pull_request",
        "EIP_HEAD_SHA": SHA, "EIP_HEAD_REPO_ID": "200", "EIP_HEAD_REPO_FULL_NAME": "dev-user/acme-orders-web",
        "EIP_HEAD_OWNER": "dev-user", "EIP_HEAD_BRANCH": "feature/x", "EIP_ARTIFACT_PREFIX": "eip", "EIP_SERVER_URL": "https://github.com",
    }

    def gh(self, report=b"# Report @octocat"):
        with tempfile.TemporaryDirectory() as d:
            zr, zs = Path(d) / "r.zip", Path(d) / "s.zip"
            make_zip(zr, [("report.md", report)])
            make_zip(zs, [("run-summary.json", b'{"GatePassed": true, "ActiveFindings": 0}')])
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

    def test_malformed_environment_is_refused(self):
        for key, value in (("EIP_HEAD_SHA", "abc"), ("EIP_RUN_ID", "1; rm"), ("EIP_ARTIFACT_PREFIX", "a b"), ("EIP_HEAD_OWNER", "a/b"), ("EIP_SERVER_URL", "http://x")):
            with self.assertRaises(pub.Refused, msg=key):
                self.run_it(self.gh(), **{key: value})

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
        self.assertNotIn("Gate result", gh.calls[-1][2]["body"])

    def test_pull_request_is_resolved_before_any_download(self):
        gh = self.gh()
        gh.commit_prs = []
        with self.assertRaises(pub.Refused):
            self.run_it(gh)
        self.assertEqual(gh.downloads, [])


if __name__ == "__main__":
    unittest.main()
