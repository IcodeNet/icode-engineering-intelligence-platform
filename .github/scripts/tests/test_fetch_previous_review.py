"""Offline tests for fetch-previous-review.py: the lookup of the last reviewed commit for the "Since last review" block.

Covered with a fake GitHub client: fork and non-default-base pull requests (no API call), the marker as the first candidate
only (a forged marker run is checked like any other), the run search (exact workflow path, pull request, base, older run,
other head commit, cancelled runs and runs without artefacts skipped, the gate result ignored), the compare statuses
(rewritten), the workflow blob warning, and hostile earlier artefacts (oversized, extra members, symbolic link, bad JSON,
wrong schema, head commit or repository, bad fingerprints, AI and EIP-Config findings, more than 5,000 findings).
"""
import importlib.util
import io
import json
import stat
import tempfile
import unittest
import zipfile
from contextlib import redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("fetch_previous_review", HERE.parent / "fetch-previous-review.py")
fpr = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(fpr)

REPO = "acme-co/acme-orders-web"
WORKFLOW = ".github/workflows/eip-review.yml"
HEAD = "c" * 40
PREV = "a" * 40
OLDER = "9" * 40
BASE = "b" * 40
DEFAULT_SHA = "f" * 40
BLOB = "1" * 40
RUN_ID = 900


def fp(n):
    return f"{n:032x}"


def run(run_id, head=PREV, *, path=WORKFLOW, event="pull_request", status="completed", conclusion="success", pr=7,
        base_ref="main", head_repo=REPO):
    return {"id": run_id, "head_sha": head, "path": path, "event": event, "status": status, "conclusion": conclusion,
            "head_repository": {"full_name": head_repo},
            "pull_requests": [{"number": pr, "base": {"ref": base_ref, "sha": BASE}}]}


def findings_doc(findings, head=PREV, repo=REPO, version="1.6", policy="e" * 64):
    return {"schemaVersion": version, "repository": repo, "headSha": head, "policy": {"sha256": policy}, "findings": findings}


def finding(n, rule="CustomRules", file="src/orders/pricing.ts", severity="Major", **extra):
    f = {"Id": rule, "Rule": rule, "File": file, "severity": severity, "fingerprintV2": fp(n), "IsSuppressed": False}
    f.update(extra)
    return f


def zip_bytes(members):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as z:
        for name, data in members:
            if isinstance(data, tuple):  # (bytes, mode)
                info = zipfile.ZipInfo(name)
                info.external_attr = data[1] << 16
                z.writestr(info, data[0])
            else:
                z.writestr(name, data)
    return buf.getvalue()


class FakeGh:
    """Routes GET paths (prefix match on the path before the query, then the full path) to answers; records every call."""

    def __init__(self):
        self.routes = {}
        self.calls = []
        self.zips = {}

    def answer(self, path):
        self.calls.append(path)
        if path in self.routes:
            value = self.routes[path]
        else:
            value = next((v for k, v in self.routes.items() if path.split("?")[0] == k), None)
        if isinstance(value, Exception):
            raise value
        return value

    def api(self, path, method="GET", payload=None):
        value = self.answer(path)
        if value is None:
            raise RuntimeError(f"no route for {path}")
        return value

    def get_optional(self, path):
        return self.answer(path)

    def download(self, path, dest):
        self.calls.append(path)
        Path(dest).write_bytes(self.zips[path])


def context(**overrides):
    env = {
        "EIP_EVENT_NAME": "pull_request", "GITHUB_REPOSITORY": REPO, "EIP_HEAD_REPO_FORK": "false", "EIP_PR_NUMBER": "7",
        "EIP_HEAD_SHA": HEAD, "GITHUB_RUN_ID": str(RUN_ID), "EIP_HEAD_REF": "feature/orders", "EIP_BASE_REF": "main",
        "EIP_DEFAULT_BRANCH": "main", "EIP_WORKFLOW_REF": f"{REPO}/{WORKFLOW}@refs/pull/7/merge", "EIP_ARTEFACT_PREFIX": "eip",
        "EIP_POLICY_PATH": ".github/eip/policy.yml", "EIP_COMMENT_KEY": "",
    }
    env.update(overrides)
    return env


def setup(gh, runs, *, comments=None, artefacts=None, compare=None, doc=None, blobs=None, zip_data=None):
    """A repository whose caller workflow has `runs` on the head branch, each with a findings artefact unless `artefacts` says otherwise."""
    gh.routes[f"repos/{REPO}/issues/7/comments"] = comments or []
    gh.routes[f"repos/{REPO}/actions/workflows/eip-review.yml/runs"] = {"workflow_runs": runs}
    for r in runs:
        gh.routes[f"repos/{REPO}/actions/runs/{r['id']}"] = r
        listed = (artefacts or {}).get(r["id"], [{"id": r["id"] * 10, "name": "eip-findings", "expired": False, "size_in_bytes": 100,
                                                  "workflow_run": {"id": r["id"], "head_sha": r["head_sha"]}}])
        gh.routes[f"repos/{REPO}/actions/runs/{r['id']}/artifacts"] = {"artifacts": listed}
        for a in listed:
            gh.zips[f"repos/{REPO}/actions/artifacts/{a['id']}/zip"] = zip_data if zip_data is not None else zip_bytes(
                [("findings.json", json.dumps(doc if doc is not None else findings_doc([finding(1)], head=r["head_sha"])))])
    for r in runs:
        gh.routes[f"repos/{REPO}/compare/{r['head_sha']}...{HEAD}"] = compare if compare is not None else {
            "status": "ahead", "total_commits": 2,
            "commits": [{"sha": "d" * 40, "commit": {"message": "Add the rounding test\n\nBody"}, "parents": [{}]},
                        {"sha": "e" * 40, "commit": {"message": "Merge branch 'main'"}, "parents": [{}, {}]}],
            "files": [{"filename": "src/orders/pricing.ts"}, {"filename": "README.md"}]}
    gh.routes[f"repos/{REPO}/git/ref/heads/main"] = {"ref": "refs/heads/main", "object": {"type": "commit", "sha": DEFAULT_SHA}}
    for ref, blob in (blobs or {DEFAULT_SHA: BLOB, PREV: BLOB, OLDER: BLOB, BASE: BLOB}).items():
        gh.routes[f"repos/{REPO}/contents/.github/workflows/eip-review.yml?ref={ref}"] = {"type": "file", "sha": blob}


class LookupTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.gh = FakeGh()

    def lookup(self, **env):
        return fpr.lookup(self.gh, fpr.context(context(**env)), Path(self.tmp.name))

    def test_found_by_search_with_commits_files_and_findings(self):
        setup(self.gh, [run(800)], doc=findings_doc([finding(1), finding(2, severity="Minor", File=None)]))
        doc = self.lookup()
        self.assertEqual(doc["status"], "found")
        self.assertEqual((doc["source"], doc["previousRunId"], doc["previousHeadSha"], doc["compareStatus"]), ("search", 800, PREV, "ahead"))
        self.assertEqual([c["subject"] for c in doc["commits"]], ["Merge branch 'main'", "Add the rounding test"])
        self.assertEqual([c["merge"] for c in doc["commits"]], [True, False])
        self.assertEqual(doc["files"], ["src/orders/pricing.ts", "README.md"])
        self.assertFalse(doc["workflowMismatch"])
        self.assertFalse(doc["trustedPathsChanged"])
        self.assertEqual(doc["previousPolicySha256"], "e" * 64)
        self.assertEqual([f["fingerprint"] for f in doc["findings"]], [fp(1), fp(2)])
        self.assertEqual(doc["kind"], "eip-previous-review")

    def test_fork_and_other_base_make_no_api_call(self):
        self.assertEqual(self.lookup(EIP_HEAD_REPO_FORK="true")["status"], "fork")
        self.assertEqual(self.lookup(EIP_BASE_REF="release/1.x")["status"], "not-default-base")
        self.assertEqual(self.gh.calls, [])

    def test_a_workflow_ref_of_another_repository_is_unavailable(self):
        doc = self.lookup(EIP_WORKFLOW_REF=f"other-co/tools/{WORKFLOW}@refs/heads/main")
        self.assertEqual((doc["status"], doc["reason"]), ("unavailable", "workflow-unknown"))

    def test_the_marker_run_wins_only_when_no_newer_run_counts(self):
        comments = [{"user": {"login": "github-actions[bot]"}, "body": f"<!-- REVIEW_HOST_REPORT -->\n**Run:** x\n<!-- eip-last-reviewed head={OLDER} run=700 -->"}]
        setup(self.gh, [run(700, head=OLDER)], comments=comments)
        self.gh.routes[f"repos/{REPO}/actions/workflows/eip-review.yml/runs"] = {"workflow_runs": []}  # beyond the search page
        doc = self.lookup()
        self.assertEqual((doc["source"], doc["previousRunId"], doc["previousHeadSha"]), ("marker", 700, OLDER))
        setup(self.gh, [run(800), run(700, head=OLDER)], comments=comments)
        doc = self.lookup()
        self.assertEqual((doc["source"], doc["previousRunId"]), ("search", 800))

    def test_a_marker_run_newer_than_this_run_is_ignored(self):
        comments = [{"user": {"login": "github-actions[bot]"}, "body": f"<!-- REVIEW_HOST_REPORT -->\n<!-- eip-last-reviewed head={OLDER} run=950 -->"}]
        setup(self.gh, [run(800)], comments=comments)
        self.gh.routes[f"repos/{REPO}/actions/runs/950"] = run(950, head=OLDER)
        doc = self.lookup()
        self.assertEqual((doc["source"], doc["previousRunId"]), ("search", 800))
        self.assertNotIn(f"repos/{REPO}/actions/runs/950/artifacts?name=eip-findings&per_page=100", self.gh.calls)

    def test_an_artefact_of_another_run_does_not_count(self):
        setup(self.gh, [run(820), run(810, head=OLDER)],
              artefacts={820: [{"id": 8200, "name": "eip-findings", "expired": False, "size_in_bytes": 100, "workflow_run": {"id": 810, "head_sha": PREV}}]})
        doc = self.lookup()
        self.assertEqual((doc["status"], doc["previousRunId"]), ("found", 810))
        self.assertNotIn(f"repos/{REPO}/actions/artifacts/8200/zip", self.gh.calls)

    def test_an_earlier_run_on_the_same_head_compares_as_no_new_commits(self):
        setup(self.gh, [run(850, head=HEAD), run(800)], compare={"status": "identical", "total_commits": 0, "commits": [], "files": []},
              blobs={DEFAULT_SHA: BLOB, HEAD: BLOB, BASE: BLOB})
        doc = self.lookup()
        self.assertEqual((doc["status"], doc["previousRunId"], doc["previousHeadSha"], doc["compareStatus"]), ("found", 850, HEAD, "identical"))
        self.assertFalse(doc["workflowMismatch"])
        # A re-run keeps its run id, so it never finds itself.
        self.assertEqual(self.lookup(GITHUB_RUN_ID="850")["previousRunId"], 800)

    def test_a_forged_marker_is_checked_like_any_run(self):
        # The marker names a run of another workflow, a person's comment carries another marker, and the bot comment names a
        # head commit that its run does not have: none of them counts, and the search finds run 800.
        other = run(650, head=OLDER, path=".github/workflows/eip-review.yml@x.yml")
        comments = [
            {"user": {"login": "mallory"}, "body": f"<!-- REVIEW_HOST_REPORT -->\n<!-- eip-last-reviewed head={OLDER} run=640 -->"},
            {"user": {"login": "github-actions[bot]"}, "body": f"<!-- REVIEW_HOST_REPORT -->\n<!-- eip-last-reviewed head={OLDER} run=650 -->"},
        ]
        setup(self.gh, [run(800)], comments=comments)
        self.gh.routes[f"repos/{REPO}/actions/runs/650"] = other
        self.assertEqual((self.lookup()["source"], self.lookup()["previousRunId"]), ("search", 800))
        comments[1]["body"] = f"<!-- REVIEW_HOST_REPORT -->\n<!-- eip-last-reviewed head={'8' * 40} run=800 -->"
        self.assertEqual(self.lookup()["source"], "search")
        self.assertNotIn(f"repos/{REPO}/actions/runs/640", self.gh.calls)

    def test_the_search_skips_runs_that_do_not_count(self):
        runs = [
            run(950),                                          # newer than this run
            run(900),                                          # this run (a re-run keeps its id)
            run(880, conclusion="cancelled"),
            run(870, path=".github/workflows/other.yml"),
            run(860, pr=8),
            run(850, base_ref="develop"),
            run(840, head_repo="mallory/acme-orders-web"),
            run(830, event="push"),
            run(820),                                          # no artefact
            run(810, conclusion="failure"),                    # a failed gate still counts
        ]
        setup(self.gh, runs, artefacts={820: []})
        doc = self.lookup()
        self.assertEqual((doc["status"], doc["previousRunId"]), ("found", 810))
        for skipped in (950, 900, 880, 870, 860, 850, 840, 830):
            self.assertNotIn(f"repos/{REPO}/actions/runs/{skipped}/artifacts?name=eip-findings&per_page=100", self.gh.calls)

    def test_no_run_that_counts_is_no_previous_run(self):
        setup(self.gh, [run(800, conclusion="cancelled")])
        self.assertEqual(self.lookup()["status"], "no-previous-run")
        setup(self.gh, [run(800)], artefacts={800: [{"id": 1, "name": "eip-findings", "expired": True, "workflow_run": {"id": 800, "head_sha": PREV}}]})
        self.assertEqual(self.lookup()["status"], "no-previous-run")

    def test_a_rewritten_branch_shows_the_full_review_only(self):
        for compare in ({"status": "diverged"}, {"status": "behind"}):
            setup(self.gh, [run(800)], compare=compare)
            doc = self.lookup()
            self.assertEqual((doc["status"], doc["previousHeadSha"]), ("rewritten", PREV))
        self.gh.routes[f"repos/{REPO}/compare/{PREV}...{HEAD}"] = None  # 404: the commit is gone
        self.assertEqual(self.lookup()["status"], "rewritten")

    def test_a_workflow_blob_mismatch_is_a_warning(self):
        for blobs in ({DEFAULT_SHA: BLOB, PREV: "2" * 40, BASE: BLOB}, {DEFAULT_SHA: BLOB, PREV: BLOB, BASE: "2" * 40}):
            setup(self.gh, [run(800)], blobs=blobs)
            doc = self.lookup()
            self.assertEqual(doc["status"], "found")
            self.assertTrue(doc["workflowMismatch"])

    def test_trusted_paths_since_are_flagged(self):
        for path in (".github/workflows/eip-review.yml", ".github/eip/policy.yml", ".github/eip/baseline-decisions.json"):
            setup(self.gh, [run(800)], compare={"status": "ahead", "total_commits": 1, "commits": [], "files": [{"filename": path}]})
            self.assertTrue(self.lookup()["trustedPathsChanged"], path)
        setup(self.gh, [run(800)], compare={"status": "ahead", "total_commits": 1, "commits": [], "files": [{"filename": "policy/eip.yml"}]})
        self.assertTrue(self.lookup(EIP_POLICY_PATH="./policy/eip.yml")["trustedPathsChanged"])

    def test_an_api_failure_is_unavailable(self):
        setup(self.gh, [run(800)])
        self.gh.routes[f"repos/{REPO}/actions/workflows/eip-review.yml/runs"] = RuntimeError("HTTP 403")
        doc = self.lookup()
        self.assertEqual((doc["status"], doc["reason"]), ("unavailable", "api-failed"))


class HostileArtefactTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)

    def lookup(self, **kwargs):
        gh = FakeGh()
        setup(gh, [run(800)], **kwargs)
        return fpr.lookup(gh, fpr.context(context()), Path(self.tmp.name))

    def assert_refused(self, reason, **kwargs):
        doc = self.lookup(**kwargs)
        self.assertEqual((doc["status"], doc["reason"]), ("refused", reason))
        self.assertNotIn("findings", doc)

    def test_the_zip_must_hold_only_a_small_regular_findings_json(self):
        good = json.dumps(findings_doc([finding(1)])).encode()
        self.assert_refused("bad-artefact", zip_data=zip_bytes([("findings.json", good), ("extra.txt", b"x")]))
        self.assert_refused("bad-artefact", zip_data=zip_bytes([("../findings.json", good)]))
        self.assert_refused("bad-artefact", zip_data=zip_bytes([("findings.json", (b"/etc/passwd", stat.S_IFLNK | 0o777))]))
        self.assert_refused("bad-artefact", zip_data=zip_bytes([("findings.json", b" " * (fpr.FINDINGS_CAP + 1))]))
        self.assert_refused("bad-artefact", zip_data=b"not a zip")
        self.assert_refused("bad-artefact", artefacts={800: [{"id": 8000, "name": "eip-findings", "expired": False, "size_in_bytes": fpr.ZIP_CAP + 1,
                                                              "workflow_run": {"id": 800, "head_sha": PREV}}]})

    def test_the_content_must_match_the_run(self):
        self.assert_refused("bad-artefact", zip_data=zip_bytes([("findings.json", b'{"findings": [NaN]}')]))
        self.assert_refused("bad-artefact", zip_data=zip_bytes([("findings.json", b"[]")]))
        self.assert_refused("unsupported-schema", doc=findings_doc([], version="2.0"))
        self.assert_refused("unsupported-schema", doc=findings_doc([], version=1.6))
        self.assert_refused("head-mismatch", doc=findings_doc([], head=OLDER))
        self.assert_refused("repository-mismatch", doc=findings_doc([], repo="mallory/acme-orders-web"))
        self.assert_refused("bad-artefact", doc=dict(findings_doc([]), findings={"a": 1}))

    def test_only_valid_active_deterministic_findings_are_read(self):
        doc = self.lookup(doc=findings_doc([
            finding(1, rule="[x](https://example.test)", severity="Critical", File="a" * 5000),
            finding(2, IsSuppressed=True),
            finding(3, rule="EIP-Config"),
            finding(4, sourcePlugin="AICodeReview"),
            dict(finding(5), fingerprintV2=fp(0xab).upper()),
            dict(finding(6), fingerprintV2=None),
            finding(1, rule="Duplicate"),
            "not an object",
        ], policy="<script>"))
        self.assertEqual(doc["status"], "found")
        only = doc["findings"]
        self.assertEqual([f["fingerprint"] for f in only], [fp(1)])
        self.assertEqual((only[0]["rule"], only[0]["severity"], len(only[0]["file"])), (None, None, fpr.TEXT_MAX))
        self.assertIsNone(doc["previousPolicySha256"])

    def test_at_most_5000_findings_are_read(self):
        doc = self.lookup(doc=findings_doc([finding(i) for i in range(fpr.FINDINGS_MAX + 50)]))
        self.assertEqual(len(doc["findings"]), fpr.FINDINGS_MAX)


class MainTests(unittest.TestCase):
    def test_writes_the_file_and_one_notice(self):
        with tempfile.TemporaryDirectory() as tmp:
            gh = FakeGh()
            setup(gh, [run(800)])
            out = Path(tmp, "eip-previous-review", "previous-review.json")
            buf = io.StringIO()
            with redirect_stdout(buf):
                code = fpr.main([], context(EIP_OUT=str(out)), gh)
            self.assertEqual(code, 0)
            self.assertEqual(json.loads(out.read_text())["status"], "found")
            self.assertIn("::notice title=EIP since last review::found the last reviewed commit.", buf.getvalue())

    def test_not_a_pull_request_writes_nothing_and_a_wiring_fault_fails(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp, "previous-review.json")
            with redirect_stdout(io.StringIO()):
                self.assertEqual(fpr.main([], context(EIP_EVENT_NAME="merge_group", EIP_OUT=str(out)), FakeGh()), 0)
            self.assertFalse(out.exists())
            with redirect_stdout(io.StringIO()), unittest.mock.patch("sys.stderr", io.StringIO()):
                self.assertEqual(fpr.main([], context(EIP_HEAD_SHA="not-a-sha", EIP_OUT=str(out)), FakeGh()), 1)
            self.assertFalse(out.exists())


import unittest.mock  # noqa: E402  (used by MainTests)

if __name__ == "__main__":
    unittest.main()
