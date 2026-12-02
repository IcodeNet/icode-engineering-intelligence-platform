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


def subprocess_timeout(*args, **kwargs):
    import subprocess
    raise subprocess.TimeoutExpired("bash", 1)


class Env(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.env = {"GITHUB_REPOSITORY": "acme-co/acme-eip", "GITHUB_RUN_ID": "42", "GITHUB_SERVER_URL": "https://github.com",
                    "GITHUB_SHA": "0" * 40, "EIP_LV_RESULTS": os.path.join(self.tmp.name, "results"), "RUNNER_ARCH": "X64"}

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

    def test_plain_keeps_characters_and_drops_control_characters(self):
        self.assertEqual(lv.plain("from github-actions[bot] <a> & b\n\u202e|"), "from github-actions[bot] <a> & b |")
        self.assertEqual(lv.plain("x" * 500, 10), "x" * 10)

    def test_clean_truncates_before_expanding_entities(self):
        self.assertEqual(lv.clean("[[[", 2), "&#91;&#91;")
        self.assertEqual(lv.clean("a&b", 2), "a&amp;")
        self.assertNotRegex(lv.clean("|" * 50, 7), r"&[#a-z0-9]*$")

    def test_notice_encodes_percent_and_line_breaks(self):
        self.assertEqual(lv.workflow_command_data("50% a\r\nb"), "50%25 a%0D%0Ab")
        out = io.StringIO()
        with mock.patch("sys.stdout", out):
            lv.notice("error", "100% done\nnext")
        self.assertEqual(out.getvalue().strip(), "::error title=EIP live verify::100%25 done next")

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

    def stub_release(self, **flags):
        import hashlib
        commit = "c" * 40
        archive, sbom_bytes = b"archive-bytes", json.dumps(SBOM).encode()
        archive_sha = hashlib.sha256(archive).hexdigest()
        sbom_sha = "0" * 64 if flags.get("bad_sbom_sum") else hashlib.sha256(sbom_bytes).hexdigest()

        def fake_gh(args, env=None, binary=False):
            if args[0] == "release":
                if flags.get("download_error"):
                    raise lv.GhError("HTTP 500: boom")
                dest = Path(args[args.index("--dir") + 1])
                dest.mkdir(parents=True)
                (dest / lv.ARCHIVE).write_bytes(archive)
                (dest / (lv.ARCHIVE + ".sha256")).write_text(archive_sha)
                (dest / lv.SBOM).write_bytes(sbom_bytes)
                (dest / (lv.SBOM + ".sha256")).write_text(sbom_sha)
                return ""
            if args[0] == "attestation":
                if flags.get("attest_error"):
                    raise lv.GhError("verification failed")
                return flags.get("attest_output") or verify_output(statement(digest=archive_sha))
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
            if flags.get("fetch_fails"):
                return 1, "::error::build provenance verification failed"
            os.makedirs(values["EIP_DEST_DIR"])
            Path(values["EIP_DEST_DIR"], "ReviewHost").write_text("x")
            return 0, "done"
        patches = [mock.patch.object(lv, "run_gh", fake_gh), mock.patch.object(lv, "fetch_script", fake_fetch),
                   mock.patch.object(lv, "version_of", lambda b: (0, "EIP Review Host 1.2.3+" + "c" * 12))]
        for patch in patches:
            patch.start()
            self.addCleanup(patch.stop)

    def test_attestation_error_and_unknown_shape_fail(self):
        self.stub_release(attest_error=True)
        self.assertEqual(lv.release_check(self.env), 1)
        self.assertEqual(self.record("release-sbom-attestation")["result"], "fail")
        self.assertEqual(self.record("release-download")["result"], "pass")

    def test_unknown_attestation_shape_fails(self):
        for output in ('{"unexpected": true}', "[]", "[1, 2]", "not json", '[{"verificationResult": {"statement": {"subject": "x", "predicateType": "https://cyclonedx.org/bom"}}}]'):
            self.stub_release(attest_output=output)
            self.assertEqual(lv.release_check(self.env), 1, output)
            self.assertEqual(self.record("release-sbom-attestation")["result"], "fail", output)

    def test_sbom_checksum_mismatch_fails(self):
        self.stub_release(bad_sbom_sum=True)
        self.assertEqual(lv.release_check(self.env), 1)
        self.assertIn("checksum", self.record("release-sbom-attestation")["detail"])

    def test_download_error_fails_all(self):
        self.stub_release(download_error=True)
        self.assertEqual(lv.release_check(self.env), 1)
        for cid in ("release-download", "release-sbom-attestation", "release-binary-version"):
            self.assertEqual(self.record(cid)["result"], "fail", cid)

    def test_fetch_script_failure_fails_download_and_skips_version(self):
        self.stub_release(fetch_fails=True)
        self.assertEqual(lv.release_check(self.env), 1)
        self.assertEqual(self.record("release-download")["result"], "fail")
        self.assertEqual(self.record("release-binary-version")["result"], "unavailable")

    def test_unexpected_exception_becomes_a_fail_record(self):
        self.stub_release()
        with mock.patch.object(lv, "fetch_script", side_effect=subprocess_timeout):
            self.assertEqual(lv.release_check(self.env), 1)
        self.assertEqual(self.record("release-download")["result"], "fail")
        with mock.patch.object(lv, "gh_json", return_value=["not", "an", "object"]):
            self.env["EIP_LV_TAG"] = "v1.2.3"
            os.remove(os.path.join(self.env["EIP_LV_RESULTS"], "release-download.json"))
            self.assertEqual(lv.release_check(self.env), 1)

    def test_server_error_reading_the_release_fails(self):
        self.env["EIP_LV_TAG"] = "v1.2.3"
        with mock.patch.object(lv, "run_gh", side_effect=lv.GhError("HTTP 503: unavailable")):
            self.assertEqual(lv.release_check(self.env), 1)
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


class RunnerArchTests(unittest.TestCase):
    def test_environment_value_wins(self):
        with mock.patch.object(lv.platform, "machine", return_value="x86_64"):
            self.assertEqual(lv.runner_arch({"RUNNER_ARCH": "ARM64"}), "ARM64")

    def test_machine_mapping_when_unset(self):
        for machine, expected in (("x86_64", "X64"), ("AMD64", "X64"), ("aarch64", "ARM64"), ("arm64", "ARM64"), ("riscv64", "")):
            with mock.patch.object(lv.platform, "machine", return_value=machine):
                self.assertEqual(lv.runner_arch({}), expected, machine)
                self.assertEqual(lv.runner_arch({"RUNNER_ARCH": " "}), expected, machine)

    def test_fetch_script_environment_carries_runner_arch(self):
        seen = {}

        def fake_run(command, **kwargs):
            seen.update(kwargs["env"])
            return mock.Mock(returncode=0, stdout=b"done", stderr=b"")
        with mock.patch.object(lv.subprocess, "run", fake_run):
            self.assertEqual(lv.fetch_script({"EIP_VERSION": "v1.2.3", "RUNNER_ARCH": "ARM64"}), (0, "done"))
        self.assertEqual(seen["RUNNER_ARCH"], "ARM64")
        self.assertEqual(seen["EIP_VERSION"], "v1.2.3")


class ReleaseArchitectureTests(Env):
    """Both architectures are downloaded and verified; only the binary of the runner's own architecture runs."""
    COMMIT = "c" * 40

    def stub(self, arm64=True, arm64_fetch_fails=False, version=None):
        import hashlib
        self.fetches, self.attested, self.versions = [], [], []
        names = [lv.archive_of("linux-x64"), lv.sbom_of("linux-x64")]
        if arm64:
            names += [lv.archive_of("linux-arm64"), lv.sbom_of("linux-arm64")]
        sbom_bytes = json.dumps(SBOM).encode()

        def archive_bytes(name):
            return ("archive " + name).encode()

        def fake_gh(args, env=None, binary=False):
            if args[0] == "release":
                dest = Path(args[args.index("--dir") + 1])
                dest.mkdir(parents=True)
                for name in names:
                    if name.endswith(".tar.gz"):
                        (dest / name).write_bytes(archive_bytes(name))
                        (dest / (name + ".sha256")).write_text(hashlib.sha256(archive_bytes(name)).hexdigest())
                    else:
                        (dest / name).write_bytes(sbom_bytes)
                        (dest / (name + ".sha256")).write_text(hashlib.sha256(sbom_bytes).hexdigest())
                return ""
            if args[0] == "attestation":
                self.attested.append(os.path.basename(args[2]))
                return verify_output(statement(digest=hashlib.sha256(Path(args[2]).read_bytes()).hexdigest()))
            path = args[1]
            if path.endswith("/releases?per_page=10"):
                return json.dumps([{"tag_name": "v1.2.3"}])
            if "/releases/tags/" in path:
                return json.dumps({"html_url": "https://github.com/acme-co/acme-eip/releases/tag/v1.2.3",
                                   "assets": [{"name": n} for n in names + [n + ".sha256" for n in names]]})
            if "/commits/" in path:
                return json.dumps({"sha": self.COMMIT})
            raise lv.GhError("unexpected " + path)

        def fake_fetch(values):
            self.fetches.append(values)
            if arm64_fetch_fails and values["RUNNER_ARCH"] == "ARM64":
                return 1, "::error::build provenance verification failed for eip-review-host-linux-arm64.tar.gz"
            os.makedirs(values["EIP_DEST_DIR"])
            Path(values["EIP_DEST_DIR"], "ReviewHost").write_text("x")
            return 0, "done"

        def fake_version(binary):
            self.versions.append(binary)
            return 0, version or "EIP Review Host 1.2.3+" + "c" * 12
        for patch in (mock.patch.object(lv, "run_gh", fake_gh), mock.patch.object(lv, "fetch_script", fake_fetch),
                      mock.patch.object(lv, "version_of", fake_version)):
            patch.start()
            self.addCleanup(patch.stop)

    def test_both_architectures_pass_and_the_script_gets_each_runner_arch(self):
        self.stub()
        self.assertEqual(lv.release_check(self.env), 0)
        for cid in ("release-download", "release-download-arm64", "release-sbom-attestation",
                    "release-sbom-attestation-arm64", "release-binary-version"):
            self.assertEqual(self.record(cid)["result"], "pass", cid)
        self.assertEqual([f["RUNNER_ARCH"] for f in self.fetches], ["X64", "ARM64"])
        self.assertEqual(len({f["EIP_DEST_DIR"] for f in self.fetches}), 2)
        # The repository verifies its own releases, so it is the signer for both architectures.
        self.assertEqual([f["EIP_SIGNER_REPOSITORY"] for f in self.fetches], [f["EIP_REPOSITORY"] for f in self.fetches])
        self.assertEqual(self.attested, [lv.archive_of("linux-x64"), lv.archive_of("linux-arm64")])
        self.assertIn("linux-arm64", self.record("release-download-arm64")["detail"])

    def test_unset_runner_arch_falls_back_to_the_machine(self):
        self.env.pop("RUNNER_ARCH")
        self.stub()
        with mock.patch.object(lv.platform, "machine", return_value="x86_64"):
            self.assertEqual(lv.release_check(self.env), 0)
        self.assertEqual([f["RUNNER_ARCH"] for f in self.fetches], ["X64", "ARM64"])

    def test_only_the_native_binary_runs(self):
        self.stub()
        lv.release_check(self.env)
        self.assertEqual(len(self.versions), 1)
        self.assertIn("bin-linux-x64", self.versions[0])
        self.env["RUNNER_ARCH"] = "ARM64"
        self.tmp2 = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp2.cleanup)
        self.env["EIP_LV_RESULTS"] = os.path.join(self.tmp2.name, "results")
        self.stub()
        lv.release_check(self.env)
        self.assertEqual(len(self.versions), 1)
        self.assertIn("bin-linux-arm64", self.versions[0])
        self.assertIn("ARM64", self.record("release-binary-version")["detail"])

    def test_unknown_runner_architecture_leaves_the_version_check_unavailable(self):
        self.env["RUNNER_ARCH"] = "ARM"
        self.stub()
        self.assertEqual(lv.release_check(self.env), 0)
        self.assertEqual(self.record("release-binary-version")["result"], "unavailable")
        self.assertEqual(self.record("release-download-arm64")["result"], "pass")

    def test_release_without_arm64_assets_marks_only_the_arm64_records_unavailable(self):
        self.stub(arm64=False)
        self.assertEqual(lv.release_check(self.env), 0)
        self.assertEqual(self.record("release-download-arm64")["result"], "unavailable")
        self.assertEqual(self.record("release-sbom-attestation-arm64")["result"], "unavailable")
        self.assertEqual(self.record("release-download")["result"], "pass")
        self.assertEqual(self.record("release-binary-version")["result"], "pass")
        self.assertEqual([f["RUNNER_ARCH"] for f in self.fetches], ["X64"])

    def test_arm64_failure_fails_only_the_arm64_download(self):
        self.stub(arm64_fetch_fails=True)
        self.assertEqual(lv.release_check(self.env), 1)
        self.assertEqual(self.record("release-download-arm64")["result"], "fail")
        self.assertIn("linux-arm64", self.record("release-download-arm64")["detail"])
        self.assertEqual(self.record("release-download")["result"], "pass")
        self.assertEqual(self.record("release-binary-version")["result"], "pass")

    def test_the_summary_lists_the_arm64_rows(self):
        ids = [check[0] for check in lv.CHECKS]
        for cid in ("release-download-arm64", "release-sbom-attestation-arm64"):
            self.assertIn(cid, ids)


class CodeScanningTests(Env):
    def run_check(self, analyses):
        self.requests = []

        def fake_gh(args, env=None, binary=False):
            self.requests.append(args[1])
            if isinstance(analyses, lv.GhError) and "code-scanning" in args[1]:
                raise analyses
            return json.dumps({"default_branch": "master"} if args[1].endswith("acme-eip") else analyses)
        with mock.patch.object(lv, "run_gh", fake_gh):
            return lv.code_scanning_check(self.env)

    def test_the_request_filters_by_tool_name(self):
        self.run_check([])
        query = next(r for r in self.requests if "code-scanning/analyses" in r)
        self.assertIn("tool_name=EIP", query)

    def test_server_error_fails_and_403_404_are_unavailable(self):
        self.assertEqual(self.run_check(lv.GhError("HTTP 502: Bad Gateway")), 1)
        self.assertEqual(self.record("code-scanning-upload")["result"], "fail")
        self.assertEqual(self.run_check(lv.GhError("HTTP 404: Not Found")), 0)
        self.assertEqual(self.record("code-scanning-upload")["result"], "unavailable")

    def test_non_list_reply_fails(self):
        self.assertEqual(self.run_check({"message": "x"}), 1)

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
        self.assertEqual(self.run_check(lv.GhError("HTTP 403: forbidden")), 0)
        self.assertEqual(self.record("code-scanning-upload")["result"], "unavailable")


def zip_of(name, content):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        archive.writestr(name, content)
    return buffer.getvalue()


class PrArtefactTests(Env):
    ROWS = [{"id": r, "status": "ok"} for r in sorted(lv.SETUP_STATUS_ROWS)]

    def run_check(self, files, comment_body, rows=None, expired=False, head_sha="d" * 40, pr_head="d" * 40, comment_run=7, artefact=None, fail_on=None):
        run = {"id": 7, "head_sha": head_sha, "conclusion": "success", "head_repository": {"full_name": "acme-co/acme-eip"},
               "html_url": "https://github.com/acme-co/acme-eip/actions/runs/7", "pull_requests": [{"number": 5}]}
        doc = {"schemaVersion": "1.0", "rows": rows or self.ROWS}

        def fake_gh(args, env=None, binary=False):
            path = args[1]
            if fail_on and fail_on in path:
                raise lv.GhError("HTTP 500: boom")
            if "/workflows/" in path:
                return json.dumps({"workflow_runs": [run]})
            if path.endswith("/artifacts?per_page=100"):
                return json.dumps({"artifacts": [{"id": 9, "name": "eip-self-test-setup-status", "expired": expired, "size_in_bytes": 100}]})
            if path.endswith("/zip"):
                return artefact if artefact is not None else zip_of("setup-status.json", json.dumps(doc))
            if path.endswith("/pulls/5"):
                return json.dumps({"head": {"sha": pr_head}})
            if "/issues/5/comments" in path:
                return json.dumps([{"body": lv.COMMENT_MARKER + "\n[run](https://github.com/acme-co/acme-eip/actions/runs/{})\n".format(comment_run) + comment_body, "user": {"login": "github-actions[bot]"}}])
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

    def test_comment_of_another_run_or_head_is_unavailable(self):
        self.assertEqual(self.run_check(["docs/a.md"], "x", comment_run=8), 0)
        self.assertEqual(self.record("caller-banner-comment")["result"], "unavailable")
        self.assertEqual(self.run_check(["docs/a.md"], "x", pr_head="e" * 40), 0)
        self.assertEqual(self.record("caller-banner-comment")["result"], "unavailable")

    def test_gh_error_after_the_first_call_is_a_recorded_failure(self):
        self.assertEqual(self.run_check(["docs/a.md"], "x", fail_on="/artifacts?"), 1)
        self.assertEqual(self.record("setup-status-artefact")["result"], "fail")
        self.assertEqual(self.run_check(["docs/a.md"], "x", fail_on="/comments"), 1)
        self.assertEqual(self.record("caller-banner-comment")["result"], "fail")

    def test_unsafe_zips_fail(self):
        good = json.dumps({"schemaVersion": "1.0", "rows": self.ROWS})
        dup = io.BytesIO()
        with zipfile.ZipFile(dup, "w") as archive:
            archive.writestr("setup-status.json", good)
            archive.writestr("setup-status.json", good)
        big = zip_of("setup-status.json", "x" * (lv.MAX_ZIP_MEMBER + 10))
        for label, body in (("not a zip", b"nope"), ("missing member", zip_of("other.json", good)), ("duplicate", dup.getvalue()),
                            ("member over cap", big), ("over download cap", b"x" * (lv.ZIP_CAP + 1))):
            self.assertEqual(self.run_check(["docs/a.md"], "x", artefact=body), 1, label)
            self.assertEqual(self.record("setup-status-artefact")["result"], "fail", label)

    def test_mixed_row_ids_fail_without_a_traceback(self):
        self.assertEqual(self.run_check(["docs/a.md"], "x", rows=[{"id": 1, "status": "ok"}, {"id": "a", "status": "ok"}]), 1)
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

    def run_reports(self, scripts):
        """scripts: a function (args) -> (code, last) that may create the output files, standing in for run_script."""
        with mock.patch.object(lv, "run_script", side_effect=scripts):
            return lv.reports_check(self.env)

    def test_end_to_end_pass(self):
        def scripts(args, env_values=None):
            command = args[1]
            path = lambda flag: args[args.index(flag) + 1]
            if command == "fetch":
                os.makedirs(path("--dest"))
            elif command == "fetch-prs":
                Path(path("--dest")).write_text("{}")
            elif command == "build" and "--prs" not in args:
                os.makedirs(path("--out"))
                Path(path("--out"), "trend-report.json").write_text(json.dumps({"schemaVersion": "1.2", "runs": {"analysed": 3}}))
                Path(path("--out"), "outcomes.json").write_text(json.dumps({"schemaVersion": "1.0"}))
            else:
                os.makedirs(path("--out"))
                Path(path("--out"), "delivery.json").write_text(json.dumps({"schemaVersion": "1.0", "pullRequests": {"analysed": 2}}))
            return 0, "ok"
        self.assertEqual(self.run_reports(scripts), 0)
        self.assertEqual(self.record("trend-report-scripts")["result"], "pass")
        self.assertEqual(self.record("delivery-metrics-scripts")["result"], "pass")

    def test_fetch_failure_fails_both(self):
        self.assertEqual(self.run_reports(lambda args, env_values=None: (1, "gh failed")), 1)
        self.assertEqual(self.record("trend-report-scripts")["result"], "fail")
        self.assertEqual(self.record("delivery-metrics-scripts")["result"], "fail")
        self.assertIn("pull request fetch", self.record("delivery-metrics-scripts")["detail"])

    def test_build_failure_and_missing_runs_directory(self):
        def scripts(args, env_values=None):
            command = args[1]
            if command == "fetch":
                return 0, "ok"  # no runs directory created
            if command == "fetch-prs":
                Path(args[args.index("--dest") + 1]).write_text("{}")
                return 0, "ok"
            return 1, "build failed"
        self.assertEqual(self.run_reports(scripts), 1)
        self.assertIn("build failed", self.record("trend-report-scripts")["detail"])
        self.assertIn("not fetched", self.record("delivery-metrics-scripts")["detail"])

    def test_invalid_window_is_recorded_with_its_reason(self):
        self.env["EIP_LV_DAYS"] = "200"
        self.assertEqual(lv.reports_check(self.env), 1)
        self.assertIn("days must be", self.record("trend-report-scripts")["detail"])

    def test_timeout_is_recorded(self):
        self.assertEqual(self.run_reports(subprocess_timeout), 1)
        self.assertEqual(self.record("trend-report-scripts")["result"], "fail")

    def test_window_validation(self):
        for env in ({"EIP_LV_PREFIX": "--help"}, {"EIP_LV_PREFIX": "-x"}, {"EIP_LV_PREFIX": "a b"}, {"EIP_LV_DAYS": "0"}, {"EIP_LV_DAYS": "91"}, {"EIP_LV_DAYS": "x"}, {"EIP_LV_PREFIX": "../x"}):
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

    def test_log_and_json_keep_plain_text_and_only_the_table_is_escaped(self):
        detail = "no sticky EIP comment from github-actions[bot] <x> & y"
        out = io.StringIO()
        with mock.patch("sys.stdout", out):
            lv.write_record(self.env, "caller-banner-comment", "unavailable", detail)
        self.assertEqual(out.getvalue().strip(), "caller-banner-comment: unavailable - " + detail)
        self.assertEqual(self.record("caller-banner-comment")["detail"], detail)
        doc = lv.build_summary(self.env)
        by_id = {r["id"]: r for r in doc["results"]}
        self.assertEqual(by_id["caller-banner-comment"]["detail"], detail)
        markdown = lv.render_markdown(doc)
        self.assertIn("github-actions&#91;bot&#93; &lt;x&gt; &amp; y", markdown)
        self.assertNotIn("&amp;#91;", markdown)
        self.assertNotIn("github-actions[bot]", markdown)

    def test_evidence_url_is_revalidated(self):
        lv.write_record(self.env, "release-download", "pass", "ok", "https://github.com/acme-co/acme-eip/releases/tag/v1")
        path = os.path.join(self.env["EIP_LV_RESULTS"], "release-download.json")
        record = json.loads(Path(path).read_text())
        record["evidenceUrl"] = "https://evil.example/x"
        Path(path).write_text(json.dumps(record))
        by_id = {r["id"]: r for r in lv.build_summary(self.env)["results"]}
        self.assertEqual(by_id["release-download"]["evidenceUrl"], "")

    def test_invalid_checks_value_is_refused(self):
        self.env["EIP_LV_CHECKS"] = "everything"
        with self.assertRaises(SystemExit):
            lv.build_summary(self.env)

    def test_every_check_row_names_a_ledger_row_of_the_status_page(self):
        page = (ROOT / "docs/verification-status.md").read_text()
        for check in lv.CHECKS:
            self.assertIn("| " + check[3], page, check[0])


if __name__ == "__main__":
    unittest.main()
