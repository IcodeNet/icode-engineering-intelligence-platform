"""Tests for the trend report in reporting/trend.

Run from the repository root:
    python3 -m pip install pyyaml
    python3 -m unittest discover -s reporting/tests -v
"""
import datetime
import hashlib
import io
import json
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import unittest
import zipfile

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[2]
TREND = ROOT / "reporting" / "trend"
FIXTURES = pathlib.Path(__file__).resolve().parent / "fixtures" / "trend-runs"
SAMPLES = ROOT / "docs" / "samples"
FIXTURES_SCHEMA_1_4 = pathlib.Path(__file__).resolve().parent / "fixtures" / "trend-runs-schema-1-4"
FIXTURES_SCHEMA_1_6 = pathlib.Path(__file__).resolve().parent / "fixtures" / "trend-runs-schema-1-6"
FIXTURES_SCHEMA_1_7 = pathlib.Path(__file__).resolve().parent / "fixtures" / "trend-runs-schema-1-7"
FIXTURES_SCHEMA_1_8 = pathlib.Path(__file__).resolve().parent / "fixtures" / "trend-runs-schema-1-8"
FIXTURES_FINDINGS_1_5 = pathlib.Path(__file__).resolve().parent / "fixtures" / "trend-runs-findings-1-5"
WORKFLOW = ROOT / ".github" / "workflows" / "eip-trend-report.yml"
ISSUE_WORKFLOW = ROOT / ".github" / "workflows" / "eip-trend-issue.yml"
NOW = "2026-11-23T09:00:00Z"
SAMPLE_ARGS = ["--days", "42", "--now", NOW, "--repository", "acme-co/acme-orders-web"]

sys.path.insert(0, str(TREND))
import aggregate  # noqa: E402
import fetch_artifacts  # noqa: E402
import outcomes  # noqa: E402
import render_html  # noqa: E402
import render_markdown  # noqa: E402
import trend_report  # noqa: E402

UTC = datetime.timezone.utc


def when(text):
    return aggregate.parse_timestamp(text)


def write_run(base, name, summary=None, findings=None, raw_summary=None):
    folder = pathlib.Path(base) / name
    folder.mkdir(parents=True, exist_ok=True)
    if raw_summary is not None:
        (folder / "run-summary.json").write_text(raw_summary, encoding="utf-8")
    elif summary is not None:
        (folder / "run-summary.json").write_text(json.dumps(summary), encoding="utf-8")
    if findings is not None:
        (folder / "findings.json").write_text(json.dumps(findings), encoding="utf-8")
    return folder


def finding(rule, v2=None, v1=None, suppressed=False, advisory=False, status="new"):
    item = {"rule": rule, "severity": "Minor", "file": "src/app.py", "isSuppressed": suppressed,
            "advisoryOnly": advisory, "status": status}
    if v1:
        item["fingerprint"] = v1
    if v2:
        item["fingerprintV2"] = v2
    return item


def pr_run(base, name, branch, items, stamp, state=None, repo_id="1000001", **extra):
    """Write one run of a pull request: summary, findings and the run-meta.json that fetch records."""
    suppressed = sum(1 for item in items if item["isSuppressed"])
    counts = {"ActiveFindings": len(items) - suppressed, "SuppressedFindings": suppressed}
    counts.update(extra)
    write_run(base, name, summary=summary(Timestamp=stamp, Branch=branch, **counts),
              findings={"schemaVersion": "1.3", "findings": items})
    meta = {"headBranch": branch, "headRepositoryId": repo_id}
    if state:
        meta["pullRequestState"] = state
    pathlib.Path(base, name, "run-meta.json").write_text(json.dumps(meta), encoding="utf-8")


def derive(base):
    details = {}
    report = aggregate.aggregate(str(base), when(NOW), days=None, details=details)
    return report["outcomes"], details["outcomes"]


def summary(**extra):
    base = {"SchemaVersion": "1.3", "Timestamp": "2026-11-18T09:00:00Z", "GatePassed": True,
            "ActiveFindings": 0, "SuppressedFindings": 0}
    base.update(extra)
    return base


class AggregateFixtureTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.report = aggregate.aggregate(str(FIXTURES), when(NOW), days=42, top=15)

    def test_run_counts_and_skip_reasons(self):
        runs = self.report["runs"]
        self.assertEqual(runs["analysed"], 14)
        self.assertEqual(runs["seen"], 19)
        skipped = {item["reason"]: item["runs"] for item in runs["skipped"]}
        self.assertEqual(skipped, {
            "summary-missing": 1, "summary-unreadable": 1, "summary-schema-unsupported": 1,
            "summary-fields-missing": 1, "outside-window": 1})
        summary_only = {item["reason"]: item["runs"] for item in runs["summaryOnly"]}
        self.assertEqual(summary_only, {"findings-missing": 2, "findings-unreadable": 1})

    def test_gate_by_week(self):
        self.assertEqual(self.report["gate"], {"passed": 10, "failed": 4, "passRate": 71.4})
        weeks = {w["weekStart"]: (w["runs"], w["passed"], w["failed"]) for w in self.report["weeks"]}
        self.assertEqual(weeks, {
            "2026-10-12": (2, 1, 1), "2026-10-19": (2, 1, 1), "2026-10-26": (2, 2, 0),
            "2026-11-02": (3, 2, 1), "2026-11-09": (2, 1, 1), "2026-11-16": (3, 3, 0)})

    def test_rules_files_tiers(self):
        rules = {r["rule"]: (r["findings"], r["runs"]) for r in self.report["rules"]["top"]}
        self.assertEqual(rules["TestExpectation"], (10, 9))
        self.assertEqual(rules["SecretScan"], (3, 2))
        self.assertEqual(self.report["rules"]["total"], 21)
        self.assertEqual(self.report["rules"]["top"][0]["rule"], "TestExpectation")
        files = {f["file"]: f["findings"] for f in self.report["files"]["top"]}
        self.assertEqual(files["src/ui/cart.tsx"], 7)
        self.assertEqual(self.report["files"]["partialRuns"], 3)
        tiers = {t["tier"]: t["runs"] for t in self.report["riskTiers"]}
        self.assertEqual(tiers, {"Low": 9, "Medium": 3, "High": 2})
        self.assertEqual([t["tier"] for t in self.report["riskTiers"]], ["Low", "Medium", "High"])

    def test_suppression_advisory_ai_and_cost(self):
        sup = self.report["suppression"]
        self.assertEqual((sup["suppressed"], sup["advisory"], sup["gating"], sup["detailRuns"]), (2, 4, 13, 11))
        self.assertEqual({s["source"]: s["findings"] for s in sup["suppressedBySource"]}, {"inline": 1, "policy": 1})
        ai = self.report["ai"]
        self.assertEqual({s["status"]: s["runs"] for s in ai["status"]},
                         {"completed": 7, "skipped": 2, "failed": 1, "disabled": 3, "unrecorded": 1})
        self.assertEqual(ai["cost"], [{"currency": "USD", "total": "0.1317", "runs": 7}])
        self.assertEqual((ai["inputTokens"], ai["outputTokens"]), (31900, 5050))
        self.assertEqual(self.report["baseline"], {"runs": 3, "new": 4, "existing": 1, "resolved": 3})

    def test_no_window_keeps_old_runs(self):
        report = aggregate.aggregate(str(FIXTURES), when(NOW), days=None)
        self.assertEqual(report["runs"]["analysed"], 15)

    def test_empty_directory(self):
        with tempfile.TemporaryDirectory() as tmp:
            report = aggregate.aggregate(tmp, when(NOW), days=7)
        self.assertEqual(report["runs"]["analysed"], 0)
        self.assertEqual(report["weeks"], [])
        self.assertIn("No run summaries", render_markdown.render(report))
        self.assertIn("No run summaries", render_html.render(report))


class BaselineResolvedTests(unittest.TestCase):
    """A pull request run checks only the files it touched, but the baseline lists every finding of the default
    branch, so its ResolvedCount also counts baseline findings in untouched files. The reports must not show that
    sum as findings fixed."""

    @classmethod
    def setUpClass(cls):
        with tempfile.TemporaryDirectory() as tmp:
            # One pull request, two runs. Each fixed one finding in a touched file; the other 40 baseline findings
            # are in files the pull request did not touch, so the run never saw them.
            for name, stamp in (("2001", "2026-11-17T09:00:00Z"), ("2002", "2026-11-18T09:00:00Z")):
                write_run(tmp, name, summary=summary(
                    Timestamp=stamp, ActiveFindings=2,
                    Baseline={"Provided": True, "NewFindings": 1, "ExistingFindings": 1, "ResolvedCount": 41}))
            cls.report = aggregate.aggregate(tmp, when(NOW), days=None)
        cls.markdown = render_markdown.render(cls.report)
        cls.page = render_html.render(cls.report)

    def test_json_keeps_the_deprecated_field_for_1x_readers(self):
        self.assertEqual(self.report["schemaVersion"], "1.2")
        self.assertEqual(self.report["baseline"], {"runs": 2, "new": 2, "existing": 2, "resolved": 82})

    @staticmethod
    def section(text, start, next_heading):
        """The text of one report section: from its heading up to the next heading."""
        begin = text.index(start)
        end = text.find(next_heading, begin + len(start))
        return text[begin:end if end != -1 else len(text)]

    def test_markdown_table_has_only_new_and_existing(self):
        section = self.section(self.markdown, "## Baseline comparison", "\n## ")
        rows = [line for line in section.splitlines() if line.startswith("| ") and "---" not in line]
        self.assertEqual(rows, ["| Measure | Findings |", "| New | 2 |", "| Existing | 2 |"])

    def test_html_table_has_only_new_and_existing(self):
        section = self.section(self.page, "<h2>Baseline comparison</h2>", "<h2>")
        cells = re.findall(r"<td[^>]*>([^<]*)</td>", section)
        self.assertEqual(cells, ["New", "2", "Existing", "2"])

    def test_text_explains_rows_and_says_no_report_counts_baseline_fixes(self):
        for text, start, next_heading in ((self.markdown, "## Baseline comparison", "\n## "),
                                          (self.page, "<h2>Baseline comparison</h2>", "<h2>")):
            section = self.section(text, start, next_heading)
            self.assertNotIn("Resolved", section)
            self.assertIn("files its pull request touched", section)
            self.assertIn("New: findings in those files that are not on the baseline. Existing: findings that are.",
                          section)
            self.assertIn("No EIP report counts the baseline findings that pull requests fixed.", section)
            self.assertIn("Per-finding outcomes shows what happened to findings that pull requests raised; it leaves "
                          "out findings already on the baseline.", section)


class RunSummarySchema14Tests(unittest.TestCase):
    """A run-summary 1.4 (with AnalysedFileCount) is read like an earlier 1.x summary. The fixture is outside
    trend-runs so that the committed samples, which are built from trend-runs, do not change."""

    def test_run_summary_1_4_is_analysed(self):
        report = aggregate.aggregate(str(FIXTURES_SCHEMA_1_4), when(NOW), days=None)
        self.assertEqual(report["runs"]["analysed"], 1)
        self.assertEqual(report["gate"]["passed"], 1)
        self.assertEqual(report["rules"]["top"][0]["rule"], "WorkItemLinkage")
        self.assertEqual(report["riskTiers"][0]["tier"], "Low")


class RunSummarySchema16Tests(unittest.TestCase):
    """A run-summary 1.6 (with the Cost block) is read like an earlier 1.x summary: the trend report checks the major only."""

    def test_run_summary_1_6_is_analysed(self):
        report = aggregate.aggregate(str(FIXTURES_SCHEMA_1_6), when(NOW), days=None)
        self.assertEqual(report["runs"]["analysed"], 1)
        self.assertEqual(report["gate"]["passed"], 1)
        self.assertEqual(report["rules"]["top"][0]["rule"], "WorkItemLinkage")

    def test_a_later_minor_version_is_read_and_a_later_major_is_not(self):
        self.assertEqual(aggregate.schema_major("1.6"), aggregate.SUPPORTED_MAJOR)
        self.assertEqual(aggregate.schema_major("1.99"), aggregate.SUPPORTED_MAJOR)
        self.assertNotEqual(aggregate.schema_major("2.0"), aggregate.SUPPORTED_MAJOR)


class RunSummarySchema17Tests(unittest.TestCase):
    """A run-summary 1.7 (with the ReviewEffort block) is read like an earlier 1.x summary: the trend report checks the major only."""

    def test_run_summary_1_7_is_analysed(self):
        report = aggregate.aggregate(str(FIXTURES_SCHEMA_1_7), when(NOW), days=None)
        self.assertEqual(report["runs"]["analysed"], 1)
        self.assertEqual(report["gate"]["passed"], 1)
        self.assertEqual(aggregate.schema_major("1.7"), aggregate.SUPPORTED_MAJOR)


class RunSummarySchema18Tests(unittest.TestCase):
    """A run-summary 1.8 (with Ai.Redactions.PathNotes) is read like an earlier 1.x summary: the trend report checks the major only."""

    def test_run_summary_1_8_is_analysed(self):
        report = aggregate.aggregate(str(FIXTURES_SCHEMA_1_8), when(NOW), days=None)
        self.assertEqual(report["runs"]["analysed"], 1)
        self.assertEqual(report["gate"]["passed"], 1)
        self.assertEqual(aggregate.schema_major("1.8"), aggregate.SUPPORTED_MAJOR)


class FindingsSchema15Tests(unittest.TestCase):
    """A findings.json 1.5 (a dismissed finding: suppressionSource decision with decidedBy) is read like an earlier 1.x file."""

    def test_findings_1_5_is_analysed_and_the_dismissal_counts_as_suppressed_by_decision(self):
        report = aggregate.aggregate(str(FIXTURES_FINDINGS_1_5), when(NOW), days=None)
        self.assertEqual(report["runs"]["analysed"], 1)
        self.assertEqual(report["suppression"]["suppressed"], 1)
        self.assertEqual(report["suppression"]["suppressedBySource"], [{"source": "decision", "findings": 1}])
        self.assertEqual(aggregate.schema_major("1.5"), aggregate.SUPPORTED_MAJOR)


class OutcomeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.base = self.tmp.name

    def tearDown(self):
        self.tmp.cleanup()

    def rule_row(self, out, rule):
        return next(r for r in out["rules"]["top"] if r["rule"] == rule)

    def test_fixed_suppressed_and_present_at_merge(self):
        pr_run(self.base, "1", "feature/a", [finding("R1", "a1"), finding("R2", "a2"), finding("R3", "a3")],
               "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/a", [finding("R2", "a2", suppressed=True), finding("R3", "a3")],
               "2026-11-11T09:00:00Z", "merged")
        out, doc = derive(self.base)
        found = out["findings"]
        self.assertEqual((found["raised"], found["fixed"], found["suppressed"], found["presentAtMerge"]), (3, 1, 1, 1))
        self.assertEqual(found["fixRate"], 33.3)
        by_rule = {f["rule"]: f["outcome"] for f in doc["findingDetails"]}
        self.assertEqual(by_rule, {"R1": "fixed", "R2": "suppressed", "R3": "present"})
        self.assertEqual(doc["schemaVersion"], "1.0")

    def test_closed_open_and_unknown_states(self):
        pr_run(self.base, "1", "feature/closed", [finding("R1", "c1")], "2026-11-10T09:00:00Z", "closed")
        pr_run(self.base, "2", "feature/open", [finding("R1", "o1")], "2026-11-10T09:00:00Z", "open")
        pr_run(self.base, "3", "feature/none", [finding("R1", "n1")], "2026-11-10T09:00:00Z")
        out, _ = derive(self.base)
        prs, found = out["pullRequests"], out["findings"]
        self.assertEqual((prs["closed"], prs["open"], prs["unknown"], prs["singleRun"]), (1, 1, 1, 3))
        self.assertEqual((found["presentAtClose"], found["presentAtMerge"], found["unsettled"]), (1, 0, 2))
        self.assertEqual(found["settled"], 1)

    def test_open_pull_requests_do_not_enter_the_rates(self):
        pr_run(self.base, "1", "feature/open", [finding("R1", "o1")], "2026-11-10T09:00:00Z", "open")
        pr_run(self.base, "2", "feature/open", [], "2026-11-11T09:00:00Z", "open")
        out, _ = derive(self.base)
        self.assertEqual(out["findings"]["fixRate"], None)
        self.assertEqual(out["findings"]["unsettled"], 1)

    def test_line_independent_fingerprint_survives_a_rebase(self):
        pr_run(self.base, "1", "feature/r", [finding("R1", "same", v1="line10")], "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/r", [finding("R1", "same", v1="line42")], "2026-11-11T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual((out["findings"]["raised"], out["findings"]["fixed"], out["findings"]["presentAtMerge"]),
                         (1, 0, 1))

    def test_v1_only_pull_request_is_matched_and_flagged(self):
        pr_run(self.base, "1", "feature/v1", [finding("R1", v1="x1")], "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/v1", [], "2026-11-11T09:00:00Z", "merged")
        out, doc = derive(self.base)
        self.assertEqual(out["pullRequests"]["v1Only"], 1)
        self.assertEqual(out["findings"]["fixed"], 1)
        self.assertEqual(doc["pullRequestDetails"][0]["fingerprint"], "v1")

    def test_mixed_fingerprints_fall_back_to_v1(self):
        pr_run(self.base, "1", "feature/m", [finding("R1", v1="x1")], "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/m", [finding("R1", "y1", v1="x1")], "2026-11-11T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual((out["findings"]["fixed"], out["findings"]["presentAtMerge"]), (0, 1))

    def test_findings_without_any_fingerprint_are_left_out(self):
        pr_run(self.base, "1", "feature/n", [finding("R1")], "2026-11-10T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual(out["pullRequests"]["excluded"],
                         [{"reason": "findings-without-fingerprint", "pullRequests": 1}])
        self.assertEqual(out["findings"]["raised"], 0)

    def test_last_run_without_findings_leaves_the_pull_request_out(self):
        pr_run(self.base, "1", "feature/l", [finding("R1", "l1")], "2026-11-10T09:00:00Z", "merged")
        write_run(self.base, "2", summary=summary(Timestamp="2026-11-11T09:00:00Z", Branch="feature/l"))
        pathlib.Path(self.base, "2", "run-meta.json").write_text(
            json.dumps({"headBranch": "feature/l", "headRepositoryId": "1000001"}), encoding="utf-8")
        out, _ = derive(self.base)
        self.assertEqual(out["pullRequests"]["excluded"],
                         [{"reason": "last-run-without-findings", "pullRequests": 1}])

    def test_runs_without_meta_belong_to_no_pull_request(self):
        write_run(self.base, "1", summary=summary(Branch="feature/x"),
                  findings={"schemaVersion": "1.3", "findings": [finding("R1", "x1")]})
        out, _ = derive(self.base)
        self.assertEqual(out["pullRequests"]["seen"], 0)

    def test_forks_with_the_same_branch_name_are_separate_pull_requests(self):
        pr_run(self.base, "1", "main", [finding("R1", "a")], "2026-11-10T09:00:00Z", "merged", repo_id="1")
        pr_run(self.base, "2", "main", [finding("R1", "b")], "2026-11-11T09:00:00Z", "closed", repo_id="2")
        out, _ = derive(self.base)
        self.assertEqual(out["pullRequests"]["analysed"], 2)

    def test_existing_findings_are_counted_apart_and_advisory_is_noted(self):
        pr_run(self.base, "1", "feature/e", [finding("R1", "e1", status="existing"),
                                             finding("R2", "e2", advisory=True)], "2026-11-10T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual((out["findings"]["raised"], out["findings"]["existingExcluded"],
                          out["findings"]["advisory"]), (1, 1, 1))

    def test_duplicate_fingerprints_in_a_run_count_once(self):
        pr_run(self.base, "1", "feature/d", [finding("R1", v1="d"), finding("R1", v1="d", suppressed=True)],
               "2026-11-10T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual(out["findings"]["raised"], 1)

    def test_run_order_is_by_timestamp_not_folder_name(self):
        pr_run(self.base, "9", "feature/o", [finding("R1", "o1")], "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "1", "feature/o", [], "2026-11-11T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual(out["findings"]["fixed"], 1)

    def test_oversized_run_is_not_used_as_the_last_run(self):
        items = [finding("R1", "k{}".format(i)) for i in range(aggregate.MAX_ITEMS_PER_RUN + 1)]
        pr_run(self.base, "1", "feature/big", items, "2026-11-10T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual(out["pullRequests"]["excluded"][0]["reason"], "last-run-without-findings")

    def test_detail_records_are_capped(self):
        original = outcomes.MAX_FINDING_RECORDS
        outcomes.MAX_FINDING_RECORDS = 2
        try:
            pr_run(self.base, "1", "feature/c", [finding("R1", "c{}".format(i)) for i in range(4)],
                   "2026-11-10T09:00:00Z", "merged")
            _, doc = derive(self.base)
        finally:
            outcomes.MAX_FINDING_RECORDS = original
        self.assertEqual(len(doc["findingDetails"]), 2)
        self.assertTrue(doc["truncated"]["findingDetails"])

    def test_empty_findings_file_of_a_failed_run_is_not_a_fix(self):
        pr_run(self.base, "1", "feature/f", [finding("R1", "f1")], "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/f", [], "2026-11-11T09:00:00Z", "merged",
               PluginOutcomes=[{"Name": "Secrets", "Status": "timeout"}])
        out, _ = derive(self.base)
        self.assertEqual(out["findings"]["fixed"], 0)
        self.assertEqual(out["pullRequests"]["excluded"],
                         [{"reason": "last-run-without-findings", "pullRequests": 1}])

    def test_findings_file_that_disagrees_with_the_summary_is_unusable(self):
        pr_run(self.base, "1", "feature/g", [finding("R1", "g1")], "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/g", [], "2026-11-11T09:00:00Z", "merged", ActiveFindings=3)
        out, _ = derive(self.base)
        self.assertEqual(out["findings"]["fixed"], 0)
        self.assertEqual(out["pullRequests"]["excluded"][0]["reason"], "last-run-without-findings")

    def test_successful_plugins_and_matching_counts_are_usable(self):
        pr_run(self.base, "1", "feature/h", [finding("R1", "h1")], "2026-11-10T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/h", [], "2026-11-11T09:00:00Z", "merged",
               PluginOutcomes=[{"Name": "Secrets", "Status": "success"}])
        out, _ = derive(self.base)
        self.assertEqual(out["findings"]["fixed"], 1)

    def test_a_reused_branch_name_is_one_pull_request(self):
        pr_run(self.base, "1", "feature/reuse", [finding("R1", "u1")], "2026-11-01T09:00:00Z", "merged")
        pr_run(self.base, "2", "feature/reuse", [finding("R1", "u2")], "2026-11-12T09:00:00Z", "merged")
        out, _ = derive(self.base)
        self.assertEqual((out["pullRequests"]["analysed"], out["findings"]["fixed"],
                          out["findings"]["presentAtMerge"]), (1, 1, 1))

    def test_records_carry_the_head_repository_id(self):
        pr_run(self.base, "1", "main", [finding("R1", "a")], "2026-11-10T09:00:00Z", "merged", repo_id="1")
        pr_run(self.base, "2", "main", [finding("R1", "b")], "2026-11-11T09:00:00Z", "closed", repo_id="2")
        _, doc = derive(self.base)
        self.assertEqual({(f["headRepositoryId"], f["pullRequest"]) for f in doc["findingDetails"]},
                         {("1", "main"), ("2", "main")})
        self.assertEqual({p["headRepositoryId"] for p in doc["pullRequestDetails"]}, {"1", "2"})

    def test_fixture_outcomes(self):
        out = AggregateFixtureTests.report["outcomes"]
        prs, found = out["pullRequests"], out["findings"]
        self.assertEqual((prs["analysed"], prs["merged"], prs["closed"], prs["open"], prs["singleRun"], prs["v1Only"]),
                         (6, 4, 1, 1, 2, 1))
        self.assertEqual(prs["excluded"], [{"reason": "last-run-without-findings", "pullRequests": 1}])
        self.assertEqual((found["raised"], found["fixed"], found["suppressed"], found["presentAtMerge"],
                          found["presentAtClose"], found["unsettled"], found["advisory"]), (18, 5, 2, 4, 3, 4, 3))
        self.assertEqual(found["fixRate"], 35.7)

    def test_rules_with_few_findings_are_marked(self):
        row = self.rule_row(AggregateFixtureTests.report["outcomes"], "SecretScan")
        self.assertTrue(row["lowSample"])
        self.assertFalse(self.rule_row(AggregateFixtureTests.report["outcomes"], "TestExpectation")["lowSample"])

    def test_untrusted_rule_and_branch_text_is_escaped(self):
        evil = "<img src=x onerror=alert(1)>@team #1 [x](http://e.example) `|`"
        pr_run(self.base, "1", "feature/" + evil, [finding(evil, "z1")], "2026-11-10T09:00:00Z", "merged")
        report = aggregate.aggregate(self.base, when(NOW), days=None)
        md = render_markdown.render(report)
        page = render_html.render(report)
        self.assertNotIn(evil, md)
        self.assertNotIn("<img", page)
        self.assertIn("`<img", md)
        self.assertIn("Per-finding outcomes", md)
        for line in md.splitlines():
            if line.startswith("| `"):
                self.assertIn(len(re.findall(r"(?<!\\)\|", line)), (3, 4, 8, 11), line)

    def test_empty_report_has_a_clear_note(self):
        with tempfile.TemporaryDirectory() as tmp:
            report = aggregate.aggregate(tmp, when(NOW), days=7)
        self.assertEqual(report["outcomes"]["pullRequests"]["seen"], 0)
        write_run(self.base, "1", summary=summary())
        report = aggregate.aggregate(self.base, when(NOW), days=None)
        self.assertIn("No pull request data", render_markdown.render(report))
        self.assertIn("No pull request data", render_html.render(report))


class AggregateRobustnessTests(unittest.TestCase):
    def aggregate_one(self, tmp, **kwargs):
        return aggregate.aggregate(tmp, when(NOW), days=kwargs.get("days"))

    def test_symlinks_are_not_followed(self):
        with tempfile.TemporaryDirectory() as tmp, tempfile.TemporaryDirectory() as outside:
            write_run(outside, "real", summary())
            os.symlink(os.path.join(outside, "real"), os.path.join(tmp, "linked-run"))
            folder = write_run(tmp, "run-a", summary())
            target = pathlib.Path(outside) / "findings-target.json"
            target.write_text(json.dumps({"schemaVersion": "1.4", "findings": [{"rule": "X", "file": "f"}]}))
            os.symlink(target, folder / "findings.json")
            report = self.aggregate_one(tmp)
        self.assertEqual(report["runs"]["analysed"], 1)
        self.assertEqual(report["rules"]["total"], 0)
        reasons = {i["reason"]: i["runs"] for i in report["runs"]["skipped"]}
        self.assertEqual(reasons, {"symlink": 1})
        self.assertEqual(report["runs"]["summaryOnly"], [{"reason": "findings-unreadable", "runs": 1}])

    def test_symlinked_summary_is_skipped(self):
        with tempfile.TemporaryDirectory() as tmp, tempfile.TemporaryDirectory() as outside:
            target = pathlib.Path(outside) / "s.json"
            target.write_text(json.dumps(summary()))
            folder = pathlib.Path(tmp) / "run-a"
            folder.mkdir()
            os.symlink(target, folder / "run-summary.json")
            report = self.aggregate_one(tmp)
        self.assertEqual(report["runs"]["analysed"], 0)
        self.assertEqual(report["runs"]["skipped"], [{"reason": "symlink", "runs": 1}])

    def test_size_limits(self):
        with tempfile.TemporaryDirectory() as tmp:
            big = summary(Padding="x" * (aggregate.MAX_SUMMARY_BYTES + 1))
            write_run(tmp, "big-summary", big)
            write_run(tmp, "big-findings", summary(RunId="b"),
                      {"schemaVersion": "1.4", "pad": "x" * (aggregate.MAX_FINDINGS_BYTES + 1), "findings": []})
            report = self.aggregate_one(tmp)
        self.assertEqual(report["runs"]["skipped"], [{"reason": "summary-too-large", "runs": 1}])
        self.assertEqual(report["runs"]["summaryOnly"], [{"reason": "findings-too-large", "runs": 1}])

    def test_deeply_nested_json_is_unreadable_not_a_crash(self):
        with tempfile.TemporaryDirectory() as tmp:
            write_run(tmp, "deep", raw_summary="[" * 100000)
            write_run(tmp, "deep-object", raw_summary='{"a":' * 50000)
            report = self.aggregate_one(tmp)
        self.assertEqual(report["runs"]["skipped"], [{"reason": "summary-unreadable", "runs": 2}])

    def test_wrong_types_do_not_crash(self):
        weird = summary(CountsByRule={"A": "many", "B": -1, "C": True, "D": 2}, Ai="yes", Baseline=[1],
                        Trend={"TopFilesByFindings": [1, {"File": 5}, {"File": "ok.cs", "Count": 3}]},
                        PrRiskMetrics=7)
        with tempfile.TemporaryDirectory() as tmp:
            write_run(tmp, "w", weird, {"schemaVersion": "1.4", "findings": [1, "x", None, {"rule": 5}]})
            report = self.aggregate_one(tmp)
        self.assertEqual(report["runs"]["analysed"], 1)
        self.assertEqual(report["rules"]["top"], [{"rule": "unrecorded", "findings": 1, "runs": 1}])

    def test_camel_case_summary_keys_and_timestamp_forms(self):
        data = {"schemaVersion": "1.0", "timestamp": "2026-11-18T10:00:00+02:00", "gatePassed": False,
                "countsByRule": {"R": 2}}
        with tempfile.TemporaryDirectory() as tmp:
            write_run(tmp, "a", data)
            report = self.aggregate_one(tmp)
        self.assertEqual(report["gate"]["failed"], 1)
        self.assertEqual(report["runs"]["firstRun"], "2026-11-18T08:00:00Z")
        self.assertEqual(report["rules"]["top"][0]["rule"], "R")

    def test_bootstrap_schema_version_with_missing_fields_is_skipped(self):
        with tempfile.TemporaryDirectory() as tmp:
            write_run(tmp, "a", {"SchemaVersion": "1.0.0-bootstrap"})
            report = self.aggregate_one(tmp)
        self.assertEqual(report["runs"]["skipped"], [{"reason": "summary-fields-missing", "runs": 1}])

    def test_readers_check_the_major_version_only(self):
        for stamp, supported in (("1.0", True), ("1.99", True), ("2.0", False), ("2.1", False), ("0.9", False)):
            with self.subTest(version=stamp):
                with tempfile.TemporaryDirectory() as tmp:
                    write_run(tmp, "a", summary(SchemaVersion=stamp),
                              findings={"schemaVersion": stamp, "findings": [finding("R1", "x1")]})
                    report = self.aggregate_one(tmp)
                analysed = report["runs"]["analysed"]
                skipped = [item["reason"] for item in report["runs"]["skipped"]]
                self.assertEqual(analysed, 1 if supported else 0)
                self.assertEqual("summary-schema-unsupported" in skipped, not supported)

    def test_findings_version_is_read_by_major_only(self):
        for stamp, degraded in (("1.99", False), ("2.0", True)):
            with self.subTest(version=stamp):
                with tempfile.TemporaryDirectory() as tmp:
                    write_run(tmp, "a", summary(), findings={"schemaVersion": stamp, "findings": [finding("R1", "x1")]})
                    report = self.aggregate_one(tmp)
                self.assertEqual(report["runs"]["analysed"], 1)
                reasons = [item["reason"] for item in report["runs"]["summaryOnly"]]
                self.assertEqual("findings-schema-unsupported" in reasons, degraded, report["runs"])

    def test_numeric_run_folders_sort_by_number(self):
        with tempfile.TemporaryDirectory() as tmp:
            for name, stamp in (("999", "2026-11-18T09:00:00Z"), ("1000", "2026-11-18T09:00:00Z")):
                write_run(tmp, name, summary(Timestamp=stamp))
            report = self.aggregate_one(tmp)
            order = [e.name for e in sorted(os.scandir(tmp), key=aggregate.entry_order)]
        self.assertEqual(order, ["999", "1000"])
        self.assertEqual(report["runs"]["analysed"], 2)

    def test_summary_run_id_cannot_displace_a_real_run(self):
        with tempfile.TemporaryDirectory() as tmp:
            write_run(tmp, "100", summary(RunId="100", Repository="acme-co/acme-orders-web"))
            write_run(tmp, "101", summary(RunId="100", Repository="acme-co/acme-orders-web"))
            report = self.aggregate_one(tmp)
        self.assertEqual(report["runs"]["analysed"], 2)
        self.assertEqual(report["runs"]["skipped"], [])

    def test_run_limit(self):
        with tempfile.TemporaryDirectory() as tmp:
            for index in range(5):
                write_run(tmp, "r{}".format(index), summary(RunId=str(index)))
            original = aggregate.MAX_RUNS
            aggregate.MAX_RUNS = 3
            try:
                report = self.aggregate_one(tmp)
            finally:
                aggregate.MAX_RUNS = original
        self.assertEqual(report["runs"]["analysed"], 3)
        self.assertEqual(report["runs"]["skipped"], [{"reason": "over-run-limit", "runs": 2}])

    def test_parse_timestamp(self):
        self.assertEqual(when("2026-11-02T09:14:03.1234567Z"), datetime.datetime(2026, 11, 2, 9, 14, 3, tzinfo=UTC))
        self.assertEqual(when("2026-11-02T09:14:03"), datetime.datetime(2026, 11, 2, 9, 14, 3, tzinfo=UTC))
        self.assertIsNone(when("2026-13-02T09:14:03Z"))
        self.assertIsNone(when(20261102))


HOSTILE = [
    "<script>alert(1)</script>",
    "@octocat and @acme-co/team",
    "[click](https://evil.example/x) ![i](https://evil.example/i.png)",
    "`code` ``double`` | pipe |\\| escaped",
    "line one\n# Heading\n- list\r\n> quote",
    "https://evil.example/path www.evil.example #123 GH-45",
    "<img src=x onerror=alert(1)> &amp; ‮​",
    "x" * 500,
]


def hostile_report():
    with tempfile.TemporaryDirectory() as tmp:
        for index, text in enumerate(HOSTILE):
            findings = {"schemaVersion": "1.4", "findings": [
                {"rule": text, "file": text, "severity": "Major", "isSuppressed": False},
                {"rule": "ok", "file": "ok.cs", "severity": text, "isSuppressed": True, "suppressionSource": text}]}
            write_run(tmp, "r{}".format(index), summary(
                RunId=str(index), Repository=text, PrRiskMetrics={"RiskTier": text, "RiskScore": 5},
                Ai={"Status": "failed", "Reason": text, "EstimatedCost": 1, "Currency": text}), findings)
        return aggregate.aggregate(tmp, when(NOW), days=30)


def strip_code_spans(text):
    return re.sub(r"`[^`\n]*`", "", text)


class MarkdownEscapingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.report = hostile_report()
        cls.markdown = render_markdown.render(cls.report, repository=HOSTILE[0])

    def test_untrusted_text_only_appears_inside_code_spans(self):
        outside = strip_code_spans(self.markdown)
        for needle in ("<script", "@octocat", "evil.example", "onerror", "#123", "[click]", "![", "alert(1)", "GH-45"):
            self.assertNotIn(needle, outside, needle)

    def test_no_injected_blocks(self):
        for line in self.markdown.splitlines():
            if line.startswith("#"):
                self.assertRegex(line, r"^#{1,2} [A-Z]")
        headings = [l for l in self.markdown.splitlines() if l.startswith("#")]
        self.assertEqual(headings[0], "# EIP trend report")
        self.assertNotIn("# Heading", strip_code_spans(self.markdown))
        self.assertNotIn("\r", self.markdown)
        self.assertFalse(any(l.startswith(("- ", "> ")) for l in self.markdown.splitlines()))

    def test_tables_keep_their_cell_count(self):
        for line in self.markdown.splitlines():
            if line.startswith("|"):
                cells = re.split(r"(?<!\\)\|", line.strip())
                self.assertGreaterEqual(len(cells), 4, line)
        tables = {}
        block = []
        for line in self.markdown.splitlines() + [""]:
            if line.startswith("|"):
                block.append(len(re.split(r"(?<!\\)\|", line.strip())))
            elif block:
                self.assertEqual(len(set(block)), 1, block)
                block = []

    def test_code_helper(self):
        self.assertEqual(render_markdown.code("a`b|c"), "`a'b\\|c`")
        self.assertEqual(render_markdown.code("  \n "), "(none)")
        self.assertEqual(len(render_markdown.code("x" * 500)), render_markdown.MAX_CELL + 2)
        self.assertNotIn("‮", render_markdown.code("a‮b"))

    def test_size_is_bounded(self):
        self.assertLessEqual(len(self.markdown.encode("utf-8")), render_markdown.MAX_BODY_BYTES)


class HtmlTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.page = render_html.render(hostile_report(), repository=HOSTILE[0])
        cls.sample = render_html.render(aggregate.aggregate(str(FIXTURES), when(NOW), days=42))

    def test_untrusted_text_is_escaped(self):
        for needle in ("<script", "<img", "</script"):
            self.assertNotIn(needle, self.page, needle)
        self.assertIn("&lt;script&gt;", self.page)

    def test_no_active_content_or_external_resources(self):
        for page in (self.sample,):
            self.assertNotRegex(page, r"(?i)<script|<link|<iframe|<object|<embed|<img|<form|\son[a-z]+=|\sstyle=")
            self.assertNotRegex(page, r"(?i)(src|href)=")
            self.assertNotIn("http://", page)
            self.assertNotIn("https://", page)

    def test_csp_hash_matches_the_style_block(self):
        match = re.search(r'Content-Security-Policy" content="([^"]+)"', self.sample)
        self.assertIsNotNone(match)
        policy = match.group(1).replace("&#x27;", "'")
        style = re.search(r"<style>(.*?)</style>", self.sample, re.S).group(1)
        digest = hashlib.sha256(style.encode("utf-8")).digest()
        import base64
        self.assertIn("style-src 'sha256-{}'".format(base64.b64encode(digest).decode()), policy)
        self.assertIn("default-src 'none'", policy)
        self.assertNotIn("unsafe-inline", policy)
        self.assertEqual(self.sample.count("<style>"), 1)

    def test_charts_have_text_alternatives(self):
        self.assertIn('role="img"', self.sample)
        self.assertIn("<caption>", self.sample)


class FakeGh:
    """Serves artefact listings and archives like gh api would."""

    def __init__(self, artefacts, archives):
        self.artefacts = artefacts
        self.archives = archives
        self.calls = []

    def __call__(self, args):
        self.calls.append(args)
        path = args[-1]
        if "/zip" in path:
            artefact_id = path.split("/")[-2]
            data = self.archives.get(artefact_id)
            if data is None:
                raise fetch_artifacts.FetchError("HTTP 404")
            return data
        name = re.search(r"name=([^&]+)", path).group(1)
        page = int(re.search(r"[&?]page=(\d+)", path).group(1))
        items = [a for a in self.artefacts if a["name"] == name]
        start = (page - 1) * fetch_artifacts.PAGE_SIZE
        return json.dumps({"artifacts": items[start:start + fetch_artifacts.PAGE_SIZE]}).encode()


def make_zip(members):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as zf:
        for name, data in members:
            if isinstance(name, zipfile.ZipInfo):
                zf.writestr(name, data)
            else:
                zf.writestr(name, data)
    return buffer.getvalue()


def artefact(artefact_id, name, run_id, created, size=100, expired=False):
    return {"id": artefact_id, "name": name, "size_in_bytes": size, "expired": expired, "created_at": created,
            "workflow_run": {"id": run_id}}


class FetchTests(unittest.TestCase):
    def setUp(self):
        self.now = when(NOW)
        self.logs = []
        self.tmp = tempfile.TemporaryDirectory()
        self.dest = os.path.join(self.tmp.name, "runs")

    def tearDown(self):
        self.tmp.cleanup()

    def run_fetch(self, gh, **kwargs):
        return fetch_artifacts.fetch("acme-co/acme-orders-web", "eip", kwargs.pop("days", 28), self.dest,
                                     now=self.now, gh=gh, log=self.logs.append, **kwargs)

    def test_downloads_pairs_and_extracts_only_the_two_members(self):
        gh = FakeGh(
            [artefact(1, "eip-run-summary", 10, "2026-11-20T08:00:00Z"),
             artefact(2, "eip-findings", 10, "2026-11-20T08:00:01Z"),
             artefact(3, "eip-run-summary", 11, "2026-11-21T08:00:00Z"),
             artefact(4, "eip-run-summary", 12, "2026-09-01T08:00:00Z"),
             artefact(5, "eip-run-summary", 13, "2026-11-21T08:00:00Z", expired=True)],
            {"1": make_zip([("run-summary.json", b'{"a": 1}')]), "2": make_zip([("findings.json", b"{}")]),
             "3": make_zip([("run-summary.json", b"{}")])})
        counts = self.run_fetch(gh)
        self.assertEqual(counts["runs"], 2)
        self.assertEqual(counts["findingsMissing"], 1)
        self.assertEqual(sorted(os.listdir(self.dest)), ["10", "11"])
        self.assertEqual(sorted(os.listdir(os.path.join(self.dest, "10"))), ["findings.json", "run-summary.json"])
        for call in gh.calls:
            self.assertEqual(call[0], "api")

    def test_bad_archives_are_refused(self):
        link = zipfile.ZipInfo("run-summary.json")
        link.external_attr = 0o120777 << 16
        cases = {
            "1": make_zip([("run-summary.json", b"{}"), ("extra.txt", b"x")]),
            "2": make_zip([("../run-summary.json", b"{}")]),
            "3": make_zip([(link, b"/etc/passwd")]),
            "4": make_zip([("run-summary.json", b"x" * (fetch_artifacts.SUMMARY_CAP + 1))]),
            "5": b"not a zip",
        }
        listing = [artefact(i, "eip-run-summary", 100 + i, "2026-11-20T08:00:00Z") for i in range(1, 6)]
        counts = self.run_fetch(FakeGh(listing, cases))
        self.assertEqual(counts["runs"], 0)
        self.assertEqual(counts["summaryFailed"], 5)
        for run_dir in os.listdir(self.dest):
            self.assertEqual(os.listdir(os.path.join(self.dest, run_dir)), [])
        self.assertEqual(len(self.logs), 5)

    def test_oversize_listing_entry_is_not_downloaded(self):
        gh = FakeGh([artefact(1, "eip-run-summary", 10, "2026-11-20T08:00:00Z", size=50 * 1024 * 1024)], {})
        counts = self.run_fetch(gh)
        self.assertEqual(counts["summaryFailed"], 1)
        self.assertFalse(any("/zip" in call[-1] for call in gh.calls))

    def test_run_limit_keeps_the_newest(self):
        listing = [artefact(i, "eip-run-summary", 200 + i, "2026-11-{:02d}T08:00:00Z".format(i)) for i in range(1, 6)]
        archives = {str(i): make_zip([("run-summary.json", b"{}")]) for i in range(1, 6)}
        counts = self.run_fetch(FakeGh(listing, archives), max_runs=2)
        self.assertEqual(counts["overLimit"], 3)
        self.assertEqual(sorted(os.listdir(self.dest)), ["204", "205"])

    def test_listing_failure_and_bad_arguments(self):
        def failing(args):
            raise fetch_artifacts.FetchError("HTTP 403")
        with self.assertRaises(fetch_artifacts.FetchError):
            self.run_fetch(failing)
        for repo, prefix, days in (("bad repo", "eip", 28), ("a/b", "eip;rm", 28), ("a/b", "eip", 0), ("a/b", "eip", 91)):
            with self.assertRaises(fetch_artifacts.FetchError):
                fetch_artifacts.fetch(repo, prefix, days, os.path.join(self.tmp.name, "x"), now=self.now,
                                      gh=FakeGh([], {}), log=self.logs.append)

    def test_destination_must_be_outside_the_workspace(self):
        inner = os.path.join(self.tmp.name, "checkout", "runs")
        with self.assertRaises(fetch_artifacts.FetchError):
            fetch_artifacts.fetch("a/b", "eip", 28, inner, now=self.now, gh=FakeGh([], {}), log=self.logs.append,
                                  workspace=os.path.join(self.tmp.name, "checkout"))
        self.assertFalse(os.path.exists(inner))
        fetch_artifacts.fetch("a/b", "eip", 28, self.dest, now=self.now, gh=FakeGh([], {}), log=self.logs.append,
                              workspace=os.path.join(self.tmp.name, "checkout"))

    def test_page_limit_is_a_warning(self):
        listing = [artefact(i, "eip-run-summary", 1000 + i, "2026-11-20T08:00:00Z")
                   for i in range(1, fetch_artifacts.PAGE_SIZE * 2 + 1)]
        original = fetch_artifacts.MAX_PAGES
        fetch_artifacts.MAX_PAGES = 2
        try:
            found = fetch_artifacts.list_artefacts("a/b", "eip-run-summary", self.now - datetime.timedelta(days=28),
                                                   FakeGh(listing, {}), self.logs.append)
        finally:
            fetch_artifacts.MAX_PAGES = original
        self.assertEqual(len(found), fetch_artifacts.PAGE_SIZE * 2)
        self.assertTrue(any("stopped at" in line for line in self.logs))

    def test_destination_must_be_empty(self):
        os.makedirs(self.dest)
        pathlib.Path(self.dest, "stale").write_text("x")
        with self.assertRaises(fetch_artifacts.FetchError):
            self.run_fetch(FakeGh([], {}))

    def test_fetched_runs_feed_the_aggregator(self):
        summary_json = json.dumps(summary(RunId="10")).encode()
        gh = FakeGh([artefact(1, "eip-run-summary", 10, "2026-11-20T08:00:00Z")],
                    {"1": make_zip([("run-summary.json", summary_json)])})
        self.run_fetch(gh)
        report = aggregate.aggregate(self.dest, self.now, days=28)
        self.assertEqual(report["runs"]["analysed"], 1)


class PullRequestFetchTests(unittest.TestCase):
    """fetch records run-meta.json from the artefact listing and the commits API."""

    SHA1, SHA2 = "a" * 40, "b" * 40

    def setUp(self):
        self.now = when(NOW)
        self.logs = []
        self.tmp = tempfile.TemporaryDirectory()
        self.dest = os.path.join(self.tmp.name, "runs")

    def tearDown(self):
        self.tmp.cleanup()

    def run_fetch(self, gh):
        return fetch_artifacts.fetch("acme-co/acme-orders-web", "eip", 28, self.dest, now=self.now, gh=gh,
                                     log=self.logs.append)

    def listing(self, artefact_id, run_id, created, branch, sha):
        item = artefact(artefact_id, "eip-run-summary", run_id, created)
        item["workflow_run"].update({"head_branch": branch, "head_sha": sha, "head_repository_id": 77})
        return item

    def archives(self, ids, branch):
        return {str(i): make_zip([("run-summary.json", json.dumps(summary(Branch=branch, Timestamp="2026-11-20T08:00:00Z")).encode())]) for i in ids}

    def gh_with(self, pulls, artefacts, archives, fail=False):
        base = FakeGh(artefacts, archives)

        def gh(args):
            if "/commits/" in args[-1]:
                base.calls.append(args)
                if fail:
                    raise fetch_artifacts.FetchError("HTTP 403")
                return json.dumps(pulls).encode()
            return base(args)
        gh.calls = base.calls
        return gh

    def meta(self, run_id):
        with open(os.path.join(self.dest, run_id, "run-meta.json"), encoding="utf-8") as handle:
            return json.load(handle)

    def test_meta_records_branch_and_pull_request_state(self):
        arts = [self.listing(1, 10, "2026-11-20T08:00:00Z", "feature/a", self.SHA1),
                self.listing(2, 11, "2026-11-21T08:00:00Z", "feature/a", self.SHA2)]
        pulls = [{"number": 7, "state": "closed", "merged_at": "2026-11-21T09:00:00Z",
                  "head": {"ref": "feature/a", "sha": self.SHA2}},
                 {"number": 3, "state": "closed", "merged_at": None, "head": {"ref": "other", "sha": self.SHA2}}]
        gh = self.gh_with(pulls, arts, self.archives([1, 2], "feature/a"))
        counts = self.run_fetch(gh)
        self.assertEqual((counts["pullRequests"], counts["pullRequestStatesUnknown"]), (1, 0))
        for run_id in ("10", "11"):
            meta = self.meta(run_id)
            self.assertEqual((meta["headBranch"], meta["headRepositoryId"], meta["pullRequestState"],
                              meta["pullRequestNumber"]), ("feature/a", "77", "merged", 7))
        lookups = [c[-1] for c in gh.calls if "/commits/" in c[-1]]
        self.assertEqual(lookups, ["repos/acme-co/acme-orders-web/commits/{}/pulls?per_page=30".format(self.SHA2)])

    def test_fetched_pull_request_runs_feed_the_outcomes(self):
        arts = [self.listing(1, 10, "2026-11-20T08:00:00Z", "feature/a", self.SHA1)]
        pulls = [{"number": 7, "state": "open", "merged_at": None, "head": {"ref": "feature/a", "sha": self.SHA1}}]
        self.run_fetch(self.gh_with(pulls, arts, self.archives([1], "feature/a")))
        write_run(self.dest, "10", findings={"schemaVersion": "1.3", "findings": [finding("R1", "a1")]})
        path = pathlib.Path(self.dest, "10", "run-summary.json")
        data = json.loads(path.read_text(encoding="utf-8"))
        data["ActiveFindings"] = 1
        path.write_text(json.dumps(data), encoding="utf-8")
        report = aggregate.aggregate(self.dest, when(NOW), days=None)
        self.assertEqual(report["outcomes"]["pullRequests"]["open"], 1)

    def test_two_matching_pull_requests_prefer_the_head_commit_then_the_higher_number(self):
        arts = [self.listing(1, 10, "2026-11-20T08:00:00Z", "feature/a", self.SHA2)]
        pulls = [{"number": 9, "state": "open", "merged_at": None, "head": {"ref": "feature/a", "sha": self.SHA1}},
                 {"number": 5, "state": "closed", "merged_at": None, "head": {"ref": "feature/a", "sha": self.SHA2}},
                 {"number": 4, "state": "closed", "merged_at": None, "head": {"ref": "feature/a", "sha": self.SHA2}}]
        self.run_fetch(self.gh_with(pulls, arts, self.archives([1], "feature/a")))
        self.assertEqual((self.meta("10")["pullRequestNumber"], self.meta("10")["pullRequestState"]), (5, "closed"))
        pulls = [{"number": 9, "state": "open", "merged_at": None, "head": {"ref": "feature/a", "sha": self.SHA1}},
                 {"number": 6, "state": "closed", "merged_at": None, "head": {"ref": "feature/a", "sha": self.SHA1}}]
        self.tearDown()
        self.setUp()
        self.run_fetch(self.gh_with(pulls, arts, self.archives([1], "feature/a")))
        self.assertEqual(self.meta("10")["pullRequestNumber"], 9)

    def test_failed_lookup_is_a_warning_and_leaves_the_state_unknown(self):
        arts = [self.listing(1, 10, "2026-11-20T08:00:00Z", "feature/a", self.SHA1)]
        counts = self.run_fetch(self.gh_with([], arts, self.archives([1], "feature/a"), fail=True))
        self.assertEqual(counts["pullRequestStatesUnknown"], 1)
        self.assertNotIn("pullRequestState", self.meta("10"))
        self.assertTrue(any("pull request state" in log for log in self.logs))

    def test_runs_that_are_not_pull_request_runs_get_no_meta(self):
        arts = [self.listing(1, 10, "2026-11-20T08:00:00Z", "main", self.SHA1)]
        gh = self.gh_with([], arts, self.archives([1], ""))
        self.run_fetch(gh)
        self.assertEqual(os.listdir(os.path.join(self.dest, "10")), ["run-summary.json"])
        self.assertFalse([c for c in gh.calls if "/commits/" in c[-1]])

    def test_lookups_stop_after_repeated_failures(self):
        arts, archives = [], {}
        for i in range(1, 8):
            arts.append(self.listing(i, 100 + i, "2026-11-20T08:00:00Z", "feature/b{}".format(i), "{:040x}".format(i)))
            archives.update(self.archives([i], "feature/b{}".format(i)))
        gh = self.gh_with([], arts, archives, fail=True)
        counts = self.run_fetch(gh)
        self.assertEqual(len([c for c in gh.calls if "/commits/" in c[-1]]), fetch_artifacts.MAX_LOOKUP_FAILURES)
        self.assertEqual(counts["pullRequestStatesUnknown"], 7)


class SampleAndCliTests(unittest.TestCase):
    def build(self, out):
        return subprocess.run(
            [sys.executable, "-I", str(TREND / "trend_report.py"), "build", "--runs", str(FIXTURES), "--out", out,
             *SAMPLE_ARGS], capture_output=True, text=True, check=False)

    def test_committed_sample_matches_a_fresh_build(self):
        regenerate = ("python3 -I reporting/trend/trend_report.py build --runs reporting/tests/fixtures/trend-runs "
                      "--out docs/samples --days 42 --now {} --repository acme-co/acme-orders-web".format(NOW))
        with tempfile.TemporaryDirectory() as first, tempfile.TemporaryDirectory() as second:
            self.assertEqual(self.build(first).returncode, 0)
            self.assertEqual(self.build(second).returncode, 0)
            for name in ("trend-report.md", "trend-report.html", "trend-report.json", "outcomes.json"):
                fresh = pathlib.Path(first, name).read_bytes()
                self.assertEqual(fresh, pathlib.Path(second, name).read_bytes(), name + " is not deterministic")
                self.assertEqual(fresh, (SAMPLES / name).read_bytes(),
                                 "docs/samples/{} is out of date; regenerate with: {}".format(name, regenerate))

    def test_sample_holds_no_real_names(self):
        text = "".join(p.read_text(encoding="utf-8") for p in SAMPLES.glob("trend-report.*"))
        self.assertIn("acme-co/acme-orders-web", text)
        self.assertNotRegex(text, r"@(?!media)[A-Za-z]")

    def test_cli_rejects_a_bad_clock(self):
        done = subprocess.run([sys.executable, "-I", str(TREND / "trend_report.py"), "build", "--runs", str(FIXTURES),
                               "--out", tempfile.gettempdir(), "--now", "yesterday"], capture_output=True, text=True)
        self.assertNotEqual(done.returncode, 0)


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.text = WORKFLOW.read_text(encoding="utf-8")
        cls.data = yaml.safe_load(cls.text)
        cls.issue_text = ISSUE_WORKFLOW.read_text(encoding="utf-8")
        cls.issue_data = yaml.safe_load(cls.issue_text)

    def test_report_workflow_needs_no_write_scope(self):
        self.assertEqual(self.data["permissions"], {"contents": "read"})
        self.assertEqual(list(self.data["jobs"]), ["report"])
        self.assertEqual(self.data["jobs"]["report"]["permissions"], {"contents": "read", "actions": "read"})
        self.assertNotIn("pull-requests", self.text)
        self.assertNotRegex(self.text, r"(?m)^\s+[a-z-]+: write\s*$")
        for trigger in ("workflow_call", "workflow_dispatch"):
            self.assertNotIn("create-issue", self.data[True][trigger]["inputs"])

    def test_issue_workflow_permissions_and_inputs(self):
        self.assertEqual(self.issue_data["permissions"], {})
        job = self.issue_data["jobs"]["issue"]
        self.assertEqual(job["permissions"], {"issues": "write", "actions": "read"})
        self.assertEqual(list(self.issue_data[True]), ["workflow_call"])
        self.assertEqual(list(self.issue_data[True]["workflow_call"]["inputs"]), ["artifact-prefix"])

    def test_issue_workflow_edits_only_issues_it_authored(self):
        self.assertIn('--author "app/github-actions"', self.issue_text)
        self.assertIn('--label "${EIP_LABEL}"', self.issue_text)
        self.assertEqual(self.issue_data["concurrency"]["cancel-in-progress"], False)
        lookup = self.issue_text.index("gh issue list")
        self.assertLess(lookup, self.issue_text.index("gh issue edit"))
        list_command = self.issue_text[lookup:self.issue_text.index("--jq", lookup)]
        self.assertIn("--author", list_command)
        self.assertIn("--label", list_command)
        self.assertIn("gh label create", self.issue_text)
        self.assertIn("|| true", self.issue_text)
        create = self.issue_text.index("gh issue create")
        self.assertIn("--label", self.issue_text[create:create + 200])

    def test_issue_body_comes_only_from_the_escaped_report_file(self):
        self.assertEqual(self.issue_text.count("--body-file"), 2)
        self.assertNotIn("--body ", self.issue_text)
        self.assertNotIn("--body\n", self.issue_text)
        self.assertIn("! -L", self.issue_text)
        self.assertIn("trend-report.md", self.issue_text)
        self.assertEqual(self.issue_text.count("gh issue edit"), 1)
        self.assertIn("gh issue create", self.issue_text)
        self.assertIn('select(.title == \\"${EIP_TITLE}\\")', self.issue_text)

    def test_third_party_actions_are_pinned_by_full_sha(self):
        for text in (self.text, self.issue_text):
            uses = re.findall(r"^\s*(?:-\s*)?uses:\s*(\S+)", text, re.M)
            self.assertTrue(uses)
            for item in uses:
                self.assertRegex(item, r"^[\w./-]+@[0-9a-f]{40}$")

    def test_scripts_run_isolated_and_inputs_reach_them_through_env(self):
        self.assertIn("python3 -I .eip-repo/reporting/trend/trend_report.py fetch", self.text)
        for text in (self.text, self.issue_text):
            self.assertNotRegex(text, r"run:[^\n]*\$\{\{\s*inputs\.")
            for block in re.findall(r"run: \|\n((?:          .*\n)+)", text):
                self.assertNotIn("${{", block)


if __name__ == "__main__":
    unittest.main()
