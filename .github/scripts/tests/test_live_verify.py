"""Unit tests for live-verify.py with stubbed gh calls."""
import base64
import importlib.util
import io
import json
import os
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[3]
spec = importlib.util.spec_from_file_location("live_verify", ROOT / ".github/scripts/live-verify.py")
lv = importlib.util.module_from_spec(spec)
spec.loader.exec_module(lv)

SBOM = {"bomFormat": "CycloneDX", "components": [{"name": "a"}, {"name": "b"}]}
DIGEST = "a" * 64


def statement(predicate=SBOM, digest=DIGEST, ptype=lv.SBOM_PREDICATE_TYPE):
    return {"predicateType": ptype, "subject": [{"name": "x", "digest": {"sha256": digest}}], "predicate": predicate}


def verify_output(*statements):
    return json.dumps([{"verificationResult": {"statement": s}} for s in statements])


class Env(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.env = {"GITHUB_REPOSITORY": "acme-co/acme-eip", "GITHUB_RUN_ID": "42", "GITHUB_SERVER_URL": "https://github.com",
                    "GITHUB_SHA": "0" * 40, "EIP_LV_RESULTS": os.path.join(self.tmp.name, "results")}

    def record(self, check_id):
        return json.loads(Path(self.env["EIP_LV_RESULTS"], check_id + ".json").read_text())


class CompareTests(unittest.TestCase):
    def test_match(self):
        ok, message = lv.compare_sbom(verify_output(statement()), json.dumps(SBOM).encode(), DIGEST)
        self.assertTrue(ok, message)
        self.assertIn("2 components", message)

    def test_key_order_does_not_matter(self):
        reordered = {"components": SBOM["components"], "bomFormat": "CycloneDX"}
        self.assertTrue(lv.compare_sbom(verify_output(statement(reordered)), json.dumps(SBOM).encode(), DIGEST)[0])

    def test_different_predicate_digest_or_type_fails(self):
        sbom = json.dumps(SBOM).encode()
        self.assertFalse(lv.compare_sbom(verify_output(statement({"bomFormat": "other"})), sbom, DIGEST)[0])
        self.assertFalse(lv.compare_sbom(verify_output(statement(digest="b" * 64)), sbom, DIGEST)[0])
        self.assertFalse(lv.compare_sbom(verify_output(statement(ptype="https://slsa.dev/provenance/v1")), sbom, DIGEST)[0])
        self.assertFalse(lv.compare_sbom("not json", sbom, DIGEST)[0])

    def test_statement_read_from_the_bundle_payload(self):
        payload = base64.b64encode(json.dumps(statement()).encode()).decode()
        out = json.dumps([{"attestation": {"bundle": {"dsseEnvelope": {"payload": payload}}}}])
        self.assertTrue(lv.compare_sbom(out, json.dumps(SBOM).encode(), DIGEST)[0])


class HelperTests(unittest.TestCase):
    def test_clean_neutralises_markup_and_control_characters(self):
        text = lv.clean("a|b `c` <d> [e](f) @g\nh‮")
        for char in "|`<>[]@\n‮":
            self.assertNotIn(char, text)

    def test_github_url_accepts_only_github(self):
        self.assertTrue(lv.github_url("https://github.com/acme-co/r/actions/runs/1"))
        self.assertEqual(lv.github_url("https://evil.example/x"), "")
        self.assertEqual(lv.github_url("javascript:alert(1)"), "")

    def test_tag_pattern(self):
        for good in ("v1.2.3", "v10.0.0-rc.1"):
            self.assertTrue(lv.TAG_PATTERN.match(good), good)
        for bad in ("1.2.3", "v1.2", "v1.2.3;rm", "v1.2.3 ", "v1.2.3\n", "latest", "v1.2.3-rc 1"):
            self.assertFalse(lv.TAG_PATTERN.match(bad), bad)

    def test_banner_expectation(self):
        self.assertTrue(lv.banner_expected([".github/workflows/x.yml"]))
        self.assertTrue(lv.banner_expected([".github/eip/policy.yml"]))
        self.assertTrue(lv.banner_expected([".github/eip-self-test/policy.yml"]))
        self.assertFalse(lv.banner_expected(["docs/a.md", ".github/scripts/a.sh"]))


class ReleaseTests(Env):
    def run_release(self, gh_replies, tag=""):
        self.env["EIP_LV_TAG"] = tag

        def fake_gh(args, env=None, binary=False):
            key = " ".join(args[:2]) if args[0] != "api" else args[1]
            for pattern, reply in gh_replies.items():
                if key.startswith(pattern):
                    if isinstance(reply, lv.GhError):
                        raise reply
                    return reply
            raise lv.GhError("unexpected " + key)
        with mock.patch.object(lv, "run_gh", fake_gh):
            return lv.release_check(self.env)

    def test_invalid_tag_fails_all_three(self):
        self.assertEqual(self.run_release({}, tag="v1;rm"), 1)
        for cid in ("release-download", "release-sbom-attestation", "release-binary-version"):
            self.assertEqual(self.record(cid)["result"], "fail")

    def test_no_release_is_unavailable(self):
        self.assertEqual(self.run_release({"repos/acme-co/acme-eip/releases?": "[]"}), 0)
        self.assertEqual(self.record("release-download")["result"], "unavailable")

    def test_drafts_are_skipped_and_assets_missing_is_unavailable(self):
        replies = {
            "repos/acme-co/acme-eip/releases?": json.dumps([{"draft": True, "tag_name": "v9.9.9"}, {"tag_name": "v1.2.3"}]),
            "repos/acme-co/acme-eip/releases/tags/v1.2.3": json.dumps({"html_url": "https://github.com/acme-co/acme-eip/releases/tag/v1.2.3", "assets": []}),
        }
        self.assertEqual(self.run_release(replies), 0)
        record = self.record("release-sbom-attestation")
        self.assertEqual(record["result"], "unavailable")
        self.assertIn("v1.2.3", record["detail"])
        self.assertTrue(record["evidenceUrl"].startswith("https://github.com/"))

    def test_explicit_missing_release_fails(self):
        replies = {"repos/acme-co/acme-eip/releases/tags/": lv.GhError("HTTP 404")}
        self.assertEqual(self.run_release(replies, tag="v1.2.3"), 1)
        self.assertEqual(self.record("release-download")["result"], "fail")

    def test_full_pass_with_stubbed_download_script_and_binary(self):
        commit = "c" * 40
        archive = b"archive-bytes"
        sbom_bytes = json.dumps(SBOM).encode()
        import hashlib
        archive_sha = hashlib.sha256(archive).hexdigest()
        sbom_sha = hashlib.sha256(sbom_bytes).hexdigest()

        def fake_gh(args, env=None, binary=False):
            if args[0] == "release":
                dest = Path(args[args.index("--dir") + 1])
                dest.mkdir(parents=True)
                (dest / lv.ARCHIVE).write_bytes(archive)
                (dest / (lv.ARCHIVE + ".sha256")).write_text(archive_sha + "  " + lv.ARCHIVE)
                (dest / lv.SBOM).write_bytes(sbom_bytes)
                (dest / (lv.SBOM + ".sha256")).write_text(sbom_sha + "  " + lv.SBOM)
                return ""
            if args[0] == "attestation":
                self.assertIn("--predicate-type", args)
                self.assertIn("--deny-self-hosted-runners", args)
                return verify_output(statement(digest=archive_sha))
            path = args[1]
            if path.endswith("/releases?per_page=10"):
                return json.dumps([{"tag_name": "v1.2.3"}])
            if "/releases/tags/" in path:
                return json.dumps({"html_url": "https://github.com/acme-co/acme-eip/releases/tag/v1.2.3",
                                   "assets": [{"name": n} for n in (lv.ARCHIVE, lv.ARCHIVE + ".sha256", lv.SBOM, lv.SBOM + ".sha256")]})
            if "/commits/" in path:
                return json.dumps({"sha": commit})
            raise lv.GhError("unexpected " + path)

        def fake_fetch(values):
            self.assertEqual(values["EIP_EXPECTED_COMMIT"], commit)
            os.makedirs(values["EIP_DEST_DIR"])
            Path(values["EIP_DEST_DIR"], "ReviewHost").write_text("x")
            return 0, "done"

        with mock.patch.object(lv, "run_gh", fake_gh), mock.patch.object(lv, "fetch_script", fake_fetch), \
                mock.patch.object(lv, "version_of", lambda b: (0, "EIP Review Host 1.2.3+" + "c" * 12)):
            self.assertEqual(lv.release_check(self.env), 0)
        for cid in ("release-download", "release-sbom-attestation", "release-binary-version"):
            self.assertEqual(self.record(cid)["result"], "pass", cid)

        with mock.patch.object(lv, "run_gh", fake_gh), mock.patch.object(lv, "fetch_script", fake_fetch), \
                mock.patch.object(lv, "version_of", lambda b: (0, "EIP Review Host 1.2.3+other")):
            self.assertEqual(lv.release_check(self.env), 1)
        self.assertEqual(self.record("release-binary-version")["result"], "fail")


class CodeScanningTests(Env):
    def run_check(self, analyses):
        def fake_gh(args, env=None, binary=False):
            if isinstance(analyses, lv.GhError) and "code-scanning" in args[1]:
                raise analyses
            return json.dumps({"default_branch": "master"} if args[1].endswith("acme-eip") else analyses)
        with mock.patch.object(lv, "run_gh", fake_gh):
            return lv.code_scanning_check(self.env)

    def test_found_on_default_branch(self):
        rows = [{"tool": {"name": "EIP"}, "ref": "refs/heads/master", "created_at": "2026-12-01T00:00:00Z", "category": "eip-review", "results_count": 3}]
        self.assertEqual(self.run_check(rows), 0)
        self.assertEqual(self.record("code-scanning-upload")["result"], "pass")
        self.assertIn("default branch", self.record("code-scanning-upload")["detail"])

    def test_found_only_on_a_pull_request_ref(self):
        rows = [{"tool": {"name": "EIP"}, "ref": "refs/pull/5/merge", "created_at": "2026-12-01T00:00:00Z", "category": "eip-review"}]
        self.assertEqual(self.run_check(rows), 0)
        self.assertIn("none on the default branch", self.record("code-scanning-upload")["detail"])

    def test_other_tools_only_fails(self):
        self.assertEqual(self.run_check([{"tool": {"name": "CodeQL"}, "ref": "refs/heads/master"}]), 1)
        self.assertEqual(self.record("code-scanning-upload")["result"], "fail")

    def test_unreadable_is_unavailable(self):
        self.assertEqual(self.run_check(lv.GhError("HTTP 403")), 0)
        self.assertEqual(self.record("code-scanning-upload")["result"], "unavailable")


def zip_of(name, content):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        archive.writestr(name, content)
    return buffer.getvalue()


class PrArtefactTests(Env):
    ROWS = [{"id": r, "status": "ok"} for r in sorted(lv.SETUP_STATUS_ROWS)]

    def run_check(self, files, comment_body, rows=None, expired=False):
        run = {"id": 7, "conclusion": "success", "head_repository": {"full_name": "acme-co/acme-eip"},
               "html_url": "https://github.com/acme-co/acme-eip/actions/runs/7", "pull_requests": [{"number": 5}]}
        doc = {"schemaVersion": "1.0", "rows": rows or self.ROWS}

        def fake_gh(args, env=None, binary=False):
            path = args[1]
            if "/workflows/" in path:
                return json.dumps({"workflow_runs": [run]})
            if path.endswith("/artifacts?per_page=100"):
                return json.dumps({"artifacts": [{"id": 9, "name": "eip-self-test-setup-status", "expired": expired}]})
            if path.endswith("/zip"):
                return zip_of("setup-status.json", json.dumps(doc))
            if "/issues/5/comments" in path:
                return json.dumps([{"body": lv.COMMENT_MARKER + "\n" + comment_body, "user": {"login": "github-actions[bot]"}}])
            if "/pulls/5/files" in path:
                return json.dumps([{"filename": f} for f in files])
            raise lv.GhError("unexpected " + path)
        with mock.patch.object(lv, "run_gh", fake_gh):
            return lv.pr_artefacts_check(self.env)

    def test_pass_when_banner_matches_changed_files(self):
        self.assertEqual(self.run_check([".github/workflows/a.yml"], "This pull request changes the workflow that runs EIP (x)."), 0)
        self.assertEqual(self.record("setup-status-artefact")["result"], "pass")
        self.assertEqual(self.record("caller-banner-comment")["result"], "pass")
        self.assertEqual(self.run_check(["docs/a.md"], "no banner"), 0)
        self.assertEqual(self.record("caller-banner-comment")["result"], "pass")

    def test_banner_mismatch_fails(self):
        self.assertEqual(self.run_check([".github/workflows/a.yml"], "no banner"), 1)
        self.assertEqual(self.record("caller-banner-comment")["result"], "fail")
        self.assertEqual(self.run_check(["docs/a.md"], "This pull request changes files that run or configure EIP"), 1)

    def test_wrong_rows_fail(self):
        self.assertEqual(self.run_check(["docs/a.md"], "x", rows=[{"id": "code-scanning", "status": "ok"}]), 1)
        self.assertEqual(self.record("setup-status-artefact")["result"], "fail")

    def test_expired_artefact_is_unavailable(self):
        self.assertEqual(self.run_check(["docs/a.md"], "x", expired=True), 0)
        self.assertEqual(self.record("setup-status-artefact")["result"], "unavailable")


class ReportsTests(Env):
    def test_trend_and_delivery_records(self):
        with tempfile.TemporaryDirectory() as out:
            Path(out, "trend-report.json").write_text(json.dumps({"schemaVersion": "1.2", "runs": {"analysed": 4}}))
            Path(out, "outcomes.json").write_text(json.dumps({"schemaVersion": "1.0"}))
            Path(out, "delivery.json").write_text(json.dumps({"schemaVersion": "1.0", "pullRequests": {"analysed": 0}}))
            self.assertTrue(lv.trend_record(self.env, out, "eip-self-test", 28, ""))
            self.assertEqual(self.record("trend-report-scripts")["result"], "pass")
            self.assertTrue(lv.delivery_record(self.env, out, 28, ""))
            self.assertEqual(self.record("delivery-metrics-scripts")["result"], "unavailable")
            Path(out, "trend-report.json").write_text(json.dumps({"schemaVersion": "2.0", "runs": {"analysed": 4}}))
            self.assertFalse(lv.trend_record(self.env, out, "eip-self-test", 28, ""))
            self.assertEqual(self.record("trend-report-scripts")["result"], "fail")

    def test_window_validation(self):
        for env in ({"EIP_LV_PREFIX": "a b"}, {"EIP_LV_DAYS": "0"}, {"EIP_LV_DAYS": "91"}, {"EIP_LV_DAYS": "x"}, {"EIP_LV_PREFIX": "../x"}):
            with self.assertRaises(SystemExit):
                lv.window(env)
        self.assertEqual(lv.window({}), ("eip-self-test", 28))


class SummaryTests(Env):
    def test_missing_records_fail_selected_groups_and_skip_others(self):
        lv.write_record(self.env, "release-download", "pass", "ok")
        self.env["EIP_LV_CHECKS"] = "release"
        doc = lv.build_summary(self.env)
        by_id = {r["id"]: r for r in doc["results"]}
        self.assertEqual(by_id["release-download"]["result"], "pass")
        self.assertEqual(by_id["release-binary-version"]["result"], "fail")
        self.assertEqual(by_id["trend-report-scripts"]["result"], "skipped")
        self.assertEqual(by_id["sandbox-baseline"]["result"], "needs-owner-sandbox")
        self.assertEqual(doc["runUrl"], "https://github.com/acme-co/acme-eip/actions/runs/42")
        self.assertEqual(sum(doc["counts"].values()), len(doc["results"]))

    def test_summary_files_and_exit_code(self):
        for check in lv.CHECKS:
            lv.write_record(self.env, check[0], "pass", "fine | `x`")
        self.env["EIP_LV_OUT"] = os.path.join(self.tmp.name, "out")
        self.env["GITHUB_STEP_SUMMARY"] = os.path.join(self.tmp.name, "summary.md")
        self.assertEqual(lv.summary_command(self.env), 0)
        doc = json.loads(Path(self.env["EIP_LV_OUT"], "live-verify.json").read_text())
        self.assertEqual(doc["schemaVersion"], "1.0")
        text = Path(self.env["GITHUB_STEP_SUMMARY"]).read_text()
        self.assertIn("| Capability | Result | Run URL | Detail |", text)
        for row in text.splitlines():
            if row.startswith("| ") and "Capability" not in row:
                self.assertEqual(row.count("|"), 5, row)
        lv.write_record(self.env, "release-download", "fail", "bad")
        self.assertEqual(lv.summary_command(self.env), 1)

    def test_invalid_checks_value_is_refused(self):
        self.env["EIP_LV_CHECKS"] = "everything"
        with self.assertRaises(SystemExit):
            lv.build_summary(self.env)

    def test_every_check_row_names_a_ledger_row_of_the_status_page(self):
        page = (ROOT / "docs/verification-status.md").read_text()
        for check in lv.CHECKS:
            self.assertIn("| " + check[3].replace("(`merge_group`)", "(`merge_group`)"), page, check[0])


if __name__ == "__main__":
    unittest.main()
