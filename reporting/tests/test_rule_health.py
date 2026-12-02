"""Tests for the rule-health section of the trend report (reporting/trend/outcomes.py, ``ruleHealth``).

Run from the repository root:
    python3 -m unittest discover -s reporting/tests -v
"""
import json
import pathlib
import re
import sys
import tempfile
import unittest
from unittest import mock

from test_trend_report import (FIXTURES, NOW, ROOT, SAMPLES, TREND, aggregate, finding, pr_run, render_html,
                               render_markdown, when)

import outcomes  # noqa: E402  (reporting/trend is on the path through test_trend_report)


def seed(base, branch, rule, fixed=0, suppressed=0, present=0, state="merged", tag=None, start=1):
    """Write two runs of one pull request: the first reports every finding, the last keeps the
    suppressed and the present ones, so the others count as fixed."""
    tag = tag or branch.replace("/", "-")
    names = ["{}-{}".format(tag, i) for i in range(fixed + suppressed + present)]
    first = [finding(rule, "{}-{}".format(rule, n)) for n in names]
    keep = names[fixed:fixed + suppressed], names[fixed + suppressed:]
    last = [finding(rule, "{}-{}".format(rule, n), suppressed=True) for n in keep[0]]
    last += [finding(rule, "{}-{}".format(rule, n)) for n in keep[1]]
    pr_run(base, str(start), "feature/" + branch, first, "2026-11-10T09:00:00Z", state)
    pr_run(base, str(start + 1), "feature/" + branch, last, "2026-11-11T09:00:00Z", state)


def spread(case, rule, prs, fixed=0, suppressed=0, present=0, **kwargs):
    """Add one rule's counts across `prs` pull requests, as evenly as the counts allow."""
    for index in range(prs):
        share = [n // prs + (1 if index < n % prs else 0) for n in (fixed, suppressed, present)]
        case.add("{}-{}".format(rule, index), rule, fixed=share[0], suppressed=share[1], present=share[2], **kwargs)


def health(base):
    return aggregate.aggregate(str(base), when(NOW), days=None)["ruleHealth"]


class RuleHealthTestCase(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.base = self.tmp.name
        self.next_run = 1

    def tearDown(self):
        self.tmp.cleanup()

    def add(self, branch, rule, **counts):
        seed(self.base, branch, rule, start=self.next_run, **counts)
        self.next_run += 2

    def rows(self):
        return {row["rule"]: row for row in health(self.base)["rows"]}


class AggregationTests(RuleHealthTestCase):
    def test_shares_findings_and_pull_requests(self):
        self.add("a", "R1", fixed=2, suppressed=1, present=1)
        self.add("b", "R1", fixed=1, suppressed=1, present=1)
        row = self.rows()["R1"]
        self.assertEqual((row["findings"], row["pullRequests"]), (7, 2))
        self.assertEqual((row["fixedShare"], row["suppressedShare"], row["presentAtMergeShare"]), (42.9, 28.6, 28.6))

    def test_present_at_close_counts_as_a_finding_but_has_no_share(self):
        self.add("a", "R1", present=2, state="closed")
        self.add("b", "R1", present=2)
        row = self.rows()["R1"]
        self.assertEqual(row["findings"], 4)
        self.assertEqual((row["presentAtMergeShare"], row["fixedShare"], row["suppressedShare"]), (50.0, 0.0, 0.0))

    def test_open_unknown_and_existing_findings_are_left_out(self):
        self.add("open", "R1", fixed=3, state="open")
        self.add("none", "R1", fixed=3, state=None)
        self.add("merged", "R2", fixed=1)
        pr_run(self.base, "90", "feature/base", [finding("R3", "e1", status="existing")], "2026-11-10T09:00:00Z", "merged")
        result = health(self.base)
        self.assertEqual([r["rule"] for r in result["rows"]], ["R2"])
        self.assertEqual(result["distinct"], 1)

    def test_a_rule_with_only_unsettled_findings_has_no_row_and_no_zero_division(self):
        self.add("open", "R1", present=2, state="open")
        result = health(self.base)
        self.assertEqual(result["rows"], [])
        self.assertFalse(result["truncated"])

    def test_no_pull_requests_gives_an_empty_section(self):
        with tempfile.TemporaryDirectory() as empty:
            result = health(empty)
        self.assertEqual((result["rows"], result["distinct"]), ([], 0))

    def test_sorted_by_findings_then_rule_id(self):
        self.add("a", "Zeta", fixed=3)
        self.add("b", "Beta", fixed=2)
        self.add("c", "Alpha", fixed=2)
        self.assertEqual([r["rule"] for r in health(self.base)["rows"]], ["Zeta", "Alpha", "Beta"])

    def test_row_cap_and_note(self):
        count = outcomes.HEALTH_MAX_ROWS + 3
        for index in range(count):
            self.add("b{:03d}".format(index), "R{:03d}".format(index), fixed=1)
        result = health(self.base)
        self.assertEqual(len(result["rows"]), outcomes.HEALTH_MAX_ROWS)
        self.assertEqual((result["distinct"], result["truncated"]), (count, True))
        self.assertEqual(result["rows"][0]["rule"], "R000")
        report = aggregate.aggregate(self.base, when(NOW), days=None)
        note = "Showing the {} rules with the most findings of {}.".format(outcomes.HEALTH_MAX_ROWS, count)
        self.assertIn(note, render_markdown.render(report))
        self.assertIn(note, render_html.render(report))

    def test_no_note_when_every_rule_fits(self):
        self.add("a", "R1", fixed=1)
        report = aggregate.aggregate(self.base, when(NOW), days=None)
        self.assertNotIn("Showing the", render_markdown.render(report))


class HintTests(unittest.TestCase):
    def hint(self, findings, fixed=0, suppressed=0, present=0, prs=3):
        return outcomes.health_hint(findings, prs, fixed, suppressed, present)

    def test_sample_size_gate(self):
        self.assertEqual(outcomes.HEALTH_MIN_FINDINGS, 10)
        self.assertEqual(self.hint(9, suppressed=9), "too-little-data")
        self.assertEqual(self.hint(9, present=9), "too-little-data")
        self.assertEqual(self.hint(9, fixed=9), "too-little-data")
        self.assertEqual(self.hint(10, suppressed=10), "often-suppressed")
        self.assertEqual(self.hint(1), "too-little-data")

    def test_pull_request_gate(self):
        self.assertEqual(outcomes.HEALTH_MIN_PULL_REQUESTS, 3)
        self.assertEqual(self.hint(10, suppressed=10, prs=1), "too-little-data")
        self.assertEqual(self.hint(50, fixed=50, prs=2), "too-little-data")
        self.assertEqual(self.hint(10, suppressed=10, prs=3), "often-suppressed")
        self.assertEqual(self.hint(10, present=10, prs=3), "rarely-acted-on")
        self.assertEqual(self.hint(10, fixed=10, prs=4), "effective")
        self.assertEqual(self.hint(9, fixed=9, prs=3), "too-little-data")
        self.assertIsNone(self.hint(10, prs=3))
        self.assertEqual(self.hint(10, prs=2), "too-little-data")

    def test_suppressed_boundary(self):
        self.assertEqual(self.hint(10, suppressed=5, present=5), "often-suppressed")
        self.assertIsNone(self.hint(10, suppressed=4, fixed=0, present=3))
        self.assertEqual(self.hint(11, suppressed=5, present=6), None)
        self.assertEqual(self.hint(11, suppressed=6, present=5), "often-suppressed")

    def test_present_at_merge_boundary(self):
        self.assertEqual(self.hint(10, present=8), "rarely-acted-on")
        self.assertIsNone(self.hint(10, present=7))
        self.assertIsNone(self.hint(11, present=8))
        self.assertEqual(self.hint(11, present=9), "rarely-acted-on")

    def test_fixed_boundary(self):
        self.assertEqual(self.hint(10, fixed=5), "effective")
        self.assertIsNone(self.hint(10, fixed=4))
        self.assertIsNone(self.hint(11, fixed=5))
        self.assertEqual(self.hint(11, fixed=6), "effective")

    def test_order_when_two_hints_could_apply(self):
        self.assertEqual(self.hint(10, fixed=5, suppressed=5), "often-suppressed")

    def test_thresholds_are_documented_constants(self):
        self.assertEqual((outcomes.HEALTH_SUPPRESSED_PERCENT, outcomes.HEALTH_PRESENT_PERCENT,
                          outcomes.HEALTH_FIXED_PERCENT), (50, 80, 50))
        self.assertEqual(outcomes.HEALTH_HINTS["often-suppressed"], "often suppressed: review the rule or its threshold")
        self.assertEqual(outcomes.HEALTH_HINTS["rarely-acted-on"], "rarely acted on")
        self.assertEqual(outcomes.HEALTH_HINTS["effective"], "effective")
        self.assertEqual(outcomes.HEALTH_HINTS["too-little-data"], "too little data")


class HintOnDataTests(RuleHealthTestCase):
    def test_hints_in_the_report(self):
        spread(self, "Noisy", 3, fixed=1, suppressed=6, present=3)
        spread(self, "Ignored", 3, present=9, fixed=1)
        spread(self, "Useful", 3, fixed=6, present=4)
        spread(self, "Middling", 3, fixed=3, suppressed=2, present=5)
        spread(self, "Small", 3, suppressed=9)
        spread(self, "Narrow", 2, suppressed=12)
        rows = self.rows()
        self.assertEqual(rows["Noisy"]["hint"], "often-suppressed")
        self.assertEqual(rows["Noisy"]["hintText"], "often suppressed: review the rule or its threshold")
        self.assertEqual(rows["Ignored"]["hint"], "rarely-acted-on")
        self.assertEqual(rows["Useful"]["hint"], "effective")
        self.assertIsNone(rows["Middling"]["hint"])
        self.assertEqual(rows["Middling"]["hintText"], "")
        self.assertEqual(rows["Small"]["hintText"], "too little data")
        self.assertEqual((rows["Narrow"]["findings"], rows["Narrow"]["pullRequests"], rows["Narrow"]["hint"]),
                         (12, 2, "too-little-data"))
        markdown = render_markdown.render(aggregate.aggregate(self.base, when(NOW), days=None))
        self.assertIn("| `Noisy` | 10 | 3 | 60.0% | 10.0% | 30.0% | often suppressed: review the rule or its threshold |",
                      markdown)
        self.assertIn("| `Middling` | 10 | 3 | 20.0% | 30.0% | 50.0% | – |", markdown)


class EscapingTests(RuleHealthTestCase):
    EVIL = "<img src=x onerror=alert(1)>@team #1 [x](http://e.example) `|` ‮"

    def test_rule_ids_are_escaped_in_markdown_and_html(self):
        self.add("a", self.EVIL, fixed=2)
        report = aggregate.aggregate(self.base, when(NOW), days=None)
        markdown = render_markdown.render(report)
        page = render_html.render(report)
        section = markdown.split("## Rule health", 1)[1]
        self.assertNotIn("<img", page)
        self.assertNotIn(self.EVIL, section)
        self.assertNotIn("‮", section)
        self.assertEqual(re.sub(r"`[^`\n]*`", "", section.split("\n\n")[1]).count("<"), 0)
        for line in section.splitlines():
            if line.startswith("| `"):
                self.assertEqual(len(re.findall(r"(?<!\\)\|", line)), 8, line)
        self.assertIn("&lt;img", page.split("<h2>Rule health</h2>", 1)[1])

    def test_empty_section_notes(self):
        with tempfile.TemporaryDirectory() as empty:
            write = pathlib.Path(empty, "1")
            write.mkdir()
            write.joinpath("run-summary.json").write_text(json.dumps(
                {"SchemaVersion": "1.3", "Timestamp": "2026-11-18T09:00:00Z", "GatePassed": True}))
            report = aggregate.aggregate(empty, when(NOW), days=None)
        self.assertIn("No pull request data was found, so there is nothing to rate.", render_markdown.render(report))
        self.assertIn("No pull request data was found, so there is nothing to rate.", render_html.render(report))
        self.add("open", "R1", fixed=1, state="open")
        report = aggregate.aggregate(self.base, when(NOW), days=None)
        self.assertIn("No rule has findings in a merged or closed pull request yet", render_markdown.render(report))


class IssueBodyTruncationTests(unittest.TestCase):
    def test_rule_health_is_last_so_the_size_cut_keeps_data_quality(self):
        report = aggregate.aggregate(str(FIXTURES), when(NOW), days=42)
        full = render_markdown.render(report)
        self.assertIn("## Data quality", full)
        self.assertLess(full.index("## Data quality"), full.index("## Rule health"))
        limit = full.index("## Rule health") + 200
        with mock.patch.object(render_markdown, "MAX_BODY_BYTES", limit):
            cut = render_markdown.render(report)
        self.assertLessEqual(len(cut.encode("utf-8")), limit)
        data_quality = full[full.index("## Data quality"):full.index("## Rule health")]
        self.assertIn(data_quality, cut)
        self.assertIn("## Rule health", cut)
        self.assertLess(len(cut), len(full))
        self.assertNotIn(report["ruleHealth"]["rows"][-1]["rule"], cut.split("## Rule health", 1)[1])


class SchemaAndSampleTests(unittest.TestCase):
    def test_report_schema_is_1_2_and_the_section_is_registered(self):
        self.assertEqual(aggregate.REPORT_SCHEMA_VERSION, "1.2")
        self.assertIn("ruleHealth", [name for name, _ in aggregate.SECTIONS])
        report = aggregate.aggregate(str(FIXTURES), when(NOW), days=42)
        self.assertEqual(report["schemaVersion"], "1.2")
        self.assertEqual(set(report["ruleHealth"]),
                         {"minFindings", "minPullRequests", "thresholds", "distinct", "maxRows", "truncated", "rows"})
        self.assertEqual(set(report["ruleHealth"]["rows"][0]),
                         {"rule", "findings", "pullRequests", "suppressedShare", "fixedShare", "presentAtMergeShare",
                          "hint", "hintText"})

    def test_fixture_rule_health_matches_the_outcomes_rows(self):
        report = aggregate.aggregate(str(FIXTURES), when(NOW), days=42)
        by_rule = {r["rule"]: r for r in report["outcomes"]["rules"]["top"]}
        for row in report["ruleHealth"]["rows"]:
            source = by_rule[row["rule"]]
            self.assertEqual(row["findings"], source["settled"])
            self.assertEqual(row["fixedShare"], source["fixRate"])
            self.assertEqual(row["suppressedShare"], source["suppressionRate"])
            self.assertEqual(row["presentAtMergeShare"], source["presentAtMergeRate"])

    def test_committed_sample_has_the_section(self):
        sample = json.loads((SAMPLES / "trend-report.json").read_text(encoding="utf-8"))
        self.assertEqual(sample["schemaVersion"], "1.2")
        self.assertTrue(sample["ruleHealth"]["rows"])
        self.assertIn("## Rule health", (SAMPLES / "trend-report.md").read_text(encoding="utf-8"))
        self.assertIn("<h2>Rule health</h2>", (SAMPLES / "trend-report.html").read_text(encoding="utf-8"))
        # The byte-for-byte rebuild with the fixed clock is SampleAndCliTests.test_committed_sample_matches_a_fresh_build.


if __name__ == "__main__":
    unittest.main()
