"""Tests for the review sections of .github/scripts/eip-dashboard-issue.py (step 2 of docs/design/eip-dashboard-issue.md):
record selection and run binding with hostile data, aggregation, escaping in the rendered body and the "Needs you now"
rules. A fake GitHub client serves runs, artefacts and pull requests. Synthetic names only (acme-co/acme-orders-web)."""
import datetime
import importlib.util
import io
import json
import os
import re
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

    def test_a_run_older_than_the_window_is_said_in_words(self):
        gh = FakeGh()
        gh.add("905", None, head=sha(9), day=1, artefact=False)
        gh.runs[-1]["created_at"] = "2029-12-20T09:00:00Z"
        gh.pulls = [pull(21, sha(9))]
        self.assertEqual(collect(gh)["openPullRequests"], [{"number": 21, "gate": "older"}])
        body, _ = body_of(doc_with(pulls=[{"number": 21, "gate": "older"}]))
        self.assertIn("review older than the window", body)

    def test_runs_refused_by_kind_do_not_count_toward_the_cap(self):
        gh = FakeGh()
        gh.add("721", record("721", day=20), day=20)
        gh.add("722", record("722", day=21), head_repo=FORK, day=21)
        gh.add("723", record("723", day=22), event="pull_request_target", day=22)
        gh.artefacts.reverse()
        original, dash.MAX_RECORDS = dash.MAX_RECORDS, 1
        try:
            doc = collect(gh)
        finally:
            dash.MAX_RECORDS = original
        self.assertEqual(([r["runId"] for r in doc["records"]], doc["overLimit"]), (["721"], 0))
        self.assertEqual(sorted(r["reason"] for r in doc["refusals"]), ["fork-run", "pull-request-target-unsupported"])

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


class TemplatesRecordTests(unittest.TestCase):
    """The templates result of the newest trusted record reaches the setup part of the records document."""

    TEMPLATES = {"status": "Missing", "files": [
        {"path": ".github/ISSUE_TEMPLATE/bug.yml", "kind": "issue-form", "source": "policy", "status": "Missing", "reason": None},
        {"path": ".github/pull_request_template.md", "kind": "pull-request-template", "source": "policy", "status": "InSync",
         "reason": None}]}

    def collect_with(self, *records):
        gh = FakeGh()
        for number, extra, day in records:
            rec = record(number, event="merge_group", day=day)
            rec["schemaVersion"] = "1.2"
            if extra is not None:
                rec["templates"] = extra
            gh.add(number, rec, event="merge_group", day=day)
        gh.get_json_original = gh.get_json
        return dash.collect(gh, REPO, WORKFLOW, "eip", 30, SCHEMA, now=NOW, branch="main", eip_repository="acme-co/eip")

    def test_the_newest_record_decides(self):
        doc = self.collect_with(("101", {"status": "InSync", "files": []}, 10), ("102", self.TEMPLATES, 20))
        self.assertEqual(doc["records"][0]["templates"]["state"] in ("in-sync", "missing"), True)
        self.assertEqual(doc["setup"]["templates"]["state"], "missing")
        self.assertEqual([f["path"] for f in doc["setup"]["templates"]["files"]],
                         [".github/ISSUE_TEMPLATE/bug.yml", ".github/pull_request_template.md"])

    def test_a_record_without_a_result_is_none(self):
        doc = self.collect_with(("101", self.TEMPLATES, 10), ("102", None, 20))
        self.assertEqual(doc["setup"]["templates"], {"state": "none", "files": []})

    def test_no_record_is_none(self):
        self.assertEqual(self.collect_with()["setup"]["templates"], {"state": "none", "files": []})

    def test_the_result_is_a_state_and_paths_only(self):
        text = json.dumps(self.collect_with(("101", self.TEMPLATES, 20)))
        self.assertNotIn("SECRET-MESSAGE", text)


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


def doc_with(*records, pulls=(), **extra):
    doc = {"schemaVersion": "1.0", "repository": REPO, "reviewWorkflow": WORKFLOW, "days": 30,
           "collectedAt": "2030-01-31T12:00:00Z", "records": list(records), "refusals": [], "capped": [], "overLimit": 0,
           "error": None, "openPullRequests": list(pulls), "pullRequestsError": None}
    doc.update(extra)
    return doc


def entry(run_id, kind="pull-request", gate="pass", day=20, **change):
    source = {"runId": run_id, "kind": kind, "runCreatedAt": "2030-01-%02dT09:00:00Z" % day}
    projected = dash.project(record(run_id, gate=gate, day=day), source)
    for key, value in change.items():
        if key in ("ai", "counts") and isinstance(value, dict):
            projected[key] = dict(projected[key], **value)
        else:
            projected[key] = value
    return projected


class SelectionTests(unittest.TestCase):
    def test_merge_queue_runs_are_preferred(self):
        records, (chosen, kind) = dash.review_data(doc_with(entry("2", day=21), entry("1", kind="merge-queue", day=20)))
        self.assertEqual((kind, [r["runId"] for r in chosen], len(records)), ("merge-queue", ["1"], 2))

    def test_pull_request_runs_are_used_and_labelled_without_a_merge_queue(self):
        body, _ = body_of(doc_with(entry("2", day=21), entry("1", day=20)))
        self.assertIn("**pull request data**", body)
        self.assertIn("over the last 2 pull request runs", body)

    def test_newest_first_by_api_time_then_run_id(self):
        _, (chosen, _) = dash.review_data(doc_with(entry("9", day=22), entry("10", day=22), entry("11", day=21)))
        self.assertEqual([r["runId"] for r in chosen], ["11", "9", "10"])

    def test_hostile_entries_of_the_document_are_skipped(self):
        bad = [entry("1", kind="fork"), entry("2", gate="maybe"), entry("3", runId="x3"), entry("4", createdAt="yesterday"),
               "not an object", entry("5", counts="many")]
        records, _ = dash.review_data(doc_with(*bad))
        self.assertEqual(records, [])


class AggregationTests(unittest.TestCase):
    def test_gate_trend_keeps_the_last_20_runs_oldest_first(self):
        runs = [entry(str(100 + i), gate="fail" if i == 24 else "pass", day=1 + i) for i in range(25)]
        body, _ = body_of(doc_with(*runs))
        self.assertIn("Gate trend: 19 pass, 1 fail, 0 advisory over the last 20 pull request runs", body)
        self.assertNotIn("[104](", body)
        self.assertLess(body.index("[105]("), body.index("[124]("))

    def test_ai_cost_is_summed_per_currency_never_mixed(self):
        runs = [entry("1", day=1), entry("2", day=2, ai={"currency": "EUR", "estimatedCost": 1.5}),
                entry("3", day=3, ai={"currency": None, "estimatedCost": None}),
                entry("4", day=4, ai={"status": "disabled", "enabled": False, "estimatedCost": None, "currency": None})]
        body, _ = body_of(doc_with(*runs))
        self.assertIn("| Estimated cost | 1.50 EUR, 0.25 USD |", body)
        self.assertIn("| Completed AI runs with no cost reported | 1 |", body)
        self.assertIn("AI usage and cost: 3 of 4 runs with AI on", body)
        self.assertIn("| Input tokens (text sent to the model) | 400 |", body)

    def test_a_cost_under_one_hundredth_is_not_shown_as_zero(self):
        body, _ = body_of(doc_with(entry("1", ai={"estimatedCost": 0.0004})))
        self.assertIn("| Estimated cost | < 0.01 USD |", body)
        self.assertNotIn("0.00 USD", body)

    def test_review_effort_median_and_highest_from_pull_request_runs_only(self):
        runs = [entry("1", day=1, reviewEffort={"score": 1, "minutes": 5}),
                entry("2", day=2, reviewEffort={"score": 4, "minutes": 60}),
                entry("3", kind="merge-queue", day=3, reviewEffort={"score": 5, "minutes": 240})]
        body, _ = body_of(doc_with(*runs))
        self.assertIn("Review effort: median 2.5 of 5 (32.5 minutes), highest 4 of 5 (60 minutes)", body)

    def test_findings_baseline_and_suppressions_come_from_the_newest_run(self):
        body, _ = body_of(doc_with(entry("1", day=1), entry("2", day=2, counts={
            "activeFindings": 9, "newFindings": 2, "existingFindings": 7, "suppressedFindings": 3, "dismissedFindings": 2})))
        self.assertIn("Active findings: 9 on the newest run", body)
        self.assertIn("Baseline debt: 2 new, 7 existing", body)
        self.assertIn("Suppressions and dismissals: 3 suppressed, 2 dismissed", body)
        self.assertIn("| Major (high impact) | 1 |", body)

    def test_no_baseline_is_said_in_words(self):
        body, _ = body_of(doc_with(entry("1", counts={"baselineProvided": False, "newFindings": None})))
        self.assertIn("Baseline debt: no baseline", body)

    def test_risk_counts_per_tier(self):
        body, _ = body_of(doc_with(entry("1", day=1, riskTier="High", riskScore=80), entry("2", day=2)))
        self.assertIn("Risk: Medium (score 40 of 100) on the newest run", body)
        self.assertIn("| High | 1 |", body)

    def test_long_maps_are_capped_in_the_table(self):
        plugins = {"Plugin%03d" % i: 1 for i in range(40)}
        body, _ = body_of(doc_with(entry("1", counts={"countsByPlugin": plugins})))
        self.assertIn("| 15 more | 15 |", body)


class EscapingTests(unittest.TestCase):
    HOSTILE = "<img src=x onerror=alert(1)>|[click](https://evil.example)**@dev-one** - [ ] `x`"

    def test_map_keys_are_escaped_and_never_form_html_links_or_tables(self):
        body, full = body_of(doc_with(entry("1", counts={"countsByPlugin": {self.HOSTILE: 2},
                                                          "countsByCategory": {self.HOSTILE: 2}})))
        for text in (body, full):
            self.assertNotIn("<img", text)
            self.assertNotIn("](https://evil.example)", text)
            self.assertNotIn("@dev-one", text)
            self.assertIn("&lt;img src=x onerror=alert\\(1\\)&gt;\\|", text)

    def test_rendered_links_point_only_at_the_repository_and_eip(self):
        try:
            from markdown_it import MarkdownIt
        except ImportError:
            self.skipTest("markdown-it-py is not installed")
        body, _ = body_of(doc_with(entry("1", counts={"countsByPlugin": {self.HOSTILE: 2}}),
                                   pulls=[{"number": 3, "gate": "fail"}]))
        html = MarkdownIt("commonmark").enable("table").render(body)
        hrefs = re.findall(r'href="([^"]+)"', html)
        self.assertTrue(hrefs)
        for href in hrefs:
            self.assertRegex(href, r"^https://github\.com/acme-co/(acme-orders-web/(actions/runs|pull)/[0-9]+|eip/blob/)")
        self.assertNotIn("<img", html)

    def test_links_are_built_only_from_validated_numbers(self):
        doc = doc_with(entry("1"), pulls=[{"number": 12, "gate": "pass"}, {"number": "13) [x](https://evil", "gate": "fail"},
                                         {"number": 14, "gate": "<b>"}])
        body, _ = body_of(doc)
        self.assertIn("[#12](https://github.com/%s/pull/12)" % REPO, body)
        self.assertNotIn("evil", body)
        self.assertNotIn("#14", body)

    def test_unknown_ai_status_and_tier_are_not_shown_as_text(self):
        body, _ = body_of(doc_with(entry("1", riskTier="<script>", ai={"status": "<script>"})))
        self.assertNotIn("<script>", body)
        self.assertIn("Risk: unknown", body)


class NeedsYouTests(unittest.TestCase):
    def needs(self, doc):
        body, _ = body_of(doc)
        return body.split("## Needs you now", 1)[1].split("Built on", 1)[0]

    def test_nothing_needs_you(self):
        self.assertIn("Nothing needs you now.", self.needs(doc_with(entry("1"))))

    def test_gate_failing_on_the_newest_trusted_run(self):
        text = self.needs(doc_with(entry("1", kind="merge-queue", gate="fail", day=2), entry("2", gate="pass", day=3)))
        self.assertIn("- The EIP gate failed on the newest merge queue run, [workflow run 1]"
                      "(https://github.com/%s/actions/runs/1): its checks found 4 active findings" % REPO, text)

    def test_a_failing_newest_pull_request_run_is_left_to_the_open_pull_requests_line(self):
        self.assertIn("Nothing needs you now.", self.needs(doc_with(entry("1", gate="fail"))))

    def test_risk_explains_the_real_inputs(self):
        body, _ = body_of(doc_with(entry("1")))
        self.assertIn("cyclomatic complexity", body)
        self.assertNotIn("how widely", body)

    def test_an_older_failure_is_not_an_item(self):
        self.assertIn("Nothing needs you now.", self.needs(doc_with(entry("1", gate="fail", day=1), entry("2", day=2))))

    def test_no_record_in_the_window(self):
        text = self.needs(doc_with())
        self.assertIn("No valid EIP review record was found in the last 30 days", text)
        self.assertIn("#how-the-issue-reads-review-records", text)

    def test_a_failed_listing(self):
        text = self.needs(doc_with(error="HTTP 403"))
        self.assertIn("EIP could not read the review runs", text)
        self.assertNotIn("No valid EIP review record", text)

    def test_open_pull_requests_with_a_failing_gate(self):
        text = self.needs(doc_with(entry("1"), pulls=[{"number": 3, "gate": "fail"}, {"number": 4, "gate": "pass"}]))
        self.assertIn("1 open pull request fails the EIP gate on the current commit: [#3](", text)

    def test_coverage_and_refusals_are_stated(self):
        text = self.needs(doc_with(entry("1", day=17), refusals=[{"run": "9", "reason": "fork-run"}]))
        self.assertIn("covering the last 15 of 30 days, read from pull request runs. Review artefacts are kept 14 days", text)
        self.assertNotIn("Review artefacts are kept", self.needs(doc_with(entry("1", day=1))))
        self.assertIn("1 record was refused; the job summary of the run lists why.", text)


    def test_a_day_with_no_new_record_changes_no_content(self):
        today, _ = body_of(doc_with(entry("1", day=17)))
        tomorrow, _ = body_of(doc_with(entry("1", day=17), collectedAt="2030-02-01T12:00:00Z"))
        self.assertNotEqual(today, tomorrow)
        self.assertEqual(dash.content_key(today), dash.content_key(tomorrow))


class BudgetTests(unittest.TestCase):
    def test_sections_give_way_from_the_end_and_the_full_text_keeps_them(self):
        doc = doc_with(*[entry(str(i), day=1 + i % 28) for i in range(1, 30)], pulls=[{"number": n, "gate": "pass"}
                                                                                       for n in range(1, 31)])
        full_body, full = body_of(doc)
        body, again = body_of(doc, budget=len(full_body.encode("utf-8")) - 200)
        self.assertEqual(full, again)
        self.assertIn("The open pull requests section is in the [job summary", body)
        self.assertNotIn("The gate trend section is in the", body)
        small, _ = body_of(doc, budget=4000)
        self.assertLessEqual(len(small.encode("utf-8")), 4000)
        self.assertIn("## Needs you now", small)

    def test_the_default_budget_holds_a_large_window(self):
        doc = doc_with(*[entry(str(i), day=1 + i % 28, counts={"countsByPlugin": {"P%03d" % k: 1 for k in range(500)}})
                         for i in range(1, 201)], pulls=[{"number": n, "gate": "fail"} for n in range(1, 31)])
        body, _ = body_of(doc)
        self.assertLessEqual(len(body.encode("utf-8")), dash.MAX_BYTES)
        self.assertNotRegex(body, r"(?m)^\s*[-*+]\s+\[[ xX]\]")

    def test_build_command_reads_the_records_document(self):
        with tempfile.TemporaryDirectory() as tmp:
            paths = {name: os.path.join(tmp, name) for name in ("report.json", "records.json", "body.md", "full.md")}
            Path(paths["report.json"]).write_text(json.dumps(REPORT), encoding="utf-8")
            Path(paths["records.json"]).write_text(json.dumps(doc_with(entry("1"))), encoding="utf-8")
            dash.main(["build", "--report", paths["report.json"], "--records", paths["records.json"],
                       "--body", paths["body.md"], "--full", paths["full.md"]], env=ENV)
            self.assertIn("Gate trend:", Path(paths["body.md"]).read_text(encoding="utf-8"))
            Path(paths["records.json"]).write_text("[]", encoding="utf-8")
            with self.assertRaises(SystemExit):
                dash.main(["build", "--report", paths["report.json"], "--records", paths["records.json"],
                           "--body", paths["body.md"], "--full", paths["full.md"]], env=ENV)


if __name__ == "__main__":
    unittest.main()
