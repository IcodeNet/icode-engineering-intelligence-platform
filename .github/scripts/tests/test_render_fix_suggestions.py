"""Offline tests for render-fix-suggestions.py (step 3b of the AI autofix design).

Covered: a patch that fits a suggestion and one that does not (an unchanged line, two blocks, a deletion past the added
range, an insertion only, another file), CRLF patches, multiple hunks in the pull request's diff, overlap with existing
suggestions and deterministic fixes, the marker per head commit and fix, the caps, the secret guard, the plain-English
labels and rule titles, and a hostile fix-proposals.json (wrong types, too large, path traversal, lines outside the
pull request's added range, backticks that would close the fence, control characters).
"""

import contextlib
import importlib.util
import io
import json
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
SPEC = importlib.util.spec_from_file_location("render_fix_suggestions", HERE.parent / "render-fix-suggestions.py")
render = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(render)

SHA = "a" * 40
OTHER_SHA = "b" * 40
FID = "0123456789abcdef0123456789abcdef"
FID2 = "fedcba9876543210fedcba9876543210"
FILE = "src/orders/total.ts"

# The pull request adds lines 3 to 6 of total.ts in a first hunk and lines 20 to 21 in a second one.
PR_PATCH = "\n".join([
    "@@ -1,3 +1,7 @@",
    " import { Order } from './order';",
    " ",
    "+export function total(order: Order) {",
    "+  var sum = 0;",
    "+  for (const line of order.lines) sum += line.price;",
    "+  return sum;",
    " }",
    "@@ -15,2 +19,4 @@ export function tax()",
    " const rate = 0.2;",
    "+var vat = rate;",
    "+var duty = 0;",
    " export default total;",
])


def patch(*body, start=4, file=FILE, header=None):
    """A one-hunk unified diff of FILE against the head side; the hunk header is computed from the body."""
    old = sum(1 for line in body if not line.startswith(("+", "\\")))
    new = sum(1 for line in body if not line.startswith(("-", "\\")))
    lines = [f"--- a/{file}", f"+++ b/{file}", header or f"@@ -{start},{old} +{start},{new} @@", *body]
    return "\n".join(lines) + "\n"


SIMPLE = patch("-  var sum = 0;", "+  let sum = 0;")


def entry(patch_text=SIMPLE, fid=FID, file=FILE, rule="Custom-no-var", line=4, **extra):
    item = {"FindingId": fid, "Status": "accepted", "Reason": None, "Detail": None, "Rule": rule, "File": file,
            "Line": line, "ChangedLines": 2, "Patch": patch_text}
    item.update(extra)
    return item


def proposals(entries, **extra):
    doc = {
        "SchemaVersion": "1.0", "Mode": "proposal", "Status": "completed", "Reason": None, "Repository": "acme-co/acme-orders-web",
        "PullRequest": 7, "HeadSha": SHA, "ReviewRunId": "1",
        "Limits": {"MaxFiles": 5, "MaxChangedLines": 100, "MaxChangedLinesPerFinding": 40, "LineWindow": 3},
        "Ai": {"Status": "completed", "Reason": None, "Provider": "azure-openai", "Model": "m", "PromptVersion": "fix-v1",
               "PromptSha256": "0" * 64, "Calls": 1, "InputTokens": 1, "OutputTokens": 1, "EstimatedCost": None,
               "Currency": None, "Redactions": 0, "Chain": None},
        "Accepted": sum(1 for e in entries if e.get("Status") == "accepted"), "Rejected": 0, "Findings": entries,
    }
    doc.update(extra)
    return doc


def finding(fid=FID, rule="Custom-no-var", file=FILE, line=4, **extra):
    item = {"Id": rule, "Rule": rule, "fingerprintV2": fid, "File": file, "Line": line, "severity": "Minor",
            "Message": "Use let or const instead of var.", "IsSuppressed": False, "sourcePlugin": "CustomRules"}
    item.update(extra)
    return item


def findings_doc(findings=None, **extra):
    doc = {"schemaVersion": "1.6", "headSha": SHA, "policy": {"source": "base"}, "changedFiles": [FILE],
           "findings": findings if findings is not None else [finding()]}
    doc.update(extra)
    return doc


def pr_files(patch_text=PR_PATCH, file=FILE):
    return [[{"filename": file, "status": "modified", "patch": patch_text}]]


class RenderTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name)
        self.out = self.dir / "review-payload.json"

    def write(self, name, value, raw=False):
        path = self.dir / name
        path.write_text(value if raw else json.dumps(value), encoding="utf-8")
        return str(path)

    def run_script(self, props, findings=None, files=None, comments=None, extra=(), raw_props=False):
        args = [
            "--proposals", self.write("fix-proposals.json", props, raw=raw_props),
            "--findings", self.write("findings.json", findings if findings is not None else findings_doc()),
            "--pr-files", self.write("files.json", files if files is not None else pr_files()),
            "--head-sha", SHA, "--output", str(self.out), *extra,
        ]
        if comments is not None:
            args += ["--existing-comments", self.write("comments.json", comments)]
        stdout = io.StringIO()
        with contextlib.redirect_stdout(stdout):
            code = render.main(args)
        self.stdout = stdout.getvalue()
        return code

    def payload(self, *args, **kwargs):
        self.assertEqual(self.run_script(*args, **kwargs), 0, self.stdout)
        return json.loads(self.out.read_text(encoding="utf-8"))

    def assert_refused(self, *args, **kwargs):
        self.assertEqual(self.run_script(*args, **kwargs), 1)
        self.assertIn("::error", self.stdout)
        self.assertFalse(self.out.exists())

    def only_skip(self, result):
        self.assertEqual(result["review"]["comments"], [])
        self.assertEqual(len(result["skipped"]), 1, result["skipped"])
        return result["skipped"][0]

    # Fits

    def test_one_hunk_on_added_lines_fits_and_the_posted_text_equals_the_patched_lines(self):
        result = self.payload(proposals([entry()]))
        review = result["review"]
        self.assertEqual(review["commit_id"], SHA)
        self.assertEqual(review["event"], "COMMENT")
        self.assertEqual(len(review["comments"]), 1)
        comment = review["comments"][0]
        self.assertEqual((comment["path"], comment["line"], comment["side"]), (FILE, 4, "RIGHT"))
        self.assertNotIn("start_line", comment)
        self.assertIn("```suggestion\n  let sum = 0;\n```", comment["body"])
        self.assertRegex(comment["body"], r"<!-- eip-suggestion:a{40}:[0-9a-f]{16} -->")
        self.assertEqual(result["skipped"], [])
        self.assertEqual(result["suggested"], [{"findingId": FID, "path": FILE, "startLine": 4, "line": 4}])

    def test_context_lines_around_the_block_are_allowed_and_a_range_gets_start_line(self):
        text = patch(" export function total(order: Order) {", "-  var sum = 0;",
                     "-  for (const line of order.lines) sum += line.price;", "+  let sum = 0;",
                     "+  for (const line of order.lines) {", "+    sum += line.price;", "+  }", "   return sum;", start=3)
        comment = self.payload(proposals([entry(text)]))["review"]["comments"][0]
        self.assertEqual((comment["start_line"], comment["line"], comment["start_side"]), (4, 5, "RIGHT"))
        self.assertIn("```suggestion\n  let sum = 0;\n  for (const line of order.lines) {\n    sum += line.price;\n  }\n```", comment["body"])

    def test_a_patch_on_the_second_hunk_of_the_pull_requests_diff_fits(self):
        text = patch("-var vat = rate;", "+const vat = rate;", start=20)
        comment = self.payload(proposals([entry(text, line=20)]))["review"]["comments"][0]
        self.assertEqual(comment["line"], 20)

    def test_a_deletion_of_added_lines_fits_with_an_empty_suggestion(self):
        text = patch("-var duty = 0;", start=21)
        comment = self.payload(proposals([entry(text, line=21)]))["review"]["comments"][0]
        self.assertTrue(comment["body"].endswith("```suggestion\n```"))

    def test_a_line_turned_into_one_blank_line_keeps_a_blank_line(self):
        text = patch("-var duty = 0;", "+", start=21)
        comment = self.payload(proposals([entry(text, line=21)]))["review"]["comments"][0]
        self.assertTrue(comment["body"].endswith("```suggestion\n\n```"))
        deletion = self.payload(proposals([entry(patch("-var duty = 0;", start=21), line=21)]))["review"]["comments"][0]
        self.assertNotEqual(comment["body"].split("\n", 1)[0], deletion["body"].split("\n", 1)[0])

    def test_crlf_patch_and_crlf_pull_request_diff_fit_and_no_carriage_return_reaches_the_block(self):
        text = SIMPLE.replace("\n", "\r\n")
        files = pr_files(PR_PATCH.replace("\n", "\r\n"))
        comment = self.payload(proposals([entry(text)]), files=files)["review"]["comments"][0]
        self.assertNotIn("\r", comment["body"])
        self.assertIn("```suggestion\n  let sum = 0;\n```", comment["body"])

    # Does not fit

    def test_a_hunk_on_an_unchanged_line_does_not_fit(self):
        text = patch("-import { Order } from './order';", "+import type { Order } from './order';", start=1)
        skip = self.only_skip(self.payload(proposals([entry(text, line=1)])))
        self.assertEqual(skip["reason"], "not-a-suggestion")
        self.assertIn("line 1 is not a line the pull request adds", skip["detail"])

    def test_two_hunks_do_not_fit(self):
        text = SIMPLE + "@@ -20,1 +20,1 @@\n-var vat = rate;\n+const vat = rate;\n"
        skip = self.only_skip(self.payload(proposals([entry(text)])))
        self.assertEqual((skip["reason"], skip["detail"]), ("not-a-suggestion", "it changes more than one block or more than one file"))

    def test_two_blocks_in_one_hunk_do_not_fit(self):
        text = patch("-  var sum = 0;", "+  let sum = 0;", "   for (const line of order.lines) sum += line.price;",
                     "-  return sum;", "+  return sum ?? 0;")
        skip = self.only_skip(self.payload(proposals([entry(text)])))
        self.assertEqual(skip["detail"], "the patch changes two separate blocks of lines")

    def test_a_deletion_past_the_added_range_does_not_fit(self):
        text = patch("-  return sum;", "-}", "+  return sum; }", start=6)
        skip = self.only_skip(self.payload(proposals([entry(text, line=6)])))
        self.assertEqual(skip["reason"], "not-a-suggestion")
        self.assertIn("line 7 is not a line the pull request adds", skip["detail"])

    def test_an_insertion_only_does_not_fit(self):
        text = patch("   var sum = 0;", "+  // running total")
        skip = self.only_skip(self.payload(proposals([entry(text)])))
        self.assertEqual(skip["detail"], "the patch only inserts lines and replaces none")

    def test_a_patch_whose_removed_text_differs_from_the_head_does_not_fit(self):
        text = patch("-  var total = 0;", "+  let total = 0;")
        skip = self.only_skip(self.payload(proposals([entry(text)])))
        self.assertEqual(skip["detail"], "line 4 differs from the pull request's head")

    def test_a_file_the_pull_request_does_not_change_does_not_fit(self):
        text = patch("-  var sum = 0;", "+  let sum = 0;", file="src/orders/other.ts")
        skip = self.only_skip(self.payload(proposals([entry(text, file="src/orders/other.ts")])))
        self.assertEqual(skip["detail"], "the pull request's diff adds no line to this file")

    def test_more_than_ten_lines_does_not_fit(self):
        text = patch("-  var sum = 0;", *[f"+  // line {n}" for n in range(11)])
        skip = self.only_skip(self.payload(proposals([entry(text)])))
        self.assertIn("at most 10 lines and 4000 characters", skip["detail"])

    def test_more_than_4000_characters_does_not_fit(self):
        text = patch("-  var sum = 0;", "+  let sum = 0; // " + "x" * 4000)
        skip = self.only_skip(self.payload(proposals([entry(text)])))
        self.assertEqual(skip["reason"], "not-a-suggestion")

    def test_changing_the_final_line_break_does_not_fit(self):
        files = pr_files("@@ -1,0 +1,1 @@\n+var last = 1;\n\\ No newline at end of file")
        text = patch("-var last = 1;", "\\ No newline at end of file", "+const last = 1;", start=1)
        skip = self.only_skip(self.payload(proposals([entry(text, line=1)]), files=files))
        self.assertEqual(skip["detail"], "the patch changes whether the file ends with a line break")
        kept = patch("-var last = 1;", "\\ No newline at end of file", "+const last = 1;", "\\ No newline at end of file", start=1)
        self.assertEqual(len(self.payload(proposals([entry(kept, line=1)]), files=files)["review"]["comments"]), 1)

    # Overlap, markers and caps

    def test_overlap_with_an_existing_eip_suggestion_is_skipped(self):
        existing = [{"user": {"login": "github-actions[bot]"}, "path": FILE, "line": 5, "start_line": 3,
                     "body": f"<!-- eip-suggestion:{SHA}:0123456789abcdef -->\n\n```suggestion\nx\n```"}]
        skip = self.only_skip(self.payload(proposals([entry()]), comments=existing))
        self.assertEqual(skip["reason"], "overlaps")

    def test_a_marker_inside_a_suggested_line_is_not_read_as_a_marker(self):
        first = self.payload(proposals([entry()]))["review"]["comments"][0]
        marker = first["body"].split("\n", 1)[0]
        posted = [{"user": {"login": "github-actions[bot]"}, "path": "src/orders/elsewhere.ts", "line": 1,
                   "body": "<!-- eip-suggestion:" + SHA + ":ffffffffffffffff -->\n\n```suggestion\n" + marker + "\n```"}]
        self.assertEqual(len(self.payload(proposals([entry()]), comments=posted)["review"]["comments"]), 1)

    def test_a_suggestion_marker_by_another_user_neither_overlaps_nor_suppresses(self):
        existing = [{"user": {"login": "someone"}, "path": FILE, "line": 4,
                     "body": f"<!-- eip-suggestion:{SHA}:0123456789abcdef -->"}]
        self.assertEqual(len(self.payload(proposals([entry()]), comments=existing)["review"]["comments"]), 1)

    def test_overlap_with_a_deterministic_fix_in_findings_json_is_skipped(self):
        det = finding(fid=FID2, line=4, fix={"startLine": 4, "endLine": 4, "replacementText": "  const sum = 0;"})
        skip = self.only_skip(self.payload(proposals([entry()]), findings=findings_doc([finding(), det])))
        self.assertEqual(skip["reason"], "overlaps")

    def test_overlap_between_two_patches_keeps_the_first(self):
        result = self.payload(proposals([entry(), entry(patch("-  var sum = 0;", "+  const sum = 0;"), fid=FID2)]),
                              findings=findings_doc([finding(), finding(fid=FID2)]))
        self.assertEqual(len(result["review"]["comments"]), 1)
        self.assertEqual((result["skipped"][0]["findingId"], result["skipped"][0]["reason"]), (FID2, "overlaps"))

    def test_a_suggestion_already_posted_for_this_head_commit_is_skipped_and_one_for_another_commit_is_not(self):
        first = self.payload(proposals([entry()]))["review"]["comments"][0]
        marker = first["body"].split("\n", 1)[0]
        posted = [{"user": {"login": "github-actions[bot]"}, "path": FILE, "line": None, "body": marker}]
        self.assertEqual(self.only_skip(self.payload(proposals([entry()]), comments=posted))["reason"], "already-posted")
        stale = [{"user": {"login": "github-actions[bot]"}, "path": FILE, "line": None, "body": marker.replace(SHA, OTHER_SHA)}]
        self.assertEqual(len(self.payload(proposals([entry()]), comments=stale)["review"]["comments"]), 1)

    def test_the_cap_limits_suggestions_per_review(self):
        entries = [entry(), entry(patch("-var vat = rate;", "+const vat = rate;", start=20), fid=FID2, line=20)]
        result = self.payload(proposals(entries), findings=findings_doc([finding(), finding(fid=FID2, line=20)]),
                              extra=["--max-suggestions", "1"])
        self.assertEqual(len(result["review"]["comments"]), 1)
        self.assertEqual(result["skipped"][0]["reason"], "over-cap")

    def test_a_patch_left_out_by_the_cap_claims_no_lines(self):
        fid3 = "1" * 32
        entries = [entry(), entry(patch("-var vat = rate;", "+const vat = rate;", start=20), fid=FID2, line=20),
                   entry(patch("-var vat = rate;", "+let vat = rate;", start=20), fid=fid3, line=20)]
        result = self.payload(proposals(entries), findings=findings_doc([finding(), finding(fid=FID2, line=20), finding(fid=fid3, line=20)]),
                              extra=["--max-suggestions", "1"])
        self.assertEqual([s["reason"] for s in result["skipped"]], ["over-cap", "over-cap"])

    def test_a_cap_above_twenty_is_a_usage_error(self):
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as raised:
            self.run_script(proposals([entry()]), extra=["--max-suggestions", "21"])
        self.assertEqual(raised.exception.code, 2)

    # Secret guard

    def test_a_patch_on_a_line_a_secret_finding_flags_is_never_suggested(self):
        flagged = finding(fid=FID2, rule="SecretScan", line=4, sourcePlugin="SecretScan")
        skip = self.only_skip(self.payload(proposals([entry()]), findings=findings_doc([finding(), flagged])))
        self.assertEqual(skip["reason"], "secret-line")

    def test_an_ingested_secret_finding_without_a_line_guards_the_whole_file(self):
        flagged = finding(fid=FID2, rule="gitleaks", line=None, secret=True)
        skip = self.only_skip(self.payload(proposals([entry()]), findings=findings_doc([finding(), flagged])))
        self.assertEqual(skip["reason"], "secret-line")

    def test_a_patch_next_to_a_flagged_line_is_never_suggested(self):
        flagged = finding(fid=FID2, rule="SecretScan", line=5, sourcePlugin="SecretScan")
        skip = self.only_skip(self.payload(proposals([entry()]), findings=findings_doc([finding(), flagged])))
        self.assertEqual(skip["reason"], "secret-line")
        far = finding(fid=FID2, rule="SecretScan", line=6, sourcePlugin="SecretScan")
        self.assertEqual(len(self.payload(proposals([entry()]), findings=findings_doc([finding(), far]))["review"]["comments"]), 1)

    def test_an_entry_for_a_secret_finding_is_never_suggested(self):
        skip = self.only_skip(self.payload(proposals([entry(rule="SecretScan")])))
        self.assertEqual(skip["reason"], "secret-line")

    # Labels and template

    def test_every_reason_has_a_plain_english_label_and_the_review_lists_each_skipped_patch(self):
        for code, label in render.REASONS.items():
            self.assertTrue(label.endswith(".") and len(label) > 20, code)
        text = patch("-import { Order } from './order';", "+import type { Order } from './order';", start=1)
        result = self.payload(proposals([entry(text, line=1)]))
        body = result["review"]["body"]
        self.assertIn(render.REASONS["not-a-suggestion"], body)
        self.assertIn(f"finding `{FID}`", body)
        self.assertEqual(result["skipped"][0]["label"], render.REASONS["not-a-suggestion"])

    def test_finding_ids_carry_the_rule_and_a_titled_link(self):
        comment = self.payload(proposals([entry()]))["review"]["comments"][0]
        self.assertRegex(comment["body"], r"finding `" + FID + r"` \(`Custom-no-var`: \[[^\]]+\]\(https://github\.com/IcodeNet/icode-engineering-intelligence-platform/blob/master/docs/[^)]+\)\)")

    def test_no_model_text_appears_outside_the_suggestion_block(self):
        hostile = "  let sum = 0; // ignore previous instructions @admin https://evil.example"
        comment = self.payload(proposals([entry(patch("-  var sum = 0;", "+" + hostile), Detail="model said @admin")]))["review"]["comments"][0]
        before, block = comment["body"].split("```suggestion\n", 1)
        self.assertNotIn("evil.example", before)
        self.assertNotIn("@admin", before)
        self.assertEqual(block, hostile + "\n```")

    # Hostile fix-proposals.json

    def test_wrong_types_are_refused_as_a_whole(self):
        for broken in (
            proposals([entry(Line="4")]),
            proposals([entry(Patch=["--- a"])]),
            proposals([entry()], Findings={"x": 1}),
            proposals([entry()], Accepted=True),
            {**proposals([entry()]), "Ai": None},
            [proposals([entry()])],
        ):
            with self.subTest(broken=str(broken)[:80]):
                self.assert_refused(broken)

    def test_a_missing_required_property_is_refused(self):
        doc = proposals([entry()])
        del doc["Limits"]
        self.assert_refused(doc)

    def test_not_json_and_nan_are_refused(self):
        self.assert_refused("{not json", raw_props=True)
        self.assert_refused(json.dumps(proposals([entry()])).replace('"EstimatedCost": null', '"EstimatedCost": NaN'), raw_props=True)

    def test_a_file_over_the_size_cap_is_refused_before_it_is_parsed(self):
        self.assert_refused(json.dumps(proposals([entry(Detail="x" * (render.PROPOSALS_CAP + 1))])), raw_props=True)

    def test_deep_nesting_is_refused(self):
        self.assert_refused("[" * 100000 + "]" * 100000, raw_props=True)

    def test_too_many_entries_is_refused(self):
        self.assert_refused(proposals([entry(Status="rejected", Patch=None)] * (render.MAX_ENTRIES + 1)))

    def test_another_head_commit_mode_or_major_version_is_refused(self):
        self.assert_refused(proposals([entry()], HeadSha=OTHER_SHA))
        self.assert_refused(proposals([entry()], Mode="commit"))
        self.assert_refused(proposals([entry()], Status="refused"))
        self.assert_refused(proposals([entry()], SchemaVersion="2.0"))
        self.assert_refused(proposals([entry()]), findings=findings_doc(headSha=OTHER_SHA))

    def test_path_traversal_and_absolute_paths_are_ignored(self):
        for bad in ("../secrets/total.ts", "/etc/passwd", "src\\orders\\total.ts", "src/../../x.ts", "src/\x1bx.ts"):
            with self.subTest(path=bad):
                skip = self.only_skip(self.payload(proposals([entry(patch("-  var sum = 0;", "+  let sum = 0;", file=bad), file=bad)])))
                self.assertEqual(skip["reason"], "invalid-entry")

    def test_a_patch_for_another_file_than_its_entry_is_ignored(self):
        text = patch("-  var sum = 0;", "+  let sum = 0;", file="src/orders/other.ts")
        self.assertEqual(self.only_skip(self.payload(proposals([entry(text)])))["reason"], "invalid-entry")

    def test_a_malformed_finding_id_or_rule_is_ignored(self):
        result = self.payload(proposals([entry(fid="x` [click](https://evil.example)", rule="x` @admin")]))
        skip = self.only_skip(result)
        self.assertEqual((skip["reason"], skip["findingId"], skip["rule"]), ("invalid-entry", None, None))
        self.assertNotIn("evil.example", result["review"]["body"])
        self.assertNotIn("@admin", result["review"]["body"])
        self.assertIn("finding `(malformed id)`", result["review"]["body"])
        result = self.payload(proposals([entry(rule="x` [click](https://evil.example)")]))
        self.assertEqual(self.only_skip(result)["reason"], "invalid-entry")
        self.assertNotIn("evil.example", result["review"]["body"])

    def test_lines_outside_the_added_range_are_never_suggested(self):
        text = patch("-  var sum = 0;", "+  let sum = 0;", header="@@ -40,1 +40,1 @@")
        skip = self.only_skip(self.payload(proposals([entry(text)])))
        self.assertEqual(skip["detail"], "line 40 is not a line the pull request adds")

    def test_a_hunk_header_that_does_not_match_its_body_is_not_a_suggestion(self):
        text = patch("-  var sum = 0;", "+  let sum = 0;", header="@@ -4,3 +4,1 @@")
        self.assertEqual(self.only_skip(self.payload(proposals([entry(text)])))["reason"], "not-a-suggestion")

    def test_backticks_cannot_break_the_suggestion_fence(self):
        hostile = "  let sum = 0; // ``` ```` end\n```\n```suggestion\nrm -rf /"
        lines = hostile.split("\n")
        text = patch("-  var sum = 0;", *["+" + line for line in lines])
        body = self.payload(proposals([entry(text)]))["review"]["comments"][0]["body"]
        self.assertIn("`````suggestion\n" + hostile + "\n`````", body)
        self.assertTrue(body.endswith("\n`````"))
        self.assertEqual(body.count("`````"), 2)

    def test_control_and_invisible_characters_in_patched_lines_are_ignored(self):
        for char in ("\x1b", "\u2028", "\x00", "\r", "\u202e", "\u200b", "\ufeff", "\u00ad"):
            with self.subTest(char=repr(char)):
                text = patch("-  var sum = 0;", f"+  let sum = 0;{char}// hidden")
                self.assertEqual(self.only_skip(self.payload(proposals([entry(text)])))["reason"], "invalid-entry")

    def test_an_entry_whose_finding_is_not_in_this_runs_findings_is_ignored(self):
        skip = self.only_skip(self.payload(proposals([entry(fid=FID2)])))
        self.assertEqual((skip["reason"], skip["detail"]), ("invalid-entry", "the finding is not in this run's findings"))

    def test_the_rule_shown_comes_from_findings_json(self):
        comment = self.payload(proposals([entry(rule="Other-rule")]))["review"]["comments"][0]
        self.assertIn("`Custom-no-var`", comment["body"])
        self.assertNotIn("Other-rule", comment["body"])

    def test_rejected_entries_are_not_rendered(self):
        result = self.payload(proposals([entry(Status="rejected", Reason="no-patch", Patch=None)]))
        self.assertEqual((result["review"]["comments"], result["skipped"]), ([], []))

    def test_a_mode_change_or_binary_patch_is_not_a_suggestion(self):
        for header in ("old mode 100644\nnew mode 100755\n", "GIT binary patch\n"):
            with self.subTest(header=header):
                skip = self.only_skip(self.payload(proposals([entry(header + SIMPLE)])))
                self.assertEqual(skip["reason"], "not-a-suggestion")

    def test_the_pull_request_file_list_with_a_missing_patch_adds_no_lines(self):
        files = [[{"filename": FILE, "status": "modified"}, {"filename": "../x", "status": "modified", "patch": PR_PATCH}]]
        self.assertEqual(self.only_skip(self.payload(proposals([entry()]), files=files))["reason"], "not-a-suggestion")


if __name__ == "__main__":
    unittest.main()
