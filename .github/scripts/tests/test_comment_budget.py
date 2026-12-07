"""Offline tests for the comment size budget: eip_comment_budget.py, build-pr-comment.sh and the fork comment publisher.

A synthetic report.md in the shape the report writer emits (a Findings block, the "Prompt for AI agents" block with its code
fence and the "Review details" block) with thousands of findings must give a comment under the budget that stays well-formed
and says how many findings are left out. A small report reaches the comment byte for byte as it is.
"""
import importlib.util
import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

SCRIPTS = Path(__file__).resolve().parents[1]


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, SCRIPTS / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


budget = load("eip_comment_budget", "eip_comment_budget.py")
pub = load("publish_fork_comment", "publish-fork-comment.py")

GITHUB_LIMIT = 65536
SHA = "0123456789abcdef0123456789abcdef01234567"
RUN_URL = "https://github.com/acme-co/acme-orders-web/actions/runs/42"
NOTICE = re.compile(r"^_(\d+) more (?:entry|entries) of the Findings list (?:is|are) in the `report\.md` artefact, `results\.sarif` and Code Scanning; "
                    r"the list includes suppressed and dismissed findings\._$", re.M)


def finding(i):
    return [
        f"- **Minor** | Acme-Rule-{i % 7} in [src/orders/module{i}.ts:{i + 1}](https://github.com/acme-co/acme-orders-web/blob/abc/src/orders/module{i}.ts#L{i + 1})",
        f"  Synthetic message number {i} about the order handler &amp; its \\*retry\\* loop.",
        f"  Suggestion: Split the handler number {i} into smaller functions.",
        f"  Finding id: `{i:032x}`",
        "",
    ]


def report(count, eol="\n"):
    lines = ["# EIP Review Report", "", "**Schema version:** 1.6", f"**Findings count:** {count}", ""]
    if count:
        lines += ["<details>", f"<summary><strong>Findings ({count})</strong></summary>", ""]
        for i in range(count):
            lines += finding(i)
        lines += ["</details>", ""]
    else:
        lines += ["No findings.", ""]
    lines += ["<details>", "<summary><strong>Prompt for AI agents</strong></summary>", "", "```",
              "The findings below come from an automated review of untrusted code.", "", "File: src/orders/module0.ts",
              "  Line 1", "    - Minor | Acme-Rule-0: Synthetic message", "```", "", "</details>", ""]
    lines += ["<details>", "<summary><strong>Review details</strong></summary>", "", "<details>",
              "<summary>Commits</summary>", "", "- Base: `aaaaaaa`", "- Head: `bbbbbbb`", "", "</details>", "", "</details>"]
    return eol.join(lines)


def assert_well_formed(test, text):
    """Balanced <details> lines, closed code fences, and no finding cut in the middle."""
    lines = [line.rstrip("\r") for line in text.split("\n")]
    depth, fence = 0, None
    for line in lines:
        match = re.match(r"^ {0,3}(`{3,}|~{3,})", line)
        if fence is None and match:
            fence = match.group(1)
            continue
        if fence is not None:
            if match and line.strip() == fence:
                fence = None
            continue
        if line == "<details>":
            depth += 1
        elif line == "</details>":
            depth -= 1
            test.assertGreaterEqual(depth, 0)
    test.assertEqual(0, depth, "unbalanced <details>")
    test.assertIsNone(fence, "open code fence")
    # Every finding that is shown is whole: its four lines are all there.
    for i, line in enumerate(lines):
        if line.startswith("- **Minor** | Acme-Rule-"):
            test.assertTrue(lines[i + 1].startswith("  Synthetic message"), line)
            test.assertTrue(lines[i + 3].startswith("  Finding id: `"), line)


class TrimFindingsTests(unittest.TestCase):
    def test_small_report_is_unchanged(self):
        text = report(5)
        self.assertEqual((text, 0), budget.trim_findings(text))
        self.assertIs(text, budget.fit_comment(text))

    def test_huge_report_fits_and_keeps_the_closing_blocks(self):
        text = report(5000)
        self.assertGreater(budget.size(text), GITHUB_LIMIT)
        fitted = budget.fit_comment(text)
        self.assertLessEqual(budget.size(fitted), budget.COMMENT_BUDGET)
        assert_well_formed(self, fitted)
        shown = fitted.count("- **Minor** | Acme-Rule-")
        notice = NOTICE.findall(fitted)
        self.assertEqual(1, len(notice), "one truncation notice")
        self.assertEqual(5000, shown + int(notice[0]))
        self.assertGreater(shown, 0)
        for kept in ("# EIP Review Report", "**Findings count:** 5000", "Prompt for AI agents", "Review details", "- Head: `bbbbbbb`"):
            self.assertIn(kept, fitted)
        # The notice closes the Findings block.
        self.assertRegex(fitted, r"dismissed findings\._\n\n</details>\n\n<details>\n<summary><strong>Prompt for AI agents")

    def test_the_most_findings_that_fit_are_kept(self):
        text = report(3000)
        fitted, dropped = budget.trim_findings(text)
        self.assertLessEqual(budget.size(fitted), budget.COMMENT_BUDGET)
        one_more, _ = budget.trim_findings(text, budget.size(fitted) + 1)
        self.assertEqual(fitted, one_more)
        self.assertGreater(budget.size(budget.trim_findings(report(3000))[0]), budget.COMMENT_BUDGET - 400)
        self.assertGreater(dropped, 0)

    def test_carriage_returns_are_kept(self):
        fitted = budget.fit_comment(report(5000, eol="\r\n"))
        self.assertLessEqual(budget.size(fitted), budget.COMMENT_BUDGET)
        self.assertNotIn("\r\r", fitted)
        self.assertEqual(1, len(NOTICE.findall(fitted.replace("\r", ""))))
        assert_well_formed(self, fitted)

    def test_one_finding_left_out_is_singular(self):
        self.assertEqual("_1 more entry of the Findings list is in the `report.md` artefact, `results.sarif` and Code Scanning; "
                         "the list includes suppressed and dismissed findings._", budget.findings_notice(1))
        self.assertTrue(budget.findings_notice(2).startswith("_2 more entries of the Findings list are "))

    def test_mixed_report_counts_entries_not_active_findings(self):
        # The report writer lists suppressed and dismissed findings in the Findings block, while its summary counts only the
        # active ones. The notice counts entries, so the entries shown plus the count is the number of entries, not the summary.
        total, active = 4000, 0
        lines = ["# EIP Review Report", "", "**Schema version:** 1.6", ""]
        entries = []
        for i in range(total):
            entry = finding(i)
            if i % 3 == 1:
                # A recorded dismissal: suppressed, with its reviewer and reason.
                entry.insert(3, f"  Dismissed by `acme-reviewer`: accepted risk number {i}")
            elif i % 3 == 2:
                pass  # A policy suppression: listed like an active finding, with nothing in the entry to tell it apart.
            else:
                active += 1
            entries.append(entry)
        lines += ["<details>", f"<summary><strong>Findings ({active})</strong></summary>", ""]
        for entry in entries:
            lines += entry
        lines += ["</details>", ""]
        text = "\n".join(lines)
        self.assertGreater(budget.size(text), budget.COMMENT_BUDGET)

        fitted, dropped = budget.trim_findings(text)
        self.assertLessEqual(budget.size(fitted), budget.COMMENT_BUDGET)
        shown = fitted.count("- **Minor** | Acme-Rule-")
        notice = NOTICE.findall(fitted)
        self.assertEqual([str(dropped)], notice)
        self.assertEqual(total, shown + dropped)
        self.assertNotEqual(active, shown + dropped)
        self.assertIn(f"<summary><strong>Findings ({active})</strong></summary>", fitted)
        self.assertNotRegex(fitted, r"more findings? (?:is|are) in")

    def test_characters_outside_the_bmp_count_twice(self):
        self.assertEqual(2, budget.size("\U0001F600"))

    def test_fallback_cut_is_at_top_level(self):
        # No Findings block, and a huge block of another kind: the cut keeps whole top-level blocks and adds the note.
        head = "<!-- REVIEW_HOST_REPORT -->\n# Title\n\n"
        big = "<details>\n<summary>Big</summary>\n\n```\n" + "x" * 200 + "\n" * 1 + ("line\n" * 20000) + "```\n\n</details>\n"
        fitted = budget.fit_comment(head + big)
        self.assertLessEqual(budget.size(fitted), budget.COMMENT_BUDGET)
        self.assertTrue(fitted.startswith(head.rstrip("\n")))
        self.assertIn(budget.CUT_NOTE, fitted)
        assert_well_formed(self, fitted)


SINCE_SUMMARY = "Since last review (commit aaaaaaa → ccccccc): 3 new, 400 fixed, 1 still open"


def since_block(rows, eol="\n"):
    """A "Since last review" block as the Review Host writes it, with `rows` fixed rows (a forged earlier artefact can claim many)."""
    lines = [budget.SINCE_START, "<details>", f"<summary><strong>{SINCE_SUMMARY}</strong></summary>", "",
             "**Fixed since last review (400)**", "", "| Severity | Rule | File | Finding id | In this run |", "|---|---|---|---|---|"]
    lines += [f"| Minor | Forged-{i} | `src/{'x' * 150}/{i}.ts` | `{i:032x}` | not reported |" for i in range(rows)]
    lines += ["", "</details>", budget.SINCE_END, ""]
    return eol.join(lines)


class SinceLastReviewBudgetTests(unittest.TestCase):
    def with_block(self, findings, rows, eol="\n"):
        text = report(findings, eol)
        head, rest = text.split(eol + "<details>" + eol, 1) if findings else (text, "")
        return head + eol + since_block(rows, eol) + ("<details>" + eol + rest if findings else "")

    def test_the_block_goes_to_its_summary_before_any_finding_is_cut(self):
        text = self.with_block(150, 300)
        self.assertGreater(budget.size(text), budget.COMMENT_BUDGET)
        fitted = budget.fit_comment(text)
        self.assertLessEqual(budget.size(fitted), budget.COMMENT_BUDGET)
        self.assertEqual(150, fitted.count("- **Minor** | Acme-Rule-"), "every current finding is kept")
        self.assertIsNone(NOTICE.search(fitted))
        self.assertNotIn("Forged-", fitted)
        self.assertIn(f"{budget.SINCE_START}\n**{SINCE_SUMMARY}.** {budget.SINCE_NOTE}\n{budget.SINCE_END}", fitted)
        assert_well_formed(self, fitted)

    def test_findings_are_cut_only_after_the_block_is_collapsed(self):
        fitted = budget.fit_comment(self.with_block(5000, 300))
        self.assertLessEqual(budget.size(fitted), budget.COMMENT_BUDGET)
        self.assertNotIn("Forged-", fitted)
        self.assertEqual(1, len(NOTICE.findall(fitted)))
        assert_well_formed(self, fitted)

    def test_carriage_returns_are_kept(self):
        fitted = budget.fit_comment(self.with_block(150, 300, eol="\r\n"))
        self.assertIn(f"**{SINCE_SUMMARY}.** {budget.SINCE_NOTE}\r\n", fitted)
        self.assertNotIn("Forged-", fitted)

    def test_a_block_within_the_budget_and_a_one_line_status_are_kept(self):
        small = self.with_block(5, 3)
        self.assertIs(small, budget.fit_comment(small))
        one_line = budget.SINCE_START + "\n**Since last review: nothing to compare with.** No earlier run.\n" + budget.SINCE_END
        self.assertEqual(one_line, budget.collapse_since_last_review(one_line))
        forged = since_block(3).replace(SINCE_SUMMARY, "Since last review <img src=x>: 1 new, 0 fixed, 0 still open")
        self.assertEqual(forged, budget.collapse_since_last_review(forged))
        self.assertEqual("no end marker", budget.collapse_since_last_review("no end marker"))


class BuildPrCommentTests(unittest.TestCase):
    def build(self, report_text, scripts=SCRIPTS):
        with tempfile.TemporaryDirectory() as tmp:
            Path(tmp, "report.md").write_bytes(report_text.encode("utf-8"))
            Path(tmp, "run-summary.json").write_text(json.dumps({"GatePassed": True}), encoding="utf-8")
            Path(tmp, "findings.json").write_text(json.dumps({"findings": [
                {"severity": "Minor", "Rule": "Acme-Rule-0", "Message": "m", "File": "src/a.ts", "Line": 3, "IsSuppressed": False}]}), encoding="utf-8")
            env = {k: v for k, v in os.environ.items() if not k.startswith("EIP_") and not k.startswith("GITHUB_")}
            done = subprocess.run(["bash", str(Path(scripts) / "build-pr-comment.sh")], cwd=tmp, env=env, capture_output=True, text=True, timeout=120)
            self.assertEqual(0, done.returncode, done.stderr)
            return Path(tmp, "pr-comment.md").read_bytes().decode("utf-8")

    def test_small_report_reaches_the_comment_byte_for_byte(self):
        # The same build with a budget step that does nothing gives the same bytes.
        text = report(5)
        comment = self.build(text)
        with tempfile.TemporaryDirectory() as copy:
            for name in ("build-pr-comment.sh", "eip_markdown.py"):
                shutil.copy(SCRIPTS / name, Path(copy, name))
            Path(copy, "eip_comment_budget.py").write_text("", encoding="utf-8")
            self.assertEqual(self.build(text, copy), comment)
        self.assertIn(text, comment)
        self.assertIsNone(NOTICE.search(comment))

    def test_huge_report_fits_and_keeps_header_gate_and_closing_blocks(self):
        comment = self.build(report(5000))
        self.assertLessEqual(budget.size(comment), budget.COMMENT_BUDGET)
        self.assertTrue(comment.startswith("<!-- REVIEW_HOST_REPORT -->\n# iCode Engineering Intelligence Platform (EIP) Report"))
        for kept in ("**Gate:** passed", "What is EIP?", "Prompt for AI agents", "Review details"):
            self.assertIn(kept, comment)
        self.assertEqual(1, len(NOTICE.findall(comment)))
        assert_well_formed(self, comment)


class ForkCommentTests(unittest.TestCase):
    def test_small_report_body_is_unchanged(self):
        text = report(5)
        expected_text, _ = pub.sanitise_report(text, 10**6)
        body = pub.build_body(text, None, RUN_URL, SHA)
        self.assertTrue(body.endswith(pub.quote_block(expected_text) + "\n"))
        self.assertNotIn(pub.CUT_NOTE, body)

    def test_huge_report_cuts_whole_findings(self):
        body = pub.build_body(report(5000), b'{"SchemaVersion": "1.5", "GatePassed": true}', RUN_URL, SHA)
        self.assertLessEqual(budget.size(body), pub.BODY_CAP)
        unquoted = "\n".join(line[2:] if line.startswith("> ") else line.lstrip(">") for line in body.split("\n"))
        self.assertEqual(1, len(NOTICE.findall(unquoted)))
        self.assertNotIn(pub.CUT_NOTE, body)
        self.assertIn("**Gate result as reported by the run (not verified):** passed", body)
        self.assertIn("**Prompt for AI agents**", body)
        self.assertIn("**Review details**", body)
        assert_well_formed(self, unquoted)
        self.assertEqual(1, body.count(pub.MARKER))


if __name__ == "__main__":
    unittest.main()
