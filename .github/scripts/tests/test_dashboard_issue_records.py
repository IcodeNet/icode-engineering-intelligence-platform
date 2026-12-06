"""Tests for the review records of .github/scripts/eip-dashboard-issue.py (step 2 of docs/design/eip-dashboard-issue.md):
record selection and run binding with hostile data, the open pull requests and the collect command. A fake GitHub client serves runs, artefacts and pull requests. Synthetic names only (acme-co/acme-orders-web)."""
import datetime
import importlib.util
import io
import json
import os
import tempfile
import unittest
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent.parent
SPEC = importlib.util.spec_from_file_location("eip_dashboard_issue", HERE.parent / "eip-dashboard-issue.py")
dash = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(dash)
SCHEMA = json.loads((ROOT / "schemas" / "dashboard-record.schema.json").read_text(encoding="utf-8"))

REPO = "acme-co/acme-orders-web"
FORK = "dev-one/acme-orders-web"
WORKFLOW = ".github/workflows/eip-review.yml"
NOW = datetime.datetime(2030, 1, 31, 12, 0, 0, tzinfo=datetime.timezone.utc)
ENV = {"EIP_REPO": REPO, "DEFAULT_BRANCH": "main", "RUN_ID": "5000", "SERVER_URL": "https://github.com",
       "EIP_REPOSITORY": "acme-co/eip", "EIP_REF": "b" * 40, "BUILD_TIME": "2030-01-31T12:00:00Z"}
REPORT = {"score": 80, "categories": [{"name": "Documentation", "score": 80, "checks": [
    {"title": "Readme", "status": "pass", "detail": "found"}]}]}


def sha(n):
    return ("%x" % n).rjust(40, "0")


def record(run_id, event="pull_request", gate="pass", head=None, day=20, **counts):
    rec = {"schemaVersion": "1.0", "event": event, "repository": REPO, "pullRequest": 7 if event == "pull_request" else None,
           "headSha": head or sha(int(run_id)), "baseRef": "main", "eipVersion": "1.7.0", "runId": run_id,
           "runAttempt": 1, "timestamp": "2030-01-%02dT10:00:00Z" % day, "policySource": "base",
           "gate": {"result": gate, "gatePassed": gate != "fail"}, "riskTier": "Medium", "riskScore": 40,
           "counts": {"totalFindings": 5, "activeFindings": 4, "suppressedFindings": 1, "dismissedFindings": 1,
                      "baselineProvided": True, "newFindings": 1, "existingFindings": 3,
                      "countsBySeverity": {"Major": 1, "Minor": 3}, "countsByPlugin": {"Host": 4},
                      "countsByCategory": {"Security": 4}},
           "ai": {"enabled": True, "status": "completed", "provider": "openai", "model": "m", "inputTokens": 100,
                  "outputTokens": 20, "estimatedCost": 0.25, "currency": "USD"},
           "reviewEffort": {"score": 2, "minutes": 15},
           "details": [{"id": "f1", "fingerprint": "0" * 32, "rule": "SEC001", "severity": "Major", "file": "src/secret.ts",
                        "line": 3, "status": "new", "suppression": None, "sourcePlugin": "Host",
                        "message": "Leaked SECRET-MESSAGE"}]}
    rec["counts"].update(counts)
    return rec


def zipped(payload, name="dashboard-record.json", extra=None):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        zf.writestr(name, payload if isinstance(payload, bytes) else json.dumps(payload).encode("utf-8"))
        if extra:
            zf.writestr(extra, b"x")
    return buf.getvalue()


class FakeGh:
    """Serves runs of the review workflow, their artefacts, pull requests and runs per head commit."""

    def __init__(self):
        self.runs, self.artefacts, self.zips, self.pulls, self.calls = [], [], {}, [], []
        self.fail = set()

    def add(self, run_id, payload, event="pull_request", head_repo=REPO, path=WORKFLOW, day=20, head=None,
            status="completed", artefact=True, extra=None):
        self.runs.append({"id": int(run_id), "run_attempt": 1, "created_at": "2030-01-%02dT09:00:00Z" % day,
                          "updated_at": "2030-01-%02dT11:00:00Z" % day, "head_sha": head or sha(int(run_id)),
                          "event": event, "head_branch": "feature/x", "path": path, "status": status,
                          "head_repository": {"full_name": head_repo}})
        if artefact:
            artefact_id = str(9000 + len(self.zips))
            self.zips[artefact_id] = payload if isinstance(payload, bytes) and payload[:2] == b"PK" else zipped(payload, extra=extra)
            self.artefacts.append({"id": int(artefact_id), "name": "eip-dashboard-record", "expired": False,
                                   "size_in_bytes": len(self.zips[artefact_id]),
                                   "created_at": "2030-01-%02dT10:30:00Z" % day, "workflow_run": {"id": int(run_id)}})

    def get_json(self, path):
        self.calls.append(path)
        for key in self.fail:
            if key in path:
                raise dash.agg.AggregateError("HTTP 500: synthetic failure")
        if path == "repos/%s" % REPO:
            return {"default_branch": "main"}
        if "/pulls?" in path:
            return self.pulls
        if "/runs?head_sha=" in path:
            wanted = path.split("head_sha=")[1].split("&")[0]
            return {"workflow_runs": [r for r in self.runs if r["head_sha"] == wanted]}
        if "/runs?" in path:
            done = [r for r in self.runs if r["status"] == "completed"]
            return {"total_count": len(done), "workflow_runs": done if "page=1" in path.split("per_page")[1] else []}
        if "/artifacts?" in path:
            return {"artifacts": self.artefacts if "page=1" in path.split("per_page")[1] else []}
        raise AssertionError(path)

    def get_bytes(self, path):
        self.calls.append(path)
        if "zip" in self.fail:
            raise dash.agg.AggregateError("HTTP 410")
        return self.zips[path.split("/")[-2]]


def pull(number, head, head_repo=REPO):
    return {"number": number, "head": {"sha": head, "repo": {"full_name": head_repo}}, "title": "TITLE-TEXT",
            "user": {"login": "dev-one"}}


def collect(gh):
    return dash.collect(gh, REPO, WORKFLOW, "eip", 30, SCHEMA, now=NOW)


def body_of(doc, budget=dash.MAX_BYTES):
    return dash.build_body(REPORT, ENV, budget=budget, records=doc)


class CollectTests(unittest.TestCase):
    def test_merge_queue_and_pull_request_records_are_read_counts_only(self):
        gh = FakeGh()
        gh.add("101", record("101", event="merge_group"), event="merge_group")
        gh.add("102", record("102"))
        doc = collect(gh)
        self.assertEqual(sorted((r["runId"], r["kind"]) for r in doc["records"]),
                         [("101", "merge-queue"), ("102", "pull-request")])
        self.assertEqual(doc["refusals"], [])
        text = json.dumps(doc)
        for leaked in ("SECRET-MESSAGE", "src/secret.ts", "details", "SEC001"):
            self.assertNotIn(leaked, text)

    def test_fork_and_pull_request_target_runs_are_refused_without_download(self):
        gh = FakeGh()
        gh.add("201", record("201"), head_repo=FORK)
        gh.add("202", record("202"), event="pull_request_target")
        doc = collect(gh)
        self.assertEqual(doc["records"], [])
        self.assertEqual(sorted(r["reason"] for r in doc["refusals"]), ["fork-run", "pull-request-target-unsupported"])
        self.assertFalse([c for c in gh.calls if c.endswith("/zip")])

    def test_only_the_exact_review_workflow_path_counts(self):
        gh = FakeGh()
        gh.add("301", record("301"), path=".github/workflows/eip-review.yml@evil.yml")
        gh.add("302", record("302"), path=".github/workflows/other.yml")
        gh.add("303", record("303"), path="EIP-REVIEW.yml")
        self.assertEqual(collect(gh)["records"], [])

    def test_forged_records_are_bound_to_their_run(self):
        cases = {"run-mismatch": dict(runId="999"), "repository-mismatch": dict(repository="acme-co/other"),
                 "head-sha-mismatch": dict(headSha=sha(77)), "event-mismatch": dict(event="merge_group"),
                 "timestamp-outside-run": dict(timestamp="2030-01-02T10:00:00Z")}
        for reason, change in cases.items():
            with self.subTest(reason=reason):
                gh = FakeGh()
                forged = record("401")
                forged.update(change)
                gh.add("401", forged)
                doc = collect(gh)
                self.assertEqual(doc["records"], [])
                self.assertEqual([r["reason"] for r in doc["refusals"]], [reason])

    def test_hostile_archives_and_json_are_refused(self):
        cases = {"unexpected-members": zipped(record("501"), extra="other.txt"),
                 "not-json": zipped(b"{\"schemaVersion\": NaN}"), "duplicate-key": zipped(b'{"a": 1, "a": 2}'),
                 "not-a-zip": b"PKnot a zip", "schema-version": zipped(dict(record("501"), schemaVersion="2.0"))}
        for reason, payload in cases.items():
            with self.subTest(reason=reason):
                gh = FakeGh()
                gh.add("501", payload)
                self.assertEqual([r["reason"] for r in collect(gh)["refusals"]], [reason])

    def test_invisible_characters_in_map_keys_are_removed(self):
        gh = FakeGh()
        gh.add("601", record("601", countsByPlugin={"Ho‮stst​": 4}))
        self.assertEqual(collect(gh)["records"][0]["counts"]["countsByPlugin"], {"Hostst": 4})

    def test_the_newest_artefact_stands_for_its_run(self):
        gh = FakeGh()
        gh.add("701", record("701", gate="fail"))
        gh.add("701", record("701", gate="pass"), day=20)
        gh.runs = gh.runs[:1]
        gh.artefacts[1]["created_at"] = "2030-01-20T10:45:00Z"
        doc = collect(gh)
        self.assertEqual([(r["runId"], r["gate"]) for r in doc["records"]], [("701", "pass")])

    def test_at_most_max_records_are_read_newest_first(self):
        gh = FakeGh()
        gh.add("711", record("711", day=20), day=20)
        gh.add("712", record("712", day=21), day=21)
        gh.artefacts.reverse()
        original, dash.MAX_RECORDS = dash.MAX_RECORDS, 1
        try:
            doc = collect(gh)
        finally:
            dash.MAX_RECORDS = original
        self.assertEqual(([r["runId"] for r in doc["records"]], doc["overLimit"]), (["712"], 1))
        self.assertIn("1 more record was not read", dash.collect_summary(doc, "https://github.com"))

    def test_a_failed_listing_is_kept_and_does_not_raise(self):
        gh = FakeGh()
        gh.fail.add("/actions/workflows/")
        doc = collect(gh)
        self.assertIn("synthetic failure", doc["error"])
        self.assertEqual(doc["records"], [])

    def test_a_failed_download_is_a_refusal(self):
        gh = FakeGh()
        gh.add("801", record("801"))
        gh.fail.add("zip")
        self.assertEqual([r["reason"] for r in collect(gh)["refusals"]], ["download-failed"])

    def test_open_pull_requests_get_the_gate_of_their_current_commit(self):
        gh = FakeGh()
        gh.add("901", record("901", gate="fail", head=sha(1)), head=sha(1))
        gh.add("902", None, head=sha(2), status="in_progress", artefact=False)
        gh.add("903", None, head=sha(3), artefact=False)
        gh.add("904", None, head=sha(5), path=".github/workflows/other.yml", artefact=False)
        gh.pulls = [pull(11, sha(1)), pull(12, sha(2)), pull(13, sha(3)), pull(14, sha(4), head_repo=FORK),
                    pull(15, sha(5)), pull("16", sha(6)), pull(17, "not-a-sha"), pull(True, sha(1))]
        doc = collect(gh)
        self.assertEqual(doc["openPullRequests"], [{"number": 11, "gate": "fail"}, {"number": 12, "gate": "running"},
                                                   {"number": 13, "gate": "no-record"}, {"number": 14, "gate": "fork"},
                                                   {"number": 15, "gate": "no-run"}])
        self.assertNotIn("TITLE-TEXT", json.dumps(doc))
        self.assertFalse([c for c in gh.calls if sha(4) in c])

    def test_a_failed_pull_request_listing_is_kept(self):
        gh = FakeGh()
        gh.fail.add("/pulls?")
        self.assertIn("synthetic failure", collect(gh)["pullRequestsError"])

    def test_summary_explains_each_refusal_in_words(self):
        gh = FakeGh()
        gh.add("201", record("201"), head_repo=FORK)
        forged = record("202")
        forged["runId"] = "999"
        gh.add("202", forged)
        summary = dash.collect_summary(collect(gh), "https://github.com")
        self.assertIn("reviewed a pull request from a fork", summary)
        self.assertIn("names another run id than the run \\(run-mismatch\\)", summary)
        self.assertIn("[201](https://github.com/%s/actions/runs/201)" % REPO, summary)
        self.assertIn("the record does not match its schema at $.gate", dash.reason_words("schema:$.gate:type"))


class SettingsTests(unittest.TestCase):
    def test_defaults(self):
        self.assertEqual(dash.collect_settings({}), (WORKFLOW, "eip", 30))

    def test_malformed_values_fail(self):
        for env in ({"REVIEW_WORKFLOW": "eip-review.yml"}, {"REVIEW_WORKFLOW": ".github/workflows/../x.yml"},
                    {"REVIEW_WORKFLOW": ".github/workflows/a b.yml"}, {"ARTIFACT_PREFIX": "a/b"},
                    {"LOOKBACK_DAYS": "0"}, {"LOOKBACK_DAYS": "91"}, {"LOOKBACK_DAYS": "3 0"}):
            with self.subTest(env=env), self.assertRaises(SystemExit):
                dash.collect_settings(env)

    def test_collect_command_writes_the_document_and_summary(self):
        gh = FakeGh()
        gh.add("101", record("101", day=30), day=30)
        with tempfile.TemporaryDirectory() as tmp:
            out, summary = os.path.join(tmp, "records.json"), os.path.join(tmp, "summary.md")
            args = type("Args", (), {"out": out})()
            dash.run_collect(args, dict(ENV, GITHUB_STEP_SUMMARY=summary), REPO, gh=gh)
            doc = json.loads(Path(out).read_text(encoding="utf-8"))
            self.assertEqual(doc["reviewWorkflow"], WORKFLOW)
            self.assertIn("EIP review records read", Path(summary).read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
