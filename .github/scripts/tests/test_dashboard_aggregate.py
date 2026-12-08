"""Offline tests for eip-dashboard-aggregate.py with a fake GitHub client, and checks of the reusable workflow.

Covered: the repository list, valid records written, invalid, oversized and wrong-schema records refused with a reason,
invisible characters removed, unknown properties dropped, details null kept null, the index, idempotent re-runs,
pagination, a repository with no runs, a failed listing, the output folder check and the workflow permissions,
pins and inputs.
"""
import contextlib
import copy
import datetime
import importlib.util
import io
import json
import re
import tempfile
import unittest
import zipfile
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent.parent
SPEC = importlib.util.spec_from_file_location("eip_dashboard_aggregate", HERE.parent / "eip-dashboard-aggregate.py")
agg = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(agg)
SCHEMA = json.loads((ROOT / "schemas" / "dashboard-record.schema.json").read_text(encoding="utf-8"))
WORKFLOW = ROOT / ".github" / "workflows" / "eip-dashboard-aggregate.yml"
TEMPLATE = ROOT / "docs" / "dashboard-aggregate-template.yml"
DOC = ROOT / "docs" / "dashboard-aggregate.md"

REPO = "acme-co/acme-orders-web"
OTHER = "acme-co/acme-billing-api"
NOW = datetime.datetime(2030, 1, 31, 12, 0, 0, tzinfo=datetime.timezone.utc)
SHA = "a" * 40
RUN_CREATED, RUN_UPDATED = "2030-01-20T09:00:00Z", "2030-01-25T00:00:00Z"


def source(run_id="101", attempt=1, created=RUN_CREATED, updated=RUN_UPDATED, sha=SHA, event="pull_request", repo=REPO,
           kind="pull-request", branch="feature/x"):
    return {"repository": repo, "runId": run_id, "latestAttempt": attempt, "runCreatedAt": created,
            "runUpdatedAt": updated, "headSha": sha, "event": event, "kind": kind, "headRepository": repo,
            "headBranch": branch}


def record(run_id="101", attempt=1, repo=REPO, gate="pass", active=2, timestamp="2030-01-20T10:00:00Z", details="list"):
    rec = {
        "schemaVersion": "1.0", "event": "pull_request", "repository": repo, "pullRequest": 7, "headSha": "a" * 40,
        "baseRef": "main", "eipVersion": "1.6.0", "runId": run_id, "runAttempt": attempt, "timestamp": timestamp,
        "policySource": "base", "gate": {"result": gate, "gatePassed": gate != "fail"}, "riskTier": "Low", "riskScore": 10,
        "counts": {"totalFindings": active + 1, "activeFindings": active, "suppressedFindings": 1, "dismissedFindings": 0,
                   "baselineProvided": False, "newFindings": None, "existingFindings": None,
                   "countsBySeverity": {"Minor": active}, "countsByPlugin": {"Host": active}, "countsByCategory": {}},
        "ai": {"enabled": False, "status": "disabled", "provider": None, "model": None, "inputTokens": None,
               "outputTokens": None, "estimatedCost": None, "currency": None},
        "reviewEffort": {"score": 2, "minutes": 15},
        "details": None,
    }
    if details == "list":
        rec["details"] = [{"id": "f1", "fingerprint": "0" * 32, "rule": "ARCH001", "severity": "Minor",
                           "file": "src/app.ts", "line": 3, "status": "new", "suppression": None,
                           "sourcePlugin": "ArchitectureBoundary", "message": "Boundary crossed"}]
    return rec


def zipped(payload, name="dashboard-record.json"):
    data = payload if isinstance(payload, bytes) else json.dumps(payload).encode("utf-8")
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        zf.writestr(name, data)
    return buf.getvalue()


class FakeGh:
    """Serves runs and artefacts per repository; records every path asked for."""

    def __init__(self):
        self.runs = {}        # repo -> list of run objects
        self.artefacts = {}   # repo -> list of (artefact id, run id, created, size)
        self.zips = {}        # artefact id -> bytes
        self.fail = set()
        self.calls = []

    def add(self, repo, run_id, payload, attempt=1, artefact_id=None, size=None, created="2030-01-20T10:00:00Z",
            run_created=RUN_CREATED, run_updated=RUN_UPDATED, sha=SHA, event="pull_request", head_repo=None,
            branch="feature/x", raw=False):
        artefact_id = artefact_id or str(9000 + len(self.zips))
        run = {"id": int(run_id), "run_attempt": attempt, "created_at": run_created, "updated_at": run_updated,
               "head_sha": sha, "event": event, "head_branch": branch,
               "head_repository": {"full_name": head_repo or repo}}
        self.runs[repo] = [r for r in self.runs.get(repo, []) if r["id"] != int(run_id)] + [run]
        body = payload if raw else zipped(payload)
        self.zips[artefact_id] = body
        self.artefacts.setdefault(repo, []).append((artefact_id, run_id, created, size if size is not None else len(body)))
        return artefact_id

    @staticmethod
    def _page(path, items):
        page, per = int(re.search(r"page=(\d+)", path.split("per_page")[1]).group(1)), agg.PAGE_SIZE
        return items[(page - 1) * per: page * per]

    def get_json(self, path):
        self.calls.append(path)
        repo = "/".join(path.split("/")[1:3])
        if repo in self.fail:
            raise agg.AggregateError("HTTP 404: Not Found")
        if "/actions/" not in path:
            return {"full_name": repo, "default_branch": "main"}
        if "/runs?" in path:
            runs = self.runs.get(repo, [])
            return {"total_count": len(runs), "workflow_runs": self._page(path, runs)}
        items = [{"id": int(i), "name": "eip-dashboard-record", "expired": False, "size_in_bytes": s, "created_at": c,
                  "workflow_run": {"id": int(r)}} for i, r, c, s in self.artefacts.get(repo, [])]
        return {"total_count": len(items), "artifacts": self._page(path, items)}

    def get_bytes(self, path):
        self.calls.append(path)
        return self.zips[path.split("/")[-2]]


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.staged, self.out = self.root / "staged", self.root / "data"
        self.gh = FakeGh()

    def fetch(self, repos=(REPO,)):
        return agg.fetch(list(repos), "eip", "eip-review.yml", 30, self.staged, self.gh, SCHEMA, now=NOW)

    def run_all(self, repos=(REPO,)):
        counts, refusals = self.fetch(repos)
        merged = agg.merge(self.staged, self.out, list(repos), SCHEMA)
        return counts, refusals, merged

    def snapshot(self):
        return {str(p.relative_to(self.out)): p.read_bytes() for p in sorted(self.out.rglob("*")) if p.is_file()}


class RepoListTests(unittest.TestCase):
    def test_parses_sorts_and_dedupes(self):
        text = "# repos\nacme-co/zeta\n\nacme-co/alpha  # main app\nACME-CO/zeta\n"
        self.assertEqual(agg.parse_repos(text), ["acme-co/alpha", "acme-co/zeta"])

    def test_refuses_bad_entries(self):
        for text in ("", "acme-co", "../x", "acme-co/..", "acme-co/a b", "acme-co/a\nother-co/b", "a/b/c"):
            with self.assertRaises(agg.AggregateError, msg=text):
                agg.parse_repos(text)

    def test_caps_the_list(self):
        with self.assertRaises(agg.AggregateError):
            agg.parse_repos("\n".join("acme-co/r{}".format(i) for i in range(agg.MAX_REPOS + 1)))

    def test_plan_prints_owner_and_names_and_checks_output_dir(self):
        out = Path(tempfile.mkdtemp()) / "out"
        self.assertEqual(agg.main(["plan", "--repos", "acme-co/b\nacme-co/a", "--output", str(out)]), 0)
        self.assertEqual(out.read_text(), "owner=acme-co\nrepositories=a,b\n")
        for bad in ("../data", ".git", "/data", "data/../x", ".eip-repo"):
            self.assertEqual(agg.main(["plan", "--repos", "acme-co/a", "--output", str(out), "--output-dir", bad]), 1, bad)
        self.assertEqual(agg.main(["plan", "--repos", "acme-co/a", "--output", str(out), "--output-dir", "dashboard/data"]), 0)


class ValidateTests(unittest.TestCase):
    def valid(self, rec, src=None):
        return agg.validate_record(json.dumps(rec).encode("utf-8"), src or source(), SCHEMA)

    def reason(self, data, src=None):
        data = data if isinstance(data, bytes) else json.dumps(data).encode("utf-8")
        with self.assertRaises(agg.Refused) as caught:
            agg.validate_record(data, src or source(), SCHEMA)
        return str(caught.exception)

    def test_valid_record_round_trips(self):
        rec = record()
        self.assertEqual(self.valid(rec), rec)

    def test_a_1_1_record_with_merge_risk_is_accepted_and_a_bad_level_refused(self):
        # dashboard-record.json 1.1 adds mergeRisk: an object with level and sha, sha null when the run had no head commit, or null when it is off.
        for merge_risk in ({"level": "Low", "sha": "c" * 40}, {"level": "Minimal", "sha": None}, None):
            rec = dict(record(), schemaVersion="1.1", mergeRisk=merge_risk)
            self.assertEqual(self.valid(rec)["mergeRisk"], merge_risk)
        self.assertTrue(self.reason(dict(record(), schemaVersion="1.1", mergeRisk={"level": "Severe", "sha": None})).startswith("schema:$.mergeRisk.level"))
        self.assertTrue(self.reason(dict(record(), schemaVersion="1.1", mergeRisk={"level": "Low", "sha": "short"})).startswith("schema:$.mergeRisk.sha"))

    def test_a_1_2_record_with_templates_is_accepted_and_bad_values_refused(self):
        # dashboard-record.json 1.2 adds templates: the drift status of the PR template and issue forms, with each managed file.
        files = [{"path": ".github/pull_request_template.md", "kind": "pull-request-template", "source": "policy", "status": "Drifted", "reason": None},
                 {"path": ".github/ISSUE_TEMPLATE/bug.yml", "kind": "issue-form", "source": "policy", "status": "Unknown", "reason": "base-unavailable"}]
        for templates in ({"status": "Unknown", "files": files}, {"status": "NotUsed", "files": []}):
            rec = dict(record(), schemaVersion="1.2", templates=templates)
            self.assertEqual(self.valid(rec)["templates"], templates)
        # A 1.1 record without templates is still accepted.
        self.assertNotIn("templates", self.valid(dict(record(), schemaVersion="1.1")))
        bad = (({"status": "Stale", "files": []}, "schema:$.templates.status"),
               ({"status": "InSync"}, "schema:$.templates.files:required"),
               ({"status": "Drifted", "files": [dict(files[0], kind="readme")]}, "schema:$.templates.files[0].kind"),
               ({"status": "Drifted", "files": [dict(files[0], status="NotUsed")]}, "schema:$.templates.files[0].status"),
               ({"status": "Drifted", "files": [dict(files[0], reason="offline")]}, "schema:$.templates.files[0].reason"),
               ({"status": "Drifted", "files": [{k: v for k, v in files[0].items() if k != "path"}]}, "schema:$.templates.files[0].path:required"),
               ("InSync", "schema:$.templates:type"))
        for templates, reason in bad:
            with self.subTest(templates=templates):
                self.assertTrue(self.reason(dict(record(), schemaVersion="1.2", templates=templates)).startswith(reason))

    def test_details_null_stays_null(self):
        self.assertIsNone(self.valid(record(details=None))["details"])

    def test_refusals(self):
        cases = {
            "not-utf8": b"\xff\xfe{}",
            "not-json": b"{not json",
            "not-an-object": [1, 2],
            "duplicate-key": b'{"schemaVersion": "1.0", "schemaVersion": "1.0"}',
            "schema-version": dict(record(), schemaVersion="2.0"),
            "repository-mismatch": record(repo="other-co/other-repo"),
            "event-mismatch": dict(record(), event="merge_group"),
            "head-sha-mismatch": dict(record(), headSha="b" * 40),
            "timestamp-outside-run": record(timestamp="9999-12-31T00:00:00Z"),
            "run-mismatch": record(run_id="999"),
            "attempt-invalid": record(attempt=3),
        }
        for expected, data in cases.items():
            self.assertEqual(self.reason(data), expected)
        self.assertEqual(self.reason(b'{"schemaVersion": "1.0", "x": NaN}'), "not-json")

    def test_wrong_schema_reasons_name_the_path(self):
        rec = record()
        del rec["gate"]
        self.assertEqual(self.reason(rec), "schema:$.gate:required")
        rec = record()
        rec["counts"]["activeFindings"] = True
        self.assertEqual(self.reason(rec), "schema:$.counts.activeFindings:type")
        rec = record()
        rec["timestamp"] = "yesterday"
        self.assertEqual(self.reason(rec), "schema:$.timestamp:date-time")
        rec = record()
        rec["details"][0]["line"] = "3"
        self.assertEqual(self.reason(rec), "schema:$.details[0].line:type")
        rec = record()
        rec["details"][0]["message"] = "x" * (agg.MAX_STRING + 1)
        self.assertEqual(self.reason(rec), "schema:$.details[0].message:too-long")
        rec = record()
        rec["ai"]["estimatedCost"] = 1e999
        self.assertEqual(self.reason(json.dumps(rec).replace("Infinity", "1e999").encode()), "schema:$.ai.estimatedCost:type")

    def test_forged_record_cannot_poison(self):
        self.assertEqual(self.reason(dict(record(), repository=None)), "repository-mismatch")
        self.assertEqual(self.reason(record(timestamp="2030-01-20T08:49:00Z")), "timestamp-outside-run")
        self.assertEqual(self.valid(record(timestamp="2030-01-20T08:51:00Z"))["timestamp"], "2030-01-20T08:51:00Z")
        self.assertEqual(self.reason(dict(record(), headSha=None)), "head-sha-mismatch")
        other = dict(record(), event="other", headSha=None)
        self.assertEqual(self.valid(other, source(event="other"))["headSha"], None)
        for path, value in ((("counts", "activeFindings"), -1), (("counts", "totalFindings"), 10 ** 9 + 1),
                            (("ai", "estimatedCost"), -0.5), (("riskScore",), -3)):
            rec = record()
            target = rec
            for key in path[:-1]:
                target = target[key]
            target[path[-1]] = value
            self.assertEqual(self.reason(rec), "schema:$.{}:range".format(".".join(path)))
        rec = record()
        rec["counts"]["totalFindings"] = 10 ** 9
        self.assertEqual(self.valid(rec)["counts"]["totalFindings"], 10 ** 9)

    def test_enums_enforced(self):
        self.assertEqual(self.reason(dict(record(), riskTier="Extreme")), "schema:$.riskTier:enum")
        self.assertEqual(self.reason(dict(record(), event="push"), source(event="other")), "schema:$.event:enum")
        self.assertEqual(self.reason(dict(record(), gate={"result": "maybe", "gatePassed": True})), "schema:$.gate.result:enum")
        self.assertEqual(self.reason(dict(record(), gate={"result": "pass", "gatePassed": False})), "schema:$.gate.result:enum")
        self.assertEqual(self.valid(dict(record(), gate={"result": "advisory", "gatePassed": False}))["gate"]["result"], "advisory")

    def test_run_event_mapping(self):
        self.assertEqual([agg.run_event(e) for e in ("pull_request", "pull_request_target", "merge_group", "push", None)],
                         ["pull_request", "pull_request", "merge_group", "other", "other"])

    def test_oversized_record_refused(self):
        self.assertEqual(self.reason(b" " * (agg.RECORD_CAP + 1)), "too-large")

    def test_invisible_characters_removed_and_unknown_properties_dropped(self):
        rec = record()
        rec["details"][0]["message"] = "Bound​ary‮ cross\ned"
        rec["counts"]["countsByPlugin"] = {"Ho‍st": 2}
        rec["link"] = "https://example.com/x"
        rec["gate"]["extra"] = 1
        out = self.valid(rec)
        self.assertEqual(out["details"][0]["message"], "Boundary cross ed")
        self.assertEqual(out["counts"]["countsByPlugin"], {"Host": 2})
        self.assertNotIn("link", out)
        self.assertNotIn("extra", out["gate"])


class ArchiveTests(unittest.TestCase):
    def test_archive_rules(self):
        self.assertEqual(agg.extract_member(zipped(b"{}")), b"{}")
        for data, reason in ((b"not a zip", "not-a-zip"), (zipped(b"{}", "other.json"), "unexpected-members"),
                             (b"x" * (agg.RECORD_CAP + agg.ZIP_OVERHEAD + 1), "archive-too-large")):
            with self.assertRaises(agg.Refused) as caught:
                agg.extract_member(data)
            self.assertEqual(str(caught.exception), reason)
        link = zipfile.ZipInfo("dashboard-record.json")
        link.external_attr = (0o120777 << 16)
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w") as zf:
            zf.writestr(link, b"/etc/passwd")
        with self.assertRaises(agg.Refused) as caught:
            agg.extract_member(buf.getvalue())
        self.assertEqual(str(caught.exception), "symlink-member")
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            zf.writestr("dashboard-record.json", b" " * (agg.RECORD_CAP + 1))
        self.assertLess(len(buf.getvalue()), agg.RECORD_CAP)
        with self.assertRaises(agg.Refused) as caught:
            agg.extract_member(buf.getvalue())
        self.assertEqual(str(caught.exception), "too-large")
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w") as zf:
            zf.writestr("dashboard-record.json", b"{}")
            zf.writestr("run.sh", b"echo")
        with self.assertRaises(agg.Refused):
            agg.extract_member(buf.getvalue())


class FetchMergeTests(Base):
    def test_valid_records_written_and_indexed(self):
        self.gh.add(REPO, "101", record("101", gate="pass", active=2, timestamp="2030-01-20T10:00:00Z"))
        self.gh.add(REPO, "102", record("102", attempt=2, gate="fail", active=5, timestamp="2030-01-21T10:00:00Z",
                                        details=None), attempt=2)
        counts, refusals, merged = self.run_all()
        self.assertEqual((counts["accepted"], counts["refused"], refusals), (2, 0, []))
        self.assertEqual(merged["written"], 2)
        folder = self.out / "acme-co" / "acme-orders-web"
        self.assertEqual(sorted(p.name for p in folder.iterdir()), ["101-1.json", "102-2.json", "runs.json"])
        stored = json.loads((folder / "102-2.json").read_text())
        self.assertIsNone(stored["record"]["details"])
        self.assertEqual(stored["source"], source("102", attempt=2))
        index = json.loads((self.out / "index.json").read_text())
        self.assertEqual(index["schemaVersion"], "1.1")
        entry = index["repositories"][0]
        self.assertEqual(entry["repository"], REPO)
        self.assertEqual(entry["records"], 2)
        self.assertEqual(entry["lastRun"]["runId"], "102")
        self.assertEqual(entry["lastRun"]["runAttempt"], 2)
        self.assertEqual(entry["lastRun"]["runCreatedAt"], RUN_CREATED)
        self.assertEqual(entry["lastGate"], {"result": "fail", "gatePassed": False})
        self.assertEqual(entry["eipVersion"], "1.6.0")
        self.assertEqual(entry["totals"], {"gatePass": 1, "gateFail": 1, "gateAdvisory": 0, "activeFindings": 7,
                                           "totalFindings": 9, "suppressedFindings": 2})

    def test_refusals_have_reasons_and_nothing_is_written(self):
        self.gh.add(REPO, "201", record("201", repo=OTHER))
        self.gh.add(REPO, "202", dict(record("202"), schemaVersion="2.0"))
        self.gh.add(REPO, "203", record("203"), size=agg.RECORD_CAP + agg.ZIP_OVERHEAD + 1)
        counts, refusals, _ = self.run_all()
        reasons = sorted(r[3] for r in refusals)
        self.assertEqual(reasons, ["archive-too-large", "repository-mismatch", "schema-version"])
        self.assertEqual(counts["refused"], 3)
        self.assertFalse(any(c.endswith("/zip") and "9002" in c for c in self.gh.calls), "oversized not downloaded")
        self.assertEqual([p.name for p in (self.out / "acme-co" / "acme-orders-web").iterdir()], ["runs.json"])
        summary = self.root / "summary.md"
        agg.write_summary(str(summary), "t", counts, refusals)
        self.assertIn("| acme-co/acme-orders-web | 201 |", summary.read_text())

    def test_last_run_follows_api_time_not_record_time(self):
        self.gh.add(REPO, "301", record("301", gate="fail", timestamp="2030-01-10T10:05:00Z"),
                    run_created="2030-01-10T10:00:00Z", run_updated="2030-01-10T10:10:00Z")
        self.gh.add(REPO, "302", record("302", gate="pass", timestamp="2030-01-05T10:05:00Z"),
                    run_created="2030-01-05T10:00:00Z", run_updated="2030-01-05T10:10:00Z")
        self.gh.add(REPO, "303", record("303", gate="pass", timestamp="9999-12-31T00:00:00Z"),
                    run_created="2030-01-06T10:00:00Z", run_updated="2030-01-06T10:10:00Z")
        counts, refusals, _ = self.run_all()
        self.assertEqual([r[3] for r in refusals], ["timestamp-outside-run"])
        entry = json.loads((self.out / "index.json").read_text())["repositories"][0]
        self.assertEqual((entry["lastRun"]["runId"], entry["lastGate"]["result"]), ("301", "fail"))

    def index_entry(self):
        return json.loads((self.out / "index.json").read_text())["repositories"][0]

    def test_last_gate_prefers_default_branch_and_merge_queue_runs(self):
        push = dict(record("401", gate="fail", timestamp="2030-01-10T10:05:00Z"), event="other", pullRequest=None)
        self.gh.add(REPO, "401", push, event="push", branch="main",
                    run_created="2030-01-10T10:00:00Z", run_updated="2030-01-10T10:10:00Z")
        self.gh.add(REPO, "402", record("402", gate="pass", timestamp="2030-01-12T10:05:00Z"),
                    run_created="2030-01-12T10:00:00Z", run_updated="2030-01-12T10:10:00Z")
        side = dict(record("403", gate="pass", timestamp="2030-01-13T10:05:00Z"), event="other", pullRequest=None)
        self.gh.add(REPO, "403", side, event="push", branch="feature/x",
                    run_created="2030-01-13T10:00:00Z", run_updated="2030-01-13T10:10:00Z")
        self.run_all()
        entry = self.index_entry()
        self.assertEqual((entry["lastGateSource"], entry["lastRun"]["runId"], entry["lastGate"]["result"]),
                         ("default-branch", "401", "fail"))
        queue = dict(record("404", gate="pass", timestamp="2030-01-11T10:05:00Z"), event="merge_group", pullRequest=None)
        self.gh.add(REPO, "404", queue, event="merge_group", branch="gh-readonly-queue/main/pr-1",
                    run_created="2030-01-11T10:00:00Z", run_updated="2030-01-11T10:10:00Z")
        self.run_all()
        entry = self.index_entry()
        self.assertEqual((entry["lastGateSource"], entry["lastRun"]["runId"]), ("merge-queue", "404"))
        stored = json.loads((self.out / "acme-co" / "acme-orders-web" / "404-1.json").read_text())["source"]
        self.assertEqual((stored["kind"], stored["headBranch"], stored["headRepository"]),
                         ("merge-queue", "gh-readonly-queue/main/pr-1", REPO))

    def test_last_gate_falls_back_to_pull_requests_and_forks_are_apart(self):
        self.gh.add(REPO, "501", record("501", gate="pass", active=1, timestamp="2030-01-10T10:05:00Z"),
                    run_created="2030-01-10T10:00:00Z", run_updated="2030-01-10T10:10:00Z")
        self.gh.add(REPO, "502", record("502", gate="fail", active=50, timestamp="2030-01-12T10:05:00Z"),
                    head_repo="someone/acme-orders-web", run_created="2030-01-12T10:00:00Z",
                    run_updated="2030-01-12T10:10:00Z")
        self.run_all()
        entry = self.index_entry()
        self.assertEqual((entry["lastGateSource"], entry["lastRun"]["runId"]), ("pull-request", "501"))
        self.assertEqual((entry["records"], entry["forkRecords"]), (2, 1))
        self.assertEqual((entry["totals"]["gateFail"], entry["totals"]["activeFindings"]), (0, 1))

    def test_only_fork_records_give_no_last_run(self):
        self.gh.add(REPO, "601", record("601"), head_repo="someone/acme-orders-web")
        self.run_all()
        entry = self.index_entry()
        self.assertIsNone(entry["lastRun"])
        self.assertIsNone(entry["lastGateSource"])

    def test_pull_request_target_refused_with_reason(self):
        self.gh.add(REPO, "701", record("701"), event="pull_request_target", sha="b" * 40)
        counts, refusals = self.fetch()
        self.assertEqual([r[3] for r in refusals], ["pull-request-target-unsupported"])
        self.assertFalse(any(c.endswith("/zip") for c in self.gh.calls))

    def test_record_near_the_cap_passes_fetch_and_merge(self):
        rec = record("801")
        base = rec["details"][0]
        rec["details"] = [dict(base, id="f{}".format(i), message="x" * 3000) for i in range(600)]
        room, i = agg.RECORD_CAP - 100 - len(agg.compact(rec)), 0
        while room > 0:
            extra = min(room, agg.MAX_STRING - 3000)
            rec["details"][i]["message"] += "x" * extra
            room, i = room - extra, i + 1
        payload = json.dumps(rec, separators=(",", ":")).encode("utf-8")
        self.assertGreater(len(payload), agg.RECORD_CAP - 200)
        self.assertGreater(len(agg.encode(rec)), agg.RECORD_CAP)
        self.gh.add(REPO, "801", zipped(payload), raw=True)
        counts, refusals, merged = self.run_all()
        self.assertEqual((counts["accepted"], refusals, merged["written"]), (1, [], 1))
        self.assertEqual(self.index_entry()["records"], 1)

    def test_listing_cap_is_reported(self):
        for i in range(agg.PAGE_SIZE * agg.MAX_PAGES):
            self.gh.runs.setdefault(REPO, []).append({"id": 20000 + i, "run_attempt": 1, "created_at": RUN_CREATED,
                                                      "updated_at": RUN_UPDATED, "head_sha": SHA, "event": "pull_request"})
        counts, refusals = self.fetch()
        self.assertEqual(counts["listingsCapped"], 1)
        self.assertTrue(refusals[0][3].startswith("listing-capped: workflow_runs stopped at 1000"))

    def test_symlinked_folder_refused(self):
        target = self.root / "elsewhere"
        target.mkdir()
        (self.out / "acme-co").mkdir(parents=True)
        (self.out / "acme-co" / "acme-orders-web").symlink_to(target)
        with self.assertRaises(agg.AggregateError):
            agg.write_if_changed(self.out / "acme-co" / "acme-orders-web" / "1-1.json", b"{}", self.out)
        self.assertEqual(list(target.iterdir()), [])

    def test_rerun_is_idempotent(self):
        self.gh.add(REPO, "101", record("101"))
        self.run_all()
        first = self.snapshot()
        _, _, merged = self.run_all()
        self.assertEqual(self.snapshot(), first)
        self.assertEqual((merged["written"], merged["unchanged"]), (0, 1))
        self.assertEqual(sorted(p.name for p in self.out.rglob("*.json")), ["101-1.json", "index.json", "runs.json"])
        self.assertFalse(list(self.out.rglob("*.tmp")))

    def test_pagination_reads_every_page(self):
        for i in range(agg.PAGE_SIZE + 5):
            self.gh.add(REPO, str(1000 + i), record(str(1000 + i)))
        counts, _, _ = self.run_all()
        self.assertEqual(counts["accepted"], agg.PAGE_SIZE + 5)
        self.assertTrue(any("/runs?" in c and "page=2" in c.split("per_page")[1] for c in self.gh.calls))
        self.assertTrue(any("/artifacts?" in c and "page=2" in c.split("per_page")[1] for c in self.gh.calls))

    def test_count_cap_keeps_the_newest(self):
        for i in range(agg.MAX_RECORDS_PER_REPO + 3):
            self.gh.add(REPO, str(5000 + i), record(str(5000 + i)), created="2030-01-{:02d}T00:00:00Z".format(1 + i % 28))
        counts, _ = self.fetch()
        self.assertEqual((counts["accepted"], counts["overLimit"]), (agg.MAX_RECORDS_PER_REPO, 3))

    def test_repo_with_no_runs_and_failed_listing(self):
        self.gh.add(REPO, "101", record("101"))
        self.gh.fail.add("acme-co/acme-gone")
        counts, refusals, merged = self.run_all((REPO, OTHER, "acme-co/acme-gone"))
        self.assertEqual(counts["repositoriesFailed"], 1)
        self.assertTrue(any(r[0] == "acme-co/acme-gone" and r[3].startswith("listing-failed") for r in refusals))
        self.assertFalse(any(OTHER + "/actions/artifacts" in c for c in self.gh.calls), "no artefact listing without runs")
        index = {e["repository"]: e for e in json.loads((self.out / "index.json").read_text())["repositories"]}
        self.assertEqual(index[OTHER]["records"], 0)
        self.assertIsNone(index[OTHER]["lastRun"])
        self.assertEqual(index[REPO]["records"], 1)
        self.assertEqual(merged["repositories"], 3)

    def test_merge_skips_tampered_staged_files(self):
        folder = self.staged / "acme-co" / "acme-orders-web"
        folder.mkdir(parents=True)
        (folder / "101-1.json").write_text(json.dumps({"record": record("999"), "source": source()}))
        (folder / "102-1.json").write_text(json.dumps({"record": record("102"), "source": dict(source("102"), headSha="x")}))
        (folder / "notes.txt").write_text("x")
        merged = agg.merge(self.staged, self.out, [REPO], SCHEMA)
        self.assertEqual(merged["written"], 0)
        self.assertEqual(json.loads((self.out / "index.json").read_text())["repositories"][0]["records"], 0)

    def test_fetch_argument_checks(self):
        for prefix, workflow, days in (("e p", "eip-review.yml", 30), ("eip", "../x.yml", 30), ("eip", "eip.yml", 91)):
            with self.assertRaises(agg.AggregateError):
                agg.fetch([REPO], prefix, workflow, days, self.staged, self.gh, SCHEMA, now=NOW)


def api_run(run_id, status="completed", conclusion="success", created="2030-01-20T09:00:00Z", attempt=1):
    return {"id": run_id, "run_attempt": attempt, "status": status, "conclusion": conclusion, "created_at": created,
            "updated_at": created, "head_sha": SHA, "event": "pull_request", "head_branch": "feature/x",
            "head_repository": {"full_name": REPO}}


class RecentRunsTests(Base):
    """The run list: the newest runs of the review workflow in any status, written to runs.json."""

    def runs_file(self, root=None):
        return (root or self.out) / "acme-co" / "acme-orders-web" / agg.RUNS_FILE

    def test_statuses_conclusions_and_order(self):
        self.gh.runs[REPO] = [api_run(301, "queued", None, "2030-01-30T09:00:00Z"),
                              api_run(302, "in_progress", None, "2030-01-30T10:00:00Z"),
                              api_run(303, "completed", "failure", "2030-01-29T09:00:00Z", attempt=2),
                              api_run(304, "completed", "success", "2030-01-28T09:00:00Z"),
                              api_run(305, "waiting", None, "2030-01-30T11:00:00Z"),
                              api_run(306, "completed", "timed_out", "2030-01-27T09:00:00+02:00")]
        counts, refusals, merged = self.run_all()
        self.assertEqual((counts["runsListed"], counts["runsDropped"], refusals, merged["runLists"]), (6, 0, [], 1))
        doc = json.loads(self.runs_file().read_text())
        self.assertEqual((doc["schemaVersion"], doc["repository"], doc["listedAt"], doc["days"], doc["capped"]),
                         ("1.0", REPO, "2030-01-31T12:00:00Z", 30, False))
        self.assertEqual([(r["id"], r["status"], r["conclusion"]) for r in doc["runs"]],
                         [("305", "queued", None), ("302", "in_progress", None), ("301", "queued", None),
                          ("303", "completed", "failure"), ("304", "completed", "success"),
                          ("306", "completed", "timed_out")])
        self.assertEqual(doc["runs"][3]["attempt"], 2)
        self.assertEqual(doc["runs"][5]["createdAt"], "2030-01-27T07:00:00Z")
        self.assertTrue(any("/runs?created=" in c and "per_page={}".format(agg.MAX_RECENT_RUNS) in c
                            and "status=" not in c for c in self.gh.calls))

    def test_hostile_api_values_are_dropped(self):
        hostile = [api_run("307"), api_run(True), api_run(10 ** 20), api_run(-1), api_run(0), api_run(3.0),
                   api_run(308, attempt=0), api_run(309, attempt=agg.MAX_ATTEMPT + 1), api_run(310, attempt="1"),
                   api_run(311, status="exploded"), api_run(312, status=["queued"]),
                   api_run(313, status="in_progress\u200b"), api_run(314, created="yesterday"),
                   api_run(315, created=None), "not-an-object", None, [1]]
        self.gh.runs[REPO] = hostile + [api_run(316, "queued", "failure"), api_run(317, "completed", "exploded"),
                                        api_run(318, "completed", ["failure"]), api_run(10 ** 20 - 1)]
        counts, _, _ = self.run_all()
        self.assertEqual((counts["runsListed"], counts["runsDropped"]), (4, len(hostile)))
        runs = {r["id"]: r for r in json.loads(self.runs_file().read_text())["runs"]}
        self.assertEqual(sorted(runs), sorted(["316", "317", "318", str(10 ** 20 - 1)]))
        self.assertIsNone(runs["316"]["conclusion"])   # a conclusion only for a completed run
        self.assertIsNone(runs["317"]["conclusion"])   # an unknown conclusion is not kept
        self.assertIsNone(runs["318"]["conclusion"])

    def test_cap_keeps_the_newest_and_is_flagged(self):
        self.gh.runs[REPO] = [api_run(400 + i, created="2030-01-{:02d}T09:00:00Z".format(1 + i % 28))
                              for i in range(agg.MAX_RECENT_RUNS + 10)]
        self.gh.runs[REPO].append(dict(api_run(400), status="queued"))   # a duplicate id
        counts, _, _ = self.run_all()
        doc = json.loads(self.runs_file().read_text())
        self.assertEqual((len(doc["runs"]), doc["capped"]), (agg.MAX_RECENT_RUNS, True))
        self.assertEqual(len({r["id"] for r in doc["runs"]}), agg.MAX_RECENT_RUNS)
        self.assertEqual(doc["runs"], sorted(doc["runs"], key=lambda r: (r["createdAt"], int(r["id"])), reverse=True))

    def test_capped_follows_total_count(self):
        self.gh.runs[REPO] = [api_run(450 + i) for i in range(agg.MAX_RECENT_RUNS)]
        self.run_all()
        doc = json.loads(self.runs_file().read_text())
        self.assertEqual((len(doc["runs"]), doc["capped"]), (agg.MAX_RECENT_RUNS, False))   # exactly 50: complete
        for total, capped in ((agg.MAX_RECENT_RUNS + 1, True), ("999", False), (True, False), (10 ** 12, False)):
            gh = self.gh
            original = gh.get_json

            def answer(path, total=total, original=original):
                data = original(path)
                if "/runs?created=" in path:
                    data = dict(data, total_count=total)
                return data
            gh.get_json = answer
            doc, _ = agg.list_recent_runs(gh, REPO, "eip-review.yml", NOW, 30, NOW)
            gh.get_json = original
            self.assertEqual(doc["capped"], capped, total)

    def test_answer_longer_than_the_cap_is_cut(self):
        self.gh.runs[REPO] = [api_run(470 + i, "completed", "failure") for i in range(agg.PAGE_SIZE)]
        original = self.gh.get_json
        self.gh.get_json = lambda path: dict(original(path), total_count=0) if "/runs?created=" in path else original(path)
        doc, dropped = agg.list_recent_runs(self.gh, REPO, "eip-review.yml", NOW, 30, NOW)
        self.assertEqual((len(doc["runs"]), doc["capped"], dropped), (agg.MAX_RECENT_RUNS, True, 0))

    def test_run_listing_failure_keeps_the_records(self):
        self.gh.add(REPO, "101", record("101"))
        original = self.gh.get_json

        def answer(path):
            if "/runs?created=" in path:
                raise agg.AggregateError("HTTP 502: Bad Gateway")
            return original(path)
        self.gh.get_json = answer
        counts, refusals, merged = self.run_all()
        self.assertEqual((counts["accepted"], counts["runListsFailed"], counts["repositoriesFailed"]), (1, 1, 0))
        self.assertEqual([r[3].split(":")[0] for r in refusals], ["runs-listing-failed"])
        self.assertEqual((merged["written"], merged["runLists"]), (1, 0))
        self.assertFalse(self.runs_file().exists())

    def test_listing_failure_keeps_the_previous_list(self):
        self.gh.runs[REPO] = [api_run(501, "queued", None)]
        self.run_all()
        before = self.runs_file().read_bytes()
        self.gh.fail.add(REPO)
        self.staged = self.root / "staged-2"
        counts, refusals, merged = self.run_all()
        self.assertEqual((counts["repositoriesFailed"], merged["runLists"]), (1, 0))
        self.assertEqual(self.runs_file().read_bytes(), before)

    def test_merge_refuses_tampered_run_lists(self):
        self.gh.runs[REPO] = [api_run(601, "in_progress", None)]
        self.run_all()
        good = json.loads(self.runs_file(self.staged).read_text())
        before = self.runs_file().read_bytes()
        run = good["runs"][0]
        tampered = [
            dict(good, repository=REPO + "\u200b"), dict(good, repository=OTHER), dict(good, schemaVersion="2.0"),
            dict(good, extra=1), dict(good, days=91), dict(good, days=True), dict(good, capped="no"),
            dict(good, listedAt="soon"), dict(good, runs=[dict(run, id=str(700 + i)) for i in range(agg.MAX_RECENT_RUNS + 1)]),
            dict(good, runs=[run, run]), dict(good, runs=[dict(run, id="12ab")]), dict(good, runs=[dict(run, id=601)]),
            dict(good, runs=[dict(run, id="0")]), dict(good, runs=[dict(run, attempt=10 ** 12)]),
            dict(good, runs=[dict(run, status="in_progress\u202e")]), dict(good, runs=[dict(run, conclusion="failure")]),
            dict(good, runs=[dict(run, createdAt="2030-01-20T09:00:00+01:00")]), dict(good, runs=[dict(run, url="x")]),
            dict(good, runs=[dict(run, id="1" * 21)]), dict(good, runs={"0": run})]
        for doc in tampered:
            self.runs_file(self.staged).write_text(json.dumps(doc))
            with contextlib.redirect_stdout(io.StringIO()) as out:
                merged = agg.merge(self.staged, self.out, [REPO], SCHEMA)
            self.assertEqual(merged["runLists"], 0, doc)
            self.assertIn("runs.json is not used", out.getvalue())
            self.assertEqual(self.runs_file().read_bytes(), before)
        for raw in (b'{"schemaVersion": "1.0", "schemaVersion": "1.0"}', b"NaN", b"\xff", b" " * (agg.RUNS_CAP + 1)):
            self.runs_file(self.staged).write_bytes(raw)
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(agg.merge(self.staged, self.out, [REPO], SCHEMA)["runLists"], 0)
        self.runs_file(self.staged).unlink()
        elsewhere = self.root / "elsewhere.json"
        elsewhere.write_text(json.dumps(good))
        self.runs_file(self.staged).symlink_to(elsewhere)
        self.assertIsNone(agg.load_runs(self.runs_file(self.staged), REPO, quiet=True))
        self.assertEqual(agg.validate_runs(good, REPO.upper())["repository"], REPO.upper())


def detail(fingerprint, status="new", suppression=None, rule="ARCH001", file="src/app.ts", line=3, severity="Minor",
           fid=None):
    return {"id": fid or "f-" + str(fingerprint), "fingerprint": fingerprint, "rule": rule, "severity": severity,
            "file": file, "line": line, "status": status, "suppression": suppression,
            "sourcePlugin": "ArchitectureBoundary", "message": "Boundary crossed"}


def outcome_entry(run_id, details, pr=7, attempt=1, created="2030-01-20T09:00:00Z", kind="pull-request", minutes=15,
                  ai=None):
    rec = record(str(run_id), attempt=attempt)
    rec["pullRequest"], rec["details"] = pr, details
    rec["reviewEffort"] = None if minutes is None else {"score": 2, "minutes": minutes}
    if ai:
        rec["ai"] = dict(rec["ai"], **ai)
    if kind != "pull-request":
        rec["event"] = "merge_group" if kind == "merge-queue" else "other" if kind != "fork" else "pull_request"
    return {"record": rec, "source": source(str(run_id), attempt=attempt, created=created, kind=kind)}


CUTOFF = NOW - datetime.timedelta(days=30)


class OutcomesTests(Base):
    def test_no_records(self):
        result = agg.outcomes([], CUTOFF)
        self.assertEqual({k: result[k] for k in agg.OUTCOME_COUNTS}, {k: 0 for k in agg.OUTCOME_COUNTS})
        self.assertEqual((result["aiCost"], result["findings"], result["findingsTruncated"]), ({}, [], False))
        fleet = agg.fleet_outcomes([], 30)
        self.assertEqual((fleet["days"], fleet["caught"], fleet["aiCost"]), (30, 0, {}))
        self.assertNotIn("findings", fleet)

    def test_caught_fixed_dismissed_silenced_open(self):
        first = [detail("A"), detail("B"), detail("F"), detail("C", status="existing"),
                 detail("D", suppression="policy")]
        last = [detail("A", line=9), detail("E", suppression="decision"), detail("F", suppression="inline"),
                detail(None), detail("D", suppression="policy"), detail("G", suppression="baseline-v9")]
        first.append(detail("G"))
        result = agg.outcomes([outcome_entry(101, first, created="2030-01-20T09:00:00Z"),
                               outcome_entry(102, last, created="2030-01-21T09:00:00Z", minutes=20)], CUTOFF)
        self.assertEqual(result["other"], 1)   # an unknown suppression value is not counted as silenced
        self.assertEqual({k: result[k] for k in ("pullRequests", "caught", "fixed", "dismissed", "silenced", "open",
                                                  "noFingerprint", "reviewEstimates", "reviewMinutes")},
                         {"pullRequests": 1, "caught": 5, "fixed": 1, "dismissed": 1, "silenced": 1, "open": 1,
                          "noFingerprint": 1, "reviewEstimates": 1, "reviewMinutes": 20})
        outcome = {f["id"]: f["outcome"] for f in result["findings"]}
        self.assertEqual(outcome, {"f-A": "open", "f-B": "fixed", "f-E": "dismissed", "f-F": "silenced",
                                   "f-G": "other"})
        self.assertEqual([f["line"] for f in result["findings"] if f["id"] == "f-A"], [9])  # the latest place

    def test_last_run_follows_api_time_and_highest_attempt(self):
        # Run 300 has the higher id but was created first; run 200 is the last run. Attempt 2 of 200 replaces attempt 1.
        entries = [outcome_entry(300, [detail("A"), detail("B")], created="2030-01-20T09:00:00Z"),
                   outcome_entry(200, [detail("A"), detail("B")], created="2030-01-22T09:00:00Z"),
                   outcome_entry(200, [detail("A")], attempt=2, created="2030-01-22T09:00:00Z")]
        result = agg.outcomes(entries, CUTOFF)
        self.assertEqual((result["caught"], result["fixed"], result["open"]), (2, 1, 1))

    def test_single_run_has_no_fixed(self):
        result = agg.outcomes([outcome_entry(101, [detail("A")])], CUTOFF)
        self.assertEqual((result["caught"], result["fixed"], result["open"]), (1, 0, 1))

    def test_records_without_details(self):
        entries = [outcome_entry(101, [detail("A")], created="2030-01-20T09:00:00Z"),
                   outcome_entry(102, None, created="2030-01-21T09:00:00Z", minutes=30)]
        result = agg.outcomes(entries, CUTOFF)
        self.assertEqual((result["pullRequests"], result["pullRequestsWithoutDetails"], result["caught"],
                          result["reviewMinutes"], result["findings"]), (1, 1, 0, 30, []))

    def test_forks_old_records_and_other_kinds_take_no_part(self):
        entries = [outcome_entry(101, [detail("A")], kind="fork", ai={"status": "completed", "estimatedCost": 1.0,
                                                                      "currency": "USD"}),
                   outcome_entry(102, [detail("B")], created="2029-12-01T09:00:00Z"),
                   outcome_entry(103, [detail("C")], kind="default-branch"),
                   outcome_entry(104, [detail("D")], kind="merge-queue")]
        result = agg.outcomes(entries, CUTOFF)
        self.assertEqual((result["pullRequests"], result["caught"], result["aiRuns"]), (0, 0, 0))

    def test_ai_cost_by_currency(self):
        def ai(cost, currency="USD", status="completed"):
            return {"status": status, "estimatedCost": cost, "currency": currency}
        entries = [outcome_entry(101, [], ai=ai(0.1)), outcome_entry(102, [], ai=ai(0.2), kind="default-branch"),
                   outcome_entry(103, [], ai=ai(None, None)), outcome_entry(104, [], ai=ai(0.5, "usd<b>")),
                   outcome_entry(105, [], ai=ai(2, "EUR")), outcome_entry(106, [], ai=ai(9.0, status="disabled"))]
        result = agg.outcomes(entries, CUTOFF)
        self.assertEqual((result["aiRuns"], result["aiCostUnknown"], result["aiCost"]), (5, 2, {"EUR": 2, "USD": 0.3}))

    def test_hostile_values(self):
        hostile = [detail("A", line=True, severity="Critical", rule="R" * 500, file="f" * 900),
                   detail("B", line=-4), {"id": "x", "rule": "R", "severity": "Minor", "status": "new"}]
        entries = [outcome_entry(101, hostile, pr=True), outcome_entry(102, hostile, pr=0),
                   outcome_entry(103, hostile, pr=None), outcome_entry(104, hostile, pr=9, minutes=None)]
        result = agg.outcomes(entries, CUTOFF)
        self.assertEqual((result["pullRequests"], result["caught"], result["noFingerprint"],
                          result["reviewEstimates"]), (1, 2, 1, 0))
        first = [f for f in result["findings"] if f["id"] == "f-A"][0]
        self.assertEqual((first["line"], first["severity"], len(first["rule"]), len(first["file"])),
                         (None, None, 200, 300))
        self.assertIsNone([f for f in result["findings"] if f["id"] == "f-B"][0]["line"])

    def test_findings_capped_newest_pull_request_first(self):
        entries = [outcome_entry(100 + pr, [detail("P{}-{}".format(pr, i), line=i + 1) for i in range(6)], pr=pr)
                   for pr in range(1, 11)]
        result = agg.outcomes(entries, CUTOFF)
        self.assertEqual(result["caught"], 60)
        self.assertEqual(len(result["findings"]), agg.MAX_OUTCOME_FINDINGS)
        self.assertTrue(result["findingsTruncated"])
        self.assertEqual(result["findings"][0]["pullRequest"], 10)
        self.assertEqual([f["line"] for f in result["findings"][:6]], [1, 2, 3, 4, 5, 6])

    def test_fleet_counts_runs_and_dropped_currency_totals_apart(self):
        repos = [{"outcomes": dict({k: 0 for k in agg.OUTCOME_COUNTS}, aiCostUnknown=2,
                                   aiCost={"C" + chr(65 + i) + chr(65 + r): 1.0 for i in range(10)})}
                 for r in range(2)]
        fleet = agg.fleet_outcomes(repos, 30)
        self.assertEqual((fleet["aiCostUnknown"], fleet["aiCostSumsDropped"], len(fleet["aiCost"])), (4, 10, 10))

    def test_merge_writes_outcomes_and_fleet_totals(self):
        rec = record("101")
        rec["ai"] = dict(rec["ai"], status="completed", estimatedCost=0.25, currency="USD")
        self.gh.add(REPO, "101", rec)
        other = record("201", repo=OTHER)
        other["ai"] = dict(other["ai"], status="completed", estimatedCost=0.5, currency="USD")
        self.gh.add(OTHER, "201", other)
        self.fetch((REPO, OTHER))
        agg.merge(self.staged, self.out, [REPO, OTHER], SCHEMA, days=30, now=NOW)
        index = json.loads((self.out / "index.json").read_text())
        self.assertEqual(index["schemaVersion"], agg.INDEX_VERSION)
        fleet = index["outcomes"]
        self.assertEqual((fleet["days"], fleet["pullRequests"], fleet["caught"], fleet["open"], fleet["aiCost"],
                          fleet["reviewMinutes"]), (30, 2, 2, 2, {"USD": 0.75}, 30))
        entry = index["repositories"][1]
        self.assertEqual(entry["repository"], REPO)
        self.assertEqual(entry["outcomes"]["findings"], [
            {"pullRequest": 7, "id": "f1", "rule": "ARCH001", "severity": "Minor", "file": "src/app.ts", "line": 3,
             "outcome": "open"}])
        self.assertNotIn("message", json.dumps(index))
        # The window: the records are eleven days old, so a 1-day window leaves the outcomes empty.
        agg.merge(self.staged, self.out, [REPO, OTHER], SCHEMA, days=1, now=NOW)
        self.assertEqual(json.loads((self.out / "index.json").read_text())["outcomes"]["pullRequests"], 0)
        for days in (0, 91, True, "30"):
            with self.assertRaises(agg.AggregateError):
                agg.merge(self.staged, self.out, [REPO], SCHEMA, days=days, now=NOW)

    def test_workflow_passes_the_window_to_merge(self):
        commit = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))["jobs"]["commit"]
        self.assertEqual(commit["env"]["EIP_DAYS"], "${{ inputs.days }}")
        step = [s for s in commit["steps"] if " merge " in s.get("run", "")][0]
        self.assertIn('--days "${EIP_DAYS}"', step["run"])


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.wf = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
        self.text = WORKFLOW.read_text(encoding="utf-8")

    def test_least_privilege(self):
        self.assertEqual(self.wf.get("permissions"), {})
        jobs = self.wf["jobs"]
        self.assertEqual(jobs["fetch"]["permissions"], {"contents": "read"})
        self.assertEqual(jobs["commit"]["permissions"], {"contents": "write"})
        self.assertNotIn("app-client-id", json.dumps(jobs["commit"]))
        self.assertNotIn("app-private-key", json.dumps(jobs["commit"]))
        push = [s for s in jobs["commit"]["steps"] if "git push" in s.get("run", "") or "push --quiet" in s.get("run", "")][0]
        self.assertIn("github.ref_type == 'branch'", push["if"])
        mint = [s for s in jobs["fetch"]["steps"] if "create-github-app-token" in str(s.get("uses"))][0]
        self.assertEqual(mint["with"]["permission-actions"], "read")
        self.assertEqual([k for k in mint["with"] if k.startswith("permission-")], ["permission-actions"])

    def test_eip_ref_required(self):
        trigger = self.wf.get("on", self.wf.get(True))["workflow_call"]
        self.assertTrue(trigger["inputs"]["eip-ref"]["required"])
        self.assertNotIn("default", trigger["inputs"]["eip-ref"])

    def test_actions_pinned(self):
        for line in self.text.splitlines():
            if line.strip().startswith(("uses:", "- uses:")):
                self.assertRegex(line, r"uses: [\w./-]+@[0-9a-f]{40} # v\d")

    def test_no_input_interpolated_in_run(self):
        for job in self.wf["jobs"].values():
            for step in job["steps"]:
                self.assertNotIn("${{", step.get("run", ""), step.get("name"))

    def test_accepted_count_excludes_run_lists(self):
        step = [s for s in self.wf["jobs"]["fetch"]["steps"] if s.get("id") == "fetch"][0]
        self.assertIn("! -name runs.json", step["run"])

    def test_inputs_documented_and_template_matches(self):
        trigger = self.wf.get("on", self.wf.get(True))["workflow_call"]
        doc = DOC.read_text(encoding="utf-8")
        for name in list(trigger["inputs"]) + list(trigger["secrets"]):
            self.assertIn("`{}`".format(name), doc, name)
        template = yaml.safe_load(TEMPLATE.read_text(encoding="utf-8"))
        call = template["jobs"]["aggregate"]
        self.assertIn("eip-dashboard-aggregate.yml", call["uses"])
        self.assertLessEqual(set(call.get("with", {})), set(trigger["inputs"]))
        self.assertLessEqual(set(call.get("secrets", {})), set(trigger["secrets"]))
        self.assertEqual(call["permissions"], {"contents": "write"})


if __name__ == "__main__":
    unittest.main()
